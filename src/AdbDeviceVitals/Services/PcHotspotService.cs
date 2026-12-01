using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace AdbDeviceVitals.Services
{
    public enum PcHotspotState
    {
        Off,
        On,
        Transitioning,
        Unknown
    }

    internal enum HotspotAction { Wait, Keep, Start, Stop }

    public sealed class PcHotspotSnapshot
    {
        public bool Supported { get; private set; }
        public PcHotspotState State { get; private set; }
        public string Ssid { get; private set; }
        public int ClientCount { get; private set; }
        public int MaxClientCount { get; private set; }
        internal Guid? TargetAdapter { get; set; }
        internal Guid? PublicAdapter { get; set; }
        internal bool CorrectUpstream => State == PcHotspotState.On && TargetAdapter.HasValue && TargetAdapter == PublicAdapter;
        internal HotspotAction NextAction(bool startRequested)
        {
            if (State == PcHotspotState.On) return CorrectUpstream ? HotspotAction.Keep : HotspotAction.Stop;
            if (State == PcHotspotState.Off && startRequested && TargetAdapter.HasValue) return HotspotAction.Start;
            return HotspotAction.Wait;
        }

        public string UpstreamName { get; private set; }
        public string Error { get; private set; }

        private PcHotspotSnapshot(bool supported, PcHotspotState state, string ssid, int clients, int maxClients, string upstream, string error)
        {
            Supported = supported;
            State = state;
            Ssid = ssid ?? string.Empty;
            ClientCount = clients;
            MaxClientCount = maxClients;
            UpstreamName = upstream ?? string.Empty;
            Error = error ?? string.Empty;
        }

        public static PcHotspotSnapshot Available(PcHotspotState state, string ssid, int clients, int maxClients, string upstream)
        {
            return new PcHotspotSnapshot(true, state, ssid, clients, maxClients, upstream, string.Empty);
        }

        public static PcHotspotSnapshot Unavailable(string error)
        {
            return new PcHotspotSnapshot(false, PcHotspotState.Unknown, string.Empty, 0, 0, string.Empty, error);
        }
    }

    public sealed class PcHotspotResult
    {
        public bool Completed { get; private set; }
        public bool Succeeded { get; private set; }
        public bool Changed { get; private set; }
        public string Message { get; private set; }

        private PcHotspotResult(bool completed, bool succeeded, bool changed, string message)
        {
            Completed = completed;
            Succeeded = succeeded;
            Changed = changed;
            Message = message ?? string.Empty;
        }

        public static PcHotspotResult Stopped()
        {
            return new PcHotspotResult(false, false, false, string.Empty);
        }

        public static PcHotspotResult AlreadyActive()
        {
            return new PcHotspotResult(true, true, false, "电脑热点已在运行。");
        }

        public static PcHotspotResult AlreadyInactive()
        {
            return new PcHotspotResult(true, true, false, "电脑热点已关闭。");
        }

        public static PcHotspotResult Enabled()
        {
            return new PcHotspotResult(true, true, true, "已开启电脑热点。");
        }

        public static PcHotspotResult Disabled()
        {
            return new PcHotspotResult(true, true, true, "已关闭电脑热点。");
        }

        public static PcHotspotResult Failed(string message)
        {
            return new PcHotspotResult(true, false, false, message);
        }
    }

    /// <summary>
    /// 控制 Windows 自带的移动热点（与「设置 - 移动热点」开关等价）。
    /// .NET Framework 版本靠反射调用 WinRT；迁移到 .NET 10 之后改用 Windows SDK
    /// 投影（CsWinRT）的强类型 API，行为与原来的反射版本一致，但不再依赖
    /// ContentType=WindowsRuntime 那套 .NET 5 以后已移除的互操作。
    /// </summary>
    public sealed class PcHotspotService
    {
        private static readonly TimeSpan ConfirmWindow = TimeSpan.FromSeconds(20);
        private static readonly SemaphoreSlim ChangeGate = new(1, 1);

        public PcHotspotSnapshot Read() => Read(DeviceSelection.EffectiveSerial);
        internal PcHotspotSnapshot Read(string serial) => Inspect(serial, out _, out _);

        // 热点开关是全机状态。PublicIndex 才是 Windows ICS 当前公网接口，默认路由只用于取得开关。
        private static PcHotspotSnapshot Inspect(string serial, out ConnectionProfile target, out ConnectionProfile control)
        {
            target = null;
            control = null;
            try
            {
                var profiles = NetworkInformation.GetConnectionProfiles();
                var adapters = NetworkInterface.GetAllNetworkInterfaces();
                var publicIndex = ReadPublicIndex();
                Guid? publicId = null;
                string publicName = "";
                foreach (var nic in adapters)
                {
                    try
                    {
                        if (nic.OperationalStatus != OperationalStatus.Up || !Guid.TryParse(nic.Id, out var id)) continue;
                        var properties = nic.GetIPProperties();
                        if (publicIndex > 0 && nic.Supports(NetworkInterfaceComponent.IPv4)
                            && properties.GetIPv4Properties()?.Index == publicIndex)
                        {
                            publicId = id;
                            publicName = nic.Name;
                        }
                        if (string.IsNullOrEmpty(serial) || nic.NetworkInterfaceType != NetworkInterfaceType.Ethernet
                            || properties.UnicastAddresses.Count == 0 ||
                            !string.Equals(UsbTetherAdapter.FindPhoneSerial(id), serial, StringComparison.OrdinalIgnoreCase)) continue;
                        var profile = profiles.FirstOrDefault(v => v.NetworkAdapter?.NetworkAdapterId == id
                            && v.GetNetworkConnectivityLevel() != NetworkConnectivityLevel.None);
                        if (profile != null && (target == null || publicId == id)) target = profile;
                    }
                    catch (NetworkInformationException) { } // USB 设备可能正在重新枚举。
                    catch (UnauthorizedAccessException) { }
                    catch (System.Runtime.InteropServices.COMException) { }
                }

                control = profiles.FirstOrDefault(v => publicId.HasValue && v.NetworkAdapter?.NetworkAdapterId == publicId)
                    ?? target ?? NetworkInformation.GetInternetConnectionProfile() ?? profiles.FirstOrDefault();
                var manager = CreateManager(control);
                if (manager == null) return PcHotspotSnapshot.Unavailable("无法读取 Windows 移动热点状态。");
                var state = StateOf(manager.TetheringOperationalState);
                var snapshot = PcHotspotSnapshot.Available(state, ReadSsid(manager), (int)manager.ClientCount,
                    (int)manager.MaxClientCount, state == PcHotspotState.On ? publicName : "");
                snapshot.PublicAdapter = state == PcHotspotState.On ? publicId : null;
                snapshot.TargetAdapter = target?.NetworkAdapter?.NetworkAdapterId;
                return snapshot;
            }
            catch (Exception ex) { return PcHotspotSnapshot.Unavailable(ExceptionMessage(ex)); }
        }

        private static int ReadPublicIndex()
        {
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedAccess");
                return key?.GetValue("PublicIndex") is int index ? index : 0;
            }
            catch (UnauthorizedAccessException) { return 0; }
            catch (System.Security.SecurityException) { return 0; }
        }

        public async Task<PcHotspotResult> EnsureAsync(CancellationToken token)
        {
            if (!AppSettings.AutoStartPcHotspot) return PcHotspotResult.Stopped();
            return await SetEnabledAsync(true, DeviceSelection.EffectiveSerial, token).ConfigureAwait(false);
        }

        public PcHotspotResult SetEnabled(bool enable) =>
            SetEnabledAsync(enable, DeviceSelection.EffectiveSerial, CancellationToken.None).GetAwaiter().GetResult();

        internal async Task<PcHotspotResult> SetEnabledAsync(bool enable, string serial, CancellationToken token)
        {
            await ChangeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var snapshot = Inspect(serial, out var target, out var control);
                if (!snapshot.Supported) return PcHotspotResult.Failed(snapshot.Error);
                if (enable && snapshot.CorrectUpstream) return PcHotspotResult.AlreadyActive();
                if (!enable && snapshot.State == PcHotspotState.Off) return PcHotspotResult.AlreadyInactive();
                if (snapshot.State != PcHotspotState.Off)
                {
                    var stopped = await StopAsync(control).ConfigureAwait(false);
                    if (!stopped.Succeeded || !enable) return stopped;
                }
                token.ThrowIfCancellationRequested();
                snapshot = Inspect(serial, out target, out control);
                if (snapshot.State != PcHotspotState.Off || target == null)
                    return PcHotspotResult.Failed("等待当前手机的 USB 网卡就绪。");
                var capability = NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(target);
                if (capability != TetheringCapability.Enabled)
                    return PcHotspotResult.Failed("系统不允许开启热点：" + CapabilityName((int)capability));
                var manager = CreateManager(target);
                if (manager == null) return PcHotspotResult.Failed("无法使用当前手机的 USB 网卡开启热点。");
                token.ThrowIfCancellationRequested();
                var log = new TetherLog();
                log.Write("hotspot start target=" + DeviceSelection.ShortSerial(serial) + " adapter=" + snapshot.TargetAdapter);
                var started = await manager.StartTetheringAsync();
                if (started.Status != TetheringOperationStatus.Success)
                    return PcHotspotResult.Failed("系统未能开启热点：" + OperationStatusName(started.Status));

                var deadline = DateTime.UtcNow + ConfirmWindow;
                while (!token.IsCancellationRequested && DateTime.UtcNow < deadline)
                {
                    var current = Read(serial);
                    if (current.CorrectUpstream && current.PublicAdapter == snapshot.TargetAdapter)
                    {
                        log.Write("hotspot verified public=" + current.PublicAdapter + " (" + current.UpstreamName + ")");
                        return PcHotspotResult.Enabled();
                    }
                    if (current.State == PcHotspotState.On && current.PublicAdapter.HasValue) break;
                    await Task.Delay(400).ConfigureAwait(false);
                }
                // 已执行 start，取消也要收尾；闸内确认已停，再让下一目标接管。
                var cleanup = await StopAsync(target).ConfigureAwait(false);
                if (!cleanup.Succeeded) return cleanup;
                return PcHotspotResult.Failed("热点上游未通过核对，已关闭电脑热点。");
            }
            catch (OperationCanceledException) { return PcHotspotResult.Stopped(); }
            catch (Exception ex) { return PcHotspotResult.Failed(ExceptionMessage(ex)); }
            finally { ChangeGate.Release(); }
        }

        private async Task<PcHotspotResult> StopAsync(ConnectionProfile control)
        {
            var manager = CreateManager(control);
            if (manager == null) return PcHotspotResult.Failed("无法取得热点管理器以关闭共享。");
            var log = new TetherLog();
            log.Write("hotspot stop profile=" + control.NetworkAdapter?.NetworkAdapterId);
            var result = await manager.StopTetheringAsync();
            if (result.Status != TetheringOperationStatus.Success)
                return PcHotspotResult.Failed("系统未能关闭热点：" + OperationStatusName(result.Status));
            var deadline = DateTime.UtcNow + ConfirmWindow;
            do
            {
                if (CreateManager(control)?.TetheringOperationalState == TetheringOperationalState.Off
                    || Read(string.Empty).State == PcHotspotState.Off)
                    return PcHotspotResult.Disabled();
                await Task.Delay(400).ConfigureAwait(false);
            } while (DateTime.UtcNow < deadline);
            return PcHotspotResult.Failed("系统已接受关闭请求，仍在等待热点停止。");
        }

        private static NetworkOperatorTetheringManager CreateManager(ConnectionProfile profile)
        {
            if (profile == null) return null;
            try { return NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile); }
            catch { return null; }
        }

        private static string ReadSsid(NetworkOperatorTetheringManager manager)
        {
            try { return manager.GetCurrentAccessPointConfiguration().Ssid ?? string.Empty; }
            catch { return string.Empty; }
        }

        private static PcHotspotState StateOf(TetheringOperationalState value)
        {
            switch (value)
            {
                case TetheringOperationalState.On: return PcHotspotState.On;
                case TetheringOperationalState.Off: return PcHotspotState.Off;
                case TetheringOperationalState.InTransition: return PcHotspotState.Transitioning;
                default: return PcHotspotState.Unknown;
            }
        }

        private static string CapabilityName(int value)
        {
            switch (value)
            {
                case 1: return "该连接被系统禁用";
                case 2: return "组策略禁止使用移动热点";
                case 3: return "硬件不支持";
                case 4: return "运营商限制";
                case 5: return "系统版本限制";
                case 6: return "缺少必要的应用";
                default: return "原因未知（代码 " + value.ToString(CultureInfo.InvariantCulture) + "）";
            }
        }

        private static string OperationStatusName(TetheringOperationStatus value)
        {
            switch (value)
            {
                case TetheringOperationStatus.Unknown: return "原因未知";
                case TetheringOperationStatus.MobileBroadbandDeviceOff: return "移动网络设备已关闭";
                case TetheringOperationStatus.WiFiDeviceOff: return "Wi-Fi 设备已关闭";
                case TetheringOperationStatus.EntitlementCheckTimeout: return "网络授权检查超时";
                case TetheringOperationStatus.EntitlementCheckFailure: return "网络授权检查未通过";
                case TetheringOperationStatus.OperationInProgress: return "已有其它操作正在进行";
                case TetheringOperationStatus.BluetoothDeviceOff: return "蓝牙设备已关闭";
                case TetheringOperationStatus.NetworkLimitedConnectivity: return "上游网络连通性受限";
                default: return "未知错误（代码 " + ((int)value).ToString(CultureInfo.InvariantCulture) + "）";
            }
        }

        internal static string ExceptionMessage(Exception ex)
        {
            Exception current = ex;
            while (current.InnerException != null) current = current.InnerException;
            return string.IsNullOrEmpty(current.Message) ? current.GetType().Name : current.Message;
        }

    }
}
