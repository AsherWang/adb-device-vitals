using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AdbDeviceVitals.Controls;
using AdbDeviceVitals.Models;
using AdbDeviceVitals.Parsing;
using AdbDeviceVitals.Services;
using WF = System.Windows.Forms;

namespace AdbDeviceVitals
{
    /// <summary>
    /// Win11 设置风格的主面板。业务逻辑与旧的 WinForms MainForm 一致：
    /// 采集、CSV、告警、守护、热点、短信、更新检查都保留，只是换成 WPF 控件
    /// 与 async/await（后台任务完成后天然回到 UI 线程，不再需要 BeginInvoke）。
    /// </summary>
    public partial class MainWindow
    {
        private static readonly Brush Muted = MakeBrush(0x6E, 0x6E, 0x6E);
        private static readonly Brush Normal = MakeBrush(0x1A, 0x1A, 0x1A);
        private static readonly Brush Green = MakeBrush(0x15, 0x80, 0x3D);
        private static readonly Brush Orange = MakeBrush(0xB4, 0x53, 0x09);
        private static readonly Brush Red = MakeBrush(0xC4, 0x2B, 0x1C);
        private static readonly Brush BarOff = MakeBrush(0xD8, 0xD8, 0xD8);

        private static readonly Brush StatusNeutralDot = MakeBrush(0x8A, 0x8A, 0x8A);
        private static readonly Brush StatusNeutralFg = MakeBrush(0x55, 0x55, 0x55);
        private static readonly Brush StatusOnlineDot = MakeBrush(0x16, 0xA3, 0x4A);
        private static readonly Brush StatusWarnDot = MakeBrush(0xD9, 0x77, 0x06);
        private static readonly Brush StatusErrorDot = MakeBrush(0xDC, 0x26, 0x26);
        private static readonly Brush TempNormalFg = MakeBrush(0x66, 0x66, 0x66);
        private static readonly Brush IconChipNeutralFg = MakeBrush(0x4A, 0x4A, 0x4A);
        private static readonly Brush IconChipActiveFg = MakeBrush(0x00, 0x67, 0xC0);

        private enum StatusKind
        {
            Connecting,
            Online,
            Warning,
            Error
        }

        private readonly Dictionary<string, CardLabels> _cards = new Dictionary<string, CardLabels>();
        private readonly AdbClient _adb = new AdbClient();
        private readonly CarrierDetector _carrierDetector;
        private readonly DeviceMonitor _monitor;
        private readonly AnomalyLog _anomalies;
        private readonly CsvLogger _logger = new CsvLogger();
        private readonly SmsInboxService _smsService;
        private readonly TetherQuota _quota;
        private readonly SharingCoordinator _sharing;
        private readonly DispatcherTimer _timer;
        private readonly PublicIpService _publicIp = new PublicIpService();
        private readonly DispatcherTimer _publicIpTimer;
        private readonly DispatcherTimer _publicIpDebounce;
        private readonly DispatcherTimer _broadnetTimer;
        private readonly BroadnetSessionService _broadnet = new BroadnetSessionService();
        private readonly TelecomSessionService _telecom;
        // 当前生效的运营商服务：由「当前设备 → 运营商」映射决定，无映射时按广电兜底。
        private ICarrierTrafficService _trafficService;
        private TrafficCarrier _currentCarrier = TrafficCarrier.None;
        // 卡片当前读数归属的设备。异步读取完成后必须核对，
        // 否则「启动时先按广电读、随后识别出电信」这种竞态会把上一家的数据填进当前卡。
        private string _trafficDeviceSerial = string.Empty;
        private bool _broadnetAutoEnabled;
        // 设备 SIM 自动识别的运营商（仅内存，不写配置）。手动映射优先于此值。
        private TrafficCarrier _autoDetectedCarrier = TrafficCarrier.None;
        private string _autoDetectedSerial = string.Empty;
        private readonly CarrierTrafficCoordinator _trafficCoordinator;
        private bool _networkEventsSubscribed;

        private WF.NotifyIcon _tray;
        private SmsWindow _smsWindow;
        private bool _smsPollRunning;
        private bool _smsErrorNotified;
        private bool _backgroundStarted;
        private AutoScreenOffService _autoScreenOff;
        private bool _shutdownDone;
        private bool _polling;
        private bool _allowExit;
        private bool _deviceConnected;
        private bool _hasPolled;
        private bool _offlineNotified;
        private bool _needsDeviceChoice;
        private bool _updateCheckRunning;
        private bool _exitingForUpdate;
        private DateTime _lastLog = DateTime.MinValue;
        private DateTime _lastThermalAlert = DateTime.MinValue;
        private NetworkAddressChangedEventHandler _networkChangedHandler;
        private CancellationTokenSource _publicIpCancellation;
        private bool _publicIpQueryRunning;
        private string _publicIpv4 = "";
        private string _publicIpv6 = "";
        private DateTime _publicIpCheckedAt = DateTime.MinValue;
        private NetworkDetailsWindow _networkDetailsWindow;
        private BatteryDetailsWindow _batteryDetailsWindow;
        private BroadnetTrafficWindow _broadnetTrafficWindow;
        private readonly HashSet<TrafficCarrier> _detailsQueries = new();
        private BroadnetTraffic _lastBroadnetTraffic;
        private DateTime _broadnetCheckedAt = DateTime.MinValue;
        private DeviceSnapshot _lastSnapshot;

        public MainWindow()
        {
            InitializeComponent();
            _anomalies = new AnomalyLog(_logger.LogDirectory);
            _carrierDetector = new CarrierDetector(_adb);
            _telecom = new TelecomSessionService();
            _quota = new TetherQuota(AppSettings.ConfigDirectory);
            _trafficCoordinator = new CarrierTrafficCoordinator(_quota);
            _sharing = new SharingCoordinator(
                _adb,
                _quota,
                _anomalies,
                Notify,
                ApplyPcHotspotSnapshot,
                msg => ShowPcHotspotStatus(msg, Orange),
                () => PcHotspotSwitch.IsEnabled = false,
                () => SetConnectionStatus("手机在线 · USB 共享已开启 · 电脑无互联网", StatusKind.Warning));
            _monitor = new DeviceMonitor(_adb, _quota, _carrierDetector, _sharing.InternetWatchdog);
            _smsService = new SmsInboxService(_adb);
            _broadnet.Initialize(AppSettings.ConfigDirectory, CarrierMapping.CodeName(TrafficCarrier.Broadnet));
            _telecom.Initialize(AppSettings.ConfigDirectory, CarrierMapping.CodeName(TrafficCarrier.Telecom));
            SelectTrafficService();

            _cards["traffic"] = new CardLabels(CardTrafficValue, CardTrafficDetail);

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
            _timer.Tick += async delegate { await RefreshSnapshot(false); };

            // 出口 IP 与 ADB 采集解耦：低频轮询 + 网络地址变化后去抖 2 秒再查。
            _publicIpTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
            _publicIpTimer.Tick += delegate { _ = RefreshPublicIpAsync(); };
            _publicIpDebounce = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _publicIpDebounce.Tick += delegate { _publicIpDebounce.Stop(); _ = RefreshPublicIpAsync(); };
            // 两家运营商都要定时续期：只跟着"当前选中的那一家"刷，会导致另一家登录态过期。
            _broadnetTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
            _broadnetTimer.Tick += delegate { _ = RefreshAllTrafficSilentlyAsync(); };
            _networkChangedHandler = delegate
            {
                Dispatcher.InvokeAsync(delegate
                {
                    if (_shutdownDone) return;
                    _publicIpDebounce.Stop();
                    _publicIpDebounce.Start();
                });
            };

            Closing += OnClosing;
            // 按 Alt 会把焦点框画出来（见 App.RegisterFocusVisualPolicy）：构造后先清一次，
            // 窗口 Loaded 时由 App 的全局处理器再清一遍模板展开后的完整可视树。
            App.SuppressFocusVisuals(this);
            // 见 FixWindowBorderColor：Mica 自定义标题栏的顶部细边框是半透明的，
            // 且 DWM 会在窗口激活 / 最小化恢复时重新合成，所以这些时机都要重设一次。
            EventHandler refreshBorder = delegate { FixWindowBorderColor(); };
            SourceInitialized += refreshBorder;
            ContentRendered += refreshBorder;
            Activated += refreshBorder;
            Deactivated += refreshBorder;
            StateChanged += refreshBorder;
            // Alt 会让 DWM 重新合成边框，顺手再刷一次浅色边框，避免透明底色透出深色。
            PreviewKeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key == Key.System &&
                    (e.SystemKey == Key.LeftAlt || e.SystemKey == Key.RightAlt))
                    FixWindowBorderColor();
            };
            RefreshSmsPreview();
        }

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        /// <summary>
        /// ExtendsContentIntoTitleBar + Mica 时，DWM 在窗口最上沿保留的 1~2px 细边框是半透明的，
        /// 窗口背后有深色窗口或壁纸时会透出一条「黑线」，且随窗口激活 / 移动偶发。
        /// 把 DWMWA_BORDER_COLOR 显式刷成窗口底色（不透明浅灰），应用侧内容一行都不用改。
        /// 老系统不支持该属性时返回失败，直接忽略即可。
        /// </summary>
        private void FixWindowBorderColor()
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;
                int color = 0x00F3F3F3; // COLORREF 0x00BBGGRR，与浅色窗口背景一致
                DwmSetWindowAttribute(hwnd, 34, ref color, sizeof(int));
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        /// <summary>托盘、定时器与首次采集由 App 在启动完成后调用；测试可只构造窗口不启动后台。</summary>
        /// <param name="skipBroadnetAuto">自检模式：后台不自动驱动广电 WebView，交给自检链路独占。</param>
        public void StartBackgroundWork(bool skipBroadnetAuto = false)
        {
            if (_backgroundStarted) return;
            _backgroundStarted = true;
            if (!_networkEventsSubscribed)
            {
                NetworkChange.NetworkAddressChanged += _networkChangedHandler;
                Windows.Networking.Connectivity.NetworkInformation.NetworkStatusChanged += _sharing.OnNetworkStatusChanged;
                _networkEventsSubscribed = true;
            }
            _anomalies.Maintain(DateTimeOffset.UtcNow);
            _autoScreenOff = new AutoScreenOffService(_adb);
            CreateTray();

            string configError = AppSettings.LastError;
            if (configError.Length > 0)
                Notify("配置文件", "无法读取或写入配置文件，已临时使用默认设置：" + configError, WF.ToolTipIcon.Warning);

            _timer.Start();
            _publicIpTimer.Start();
            _broadnetAutoEnabled = !skipBroadnetAuto;
            if (_broadnetAutoEnabled) _broadnetTimer.Start();
            // 首次静默刷新挪到 StartInitialWork：等目标设备与运营商识别完成后再读，
            // 避免用默认广电服务读到旧快照，随后运营商切成电信时数据串卡。
            _ = RefreshPublicIpAsync();
            RefreshSmsPreview();
            StartInitialWork();
        }

        private async void StartInitialWork()
        {
            await RefreshSnapshot(true);
            // 此时 RefreshSnapshot 已完成 SIM 识别并选定服务；两家会话都刷一次，
            // 不依赖当前选中的运营商，也不因设备未连接而跳过。
            if (_broadnetAutoEnabled) await RefreshAllTrafficSilentlyAsync();
            if (_shutdownDone) return;
            _sharing.MarkInitialReady(_hasPolled);
            await CheckForUpdates(false);
        }

        private void CreateTray()
        {
            _tray = new WF.NotifyIcon { Text = "ADB Device Vitals" };
            try { _tray.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath); }
            catch { _tray.Icon = System.Drawing.SystemIcons.Application; }
            _tray.Visible = true;
            _tray.DoubleClick += delegate { RestoreWindow(); };

            WF.ContextMenuStrip menu = new WF.ContextMenuStrip();
            menu.Items.Add("显示面板", null, delegate { RestoreWindow(); });
            menu.Items.Add("立即刷新", null, async delegate { await RefreshSnapshot(true); });
            menu.Items.Add("近期短信", null, delegate { OpenSmsWindow(); });
            menu.Items.Add("复制最新验证码", null, delegate { CopyLatestSmsCode(); });
            menu.Items.Add("流量余量查询", null, delegate { _ = OpenBroadnetSafe(); });
            menu.Items.Add("打开日志目录", null, delegate { OpenLogDirectory(); });
            menu.Items.Add(new WF.ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { RequestExit(); });
            _tray.ContextMenuStrip = menu;
        }

        internal void RequestExit()
        {
            _allowExit = true;
            Application.Current.Shutdown();
        }

        public void RestoreWindow()
        {
            ShowInTaskbar = true;
            Show();
            WindowState = WindowState.Normal;
            Activate();
        }

        /// <summary>清理托盘、定时器与在途任务。App.OnExit 与关闭窗口都会调用，需幂等。</summary>
        public void Shutdown()
        {
            if (_shutdownDone) return;
            _shutdownDone = true;
            _autoScreenOff?.Dispose();
            _timer.Stop();
            _publicIpTimer.Stop();
            _publicIpDebounce.Stop();
            _broadnetTimer.Stop();
            if (_networkEventsSubscribed)
            {
                NetworkChange.NetworkAddressChanged -= _networkChangedHandler;
                Windows.Networking.Connectivity.NetworkInformation.NetworkStatusChanged -= _sharing.OnNetworkStatusChanged;
                _networkEventsSubscribed = false;
            }
            if (_publicIpCancellation != null)
            {
                _publicIpCancellation.Cancel();
                _publicIpCancellation.Dispose();
                _publicIpCancellation = null;
            }
            _sharing.Shutdown();
            if (_smsWindow != null)
            {
                try { _smsWindow.Close(); } catch { }
                _smsWindow = null;
            }
            if (_networkDetailsWindow != null)
            {
                try { _networkDetailsWindow.Close(); } catch { }
                _networkDetailsWindow = null;
            }
            if (_batteryDetailsWindow != null)
            {
                try { _batteryDetailsWindow.Close(); } catch { }
                _batteryDetailsWindow = null;
            }
            if (_broadnetTrafficWindow != null)
            {
                try { _broadnetTrafficWindow.Close(); } catch { }
                _broadnetTrafficWindow = null;
            }
            _broadnet.Shutdown();
            _telecom.Shutdown();
            DisposeTraySafe();
        }

        /// <summary>幂等隐藏并释放托盘图标；退出流程和全局未捕获异常路径共用，避免残留僵尸图标。</summary>
        internal void DisposeTraySafe()
        {
            WF.NotifyIcon tray = _tray;
            _tray = null;
            if (tray == null) return;
            try { tray.Visible = false; } catch { }
            try { tray.Dispose(); } catch { }
        }

        private void UpdateTrayTooltip()
        {
            WF.NotifyIcon tray = _tray;
            if (tray == null) return;
            string remain = _lastBroadnetTraffic != null ? BroadnetRemainSummary(_lastBroadnetTraffic) : string.Empty;
            string status = ConnectionStatus != null ? ConnectionStatus.Text : string.Empty;
            try
            {
                tray.Text = TrayTooltipFormatter.Format(_lastSnapshot, remain, status, 126);
            }
            catch (ArgumentOutOfRangeException)
            {
                try { tray.Text = TrayTooltipFormatter.Format(_lastSnapshot, remain, status, 62); }
                catch { }
            }
            catch { }
        }

        private void ConfigureChildWindow(Window child)
        {
            if (IsVisible && WindowState != WindowState.Minimized)
            {
                child.Owner = this;
                child.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                child.ShowInTaskbar = false;
            }
            else
            {
                child.Owner = null;
                child.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                child.ShowInTaskbar = true;
            }
        }

        private static void ActivateExistingWindow(Window child)
        {
            if (child.WindowState == WindowState.Minimized)
                child.WindowState = WindowState.Normal;
            child.Activate();
        }

        private void OnClosing(object sender, CancelEventArgs e)
        {
            if (!_allowExit)
            {
                e.Cancel = true;
                Hide();
                Notify("ADB Device Vitals", "程序仍在托盘中监控设备。", WF.ToolTipIcon.Info);
                return;
            }
            Shutdown();
        }

        /// <summary>
        /// 预设设备掉线后备用机接管、或预设设备回来后切回：提示一次，并让 USB 共享在
        /// 新设备上重新走一遍 Ensure。配置里的预设设备不动，所以原机回来能自动恢复。
        /// </summary>
        private void HandleDeviceSwitch(DeviceSnapshot snapshot)
        {
            if ((!snapshot.AutoSwitchedToFallback && !snapshot.SwitchedBackToPreferred)
                || string.IsNullOrEmpty(snapshot.SwitchFromSerial) || _quota.IsLow(snapshot.DeviceSerial)) return;
            string from = string.IsNullOrEmpty(snapshot.SwitchFromSerial)
                ? "原设备" : DeviceSelection.ShortSerial(snapshot.SwitchFromSerial);
            string to = DeviceSelection.ShortSerial(snapshot.DeviceSerial);
            _trafficService.Trace("device switch " + from + " -> " + to
                + (snapshot.SwitchedBackToPreferred ? " (back to preferred)" : " (failover)"));
            bool byPriority = AppSettings.DevicePriorityList.Count > 0;
            string title = snapshot.SwitchedBackToPreferred
                ? (byPriority ? "已切到高优先级设备" : "已切回预设设备")
                : "已自动切换设备";
            Notify(title,
                from + " → " + to + (AppSettings.AutoEnableUsbTethering
                    ? "，正在重新开启 USB 网络共享。" : "。"),
                WF.ToolTipIcon.Info);
        }

        /// <summary>
        /// 目标设备变了才读一次 SIM 识别运营商，避免每轮轮询都开 adb 进程。
        /// 已有手动映射时跳过（手动优先），识别不到保持 None（卡片提示去设置）。
        /// </summary>
        private async Task EnsureAutoCarrierAsync()
        {
            if (AppSettings.CurrentCarrier != TrafficCarrier.None) return;
            string serial = DeviceSelection.EffectiveSerial;
            if (serial.Length == 0) return;
            if (string.Equals(serial, _autoDetectedSerial, StringComparison.OrdinalIgnoreCase)) return;

            _autoDetectedSerial = serial;
            _carrierDetector.Invalidate(serial);
            // 设置页配置了卡槽时按该槽识别；否则自动探测活跃数据卡。
            ManagedDevice managed = AppSettings.CurrentManagedDevice;
            int slot = managed == null ? -1 : managed.Slot;
            _autoDetectedCarrier = await _carrierDetector.DetectAsync(serial, slot).ConfigureAwait(true);
        }

        private async Task RefreshSnapshot(bool force)
        {
            if (_polling) return;
            _polling = true;
            try
            {
                bool wasConnected = _deviceConnected;
                DeviceSnapshot snapshot = await _monitor.PollAsync(force);
                if (_shutdownDone) return;
                _sharing.Reconcile(snapshot, _hasPolled);
                HandleDeviceSwitch(snapshot);
                // 运营商跟着目标设备走：手动映射优先；没配时按设备 SIM 的 PLMN 自动识别。
                await EnsureAutoCarrierAsync();
                // 设备变了也要重建上下文：两台同运营商的手机不能沿用上一台读数。
                TrafficCarrier effective = EffectiveCarrier();
                string serial = DeviceSelection.EffectiveSerial;
                if (effective != _currentCarrier ||
                    !string.Equals(serial, _trafficDeviceSerial, StringComparison.OrdinalIgnoreCase))
                {
                    SelectTrafficService();
                }
                UpdateUi(snapshot);
                if (_hasPolled && snapshot.Connected && !wasConnected && BroadnetRemainValue.Text == "未连接")
                    ApplyBroadnetCard("暂无余量数据", "点击查看详情");
                // 设备从无到有时立刻补一次：拔线期间只在后台续期、不更新卡片，
                // 回来后不用等下一个 10 分钟周期就能把余量显示出来。
                if (_hasPolled && snapshot.Connected && !wasConnected && _broadnetAutoEnabled)
                    _ = RefreshAllTrafficSilentlyAsync();
                _hasPolled = true;
                if (snapshot.Connected && DateTime.Now - _lastLog >= TimeSpan.FromSeconds(10))
                {
                    _logger.Append(snapshot);
                    _lastLog = DateTime.Now;
                }
                _anomalies.Observe(snapshot, DateTimeOffset.UtcNow);
                CheckAlerts(snapshot);
                _sharing.CheckUsbTetherWatchdog(snapshot, _hasPolled);
                await _sharing.CheckUsbInternetAsync(snapshot, _hasPolled);
                if (_shutdownDone) return;
                _sharing.RefreshPcHotspotStatus(false, _hasPolled);
                PollSmsAsync(snapshot);
            }
            catch (Exception ex)
            {
                _anomalies.PollFailed(ex.Message, DateTimeOffset.UtcNow);
                // 底部状态行已移除；采集异常保留在顶部状态的悬停提示里，方便排障。
                SetConnectionStatus("采集失败", StatusKind.Error, ex.Message);
            }
            finally { _polling = false; }
        }

        private void UpdateUi(DeviceSnapshot s)
        {
            _lastSnapshot = s;
            _needsDeviceChoice = s.NeedsDeviceSelection;
            _deviceConnected = s.Connected;
            Cursor statusCursor = _needsDeviceChoice ? Cursors.Hand : Cursors.Arrow;
            ConnectionStatus.Cursor = statusCursor;
            ConnectionStatusHost.Cursor = statusCursor;
            UpdateNetworkDeviceHeader(s);
            if (!s.Connected)
            {
                ApplyBroadnetDisconnected();
                string offlineText = s.NeedsDeviceSelection
                    ? (s.PreferredSerialMissing ? "预设设备未连接 · 点此重新选择" : "检测到多台设备 · 点此指定")
                    : (string.IsNullOrWhiteSpace(s.Error) ? "设备未连接" : s.Error);
                SetConnectionStatus(offlineText, StatusKind.Warning);
                ApplySignal(GradeSignal(s));
                NetworkGenText.Text = string.Empty;
                NetworkGenText.Visibility = Visibility.Collapsed;
                CardBatteryValue.Text = "—";
                CardTemperatureValue.Text = "—";
                ApplyBatteryTemperatureStyle(s);
                SetCard("traffic", "↓ —", "↑ —");
                UpdateTrayTooltip();
                PushDetails();
                return;
            }

            bool paused = (AppSettings.AutoEnableUsbTethering || AppSettings.AutoRecoverUsbTethering)
                && _quota.IsLow(s.DeviceSerial);
            if (paused)
                SetConnectionStatus("余量低 · 自动共享暂停", StatusKind.Warning);
            else if (_sharing.HasConfirmedInternetFault(s))
                SetConnectionStatus("手机在线 · USB 共享已开启 · 电脑无互联网", StatusKind.Warning);
            else
                SetConnectionStatus("设备在线", StatusKind.Online);

            ApplySignal(GradeSignal(s));
            string genBadge = FormatNetworkBadge(s.NetworkType);
            NetworkGenText.Text = genBadge;
            NetworkGenText.Visibility = genBadge.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

            // 电池卡片常驻电量与温度两个结论；供电、电压、热状态、健康度、学习容量在 ⓘ 打开的电池详情弹窗。
            CardBatteryValue.Text = s.BatteryLevel.HasValue ? s.BatteryLevel.Value + "%" : "—";
            CardTemperatureValue.Text = BatteryFormat.Temperature(s.BatteryTemperatureC);
            ApplyBatteryTemperatureStyle(s);
            // 上下行速率并入「蜂窝网络」卡片；共享明细收进该卡右上角 ⓘ 打开的网络详情弹窗。
            // 界面按字节速率显示（KB/s、MB/s）；采集与 CSV 日志仍是 Mbps。
            SetCard("traffic", "↓ " + FormatSpeed(s.DownloadMbps), "↑ " + FormatSpeed(s.UploadMbps));
            UpdateTrayTooltip();
            PushDetails();
        }

        private void CheckAlerts(DeviceSnapshot s)
        {
            if (!s.Connected)
            {
                if (_sharing.IsUsbTetherRunning || _offlineNotified) return;
                Notify(s.NeedsDeviceSelection ? "需要选择设备" : "设备已断开", s.Error, WF.ToolTipIcon.Warning);
                _offlineNotified = true;
                return;
            }
            _offlineNotified = false;
            if (DateTime.Now - _lastThermalAlert < TimeSpan.FromMinutes(15)) return;
            if (s.BatteryHot)
            {
                Notify("手机温度过高", "电池温度为 " + s.BatteryTemperatureC.Value.ToString("0.0") + "°C", WF.ToolTipIcon.Error);
                _lastThermalAlert = DateTime.Now;
            }
            else if (s.ThermallyLimited)
            {
                Notify("系统触发热限制", "当前热状态：" + BatteryFormat.ThermalName(s.ThermalStatus), WF.ToolTipIcon.Warning);
                _lastThermalAlert = DateTime.Now;
            }
        }

        private void Notify(string title, string body, WF.ToolTipIcon icon)
        {
            if (_tray == null) return;
            _tray.BalloonTipTitle = title;
            _tray.BalloonTipText = body;
            _tray.BalloonTipIcon = icon;
            _tray.ShowBalloonTip(4000);
        }

        /// <summary>短信检查挂在每 2.5 秒的采集上，服务内部再节流到 10 秒；这里不 await。</summary>
        private async void PollSmsAsync(DeviceSnapshot snapshot)
        {
            if (!AppSettings.SmsSyncEnabled || !snapshot.Connected || _smsPollRunning) return;
            _smsPollRunning = true;
            try
            {
                SmsPollResult result = await _smsService.PollAsync(snapshot.DeviceSerial, true, DateTime.UtcNow);
                ApplySmsResult(result);
            }
            catch (Exception ex)
            {
                SetSmsPreview("短信监听失败：" + ex.Message, Orange);
            }
            finally { _smsPollRunning = false; }
        }

        private void ApplySmsResult(SmsPollResult result)
        {
            if (result.Error.Length > 0)
            {
                if (!_smsErrorNotified)
                {
                    Notify("短信同步", result.PermissionDenied
                        ? "手机拒绝了 ADB 读取短信的权限，原因见主窗口「近期短信」一行。"
                        : result.Error, WF.ToolTipIcon.Warning);
                    _smsErrorNotified = true;
                }
            }
            else
            {
                _smsErrorNotified = false;
                if (result.NewMessages.Count > 0)
                {
                    // 提醒里只放数量、发件人和「有没有验证码」，绝不拼正文或码值。
                    if (SmsSenderFilter.ShouldNotify(AppSettings.SmsSenderFilter, result.NewMessages))
                    {
                        SmsMessage first = result.NewMessages[0];
                        string title = "收到 " + result.NewMessages.Count + " 条新短信";
                        string text = result.NewMessages.Count == 1
                            ? "发件人 " + first.Address + "。"
                            : "来自 " + result.NewMessages.Count + " 条新消息。";
                        bool hasCode = false;
                        foreach (SmsMessage message in result.NewMessages)
                        {
                            if (SmsCodeExtractor.HasCode(message.Body)) { hasCode = true; break; }
                        }
                        text += hasCode
                            ? "含验证码，可用托盘菜单「复制最新验证码」。"
                            : "点击托盘菜单「近期短信」查看。";
                        bool shown = AppSettings.SmsToastEnabled && WindowsToastService.TryShow(title, text);
                        if (!shown) Notify(title, text, WF.ToolTipIcon.Info);
                    }
                    if (_smsWindow != null) _smsWindow.Reload();
                }
            }
            RefreshSmsPreview();
        }

        private void RefreshSmsPreview()
        {
            if (!AppSettings.SmsSyncEnabled)
            {
                CopySmsCodeButton.Visibility = Visibility.Collapsed;
                SetSmsPreview("短信同步已关闭（可在设置中开启）", Muted);
                return;
            }
            string error = _smsService.LastError;
            if (error.Length > 0)
            {
                CopySmsCodeButton.Visibility = Visibility.Collapsed;
                SetSmsPreview(error, Orange);
                return;
            }

            SmsMessage[] messages = _smsService.Snapshot();
            if (messages.Length == 0)
            {
                CopySmsCodeButton.Visibility = Visibility.Collapsed;
                SetSmsPreview(_smsService.IsListening
                    ? "监听中 · 本次运行期间暂无新短信"
                    : "正在建立监听基线…", Muted);
                return;
            }

            bool hasCopyableCode = false;
            for (int i = messages.Length - 1; i >= 0; i--)
            {
                if (SmsCodeExtractor.Extract(messages[i].Body).Length > 0)
                {
                    hasCopyableCode = true;
                    break;
                }
            }
            CopySmsCodeButton.Visibility = hasCopyableCode ? Visibility.Visible : Visibility.Collapsed;

            SmsMessage latest = messages[messages.Length - 1];
            string time = latest.ReceivedAt == DateTime.MinValue
                ? string.Empty : latest.ReceivedAt.ToString("HH:mm:ss") + "  ";
            // 主窗口属于「路过就能看见」的地方，永不显示正文；只说有没有验证码。
            string preview = SmsCodeExtractor.HasCode(latest.Body)
                ? "含验证码 · 正文已隐藏" : "正文已隐藏 · 打开列表后点「显示正文」查看";
            SetSmsPreview(time + latest.Address + "  ·  " + preview, Normal);
        }

        private void SetSmsPreview(string text, Brush brush)
        {
            SmsPreviewText.Text = text;
            SmsPreviewText.Foreground = brush;
        }

        private void OpenSmsWindow()
        {
            if (_smsWindow != null)
            {
                _smsWindow.Reload();
                ActivateExistingWindow(_smsWindow);
                return;
            }
            _smsWindow = new SmsWindow(
                delegate { return _smsService.Snapshot(); },
                delegate { _smsService.Clear(); RefreshSmsPreview(); });
            ConfigureChildWindow(_smsWindow);
            _smsWindow.Closed += delegate { _smsWindow = null; };
            _smsWindow.Show();
        }

        /// <summary>
        /// 根据当前目标设备的运营商映射选用流量服务并重建用量存储。
        /// 无映射时按广电兜底（老用户升级后不用重新设置），但卡片文案提示可去设置指定。
        /// 切换运营商时重置卡片与已读缓存，避免显示上一家的数据。
        /// </summary>
        /// <summary>生效运营商：手动映射优先；没配则用设备 SIM 自动识别的结果。</summary>
        private TrafficCarrier EffectiveCarrier()
        {
            TrafficCarrier manual = AppSettings.CurrentCarrier;
            return manual != TrafficCarrier.None ? manual : _autoDetectedCarrier;
        }

        private void SelectTrafficService()
        {
            TrafficCarrier carrier = EffectiveCarrier();
            _currentCarrier = carrier;
            _trafficService = carrier == TrafficCarrier.Telecom
                ? (ICarrierTrafficService)_telecom : _broadnet;
            _trafficDeviceSerial = DeviceSelection.EffectiveSerial;
            _lastBroadnetTraffic = null;
            ApplyBroadnetPrompt();
            // 详情窗现在用 tab 同时展示两家，切换运营商不再关闭它；内容由缓存按 tab 重填。
            if (_broadnetTrafficWindow != null && _broadnetTrafficWindow.IsVisible)
                ApplyTrafficWindow();
            _trafficService.Trace("service switched to " + CarrierMapping.CodeName(carrier)
                + " serial=" + (string.IsNullOrEmpty(_trafficDeviceSerial) ? "auto" : _trafficDeviceSerial));
        }

        /// <summary>当前余量卡的运营商显示名（无映射时提示去设置）。</summary>
        private string CarrierDisplayName()
        {
            return _currentCarrier == TrafficCarrier.None
                ? "设置设备运营商后查询" : CarrierMapping.DisplayName(_currentCarrier);
        }

        /// <summary>
        /// 异步读数回来后核对上下文：服务实例、运营商和目标设备都得还是发起时的那一个。
        /// 设备切换/识别完成都可能导致上下文变化，旧读数必须丢弃，不能落到新卡上。
        /// </summary>
        private bool IsTrafficContextCurrent(ICarrierTrafficService service, TrafficCarrier carrier, string serial)
        {
            return !_shutdownDone
                && ReferenceEquals(service, _trafficService)
                && carrier == _currentCarrier
                && string.Equals(serial, DeviceSelection.EffectiveSerial, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 广电套餐余量入口。没有登录态时由服务弹出 WebView 让用户自己登录，
        /// 检测到登录后窗口自动关闭；拿到登录态后从营业厅当前页读文本。
        /// 这一步只做「能不能拿到登录态 + 页面原文」的闭环，解析与展示留到后续迭代。
        /// </summary>
        /// <summary>仅供 --broadnet-selftest 自检调用：与主菜单完全同一条链路。</summary>
        internal void RunBroadnetSelfTest()
        {
            _ = OpenBroadnetSafe();
        }

        /// <summary>
        /// 仅供 --broadnet-traffic-test 自检：等登录态就绪后读一次套餐余量，
        /// 把结果格式化写进 trace，便于无人值守地验证提取链路。
        /// </summary>
        /// <summary>自检专用：只确保登录态，不读流量，避免与 OpenBroadnetAsync 并发操作 WebView2。</summary>
        internal async System.Threading.Tasks.Task RunBroadnetLoginOnlyAsync()
        {
            _broadnet.Trace("login-selftest: ensuring login");
            bool ok = await _broadnet.EnsureLoggedInSerializedAsync();
            _broadnet.Trace("login-selftest: result=" + ok);
        }

        internal async System.Threading.Tasks.Task RunBroadnetTrafficTestAsync()
        {
            _broadnet.Trace("traffic-selftest: waiting for login");
            for (int i = 0; i < 40 && !_broadnet.IsLoggedIn; i++)
                await System.Threading.Tasks.Task.Delay(1000);
            if (!_broadnet.IsLoggedIn)
            {
                _broadnet.Trace("traffic-selftest: NOT logged in, abort");
                return;
            }
            _broadnet.Trace("traffic-selftest: calling ReadTrafficAsync");
            BroadnetTraffic traffic = await _broadnet.ReadTrafficAsync();
            _broadnet.Trace("traffic-selftest: got traffic=" + (traffic == null ? "null" : traffic.Packages.Count + "pkgs"));
            ApplyBroadnetTraffic(traffic);
            _broadnet.Trace("traffic-selftest: " + FormatBroadnetTraffic(traffic).Replace("\n", " | "));
        }

        private async Task OpenBroadnetSafe()
        {
            _trafficService.Trace("menu click -> OpenBroadnet");
            try
            {
                await OpenBroadnetAsync();
            }
            catch (Exception ex)
            {
                _trafficService.Trace("OpenBroadnetAsync THREW: " + ex);
                Notify(CarrierDisplayName() + "流量查询", "出错：" + ex.Message, WF.ToolTipIcon.Error);
            }
        }

        private async Task OpenBroadnetAsync()
        {
            // 捕获发起时的上下文；WebView 人工登录可能持续很久，期间用户可能改设备/运营商。
            ICarrierTrafficService service = _trafficService;
            TrafficCarrier carrier = _currentCarrier;
            string serial = DeviceSelection.EffectiveSerial;
            BroadnetTraffic traffic = await service.EnsureAndReadTrafficAsync();
            if (!IsTrafficContextCurrent(service, carrier, serial))
            {
                service.Trace("discard stale read after device/carrier switch");
                return;
            }
            if (!service.IsLoggedIn)
            {
                ApplyBroadnetPrompt();
                Notify(CarrierDisplayName() + "流量查询", service.Status, WF.ToolTipIcon.Info);
                return;
            }
            // 已登录但没解析出套餐（站点风控 / 令牌临期 / 页面改版）：别把「暂无余量」写进
            // 卡片冲掉上次的有效读数，也别弹「没读到套餐余量」这种像是查询成功的通知。
            if (traffic == null || traffic.Packages.Count == 0)
            {
                service.Trace("manual query: logged in but no packages, keep last card value");
                Notify(CarrierDisplayName() + "流量查询",
                    "本次未读到套餐余量，将在下次查询时重试。",
                    WF.ToolTipIcon.Warning);
                return;
            }
            ApplyBroadnetTraffic(traffic);
            string summary = FormatBroadnetTraffic(traffic);
            if (!string.IsNullOrEmpty(summary)) Notify(CarrierDisplayName() + "套餐余量", summary, WF.ToolTipIcon.Info);
        }

        /// <summary>
        /// 每 10 分钟给广电和电信各做一次静默续期：与"当前选中哪台设备/哪家运营商"无关，
        /// 没选设备或设备拔线时照样跑，否则另一家的登录态会悄悄过期。两家服务各自有闸门，
        /// 这里串行调用，避免同时起两个离屏 WebView 抢资源。
        /// </summary>
        private async Task RefreshAllTrafficSilentlyAsync()
        {
            if (_shutdownDone) return;
            await RefreshOneTrafficSilentlyAsync(_broadnet);
            await RefreshOneTrafficSilentlyAsync(_telecom);
        }

        /// <summary>service 实例对应的运营商（两家服务都是长驻实例，可靠区分）。</summary>
        private TrafficCarrier CarrierOf(ICarrierTrafficService service)
        {
            if (ReferenceEquals(service, _telecom)) return TrafficCarrier.Telecom;
            if (ReferenceEquals(service, _broadnet)) return TrafficCarrier.Broadnet;
            return TrafficCarrier.None;
        }

        private async Task RefreshOneTrafficSilentlyAsync(ICarrierTrafficService service)
        {
            TrafficCarrier carrier = CarrierOf(service);
            string serial = DeviceSelection.EffectiveSerial;
            try
            {
                BroadnetTraffic traffic = await service.RefreshTrafficSilentlyAsync();
                // 设备切换竞态：读数回来时设备已经换了，丢弃，避免串到别的设备。
                if (!string.Equals(serial, DeviceSelection.EffectiveSerial, StringComparison.OrdinalIgnoreCase))
                {
                    // 会话属于运营商，切换设备只会使原卡片上下文失效，余量保护仍需接收读数。
                    _quota.Record(carrier, traffic);
                    service.Trace("silent: discard stale result after device switch");
                    return;
                }
                if (traffic == null || traffic.Packages.Count == 0)
                {
                    if (traffic != null && traffic.Packages.Count == 0)
                        service.Trace("silent: no packages resolved, keep last value");
                    else if (service.LastAttemptExpired)
                        service.Trace("silent refresh -> expired, card reset to prompt");
                    if (service.LastAttemptExpired) ClearExpiredTraffic(carrier);
                    else ApplyTrafficWindow();
                    return;
                }

                // 有效读数：两家都缓存 + 采样 + 统计（详情窗两个 tab 都要展示）。
                CacheTraffic(carrier, traffic);
                // 只有当前运营商 + 设备在线才更新主卡片；另一家只续期与喂 tab。
                if (carrier == _currentCarrier && ReferenceEquals(service, _trafficService)
                    && IsTrafficContextCurrent(service, carrier, serial) && _deviceConnected)
                {
                    ApplyBroadnetCardFromTraffic(traffic);
                }
                else
                {
                    service.Trace("silent keep-alive: cached " + CarrierMapping.CodeName(carrier)
                        + " for details tab, not current card");
                }
                ApplyTrafficWindow();
            }
            catch (Exception ex)
            {
                service.Trace("RefreshOneTrafficSilentlyAsync THREW: " + ex);
            }
        }

        private void ClearExpiredTraffic(TrafficCarrier carrier)
        {
            _trafficCoordinator.ClearCarrier(carrier);
            if (_deviceConnected && carrier == _currentCarrier) ApplyBroadnetPrompt();
            else ApplyTrafficWindow();
        }

        /// <summary>设备未连接/未选设备时的卡片状态：只标未连接，登录快照继续在后台续期。</summary>
        private void ApplyBroadnetDisconnected()
        {
            ApplyBroadnetCard("未连接", "设备未连接 · 后台继续续期登录态");
            BroadnetUsedValue.Text = string.Empty;
            _lastBroadnetTraffic = null;
            UpdateTrayTooltip();
        }

        /// <summary>登录态不可用时卡片回到初始提示，引导用户点击走人工登录。</summary>
        private void ApplyBroadnetPrompt()
        {
            ApplyBroadnetCard("暂无余量数据", "点击查看详情");
            BroadnetUsedValue.Text = string.Empty;
            _lastBroadnetTraffic = null;
            // 当前运营商登录态失效：清掉它的缓存，让对应 tab 回到空态；另一家不动。
            _trafficCoordinator.ClearCarrier(_currentCarrier);
            if (_broadnetTrafficWindow != null && _broadnetTrafficWindow.IsVisible)
                ApplyTrafficWindow();
            UpdateTrayTooltip();
        }

        /// <summary>把读到的套餐余量缓存到对应运营商，并写进主卡片、同步详情窗。</summary>
        private void ApplyBroadnetTraffic(BroadnetTraffic traffic)
        {
            if (traffic == null)
            {
                BroadnetRemainValue.Text = "读取失败";
                BroadnetBalanceValue.Text = "点击查看详情";
                BroadnetUsedValue.Text = string.Empty;
                return;
            }
            // 人工点击拿到的是当前运营商读数。
            CacheTraffic(_currentCarrier, traffic);
            ApplyBroadnetCardFromTraffic(traffic);
            ApplyTrafficWindow();
        }

        /// <summary>只把读数写进主卡片（当前运营商），不碰缓存。静默刷新与人工查询共用。</summary>
        private void ApplyBroadnetCardFromTraffic(BroadnetTraffic traffic)
        {
            _lastBroadnetTraffic = traffic;
            _broadnetCheckedAt = DateTime.Now;
            ApplyBroadnetCard(
                BroadnetRemainSummary(traffic),
                "话费 " + (string.IsNullOrEmpty(traffic.Balance) ? "—" : traffic.Balance + " 元"));
            BroadnetUsedValue.Text = string.IsNullOrEmpty(traffic.MonthlyUsed)
                ? string.Empty : "本月已用 " + traffic.MonthlyUsed;
            UpdateTrayTooltip();
        }

        /// <summary>
        /// 缓存某家运营商的有效读数：存 traffic、按该运营商采样落盘、算当月统计。
        /// 两家静默刷新都走这里，因此详情窗两个 tab 都能拿到数据与统计。
        /// </summary>
        private void CacheTraffic(TrafficCarrier carrier, BroadnetTraffic traffic)
        {
            _trafficCoordinator.CacheTraffic(carrier, traffic, msg => _trafficService.Trace(msg));
        }

        /// <summary>把两家缓存的读数与统计分别填进详情窗的两个 tab。</summary>
        private void ApplyTrafficWindow()
        {
            if (_broadnetTrafficWindow == null) return;
            _broadnetTrafficWindow.Apply(TrafficCarrier.Broadnet,
                _trafficCoordinator.GetCachedTraffic(TrafficCarrier.Broadnet),
                _trafficCoordinator.GetCachedStats(TrafficCarrier.Broadnet),
                _broadnet);
            _broadnetTrafficWindow.Apply(TrafficCarrier.Telecom,
                _trafficCoordinator.GetCachedTraffic(TrafficCarrier.Telecom),
                _trafficCoordinator.GetCachedStats(TrafficCarrier.Telecom),
                _telecom);
        }

        /// <summary>卡片主读数：只累计还能用的包，按 G 求和；显示成一行的「xx G」。</summary>
        internal static string BroadnetRemainSummary(BroadnetTraffic traffic)
        {
            return CarrierTrafficCoordinator.RemainSummary(traffic);
        }

        /// <summary>基础类型参数便于渲染测试用反射直接填样例文案。</summary>
        private void ApplyBroadnetCard(string remain, string balance)
        {
            BroadnetRemainValue.Text = remain;
            bool hasNumericReading = !string.IsNullOrEmpty(remain) && char.IsDigit(remain[0]);
            BroadnetRemainValue.FontSize = hasNumericReading ? 24 : 18.5;
            BroadnetRemainValue.Foreground = hasNumericReading ? Normal : StatusNeutralFg;
            BroadnetBalanceValue.Text = balance;
        }

        /// <summary>把套餐余量拼成气泡可读摘要：只留有剩余的包 + 话费，避免文本过长。</summary>
        private static string FormatBroadnetTraffic(BroadnetTraffic traffic)
        {
            return CarrierTrafficCoordinator.FormatBalloonSummary(traffic);
        }

        private void CopyLatestSmsCode()
        {
            SmsMessage[] messages = _smsService.Snapshot();
            for (int i = messages.Length - 1; i >= 0; i--)
            {
                string code = SmsCodeExtractor.Extract(messages[i].Body);
                if (code.Length == 0) continue;
                try
                {
                    Clipboard.SetText(code);
                    Notify("验证码已复制", "来自 " + messages[i].Address + "，已放入剪贴板。", WF.ToolTipIcon.Info);
                }
                catch (Exception ex)
                {
                    Notify("复制失败", ex.Message, WF.ToolTipIcon.Warning);
                }
                return;
            }
            Notify("没有可复制的验证码", "本次运行期间收到的短信里没有检测到验证码。", WF.ToolTipIcon.Info);
        }

        /// <summary>
        /// 出口 IP 独立于 ADB 采集：启动、网络地址变化、每 10 分钟各一次。
        /// 查询失败时保留上一次结果，避免离线时卡片来回闪烁。
        /// </summary>
        private async Task RefreshPublicIpAsync()
        {
            if (_publicIpQueryRunning || _shutdownDone) return;
            _publicIpQueryRunning = true;
            CancellationTokenSource source = new CancellationTokenSource();
            _publicIpCancellation = source;
            try
            {
                PublicIpResult result = await _publicIp.QueryAsync(source.Token);
                if (!source.IsCancellationRequested && !_shutdownDone)
                    ApplyPublicIp(result.Ipv4, result.Ipv6, result.CheckedAt);
            }
            catch (OperationCanceledException) { }
            catch { /* 离线或回显服务不可达：保留上一次结果 */ }
            finally
            {
                _publicIpQueryRunning = false;
                if (ReferenceEquals(_publicIpCancellation, source)) _publicIpCancellation = null;
                source.Dispose();
            }
        }

        /// <summary>参数是基础类型，便于渲染测试用反射直接填充样例地址。</summary>
        private void ApplyPublicIp(string ipv4, string ipv6, DateTime checkedAt)
        {
            _publicIpv4 = ipv4 ?? "";
            _publicIpv6 = ipv6 ?? "";
            _publicIpCheckedAt = checkedAt;
            PushDetails();
        }

        private void NetworkCard_MouseEnter(object sender, MouseEventArgs e)
        {
            NetworkInfoButton.Visibility = Visibility.Visible;
        }

        private void NetworkCard_MouseLeave(object sender, MouseEventArgs e)
        {
            NetworkInfoButton.Visibility = Visibility.Hidden;
        }

        private void BroadnetCard_MouseEnter(object sender, MouseEventArgs e)
        {
            BroadnetInfoButton.Visibility = Visibility.Visible;
        }

        private void BroadnetCard_MouseLeave(object sender, MouseEventArgs e)
        {
            BroadnetInfoButton.Visibility = Visibility.Hidden;
        }

        private void BatteryCard_MouseEnter(object sender, MouseEventArgs e)
        {
            BatteryInfoButton.Visibility = Visibility.Visible;
        }

        private void BatteryCard_MouseLeave(object sender, MouseEventArgs e)
        {
            BatteryInfoButton.Visibility = Visibility.Hidden;
        }

        private void NetworkInfo_Click(object sender, MouseButtonEventArgs e)
        {
            OpenNetworkDetails(false);
        }

        private void BroadnetCard_Click(object sender, MouseButtonEventArgs e)
        {
            if (_trafficService.IsLoggedIn && _lastBroadnetTraffic != null)
                _ = RefreshCarrierFromWindowAsync(CarrierOf(_trafficService), false);
            else
                OpenBroadnetTrafficDetails();
        }

        private void BroadnetInfo_Click(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            OpenBroadnetTrafficDetails();
        }

        private async Task RefreshCarrierFromWindowAsync(TrafficCarrier carrier, bool login)
        {
            if (carrier == TrafficCarrier.None || !_detailsQueries.Add(carrier)) return;
            ICarrierTrafficService service = carrier == TrafficCarrier.Telecom
                ? (ICarrierTrafficService)_telecom : _broadnet;
            string serial = DeviceSelection.EffectiveSerial;
            try
            {
                if (!login)
                {
                    await RefreshOneTrafficSilentlyAsync(service);
                    return;
                }
                service.Trace("details tab login -> " + CarrierMapping.CodeName(carrier));
                BroadnetTraffic traffic = await service.EnsureAndReadTrafficAsync();
                if (!string.Equals(serial, DeviceSelection.EffectiveSerial, StringComparison.OrdinalIgnoreCase))
                {
                    _quota.Record(carrier, traffic);
                    service.Trace("details refresh: discard stale result after device switch");
                    return;
                }
                if (traffic != null && traffic.Packages.Count > 0)
                {
                    CacheTraffic(carrier, traffic);
                    // 若刷的正是当前运营商，顺手更新主卡片。
                    if (carrier == _currentCarrier && ReferenceEquals(service, _trafficService))
                        ApplyBroadnetCardFromTraffic(traffic);
                }
                else if (service.LastAttemptExpired)
                {
                    ClearExpiredTraffic(carrier);
                    return;
                }
                ApplyTrafficWindow();
            }
            catch (Exception ex)
            {
                service.Trace("RefreshCarrierFromWindowAsync THREW: " + ex);
            }
            finally { _detailsQueries.Remove(carrier); }
        }

        /// <summary>第二张卡片的 ⓘ 打开套餐明细（广电 / 电信两个 tab）；重复点击只激活已有窗口。</summary>
        private void OpenBroadnetTrafficDetails()
        {
            if (_broadnetTrafficWindow != null && _broadnetTrafficWindow.IsVisible)
            {
                _broadnetTrafficWindow.SelectCarrier(_currentCarrier);
                ActivateExistingWindow(_broadnetTrafficWindow);
                return;
            }
            _broadnetTrafficWindow = new BroadnetTrafficWindow(
                c => _ = RefreshCarrierFromWindowAsync(c, false), _carrierDetector,
                c => _ = RefreshCarrierFromWindowAsync(c, true));
            _broadnetTrafficWindow.SetHistories(_broadnet.History, _telecom.History);
            _broadnetTrafficWindow.SetCarriers(
                CarrierMapping.DisplayName(TrafficCarrier.Broadnet),
                CarrierMapping.DisplayName(TrafficCarrier.Telecom));
            _broadnetTrafficWindow.SelectCarrier(_currentCarrier);
            ConfigureChildWindow(_broadnetTrafficWindow);
            _broadnetTrafficWindow.Closed += delegate { _broadnetTrafficWindow = null; };
            _broadnetTrafficWindow.Show();
            ApplyTrafficWindow();
        }

        private void BatteryInfo_Click(object sender, MouseButtonEventArgs e)
        {
            OpenBatteryDetails();
        }

        /// <summary>「蜂窝网络」卡片的 ⓘ 打开网络详情；需要时定位到网络共享分组。</summary>
        private void OpenNetworkDetails(bool focusTethering)
        {
            if (_networkDetailsWindow != null && _networkDetailsWindow.IsVisible)
            {
                ActivateExistingWindow(_networkDetailsWindow);
                if (focusTethering) _networkDetailsWindow.FocusTethering();
                return;
            }
            _networkDetailsWindow = new NetworkDetailsWindow();
            ConfigureChildWindow(_networkDetailsWindow);
            _networkDetailsWindow.Closed += delegate { _networkDetailsWindow = null; };
            _networkDetailsWindow.Show();
            PushDetails();
            if (focusTethering) _networkDetailsWindow.FocusTethering();
        }

        /// <summary>第三张卡片的 ⓘ 打开电池详情；重复点击只激活已有窗口。</summary>
        private void OpenBatteryDetails()
        {
            if (_batteryDetailsWindow != null && _batteryDetailsWindow.IsVisible)
            {
                ActivateExistingWindow(_batteryDetailsWindow);
                return;
            }
            _batteryDetailsWindow = new BatteryDetailsWindow();
            ConfigureChildWindow(_batteryDetailsWindow);
            _batteryDetailsWindow.Closed += delegate { _batteryDetailsWindow = null; };
            _batteryDetailsWindow.Show();
            PushDetails();
        }

        /// <summary>两个详情弹窗打开期间都跟随 2.5 秒采集和出口 IP 查询实时刷新。</summary>
        private void PushDetails()
        {
            if (_networkDetailsWindow != null && _networkDetailsWindow.IsVisible)
                _networkDetailsWindow.Apply(_lastSnapshot, _publicIpv4, _publicIpv6, _publicIpCheckedAt);
            if (_batteryDetailsWindow != null && _batteryDetailsWindow.IsVisible)
                _batteryDetailsWindow.Apply(_lastSnapshot);
        }

        private void UpdateNetworkDeviceHeader(DeviceSnapshot snapshot)
        {
            if (!snapshot.Connected)
            {
                NetworkDeviceHeader.Text = snapshot.NeedsDeviceSelection ? "待选择设备" : "设备未连接";
                return;
            }
            string device = string.IsNullOrWhiteSpace(snapshot.DeviceModel)
                ? snapshot.DeviceSerial : snapshot.DeviceModel;
            string carrier = _currentCarrier != TrafficCarrier.None
                && string.Equals(_trafficDeviceSerial, snapshot.DeviceSerial, StringComparison.OrdinalIgnoreCase)
                ? CarrierMapping.DisplayName(_currentCarrier) : snapshot.OperatorName;
            NetworkDeviceHeader.Text = (string.IsNullOrWhiteSpace(device) ? "当前设备" : device)
                + " · " + (string.IsNullOrWhiteSpace(carrier) ? "运营商未知" : carrier);
        }

        private void ApplySignal(SignalVerdict verdict)
        {
            System.Windows.Controls.Border[] bars =
            {
                SignalBar1, SignalBar2, SignalBar3, SignalBar4, SignalBar5
            };
            for (int i = 0; i < bars.Length; i++)
                bars[i].Background = i < verdict.Bars ? verdict.Brush : BarOff;
            SignalBarsPanel.ToolTip = verdict.Title;
        }

        private void SetConnectionStatus(string text, StatusKind kind, string tooltip = null)
        {
            ConnectionStatus.Text = text ?? string.Empty;
            ConnectionStatusHost.ToolTip = tooltip;
            ConnectionStatus.ToolTip = tooltip;
            switch (kind)
            {
                case StatusKind.Online:
                    ConnectionStatusDot.Fill = StatusOnlineDot;
                    ConnectionStatus.Foreground = Green;
                    break;
                case StatusKind.Warning:
                    ConnectionStatusDot.Fill = StatusWarnDot;
                    ConnectionStatus.Foreground = Orange;
                    break;
                case StatusKind.Error:
                    ConnectionStatusDot.Fill = StatusErrorDot;
                    ConnectionStatus.Foreground = Red;
                    break;
                default:
                    ConnectionStatusDot.Fill = StatusNeutralDot;
                    ConnectionStatus.Foreground = StatusNeutralFg;
                    break;
            }
        }

        private void ApplyBatteryTemperatureStyle(DeviceSnapshot snapshot)
        {
            if (snapshot == null || !snapshot.Connected || !snapshot.BatteryTemperatureC.HasValue)
            {
                CardTemperatureValue.Foreground = TempNormalFg;
                return;
            }
            if (snapshot.BatteryHot)
                CardTemperatureValue.Foreground = Red;
            else if (snapshot.BatteryTemperatureC.Value >= 40.0 || snapshot.ThermallyLimited)
                CardTemperatureValue.Foreground = Orange;
            else
                CardTemperatureValue.Foreground = TempNormalFg;
        }

        private static string FormatNetworkBadge(string networkType)
        {
            string value = (networkType ?? string.Empty).Trim();
            if (value.Length == 0 || string.Equals(value, "UNKNOWN", StringComparison.OrdinalIgnoreCase))
                return string.Empty;
            string upper = value.ToUpperInvariant();
            if (upper == "NR_SA") return "5G SA";
            if (upper == "NR_NSA") return "5G NSA";
            if (upper.StartsWith("NR", StringComparison.Ordinal)) return "5G";
            if (upper.StartsWith("LTE", StringComparison.Ordinal)) return "4G";
            return value;
        }

        /// <summary>
        /// 把 RSRP（有多强）与 SINR（有多干净）各映射到 0~4，取较差的一档，
        /// 避免「信号强但干扰大」被误判成好信号；缺一项时只看另一项。
        /// </summary>
        private static SignalVerdict GradeSignal(DeviceSnapshot s)
        {
            if (s == null || !s.Connected)
                return new SignalVerdict("设备未连接", Muted, 0);

            int? score = s.SignalScore;
            if (!score.HasValue) return new SignalVerdict("信号未知", Muted, 0);
            switch (score)
            {
                case 4: return new SignalVerdict("信号极好", Green, 5);
                case 3: return new SignalVerdict("信号良好", Green, 4);
                case 2: return new SignalVerdict("信号一般", Orange, 3);
                case 1: return new SignalVerdict("信号较弱", Red, 2);
                default: return new SignalVerdict("信号很差", Red, 1);
            }
        }

        private sealed class SignalVerdict
        {
            public readonly string Title;
            public readonly Brush Brush;
            public readonly int Bars;

            public SignalVerdict(string title, Brush brush, int bars)
            {
                Title = title;
                Brush = brush;
                Bars = bars;
            }
        }

        private void SetCard(string key, string value, string detail)
        {
            CardLabels card = _cards[key];
            card.Value.Text = value;
            card.Detail.Text = detail;
        }

        private void ApplyPcHotspotSnapshot(PcHotspotSnapshot snapshot)
        {
            if (!snapshot.Supported)
            {
                PcHotspotStateText.Text = "不可用";
                PcHotspotStateText.Foreground = Orange;
                PcHotspotIconGlyph.Foreground = IconChipNeutralFg;
                SetPcHotspotDetail(snapshot.Error, Muted);
                SyncPcHotspotSwitch(false, false);
                return;
            }

            bool on = snapshot.State == PcHotspotState.On;
            if (on)
            {
                PcHotspotStateText.Text = snapshot.CorrectUpstream ? "已开启" : "核对上游中";
                PcHotspotStateText.Foreground = snapshot.CorrectUpstream ? Green : Orange;
                PcHotspotIconGlyph.Foreground = snapshot.CorrectUpstream ? IconChipActiveFg : IconChipNeutralFg;
            }
            else if (snapshot.State == PcHotspotState.Off)
            {
                PcHotspotStateText.Text = "未开启";
                PcHotspotStateText.Foreground = StatusNeutralFg;
                PcHotspotIconGlyph.Foreground = IconChipNeutralFg;
            }
            else if (snapshot.State == PcHotspotState.Transitioning)
            {
                PcHotspotStateText.Text = "切换中";
                PcHotspotStateText.Foreground = Orange;
                PcHotspotIconGlyph.Foreground = IconChipNeutralFg;
            }
            else
            {
                PcHotspotStateText.Text = "状态未知";
                PcHotspotStateText.Foreground = Muted;
                PcHotspotIconGlyph.Foreground = IconChipNeutralFg;
            }

            List<string> parts = new List<string>();
            if (!string.IsNullOrEmpty(snapshot.Ssid)) parts.Add(snapshot.Ssid);
            if (on) parts.Add(snapshot.ClientCount + "/" + snapshot.MaxClientCount + " 台设备");
            if (!string.IsNullOrEmpty(snapshot.UpstreamName)) parts.Add("上游 " + snapshot.UpstreamName);
            else if (on) parts.Add("未能确认上游网卡");
            if (parts.Count == 0) parts.Add(on ? "已共享手机网络" : "未共享");
            SetPcHotspotDetail(string.Join("  ·  ", parts.ToArray()), Muted);
            SyncPcHotspotSwitch(true, on);
        }

        private void SetPcHotspotDetail(string text, Brush brush)
        {
            PcHotspotDetailText.Text = text;
            PcHotspotDetailText.Foreground = brush;
        }

        private void ShowPcHotspotStatus(string message, Brush brush)
        {
            SetPcHotspotDetail(message, brush);
        }

        private void SyncPcHotspotSwitch(bool supported, bool on)
        {
            PcHotspotSwitch.IsEnabled = supported && !_sharing.IsPcHotspotBusy;
            PcHotspotSwitch.IsChecked = supported && on;
        }

        private async void PcHotspotSwitch_Click(object sender, RoutedEventArgs e)
        {
            await _sharing.TogglePcHotspotFromUiAsync(PcHotspotSwitch.IsChecked == true, _hasPolled);
        }

        private async void RefreshNowButton_Click(object sender, RoutedEventArgs e)
        {
            if (_polling) return;
            RefreshNowButton.IsEnabled = false;
            try
            {
                await RefreshSnapshot(true);
            }
            finally
            {
                RefreshNowButton.IsEnabled = true;
            }
        }

        private void CopySmsCodeButton_Click(object sender, RoutedEventArgs e)
        {
            CopyLatestSmsCode();
        }

        private async void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            await OpenSettings();
        }

        private async void ConnectionStatus_Click(object sender, MouseButtonEventArgs e)
        {
            if (_needsDeviceChoice) await OpenSettings();
        }

        private void OpenSmsButton_Click(object sender, RoutedEventArgs e)
        {
            OpenSmsWindow();
        }

        private async Task OpenSettings()
        {
            // 允许程序运行期间手改 settings.json，打开设置时重新读一次。
            AppSettings.Reload();
            bool recoverBefore = AppSettings.AutoRecoverUsbTethering;
            bool smsBefore = AppSettings.SmsSyncEnabled;
            SettingsWindow dialog = new SettingsWindow(_adb, delegate { return CheckForUpdates(true); }, _anomalies);
            ConfigureChildWindow(dialog);
            bool? saved = dialog.ShowDialog();
            if (saved != true || _exitingForUpdate) return;
            if (!smsBefore && AppSettings.SmsSyncEnabled) _smsService.ResetBaseline();
            if (smsBefore && !AppSettings.SmsSyncEnabled) _smsErrorNotified = false;
            RefreshSmsPreview();
            _adb.ReloadPath();
            DeviceSelection.ResetActiveSerial(); // 设置里刚保存了新预设，清掉临时故障转移目标
            _carrierDetector.Invalidate(null); // 设置里可能换了设备/运营商，下轮重新识别
            _autoDetectedSerial = string.Empty;
            _sharing.ResetAfterSettingsSaved(!recoverBefore && AppSettings.AutoRecoverUsbTethering);
            await RefreshSnapshot(true);
        }

        private async Task CheckForUpdates(bool manual)
        {
            string path = Environment.ProcessPath ?? string.Empty;
            if (!manual && !UpdateChecker.ShouldCheckAutomatically(path)) return;
            if (!manual)
            {
                DateTime? last = AppSettings.LastUpdateCheckUtc;
                if (last.HasValue && DateTime.UtcNow - last.Value < TimeSpan.FromHours(24)) return;
            }
            if (_updateCheckRunning)
            {
                if (manual) MessageBox.Show("正在检查更新，请稍候。", "检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _updateCheckRunning = true;
            try
            {
                UpdateCheckResult result = await UpdateChecker.CheckAsync();
                if (_exitingForUpdate) return;
                if (!result.ReachedServer)
                {
                    if (manual) MessageBox.Show("检查更新失败：" + result.Error, "检查更新", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                AppSettings.LastUpdateCheckUtc = DateTime.UtcNow;
                if (!result.UpdateAvailable)
                {
                    if (manual) MessageBox.Show("当前已是最新版本 " + UpdateChecker.CurrentVersionText + "。", "检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                bool development = UpdateChecker.IsDevelopmentBuild(path);
                string prompt = development
                    ? "发现新版本 " + result.Tag + "。当前是开发目录中的程序，无法原地更新。是否打开发布页面？"
                    : "发现新版本 " + result.Tag + "，是否现在更新？";
                if (MessageBox.Show(prompt, "检查更新", MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes)
                    return;
                if (development)
                {
                    UpdateChecker.OpenReleasePage(result.ReleasePage);
                    return;
                }

                Notify("检查更新", "正在下载 " + result.Tag + "…", WF.ToolTipIcon.Info);
                try
                {
                    await UpdateChecker.PrepareReplacementAsync(result.Tag);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("更新失败：" + ex.Message + "\n将打开发布页面。", "检查更新", MessageBoxButton.OK, MessageBoxImage.Warning);
                    UpdateChecker.OpenReleasePage(result.ReleasePage);
                    return;
                }

                ExitForUpdate();
            }
            catch (Exception ex)
            {
                if (manual) MessageBox.Show("检查更新失败：" + ex.Message, "检查更新", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _updateCheckRunning = false;
            }
        }

        private void ExitForUpdate()
        {
            _exitingForUpdate = true;
            _allowExit = true;
            Application.Current.Shutdown();
        }

        private void OpenLogDirectory()
        {
            System.IO.Directory.CreateDirectory(_logger.LogDirectory);
            Process.Start(new ProcessStartInfo(_logger.LogDirectory) { UseShellExecute = true });
        }

        private static Brush MakeBrush(byte r, byte g, byte b)
        {
            return MakeBrush(0xFF, r, g, b);
        }

        private static Brush MakeBrush(byte a, byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            brush.Freeze();
            return brush;
        }

        /// <summary>界面按字节速率显示（KB / MB 以 1024 进制）；采集和 CSV 日志仍是 Mbps。</summary>
        private static string FormatSpeed(double mbps)
        {
            // Mbps 是采集侧由「字节差 / 秒 × 8 / 1e6」算出的，这里还原成字节 / 秒。
            double bytesPerSecond = mbps * 1000000.0 / 8.0;
            if (bytesPerSecond >= 1024.0 * 1024.0)
                return (bytesPerSecond / (1024.0 * 1024.0)).ToString("0.00", CultureInfo.InvariantCulture) + " MB/s";
            return (bytesPerSecond / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB/s";
        }

        // 电池字段的格式化统一放在 BatteryFormat（BatteryDetailsWindow.xaml.cs），
        // 温度告警与电池详情弹窗共用一份文案；手机侧共享状态的格式化在网络详情弹窗里。

        private sealed class CardLabels
        {
            public System.Windows.Controls.TextBlock Value { get; private set; }
            public System.Windows.Controls.TextBlock Detail { get; private set; }
            public CardLabels(System.Windows.Controls.TextBlock value, System.Windows.Controls.TextBlock detail)
            {
                Value = value;
                Detail = detail;
            }
        }
    }
}
