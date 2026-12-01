using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AdbDeviceVitals.Models;

namespace AdbDeviceVitals.Services
{
    // 营业厅会话按运营商保存；每台受管设备用自己配置的阈值判断同一份余量。
    internal sealed class TetherQuota
    {
        private readonly object _gate = new object();
        private readonly string _directory;
        private readonly Dictionary<TrafficCarrier, double> _remaining = new();
        private Dictionary<string, ManagedDevice> _online = new(StringComparer.OrdinalIgnoreCase);

        internal TetherQuota(string directory)
        {
            _directory = directory;
            foreach (var carrier in new[] { TrafficCarrier.Broadnet, TrafficCarrier.Telecom })
            {
                try
                {
                    string path = BalancePath(carrier);
                    if (File.Exists(path) && double.TryParse(File.ReadAllText(path), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out double value) && double.IsFinite(value) && value >= 0)
                        _remaining[carrier] = value;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private string BalancePath(TrafficCarrier carrier) =>
            Path.Combine(_directory, CarrierMapping.CodeName(carrier) + "-remaining-g.txt");

        internal void Record(TrafficCarrier carrier, BroadnetTraffic traffic)
        {
            double? value = traffic?.RemainingG;
            if (carrier == TrafficCarrier.None || !value.HasValue || !double.IsFinite(value.Value)) return;
            lock (_gate)
            {
                if (_remaining.TryGetValue(carrier, out double old) && old == value.Value) return;
                _remaining[carrier] = value.Value;
                try
                {
                    string path = BalancePath(carrier);
                    Directory.CreateDirectory(_directory);
                    File.WriteAllText(path + ".tmp", value.Value.ToString("R", CultureInfo.InvariantCulture));
                    File.Move(path + ".tmp", path, true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        internal async Task UpdateOnlineAsync(IList<AdbDevice> devices, IList<ManagedDevice> managed, CarrierDetector detector)
        {
            var online = new Dictionary<string, ManagedDevice>(StringComparer.OrdinalIgnoreCase);
            foreach (var device in devices)
            {
                if (!DeviceSelection.IsAuthorized(device)) continue;
                ManagedDevice config = ManagedDeviceStore.Find(managed, device.Serial);
                if (config == null) continue;
                if (config.Carrier == TrafficCarrier.None)
                {
                    var carrier = await detector.DetectAsync(device.Serial, config.Slot).ConfigureAwait(false);
                    config = config.With(config.Serial, config.Slot, config.Priority, carrier);
                }
                online[device.Serial] = config;
            }
            lock (_gate) _online = online;
        }

        internal bool IsLow(string serial)
        {
            lock (_gate)
                return _online.TryGetValue(serial ?? "", out var device)
                    && _remaining.TryGetValue(device.Carrier, out double remaining)
                    && remaining < device.RemainingThresholdG;
        }

        internal HashSet<string> OtherOnlineDevices(string selected)
        {
            lock (_gate)
            {
                var others = new HashSet<string>(_online.Keys, StringComparer.OrdinalIgnoreCase);
                others.Remove(selected);
                return others;
            }
        }

        internal HashSet<string> LowOnlineSerials()
        {
            lock (_gate) return new HashSet<string>(_online.Keys.Where(IsLow), StringComparer.OrdinalIgnoreCase);
        }
    }
}
