using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AdbDeviceVitals;
using AdbDeviceVitals.Models;
using AdbDeviceVitals.Services;

/// <summary>
/// WPF 版渲染冒烟：在真实的 Application.Run 消息循环里构造三个窗口并注入样例数据。
/// Mica 背景由 DWM 绘制，RenderTargetBitmap 只能拿到 WPF 可视树（会截成黑图），
/// 因此窗口放到屏幕内、置顶后用 CopyFromScreen 截真实画面。
/// </summary>
internal static class RenderSmokeTest
{
    private static string[] _args;
    private static int _result = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr handle, out RECT rectangle);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte virtualKey, byte scanCode, int flags, int extraInfo);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(int flags, int dx, int dy, int data, int extraInfo);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length < 5) return 2;
        _args = args;
        App application = new App();
        application.InitializeComponent();
        application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        application.Startup += OnStartup;
        application.Run();
        return _result;
    }

    private static void OnStartup(object sender, StartupEventArgs e)
    {
        try
        {
            RenderMainWindow(_args[0]);
            RenderSettings(_args[1]);
            RenderSms(_args[2]);
            RenderNetworkDetails(_args[3]);
            if (_args.Length > 6) RenderBatteryDetails(_args[6]);
            // 广电详情窗：必须注入带套餐行的数据，覆盖 DataTemplate 的绑定（曾因
            // Run.Text 默认 TwoWay 绑到只读属性抛 XamlParseException，窗口卡死）。
            if (_args.Length > 7) RenderBroadnetDetails(_args[7]);
            // 设置页「ADB 与设备」：验证主动添加式设备列表渲染。
            if (_args.Length > 8) RenderSettingsDevices(_args[8]);
            // 设备编辑弹窗：验证运营商/卡槽/优先级字段渲染。
            if (_args.Length > 9) RenderDeviceEditor(_args[9]);
            if (_args.Length > 10) RenderAnomalies(_args[10]);
            _result = 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("RENDER FAILED: " + ex);
            _result = 1;
        }
        finally
        {
            Application.Current.Shutdown();
        }
    }

    private static void RenderMainWindow(string path)
    {
        MainWindow window = Prepare(new MainWindow());
        DeviceSnapshot sample = BuildSample();

        MethodInfo update = typeof(MainWindow).GetMethod("UpdateUi", BindingFlags.Instance | BindingFlags.NonPublic);
        if (update == null) throw new MissingMethodException("MainWindow.UpdateUi");
        update.Invoke(window, new object[] { sample });
        if (NamedElement(window, "Chart") != null) throw new InvalidOperationException("History chart still on home page.");

        MethodInfo applyHotspot = typeof(MainWindow).GetMethod("ApplyPcHotspotSnapshot", BindingFlags.Instance | BindingFlags.NonPublic);
        if (applyHotspot != null)
            applyHotspot.Invoke(window, new object[] { PcHotspotSnapshot.Available(PcHotspotState.On, "VITALS-TEST", 2, 8, "以太网 2") });

        MethodInfo applyPublicIp = typeof(MainWindow).GetMethod("ApplyPublicIp", BindingFlags.Instance | BindingFlags.NonPublic);
        if (applyPublicIp != null)
            applyPublicIp.Invoke(window, new object[]
            {
                "223.160.130.43",
                "240a:4282:9000:24b2:dd06:1741:277f:f02c",
                DateTime.Now
            });

        System.Windows.Controls.TextBlock deviceHeader = NamedElement(window, "NetworkDeviceHeader")
            as System.Windows.Controls.TextBlock;
        if (deviceHeader?.Text != "M2102K1AC · 中国广电")
            throw new InvalidOperationException("Network card should identify the current phone and carrier.");
        var otherPhone = sample.Copy();
        otherPhone.DeviceSerial = "device-b";
        otherPhone.DeviceModel = "NX789J";
        otherPhone.OperatorName = "中国电信";
        update.Invoke(window, new object[] { otherPhone });
        if (deviceHeader.Text != "NX789J · 中国电信")
            throw new InvalidOperationException("Network card should follow device switches.");
        update.Invoke(window, new object[] { new DeviceSnapshot() });
        if (deviceHeader.Text != "设备未连接")
            throw new InvalidOperationException("Disconnected card retained a stale device.");
        update.Invoke(window, new object[] { sample });

        // 第三张卡片只留电量 + 温度两个结论，供电 / 电压 / 容量等旧控件必须只在 ⓘ 弹窗里。
        System.Windows.Controls.TextBlock battery = NamedElement(window, "CardBatteryValue") as System.Windows.Controls.TextBlock;
        if (battery == null || battery.Text != "100%")
            throw new InvalidOperationException("Battery card should show the level conclusion.");
        System.Windows.Controls.TextBlock temperature = NamedElement(window, "CardTemperatureValue") as System.Windows.Controls.TextBlock;
        if (temperature == null || !temperature.Text.EndsWith(" °C", StringComparison.Ordinal))
            throw new InvalidOperationException("Battery card should show the temperature conclusion.");
        if (NamedElement(window, "CardThermalValue") != null ||
            NamedElement(window, "CardCapacityText") != null)
            throw new InvalidOperationException("Battery detail controls should live in the ⓘ window only.");

        // 广电余量卡：注入样例读数，确认第二张卡展示剩余流量 + 话费。
        MethodInfo applyBroadnet = typeof(MainWindow).GetMethod("ApplyBroadnetCard",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (applyBroadnet == null) throw new MissingMethodException("MainWindow.ApplyBroadnetCard");
        applyBroadnet.Invoke(window, new object[] { "162.4 G", "话费 85.40 元" });
        System.Windows.Controls.TextBlock remain = NamedElement(window, "BroadnetRemainValue")
            as System.Windows.Controls.TextBlock;
        if (remain == null || remain.Text != "162.4 G")
            throw new InvalidOperationException("Broadnet card should show remaining traffic.");
        System.Windows.Controls.TextBlock balance = NamedElement(window, "BroadnetBalanceValue")
            as System.Windows.Controls.TextBlock;
        if (balance == null || !balance.Text.Contains("话费"))
            throw new InvalidOperationException("Broadnet card should show phone balance.");
        System.Windows.Controls.TextBlock used = NamedElement(window, "BroadnetUsedValue")
            as System.Windows.Controls.TextBlock;
        if (used == null) throw new MissingFieldException("BroadnetUsedValue");
        if (used.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("An empty usage row must not offset the centered readings.");
        used.Text = "本月已用 120.2 G";
        if (used.Text.IndexOf("已用", StringComparison.Ordinal) < 0)
            throw new InvalidOperationException("Broadnet card should show monthly used traffic.");

        Save(window, path);

        // 按 Alt 会触发 WPF 的键盘焦点框；铺满客户区的容器被聚焦时只在标题栏下
        // 露出上边，看起来就是一条黑线。ADV_ALT_BASELINE=1 时跳过焦点样式断言，
        // 便于临时回退修复做对照实验（只保留 Alt 截图的像素统计）。
        if (!string.Equals(Environment.GetEnvironmentVariable("ADV_ALT_BASELINE"), "1",
            StringComparison.Ordinal))
            VerifyFocusVisualPolicy(window);

        // 三张卡片都靠真实 MouseEnter/MouseLeave 控制右上角 ⓘ，逐个验证并同时截图。
        if (_args.Length > 4) VerifyInfoHover(window, _args[4]);

        // 真实按下 Alt 并保持，复现用户反馈的「顶部黑条」；截图后逐像素检查客户区第一行。
        if (_args.Length > 5) VerifyAltKey(window, _args[5]);
        var detailsClick = new System.Windows.Input.MouseButtonEventArgs(
            System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
            { RoutedEvent = System.Windows.Input.Mouse.MouseUpEvent };
        NamedElement(window, "BroadnetInfoButton").RaiseEvent(detailsClick);
        var details = System.Linq.Enumerable.Single(System.Linq.Enumerable.OfType<BroadnetTrafficWindow>(
            Application.Current.Windows));
        if (!detailsClick.Handled || !details.IsVisible)
            throw new InvalidOperationException("Details click must stop at the info icon.");
        details.Close();
    }

    private static UIElement NamedElement(object target, string name)
    {
        FieldInfo field = target.GetType().GetField(name,
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        return field == null ? null : field.GetValue(target) as UIElement;
    }

    private static void VerifyInfoHover(MainWindow window, string path)
    {
        string[] cardNames = { "NetworkCard", "BroadnetCard", "BatteryCard" };
        string[] buttonNames = { "NetworkInfoButton", "BroadnetInfoButton", "BatteryInfoButton" };
        UIElement[] cards = new UIElement[cardNames.Length];
        UIElement[] buttons = new UIElement[cardNames.Length];
        for (int i = 0; i < cardNames.Length; i++)
        {
            cards[i] = NamedElement(window, cardNames[i]);
            buttons[i] = NamedElement(window, buttonNames[i]);
            if (cards[i] == null || buttons[i] == null)
                throw new InvalidOperationException(cardNames[i] + " / " + buttonNames[i] + " not found.");
            if (buttons[i].Visibility != Visibility.Hidden)
                throw new InvalidOperationException(buttonNames[i] + " should start hidden.");
        }
        for (int i = 0; i < cardNames.Length; i++)
        {
            cards[i].RaiseEvent(new System.Windows.Input.MouseEventArgs(
                System.Windows.Input.Mouse.PrimaryDevice, 0)
            {
                RoutedEvent = UIElement.MouseEnterEvent
            });
            if (buttons[i].Visibility != Visibility.Visible)
                throw new InvalidOperationException(buttonNames[i] + " did not show on hover.");
        }
        Save(window, path); // 三个 ⓘ 同时可见
        for (int i = 0; i < cardNames.Length; i++)
        {
            cards[i].RaiseEvent(new System.Windows.Input.MouseEventArgs(
                System.Windows.Input.Mouse.PrimaryDevice, 0)
            {
                RoutedEvent = UIElement.MouseLeaveEvent
            });
            if (buttons[i].Visibility != Visibility.Hidden)
                throw new InvalidOperationException(buttonNames[i] + " did not hide on leave.");
        }
    }

    private static void VerifyAltKey(Window window, string path)
    {
        window.Activate();
        DoEvents();
        // 用户反馈的路径是「先点过界面，再按 Alt」：先真实点击客户区空白处，
        // 让 WPF 的焦点落到一个铺满窗口的容器上，再模拟按键。
        RECT rect;
        if (GetWindowRect(new WindowInteropHelper(window).Handle, out rect))
        {
            SetCursorPos(rect.Left + 200, rect.Top + 900);
            mouse_event(0x02, 0, 0, 0, 0); // left down
            mouse_event(0x04, 0, 0, 0, 0); // left up
            DoEvents();
            Thread.Sleep(80);
            DoEvents();
        }
        keybd_event(0x12, 0, 0, 0); // VK_MENU 按下
        try
        {
            DoEvents();
            Thread.Sleep(150);
            DoEvents();
            Save(window, path);
        }
        finally
        {
            keybd_event(0x12, 0, 2, 0); // KEYEVENTF_KEYUP
            DoEvents();
        }

        // 离屏渲染拿不到 DWM / 键盘焦点装饰，只在真实截屏下做像素断言。
        if (string.Equals(Environment.GetEnvironmentVariable("ADV_RENDER_OFFSCREEN"), "1",
            StringComparison.Ordinal)) return;
        using (Bitmap bitmap = new Bitmap(path))
        {
            int row = 72; // 150% DPI 下 48px 标题栏 = 72 物理像素，客户区从这里开始
            if (row >= bitmap.Height) return;
            int dark = 0;
            int samples = 0;
            for (int x = 4; x < bitmap.Width - 4; x += 4)
            {
                samples++;
                if (bitmap.GetPixel(x, row).R < 120) dark++;
            }
            Console.WriteLine("ALT KEY: dark pixels in client row " + row + " = " + dark + "/" + samples);
            if (samples > 0 && dark * 3 > samples * 2)
                throw new InvalidOperationException("Alt key still draws a dark bar under the title bar.");
        }
    }

    private static void RenderNetworkDetails(string path)
    {
        NetworkDetailsWindow window = Prepare(new NetworkDetailsWindow());
        DeviceSnapshot sample = BuildSample();
        sample.NetworkType = "NR_SA";
        sample.OperatorName = "中国广电";
        sample.RsrpDbm = -82;
        sample.RsrqDb = -10;
        sample.SinrDb = 13;
        sample.SignalLevel = 3;
        sample.DeviceModel = "M2102K1AC";
        sample.DeviceSerial = "vice-a8f6";
        sample.UpstreamInterface = "rmnet_data2";
        window.Apply(sample, "223.160.130.43",
            "240a:4282:9000:24b2:dd06:1741:277f:f02c", DateTime.Now);
        // 「网速」卡片的原悬停内容必须完整搬进弹窗。
        System.Windows.Controls.TextBlock mode = NamedElement(window, "TetherModeText") as System.Windows.Controls.TextBlock;
        System.Windows.Controls.TextBlock detail = NamedElement(window, "TetherDetailText") as System.Windows.Controls.TextBlock;
        if (mode == null || detail == null || mode.Text != "USB + Wi-Fi" || !detail.Text.Contains("上游"))
            throw new InvalidOperationException("Tethering details missing from network details window.");
        System.Windows.Controls.TextBlock signalSource = NamedElement(window, "SignalSourceText")
            as System.Windows.Controls.TextBlock;
        if (signalSource == null || signalSource.Text.IndexOf("数据卡", StringComparison.Ordinal) < 0)
            throw new InvalidOperationException("Network details should show which SIM the signal came from.");
        Save(window, path);
        window.FocusTethering(); // 从「网速」ⓘ 进入时的滚动定位不应抛异常
        DoEvents();
    }

    private static void RenderBatteryDetails(string path)
    {
        BatteryDetailsWindow window = Prepare(new BatteryDetailsWindow());
        DeviceSnapshot sample = BuildSample();
        sample.BatteryTemperatureC = 32.0;
        sample.LearnedCapacityMah = 4093;
        window.Apply(sample);

        // 从电池卡片移走的细节一条都不能丢。
        string[,] expected =
        {
            { "LevelText", "100%" },
            { "StatusText", "充电中" },
            { "PowerText", "USB 供电" },
            { "VoltageText", "4.392 V" },
            { "HealthText", "良好" },
            { "TemperatureText", "32.0 °C" },
            { "ThermalText", "正常" },
            { "CapacityText", "4093 mAh" }
        };
        for (int i = 0; i < expected.GetLength(0); i++)
        {
            System.Windows.Controls.TextBlock block =
                NamedElement(window, expected[i, 0]) as System.Windows.Controls.TextBlock;
            if (block == null || block.Text != expected[i, 1])
                throw new InvalidOperationException(expected[i, 0] + " missing from battery details window.");
        }
        Save(window, path);
    }

    private static void RenderSettings(string path)
    {
        // 传 null ADB：Loaded 里只显示「未检测到 ADB」，不会真的启动 adb.exe。
        bool checkedUpdates = false;
        SettingsWindow window = Prepare(new SettingsWindow(null, delegate { checkedUpdates = true; return Task.CompletedTask; }));
        var devices = (System.Windows.Controls.RadioButton)NamedElement(window, "NavDevices");
        if (devices.IsChecked != true || !NamedElement(window, "AdbDirectoryBox").IsVisible)
            throw new InvalidOperationException("Settings should open on ADB and devices.");
        void OpenPage(string name)
        {
            var tab = (System.Windows.Controls.RadioButton)NamedElement(window, name);
            tab.IsChecked = true;
            tab.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            window.UpdateLayout();
            DoEvents();
        }
        OpenPage("NavAutomation");
        if (!NamedElement(window, "RunAtStartupSwitch").IsVisible)
            throw new InvalidOperationException("Startup setting missing from automation.");
        Save(window, path);
        var info = (System.Windows.Controls.TextBlock)NamedElement(window, "UsbRecoveryInfo");
        var tip = (System.Windows.Controls.ToolTip)info.ToolTip;
        tip.PlacementTarget = info;
        tip.IsOpen = true;
        try
        {
            var message = (System.Windows.Controls.TextBlock)tip.Content;
            var face = new Typeface(message.FontFamily, message.FontStyle, message.FontWeight, message.FontStretch);
            if (!face.TryGetGlyphTypeface(out var glyphs) || !glyphs.CharacterToGlyphMap.ContainsKey('共'))
                throw new InvalidOperationException("USB recovery tooltip font cannot display its Chinese text.");
            tip.UpdateLayout();
            var popupRoot = (FrameworkElement)PresentationSource.FromVisual(tip).RootVisual;
            SaveOffscreen(popupRoot, Path.Combine(Path.GetDirectoryName(path), "wpf-recovery-tooltip.png"));
        }
        finally
        {
            tip.IsOpen = false;
        }
        OpenPage("NavAbout");
        var checkButton = NamedElement(window, "CheckUpdatesButton");
        if (!checkButton.IsVisible || !NamedElement(window, "AboutVersionText").IsVisible)
            throw new InvalidOperationException("Version or update action missing from About.");
        checkButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if (!checkedUpdates) throw new InvalidOperationException("Update callback was not invoked.");
    }

    private static void RenderAnomalies(string path)
    {
        string directory = Path.Combine(Path.GetTempPath(), "vitals-log-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            Type logType = typeof(SettingsWindow).Assembly.GetType("AdbDeviceVitals.Services.AnomalyLog", true);
            object log = Activator.CreateInstance(logType, flags, null, new object[] { directory }, null);
            var window = Prepare((SettingsWindow)Activator.CreateInstance(typeof(SettingsWindow), flags, null,
                new object[] { null, (Func<Task>)(() => Task.CompletedTask), log }, null));
            var nav = (System.Windows.Controls.RadioButton)NamedElement(window, "NavAnomalies");
            nav.IsChecked = true;
            nav.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            var list = (System.Windows.Controls.ListBox)NamedElement(window, "AnomalyList");
            if (!list.IsVisible || list.HasItems) throw new InvalidOperationException("Expected empty anomaly log.");
            var now = DateTimeOffset.UtcNow;
            var sample = BuildSample();
            sample.BatteryTemperatureC = 46.2;
            sample.RsrpDbm = -112;
            sample.SinrDb = 3;
            sample.ThermalStatus = 0;
            logType.GetMethod("Observe", flags).Invoke(log, new object[] { sample, now });
            if (list.Items.Count != 2) throw new InvalidOperationException("New anomalies should appear in the open tab.");
            Save(window, path);
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void RenderSettingsDevices(string path)
    {
        SettingsWindow window = Prepare(new SettingsWindow(null, delegate { return Task.CompletedTask; }));
        System.Reflection.MethodInfo nav = typeof(SettingsWindow).GetMethod("NavItem_Click",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        System.Windows.Controls.RadioButton item = NamedElement(window, "NavDevices") as System.Windows.Controls.RadioButton;
        if (nav == null || item == null)
            throw new InvalidOperationException("Settings device nav not found.");
        nav.Invoke(window, new object[] { item, null });

        // 注入两台在线设备 + 两台已添加设备，覆盖主动添加式主列表的真实布局。
        var devices = new System.Collections.Generic.List<AdbDevice>
        {
            new AdbDevice("b522a8f6", "device", "Redmi K60"),
            new AdbDevice("912524510B44", "device", "HUAWEI P60")
        };
        DeviceSelection.SetActiveSerial("b522a8f6");

        System.Reflection.FieldInfo managedField = typeof(SettingsWindow).GetField("_managed",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var managedList = (System.Collections.Generic.List<ManagedDevice>)managedField.GetValue(window);
        managedList.Add(new ManagedDevice("b522a8f6", 1, 1, TrafficCarrier.Broadnet));
        managedList.Add(new ManagedDevice("912524510B44", ManagedDevice.AutoSlot, 2, TrafficCarrier.Telecom));

        System.Reflection.MethodInfo fill = typeof(SettingsWindow).GetMethod("FillDeviceChoices",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (fill == null) throw new InvalidOperationException("FillDeviceChoices not found.");
        fill.Invoke(window, new object[] { devices, string.Empty });
        window.Height = 1040; // 拉高以完整展示目标设备卡片
        window.UpdateLayout();

        System.Windows.Controls.ListBox list = NamedElement(window, "ManagedDeviceListBox") as System.Windows.Controls.ListBox;
        if (list == null || list.Items.Count != 2)
            throw new InvalidOperationException("Managed device list should show 2 rows.");
        Save(window, path);
    }

    private static void RenderDeviceEditor(string path)
    {
        var devices = new System.Collections.Generic.List<AdbDevice>
        {
            new AdbDevice("b522a8f6", "device", "Redmi K60"),
            new AdbDevice("912524510B44", "device", "HUAWEI P60")
        };
        // 添加模式：两台都没加入，DeviceBox 应可二选一。
        DeviceEditorWindow window = Prepare(new DeviceEditorWindow(null, devices,
            null, new System.Collections.Generic.List<string>(), TrafficCarrier.Broadnet));
        System.Windows.Controls.ComboBox box = NamedElement(window, "CarrierBox") as System.Windows.Controls.ComboBox;
        if (box == null || box.Items.Count != 3)
            throw new InvalidOperationException("Device editor carrier combo should have 3 choices.");
        if ((NamedElement(window, "ThresholdBox") as System.Windows.Controls.TextBox)?.Text != "5")
            throw new InvalidOperationException("New devices should default to a 5 G sharing threshold.");
        var metered = NamedElement(window, "MeteredUsbSwitch") as System.Windows.Controls.Primitives.ToggleButton;
        if (metered?.IsChecked != true)
            throw new InvalidOperationException("New devices should enable metered USB sharing by default.");
        var autoScreenOff = NamedElement(window, "AutoScreenOffSwitch") as System.Windows.Controls.Primitives.ToggleButton;
        if (autoScreenOff?.IsChecked != false)
            throw new InvalidOperationException("New devices should default to automatic screen off disabled.");
        Save(window, path);
    }

    private static void RenderSms(string path)
    {
        DateTime now = DateTime.Now;
        SmsMessage[] messages =
        {
            new SmsMessage(1, "10086", "本月账单已出，回复 CX 查询。", 0, now.AddMinutes(-8)),
            new SmsMessage(2, "95588", "验证码 482516，5 分钟内有效，请勿转发。", 0, now.AddMinutes(-3)),
            new SmsMessage(3, "10690", "您的快递已到达\n请在 24 小时内取件。", 0, now)
        };
        SmsWindow window = Prepare(new SmsWindow(delegate { return messages; }, delegate { }));
        Save(window, path);
    }

    private static void VerifyFocusVisualPolicy(Window window)
    {
        MethodInfo register = typeof(App).GetMethod("RegisterFocusVisualPolicy",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        MethodInfo suppress = typeof(App).GetMethod("SuppressFocusVisuals",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (register == null || suppress == null)
            throw new MissingMethodException("App focus-visual policy methods not found.");
        register.Invoke(null, null);
        suppress.Invoke(null, new object[] { window });
        FrameworkElement rootGrid = window.Content as FrameworkElement;
        if (rootGrid == null) throw new InvalidOperationException("Main window content missing.");
        // 人为挂一个焦点样式，再模拟一次键盘焦点事件，class handler 必须把它清成 null。
        rootGrid.FocusVisualStyle = new Style(typeof(FrameworkElement));
        rootGrid.RaiseEvent(new System.Windows.Input.KeyboardFocusChangedEventArgs(
            System.Windows.Input.Keyboard.PrimaryDevice, 0, null, rootGrid)
        {
            RoutedEvent = System.Windows.Input.Keyboard.PreviewGotKeyboardFocusEvent
        });
        if (rootGrid.FocusVisualStyle != null)
            throw new InvalidOperationException("Keyboard focus visual is not suppressed.");
        int elements = AssertNoFocusVisual(window);
        if (elements < 10)
            throw new InvalidOperationException("Visual tree too small for focus-visual check: " + elements);
    }

    private static int AssertNoFocusVisual(DependencyObject root)
    {
        int count = 0;
        FrameworkElement element = root as FrameworkElement;
        if (element != null)
        {
            count++;
            if (element.FocusVisualStyle != null)
                throw new InvalidOperationException("FocusVisualStyle should be null on " + element.GetType().Name);
        }
        int children = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < children; i++)
            count += AssertNoFocusVisual(VisualTreeHelper.GetChild(root, i));
        return count;
    }

    /// <summary>套餐详情窗：两个运营商 tab 各注入样例数据，强制 DataTemplate 绑定与自绘控件渲染。</summary>
    private static void RenderBroadnetDetails(string path)
    {
        TrafficCarrier refreshed = TrafficCarrier.None, login = TrafficCarrier.None;
        BroadnetTrafficWindow window = Prepare(new BroadnetTrafficWindow(c => refreshed = c, null, c => login = c));
        const double kbPerG = 1048576;
        var broadnetTraffic = new BroadnetTraffic { Balance = "57.48", MonthlySpend = "8.42", MonthlyUsedKb = 39.88 * kbPerG };
        broadnetTraffic.Packages.Add(new BroadnetPackage { RemainKb = 30 * kbPerG });
        broadnetTraffic.Packages.Add(new BroadnetPackage { RemainKb = 122.12 * kbPerG });
        var telecomTraffic = new BroadnetTraffic { Balance = "56.12", MonthlySpend = "9.10", MonthlyUsedKb = 43.23 * kbPerG };
        telecomTraffic.Packages.Add(new BroadnetPackage { RemainKb = 138.62 * kbPerG });
        telecomTraffic.Packages.Add(new BroadnetPackage { RemainKb = 4.47 * kbPerG });

        // 强制两个 tab 都实例化（未选中的 TabItem 内容延迟加载）。
        System.Windows.Controls.TabControl tabs =
            NamedElement(window, "CarrierTabs") as System.Windows.Controls.TabControl;
        if (tabs == null) throw new InvalidOperationException("Carrier tabs missing.");
        tabs.SelectedIndex = 0; window.UpdateLayout();
        tabs.SelectedIndex = 1; window.UpdateLayout();
        var telecom = NamedElement(window, "TelecomPanel");
        var setStatus = telecom.GetType().GetMethod("SetQueryStatus", BindingFlags.Instance | BindingFlags.NonPublic);
        setStatus.Invoke(telecom, new object[] { "中国电信", false, true, false, true });
        var loginButton = NamedElement(telecom, "LoginButton");
        var status = (System.Windows.Controls.TextBlock)NamedElement(telecom, "SummaryText");
        if (!loginButton.IsVisible || !status.Text.Contains("无法获取套餐余量"))
            throw new InvalidOperationException("Expired carrier needs an inline status and login button.");
        var click = System.Windows.Controls.Primitives.ButtonBase.ClickEvent;
        NamedElement(window, "RefreshButton").RaiseEvent(new RoutedEventArgs(click));
        if (refreshed != TrafficCarrier.Telecom || login != TrafficCarrier.None)
            throw new InvalidOperationException("Refreshing expired carrier must not request login.");
        loginButton.RaiseEvent(new RoutedEventArgs(click));
        if (login != TrafficCarrier.Telecom) throw new InvalidOperationException("Wrong carrier for manual login.");
        setStatus.Invoke(telecom, new object[] { "中国电信", true, false, true, false });
        if (NamedElement(telecom, "QueryNotice").Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("A successful reading should collapse the whole notice row.");
        tabs.SelectedIndex = 0; window.UpdateLayout();

        // 广电 tab
        object broadnetPanel = NamedElement(window, "BroadnetPanel");
        FillCarrierPanel(broadnetPanel, broadnetTraffic,
            3.4, 8.0, 1.6);
        // 电信 tab
        object telecomPanel = NamedElement(window, "TelecomPanel");
        FillCarrierPanel(telecomPanel, telecomTraffic,
            0.07, 0.61, 0.3);

        window.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Render, new Action(delegate { }));

        if (((System.Windows.Controls.TextBlock)NamedElement(broadnetPanel, "RemainingText")).Text != "152.12 G"
            || ((System.Windows.Controls.TextBlock)NamedElement(telecomPanel, "RemainingText")).Text != "143.09 G")
            throw new InvalidOperationException("Each carrier must show its combined remaining traffic in G.");
        System.Windows.Controls.TextBlock used =
            NamedElement(broadnetPanel, "UsedText") as System.Windows.Controls.TextBlock;
        if (used == null || used.Text != "39.88 G")
            throw new InvalidOperationException("Broadnet tab should show monthly used traffic.");
        System.Windows.Controls.TextBlock used2 =
            NamedElement(telecomPanel, "UsedText") as System.Windows.Controls.TextBlock;
        if (used2 == null || used2.Text != "43.23 G")
            throw new InvalidOperationException("Telecom tab should show its own monthly used traffic.");
        System.Windows.Controls.TextBlock today =
            NamedElement(broadnetPanel, "UsageTodayText") as System.Windows.Controls.TextBlock;
        if (today == null || today.Text != "3.4 G")
            throw new InvalidOperationException("Broadnet tab should show today's usage.");
        VerifySessionHistory(window, broadnetPanel);
        Save(window, path);
        VerifyMonthlyChart(window, broadnetPanel, path);
    }

    private static void VerifyMonthlyChart(Window window, object panel, string path)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "2026-12.jsonl"), """
                {"t":"2026-12-02T19:00:00","u":10485760,"p":[{"n":"套餐","u":10485760}],"allowanceG":100}
                {"t":"2026-12-08T19:00:00","u":29360128,"p":[{"n":"套餐","u":29360128}]}
                {"t":"2026-12-13T19:00:00","u":33554432,"p":[{"n":"套餐","u":33554432}],"remainingG":68}
                """);
            var type = typeof(MainWindow).Assembly.GetType("AdbDeviceVitals.Services.BroadnetUsageStore", true);
            var store = Activator.CreateInstance(type, dir.FullName);
            var now = new DateTime(2026, 12, 14);
            var samples = type.GetMethod("ReadCurrentMonth", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(store, new object[] { now });
            var stats = type.GetMethod("Analyze", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, new object[] { samples, now });
            panel.GetType().GetMethod("ApplyUsageCore", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(panel, new[] { stats });
            var chart = (FrameworkElement)NamedElement(panel, "MonthlyChart");
            chart.BringIntoView();
            Save(window, Path.Combine(Path.GetDirectoryName(path), "wpf-monthly-usage.png"));
        }
        finally { dir.Delete(true); }
    }

    private static void VerifySessionHistory(Window window, object panel)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var type = typeof(MainWindow).Assembly.GetType("AdbDeviceVitals.Services.TrafficSessionHistory", true);
            var history = Activator.CreateInstance(type, Path.Combine(dir.FullName, "history.json"),
                (Action<string>)Console.Error.WriteLine);
            panel.GetType().GetMethod("SetHistory", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(panel, new[] { history });
            var record = type.GetMethod("Record");
            var start = DateTimeOffset.UtcNow.AddHours(-2);
            record.Invoke(history, new object[] { true, start });
            record.Invoke(history, new object[] { true, start.AddHours(2) });
            var list = (System.Windows.Controls.ItemsControl)NamedElement(panel, "SessionList");
            var toggle = (System.Windows.Controls.Primitives.ToggleButton)NamedElement(panel, "SessionHistoryToggle");
            var body = NamedElement(panel, "SessionHistoryBody");
            window.UpdateLayout();
            if (toggle.IsChecked != false || body.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Session history must start collapsed even after new samples.");
            toggle.IsChecked = true;
            window.UpdateLayout();
            if (!body.IsVisible || list.Items.Count != 1 || list.ItemContainerGenerator.ContainerFromIndex(0) == null)
                throw new InvalidOperationException("Missing rendered session history row.");
            var container = (DependencyObject)list.ItemContainerGenerator.ContainerFromIndex(0);
            var method = FindChild<System.Windows.Controls.ComboBox>(container);
            method.SelectedValue = "短信验证码";
            record.Invoke(history, new object[] { false, start.AddHours(2).AddMinutes(10) });
            window.UpdateLayout();
            container = list.ItemContainerGenerator.ContainerFromIndex(0);
            if (!Equals(FindChild<System.Windows.Controls.ComboBox>(container).SelectedValue, "短信验证码")
                || !FindChild<System.Windows.Controls.TextBlock>(container).Text.Contains("连续失败 1/3"))
                throw new InvalidOperationException("Session row did not retain the method and show the latest failure.");
            toggle.IsChecked = false;
            window.UpdateLayout();
            if (body.Visibility != Visibility.Collapsed || list.Items.Count != 1)
                throw new InvalidOperationException("Collapsing session history should hide and retain the records.");
        }
        finally { dir.Delete(true); }
    }

    private static T FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) return match;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = FindChild<T>(VisualTreeHelper.GetChild(root, i));
            if (child != null) return child;
        }
        return null;
    }

    /// <summary>用反射把基础类型样例填进一个运营商面板（内部方法不暴露给测试项目）。</summary>
    private static void FillCarrierPanel(object panel, BroadnetTraffic traffic,
        double today, double month, double avg)
    {
        if (panel == null) throw new InvalidOperationException("Carrier tab panel missing.");
        MethodInfo applyCore = panel.GetType().GetMethod("Apply",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (applyCore == null) throw new MissingMethodException("TrafficCarrierPanel.Apply");
        applyCore.Invoke(panel, new object[] { traffic, null });
        MethodInfo applyUsage = panel.GetType().GetMethod("ApplyUsageNumbers",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (applyUsage == null) throw new MissingMethodException("TrafficCarrierPanel.ApplyUsageNumbers");
        applyUsage.Invoke(panel, new object[] { today, month, avg });
    }

    private static T Prepare<T>(T window) where T : Window
    {
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = 90;
        window.Top = 60;
        window.Topmost = true;
        window.Show();
        window.Activate();
        DoEvents();
        return window;
    }

    private static void Save(Window window, string path)
    {
        window.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Render, new Action(delegate { }));
        DoEvents();
        Thread.Sleep(250);
        DoEvents();

        // 锁屏 / 会话不可见时 CopyFromScreen 只能抓到壁纸。设置环境变量
        // ADV_RENDER_OFFSCREEN=1 改用 RenderTargetBitmap 验证控件布局（拿不到 Mica 背景）。
        if (string.Equals(Environment.GetEnvironmentVariable("ADV_RENDER_OFFSCREEN"), "1",
            StringComparison.Ordinal))
        {
            SaveOffscreen(window, path);
            return;
        }

        IntPtr handle = new WindowInteropHelper(window).Handle;
        RECT rectangle;
        if (!GetWindowRect(handle, out rectangle)) throw new InvalidOperationException("GetWindowRect failed.");
        int width = Math.Max(1, rectangle.Right - rectangle.Left);
        int height = Math.Max(1, rectangle.Bottom - rectangle.Top);

        using (Bitmap bitmap = new Bitmap(width, height))
        {
            using (Graphics graphics = Graphics.FromImage(bitmap))
                graphics.CopyFromScreen(rectangle.Left, rectangle.Top, 0, 0, new System.Drawing.Size(width, height));
            string directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            bitmap.Save(path, ImageFormat.Png);
        }
        Console.WriteLine("RENDERED: " + path + " (" + width + "x" + height + ")");
    }

    private static void SaveOffscreen(FrameworkElement element, string path)
    {
        // Mica 是 DWM 画的，离屏渲染里给窗口一个实色底，保证文字与卡片可读。
        if (element is Window window) window.Background = System.Windows.Media.Brushes.White;
        element.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Render, new Action(delegate { }));
        DoEvents();

        int width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        int height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        RenderTargetBitmap bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);

        PngBitmapEncoder encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        string directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        using (FileStream stream = new FileStream(path, FileMode.Create, FileAccess.Write))
            encoder.Save(stream);
        Console.WriteLine("RENDERED (offscreen): " + path + " (" + width + "x" + height + ")");
    }

    private static void DoEvents()
    {
        DispatcherFrame frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
            new DispatcherOperationCallback(delegate(object state)
            {
                ((DispatcherFrame)state).Continue = false;
                return null;
            }), frame);
        Dispatcher.PushFrame(frame);
    }

    private static DeviceSnapshot BuildSample()
    {
        DeviceSnapshot sample = new DeviceSnapshot();
        sample.Timestamp = DateTime.Now;
        sample.Connected = true;
        sample.DeviceModel = "M2102K1AC";
        sample.DeviceSerial = "device-a";
        sample.BatteryLevel = 100;
        sample.BatteryTemperatureC = 35.0;
        sample.BatteryVoltageV = 4.392;
        sample.LearnedCapacityMah = 4272;
        sample.BatteryStatus = "充电中";
        sample.BatteryHealth = "良好";
        sample.UsbPowered = true;
        sample.ThermalStatus = 0;
        sample.OperatorName = "中国广电";
        sample.NetworkType = "NR_SA";
        sample.RsrpDbm = -79;
        sample.RsrqDb = -11;
        sample.SinrDb = 18;
        sample.ActiveDataSubId = 7;
        sample.SignalPhoneId = 1;
        sample.HotspotActive = true;
        sample.HotspotBand = "2.4 GHz";
        sample.HotspotFrequencyMhz = 2412;
        sample.ConnectedClients = 1;
        sample.UsbTetheringActive = true;
        sample.UsbTetheringClients = 1;
        sample.UpstreamInterface = "rmnet_data2";
        sample.DownloadMbps = 25.31;
        sample.UploadMbps = 3.20;
        return sample;
    }
}
