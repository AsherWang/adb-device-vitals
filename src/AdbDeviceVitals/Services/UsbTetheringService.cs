using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AdbDeviceVitals.Parsing;

namespace AdbDeviceVitals.Services
{
    public sealed class UsbTetherResult
    {
        public bool Completed { get; private set; }
        public bool Succeeded { get; private set; }
        public bool Changed { get; private set; }
        public string Message { get; private set; }

        private UsbTetherResult(bool completed, bool succeeded, bool changed, string message)
        {
            Completed = completed;
            Succeeded = succeeded;
            Changed = changed;
            Message = message ?? string.Empty;
        }

        public static UsbTetherResult Stopped()
        {
            return new UsbTetherResult(false, false, false, string.Empty);
        }

        public static UsbTetherResult AlreadyActive()
        {
            return new UsbTetherResult(true, true, false, "USB 网络共享已开启。");
        }

        public static UsbTetherResult Enabled()
        {
            return new UsbTetherResult(true, true, true, "已开启 USB 网络共享。");
        }

        public static UsbTetherResult Disabled()
        {
            return new UsbTetherResult(true, true, true, "已关闭 USB 网络共享。");
        }

        public static UsbTetherResult AlreadyInactive()
        {
            return new UsbTetherResult(true, true, false, "USB 网络共享已关闭。");
        }

        public static UsbTetherResult Failed(string message)
        {
            return new UsbTetherResult(true, false, false, message);
        }
    }

    public sealed class UsbTetheringService
    {
        private static readonly TimeSpan DiscoveryWindow = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan DiscoveryInterval = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan ConfirmWindow = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan ConfirmInterval = TimeSpan.FromMilliseconds(400);
        private static readonly TimeSpan UnchangedFunctionLimit = TimeSpan.FromSeconds(12);
        // 开启共享只切换 rndis，不显式带上 adb（计划文档原本写的是 "rndis,adb"）。
        // 实测小米机型会自动把 adb 并回组合（sys.usb.state 变为 rndis,adb），调试连接不中断，
        // 因此这里不需要显式保留；而严格按 AOSP 语义实现的系统可能只保留 rndis，
        // 届时切完 ADB 会掉线，本程序既无法确认结果，也无法再用 setFunctions 关闭共享。
        // 已验证机型没有出现该问题，故保持现状。若将来遇到切换后 ADB 断连，改回 "svc usb setFunctions rndis,adb"。
        private const string EnableFunctionCommand = "svc usb setFunctions rndis";
        private const string DisableFunctionCommand = "svc usb setFunctions mtp";
        private const string FunctionStateCommand = "getprop sys.usb.state";
        private const string TetheringDumpCommand = "dumpsys tethering";

        private readonly AdbClient _adb;

        private readonly Func<string, bool, bool> _canChange;
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

        public UsbTetheringService(AdbClient adb) : this(adb, null) { }

        internal UsbTetheringService(AdbClient adb, Func<string, bool, bool> canChange)
        {
            _adb = adb;
            _canChange = canChange;
        }

        public async Task<UsbTetherResult> EnsureAsync(CancellationToken cancellationToken, string serial = null)
        {
            TetherLog log = new TetherLog();
            log.Write("auto-enable start adb=" + _adb.AdbPath);
            try
            {
                UsbTetherResult result = await EnsureCoreAsync(cancellationToken, log, serial).ConfigureAwait(false);
                log.Write("auto-enable result " + result.Message);
                return result;
            }
            catch (OperationCanceledException)
            {
                log.Write("auto-enable cancelled");
                return UsbTetherResult.Stopped();
            }
        }

        public async Task<UsbTetherResult> SetEnabledAsync(bool enable, CancellationToken cancellationToken, string serial = null)
        {
            TetherLog log = new TetherLog();
            log.Write("manual " + (enable ? "enable" : "disable") + " log=" + log.FilePath);
            try
            {
                UsbTetherResult result = await SetEnabledCoreAsync(enable, cancellationToken, log, serial).ConfigureAwait(false);
                log.Write("manual result " + result.Message);
                return result;
            }
            catch (OperationCanceledException)
            {
                log.Write("manual cancelled");
                return UsbTetherResult.Stopped();
            }
            catch (Exception ex)
            {
                log.Write("manual exception " + ex);
                return UsbTetherResult.Failed(ex.Message);
            }
        }

        private async Task<UsbTetherResult> EnsureCoreAsync(CancellationToken cancellationToken, TetherLog log, string serial)
        {
            DateTime deadline = DateTime.UtcNow + DiscoveryWindow;
            string pendingReason = "未找到已授权的 Android 设备。";

            while (!cancellationToken.IsCancellationRequested)
            {
                if (!AppSettings.AutoEnableUsbTethering)
                {
                    log.Write("auto-enable setting off");
                    return UsbTetherResult.Stopped();
                }

                if (!_adb.IsAvailable)
                {
                    pendingReason = "找不到 adb.exe。";
                    log.Write(pendingReason);
                }
                else
                {
                    IList<AdbDevice> devices = await ListLoggedAsync(log).ConfigureAwait(false);
                    DeviceSelection selection = DeviceSelection.Resolve(devices, serial ?? DeviceSelection.EffectiveSerial);
                    AdbDevice device = selection.Device;
                    if (device == null)
                    {
                        // 目标设备还没出现时继续等，绝不顺手拿列表里的其它手机开刀。
                        // 预设设备已被换掉的情况也会一直等到 discovery 窗口结束再报提示。
                        pendingReason = selection.Message;
                        log.Write(pendingReason);
                    }
                    else
                    {
                        UsbTetherResult change = await ChangeDeviceAsync(device.Serial, true, true, cancellationToken, log)
                            .ConfigureAwait(false);
                        if (change != null) return change;
                        pendingReason = "无法读取网络共享状态。";
                        log.Write(pendingReason);
                    }
                }

                if (DateTime.UtcNow >= deadline) return UsbTetherResult.Failed(pendingReason);
                await Task.Delay(DiscoveryInterval, cancellationToken).ConfigureAwait(false);
            }

            return UsbTetherResult.Stopped();
        }

        private async Task<UsbTetherResult> SetEnabledCoreAsync(bool enable, CancellationToken cancellationToken, TetherLog log, string serial)
        {
            if (!_adb.IsAvailable) return UsbTetherResult.Failed("找不到 adb.exe。");
            IList<AdbDevice> devices = await ListLoggedAsync(log).ConfigureAwait(false);
            DeviceSelection selection = DeviceSelection.Resolve(devices, serial ?? DeviceSelection.EffectiveSerial);
            AdbDevice device = selection.Device;
            if (device == null) return UsbTetherResult.Failed(selection.Message);

            return await ChangeDeviceAsync(device.Serial, enable, false, cancellationToken, log).ConfigureAwait(false);
        }

        internal Task<UsbTetherResult> ChangeForInternetRecoveryAsync(string serial, bool enable, Func<bool> stillAllowed, CancellationToken token)
        {
            return ChangeDeviceAsync(serial, enable, false, token, new TetherLog(), stillAllowed);
        }

        private async Task<UsbTetherResult> ChangeDeviceAsync(string serial, bool enable, bool discovering,
            CancellationToken token, TetherLog log, Func<bool> recoveryGuard = null)
        {
            var gate = _locks.GetOrAdd(serial, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                bool Allowed() => recoveryGuard?.Invoke() ?? (_canChange?.Invoke(serial, enable) ?? true);
                if (!Allowed()) return UsbTetherResult.Stopped();
                ProbeSnapshot probe = await ProbeAsync(serial, log).ConfigureAwait(false);
                if (enable && probe.State == Probe.Ready) return UsbTetherResult.AlreadyActive();
                if (!enable && probe.State == Probe.Inactive && !HasTetherFunction(probe.Functions))
                    return UsbTetherResult.AlreadyInactive();
                if (discovering && probe.State == Probe.Unreadable) return null;
                token.ThrowIfCancellationRequested();
                if (!Allowed()) return UsbTetherResult.Stopped();
                var result = await RunLoggedAsync(log, serial, enable ? EnableFunctionCommand : DisableFunctionCommand, 8000)
                    .ConfigureAwait(false);
                return await ConfirmAsync(serial, result, token, enable, discovering, log).ConfigureAwait(false);
            }
            finally { gate.Release(); }
        }

        private async Task<UsbTetherResult> ConfirmAsync(string serial, CommandResult command, CancellationToken cancellationToken, bool enable, bool stopWhenSettingOff, TetherLog log)
        {
            DateTime deadline = DateTime.UtcNow + ConfirmWindow;
            DateTime unchangedSince = DateTime.MinValue;
            while (!cancellationToken.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                if (stopWhenSettingOff && !AppSettings.AutoEnableUsbTethering) return UsbTetherResult.Stopped();

                IList<AdbDevice> devices = await ListLoggedAsync(log).ConfigureAwait(false);
                if (ContainsSerial(devices, serial))
                {
                    string functions = await ReadFunctionsAsync(serial, log).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(functions))
                    {
                        log.Write("functions empty");
                    }
                    else if (enable == HasTetherFunction(functions))
                    {
                        unchangedSince = DateTime.MinValue;
                        ProbeSnapshot probe = await ReadTetherStateAsync(serial, functions, log).ConfigureAwait(false);
                        if (enable && probe.State == Probe.Ready) return UsbTetherResult.Enabled();
                        if (!enable && probe.State == Probe.Inactive) return UsbTetherResult.Disabled();
                    }
                    else
                    {
                        if (unchangedSince == DateTime.MinValue) unchangedSince = DateTime.UtcNow;
                        else if (DateTime.UtcNow - unchangedSince >= UnchangedFunctionLimit)
                            return UsbTetherResult.Failed("USB 功能没有切换，仍是 " + functions + "。");
                    }
                }
                else
                {
                    unchangedSince = DateTime.MinValue;
                    log.Write("device " + serial + " not online");
                }

                await Task.Delay(ConfirmInterval, cancellationToken).ConfigureAwait(false);
            }

            if (cancellationToken.IsCancellationRequested || (stopWhenSettingOff && !AppSettings.AutoEnableUsbTethering))
                return UsbTetherResult.Stopped();
            if (enable && (command.Success || IsTransportFailure(command) || IsUsbFunctionChangeAcknowledged(command.Output, command.Error)))
                return UsbTetherResult.Failed("USB 功能已切换，但网络共享未进入 TetheredState。");
            if (!enable)
                return UsbTetherResult.Failed("已切换 USB 功能，但网络共享仍处于 TetheredState。");
            return UsbTetherResult.Failed(CommandFailureMessage(command));
        }

        private async Task<IList<AdbDevice>> ListLoggedAsync(TetherLog log)
        {
            DeviceListResult listed = await _adb.QueryDevicesAsync().ConfigureAwait(false);
            IList<AdbDevice> devices = listed.Devices;
            if (devices.Count == 0)
            {
                log.Write("devices empty exit=" + listed.Command.ExitCode
                    + " stdout=" + OneLine(listed.Command.Output)
                    + " stderr=" + OneLine(listed.Command.Error));
            }
            foreach (AdbDevice device in devices)
                log.Write("list " + device.Serial + " state=" + device.State + " model=" + device.Model);
            return devices;
        }

        private async Task<CommandResult> RunLoggedAsync(TetherLog log, string serial, string command, int timeoutMs)
        {
            Stopwatch watch = Stopwatch.StartNew();
            CommandResult result = await _adb.RunShellAsync(serial, command, timeoutMs).ConfigureAwait(false);
            watch.Stop();
            log.Command(command, result, watch.ElapsedMilliseconds);
            return result;
        }

        private async Task<ProbeSnapshot> ProbeAsync(string serial, TetherLog log)
        {
            string functions = await ReadFunctionsAsync(serial, log).ConfigureAwait(false);
            return await ReadTetherStateAsync(serial, functions, log).ConfigureAwait(false);
        }

        private async Task<string> ReadFunctionsAsync(string serial, TetherLog log)
        {
            CommandResult functions = await RunLoggedAsync(log, serial, FunctionStateCommand, 3000).ConfigureAwait(false);
            return OneLine(CombinedOutput(functions));
        }

        private async Task<ProbeSnapshot> ReadTetherStateAsync(string serial, string functions, TetherLog log)
        {
            CommandResult dump = await RunLoggedAsync(log, serial, TetheringDumpCommand, 12000).ConfigureAwait(false);
            string text = CombinedOutput(dump);
            Probe probe = AdbParsers.IsUsbTetheringReady(text) ? Probe.Ready : (dump.Success ? Probe.Inactive : Probe.Unreadable);
            log.Write("probe " + probe + " functions=" + functions);
            return new ProbeSnapshot(probe, functions);
        }

        private static bool HasTetherFunction(string functions)
        {
            string[] parts = (functions ?? string.Empty).Split(',');
            foreach (string part in parts)
            {
                string token = part.Trim();
                if (token.Equals("rndis", StringComparison.OrdinalIgnoreCase) || token.Equals("ncm", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool ContainsSerial(IList<AdbDevice> devices, string serial)
        {
            foreach (AdbDevice device in devices)
            {
                if (string.Equals(device.State, "device", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(device.Serial, serial, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        public static bool IsUsbFunctionChangeAcknowledged(string output, string error)
        {
            string text = CombinedText(output, error);
            if (text.IndexOf("setCurrentFunctions opId:", StringComparison.OrdinalIgnoreCase) < 0) return false;
            if (text.IndexOf("Error communicating", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (text.IndexOf("Unknown command", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return true;
        }

        private static bool IsTransportFailure(CommandResult result)
        {
            if (result.ExitCode == -2 || result.ExitCode == 137 || result.ExitCode == 255) return true;
            string text = CombinedOutput(result).ToLowerInvariant();
            return text.IndexOf("closed", StringComparison.Ordinal) >= 0
                || text.IndexOf("device offline", StringComparison.Ordinal) >= 0
                || text.IndexOf("device not found", StringComparison.Ordinal) >= 0
                || text.IndexOf("no devices", StringComparison.Ordinal) >= 0
                || text.IndexOf("disconnected", StringComparison.Ordinal) >= 0;
        }

        private static string CombinedOutput(CommandResult result)
        {
            return result == null ? string.Empty : CombinedText(result.Output, result.Error);
        }

        private static string CombinedText(string output, string error)
        {
            return (output ?? string.Empty) + "\n" + (error ?? string.Empty);
        }

        private static string CommandFailureMessage(CommandResult result)
        {
            string detail = ShortDetail(result.Error);
            if (detail.Length == 0) detail = ShortDetail(result.Output);
            if (detail.Length == 0) return "开启 USB 网络共享失败。";
            return "开启 USB 网络共享失败：" + detail;
        }

        private static string OneLine(string value)
        {
            string text = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            if (text.Length > 120) text = text.Substring(0, 120);
            return text;
        }

        private static string ShortDetail(string value)
        {
            string text = (value ?? string.Empty).Trim();
            int newline = text.IndexOf('\n');
            if (newline >= 0) text = text.Substring(0, newline).Trim();
            if (text.StartsWith("setCurrentFunctions opId:", StringComparison.OrdinalIgnoreCase)) return string.Empty;
            if (text.Length > 80) text = text.Substring(0, 80);
            return text;
        }

        private enum Probe
        {
            Ready,
            Inactive,
            Unreadable
        }

        private sealed class ProbeSnapshot
        {
            public ProbeSnapshot(Probe state, string functions)
            {
                State = state;
                Functions = functions ?? string.Empty;
            }

            public Probe State { get; private set; }
            public string Functions { get; private set; }
        }
    }
}
