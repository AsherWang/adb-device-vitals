using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using AdbDeviceVitals.Models;
using AdbDeviceVitals.Services;
using WF = System.Windows.Forms;

namespace AdbDeviceVitals
{
    /// <summary>
    /// Win11 设置风格：左侧自定义导航栏，右侧分组卡片，每行「图标 + 标题/说明 + 右侧控件」。
    /// 校验、设备列表与保存逻辑保持不变。
    /// </summary>
    public partial class SettingsWindow
    {
        private const int GwlStyle = -16;
        private const int WsMaximizeBox = 0x00010000;
        private const int WsMinimizeBox = 0x00020000;

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        private static readonly Brush Warning = MakeBrush(0x92, 0x40, 0x0E);
        private static readonly Brush OnlineBrush = MakeBrush(0x16, 0xA3, 0x4A);
        private static readonly Brush OfflineBrush = MakeBrush(0x9C, 0xA3, 0xAF);
        private static readonly Brush OfflineTextBrush = MakeBrush(0x6B, 0x72, 0x80);
        private static readonly Brush HintOkBrush = MakeBrush(0x16, 0xA3, 0x4A);
        private static readonly Brush HintWarnBrush = MakeBrush(0xD9, 0x77, 0x06);
        private static readonly Brush HintErrorBrush = MakeBrush(0xDC, 0x26, 0x26);
        private static readonly Brush BadgeNeutralBg = MakeBrush(0x0D, 0x00, 0x00, 0x00);
        private static readonly Brush BadgeNeutralFg = MakeBrush(0x61, 0x61, 0x61);
        private static readonly Brush BadgeWarnBg = MakeBrush(0x1A, 0xEA, 0x58, 0x0C);
        private static readonly Brush BadgeWarnFg = MakeBrush(0xC2, 0x41, 0x0C);

        private readonly AnomalyLog _anomalies;
        private readonly AdbClient _adb;
        private readonly CarrierDetector _carrierDetector;
        private readonly Func<Task> _checkForUpdates;
        private readonly string _logDirectory;
        private readonly Dictionary<string, TrafficCarrier> _detectedCarriers =
            new Dictionary<string, TrafficCarrier>(StringComparer.OrdinalIgnoreCase);
        // 主动添加式：受管设备是唯一真值，主列表只展示这些设备。
        private readonly List<ManagedDevice> _managed = new List<ManagedDevice>();
        private IList<AdbDevice> _onlineDevices = new List<AdbDevice>();
        private bool _loadingDevices;
        private bool _adbDirectoryEdited;
        private bool _devicesLoaded;

        /// <summary>主列表的一行：标题、详情、状态与界面展示属性。</summary>
        private sealed class ManagedDeviceRow
        {
            public ManagedDeviceRow(
                ManagedDevice device,
                string title,
                string status,
                string priorityBadge,
                string displayName,
                string serialBadge,
                bool isOnline,
                bool isActive,
                string onlineText,
                string metaText)
            {
                Device = device;
                Title = title;
                Status = status;
                PriorityBadge = priorityBadge;
                DisplayName = displayName;
                SerialBadge = serialBadge;
                IsOnline = isOnline;
                IsActive = isActive;
                ActiveBadgeVisibility = isActive ? Visibility.Visible : Visibility.Collapsed;
                OnlineText = onlineText;
                MetaText = metaText;
                OnlineDotBrush = isOnline ? OnlineBrush : OfflineBrush;
                OnlineTextBrush = isOnline ? OnlineBrush : OfflineTextBrush;
            }

            public ManagedDevice Device { get; private set; }
            public string Title { get; private set; }
            public string Status { get; private set; }
            public string PriorityBadge { get; private set; }
            public string DisplayName { get; private set; }
            public string SerialBadge { get; private set; }
            public bool IsOnline { get; private set; }
            public bool IsActive { get; private set; }
            public Visibility ActiveBadgeVisibility { get; private set; }
            public string OnlineText { get; private set; }
            public string MetaText { get; private set; }
            public Brush OnlineDotBrush { get; private set; }
            public Brush OnlineTextBrush { get; private set; }
        }

        public SettingsWindow(AdbClient adb, Func<Task> checkForUpdates)
            : this(adb, checkForUpdates, new AnomalyLog(new CsvLogger().LogDirectory)) { }

        internal SettingsWindow(AdbClient adb, Func<Task> checkForUpdates, AnomalyLog anomalies)
        {
            InitializeComponent();
            SourceInitialized += delegate
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    int style = GetWindowLong(hwnd, GwlStyle);
                    SetWindowLong(hwnd, GwlStyle, style & ~(WsMinimizeBox | WsMaximizeBox));
                }
            };
            StateChanged += delegate
            {
                if (WindowState != WindowState.Normal)
                    WindowState = WindowState.Normal;
            };
            _anomalies = anomalies;
            _logDirectory = new CsvLogger().LogDirectory;
            AnomalyList.ItemsSource = anomalies.Entries;
            var anomalyNotifier = _anomalies.Entries as INotifyCollectionChanged;
            if (anomalyNotifier != null)
            {
                anomalyNotifier.CollectionChanged += AnomalyEntries_CollectionChanged;
                Closed += delegate { anomalyNotifier.CollectionChanged -= AnomalyEntries_CollectionChanged; };
            }
            UpdateAnomalySummary();

            _adb = adb;
            _carrierDetector = new CarrierDetector(adb);
            _checkForUpdates = checkForUpdates;

            AdbDirectoryBox.Text = AppSettings.AdbDirectory;
            if (string.IsNullOrEmpty(AdbDirectoryBox.Text) && !string.IsNullOrEmpty(adb?.AdbPath))
                AdbDirectoryBox.Text = Path.GetDirectoryName(adb.AdbPath);
            AdbDirectoryBox.TextChanged += delegate
            {
                _adbDirectoryEdited = true;
                UpdateAdbPathHint();
            };
            UpdateAdbPathHint();

            RunAtStartupSwitch.IsChecked = AppSettings.RunAtStartup;
            AutoEnableUsbTetheringSwitch.IsChecked = AppSettings.AutoEnableUsbTethering;
            AutoRecoverUsbTetheringSwitch.IsChecked = AppSettings.AutoRecoverUsbTethering;
            AutoStartPcHotspotSwitch.IsChecked = AppSettings.AutoStartPcHotspot;
            SmsSyncEnabledSwitch.IsChecked = AppSettings.SmsSyncEnabled;
            SmsToastEnabledSwitch.IsChecked = AppSettings.SmsToastEnabled;
            SmsSenderFilterBox.Text = AppSettings.SmsSenderFilter;

            AboutVersionText.Text = "当前版本 " + UpdateChecker.CurrentVersionText;
            AboutConfigPathText.Text = AppSettings.ConfigFilePath;
            AboutLogPathText.Text = _logDirectory;

            foreach (ManagedDevice device in AppSettings.ManagedDeviceList) _managed.Add(device);
            RefreshManagedList();
        }

        private void AnomalyEntries_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            UpdateAnomalySummary();
        }

        private void UpdateAnomalySummary()
        {
            int count = _anomalies.Entries.Count;
            AnomalyCountText.Text = count + " 条记录";
            AnomalyCountBadge.Background = count > 0 ? BadgeWarnBg : BadgeNeutralBg;
            AnomalyCountText.Foreground = count > 0 ? BadgeWarnFg : BadgeNeutralFg;
        }

        private void UpdateAdbPathHint()
        {
            string directory = (AdbDirectoryBox.Text ?? string.Empty).Trim().Trim('"');
            if (directory.Length == 0)
            {
                if (_adb != null && _adb.IsAvailable)
                {
                    AdbPathHintDot.Fill = HintOkBrush;
                    AdbPathHintText.Foreground = BadgeNeutralFg;
                    AdbPathHintText.Text = "当前自动检测到：" + _adb.AdbPath;
                }
                else
                {
                    AdbPathHintDot.Fill = HintWarnBrush;
                    AdbPathHintText.Foreground = Warning;
                    AdbPathHintText.Text = "当前未找到 adb.exe，请指定 Android platform-tools 目录。";
                }
                return;
            }

            string candidate = Path.Combine(directory, "adb.exe");
            if (File.Exists(candidate))
            {
                AdbPathHintDot.Fill = HintOkBrush;
                AdbPathHintText.Foreground = BadgeNeutralFg;
                AdbPathHintText.Text = "已找到 adb.exe：" + candidate;
            }
            else
            {
                AdbPathHintDot.Fill = HintErrorBrush;
                AdbPathHintText.Foreground = HintErrorBrush;
                AdbPathHintText.Text = "所选目录中未找到 adb.exe，保存前请重新选择或恢复自动查找。";
            }
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            await ReloadDevicesAsync();
        }

        private void NavItem_Click(object sender, RoutedEventArgs e)
        {
            FrameworkElement item = sender as FrameworkElement;
            if (item == null) return;
            int index;
            if (!int.TryParse(Convert.ToString(item.Tag), out index)) return;
            Page1.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
            Page2.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
            Page3.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
            Page4.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
            SettingsPages.Visibility = index == 5 ? Visibility.Collapsed : Visibility.Visible;
            AnomalyPage.Visibility = index == 5 ? Visibility.Visible : Visibility.Collapsed;
            if (index == 5)
            {
                _anomalies.Maintain(DateTimeOffset.UtcNow);
                UpdateAnomalySummary();
            }
            else
            {
                SettingsPages.ScrollToTop();
            }
        }

        private async Task ReloadDevicesAsync()
        {
            if (_loadingDevices) return;
            _loadingDevices = true;
            RefreshDevicesButton.IsEnabled = false;
            try
            {
                IList<AdbDevice> devices = new List<AdbDevice>();
                string error = string.Empty;
                try
                {
                    if (_adb == null) error = "未检测到 ADB，无法读取设备列表。";
                    else if (!_adb.IsAvailable) error = "未找到 adb.exe，请先指定 ADB 目录并保存。";
                    else devices = await _adb.ListDevicesAsync();
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }

                // 顺带从 SIM 的 PLMN 自动识别每台设备的运营商（读不到不影响手选）。
                _detectedCarriers.Clear();
                List<Task> probes = new List<Task>();
                foreach (AdbDevice device in devices)
                {
                    if (!DeviceSelection.IsAuthorized(device)) continue;
                    probes.Add(ProbeCarrierAsync(device.Serial));
                }
                await Task.WhenAll(probes).ConfigureAwait(true);

                FillDeviceChoices(devices, error);
            }
            finally
            {
                RefreshDevicesButton.IsEnabled = true;
                _loadingDevices = false;
            }
        }

        private async Task ProbeCarrierAsync(string serial)
        {
            TrafficCarrier detected = await _carrierDetector.DetectAsync(serial).ConfigureAwait(true);
            lock (_detectedCarriers)
            {
                _detectedCarriers[serial] = detected;
            }
        }

        private void FillDeviceChoices(IList<AdbDevice> devices, string error)
        {
            _devicesLoaded = true;
            _onlineDevices = devices ?? new List<AdbDevice>();
            int unauthorized = 0;
            foreach (var device in _onlineDevices)
                if (!DeviceSelection.IsAuthorized(device)) unauthorized++;
            DeviceStatusText.Text = !string.IsNullOrEmpty(error) ? "读取设备列表失败：" + error
                : unauthorized > 0 ? unauthorized + " 台设备未授权，请在手机上允许 USB 调试" : string.Empty;
            DeviceStatusText.Foreground = Warning;
            DeviceStatusBanner.Visibility = string.IsNullOrEmpty(DeviceStatusText.Text)
                ? Visibility.Collapsed : Visibility.Visible;
            RefreshManagedList();
        }

        /// <summary>主列表只渲染 _managed：每台一行，显示型号/序列、配置与状态。</summary>
        private void RefreshManagedList()
        {
            string active = DeviceSelection.EffectiveSerial;
            object selected = ManagedDeviceListBox.SelectedItem;
            ManagedDeviceListBox.Items.Clear();

            UsbMeteredConnections metering = (Application.Current as App)?.UsbMetering as UsbMeteredConnections;
            int onlineCount = 0;

            // 按优先级数字升序展示（_managed 已排序）。
            foreach (ManagedDevice device in _managed)
            {
                string model = null;
                bool isOnline = false;
                foreach (AdbDevice online in _onlineDevices)
                {
                    if (!string.Equals(online.Serial, device.Serial, StringComparison.OrdinalIgnoreCase)) continue;
                    model = online.Model;
                    if (DeviceSelection.IsAuthorized(online)) isOnline = true;
                    break;
                }
                if (isOnline) onlineCount++;

                string displayName = string.IsNullOrEmpty(model) ? "Android 设备" : model;
                string serialBadge = DeviceSelection.ShortSerial(device.Serial);
                string priorityBadge = "P" + device.Priority.ToString(CultureInfo.InvariantCulture);
                bool isActive = isOnline && string.Equals(active, device.Serial, StringComparison.OrdinalIgnoreCase);
                string title = (isActive ? "✓ " : string.Empty) + priorityBadge + " · " + displayName + "（" + serialBadge + "）";

                string onlineText = isOnline ? "在线" : "未连接";
                string status = onlineText;
                if (device.MeteredOnUsb && metering != null)
                    status += " · " + metering.Status(device.Serial);

                string carrierText;
                if (device.Carrier != TrafficCarrier.None)
                {
                    carrierText = CarrierMapping.DisplayName(device.Carrier);
                }
                else
                {
                    TrafficCarrier detected;
                    lock (_detectedCarriers)
                        _detectedCarriers.TryGetValue(device.Serial, out detected);
                    carrierText = detected != TrafficCarrier.None
                        ? CarrierMapping.DisplayName(detected) + "（自动）"
                        : "运营商自动";
                }

                List<string> metaParts = new List<string>
                {
                    carrierText,
                    device.SlotText,
                    "阈值 " + device.RemainingThresholdG.ToString("0.##", CultureInfo.InvariantCulture) + " G"
                };
                if (device.MeteredOnUsb)
                    metaParts.Add(metering != null ? metering.Status(device.Serial) : "按流量计费");
                else
                    metaParts.Add("不限流");
                if (device.AutoScreenOff)
                    metaParts.Add("自动息屏");

                ManagedDeviceRow row = new ManagedDeviceRow(
                    device,
                    title,
                    status,
                    priorityBadge,
                    displayName,
                    serialBadge,
                    isOnline,
                    isActive,
                    onlineText,
                    string.Join(" · ", metaParts));

                ManagedDeviceListBox.Items.Add(row);
                if (selected is ManagedDeviceRow
                    && string.Equals(((ManagedDeviceRow)selected).Device.Serial, device.Serial, StringComparison.OrdinalIgnoreCase))
                    ManagedDeviceListBox.SelectedItem = row;
            }

            bool isEmpty = _managed.Count == 0;
            ManagedDeviceListBox.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;
            EmptyDevicePanel.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
            EmptyDeviceText.Text = isEmpty
                ? "点右上角「＋ 添加设备」从当前连接的手机里挑选。"
                : string.Empty;

            if (isEmpty)
                DeviceSummaryText.Text = "暂无受管手机 · 添加后自动参与监控与共享切换";
            else if (!_devicesLoaded)
                DeviceSummaryText.Text = "已添加 " + _managed.Count + " 台设备 · 正在检测在线状态…";
            else
                DeviceSummaryText.Text = "已添加 " + _managed.Count + " 台设备 · " + onlineCount + " 台在线";

            AddDeviceButton.IsEnabled = true;
        }

        private void AddDeviceButton_Click(object sender, RoutedEventArgs e)
        {
            List<string> existing = new List<string>();
            foreach (ManagedDevice device in _managed) existing.Add(device.Serial);
            // 新增优先级默认取现有最大值 + 1，避免和已添加设备撞优先级。
            int nextPriority = 1;
            foreach (ManagedDevice device in _managed) nextPriority = Math.Max(nextPriority, device.Priority + 1);

            DeviceEditorWindow editor = new DeviceEditorWindow(_carrierDetector, _onlineDevices,
                null, existing, TrafficCarrier.None, nextPriority);
            editor.Owner = this;
            if (editor.ShowDialog() != true || editor.Result == null) return;

            ManagedDevice added = editor.Result;
            _managed.Add(added);
            _managed.Sort(delegate(ManagedDevice a, ManagedDevice b) { return a.Priority.CompareTo(b.Priority); });
            RefreshManagedList();
        }

        private void EditManagedDevice_Click(object sender, RoutedEventArgs e)
        {
            Button button = sender as Button;
            ManagedDeviceRow row = button == null ? null : button.DataContext as ManagedDeviceRow;
            if (row == null) return;

            List<string> existing = new List<string>();
            foreach (ManagedDevice device in _managed) existing.Add(device.Serial);
            TrafficCarrier detected;
            lock (_detectedCarriers)
                _detectedCarriers.TryGetValue(row.Device.Serial, out detected);

            DeviceEditorWindow editor = new DeviceEditorWindow(_carrierDetector, _onlineDevices,
                row.Device, existing, detected);
            editor.Owner = this;
            if (editor.ShowDialog() != true) return;

            if (editor.Removed)
            {
                _managed.Remove(row.Device);
            }
            else if (editor.Result != null)
            {
                int index = _managed.IndexOf(row.Device);
                if (index >= 0) _managed[index] = editor.Result;
                _managed.Sort(delegate(ManagedDevice a, ManagedDevice b) { return a.Priority.CompareTo(b.Priority); });
            }
            RefreshManagedList();
        }

        private void OpenConfigFolderButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string path = AppSettings.ConfigFilePath;
                if (File.Exists(path))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"")
                    {
                        UseShellExecute = true
                    });
                    return;
                }
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    Process.Start(new ProcessStartInfo("explorer.exe", dir)
                    {
                        UseShellExecute = true
                    });
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法打开配置位置：" + ex.Message, "打开失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void OpenLogsFolderButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!Directory.Exists(_logDirectory)) Directory.CreateDirectory(_logDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe", _logDirectory)
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法打开日志目录：" + ex.Message, "打开失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
        {
            if (_checkForUpdates == null) return;
            CheckUpdatesButton.IsEnabled = false;
            try
            {
                await _checkForUpdates();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "检查更新", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                CheckUpdatesButton.IsEnabled = true;
            }
        }

        private async void RefreshDevicesButton_Click(object sender, RoutedEventArgs e)
        {
            await ReloadDevicesAsync();
        }

        private void BrowseButton_Click(object sender, RoutedEventArgs e)
        {
            using (WF.FolderBrowserDialog dialog = new WF.FolderBrowserDialog())
            {
                dialog.Description = "选择 Android platform-tools 目录";
                dialog.ShowNewFolderButton = false;
                if (Directory.Exists(AdbDirectoryBox.Text)) dialog.SelectedPath = AdbDirectoryBox.Text;
                if (dialog.ShowDialog() == WF.DialogResult.OK) AdbDirectoryBox.Text = dialog.SelectedPath;
            }
        }

        private void ClearAdbButton_Click(object sender, RoutedEventArgs e)
        {
            AdbDirectoryBox.Text = string.Empty;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            string directory = (AdbDirectoryBox.Text ?? string.Empty).Trim().Trim('"');
            if (!_adbDirectoryEdited) directory = AppSettings.AdbDirectory;
            if (directory.Length > 0 && !File.Exists(Path.Combine(directory, "adb.exe")))
            {
                MessageBox.Show(this, "所选目录中没有找到 adb.exe。", "ADB 目录无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 受管设备是唯一真值；旧的预设设备/优先级/运营商映射由 SettingsFile.Normalize 派生。
            foreach (ManagedDevice device in _managed)
            {
                if (!DeviceSelection.IsValidSerial(device.Serial))
                {
                    MessageBox.Show(this, "设备序列号不合法，请刷新列表后重新选择。", "设备无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            try
            {
                // 一次写入整份配置，避免逐个属性各写一遍文件、留下中间状态。
                AppSettings.Save(new SettingsData
                {
                    AdbDirectory = directory,
                    ManagedDevices = ManagedDeviceStore.Serialize(_managed),
                    AutoEnableUsbTethering = AutoEnableUsbTetheringSwitch.IsChecked == true,
                    AutoRecoverUsbTethering = AutoRecoverUsbTetheringSwitch.IsChecked == true,
                    AutoStartPcHotspot = AutoStartPcHotspotSwitch.IsChecked == true,
                    SmsSyncEnabled = SmsSyncEnabledSwitch.IsChecked == true,
                    SmsToastEnabled = SmsToastEnabledSwitch.IsChecked == true,
                    SmsSenderFilter = (SmsSenderFilterBox.Text ?? string.Empty).Trim(),
                    RunAtStartup = RunAtStartupSwitch.IsChecked == true,
                    LastUpdateCheckUtc = AppSettings.LastUpdateCheckUtc
                });
                DialogResult = true;
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法保存设置：" + ex.Message, "保存失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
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
    }
}
