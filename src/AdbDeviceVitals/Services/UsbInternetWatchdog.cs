using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AdbDeviceVitals.Services
{
    internal sealed class UsbInternetWatchdog
    {
        private string _serial = "";
        private DateTime _nextProbe, _lastProbe, _retryAfter;
        private int _failures;
        private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);
        internal UsbInternetState State { get; private set; }
        internal bool ConfirmedFault => _failures >= 3;
        internal bool Ready(string serial) => _serial == serial && State == UsbInternetState.Internet;

        internal void Select(string serial)
        {
            if (_serial == serial) return;
            _serial = serial;
            State = UsbInternetState.Unknown;
            _failures = 0;
            _nextProbe = _lastProbe = _retryAfter = DateTime.MinValue;
        }

        internal bool Due(DateTime now, bool networkChanged)
        {
            if (networkChanged && _lastProbe.AddSeconds(5) < _nextProbe) _nextProbe = _lastProbe.AddSeconds(5);
            return now >= _nextProbe;
        }

        internal bool Observe(UsbInternetState result, DateTime now, bool recover)
        {
            if (result != State || result is UsbInternetState.Internet or UsbInternetState.Unknown) _failures = 0;
            State = result;
            if (result is UsbInternetState.GatewayUnavailable or UsbInternetState.NoInternet) _failures++;
            _lastProbe = now;
            _nextProbe = now.AddSeconds(result == UsbInternetState.Internet ? 60 :
                result == UsbInternetState.Unknown || ConfirmedFault ? 30 : 5);
            if (result == UsbInternetState.Internet) _retryAfter = DateTime.MinValue;
            if (!recover || !ConfirmedFault || now < _retryAfter) return false;
            _retryAfter = now.AddMinutes(5);
            return true;
        }

        // 仅在备用机的公网探测成功后排除故障机。断开后重新插入，恢复按原优先级选择。
        internal void CommitFailover(IEnumerable<string> failed)
        {
            lock (_failed) _failed.UnionWith(failed);
        }

        internal void ClearFailover() { lock (_failed) _failed.Clear(); }

        internal async Task<string> RecoverAsync(string primary, UsbInternetState fault, IEnumerable<string> alternatives,
            Func<string, bool, Task<bool>> change, Func<string, Task<bool>> verify, CancellationToken token)
        {
            if (fault == UsbInternetState.GatewayUnavailable)
            {
                token.ThrowIfCancellationRequested();
                if (await change(primary, false) && await change(primary, true) && await verify(primary))
                    return primary;
            }
            var failed = new List<string> { primary };
            foreach (string candidate in alternatives)
            {
                token.ThrowIfCancellationRequested();
                bool verified = false;
                bool stopped = true;
                try
                {
                    if (await change(candidate, true) && await verify(candidate))
                    {
                        token.ThrowIfCancellationRequested();
                        CommitFailover(failed);
                        verified = true;
                        return candidate;
                    }
                }
                finally
                {
                    if (!verified) stopped = await change(candidate, false);
                }
                if (!stopped) break;
                failed.Add(candidate);
            }
            return "";
        }

        internal void ExcludeFailed(IList<AdbDevice> devices, IList<string> priority, HashSet<string> excluded)
        {
            lock (_failed)
            {
                _failed.IntersectWith(devices.Where(DeviceSelection.IsAuthorized).Select(d => d.Serial));
                if (devices.Any(d => DeviceSelection.IsAuthorized(d) && priority.Contains(d.Serial, StringComparer.OrdinalIgnoreCase)
                    && !_failed.Contains(d.Serial) && !excluded.Contains(d.Serial)))
                    excluded.UnionWith(_failed);
                else _failed.Clear();
            }
        }
    }
}
