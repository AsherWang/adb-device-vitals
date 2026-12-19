using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AdbDeviceVitals.Models;
using AdbDeviceVitals.Parsing;
using AdbDeviceVitals.Services;

internal static class ParserTests
{
    private static int _failed;

    private static int Main()
    {
        Battery();
        Telephony();
        DualSimSignal();
        Hotspot();
        PcHotspotUpstreamTests();
        UsbTethering();
        NetworkStats();
        DeviceSelectionTests();
        SettingsFileTests();
        ManagedDeviceTests();
        TetherQuotaTests();
        AutoScreenOffTests();
        SmsParserTests();
        SmsEnhancements();
        UsbTetherWatchdogTests();
        UsbInternetTests().GetAwaiter().GetResult();
        Updates();
        LogRobustness();
        AnomalyLogTests();
        BroadnetUsageTests();
        TrafficSessionHistoryTests();
        CarrierMappingTests();
        TelecomTrafficTests();
        BroadnetTrafficTests();
        ProtectedSnapshotStoreTests();
        TrayTooltipTests();
        ProcessAndStreamTimeoutTests().GetAwaiter().GetResult();
        Console.WriteLine(_failed == 0 ? "All parser tests passed." : _failed + " parser test(s) failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void TrafficSessionHistoryTests()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, "telecom-query-history.json");
            var history = new TrafficSessionHistory(path, Console.Error.WriteLine);
            var start = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
            history.Record(true, start);
            history.SetLoginMethod(history.Runs[0], "短信验证码");
            Equal(false, history.Record(false, start.AddMinutes(10)), "single miss stays open");
            history.Record(true, start.AddMinutes(20));
            Equal(0, history.Runs[0].Failures, "success clears misses");
            history.Record(false, start.AddMinutes(30));
            history.Record(false, start.AddMinutes(40));
            history = new TrafficSessionHistory(path, Console.Error.WriteLine);
            Equal(2, history.Runs[0].Failures, "pending failures survive restart");
            Equal(true, history.Record(false, start.AddMinutes(50)), "third miss ends run");
            history.Record(false, start.AddMinutes(60));
            history.Record(true, start.AddMinutes(70));
            history = new TrafficSessionHistory(path, Console.Error.WriteLine);
            Equal(2, history.Runs.Count, "recovery starts another run");
            Equal(start, history.Runs[1].FirstSuccess, "intermittent miss preserves start");
            Equal(start.AddMinutes(20), history.Runs[1].LastSuccess, "failure window excluded from duration");
            Equal(start.AddMinutes(50), history.Runs[1].ExpiredAt, "first expiry decision preserved");
            Equal("短信验证码", history.Runs[1].LoginMethod, "historical method persists");
            Equal("未标记", history.Runs[0].LoginMethod, "new run gets own method");
            history.Record(false, start.AddMinutes(80));
            history.Reauthenticated();
            history.Record(true, start.AddMinutes(90));
            Equal(true, history.Runs[1].ReplacedByLogin, "manual login separates experiments");
            Equal(null, history.Runs[1].ExpiredAt, "manual login is not evidence of expiry");
        }
        finally { dir.Delete(true); }
    }

    private static void AutoScreenOffTests()
    {
        const string sample = "mWakefulness=Awake\n  mLastWakeTime=1200 (800000 ms ago)\n"
            + "  displayGroupId=0\n  lastUserActivityTime=501200 (300000 ms ago)\n"
            + "  lastUserActivityTimeNoChangeLights=0 (801200 ms ago)\n";
        Equal(true, AutoScreenOffService.ShouldSleep(sample), "five minutes idle");
        Equal(false, AutoScreenOffService.ShouldSleep(sample.Replace("300000", "299999")), "recent touch");
        Equal(false, AutoScreenOffService.ShouldSleep(sample.Replace("801200 ms ago", "100 ms ago")), "no-change-lights interaction");
        Equal(false, AutoScreenOffService.ShouldSleep(sample.Replace("800000 ms ago", "400 ms ago")), "just woken");
        Equal(false, AutoScreenOffService.ShouldSleep(sample.Replace("Awake", "Dozing")), "already asleep");
        Equal(false, AutoScreenOffService.ShouldSleep(sample.Replace("300000 ms ago", "now")), "activity now");
        Equal(false, AutoScreenOffService.ShouldSleep(sample.Replace("lastUserActivityTime=", "unknown=")), "missing activity");
        Equal(false, AutoScreenOffService.ShouldSleep(sample + "mWakefulnessChanging=true\n"), "wake transition");
        Equal(false, AutoScreenOffService.ShouldSleep(sample + "lastUserActivityTime=1 (15 ms ago)\n"), "other display in use");
        Equal(false, AutoScreenOffService.ShouldSleep("Permission Denial"), "unsupported device");
        Equal(true, AutoScreenOffService.ShouldSleep(sample.Replace("lastUser", "mLastUser").Replace("\n", "\r\n")), "legacy fields");
    }

    private static void Battery()
    {
        DeviceSnapshot value = new DeviceSnapshot();
        AdbParsers.ParseBattery("USB powered: true\nstatus: 2\nhealth: 2\nlevel: 100\nvoltage: 4383\ntemperature: 350\n", value);
        Equal(100, value.BatteryLevel, "battery level");
        Equal(35.0, value.BatteryTemperatureC, "battery temperature");
        Equal(4.383, value.BatteryVoltageV, "battery voltage");
        Equal("充电中", value.BatteryStatus, "battery status");
        Equal(true, value.UsbPowered, "USB power");
    }

    private static void Telephony()
    {
        DeviceSnapshot value = new DeviceSnapshot();
        string sample = "mSignalStrength=SignalStrength:{mNr=CellSignalStrengthNr:{ csiRsrp = 2147483647 ssRsrp = -79 ssRsrq = -11 ssSinr = 18 miuiLevel = 5 level = 3 },primary=CellSignalStrengthNr}";
        AdbParsers.ParseTelephony(sample, value);
        Equal(-79, value.RsrpDbm, "NR RSRP");
        Equal(-11, value.RsrqDb, "NR RSRQ");
        Equal(18, value.SinrDb, "NR SINR");
        Equal(5, value.SignalLevel, "signal level");

        // 回归：复用上一轮快照副本（DeviceMonitor 每轮 seed.Copy()）时，5G 切 4G、4G 数值变化、完全无信号都必须刷新。
        string lteFirst = "mSignalStrength=SignalStrength:{mLte=CellSignalStrengthLte: rssi=-71 rsrp=-96 rsrq=-9 rssnr=120 level=3,mNr=CellSignalStrengthNr:{ ssRsrp = 2147483647 ssRsrq = 2147483647 ssSinr = 2147483647 level = 0 },primary=CellSignalStrengthLte}";
        DeviceSnapshot poll2 = value.Copy();
        AdbParsers.ParseTelephony(lteFirst, poll2);
        Equal(-96, poll2.RsrpDbm, "NR->LTE fallback RSRP on copied snapshot");
        Equal(-9, poll2.RsrqDb, "NR->LTE fallback RSRQ on copied snapshot");
        Equal(12, poll2.SinrDb, "NR->LTE fallback SINR on copied snapshot");
        Equal(3, poll2.SignalLevel, "NR->LTE fallback level on copied snapshot");

        string lteSecond = "mSignalStrength=SignalStrength:{mLte=CellSignalStrengthLte: rssi=-85 rsrp=-112 rsrq=-15 rssnr=-20 level=1,mNr=CellSignalStrengthNr:{ ssRsrp = 2147483647 ssRsrq = 2147483647 ssSinr = 2147483647 level = 0 },primary=CellSignalStrengthLte}";
        DeviceSnapshot poll3 = poll2.Copy();
        AdbParsers.ParseTelephony(lteSecond, poll3);
        Equal(-112, poll3.RsrpDbm, "LTE->LTE refresh RSRP on copied snapshot");
        Equal(-15, poll3.RsrqDb, "LTE->LTE refresh RSRQ on copied snapshot");
        Equal(-2, poll3.SinrDb, "LTE->LTE refresh SINR on copied snapshot");
        Equal(1, poll3.SignalLevel, "LTE->LTE refresh level on copied snapshot");

        string noSignal = "mSignalStrength=SignalStrength:{mLte=CellSignalStrengthLte: rssi=2147483647 rsrp=2147483647 rsrq=2147483647 rssnr=2147483647 level=0,mNr=CellSignalStrengthNr:{ ssRsrp = 2147483647 ssRsrq = 2147483647 ssSinr = 2147483647 level = 0 }}";
        DeviceSnapshot poll4 = poll3.Copy();
        AdbParsers.ParseTelephony(noSignal, poll4);
        Equal(null, poll4.RsrpDbm, "no-signal clears stale RSRP");
        Equal(null, poll4.RsrqDb, "no-signal clears stale RSRQ");
        Equal(null, poll4.SinrDb, "no-signal clears stale SINR");
        Equal(null, poll4.SignalLevel, "no-signal clears stale SignalLevel");
    }

    private static void DualSimSignal()
    {
        string sample =
            "  Phone Id=0\n" +
            "    mSignalStrength=SignalStrength:{mLte=CellSignalStrengthLte: rssi=-69 rsrp=-104 rsrq=-10 rssnr=4 level=3,mNr=CellSignalStrengthNr:{ ssRsrp = 2147483647 ssRsrq = 2147483647 ssSinr = 2147483647 level = 0 },primary=CellSignalStrengthLte}\n" +
            "  Phone Id=1\n" +
            "    mSignalStrength=SignalStrength:{mLte=CellSignalStrengthLte: rssi=2147483647 rsrp=2147483647 rsrq=2147483647 rssnr=2147483647 level=0,mNr=CellSignalStrengthNr:{ ssRsrp = -82 ssRsrq = -11 ssSinr = 28 level = 2 },primary=CellSignalStrengthNr}\n" +
            "  mActiveDataSubId=7\n" +
            "local logs:\n" +
            "  2026-11-21T22:00:00.000000 - notifyServiceStateForSubscriber: subId=7 phoneId=1 state={}\n";

        Equal(7, AdbParsers.ParseActiveDataSubId(sample), "active data subId");
        Equal(1, AdbParsers.ParseActiveDataPhoneId(sample), "active data phoneId");

        DeviceSnapshot value = new DeviceSnapshot();
        int? dataPhoneId = AdbParsers.ParseActiveDataPhoneId(sample);
        AdbParsers.ParseRadioProperties("LTE,NR_SA", "中国移动,中国电信", value, dataPhoneId);
        Equal("中国电信", value.OperatorName, "dual-sim radio operator picks data slot");
        Equal("NR_SA", value.NetworkType, "dual-sim radio network picks data slot");
        AdbParsers.ParseTelephony(sample, value, dataPhoneId);
        Equal(-82, value.RsrpDbm, "data card NR RSRP");
        Equal(-11, value.RsrqDb, "data card NR RSRQ");
        Equal(28, value.SinrDb, "data card NR SINR");
        Equal(2, value.SignalLevel, "data card signal level");
        Equal("NR", value.NetworkType, "data card network type");
        Equal(1, value.SignalPhoneId, "signal source phoneId");

        // 卡槽 0 空置、仅卡槽 1 插卡时（如 ",中国广电"），未指定 phoneId 也不能截出空串。
        DeviceSnapshot slot1Only = new DeviceSnapshot();
        AdbParsers.ParseRadioProperties(",NR", ",中国广电", slot1Only, null);
        Equal("中国广电", slot1Only.OperatorName, "empty slot 0 falls back to non-empty operator");
        Equal("NR", slot1Only.NetworkType, "empty slot 0 falls back to non-empty network");

        // 明确指定空置的卡槽 1（"中国移动,"）时，不能冒用卡槽 0 的运营商。
        DeviceSnapshot emptyTargetSlot = new DeviceSnapshot();
        AdbParsers.ParseRadioProperties("LTE,", "中国移动,", emptyTargetSlot, 1);
        Equal(string.Empty, emptyTargetSlot.OperatorName, "explicit empty slot does not borrow other slot operator");

        // 合并 getprop 输出切分测试。
        AdbParsers.SplitCombinedProperties("LTE,NR_SA\n" + AdbParsers.PropertySeparator + "\n中国移动,中国电信\n", out string propNet, out string propOp);
        Equal("LTE,NR_SA", propNet, "combined prop first segment");
        Equal("中国移动,中国电信", propOp, "combined prop second segment");
        AdbParsers.SplitCombinedProperties("NR", out string singleFirst, out string singleSecond);
        Equal("NR", singleFirst, "combined prop missing separator keeps first");
        Equal(string.Empty, singleSecond, "combined prop missing separator clears second");
    }

    private static void PcHotspotUpstreamTests()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var on = PcHotspotSnapshot.Available(PcHotspotState.On, "", 1, 8, "USB");
        on.TargetAdapter = second;
        on.PublicAdapter = first;
        Equal(HotspotAction.Stop, on.NextAction(true), "two USB adapters: retire wrong active uplink");
        on.PublicAdapter = null;
        Equal(HotspotAction.Stop, on.NextAction(true), "unreadable ICS uplink cannot pass");
        on.PublicAdapter = second;
        Equal(HotspotAction.Keep, on.NextAction(false), "retain already verified external hotspot");
        on.TargetAdapter = null;
        Equal(HotspotAction.Stop, on.NextAction(true), "lost phone cannot retain hotspot");

        var off = PcHotspotSnapshot.Available(PcHotspotState.Off, "", 0, 8, "");
        Equal(HotspotAction.Wait, off.NextAction(true), "wait for exact phone instead of defaulting to ethernet");
        off.TargetAdapter = second;
        Equal(HotspotAction.Start, off.NextAction(true), "rebind once requested phone is ready");
        Equal(HotspotAction.Wait, off.NextAction(false), "manual off remains off");
    }

    private static void Hotspot()
    {
        DeviceSnapshot value = new DeviceSnapshot();
        AdbParsers.ParseTethering("wlan1 - TetheredState - lastError = 0\nCurrent upstream interface(s): [rmnet_data2]\n{name=wlan1 state=TetheredState={client: /192.168.1.2}}", value);
        AdbParsers.ParseWifi("mCurrentSoftApInfoMap {wlan1=SoftApInfo{bandwidth= 2, frequency= 2412}}", value);
        Equal(true, value.HotspotActive, "hotspot active");
        Equal(1, value.ConnectedClients, "hotspot clients");
        Equal("rmnet_data2", value.UpstreamInterface, "upstream");
        Equal("2.4 GHz", value.HotspotBand, "hotspot band");
    }

    private static void UsbTethering()
    {
        DeviceSnapshot value = new DeviceSnapshot();
        string sample = "rndis0 - TetheredState - lastError = 0\n" +
            "wlan1 - TetheredState - lastError = 0\n" +
            "Current upstream interface(s): [rmnet_data2]\n" +
            "{name=rndis0 state=TetheredState={client: /192.168.114.101}}\n" +
            "{name=wlan1 state=TetheredState={client: /192.168.148.2, client: /192.168.148.3}}";
        AdbParsers.ParseTethering(sample, value);
        Equal(true, value.UsbTetheringActive, "USB tethering active");
        Equal(1, value.UsbTetheringClients, "USB tethering clients");
        Equal(true, value.HotspotActive, "simultaneous hotspot active");
        Equal(2, value.ConnectedClients, "simultaneous hotspot clients");
        Equal("rmnet_data2", value.UpstreamInterface, "USB tethering upstream");

        AdbParsers.ParseTethering("Tether state:\n", value);
        Equal(false, value.UsbTetheringActive, "USB tethering reset");
        Equal(0, value.UsbTetheringClients, "USB tethering clients reset");
        Equal(false, value.HotspotActive, "hotspot reset");
        Equal(string.Empty, value.UpstreamInterface, "upstream reset");

        Equal(true, AdbParsers.IsUsbTetheringReady(sample), "usb tether ready");
        Equal(true, AdbParsers.IsUsbTetheringReady("  ncm0 - TetheredState - lastError = 0"), "ncm tether ready");
        Equal(false, AdbParsers.IsUsbTetheringReady("rndis0 - TetheredState - lastError = 11"), "usb tether error");
        Equal(false, AdbParsers.IsUsbTetheringReady("rndis0 - TetheredState"), "usb tether without error code");
        Equal(false, AdbParsers.IsUsbTetheringReady("wlan0 - TetheredState - lastError = 0"), "wifi is not usb tether");
    }

    private static void NetworkStats()
    {
        IDictionary<string, InterfaceCounters> values = AdbParsers.ParseNetworkStats("rmnet_data2: 295115263 149565 0 0 0 0 0 0 47949594 149720 0 0 0 0 0 0");
        Equal(295115263L, values["rmnet_data2"].ReceiveBytes, "rx bytes");
        Equal(47949594L, values["rmnet_data2"].TransmitBytes, "tx bytes");

        // 回归：蜂窝上游网卡切换（如 rmnet_data1 -> rmnet_data2）时，不得跨网卡做字节相减产生假网速峰值。
        DeviceMonitor monitor = new DeviceMonitor(null);
        DateTime t0 = new DateTime(2026, 12, 19, 22, 0, 0);
        DeviceSnapshot s = new DeviceSnapshot();
        monitor.SampleTraffic(s, "rmnet_data1", new InterfaceCounters(1_000_000, 500_000), t0);
        Near(0.0, s.DownloadMbps, "first sample download baseline is 0");
        Near(0.0, s.UploadMbps, "first sample upload baseline is 0");

        monitor.SampleTraffic(s, "rmnet_data1", new InterfaceCounters(2_250_000, 750_000), t0.AddSeconds(1));
        Near(10.0, s.DownloadMbps, "same interface download Mbps");
        Near(2.0, s.UploadMbps, "same interface upload Mbps");

        monitor.SampleTraffic(s, "rmnet_data2", new InterfaceCounters(900_000_000, 300_000_000), t0.AddSeconds(2));
        Near(0.0, s.DownloadMbps, "interface switch resets download spike to 0");
        Near(0.0, s.UploadMbps, "interface switch resets upload spike to 0");

        monitor.SampleTraffic(s, "rmnet_data2", new InterfaceCounters(901_250_000, 300_625_000), t0.AddSeconds(3));
        Near(10.0, s.DownloadMbps, "new interface resumes normal download Mbps");
        Near(5.0, s.UploadMbps, "new interface resumes normal upload Mbps");
    }

    private static void Updates()
    {
        Version current = new Version(0, 0, 3, 0);
        Equal(true, UpdateChecker.IsNewerVersion("v0.0.4", current), "newer tag");
        Equal(false, UpdateChecker.IsNewerVersion("v0.0.3", current), "same tag");
        Equal(false, UpdateChecker.IsNewerVersion("v0.0.2", current), "older tag");
        Equal(false, UpdateChecker.IsNewerVersion("nope", current), "invalid tag");
        Equal(true, UpdateChecker.HashMatches("abc  AdbDeviceVitals-win-x64.zip\n", UpdateChecker.PackageFileName, "abc"), "hash match");
        Equal(false, UpdateChecker.HashMatches("def  AdbDeviceVitals-win-x64.zip\n", UpdateChecker.PackageFileName, "abc"), "hash mismatch");
        Equal("v0.2.1", UpdateChecker.ParseLatestTag("{\"tag_name\":\" v0.2.1 \",\"author\":{\"tag_name\":\"nested\"}}"), "parse release tag_name ignores nested");
        Equal(string.Empty, UpdateChecker.ParseLatestTag("{\"name\":\"no-tag\"}"), "parse release tag_name missing");
        Equal(string.Empty, UpdateChecker.ParseLatestTag("not-json"), "parse release tag_name invalid json");
        Equal(string.Empty, UpdateChecker.ParseLatestTag("[{\"tag_name\":\"v1.0.0\"}]"), "parse release tag_name non-object");
        Equal(true, UpdateChecker.IsDevelopmentBuild(@"D:\src\AdbDeviceVitals\bin\Release\AdbDeviceVitals.exe"), "dev release path");
        Equal(false, UpdateChecker.IsDevelopmentBuild(@"C:\Users\TestUser\Desktop\AdbDeviceVitals.exe"), "desktop path");
        Equal(true, UpdateChecker.ShouldCheckAutomatically(@"C:\Users\TestUser\Desktop\AdbDeviceVitals.exe"), "installed exe");
        Equal(false, UpdateChecker.ShouldCheckAutomatically(@"D:\src\AdbDeviceVitals\bin\Release\AdbDeviceVitals.exe"), "dev exe");
        Equal(false, UpdateChecker.ShouldCheckAutomatically(@"D:\artifacts\tests\RenderSmokeTest.exe"), "test exe");
        Equal(true, UsbTetheringService.IsUsbFunctionChangeAcknowledged("setCurrentFunctions opId:1", string.Empty), "usb function ack");
        Equal(false, UsbTetheringService.IsUsbFunctionChangeAcknowledged("setCurrentFunctions opId:1", "Error communicating with UsbManager"), "usb function error");
        Equal(false, UsbTetheringService.IsUsbFunctionChangeAcknowledged(string.Empty, "Unknown command"), "usb function unknown");
    }

    private static void DeviceSelectionTests()
    {
        AdbDevice phone = new AdbDevice("M2102K1AC", "device", "Xiaomi 11");
        AdbDevice tablet = new AdbDevice("emulator-5554", "device", "Pixel Tablet");
        AdbDevice pending = new AdbDevice("0123456789ABCDEF", "unauthorized", "Test Phone");

        // 单设备且没有预设：保持原来的零配置行为。
        DeviceSelection single = DeviceSelection.Resolve(new List<AdbDevice> { phone }, string.Empty);
        Equal("M2102K1AC", single.Device == null ? null : single.Device.Serial, "auto single device");
        Equal(false, single.NeedsSelection, "auto single does not need a choice");
        Equal(false, single.PreferredMissing, "auto single has no missing preference");

        // 多设备且没有预设：必须让用户先选，不能默认拿第一台。
        DeviceSelection many = DeviceSelection.Resolve(new List<AdbDevice> { phone, tablet }, string.Empty);
        Equal(null, many.Device, "ambiguous devices has no target");
        Equal(true, many.NeedsSelection, "ambiguous devices needs a choice");
        Equal(2, many.AuthorizedCount, "ambiguous authorized count");

        // 预设命中列表里的第二台：顺序变化时仍然锁定它。
        DeviceSelection pinned = DeviceSelection.Resolve(new List<AdbDevice> { phone, tablet }, "emulator-5554");
        Equal("emulator-5554", pinned.Device == null ? null : pinned.Device.Serial, "pinned device wins over first");
        Equal(false, pinned.NeedsSelection, "pinned device is ready");

        // 记录的设备不在当前列表（只剩一台别的手机）：绝不悄悄降级到那一台。
        DeviceSelection missing = DeviceSelection.Resolve(new List<AdbDevice> { tablet }, "M2102K1AC");
        Equal(null, missing.Device, "missing preference never falls back");
        Equal(true, missing.PreferredMissing, "missing preference flagged");
        Equal(true, missing.NeedsSelection, "missing preference needs re-selection");
        Equal(true, missing.Message.IndexOf("重新选择", StringComparison.Ordinal) >= 0, "missing preference asks to reselect");

        // 多设备且预设不命中，同样要求重新选。
        DeviceSelection missingMany = DeviceSelection.Resolve(new List<AdbDevice> { phone, tablet }, "gone-1234");
        Equal(null, missingMany.Device, "missing preference with several devices has no target");
        Equal(true, missingMany.PreferredMissing, "missing preference with several devices flagged");

        // 预设设备在线但只是未授权：不能当成可用目标。
        DeviceSelection notAuthorized = DeviceSelection.Resolve(new List<AdbDevice> { pending, tablet }, "0123456789ABCDEF");
        Equal(null, notAuthorized.Device, "unauthorized preference is not usable");
        Equal(true, notAuthorized.PreferredMissing, "unauthorized preference treated as missing");
        Equal(1, notAuthorized.UnauthorizedCount, "unauthorized count");

        // 没有已授权设备时给原始原因，不弹「需要选择设备」。
        DeviceSelection none = DeviceSelection.Resolve(new List<AdbDevice> { pending }, string.Empty);
        Equal(null, none.Device, "no authorized device");
        Equal(false, none.NeedsSelection, "unauthorized only is not a selection problem");
        Equal("请在手机上允许这台电脑进行 USB 调试。", none.Message, "unauthorized message");
        DeviceSelection empty = DeviceSelection.Resolve(new List<AdbDevice>(), string.Empty);
        Equal("未找到已授权的 Android 设备。", empty.Message, "empty device list message");

        // 故障转移：预设掉线、只剩一台已授权手机时临时接管，且不改配置里的预设。
        DeviceSelection failover = DeviceSelection.ResolveWithFailover(
            new List<AdbDevice> { tablet }, "M2102K1AC", string.Empty);
        Equal("emulator-5554", failover.Device == null ? null : failover.Device.Serial, "failover picks sole device");
        Equal(false, failover.NeedsSelection, "failover does not need a choice");
        Equal(true, failover.JustSwitched, "failover reports the switch");
        Equal("M2102K1AC", failover.PreviousSerial, "failover remembers source");

        // 已切到备用机时不要因为又插了第三台而反复切换。
        DeviceSelection stay = DeviceSelection.ResolveWithFailover(
            new List<AdbDevice> { tablet, new AdbDevice("third-1234", "device", "Third") },
            "M2102K1AC", "emulator-5554");
        Equal("emulator-5554", stay.Device == null ? null : stay.Device.Serial, "active fallback stays");
        Equal(false, stay.JustSwitched, "staying is not a new switch");

        // 预设设备回来后立刻切回。
        DeviceSelection back = DeviceSelection.ResolveWithFailover(
            new List<AdbDevice> { phone, tablet }, "M2102K1AC", "emulator-5554");
        Equal("M2102K1AC", back.Device == null ? null : back.Device.Serial, "preferred device takes back over");
        Equal(true, back.SwitchBack, "switch back reported");

        // 多台候选且没有既有接管目标：仍要求用户明确选择，不能随机挑一台。
        DeviceSelection ambiguousFailover = DeviceSelection.ResolveWithFailover(
            new List<AdbDevice> { phone, tablet }, "gone-1234", string.Empty);
        Equal(null, ambiguousFailover.Device, "no blind failover with several candidates");
        Equal(true, ambiguousFailover.NeedsSelection, "several candidates still need selection");

        // 优先级：低优先级在用、高优先级重新连上 → 自动切过去并标记 SwitchBack。
        DeviceSelection promoted = DeviceSelection.ResolveWithPriority(
            new List<AdbDevice> { phone, tablet },
            new List<string> { "M2102K1AC", "emulator-5554" }, "M2102K1AC", "emulator-5554");
        Equal("M2102K1AC", promoted.Device == null ? null : promoted.Device.Serial, "higher priority takes over");
        Equal(true, promoted.SwitchBack, "higher priority reconnect reports switch");
        Equal("emulator-5554", promoted.PreviousSerial, "switch records source device");

        // 已在最高优先级设备上：不重复提示切换。
        DeviceSelection staying = DeviceSelection.ResolveWithPriority(
            new List<AdbDevice> { phone, tablet },
            new List<string> { "M2102K1AC", "emulator-5554" }, "M2102K1AC", "M2102K1AC");
        Equal("M2102K1AC", staying.Device == null ? null : staying.Device.Serial, "top priority stays");
        Equal(false, staying.SwitchBack, "staying on top priority is not a switch");
        Equal(false, staying.JustSwitched, "staying on top priority is not a failover");

        // 高优先级设备掉线：按优先级降到次高在线设备，标记 JustSwitched。
        DeviceSelection demoted = DeviceSelection.ResolveWithPriority(
            new List<AdbDevice> { tablet },
            new List<string> { "M2102K1AC", "emulator-5554" }, "M2102K1AC", "M2102K1AC");
        Equal("emulator-5554", demoted.Device == null ? null : demoted.Device.Serial, "fall to next priority when top offline");
        Equal(true, demoted.JustSwitched, "priority demotion reports switch");

        // 没有优先级配置：沿用旧的预设设备 + 故障转移行为。
        DeviceSelection noPriority = DeviceSelection.ResolveWithPriority(
            new List<AdbDevice> { phone, tablet }, new List<string>(), "M2102K1AC", "emulator-5554");
        Equal("M2102K1AC", noPriority.Device == null ? null : noPriority.Device.Serial, "no priority keeps preferred behavior");
        Equal(true, noPriority.SwitchBack, "no priority still reports switch back");

        Equal(true, DeviceSelection.IsAuthorized(phone), "device state authorized");
        Equal(false, DeviceSelection.IsAuthorized(pending), "unauthorized state rejected");
        Equal(true, DeviceSelection.IsValidSerial("emulator-5554"), "valid serial");
        Equal(false, DeviceSelection.IsValidSerial("bad serial; rm -rf"), "serial injection rejected");
        Equal(false, DeviceSelection.IsValidSerial(string.Empty), "empty serial rejected");
        Equal("01234567…EF00", DeviceSelection.ShortSerial("0123456789ABCDEF00"), "short serial");
        Equal("0123456789ABCDEF", DeviceSelection.ShortSerial("0123456789ABCDEF"), "short serial keeps 16 chars");
    }

    private static void TetherQuotaTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "quota-" + Guid.NewGuid().ToString("N"));
        var main = new ManagedDevice("main", 0, 1, TrafficCarrier.Broadnet);
        var backup = new ManagedDevice("backup", 0, 2, TrafficCarrier.Telecom, remainingThresholdG: 1.25);
        var managed = new[] { main, backup };
        var devices = new[] { new AdbDevice("main", "device", ""), new AdbDevice("backup", "device", "") };
        IList<string> priority = ManagedDeviceStore.PrioritySerials(managed);
        var quota = new TetherQuota(dir);
        BroadnetTraffic Reading(double kb) => new BroadnetTraffic { Packages = { new BroadnetPackage { RemainKb = kb } } };
        string Target() => DeviceSelection.ResolveForSharing(devices, priority, "main", "main", quota.LowOnlineSerials()).Device?.Serial;
        try
        {
            quota.UpdateOnlineAsync(devices, managed, null).GetAwaiter().GetResult();
            Equal("main", Target(), "unknown quota retains priority");
            quota.Record(TrafficCarrier.Broadnet, Reading(5 * 1048576));
            Equal("main", Target(), "threshold equality permits sharing");
            quota.Record(TrafficCarrier.Broadnet, Reading(5 * 1048576 - 1));
            Equal("backup", Target(), "one KB below threshold switches to backup");
            quota.Record(TrafficCarrier.Broadnet, Reading(double.NaN));
            Equal("backup", Target(), "invalid reading preserves low quota");
            quota.Record(TrafficCarrier.Telecom, Reading(0));
            Equal(null, Target(), "all low stops sharing");
            quota = new TetherQuota(dir);
            quota.UpdateOnlineAsync(devices, managed, null).GetAwaiter().GetResult();
            Equal(null, Target(), "restart retains exhausted quotas");
            var renewed = Reading(3 * 1048576);
            renewed.Packages.Add(new BroadnetPackage { RemainKb = 2 * 1048576 });
            quota.Record(TrafficCarrier.Broadnet, renewed);
            Equal("main", Target(), "renewed quota restores priority");
            Equal(5.0, ManagedDeviceStore.Parse("legacy|-1|1|1")[0].RemainingThresholdG, "legacy threshold");
            foreach (double threshold in new[] { 1.0, 1.25, 1e20 })
            {
                var custom = new ManagedDevice("a", 0, 3, TrafficCarrier.None, false, true, threshold);
                var saved = ManagedDeviceStore.Parse(ManagedDeviceStore.Serialize(new[] { custom }))[0];
                Equal(threshold, saved.RemainingThresholdG, "custom threshold round trip");
                Equal(true, saved.AutoScreenOff, "threshold preserves other options");
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static void ManagedDeviceTests()
    {
        // 解析与去重、按数字优先级排序。
        string text = "b522a8f6|1|2|1;912524510B44|-1|1|2;b522a8f6|0|9|0";
        IList<ManagedDevice> devices = ManagedDeviceStore.Parse(text);
        Equal(2, devices.Count, "managed parse dedupe");
        Equal("912524510B44", devices[0].Serial, "managed priority ascending first");
        Equal("b522a8f6", devices[1].Serial, "managed priority ascending second");
        Equal(1, devices[0].Priority, "managed priority value");
        Equal(2, devices[1].Priority, "managed second priority value");
        Equal(ManagedDevice.AutoSlot, devices[0].Slot, "managed auto slot");
        Equal(TrafficCarrier.Telecom, devices[0].Carrier, "managed carrier telecom");
        Equal(TrafficCarrier.Broadnet, devices[1].Carrier, "managed carrier broadnet");

        // 序列化往返。
        string serialized = ManagedDeviceStore.Serialize(devices);
        IList<ManagedDevice> roundTrip = ManagedDeviceStore.Parse(serialized);
        Equal(2, roundTrip.Count, "managed roundtrip count");
        Equal(true, roundTrip[0].MeteredOnUsb, "existing device defaults to metered");
        Equal(false, roundTrip[0].AutoScreenOff, "existing device defaults to no automatic sleep");
        foreach (bool metered in new[] { false, true })
        {
            var device = new ManagedDevice("optedIn", 1, 1, TrafficCarrier.Telecom, metered, true);
            var saved = ManagedDeviceStore.Parse(ManagedDeviceStore.Serialize(new[] {
                device.With(device.Serial, 0, 2, TrafficCarrier.Broadnet) }))[0];
            Equal(true, saved.AutoScreenOff, "auto screen off survives save and edit");
            Equal(metered, saved.MeteredOnUsb, "auto screen off independent of metering");
        }
        Equal(false, ManagedDeviceStore.Parse("legacy|-1|1|0|0")[0].AutoScreenOff, "legacy manual metering");
        var manual = new ManagedDevice("manual", 1, 2, TrafficCarrier.None, false);
        var mixed = ManagedDeviceStore.Parse(ManagedDeviceStore.Serialize(new[] {
            roundTrip[0], manual.With(manual.Serial, 0, 3, TrafficCarrier.Telecom) }));
        Equal(true, mixed[0].MeteredOnUsb, "metered preference is per device");
        Equal(false, mixed[1].MeteredOnUsb, "manual preference survives edit and reload");
        Equal("serial123", UsbTetherAdapter.PhoneSerial(@"USB\VID_1234&PID_1234\serial123"), "USB phone serial");
        Equal(null, UsbTetherAdapter.PhoneSerial(@"USB\VID_1234&PID_1234&MI_00\serial123"), "ignore USB function id");
        Equal(null, UsbTetherAdapter.PhoneSerial(@"PCI\VEN_1234\serial123"), "ignore non-USB serial");
        Equal("912524510B44|-1|1|2;b522a8f6|1|2|1", serialized, "managed serialized format");

        // 旧配置迁移：优先级顺序即优先级，预设设备排最后，运营商沿用映射。
        IList<ManagedDevice> migrated = ManagedDeviceStore.Migrate(
            "b522a8f6;912524510B44", "extraSerial", "b522a8f6|1");
        Equal(3, migrated.Count, "managed migrate count");
        Equal("b522a8f6", migrated[0].Serial, "managed migrate priority order");
        Equal(1, migrated[0].Priority, "managed migrate first priority=1");
        Equal(TrafficCarrier.Broadnet, migrated[0].Carrier, "managed migrate carrier");
        Equal(ManagedDevice.AutoSlot, migrated[0].Slot, "managed migrate auto slot");
        Equal("extraSerial", migrated[2].Serial, "managed migrate target last");

        // 设置文件：无 ManagedDevices 时自动迁移，不丢旧配置。
        SettingsData legacy = new SettingsData
        {
            TargetDeviceSerial = "912524510B44",
            DevicePriority = "b522a8f6",
            CarrierByDevice = "912524510B44|2"
        };
        SettingsData parsedLegacy = SettingsFile.Parse(SettingsFile.Serialize(legacy));
        Equal(2, ManagedDeviceStore.Parse(parsedLegacy.ManagedDevices).Count,
            "settings legacy auto migrated to managed");

        // Normalize：受管设备刷新三个旧字段，自动切换照旧读 DevicePriority。
        SettingsData normalized = new SettingsData
        {
            ManagedDevices = "aaa|0|3|0;bbb|1|1|2"
        };
        SettingsFile.Normalize(normalized);
        Equal("bbb;aaa", normalized.DevicePriority, "normalize derives priority order");
        Equal("bbb", normalized.TargetDeviceSerial, "normalize derives preferred serial");
    }

    private static void SettingsFileTests()
    {
        // 完整往返：路径里的反斜杠、引号和中文都必须原样回来。
        SettingsData original = new SettingsData
        {
            Schema = 2,
            AdbDirectory = @"C:\工具\adb ""tools""\platform-tools",
            TargetDeviceSerial = "b522a8f6",
            RunAtStartup = true,
            AutoEnableUsbTethering = true,
            AutoRecoverUsbTethering = true,
            AutoStartPcHotspot = false,
            SmsSyncEnabled = true,
            SmsToastEnabled = false,
            SmsSenderFilter = "10086, 95555",
            LastUpdateCheckUtc = new DateTime(2026, 11, 8, 3, 0, 0, DateTimeKind.Utc)
        };
        string json = SettingsFile.Serialize(original);
        SettingsData parsed = SettingsFile.Parse(json);
        Equal(2, parsed.Schema, "settings schema");
        Equal(original.AdbDirectory, parsed.AdbDirectory, "settings adb directory escaped");
        Equal("b522a8f6", parsed.TargetDeviceSerial, "settings serial");
        Equal(true, parsed.RunAtStartup, "settings run at startup");
        Equal(true, parsed.AutoEnableUsbTethering, "settings auto usb tethering");
        Equal(true, parsed.AutoRecoverUsbTethering, "settings auto recover usb tethering");
        Equal(false, parsed.AutoStartPcHotspot, "settings auto hotspot");
        Equal(true, parsed.SmsSyncEnabled, "settings sms sync enabled");
        Equal(false, parsed.SmsToastEnabled, "settings toast flag");
        Equal("10086, 95555", parsed.SmsSenderFilter, "settings sender filter");
        Equal(true, json.IndexOf("\"SmsSyncEnabled\": true", StringComparison.Ordinal) >= 0,
            "settings sms flag serialized");
        Equal(true, json.IndexOf("\"AutoRecoverUsbTethering\": true", StringComparison.Ordinal) >= 0,
            "settings recover flag serialized");
        Equal(original.LastUpdateCheckUtc.Value.ToString("o"),
            parsed.LastUpdateCheckUtc.HasValue ? parsed.LastUpdateCheckUtc.Value.ToString("o") : null,
            "settings update timestamp");

        // 空文件 / 缺字段 / 未知字段：用默认值，不能被无关内容带偏。
        const string currentDevices = "demo|1|2|2|0|1|6.25;legacy|0|1|1";
        const string oldDevices = "demo|1|2|2|0|1|6.25|18900000000|1;legacy|0|1|1";
        string oldSettings = "{\"Extra\":\"untouched\",\"ManagedDevices\":\"" + oldDevices + "\"}";
        string cleaned = SettingsFile.RemoveLegacyLoginFields(oldSettings);
        Equal(oldSettings.Replace(oldDevices, currentDevices), cleaned, "remove legacy login data only");
        Equal(cleaned, SettingsFile.RemoveLegacyLoginFields(cleaned), "settings cleanup is idempotent");
        Equal(ManagedDeviceStore.Serialize(ManagedDeviceStore.Parse(currentDevices)),
            ManagedDeviceStore.Serialize(ManagedDeviceStore.Parse(oldDevices)), "legacy device options survive saving");

        SettingsData empty = SettingsFile.Parse("{}");
        Equal(1, empty.Schema, "empty settings schema");
        Equal(string.Empty, empty.AdbDirectory, "empty settings adb directory");
        Equal(false, empty.RunAtStartup, "empty settings startup flag");
        Equal(false, empty.LastUpdateCheckUtc.HasValue, "empty settings timestamp");
        Equal(false, empty.SmsSyncEnabled, "empty settings sms sync off");
        Equal(true, empty.SmsToastEnabled, "empty settings toast on");
        Equal(string.Empty, empty.SmsSenderFilter, "empty settings sender filter");
        Equal(string.Empty, SettingsFile.Parse(string.Empty).TargetDeviceSerial, "null text is safe");
        Equal(true, SettingsFile.Parse("{\"Unknown\": \"x\", \"RunAtStartup\": true}").RunAtStartup,
            "unknown setting ignored");
        Equal(false, SettingsFile.Parse("{\"RunAtStartup\": true}").AutoRecoverUsbTethering,
            "missing recover flag defaults off in old files");
        Equal(false, SettingsFile.Parse("{\"RunAtStartup\": true}").SmsSyncEnabled,
            "missing sms flag defaults off in old files");
        Equal(false, SettingsFile.Parse("{\"SmsSyncEnabled\": false}").SmsSyncEnabled,
            "sms flag can be turned off");
        Equal(true, SettingsFile.Parse("{\"AutoRecoverUsbTethering\": true}").AutoRecoverUsbTethering,
            "recover flag parsed");

        // 写坏一项不能丢掉整份配置。
        SettingsData broken = SettingsFile.Parse("{\"AutoStartPcHotspot\": true, broken");
        Equal(true, broken.AutoStartPcHotspot, "tolerant parse keeps good fields");
        Equal(false, SettingsFile.Parse("{\"RunAtStartup\": \"yes\"}").RunAtStartup,
            "non-boolean value rejected");
        Equal(false, SettingsFile.Parse("{\"LastUpdateCheckUtc\": \"nope\"}").LastUpdateCheckUtc.HasValue,
            "bad timestamp ignored");
        Equal(true, SettingsFile.Serialize(null).IndexOf("\"schema\": 2", StringComparison.Ordinal) >= 0,
            "serialize null uses schema 2 defaults");

        // Schema 2 结构化 Devices 数组往返与优先覆盖旧 ManagedDevices。
        SettingsData schema2 = new SettingsData
        {
            ManagedDevices = "dev-a|1|1|2|0|1|8.5;dev-b|-1|2|1"
        };
        string schema2Json = SettingsFile.Serialize(schema2);
        Equal(true, schema2Json.IndexOf("\"Devices\": [", StringComparison.Ordinal) >= 0, "schema 2 writes Devices array");
        Equal(true, schema2Json.IndexOf("\"Carrier\": \"Telecom\"", StringComparison.Ordinal) >= 0, "schema 2 writes carrier enum name");
        SettingsData schema2Round = SettingsFile.Parse(schema2Json);
        Equal(2, schema2Round.Schema, "schema 2 roundtrip version");
        IList<ManagedDevice> schema2Devices = ManagedDeviceStore.Parse(schema2Round.ManagedDevices);
        Equal(2, schema2Devices.Count, "schema 2 device count");
        Equal("dev-a", schema2Devices[0].Serial, "schema 2 device 0 serial");
        Equal(TrafficCarrier.Telecom, schema2Devices[0].Carrier, "schema 2 device 0 carrier");
        Equal(false, schema2Devices[0].MeteredOnUsb, "schema 2 device 0 metered");
        Equal(true, schema2Devices[0].AutoScreenOff, "schema 2 device 0 screen off");
        Near(8.5, schema2Devices[0].RemainingThresholdG, "schema 2 device 0 threshold");

        // 手改 Devices 数组优先于旧 ManagedDevices 管道串。
        string overrideJson = "{\"schema\":2,\"ManagedDevices\":\"old|0|1|1\",\"Devices\":[{\"Serial\":\"new-phone\",\"Slot\":0,\"Priority\":1,\"Carrier\":\"Broadnet\",\"MeteredOnUsb\":true,\"AutoScreenOff\":true,\"RemainingThresholdG\":12}]}";
        SettingsData overridden = SettingsFile.Parse(overrideJson);
        IList<ManagedDevice> overriddenList = ManagedDeviceStore.Parse(overridden.ManagedDevices);
        Equal(1, overriddenList.Count, "structured Devices overrides legacy string");
        Equal("new-phone", overriddenList[0].Serial, "structured Devices serial wins");
        Equal(TrafficCarrier.Broadnet, overriddenList[0].Carrier, "structured Devices carrier wins");
        Equal(true, overriddenList[0].AutoScreenOff, "structured Devices autoScreenOff wins");
        Near(12.0, overriddenList[0].RemainingThresholdG, "structured Devices threshold wins");

        // \u 转义与控制字符。
        SettingsData unicode = SettingsFile.Parse("{\"TargetDeviceSerial\": \"ab\\u0063d\", \"AdbDirectory\": \"a\\tb\"}");
        Equal("abcd", unicode.TargetDeviceSerial, "unicode escape");
        Equal("a\tb", unicode.AdbDirectory, "tab escape");
        Equal(true, SettingsFile.Serialize(unicode).IndexOf("a\\tb", StringComparison.Ordinal) >= 0,
            "control character re-escaped");
    }

    private static void SmsParserTests()
    {
        string normal = "Row: 0 _id=10632, address=10099, date=1793353114426, body=您的验证码是 123456\n";
        IList<SmsMessage> rows = SmsRowParser.Parse(normal);
        Equal(1, rows.Count, "sms single row");
        Equal(10632L, rows[0].Id, "sms id");
        Equal("10099", rows[0].Address, "sms address");
        Equal(1793353114426L, rows[0].DateMs, "sms date");
        Equal("您的验证码是 123456", rows[0].Body, "sms body");
        Equal(true, rows[0].ReceivedAt != DateTime.MinValue, "sms local time");

        // 正文里的逗号、等号、甚至 body= 都不能把记录切断。
        string tricky = "Row: 0 _id=5, address=+8613800000000, date=1793353114426, body=金额=12, 剩余 3, body=abc\n"
            + "Row: 1 _id=6, address=95555, date=1793353114427, body=第二条\n";
        IList<SmsMessage> trickyRows = SmsRowParser.Parse(tricky);
        Equal(2, trickyRows.Count, "sms two rows with punctuation");
        Equal("金额=12, 剩余 3, body=abc", trickyRows[0].Body, "sms body keeps commas and equals");
        Equal("第二条", trickyRows[1].Body, "sms second row body");

        // 实测有短信正文带换行：一条 Row 会横跨多个物理行，必须并回同一条记录。
        string multiline = "Row: 0 _id=7, address=10086, date=1793353114426, body=第一行\n第二行\n"
            + "Row: 1 _id=8, address=10010, date=1793353114427, body=下一条\n";
        IList<SmsMessage> multilineRows = SmsRowParser.Parse(multiline);
        Equal(2, multilineRows.Count, "sms rows with multiline body");
        Equal("第一行\n第二行", multilineRows[0].Body, "sms multiline body preserved");
        Equal("下一条", multilineRows[1].Body, "sms row after multiline body");

        Equal(0, SmsRowParser.Parse("No result found.\n").Count, "sms no-result output");
        Equal(true, SmsRowParser.IsEmptyResult("No result found."), "sms empty result marker");
        Equal(0, SmsRowParser.Parse(string.Empty).Count, "sms empty output");
        Equal(0, SmsRowParser.Parse("Noise before rows\nRow: 0 address=1, date=2, body=x\n").Count,
            "sms row without id is skipped");
        Equal("ok", SmsRowParser.Parse("Noise before rows\nRow: 0 _id=9, address=1, date=2, body=ok\n")[0].Body,
            "sms leading noise ignored");

        Equal(true, SmsRowParser.IsPermissionDenied(
            "Permission Denial: reading com.android.providers.telephony requires android.permission.READ_SMS", string.Empty),
            "sms permission denial detected");
        Equal(true, SmsRowParser.IsPermissionDenied(string.Empty, "java.lang.SecurityException: READ_SMS"),
            "sms security exception detected");
        Equal(false, SmsRowParser.IsPermissionDenied(normal, string.Empty), "sms normal output is not a permission error");

        Equal("a b c", SmsRowParser.OneLine("a\r\nb   c\n"), "sms one-line preview");
        Equal(DateTime.MinValue, SmsRowParser.ToLocalTime(0), "sms invalid date is safe");
    }

    private static void SmsEnhancements()
    {
        // 默认值：读短信要显式开启，Windows 通知默认尝试但允许回退。
        SettingsData defaults = new SettingsData();
        Equal(false, defaults.SmsSyncEnabled, "sms sync defaults off");
        Equal(true, defaults.SmsToastEnabled, "toast defaults on");
        Equal(string.Empty, defaults.SmsSenderFilter, "sender filter defaults empty");

        string encoded = SettingsFile.Serialize(new SettingsData
        {
            SmsToastEnabled = false,
            SmsSenderFilter = "a\"b\\c"
        });
        SettingsData roundTrip = SettingsFile.Parse(encoded);
        Equal("a\"b\\c", roundTrip.SmsSenderFilter, "sender filter escaped round trip");
        Equal(false, roundTrip.SmsToastEnabled, "toast flag parsed");

        // 验证码提取：关键词优先，纯数字只在唯一数字块时认，余额/订单不算。
        Equal("123456", SmsCodeExtractor.Extract("【XX】您的验证码是 123456，10 分钟内有效。"), "sms code zh");
        Equal("482913", SmsCodeExtractor.Extract("Your code: 482913. Do not share it."), "sms code en");
        Equal("654321", SmsCodeExtractor.Extract("654321"), "sms code standalone");
        Equal(string.Empty, SmsCodeExtractor.Extract("您的订单 12345678 已发货"), "sms code skips long number");
        Equal(string.Empty, SmsCodeExtractor.Extract("账户余额 123456 元"), "sms code skips balance");
        Equal(string.Empty, SmsCodeExtractor.Extract("订单 1234，金额 5678"), "sms code skips multiple numbers");
        Equal(true, SmsCodeExtractor.HasCode("验证码 4321"), "sms code has code");
        Equal(false, SmsCodeExtractor.HasCode("纯文字通知"), "sms code plain text");

        // 发件人过滤只影响提醒，不决定收不收短信。
        Equal(4, SmsSenderFilter.Keywords("10086, 95555; 1069|abc").Length, "sender filter keyword count");
        Equal(true, SmsSenderFilter.Matches(string.Empty, "任意"), "empty filter matches all");
        Equal(true, SmsSenderFilter.Matches("10086,95555", "+8610086"), "sender filter substring");
        Equal(false, SmsSenderFilter.Matches("10086", "95555"), "sender filter excludes others");
        Equal(false, SmsSenderFilter.Matches("10086", string.Empty), "sender filter needs address");

        List<SmsMessage> batch = new List<SmsMessage>
        {
            new SmsMessage(1, "99999", "x", 1, DateTime.MinValue),
            new SmsMessage(2, "10086", "y", 2, DateTime.MinValue)
        };
        Equal(true, SmsSenderFilter.ShouldNotify("10086", batch), "sender filter notifies on match");
        Equal(false, SmsSenderFilter.ShouldNotify("95555", batch), "sender filter suppresses unmatched batch");
        Equal(false, SmsSenderFilter.ShouldNotify(string.Empty, new List<SmsMessage>()), "sender filter empty batch");
    }

    private static async Task UsbInternetTests()
    {
        var clock = DateTime.UtcNow;
        var guard = new UsbInternetWatchdog();
        guard.Select("p1");
        Equal(false, guard.Observe(UsbInternetState.GatewayUnavailable, clock, true), "one failure leaves USB alone");
        Equal(false, guard.Due(clock.AddSeconds(4), true), "network event respects debounce");
        Equal(true, guard.Due(clock.AddSeconds(5), false), "retry after five seconds");
        guard.Observe(UsbInternetState.Internet, clock.AddSeconds(5), true);
        Equal(false, guard.Observe(UsbInternetState.NoInternet, clock.AddSeconds(10), true), "new failure after success");
        Equal(false, guard.Observe(UsbInternetState.NoInternet, clock.AddSeconds(15), true), "second failure");
        Equal(true, guard.Observe(UsbInternetState.NoInternet, clock.AddSeconds(20), true), "third failure schedules recovery");
        Equal(false, guard.Observe(UsbInternetState.NoInternet, clock.AddMinutes(2), true), "cooldown avoids repeated resets");
        var actions = new List<string>();
        Task<bool> Change(string serial, bool enabled)
        {
            actions.Add(serial + (enabled ? "+" : "-"));
            return Task.FromResult(true);
        }
        Task<bool> Verify(string serial) { actions.Add("test:" + serial); return Task.FromResult(serial == "p3"); }
        string selected = await guard.RecoverAsync("p1", UsbInternetState.GatewayUnavailable, new[] { "p2", "p3" }, Change, Verify, default);
        Equal("p3", selected, "select verified candidate");
        Equal("p1-,p1+,test:p1,p2+,test:p2,p2-,p3+,test:p3", string.Join(",", actions), "cycle primary, rollback failed trial, verify before switching");
        var excluded = new HashSet<string>();
        var devices = new List<AdbDevice> { new("p1", "device", ""), new("p2", "device", ""), new("p3", "device", "") };
        guard.ExcludeFailed(devices, new[] { "p1","p2","p3" }, excluded);
        Equal(true, excluded.SetEquals(new[] { "p1","p2" }), "keep the verified backup selected");
        excluded.Clear();
        excluded.Add("p3");
        guard.ExcludeFailed(devices, new[] { "p1","p2","p3" }, excluded);
        Equal(true, excluded.SetEquals(new[] { "p3" }), "retain quota exclusion when backup becomes ineligible");
        actions.Clear();
        selected = await guard.RecoverAsync("p1", UsbInternetState.NoInternet, Array.Empty<string>(), Change, Verify, default);
        Equal("", selected, "offline with no backup");
        Equal(0, actions.Count, "reachable gateway avoids USB resets");
        selected = await guard.RecoverAsync("p1", UsbInternetState.GatewayUnavailable, new[] { "p2" }, Change,
            serial => Task.FromResult(serial == "p1"), default);
        Equal("p1", selected, "working primary retained after verifying repair");
        Equal("p1-,p1+", string.Join(",", actions), "no backup touched after successful repair");
        actions.Clear();
        selected = await guard.RecoverAsync("p1", UsbInternetState.NoInternet, new[] { "p2", "p3" }, (serial, enable) =>
        {
            actions.Add(serial + (enable ? "+" : "-"));
            return Task.FromResult(enable);
        }, serial => Task.FromResult(false), default);
        Equal("", selected, "failed rollback does not commit a switch");
        Equal("p2+,p2-", string.Join(",", actions), "avoid starting a third device before failed trial stops");
        guard.Select("p2");
        Equal(false, guard.ConfirmedFault, "new target has independent confirmation");
        for (int i = 0; i < 4; i++)
            Equal(false, guard.Observe(UsbInternetState.NoInternet, clock.AddSeconds(5 * i), false), "monitor-only never schedules recovery");

        string testSerial = Environment.GetEnvironmentVariable("ADV_TEST_ONLINE_USB_SERIAL");
        if (!string.IsNullOrEmpty(testSerial))
        {
            var actual = await UsbInternetProbe.CheckAsync(testSerial, default);
            Console.WriteLine("Read-only USB Internet probe: " + actual);
            Equal(UsbInternetState.Internet, actual, "live HTTP probe bound to selected phone");
        }
    }

    private static void UsbTetherWatchdogTests()
    {
        DateTime t = new DateTime(2026, 11, 11, 5, 0, 0, DateTimeKind.Utc);
        DeviceSnapshot on = new DeviceSnapshot { Connected = true, UsbTetheringActive = true, DeviceSerial = "device-a" };
        DeviceSnapshot off = new DeviceSnapshot { Connected = true, UsbTetheringActive = false, DeviceSerial = "device-a" };
        DeviceSnapshot offline = new DeviceSnapshot { Connected = false, UsbTetheringActive = false, DeviceSerial = "device-a" };

        // 启动后本来就没开过：守护不主动开，首次开启归「启动后自动开启」那个开关管。
        UsbTetherWatchdog cold = new UsbTetherWatchdog();
        Equal(false, cold.Observe(off, t, true, false, false), "cold start does not enable");
        Equal(false, cold.Observe(off, t.AddSeconds(120), true, false, false), "cold start stays quiet");

        // 开过之后掉线：连续确认一段时间才动手，失败后按冷却间隔重试。
        UsbTetherWatchdog warm = new UsbTetherWatchdog();
        Equal(false, warm.Observe(on, t, true, false, false), "active state is quiet");
        Equal(false, warm.Observe(off, t.AddSeconds(2), true, false, false), "first inactive sample waits");
        Equal(false, warm.Observe(off, t.AddSeconds(10), true, false, false), "check interval throttles");
        Equal(true, warm.Observe(off, t.AddSeconds(22), true, false, false), "recovers after confirm window");
        Equal(false, warm.Observe(off, t.AddSeconds(42), true, false, false), "retry cooldown blocks second attempt");
        Equal(false, warm.Observe(off, t.AddSeconds(62), true, false, false), "still cooling down");
        Equal(true, warm.Observe(off, t.AddSeconds(82), true, false, false), "retry allowed after cooldown");

        // 开关关闭、设备掉线、别的 USB 切换任务在跑：一律不插手。
        UsbTetherWatchdog guarded = new UsbTetherWatchdog();
        Equal(false, guarded.Observe(on, t, true, false, false), "guarded sees active");
        Equal(false, guarded.Observe(off, t.AddSeconds(30), false, false, false), "disabled setting blocks recovery");
        Equal(false, guarded.Observe(offline, t.AddSeconds(60), true, false, false), "offline device blocks recovery");
        Equal(false, guarded.Observe(off, t.AddSeconds(90), true, false, true), "busy switch blocks recovery");

        // 手动关过共享就暂停，重新手动打开（或在设置里重新启用守护）才恢复。
        guarded.NoteManualOff();
        Equal(false, guarded.Observe(off, t.AddSeconds(150), true, false, false), "manual off suspends recovery");
        guarded.NoteManualOn();
        Equal(false, guarded.Observe(off, t.AddSeconds(170), true, false, false), "manual on still needs confirm");
        Equal(true, guarded.Observe(off, t.AddSeconds(190), true, false, false), "manual on resumes recovery");

        // 开了「启动后自动开启」时，即使还没观察到共享开着，也按本来就该开着处理。
        UsbTetherWatchdog assumed = new UsbTetherWatchdog();
        Equal(false, assumed.Observe(off, t, true, true, false), "assumed active still waits");
        Equal(true, assumed.Observe(off, t.AddSeconds(20), true, true, false), "startup auto-enable covers a cold drop");

        // 恢复成功后重新读到已开启，不再继续折腾。
        UsbTetherWatchdog recovered = new UsbTetherWatchdog();
        Equal(false, recovered.Observe(on, t, true, false, false), "recovered sees active");
        Equal(false, recovered.Observe(off, t.AddSeconds(20), true, false, false), "recovered waits");
        Equal(true, recovered.Observe(off, t.AddSeconds(40), true, false, false), "recovered triggers");
        Equal(false, recovered.Observe(on, t.AddSeconds(60), true, false, false), "active again is quiet");
    }

    /// <summary>
    /// 回归：设置保存后会同时启动 USB 自动开启、电脑热点和 ADB daemon 恢复，多个
    /// TetherLog 实例并发写同一文件；旧版实例级锁 + File.AppendAllText(FileShare.Read)
    /// 会抛 IOException 并冒泡成「USB 网络共享」错误气泡。
    /// </summary>
    private static void AnomalyLogTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vitals-anomalies-" + Guid.NewGuid().ToString("N"));
        var t = new DateTimeOffset(2026, 11, 27, 8, 0, 0, TimeSpan.FromHours(8));
        var sample = new DeviceSnapshot { Connected = true, DeviceSerial = "one", DeviceModel = "Phone" };
        try
        {
            var log = new AnomalyLog(dir);
            log.Observe(sample, t);
            Equal(0, log.Entries.Count, "unknown signal and temperature are not anomalies");
            sample.RsrpDbm = -105;
            sample.BatteryTemperatureC = 44.9;
            log.Observe(sample, t);
            Equal(0, log.Entries.Count, "normal thresholds");
            sample.SinrDb = 4;
            sample.BatteryTemperatureC = 45;
            sample.ThermalStatus = 3;
            log.Observe(sample, t);
            Equal(3, log.Entries.Count, "weak SINR, hot battery and thermal limit recorded together");
            log.Observe(sample, t.AddSeconds(3));
            Equal(3, log.Entries.Count, "ongoing conditions deduplicated");
            sample.SinrDb = 10;
            log.Observe(sample, t.AddSeconds(6));
            sample.RsrpDbm = -110;
            log.Observe(sample, t.AddSeconds(9));
            Equal(4, log.Entries.Count, "recovered signal can become weak again");
            Equal("信号弱", log.Entries[0].Kind, "newest event first");
            Equal(true, log.Entries[0].Detail.Contains("-110 dBm"), "signal reading retained");
            sample.DeviceSerial = "two";
            log.Observe(sample, t.AddSeconds(12));
            Equal(7, log.Entries.Count, "conditions tracked independently after device switch");
            sample.Connected = false;
            sample.Error = "设备未连接";
            log.Observe(sample, t.AddSeconds(15));
            log.Observe(sample, t.AddSeconds(18));
            Equal(8, log.Entries.Count, "one disconnect event");
            var loaded = new AnomalyLog(dir);
            loaded.Maintain(t.AddHours(72));
            Equal(5, loaded.Entries.Count, "restart removes events exactly 72 hours old");
            Equal(5, File.ReadAllLines(Path.Combine(dir, "anomalies.jsonl")).Length, "expired entries removed on disk");
            loaded.Maintain(t.AddHours(73));
            Equal(0, loaded.Entries.Count, "idle journal expires without new events");
            var restarted = new AnomalyLog(dir);
            restarted.Maintain(t.AddHours(73));
            Equal(0, restarted.Entries.Count, "expired entries stay removed");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static void LogRobustness()
    {
        string directory = Path.Combine(Path.GetTempPath(), "adv-log-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            string file = Path.Combine(directory, "tether.log");
            TetherLog[] logs = { new TetherLog(file), new TetherLog(file), new TetherLog(file) };
            const int workers = 6;
            const int perWorker = 40;
            Thread[] threads = new Thread[workers];
            Exception failure = null;
            for (int i = 0; i < workers; i++)
            {
                int index = i;
                threads[i] = new Thread((ThreadStart)delegate
                {
                    try
                    {
                        for (int n = 0; n < perWorker; n++)
                            logs[index % logs.Length].Write("worker " + index + " line " + n);
                    }
                    catch (Exception ex) { failure = ex; }
                });
                threads[i].Start();
            }
            foreach (Thread thread in threads) thread.Join();
            Equal(null, failure, "concurrent tether log must not throw");
            Equal(workers * perWorker, File.ReadAllLines(file).Length, "concurrent tether log must not lose lines");

            // 外部程序（记事本 / 杀软 / 旧进程）独占文件时，只丢这一行日志，不阻断业务。
            using (FileStream hold = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Exception blocked = null;
                try { new TetherLog(file).Write("blocked"); } catch (Exception ex) { blocked = ex; }
                Equal(null, blocked, "locked tether log must not throw");
            }

            DeviceSnapshot sample = new DeviceSnapshot();
            sample.Connected = true;
            sample.DeviceSerial = "serial-alpha";
            sample.UsbTetheringClients = 2;
            string csvDirectory = Path.Combine(directory, "csv");
            CsvLogger csv = new CsvLogger(csvDirectory);
            csv.Append(sample);
            string csvFile = Path.Combine(csvDirectory,
                sample.Timestamp.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".csv");
            Equal(true, File.Exists(csvFile), "csv log should be written");
            string[] csvLines = File.ReadAllLines(csvFile);
            Equal(true, csvLines[0].EndsWith(",device_serial,usb_tether_clients", StringComparison.Ordinal), "csv header includes device_serial and usb_tether_clients");
            Equal(15, csvLines[1].Split(',').Length, "csv row has 15 columns");
            Equal(true, csvLines[1].EndsWith(",\"serial-alpha\",2", StringComparison.Ordinal), "csv row records device serial and usb clients");
            using (FileStream hold = new FileStream(csvFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Exception blocked = null;
                try { csv.Append(sample); } catch (Exception ex) { blocked = ex; }
                Equal(null, blocked, "locked csv log must not throw");
            }

            // 兼容旧版 13 列表头 CSV：追加行保持 13 列不串列。
            string legacyDir = Path.Combine(directory, "csv-legacy");
            Directory.CreateDirectory(legacyDir);
            string legacyFile = Path.Combine(legacyDir,
                sample.Timestamp.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".csv");
            File.WriteAllText(legacyFile,
                "timestamp,battery_percent,temperature_c,voltage_v,power_source,network,rsrp_dbm,rsrq_db,sinr_db,download_mbps,upload_mbps,hotspot_clients,thermal_status\n",
                new System.Text.UTF8Encoding(false));
            new CsvLogger(legacyDir).Append(sample);
            string[] legacyLines = File.ReadAllLines(legacyFile);
            Equal(2, legacyLines.Length, "legacy csv appended one row");
            Equal(13, legacyLines[1].Split(',').Length, "legacy csv row keeps 13 columns");

            // RotatingFileLog 超限滚动裁剪：原地保留完整行尾部，不截断 UTF-8 字符。
            string rotatingFile = Path.Combine(directory, "rotating.log");
            using (StreamWriter writer = new StreamWriter(rotatingFile, false, new System.Text.UTF8Encoding(false)))
            {
                for (int i = 0; i < 120; i++)
                    writer.WriteLine($"line-{i:000}-中文诊断内容-abcdefghijklmnopqrstuvwxyz");
            }
            long beforeLen = new FileInfo(rotatingFile).Length;
            Equal(true, beforeLen > 4096, "rotating test file seeded over 4KB");
            RotatingFileLog.AppendLine(rotatingFile, "tail-marker", maxBytes: 2048, keepBytes: 1024);
            long afterLen = new FileInfo(rotatingFile).Length;
            Equal(true, afterLen < 2048, "rotating log trimmed under maxBytes");
            string[] keptLines = File.ReadAllLines(rotatingFile);
            Equal(true, keptLines.Length > 1 && keptLines[0].StartsWith("line-", StringComparison.Ordinal),
                "rotating log aligns to complete line start");
            Equal("tail-marker", keptLines[keptLines.Length - 1], "rotating log appends new line at tail");
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch { }
        }
    }

    private static void BroadnetUsageTests()
    {
        const double G = 1048576.0;
        DateTime day = new DateTime(2026, 11, 19);

        // 1) 相邻同名包差分：累计值递增才记用量，得到本月记录 / 今日 / 按小时分布。
        List<UsageSample> samples = new List<UsageSample>
        {
            Sample(day.AddHours(10), 10 * G, "当月套餐", 10 * G),
            Sample(day.AddHours(10).AddMinutes(10), 12 * G, "当月套餐", 12 * G),
            Sample(day.AddHours(10).AddMinutes(20), 12.5 * G, "当月套餐", 12.5 * G)
        };
        UsageStats stats = BroadnetUsageStore.Analyze(samples, day.AddHours(11));
        Near(2.5, stats.MonthRecordedG, "usage month recorded by package delta");
        Near(2.5, stats.TodayUsedG, "usage today");
        Near(2.5, stats.HourlyG[10], "usage hourly bucket 10");
        Near(12.5, stats.MonthAuthoritativeG, "usage authoritative cumulative");
        Equal(3, stats.SampleCount, "usage sample count");
        Equal(1, stats.CoveredDays, "usage covered days");
        Equal(false, stats.HasGap, "usage no gap at 10min interval");

        // 2) 包过期（结转包消失，累计总量下降）：同名包只记正增量，不出现负数。
        List<UsageSample> expired = new List<UsageSample>
        {
            Sample(day.AddHours(9), 8 * G, "当月套餐", 5 * G, "结转包", 3 * G),
            Sample(day.AddHours(9).AddMinutes(10), 6 * G, "当月套餐", 6 * G)
        };
        UsageStats expiredStats = BroadnetUsageStore.Analyze(expired, day.AddHours(10));
        Near(1.0, expiredStats.MonthRecordedG, "usage expiring package ignores negative delta");
        Equal(true, expiredStats.MonthRecordedG >= 0, "usage delta never negative");

        // 3) 跨月重置：新周期累计从 0 重新涨，差分忽略负跳变。
        List<UsageSample> reset = new List<UsageSample>
        {
            Sample(new DateTime(2026, 10, 31, 23, 50, 0), 90 * G, "当月套餐", 90 * G),
            Sample(new DateTime(2026, 11, 1, 0, 0, 0), 0.5 * G, "当月套餐", 0.5 * G),
            Sample(new DateTime(2026, 11, 1, 0, 10, 0), 2 * G, "当月套餐", 2 * G)
        };
        UsageStats resetStats = BroadnetUsageStore.Analyze(reset, new DateTime(2026, 11, 1, 1, 0, 0));
        Near(1.5, resetStats.MonthRecordedG, "usage ignores cross-month reset drop");

        // 4) 登录中断档（间隔 > 30min）标记为空洞。
        List<UsageSample> gap = new List<UsageSample>
        {
            Sample(day.AddHours(8), 1 * G, "当月套餐", 1 * G),
            Sample(day.AddHours(8).AddMinutes(45), 3 * G, "当月套餐", 3 * G)
        };
        Equal(true, BroadnetUsageStore.Analyze(gap, day.AddHours(10)).HasGap, "usage gap flagged over 30min");

        // 4b) 站点风控时的坏采样（累计 0 / 无包）被剔除，不制造巨量假增量。
        List<UsageSample> withBad = new List<UsageSample>
        {
            Sample(day.AddHours(10), 10 * G, "当月套餐", 10 * G),
            Sample(day.AddHours(10).AddMinutes(10), 0, new object[0]),
            Sample(day.AddHours(10).AddMinutes(20), 12 * G, "当月套餐", 12 * G)
        };
        UsageStats cleaned = BroadnetUsageStore.Analyze(withBad, day.AddHours(11));
        Near(2.0, cleaned.MonthRecordedG, "usage ignores bad zero-package samples");
        Equal(2, cleaned.SampleCount, "usage bad samples excluded from count");

        var unused = Sample(day.AddDays(-2), 0, "套餐", 0d);
        unused.AllowanceG = 100;
        var later = Sample(day.AddHours(12), 15 * G, "套餐", 15 * G);
        later.AllowanceG = 120;
        var trend = BroadnetUsageStore.Analyze(new[] { later, unused, samples[0], reset[0] }, day.AddHours(13));
        Near(100, trend.AllowanceG.Value, "month pace uses earliest known allowance");
        Equal(2, trend.MonthPoints.Count, "one actual point per sampled calendar day of current month");
        Near(100, trend.MonthPoints[0].RemainingG, "unused allowance remains in full");
        Near(105, trend.MonthPoints[1].RemainingG, "estimate uses allowance at the time of the reading");
        Equal(false, trend.MonthPoints[1].Measured, "derived amount is marked as estimated");
        later.RemainingG = 97;
        var measured = BroadnetUsageStore.Analyze(new[] { samples[0], later }, day.AddHours(13));
        Near(97, measured.MonthPoints[0].RemainingG, "prefer measured balance to estimate");
        Equal(true, measured.MonthPoints[0].Measured, "measured point identified");
        var legacy = BroadnetUsageStore.Analyze(new[] { samples[0], unused }, day.AddHours(13));
        Near(90, legacy.MonthPoints[1].RemainingG, "estimate from monthly baseline");
        Equal(0, stats.MonthPoints.Count, "missing allowance and balance does not imply zero");
        Equal(later.Timestamp, trend.MonthPoints[1].Timestamp, "preserve time of final sample");
        Equal(null, stats.AllowanceG, "legacy samples plot without inventing allowance");

        // 5) 落盘 + 跨月文件隔离 + 文件独占时不抛异常。
        string directory = Path.Combine(Path.GetTempPath(), "usage-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            BroadnetUsageStore store = new BroadnetUsageStore(directory);
            store.Append(new DateTime(2026, 11, 19, 10, 0, 0), 10 * G, "82.50",
                new List<KeyValuePair<string, double>> { new KeyValuePair<string, double>("当月套餐", 10 * G) });
            store.Append(new DateTime(2026, 12, 1, 10, 0, 0), 1 * G, "80.00",
                new List<KeyValuePair<string, double>> { new KeyValuePair<string, double>("当月套餐", 1 * G) }, 100, 99);
            Near(99, store.ReadMonth(2026, 12)[0].RemainingG.Value, "remaining balance round-trip");
            Near(100, store.ReadMonth(2026, 12)[0].AllowanceG.Value, "monthly allowance round-trip");
            Equal(1, store.ReadMonth(2026, 11).Count, "usage november file isolated");
            Equal(1, store.ReadMonth(2026, 12).Count, "usage december file isolated");
            Equal("当月套餐", store.ReadMonth(2026, 11)[0].Packages[0].Name, "usage package round-trip");
            Near(10 * G, store.ReadMonth(2026, 11)[0].UsedKb, "usage kb round-trip");
            string file = Path.Combine(directory, "2026-11.jsonl");
            using (FileStream hold = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Exception blocked = null;
                try { store.Append(new DateTime(2026, 11, 19, 10, 10, 0), 11 * G, "82.50", null); }
                catch (Exception ex) { blocked = ex; }
                Equal(null, blocked, "locked usage file must not throw");
            }
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch { }
        }
    }

    private static UsageSample Sample(DateTime time, double usedKb, params object[] packages)
    {
        UsageSample sample = new UsageSample { Timestamp = time, UsedKb = usedKb };
        for (int i = 0; i < packages.Length; i += 2)
            sample.Packages.Add(new UsagePackageSample
            {
                Name = (string)packages[i],
                UsedKb = (double)packages[i + 1]
            });
        return sample;
    }

    private static void CarrierMappingTests()
    {
        string serialA = "ABC123DEF456";
        string serialB = "XYZ789";
        string map = CarrierMapping.Set(string.Empty, serialA, TrafficCarrier.Broadnet);
        map = CarrierMapping.Set(map, serialB, TrafficCarrier.Telecom);
        Equal(TrafficCarrier.Broadnet, CarrierMapping.Get(map, serialA), "carrier map broadnet");
        Equal(TrafficCarrier.Telecom, CarrierMapping.Get(map, serialB), "carrier map telecom");
        Equal(TrafficCarrier.None, CarrierMapping.Get(map, "UNKNOWN"), "carrier map missing");

        // 改一个不影响另一个；删一个后另一个还在。
        map = CarrierMapping.Set(map, serialA, TrafficCarrier.Telecom);
        Equal(TrafficCarrier.Telecom, CarrierMapping.Get(map, serialA), "carrier map update");
        Equal(TrafficCarrier.Telecom, CarrierMapping.Get(map, serialB), "carrier map unaffected");
        map = CarrierMapping.Set(map, serialA, TrafficCarrier.None);
        Equal(TrafficCarrier.None, CarrierMapping.Get(map, serialA), "carrier map remove");
        Equal(TrafficCarrier.Telecom, CarrierMapping.Get(map, serialB), "carrier map keep other");

        // 穿过 settings.json 的编解码往返。
        SettingsData data = new SettingsData { CarrierByDevice = map };
        SettingsData round = SettingsFile.Parse(SettingsFile.Serialize(data));
        Equal(map, round.CarrierByDevice, "carrier map json roundtrip");

        // SIM PLMN 自动识别：双卡取第一段，未知/空返回 None。
        Equal(TrafficCarrier.Telecom, CarrierMapping.FromPlmn("46011,46011"), "plmn dual-sim telecom");
        Equal(TrafficCarrier.Broadnet, CarrierMapping.FromPlmn("46015"), "plmn broadnet");
        Equal(TrafficCarrier.Telecom, CarrierMapping.FromPlmn("46000,46011"), "plmn skip unsupported first");
        Equal(TrafficCarrier.None, CarrierMapping.FromPlmn("46000,46001"), "plmn unsupported carriers");
        Equal(TrafficCarrier.None, CarrierMapping.FromPlmn(""), "plmn empty");
        Equal(TrafficCarrier.None, CarrierMapping.FromPlmn(null), "plmn null");

        // 双卡按活跃数据卡识别：subId→slot→该槽 PLMN。
        Equal("46015", CarrierMapping.PlmnAtSlot("46001,46015", 1), "plmn at slot 1");
        Equal("46001", CarrierMapping.PlmnAtSlot("46001,46015", 0), "plmn at slot 0");
        Equal("46011", CarrierMapping.PlmnAtSlot("46011", 1), "plmn at slot out of range falls back");

        int slot;
        // 实测日志格式：subId 1 在 slot 1。
        Equal(true, CarrierMapping.TryGetDataSlot(
            "subId changed for slot: 1, -1 -> 1", 1, out slot), "subId slot parse hit");
        Equal(1, slot, "subId slot value");
        // 两次变更取最后一次：subId 1 先 slot0 后 slot1。
        Equal(true, CarrierMapping.TryGetDataSlot(
            "subId changed for slot: 0, -1 -> 1\nsubId changed for slot: 1, -1 -> 1", 1, out slot),
            "subId slot parse last wins");
        Equal(1, slot, "subId slot last value");
        // 找的是目标 subId：dataSubId=2 时忽略 subId=1 的记录。
        Equal(true, CarrierMapping.TryGetDataSlot(
            "subId changed for slot: 1, -1 -> 1\nsubId changed for slot: 0, -1 -> 2", 2, out slot),
            "subId slot match target");
        Equal(0, slot, "subId slot target value");
        Equal(false, CarrierMapping.TryGetDataSlot(
            "subId changed for slot: 0, -1 -> 1", 2, out slot), "subId slot no match");
        Equal(false, CarrierMapping.TryGetDataSlot("garbage", 1, out slot), "subId slot garbage");

        // 端到端：联通在 slot0、广电在 slot1，数据卡 subId=1→slot1，应识别为广电而非第一段联通。
        string mixed = "46001,46015";
        Equal(true, CarrierMapping.TryGetDataSlot("subId changed for slot: 1, -1 -> 1", 1, out slot),
            "mixed sim slot parse");
        Equal(TrafficCarrier.Broadnet, CarrierMapping.FromPlmn(CarrierMapping.PlmnAtSlot(mixed, slot)),
            "mixed sim picks data slot carrier");
        // 回退路径仍取第一段支持的卡。
        Equal(TrafficCarrier.Broadnet, CarrierMapping.FromPlmn(mixed), "mixed sim fallback first supported");
    }

    private static void TelecomTrafficTests()
    {
        // 单位换算：KB 原样、MB×1024、GB×1048576、无单位按 G。
        Equal(true, BroadnetPackage.TryParseKb("128 M", "G", out double remainKb), "remaining amount has its own unit");
        Near(131072, remainKb, "MB should not be counted as GB");
        Near(512, TelecomTrafficParser.UnitToKb("512KB"), "telecom unit KB");
        Near(2048, TelecomTrafficParser.UnitToKb("2MB"), "telecom unit MB");
        Near(138.85 * 1048576, TelecomTrafficParser.UnitToKb("138.85GB"), "telecom unit GB");
        Near(5 * 1048576, TelecomTrafficParser.UnitToKb("5"), "telecom unit default G");

        // 实测响应结构：通用 + 专用两类，各带 used/remaining。
        string usage = "{\"code\":\"S_COMMON_0000\",\"data\":{"
            + "\"remainingGeneralData\":\"138.85GB\",\"usedGeneralData\":\"16.15GB\","
            + "\"remainingDedicatedData\":\"4.52GB\",\"usedDedicatedData\":\"26.80GB\"}}";
        string balance = "{\"code\":\"S_COMMON_0000\",\"data\":{\"mobileBalance\":\"57.09\"}}";
        BroadnetTraffic traffic = TelecomTrafficParser.ParseUsage(usage, balance);
        if (traffic == null)
        {
            Console.Error.WriteLine("FAIL telecom parse: null result");
            _failed++;
            return;
        }
        Equal(2, traffic.Packages.Count, "telecom package count");
        Equal("通用流量", traffic.Packages[0].Name, "telecom package 0 name");
        Equal("专用流量", traffic.Packages[1].Name, "telecom package 1 name");
        Near(16.15 * 1048576, traffic.Packages[0].UsedKb, "telecom general used kb");
        Near(138.85 * 1048576, traffic.Packages[0].RemainKb, "telecom general remain kb");
        Near((16.15 + 26.80) * 1048576, traffic.MonthlyUsedKb, "telecom monthly used kb");
        Equal("57.09", traffic.Balance, "telecom balance");
        Equal("42.95 G", traffic.MonthlyUsed, "telecom monthly used includes G unit");
        Equal("42.95", TrafficFormatG(traffic.MonthlyUsedKb), "telecom monthly used display");

        BroadnetTraffic telecomDom = TelecomTrafficParser.ParseDom(
            "{\"phone\":\"189****1234\",\"balance\":\"57.09\",\"packages\":[{\"name\":\"通用流量\",\"used\":\"16.15\",\"remain\":\"138.85\",\"total\":\"\",\"unit\":\"G\"}]}");
        Equal("16.15 G", telecomDom?.MonthlyUsed, "telecom DOM monthly used includes G unit");

        // 只有一类流量时也能解析（省级账号可能没有专用包）。
        string onePackage = "{\"data\":{\"remainingGeneralData\":\"10GB\",\"usedGeneralData\":\"2GB\","
            + "\"remainingDedicatedData\":\"0.00KB\",\"usedDedicatedData\":\"0.00KB\"}}";
        BroadnetTraffic single = TelecomTrafficParser.ParseUsage(onePackage, null);
        if (single == null || single.Packages.Count != 1)
        {
            Console.Error.WriteLine("FAIL telecom single package");
            _failed++;
        }

        // 站点风控 / 令牌临期时接口 URL 不变但响应变成异常内容（实测两种接口都是 574B）。
        // 这类 body 必须解析失败，否则 HasValidTrafficData 会把坏响应当成有效登录态。
        string[] badBodies = new string[]
        {
            "{\"code\":\"S_COMMON_9999\",\"msg\":\"系统繁忙\",\"data\":null}",
            "<html><body>access denied</body></html>",
            "{\"data\":{\"remainingGeneralData\":\"0.00KB\",\"usedGeneralData\":\"0.00KB\","
                + "\"remainingDedicatedData\":\"0.00KB\",\"usedDedicatedData\":\"0.00KB\"}}",
            string.Empty
        };
        foreach (string bad in badBodies)
        {
            BroadnetTraffic parsed = TelecomTrafficParser.ParseUsage(bad, bad);
            if (parsed != null && parsed.Packages.Count > 0)
            {
                Console.Error.WriteLine("FAIL telecom bad response parsed as valid: " + bad);
                _failed++;
            }
        }
    }

    private static void BroadnetTrafficTests()
    {
        const double G = 1048576.0;
        string resJson = "{\"data\":{\"intfResultBean\":{\"userResList\":["
            + "{\"discntName\":\"国内通用流量\",\"highFee\":104857600,\"balance\":62914560,\"addupValue\":41943040},"
            + "{\"discntName\":\"上月结转流量\",\"highFee\":20971520,\"balance\":0,\"addupValue\":20971520}"
            + "]}}}";
        string billJson = "{\"data\":{\"balance\":\"85.40\",\"contentList\":[{\"title\":\"当月消费\",\"list\":[{\"name\":\"消费合计\",\"value\":\"14.50\"}]}]}}";

        BroadnetTraffic api = BroadnetTrafficParser.ParseApi(resJson, billJson);
        if (api == null)
        {
            Console.Error.WriteLine("FAIL broadnet API parse: null result");
            _failed++;
            return;
        }
        Equal(2, api.Packages.Count, "broadnet api package count");
        Equal("85.40", api.Balance, "broadnet api balance");
        Equal("14.50", api.MonthlySpend, "broadnet api spend");
        Near(60 * G, api.MonthlyUsedKb, "broadnet api monthly used kb");
        Equal("60 G", api.MonthlyUsed, "broadnet api monthly used includes G unit");
        Near(60.0, api.RemainingG.Value, "broadnet api remaining G");

        // DOM 兜底：G 与 M 混合单位包必须统一换算后再汇总 MonthlyUsed，不能把 512 M 当 512 G 相加。
        string domJson = "{\"phone\":\"192****0001\",\"balance\":\"85.40\",\"spend\":\"14.50\",\"packages\":["
            + "{\"name\":\"通用流量\",\"used\":\"10\",\"remain\":\"90\",\"total\":\"100\",\"unit\":\"G\"},"
            + "{\"name\":\"定向加油包\",\"used\":\"512\",\"remain\":\"512\",\"total\":\"1024\",\"unit\":\"M\"}"
            + "]}";
        BroadnetTraffic dom = BroadnetTrafficParser.ParseDom(domJson);
        if (dom == null)
        {
            Console.Error.WriteLine("FAIL broadnet DOM parse: null result");
            _failed++;
            return;
        }
        Near(10.5 * G, dom.MonthlyUsedKb, "broadnet dom mixed M/G used kb");
        Equal("10.5 G", dom.MonthlyUsed, "broadnet dom mixed M/G monthly used text");
        Near(90.5, dom.RemainingG.Value, "broadnet dom mixed M/G remaining G");
    }

    private static void ProtectedSnapshotStoreTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "adv-dpapi-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "session.json");
            const string secret = "{\"sessionId\":\"secret-token-xyz-12345\"}";

            ProtectedSnapshotStore.WriteText(path, secret);
            string diskCipher = File.ReadAllText(path);
            Equal(true, diskCipher.StartsWith(ProtectedSnapshotStore.Prefix, StringComparison.Ordinal), "dpapi file starts with prefix");
            Equal(false, diskCipher.Contains("secret-token-xyz-12345", StringComparison.Ordinal), "dpapi file hides plaintext secret");
            Equal(secret, ProtectedSnapshotStore.ReadText(path), "dpapi roundtrip restores plaintext");

            // 历史明文 JSON 读取后原地自动升级为 DPAPI 密文。
            string legacyPath = Path.Combine(dir, "legacy.json");
            File.WriteAllText(legacyPath, secret);
            Equal(secret, ProtectedSnapshotStore.ReadText(legacyPath), "legacy plaintext still readable");
            string upgraded = File.ReadAllText(legacyPath);
            Equal(true, upgraded.StartsWith(ProtectedSnapshotStore.Prefix, StringComparison.Ordinal), "legacy plaintext upgraded to dpapi");

            // 损坏密文安全返回空串，不抛异常。
            string badPath = Path.Combine(dir, "bad.json");
            File.WriteAllText(badPath, ProtectedSnapshotStore.Prefix + "not-valid-base64!!!");
            Equal(string.Empty, ProtectedSnapshotStore.ReadText(badPath), "corrupted dpapi returns empty");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void TrayTooltipTests()
    {
        DeviceSnapshot online = new DeviceSnapshot
        {
            Connected = true,
            DeviceModel = "M2102K1AC",
            NetworkType = "NR",
            BatteryLevel = 92,
            BatteryTemperatureC = 34.5,
            DownloadMbps = 16.0,
            UploadMbps = 2.0
        };
        string tip = TrayTooltipFormatter.Format(online, "120.5 G", "● 设备在线", 126);
        Equal(true, tip.Contains("M2102K1AC · NR", StringComparison.Ordinal), "tray tip model and net");
        Equal(true, tip.Contains("92% · 34.5°C · 余 120.5 G", StringComparison.Ordinal), "tray tip battery temp remain");
        Equal(true, tip.Contains("↓ 1.91 MB/s", StringComparison.Ordinal) && tip.Contains("↑ 244.1 KB/s", StringComparison.Ordinal), "tray tip speeds");
        Equal(true, tip.Length <= 126, "tray tip respects 126 limit");

        string offline = TrayTooltipFormatter.Format(new DeviceSnapshot { Connected = false }, string.Empty, "预设设备未连接", 126);
        Equal("ADB Device Vitals\n预设设备未连接", offline, "tray tip offline status");

        online.DeviceModel = new string('X', 200);
        string capped126 = TrayTooltipFormatter.Format(online, "120.5 G", "", 126);
        string capped62 = TrayTooltipFormatter.Format(online, "120.5 G", "", 62);
        Equal(126, capped126.Length, "tray tip capped at 126");
        Equal(true, capped126.EndsWith("…", StringComparison.Ordinal), "tray tip ellipsis 126");
        Equal(62, capped62.Length, "tray tip capped at 62");
        Equal(true, capped62.EndsWith("…", StringComparison.Ordinal), "tray tip ellipsis 62");
    }

    private static async Task ProcessAndStreamTimeoutTests()
    {
        // 1) 进程超时：必须按 timeoutMs 终止并返回 -2，不能挂死。
        Stopwatch sw = Stopwatch.StartNew();
        CommandResult timedOut = AdbClient.RunProcess("cmd.exe", "/c ping -n 6 127.0.0.1 >nul", 400);
        sw.Stop();
        Equal(-2, timedOut.ExitCode, "timed out process returns -2");
        Equal(true, sw.Elapsed < TimeSpan.FromSeconds(4), "timed out process returns promptly");

        // 2) 子进程继承 stdout 句柄（模拟 adb 拉起后台 fork-server）：主进程退出后不能被后台子进程永久卡死。
        sw.Restart();
        CommandResult inherited = AdbClient.RunProcess("cmd.exe", "/c \"echo daemon-ready & start /b ping -n 6 127.0.0.1\"", 3000);
        sw.Stop();
        Equal(0, inherited.ExitCode, "inherited pipe parent exit code");
        Equal(true, inherited.Output.Contains("daemon-ready"), "inherited pipe retains parent stdout");
        Equal(true, sw.Elapsed < TimeSpan.FromSeconds(3.5), "inherited pipe does not block until background child exits");

        // 3) 更新流下载：中途断流必须响应 CancellationToken，超限包必须抛 InvalidOperationException。
        bool cancelled = false;
        using (CancellationTokenSource cts = new CancellationTokenSource(150))
        {
            try
            {
                await UpdateChecker.CopyStreamWithLimitAsync(new StalledStream(), Stream.Null, 1024 * 1024, cts.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
        }
        Equal(true, cancelled, "stalled update stream honors cancellation timeout");

        bool oversized = false;
        try
        {
            using (MemoryStream big = new MemoryStream(new byte[2048]))
                await UpdateChecker.CopyStreamWithLimitAsync(big, Stream.Null, 1024, CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            oversized = true;
        }
        Equal(true, oversized, "oversized update stream rejected");
    }

    private sealed class StalledStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    private static string TrafficFormatG(double kb)
    {
        return (kb / 1048576.0).ToString("0.##", CultureInfo.InvariantCulture);
    }

    private static void Near(double expected, double actual, string name)
    {
        if (Math.Abs(expected - actual) > 0.001)
        {
            Console.Error.WriteLine("FAIL " + name + ": expected " + expected + ", got " + actual);
            _failed++;
        }
    }

    private static void Equal(object expected, object actual, string name)
    {
        if (!object.Equals(expected, actual))
        {
            Console.Error.WriteLine("FAIL " + name + ": expected " + expected + ", got " + actual);
            _failed++;
        }
    }
}
