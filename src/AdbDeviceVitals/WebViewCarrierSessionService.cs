using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using AdbDeviceVitals.Services;

namespace AdbDeviceVitals
{
    /// <summary>
    /// 基于 WebView2 保活的运营商网上营业厅会话服务公共基类。
    /// 统一管理：并发闸门（避免并发导航崩溃）、手动/静默窗口生命周期与任务栏恢复、
    /// 登录检测定时器、会话历史判定与 1 MB 定长滚动 trace/error 日志。
    ///
    /// 注意：本文件刻意放在项目根目录而不是 Services\，因为测试项目用通配符链接 Services\*.cs 且不引用 WebView2。
    /// </summary>
    internal abstract class WebViewCarrierSessionService : ICarrierTrafficService
    {
        // 读完余量且窗口处于隐藏状态时，冻结页面定时器与后台网络请求，避免站点异常重试消耗流量或触发风控。
        // 不改变 URL 与 Origin，完整保留 sessionStorage / localStorage / Cookie；下次导航会重建全新全局上下文。
        private const string ParkPageScript = @"(function(){
  try { window.stop(); } catch(e) {}
  try {
    var max = setTimeout(function(){}, 0);
    for (var id = 1; id <= max; id++) { clearTimeout(id); clearInterval(id); }
  } catch(e) {}
  try {
    XMLHttpRequest.prototype.send = function(){};
    if (window.fetch) window.fetch = function(){ return new Promise(function(){}); };
  } catch(e) {}
  return 1;
})()";

        protected readonly object Gate = new object();
        protected readonly DispatcherTimer PollTimer;
        private readonly SemaphoreSlim _trafficGate = new SemaphoreSlim(1, 1);

        protected BroadnetLoginWindow Window;
        protected string PathPrefix;
        protected string SnapshotPath;
        protected string UserDataFolder;
        protected bool LoggedIn;
        protected bool LastLoggedForTrace;
        protected bool Waiting;
        protected bool SawManualLoginPage;
        protected bool RetrySnapshot;
        private bool _silentWindowCreated;
        private string _phone = string.Empty;
        private string _status = "未检测";
        private TaskCompletionSource<bool> _loginCompletion;

        protected WebViewCarrierSessionService(string defaultPathPrefix)
        {
            PathPrefix = defaultPathPrefix;
            PollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            PollTimer.Tick += delegate { _ = DetectOnceAsync(false); };
        }

        protected abstract string DefaultPathPrefix { get; }
        protected abstract string DirectoryErrorLabel { get; }

        public void Initialize(string configDirectory, string pathPrefix)
        {
            PathPrefix = string.IsNullOrWhiteSpace(pathPrefix) ? DefaultPathPrefix : pathPrefix.Trim();
            History = new TrafficSessionHistory(Path.Combine(configDirectory, PathPrefix + "-query-history.json"), WriteTrace);
            try
            {
                Directory.CreateDirectory(configDirectory);
                SnapshotPath = Path.Combine(configDirectory, PathPrefix + "-session.json");
                UserDataFolder = Path.Combine(configDirectory, PathPrefix + "-webview");
                Directory.CreateDirectory(UserDataFolder);
                OnInitialized(configDirectory);

                // 启动时立即裁剪历史遗留的超大日志文件，无需等下一次写入。
                RotatingFileLog.TrimIfOversized(Path.Combine(configDirectory, PathPrefix + "-trace.log"));
                RotatingFileLog.TrimIfOversized(Path.Combine(configDirectory, PathPrefix + "-error.log"));
            }
            catch (Exception ex)
            {
                _status = "无法创建" + DirectoryErrorLabel + "数据目录：" + ex.Message;
            }
        }

        protected virtual void OnInitialized(string configDirectory) { }

        public bool IsLoggedIn { get { lock (Gate) return LoggedIn; } }
        internal string Phone { get { lock (Gate) return _phone; } }
        public string Status { get { lock (Gate) return _status; } }

        public virtual bool HasSnapshot
        {
            get { return !string.IsNullOrEmpty(SnapshotPath) && File.Exists(SnapshotPath); }
        }

        public bool LastAttemptExpired { get; protected set; }
        public TrafficSessionHistory History { get; private set; }

        protected virtual bool CanRefreshSilently()
        {
            return HasSnapshot || IsLoggedIn;
        }

        protected virtual string NoSilentSourceReason => "no snapshot and not logged in";

        public abstract Task<bool> EnsureLoggedInAsync();
        public abstract Task<BroadnetTraffic> ReadTrafficAsync();
        protected abstract Task<BroadnetTraffic> RefreshCoreAsync();
        internal abstract Task DetectOnceAsync(bool fromUserConfirm);

        protected virtual void ConfigureWindow(BroadnetLoginWindow window) { }
        protected virtual void OnUserConfirmedLogin() { _ = DetectOnceAsync(true); }

        protected BroadnetLoginWindow CreateLoginWindow()
        {
            BroadnetLoginWindow window = new BroadnetLoginWindow();
            ConfigureWindow(window);
            window.TraceHook = delegate(string msg) { WriteTrace(msg); };
            window.UserClosed += delegate { FinishWait(false, "已取消登录"); };
            window.LoginConfirmed += OnUserConfirmedLogin;
            return window;
        }

        protected async Task PrepareManualWindowAsync()
        {
            if (Window == null)
            {
                Window = CreateLoginWindow();
                // 始终允许任务栏切换；主窗口隐藏于托盘时居中屏幕显示，避免退回左上角层叠且找不到窗口。
                Window.ShowInTaskbar = true;
                Window owner = Application.Current != null ? Application.Current.MainWindow : null;
                if (owner != null && owner.IsVisible && owner.WindowState != WindowState.Minimized)
                {
                    Window.Owner = owner;
                    Window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                }
                else
                {
                    Window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                }
                SetStatus("正在初始化浏览器…");
                Window.Show();
                Window.Activate();
                WriteTrace("window shown");
                await Window.InitializeAsync(UserDataFolder);
                WriteTrace("webview2 initialized");
            }
            else
            {
                // 这个窗口可能是后台静默刷新建的（离屏、透明且 ShowInTaskbar=false），
                // 或此前主窗口可见时挂了 Owner、而后主窗口缩回了托盘。轮到人工登录时必须完整恢复。
                _silentWindowCreated = false;
                Window owner = Application.Current != null ? Application.Current.MainWindow : null;
                if (owner != null && owner.IsVisible) Window.Owner = owner;
                else if (Window.Owner != null && !Window.Owner.IsVisible) Window.Owner = null;
                Window.ShowInTaskbar = true;
                Window.Opacity = 1;
                if (!Window.IsVisible || Window.Left < -10000 || Window.Top < -10000)
                {
                    Window.Left = (SystemParameters.PrimaryScreenWidth - Window.Width) / 2;
                    Window.Top = (SystemParameters.PrimaryScreenHeight - Window.Height) / 2;
                }
                if (!Window.IsVisible) Window.Show();
                if (Window.WindowState == WindowState.Minimized) Window.WindowState = WindowState.Normal;
                Window.Activate();
                WriteTrace("silent window restored for manual login");
            }
        }

        protected async Task EnsureSilentWindowAsync()
        {
            if (Window != null) return;
            // 完全没 Show 过的窗口，WebView2 内核可能起不来。
            // 用 Opacity=0 + 屏幕外位置 Show 一次拿到真实 HWND，用户看不见，用完即 Hide。
            Window = CreateLoginWindow();
            _silentWindowCreated = true;
            Window.Opacity = 0;
            Window.ShowInTaskbar = false;
            Window.WindowStartupLocation = WindowStartupLocation.Manual;
            Window.Left = -32000;
            Window.Top = -32000;
            Window.Show();
            WriteTrace("silent: offscreen window shown");
            await Window.InitializeAsync(UserDataFolder);
            WriteTrace("silent: webview2 initialized (offscreen)");
        }

        protected void HideSilentWindowIfNeeded()
        {
            if (_silentWindowCreated && Window != null && Window.IsVisible)
            {
                try { Window.Hide(); } catch { }
            }
        }

        protected async Task ParkHiddenPageAsync()
        {
            if (Window == null || Window.IsVisible || Window.BrowserView.CoreWebView2 == null) return;
            try { await Window.EvaluateAsync(ParkPageScript); }
            catch { }
        }

        public async Task<bool> EnsureLoggedInSerializedAsync()
        {
            await _trafficGate.WaitAsync();
            try { return await EnsureLoggedInAsync(); }
            finally { _trafficGate.Release(); }
        }

        public async Task<BroadnetTraffic> EnsureAndReadTrafficAsync()
        {
            await _trafficGate.WaitAsync();
            try
            {
                if (IsLoggedIn)
                {
                    BroadnetTraffic refreshed = RecordQuery(await RefreshCoreAsync());
                    await ParkHiddenPageAsync();
                    return refreshed;
                }
                LastAttemptExpired = false;
                if (!await EnsureLoggedInAsync()) return null;
                BroadnetTraffic first = RecordQuery(await ReadTrafficAsync());
                await ParkHiddenPageAsync();
                return first;
            }
            finally { _trafficGate.Release(); }
        }

        public async Task<BroadnetTraffic> RefreshTrafficSilentlyAsync()
        {
            if (!CanRefreshSilently())
            {
                WriteTrace("silent: skip, " + NoSilentSourceReason);
                return null;
            }
            await _trafficGate.WaitAsync();
            try
            {
                BroadnetTraffic result = RecordQuery(await RefreshCoreAsync());
                await ParkHiddenPageAsync();
                return result;
            }
            finally { _trafficGate.Release(); }
        }

        protected BroadnetTraffic RecordQuery(BroadnetTraffic traffic)
        {
            bool success = traffic != null && traffic.Packages.Count > 0;
            RetrySnapshot = !success;
            LastAttemptExpired = History.Record(success, DateTimeOffset.UtcNow);
            if (LastAttemptExpired)
            {
                lock (Gate) { LoggedIn = false; _phone = string.Empty; }
                SetStatus("连续 " + TrafficSessionHistory.FailureLimit + " 次未读到余量，登录可能已过期");
            }
            return traffic;
        }

        protected void SetLoggedIn(string phone)
        {
            string value = phone ?? string.Empty;
            lock (Gate) { LoggedIn = true; _phone = value; }
            if (Window != null) Window.Phone = MaskPhone(value);
            SetStatus("已登录" + (value.Length > 0 ? " · " + MaskPhone(value) : string.Empty));
        }

        protected Task<bool> WaitForManualLoginAsync(bool requireVisibleWindow)
        {
            if (requireVisibleWindow && (Window == null || !Window.IsVisible))
                return Task.FromResult(false);
            TaskCompletionSource<bool> completion = new TaskCompletionSource<bool>();
            lock (Gate)
            {
                _loginCompletion = completion;
                Waiting = true;
            }
            PollTimer.Start();
            return completion.Task;
        }

        protected void FinishWait(bool success, string status)
        {
            SetStatus(status);
            TaskCompletionSource<bool> completion;
            lock (Gate)
            {
                if (!Waiting) return;
                Waiting = false;
                completion = _loginCompletion;
                _loginCompletion = null;
            }
            PollTimer.Stop();
            if (completion != null) completion.TrySetResult(success);
        }

        protected void SetStatus(string text)
        {
            string value = text ?? string.Empty;
            lock (Gate) _status = value;
            if (Window != null)
            {
                try { Window.Status = value; } catch { }
            }
        }

        public void Trace(string message) { WriteTrace(message); }

        protected void WriteTrace(string message)
        {
            string dir = string.IsNullOrEmpty(SnapshotPath)
                ? AppSettings.ConfigDirectory
                : Path.GetDirectoryName(SnapshotPath);
            if (string.IsNullOrEmpty(dir)) return;
            string path = Path.Combine(dir, PathPrefix + "-trace.log");
            RotatingFileLog.AppendLine(
                path,
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + message);
        }

        protected void WriteErrorLog(Exception ex)
        {
            string dir = string.IsNullOrEmpty(SnapshotPath)
                ? AppSettings.ConfigDirectory
                : Path.GetDirectoryName(SnapshotPath);
            if (string.IsNullOrEmpty(dir)) return;
            string path = Path.Combine(dir, PathPrefix + "-error.log");
            RotatingFileLog.AppendLine(
                path,
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + ex);
        }

        public void Shutdown()
        {
            PollTimer.Stop();
            if (Window != null)
            {
                try { Window.Destroy(); } catch { }
                Window = null;
            }
            FinishWait(false, "程序退出");
        }

        protected static string UnwrapJsonString(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            if (raw.StartsWith("\"", StringComparison.Ordinal) && raw.EndsWith("\"", StringComparison.Ordinal))
                return JsonSerializer.Deserialize<string>(raw) ?? string.Empty;
            return raw;
        }

        internal static string MaskPhone(string phone)
        {
            if (string.IsNullOrEmpty(phone)) return string.Empty;
            string digits = string.Empty;
            foreach (char c in phone)
                if (c >= '0' && c <= '9') digits += c;
            if (digits.Length < 7) return digits;
            return digits.Substring(0, 3) + "****" + digits.Substring(digits.Length - 4);
        }
    }
}
