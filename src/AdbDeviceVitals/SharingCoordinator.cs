using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AdbDeviceVitals.Models;
using AdbDeviceVitals.Services;
using WF = System.Windows.Forms;

namespace AdbDeviceVitals
{
    /// <summary>
    /// 集中协调 USB 网络共享、低余量停用、USB 掉线恢复看门狗、USB 公网探测切机与 Windows 移动热点联动。
    /// 从 MainWindow 抽离以降低主窗口复杂度；UI 提示与状态更新通过回调注入。
    /// </summary>
    internal sealed class SharingCoordinator
    {
        private readonly AdbClient _adb;
        private readonly TetherQuota _quota;
        private readonly AnomalyLog _anomalies;
        private readonly UsbTetheringService _tether;
        private readonly PcHotspotService _pcHotspot = new();
        private readonly UsbTetherWatchdog _usbWatchdog = new();
        private readonly UsbInternetWatchdog _internet = new();
        private readonly CancellationTokenSource _lifetime = new();
        private readonly HashSet<string> _stoppingUsb = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _nextUsbStopCheck = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _retireUsb = new(StringComparer.OrdinalIgnoreCase);

        private readonly Action<string, string, WF.ToolTipIcon> _notify;
        private readonly Action<PcHotspotSnapshot> _applyHotspotSnapshot;
        private readonly Action<string> _showHotspotWarning;
        private readonly Action _disableHotspotSwitch;
        private readonly Action _showNoInternetStatus;

        private volatile string _readyUsbSerial = string.Empty;
        private volatile string _sharingTarget = string.Empty;
        private bool _sharingReady;
        private bool _shutdownDone;
        private CancellationTokenSource _internetRun;
        private int _networkChanged;
        private string _verifiedCandidate = string.Empty;

        private bool _usbTetherRunning;
        private CancellationTokenSource _tetherCancellation;
        private bool _usbWatchdogRunning;
        private bool _usbWatchdogFailureNotified;
        private CancellationTokenSource _usbWatchdogCancellation;

        private bool _pcHotspotBusy;
        private bool _pcHotspotWasOn;
        private bool _pcHotspotManualOff;
        private DateTime _nextHotspotStart = DateTime.MinValue;
        private int _hotspotRevision;
        private bool _pcHotspotStatusBusy;
        private bool _pcHotspotStartPending;
        private CancellationTokenSource _pcHotspotCancellation;
        private DateTime _lastPcHotspotPoll = DateTime.MinValue;

        internal SharingCoordinator(
            AdbClient adb,
            TetherQuota quota,
            AnomalyLog anomalies,
            Action<string, string, WF.ToolTipIcon> notify,
            Action<PcHotspotSnapshot> applyHotspotSnapshot,
            Action<string> showHotspotWarning,
            Action disableHotspotSwitch,
            Action showNoInternetStatus)
        {
            _adb = adb;
            _quota = quota;
            _anomalies = anomalies;
            _notify = notify;
            _applyHotspotSnapshot = applyHotspotSnapshot;
            _showHotspotWarning = showHotspotWarning;
            _disableHotspotSwitch = disableHotspotSwitch;
            _showNoInternetStatus = showNoInternetStatus;
            _tether = new UsbTetheringService(_adb, CanChangeTether);
        }

        internal UsbInternetWatchdog InternetWatchdog => _internet;
        internal string SharingTarget => _sharingTarget;
        internal bool IsUsbTetherRunning => _usbTetherRunning;
        internal bool IsPcHotspotBusy => _pcHotspotBusy;

        internal bool HasConfirmedInternetFault(DeviceSnapshot snapshot)
        {
            return snapshot != null
                && !_quota.IsLow(snapshot.DeviceSerial)
                && _internet.ConfirmedFault
                && snapshot.UsbTetheringActive
                && snapshot.DeviceSerial == _sharingTarget;
        }

        internal void OnNetworkStatusChanged(object sender)
        {
            Interlocked.Exchange(ref _networkChanged, 1);
        }

        internal void MarkInitialReady(bool hasPolled)
        {
            if (_shutdownDone) return;
            _sharingReady = true;
            _pcHotspotStartPending |= AppSettings.AutoStartPcHotspot && !_pcHotspotManualOff;
            if (_sharingTarget.Length > 0 && !_quota.IsLow(_sharingTarget)) StartUsbTethering();
            RefreshPcHotspotStatus(true, hasPolled);
        }

        internal void Reconcile(DeviceSnapshot snapshot, bool hasPolled)
        {
            var low = _quota.LowOnlineSerials();
            bool automatic = AppSettings.AutoEnableUsbTethering || AppSettings.AutoRecoverUsbTethering;
            if (!automatic) low.Clear();
            string next = snapshot.Connected && !low.Contains(snapshot.DeviceSerial) ? snapshot.DeviceSerial : string.Empty;
            if (!string.Equals(next, _sharingTarget, StringComparison.OrdinalIgnoreCase))
            {
                CancelPcHotspot();
                _pcHotspotStartPending |= _pcHotspotWasOn || (_sharingReady && AppSettings.AutoStartPcHotspot && !_pcHotspotManualOff);
                _nextHotspotStart = DateTime.MinValue;
                _lastPcHotspotPoll = DateTime.MinValue;
                _sharingTarget = next;
                _internet.Select(next);
                _retireUsb.TryRemove(next, out _);
                if (next.Length > 0 && _verifiedCandidate == next)
                    _internet.Observe(UsbInternetState.Internet, DateTime.UtcNow, false);
                _verifiedCandidate = string.Empty;
                CancelUsbTethering();
                CancelUsbTetherWatchdog();
                if (_sharingReady && next.Length > 0) StartUsbTethering();
            }

            _readyUsbSerial = snapshot.UsbTetheringActive && (!NeedsInternetVerification(next) || _internet.Ready(next))
                ? next : string.Empty;
            var toStop = low;
            if (automatic)
                foreach (string serial in _quota.OtherOnlineDevices(next))
                    if (_retireUsb.ContainsKey(serial)) toStop.Add(serial);
            // 新机进入 TetheredState 后再收起其他受管手机的共享，低余量设备则立即停用。
            if (AppSettings.AutoEnableUsbTethering && _readyUsbSerial.Length > 0)
                toStop.UnionWith(_quota.OtherOnlineDevices(next));
            foreach (string serial in new List<string>(_nextUsbStopCheck.Keys))
                if (!toStop.Contains(serial)) _nextUsbStopCheck.Remove(serial);
            foreach (string serial in toStop)
            {
                if (_nextUsbStopCheck.TryGetValue(serial, out DateTime nextCheck) && nextCheck > DateTime.UtcNow) continue;
                if (_stoppingUsb.Add(serial)) _ = StopUnusedTetherAsync(serial);
            }
        }

        internal void CheckUsbTetherWatchdog(DeviceSnapshot snapshot, bool hasPolled)
        {
            bool busy = !_sharingReady || !CanChangeTether(snapshot.DeviceSerial, true) || _usbTetherRunning || _usbWatchdogRunning;
            bool recover = _usbWatchdog.Observe(snapshot, DateTime.UtcNow,
                AppSettings.AutoRecoverUsbTethering, AppSettings.AutoEnableUsbTethering, busy);
            if (recover) StartUsbTetherRecovery();
        }

        internal async Task CheckUsbInternetAsync(DeviceSnapshot snapshot, bool hasPolled)
        {
            string primary = _sharingTarget;
            if (!_sharingReady || !snapshot.Connected || !snapshot.UsbTetheringActive || primary != snapshot.DeviceSerial ||
                ManagedDeviceStore.Find(AppSettings.ManagedDeviceList, primary) == null || _usbTetherRunning || _usbWatchdogRunning) return;
            if (!_internet.Due(DateTime.UtcNow, Interlocked.Exchange(ref _networkChanged, 0) != 0)) return;
            using var source = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _internetRun = source;
            var token = source.Token;
            try
            {
                UsbInternetState before = _internet.State;
                var state = await ProbeInternetAsync(primary, token);
                token.ThrowIfCancellationRequested();
                if (primary != _sharingTarget) return;
                bool recover = _internet.Observe(state, DateTime.UtcNow,
                    AppSettings.AutoRecoverUsbTethering && !_quota.IsLow(primary) && _stoppingUsb.Count == 0);
                if (before != state) new TetherLog().Write("Windows USB internet " + primary + " " + state);
                if (!recover) return;
                _pcHotspotStartPending |= _pcHotspotWasOn && !_pcHotspotManualOff;
                string problem = state == UsbInternetState.GatewayUnavailable
                    ? "Windows USB 网卡或网关不可达，正在重启这台手机的 USB 共享"
                    : "USB 网卡公网探测失败，" + await UsbInternetProbe.PhoneNetworkAsync(_adb, primary) +
                        "，手机共享上游为 " + (string.IsNullOrEmpty(snapshot.UpstreamInterface) ? "未知" : snapshot.UpstreamInterface);
                token.ThrowIfCancellationRequested();
                _anomalies.Report(DeviceSelection.ShortSerial(primary), "USB 共享无法联网", problem, DateTimeOffset.UtcNow);
                _showNoInternetStatus?.Invoke();
                var online = _quota.OtherOnlineDevices(primary);
                var alternatives = new List<string>();
                foreach (var device in AppSettings.ManagedDeviceList)
                    if (online.Contains(device.Serial) && !_quota.IsLow(device.Serial)) alternatives.Add(device.Serial);

                bool Allowed(string serial) => !token.IsCancellationRequested && primary == _sharingTarget &&
                    AppSettings.AutoRecoverUsbTethering && !_quota.IsLow(serial);
                async Task<bool> Change(string serial, bool enable)
                {
                    bool rollback = !enable && serial != primary;
                    if (rollback) _retireUsb.TryAdd(serial, 0);
                    bool Guard() => rollback ? !_shutdownDone && _sharingTarget != serial : Allowed(serial);
                    var result = await _tether.ChangeForInternetRecoveryAsync(serial, enable, Guard,
                        rollback ? _lifetime.Token : token);
                    if (rollback && result.Succeeded) _retireUsb.TryRemove(serial, out _);
                    return result.Succeeded;
                }
                async Task<bool> Verify(string serial)
                {
                    // 手机开启 RNDIS 到 Windows 完成 DHCP 有间隔。
                    var timeout = Stopwatch.StartNew();
                    do
                    {
                        if (!Allowed(serial)) return false;
                        if (await ProbeInternetAsync(serial, token) == UsbInternetState.Internet) return Allowed(serial);
                        await Task.Delay(2000, token);
                    } while (timeout.Elapsed < TimeSpan.FromSeconds(25));
                    return false;
                }
                string selected = await _internet.RecoverAsync(primary, state, alternatives, Change, Verify, token);
                token.ThrowIfCancellationRequested();
                if (selected == primary)
                    _internet.Observe(UsbInternetState.Internet, DateTime.UtcNow, false);
                else if (selected.Length > 0)
                {
                    _verifiedCandidate = selected;
                    _retireUsb.TryAdd(primary, 0);
                }
                var message = selected.Length == 0 ? "没有验证通过的备用设备，5 分钟后再尝试恢复。" :
                    selected == primary ? "已验证当前 USB 网卡恢复联网。" :
                    "已验证备用设备 " + DeviceSelection.ShortSerial(selected) + " 可以联网，切换共享。";
                new TetherLog().Write("Windows USB recovery " + primary + " " + message);
                _notify?.Invoke("USB 联网检测", message, selected.Length == 0 ? WF.ToolTipIcon.Warning : WF.ToolTipIcon.Info);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { new TetherLog().Write("Windows USB recovery failed: " + ex.Message); }
            finally { _internetRun = null; }
        }

        internal async void RefreshPcHotspotStatus(bool force, bool hasPolled)
        {
            if (_shutdownDone || _pcHotspotStatusBusy || _pcHotspotBusy) return;
            if (!force && DateTime.UtcNow - _lastPcHotspotPoll < TimeSpan.FromSeconds(5)) return;
            _lastPcHotspotPoll = DateTime.UtcNow;
            _pcHotspotStatusBusy = true;
            int revision = _hotspotRevision;
            string serial = _sharingTarget;
            try
            {
                var snapshot = await Task.Run(() => _pcHotspot.Read(serial));
                if (_shutdownDone || revision != _hotspotRevision || serial != _sharingTarget) return;
                _applyHotspotSnapshot?.Invoke(snapshot);
                if (!snapshot.Supported || !hasPolled) return;
                _pcHotspotWasOn = snapshot.State == PcHotspotState.On;
                var action = snapshot.NextAction(_pcHotspotStartPending);
                if (action == HotspotAction.Stop)
                {
                    _pcHotspotStartPending = true;
                    // 先关闭来源错误或无法核实的热点。网卡就绪后下一轮再开启。
                    await ChangePcHotspotAsync(false, serial);
                }
                else if (action == HotspotAction.Keep)
                    _pcHotspotStartPending = false;
                else if (action == HotspotAction.Start && DateTime.UtcNow >= _nextHotspotStart &&
                    (!NeedsInternetVerification(serial) || _internet.Ready(serial)))
                    await ChangePcHotspotAsync(true, serial);
            }
            catch (Exception ex)
            {
                if (!_shutdownDone) _applyHotspotSnapshot?.Invoke(PcHotspotSnapshot.Unavailable(PcHotspotService.ExceptionMessage(ex)));
            }
            finally { _pcHotspotStatusBusy = false; }
        }

        internal async Task TogglePcHotspotFromUiAsync(bool enable, bool hasPolled)
        {
            if (_pcHotspotBusy) return;
            _pcHotspotManualOff = !enable;
            _pcHotspotStartPending = enable;
            _pcHotspotWasOn = false;
            _nextHotspotStart = DateTime.MinValue;
            await ChangePcHotspotAsync(enable, _sharingTarget);
            RefreshPcHotspotStatus(true, hasPolled);
        }

        internal void ResetAfterSettingsSaved(bool recoverJustEnabled)
        {
            _internetRun?.Cancel();
            _internet.ClearFailover();
            _internet.Select(string.Empty);
            _verifiedCandidate = string.Empty;
            if (recoverJustEnabled) _usbWatchdog.NoteManualOn();
            _sharingTarget = string.Empty;
            CancelUsbTethering();
            CancelUsbTetherWatchdog();
            CancelPcHotspot();
            _pcHotspotManualOff = false;
            _pcHotspotStartPending = AppSettings.AutoStartPcHotspot || _pcHotspotWasOn;
        }

        internal void Shutdown()
        {
            _shutdownDone = true;
            _lifetime.Cancel();
            CancelUsbTethering();
            CancelUsbTetherWatchdog();
            CancelPcHotspot();
        }

        private bool CanChangeTether(string serial, bool enable)
        {
            if (_lifetime.IsCancellationRequested) return false;
            if (!AppSettings.AutoEnableUsbTethering && !AppSettings.AutoRecoverUsbTethering) return false;
            if (!enable)
            {
                string ready = _readyUsbSerial;
                if (serial != _sharingTarget && _retireUsb.ContainsKey(serial)) return true;
                return _quota.IsLow(serial) || (AppSettings.AutoEnableUsbTethering && ready.Length > 0
                    && ready == _sharingTarget && !_quota.IsLow(ready)
                    && !string.Equals(ready, serial, StringComparison.OrdinalIgnoreCase));
            }
            return string.Equals(serial, _sharingTarget, StringComparison.OrdinalIgnoreCase) && !_quota.IsLow(serial);
        }

        private async Task StopUnusedTetherAsync(string serial)
        {
            try
            {
                var result = await _tether.SetEnabledAsync(false, _lifetime.Token, serial);
                if (_shutdownDone || !result.Completed) return;
                if (result.Succeeded) _retireUsb.TryRemove(serial, out _);
                if (result.Changed || !result.Succeeded)
                    _notify?.Invoke(_quota.IsLow(serial) ? "剩余流量低于阈值" : "USB 共享设备切换",
                        DeviceSelection.ShortSerial(serial) + " · " + result.Message,
                        result.Succeeded ? WF.ToolTipIcon.Info : WF.ToolTipIcon.Warning);
            }
            finally
            {
                _stoppingUsb.Remove(serial);
                _nextUsbStopCheck[serial] = DateTime.UtcNow.AddMinutes(1);
            }
        }

        private static bool NeedsInternetVerification(string serial) => AppSettings.AutoRecoverUsbTethering &&
            ManagedDeviceStore.Find(AppSettings.ManagedDeviceList, serial) != null;

        private static async Task<UsbInternetState> ProbeInternetAsync(string serial, CancellationToken token)
        {
            try { return await Task.Run(() => UsbInternetProbe.CheckAsync(serial, token), token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                new TetherLog().Write("Windows USB probe unavailable: " + ex.Message);
                return UsbInternetState.Unknown;
            }
        }

        private async void StartUsbTetherRecovery()
        {
            if (_usbWatchdogRunning || _usbTetherRunning) return;
            _usbWatchdogRunning = true;
            CancellationTokenSource source = new CancellationTokenSource();
            _usbWatchdogCancellation = source;
            string serial = _sharingTarget;
            _anomalies.Report(DeviceSelection.ShortSerial(serial), "USB 共享中断", "检测到共享断开，正在自动恢复。", DateTimeOffset.UtcNow);
            _notify?.Invoke("USB 网络共享", "检测到网络共享已断开，正在尝试重新开启。", WF.ToolTipIcon.Info);
            try
            {
                UsbTetherResult result = await Task.Run(
                    delegate { return _tether.SetEnabledAsync(true, source.Token, serial); });
                if (source.IsCancellationRequested || !ReferenceEquals(_usbWatchdogCancellation, source)) return;
                ShowUsbWatchdogResult(result);
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(_usbWatchdogCancellation, source))
                    ShowUsbWatchdogResult(UsbTetherResult.Failed(ex.Message));
            }
        }

        private void ShowUsbWatchdogResult(UsbTetherResult result)
        {
            _usbWatchdogRunning = false;
            if (!result.Completed) return;
            if (result.Succeeded)
            {
                _usbWatchdogFailureNotified = false;
                if (result.Changed) _notify?.Invoke("USB 网络共享", "已自动恢复 USB 网络共享。", WF.ToolTipIcon.Info);
            }
            else
            {
                _anomalies.Report(DeviceSelection.ShortSerial(_sharingTarget), "USB 共享恢复失败", result.Message, DateTimeOffset.UtcNow);
                if (!_usbWatchdogFailureNotified)
                {
                    _notify?.Invoke("USB 网络共享", "自动恢复失败：" + result.Message + "。稍后会再试。", WF.ToolTipIcon.Warning);
                    _usbWatchdogFailureNotified = true;
                }
            }
        }

        private void CancelUsbTetherWatchdog()
        {
            _usbWatchdogRunning = false;
            CancellationTokenSource source = _usbWatchdogCancellation;
            _usbWatchdogCancellation = null;
            if (source == null) return;
            try { source.Cancel(); } catch (ObjectDisposedException) { }
        }

        private async void StartUsbTethering()
        {
            CancelUsbTethering();
            if (!AppSettings.AutoEnableUsbTethering) return;

            CancellationTokenSource source = new CancellationTokenSource();
            _tetherCancellation = source;
            string serial = _sharingTarget;
            _usbTetherRunning = true;
            try
            {
                UsbTetherResult result = await Task.Run(
                    delegate { return _tether.EnsureAsync(source.Token, serial); });
                if (source.IsCancellationRequested || !ReferenceEquals(_tetherCancellation, source)) return;
                ShowTetherResult(result);
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(_tetherCancellation, source)) ShowTetherResult(UsbTetherResult.Failed(ex.Message));
            }
        }

        private void ShowTetherResult(UsbTetherResult result)
        {
            _usbTetherRunning = false;
            if (!result.Completed) return;
            if (!result.Succeeded)
            {
                _anomalies.Report(DeviceSelection.ShortSerial(_sharingTarget), "USB 共享开启失败", result.Message, DateTimeOffset.UtcNow);
                _notify?.Invoke("USB 网络共享", result.Message, WF.ToolTipIcon.Warning);
            }
            else if (result.Changed) _notify?.Invoke("USB 网络共享", result.Message, WF.ToolTipIcon.Info);
            RefreshPcHotspotStatus(true, true);
        }

        private void CancelUsbTethering()
        {
            _usbTetherRunning = false;
            CancellationTokenSource source = _tetherCancellation;
            _tetherCancellation = null;
            if (source == null) return;
            try { source.Cancel(); } catch (ObjectDisposedException) { }
        }

        private async Task ChangePcHotspotAsync(bool enable, string serial)
        {
            if (_pcHotspotBusy || _shutdownDone) return;
            _pcHotspotBusy = true;
            _hotspotRevision++;
            using var source = new CancellationTokenSource();
            _pcHotspotCancellation = source;
            _disableHotspotSwitch?.Invoke();
            try
            {
                var result = await Task.Run(() => _pcHotspot.SetEnabledAsync(enable, serial, source.Token));
                if (source.IsCancellationRequested || _shutdownDone) return;
                if (result.Succeeded)
                {
                    _pcHotspotWasOn = enable;
                    if (enable) _pcHotspotStartPending = false;
                }
                else if (result.Completed)
                {
                    _anomalies.Report("本机", "电脑热点切换失败", result.Message, DateTimeOffset.UtcNow);
                    _nextHotspotStart = DateTime.UtcNow.AddSeconds(30);
                    _notify?.Invoke("电脑热点", result.Message, WF.ToolTipIcon.Warning);
                    _showHotspotWarning?.Invoke(result.Message);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _showHotspotWarning?.Invoke(PcHotspotService.ExceptionMessage(ex)); }
            finally
            {
                _pcHotspotCancellation = null;
                _pcHotspotBusy = false;
            }
        }

        private void CancelPcHotspot()
        {
            _hotspotRevision++;
            _pcHotspotCancellation?.Cancel();
        }
    }
}
