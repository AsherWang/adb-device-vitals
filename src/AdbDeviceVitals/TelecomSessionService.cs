using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AdbDeviceVitals.Services;

namespace AdbDeviceVitals
{
    /// <summary>
    /// 中国电信网上营业厅（189.cn）的流量查询服务。
    /// - 接口 URL 带一次性动态签名 zgk12BhG，只能拦截站点自己发出的响应；
    /// - 登录态在 cookie + localStorage，靠 cookie 快照与 WebView2 userDataFolder 持久化；
    /// - 业务接口：queryMobileUsageInfo.do（余量）、queryMobileBalance.do（话费）。
    /// </summary>
    internal sealed class TelecomSessionService : WebViewCarrierSessionService
    {
        internal const string LoginUrl = "https://www.189.cn/web/";

        private const string DetectScript = @"(function(){
  var b = document.body ? (document.body.innerText||'') : '';
  var url = location.href;
  var hasLogout = b.indexOf('退出登录')>=0;
  var hasBalance = /账户余额|余额/.test(b);
  var logged = hasLogout && hasBalance;
  var phone = (b.match(/1\d{2}\*{2,4}\d{3,4}/)||[])[0] || '';
  var anonymousHome = !hasLogout && (b.indexOf('欢迎你')>=0 ||
      /请登录|立即登录|短信登录|密码登录|登录注册/.test(b));
  var onLoginPage = /login|passport|signin|sso/i.test(url) || anonymousHome ? 1 : 0;
  var pageKind = /安全验证|拖动滑块|图形验证码|行为验证|访问受限|操作频繁|拒绝访问/.test(b) ? 'risk-control'
    : logged ? 'logged-in'
    : anonymousHome ? 'anonymous-home'
    : b.length < 40 ? 'blank-or-loading'
    : 'unknown';
  return JSON.stringify({logged: logged?1:0, phone: phone, url: url, onLoginPage: onLoginPage, pageKind: pageKind});
})()";

        private const string DumpScript = @"(function(){
  if(location.origin!=='https://www.189.cn') return '';
  var o={s:{},l:{}};
  try { for (var i=0;i<sessionStorage.length;i++){ var k=sessionStorage.key(i); if(k) o.s[k]=sessionStorage.getItem(k); } }
  catch(e){}
  try { for (var i=0;i<localStorage.length;i++){ var k=localStorage.key(i); if(k) o.l[k]=localStorage.getItem(k); } }
  catch(e){}
  return JSON.stringify(o);
})()";

        private const string TrafficExtractScript = @"(function(){
  var b = document.body ? (document.body.innerText||'') : '';
  var phone = (b.match(/1\d{2}\*{2,4}\d{3,4}/)||[])[0] || '';
  var balance = (b.match(/([\d.]+)\s*元\s*账户余额/)||[])[1] || '';
  var used = (b.match(/([\d.]+)\s*GB\s*已用通用流量/)||[])[1] || '';
  var remain = (b.match(/([\d.]+)\s*GB\s*剩余通用流量/)||[])[1] || '';
  var packages = [];
  if (remain) packages.push({name:'通用流量', used:used, remain:remain, total:'', unit:'G'});
  return JSON.stringify({phone:phone, balance:balance, spend:'', packages:packages});
})()";

        private static readonly string[] ApiPatterns =
            { "queryMobileUsageInfo", "queryMobileBalance" };

        private string _cookiesPath;

        internal TelecomSessionService() : base("telecom") { }

        protected override string DefaultPathPrefix => "telecom";
        protected override string DirectoryErrorLabel => "电信";
        protected override string NoSilentSourceReason => "no snapshot / login / user data folder";

        protected override void OnInitialized(string configDirectory)
        {
            _cookiesPath = Path.Combine(configDirectory, PathPrefix + "-cookies.json");
        }

        public override bool HasSnapshot
        {
            get
            {
                if (string.IsNullOrEmpty(SnapshotPath)) return false;
                return File.Exists(SnapshotPath)
                    || (!string.IsNullOrEmpty(_cookiesPath) && File.Exists(_cookiesPath));
            }
        }

        protected override bool CanRefreshSilently()
        {
            bool hasUserData = !string.IsNullOrEmpty(UserDataFolder) && Directory.Exists(UserDataFolder);
            return HasSnapshot || IsLoggedIn || hasUserData;
        }

        protected override void ConfigureWindow(BroadnetLoginWindow window)
        {
            window.ApiKeyPatterns = ApiPatterns;
            window.UseTelecomTitle();
        }

        protected override void OnUserConfirmedLogin()
        {
            if (Waiting) _ = DetectOnceAsync(true);
        }

        public override async Task<bool> EnsureLoggedInAsync()
        {
            if (IsLoggedIn) return true;
            if (string.IsNullOrEmpty(UserDataFolder))
            {
                SetStatus("电信目录不可用，无法打开登录页");
                return false;
            }
            try
            {
                WriteTrace("EnsureLoggedIn start");
                SawManualLoginPage = false;
                await PrepareManualWindowAsync();

                SetStatus("正在打开电信网上营业厅…");
                WriteTrace("navigating " + LoginUrl);
                bool navigated = await Window.NavigateAndWaitAsync(LoginUrl);
                WriteTrace("navigation done=" + (navigated ? "1" : "0"));

                bool restored = await RestoreSnapshotAsync();
                WriteTrace("snapshot restored=" + restored);
                if (restored)
                {
                    Window.BeginApiCapture();
                    await Window.NavigateAndWaitAsync(LoginUrl + "?_t=" + DateTime.UtcNow.Ticks);
                    for (int i = 0; i < 12 && Window.GetApiBody("queryMobileUsageInfo") == null; i++)
                        await Task.Delay(500);
                    bool apiOk = HasValidTrafficData();
                    Detection check = ParseDetection(await Window.EvaluateAsync(DetectScript));
                    bool logged = apiOk || check.Logged;
                    WriteTrace("restored check logged=" + (check.Logged ? "1" : "0")
                        + " api=" + (apiOk ? "1" : "0") + " onLoginPage=" + (check.OnLoginPage ? "1" : "0")
                        + " page=" + (string.IsNullOrEmpty(check.PageKind) ? "?" : check.PageKind)
                        + " url=" + TraceUrl(check.Url));
                    if (logged)
                    {
                        SetLoggedIn(check.Phone);
                        Window.Hide();
                        WriteTrace("restored login valid (api or dom), skip manual login");
                        return true;
                    }
                    if (check.OnLoginPage)
                    {
                        SawManualLoginPage = true;
                        SetStatus("未能恢复登录，请在窗口中确认电信登录状态");
                    }
                    else
                    {
                        WriteTrace("restored not ready, keep snapshot for manual confirm");
                        SetStatus("请在窗口中确认电信登录态");
                    }
                }
                else
                {
                    SetStatus("请在窗口中登录 189.cn");
                }

                Window.BeginApiCapture();
                return await WaitForManualLoginAsync(requireVisibleWindow: true);
            }
            catch (Exception ex)
            {
                WriteTrace("ERROR " + ex);
                WriteErrorLog(ex);
                SetStatus("打开电信登录页失败：" + ex.GetType().Name + ": " + ex.Message);
                FinishWait(false, Status);
                return false;
            }
        }

        protected override async Task<BroadnetTraffic> RefreshCoreAsync()
        {
            try
            {
                WriteTrace("silent: begin, hasSnapshot=" + HasSnapshot + " logged=" + IsLoggedIn);
                await EnsureSilentWindowAsync();

                if (!IsLoggedIn || (RetrySnapshot && HasSnapshot))
                {
                    await Window.NavigateAndWaitAsync(LoginUrl);
                    await RestoreSnapshotAsync();
                }

                string freshUrl = LoginUrl + "?_t=" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
                Window.BeginApiCapture();
                bool navigated = await Window.NavigateAndWaitAsync(freshUrl);
                for (int i = 0; i < 12 && Window.GetApiBody("queryMobileUsageInfo") == null; i++)
                    await Task.Delay(500);
                bool apiOk = HasValidTrafficData();
                Detection check = ParseDetection(await Window.EvaluateAsync(DetectScript));
                bool logged = apiOk || check.Logged;
                WriteTrace("silent: check logged=" + (check.Logged ? "1" : "0")
                    + " api=" + (apiOk ? "1" : "0") + " onLoginPage=" + (check.OnLoginPage ? "1" : "0")
                    + " page=" + (string.IsNullOrEmpty(check.PageKind) ? "?" : check.PageKind)
                    + " url=" + TraceUrl(check.Url)
                    + " navigated=" + (navigated ? "1" : "0"));
                if (!logged || (!navigated && !apiOk))
                {
                    Window.EndApiCapture();
                    if (!navigated || !check.OnLoginPage)
                    {
                        WriteTrace("silent: not ready or not on login page, keep snapshot for retry");
                        return null;
                    }
                    WriteTrace("silent: login unavailable");
                    return null;
                }

                SetLoggedIn(check.Phone);
                await SaveSnapshotAsync();

                BroadnetTraffic traffic = await ReadTrafficAsync();
                WriteTrace("silent: result=" + (traffic == null ? "null" : traffic.Packages.Count + "pkgs"));
                return traffic;
            }
            catch (Exception ex)
            {
                WriteTrace("silent ERR " + ex);
                WriteErrorLog(ex);
                try { Window?.EndApiCapture(); } catch { }
                return null;
            }
            finally
            {
                HideSilentWindowIfNeeded();
            }
        }

        internal override async Task DetectOnceAsync(bool fromUserConfirm)
        {
            if (Window == null || Window.BrowserView.CoreWebView2 == null) return;
            try
            {
                Detection detection = ParseDetection(await Window.EvaluateAsync(DetectScript));
                if (detection.Logged != LastLoggedForTrace || fromUserConfirm)
                {
                    LastLoggedForTrace = detection.Logged;
                    WriteTrace("detect logged=" + (detection.Logged ? "1" : "0")
                        + " page=" + (string.IsNullOrEmpty(detection.PageKind) ? "?" : detection.PageKind)
                        + " url=" + TraceUrl(detection.Url));
                }
                if (!detection.Logged)
                {
                    if (Waiting && detection.OnLoginPage) SawManualLoginPage = true;
                    if (fromUserConfirm) SetStatus("还没检测到登录态，请完成登录后重试");
                    return;
                }
                if (Waiting && SawManualLoginPage)
                {
                    History.Reauthenticated();
                    SawManualLoginPage = false;
                }
                await SaveSnapshotAsync();
                SetLoggedIn(detection.Phone);
                PollTimer.Stop();
                Window.Hide();
                FinishWait(true, Status);
            }
            catch (Exception ex)
            {
                if (fromUserConfirm) SetStatus("检测登录态失败：" + ex.Message);
            }
        }

        private bool HasValidTrafficData()
        {
            string usage = Window.GetApiBody("queryMobileUsageInfo");
            if (usage == null) return false;
            BroadnetTraffic parsed = TelecomTrafficParser.ParseUsage(usage, Window.GetApiBody("queryMobileBalance"));
            return parsed != null && parsed.Packages.Count > 0;
        }

        public override async Task<BroadnetTraffic> ReadTrafficAsync()
        {
            if (!IsLoggedIn || Window == null || Window.BrowserView.CoreWebView2 == null) return null;
            try
            {
                string usageBody = Window.GetApiBody("queryMobileUsageInfo");
                string balanceBody = Window.GetApiBody("queryMobileBalance");
                WriteTrace("traffic: cached usage=" + (usageBody == null ? "null" : usageBody.Length + "B")
                    + " balance=" + (balanceBody == null ? "null" : balanceBody.Length + "B"));
                BroadnetTraffic api = TelecomTrafficParser.ParseUsage(usageBody, balanceBody);
                if (api == null || api.Packages.Count == 0)
                {
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        WriteTrace("traffic: cached body invalid, re-navigate attempt=" + (attempt + 1));
                        Window.BeginApiCapture();
                        await Window.NavigateAndWaitAsync(LoginUrl + "?_t=" + DateTime.UtcNow.Ticks);
                        for (int i = 0; i < 10; i++)
                        {
                            if (HasValidTrafficData()) break;
                            await Task.Delay(500);
                        }
                        usageBody = Window.GetApiBody("queryMobileUsageInfo");
                        balanceBody = Window.GetApiBody("queryMobileBalance");
                        Window.EndApiCapture();
                        api = TelecomTrafficParser.ParseUsage(usageBody, balanceBody);
                        if (api != null && api.Packages.Count > 0) break;
                    }
                }
                if (api != null && api.Packages.Count > 0)
                {
                    WriteTrace("traffic via API: " + api.Packages.Count + " packages, balance=" + api.Balance
                        + ", used=" + api.MonthlyUsed);
                    return api;
                }
                WriteTrace("API unavailable, fallback to DOM");
                Window.EndApiCapture();
                BroadnetTraffic traffic = TelecomTrafficParser.ParseDom(await Window.EvaluateAsync(TrafficExtractScript));
                WriteTrace(traffic == null ? "traffic DOM parse returned null"
                    : "traffic via DOM: " + traffic.Packages.Count + " packages");
                return traffic;
            }
            catch (Exception ex)
            {
                WriteTrace("ReadTrafficAsync ERROR " + ex);
                try
                {
                    Window.EndApiCapture();
                    return TelecomTrafficParser.ParseDom(await Window.EvaluateAsync(TrafficExtractScript));
                }
                catch { return null; }
            }
        }

        private static string TraceUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return "-";
            try
            {
                if (Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
                    return uri.GetLeftPart(UriPartial.Path);
            }
            catch { }
            return url.Length > 120 ? url.Substring(0, 120) : url;
        }

        private static Detection ParseDetection(string raw)
        {
            Detection result = new Detection();
            if (string.IsNullOrWhiteSpace(raw)) return result;
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(UnwrapJsonString(raw)))
                {
                    JsonElement root = doc.RootElement;
                    if (root.TryGetProperty("logged", out JsonElement value)) result.Logged = value.GetInt32() != 0;
                    if (root.TryGetProperty("phone", out value)) result.Phone = value.GetString() ?? string.Empty;
                    if (root.TryGetProperty("onLoginPage", out value)) result.OnLoginPage = value.GetInt32() != 0;
                    if (root.TryGetProperty("url", out value)) result.Url = value.GetString() ?? string.Empty;
                    if (root.TryGetProperty("pageKind", out value)) result.PageKind = value.GetString() ?? string.Empty;
                }
            }
            catch { }
            return result;
        }

        private sealed class Detection
        {
            internal bool Logged;
            internal bool OnLoginPage;
            internal string Phone = string.Empty;
            internal string Url = string.Empty;
            internal string PageKind = string.Empty;
        }

        private async Task<bool> RestoreSnapshotAsync()
        {
            if (!string.IsNullOrEmpty(_cookiesPath) && File.Exists(_cookiesPath) && Window != null)
            {
                try
                {
                    string cookieJson = ProtectedSnapshotStore.ReadText(_cookiesPath);
                    if (!string.IsNullOrEmpty(cookieJson))
                    {
                        int n = Window.RestoreCookies(cookieJson);
                        WriteTrace("cookies restored=" + n);
                    }
                }
                catch (Exception ex) { WriteTrace("cookies restore ERR " + ex.Message); }
            }
            if (string.IsNullOrEmpty(SnapshotPath) || !File.Exists(SnapshotPath)) return false;
            try
            {
                string json = ProtectedSnapshotStore.ReadText(SnapshotPath);
                if (string.IsNullOrEmpty(json)) return false;
                using (JsonDocument doc = JsonDocument.Parse(json))
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
                string script = @"(function(){if(location.origin!=='https://www.189.cn')return 0;var d=" + json +
                    @";try{if(d.s)for(var k in d.s)sessionStorage.setItem(k,d.s[k]);}catch(e){}" +
                    @"try{if(d.l)for(var k in d.l)localStorage.setItem(k,d.l[k]);}catch(e){}return 1;})()";
                return await Window.EvaluateAsync(script) == "1";
            }
            catch { return false; }
        }

        private async Task SaveSnapshotAsync()
        {
            if (string.IsNullOrEmpty(SnapshotPath)) return;
            try
            {
                Detection page = ParseDetection(await Window.EvaluateAsync(DetectScript));
                if (page.PageKind == "anonymous-home")
                {
                    WriteTrace("snapshot save skipped: page=anonymous-home (keep last good snapshot)");
                    return;
                }
            }
            catch { }
            try
            {
                string raw = await Window.EvaluateAsync(DumpScript);
                string json = UnwrapJsonString(raw ?? string.Empty);
                if (json.Length == 0) return;
                ProtectedSnapshotStore.WriteText(SnapshotPath, json);
            }
            catch { }
            try
            {
                string cookieJson = await Window.GetCookiesJsonAsync(LoginUrl);
                if (!string.IsNullOrEmpty(cookieJson))
                {
                    ProtectedSnapshotStore.WriteText(_cookiesPath, cookieJson);
                    WriteTrace("cookies saved=" + cookieJson.Length + "B");
                }
            }
            catch (Exception ex) { WriteTrace("cookies save ERR " + ex.Message); }
        }
    }
}
