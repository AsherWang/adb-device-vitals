using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using AdbDeviceVitals.Models;

namespace AdbDeviceVitals.Services
{
    internal sealed record AnomalyEntry(DateTimeOffset Time, string Device, string Kind, string Detail)
    {
        [JsonIgnore]
        public string LocalTime => Time.ToLocalTime().ToString("MM-dd HH:mm:ss");
    }

    // 由监控和设置窗口共用，所有调用都在 UI 线程。
    internal sealed class AnomalyLog
    {
        private static readonly TimeSpan Retention = TimeSpan.FromDays(3);
        private readonly string _file;
        private readonly ObservableCollection<AnomalyEntry> _entries = new();
        private readonly Dictionary<string, DateTimeOffset> _active = new();
        private string _serial;
        private bool _loaded;
        private bool _dirty;
        private DateTimeOffset _retryAfter;

        internal ReadOnlyObservableCollection<AnomalyEntry> Entries { get; }

        internal AnomalyLog(string directory)
        {
            _file = Path.Combine(directory, "anomalies.jsonl");
            Entries = new(_entries);
        }

        internal void Observe(DeviceSnapshot sample, DateTimeOffset now)
        {
            string serial = sample.Connected ? sample.DeviceSerial : "";
            if (_serial != serial)
            {
                _active.Clear();
                _serial = serial;
            }
            string device = DeviceName(sample);
            Track(now, device, "设备连接异常", !sample.Connected, sample.Error);
            if (sample.Connected)
            {
                int? score = sample.SignalScore;
                if (score.HasValue)
                {
                    string detail = string.Join("，", new[] {
                        sample.RsrpDbm.HasValue ? $"RSRP {sample.RsrpDbm} dBm" : null,
                        sample.SinrDb.HasValue ? $"SINR {sample.SinrDb} dB" : null
                    }.Where(x => x != null));
                    Track(now, device, "信号弱", score <= 1, detail);
                }
                if (sample.BatteryTemperatureC.HasValue)
                    Track(now, device, "电池温度过高", sample.BatteryHot, $"电池温度 {sample.BatteryTemperatureC:0.0} °C");
                if (sample.ThermalStatus.HasValue)
                    Track(now, device, "系统热限制", sample.ThermallyLimited, $"Android 热状态等级 {sample.ThermalStatus}");
            }
            _active.Remove("采集失败");
            Maintain(now);
        }

        private static string DeviceName(DeviceSnapshot sample)
        {
            string serial = DeviceSelection.ShortSerial(sample.DeviceSerial);
            if (string.IsNullOrEmpty(serial)) return "ADB";
            return string.IsNullOrEmpty(sample.DeviceModel) ? serial : $"{sample.DeviceModel}（{serial}）";
        }

        internal void PollFailed(string detail, DateTimeOffset now)
        {
            Track(now, "ADB", "采集失败", true, detail);
            Maintain(now);
        }

        private void Track(DateTimeOffset now, string device, string kind, bool abnormal, string detail)
        {
            if (!abnormal) { _active.Remove(kind); return; }
            if (_active.TryGetValue(kind, out var since) && since > now - Retention) return;
            _active[kind] = now;
            Add(new(now, device, kind, detail ?? ""));
        }

        // 操作失败可能按固定周期重试；同设备的同一条错误在一分钟内只记一次。
        internal void Report(string device, string kind, string detail, DateTimeOffset now)
        {
            Maintain(now);
            if (_entries.TakeWhile(x => x.Time > now.AddMinutes(-1))
                .Any(x => x.Device == device && x.Kind == kind && x.Detail == detail)) return;
            Add(new(now, device, kind, detail));
            Maintain(now);
        }

        private void Add(AnomalyEntry entry)
        {
            int index = 0;
            while (index < _entries.Count && _entries[index].Time > entry.Time) index++;
            _entries.Insert(index, entry);
            _dirty = true;
        }

        internal void Maintain(DateTimeOffset now)
        {
            // 先清内存，即使文件暂时被占用，页面也只显示保留期内的事件。
            Trim(now);
            if (now < _retryAfter) return;
            try
            {
                if (!_loaded)
                {
                    if (File.Exists(_file))
                    {
                        var rows = File.ReadAllLines(_file);
                        var saved = new List<AnomalyEntry>();
                        foreach (var row in rows)
                        {
                            try
                            {
                                var entry = JsonSerializer.Deserialize<AnomalyEntry>(row);
                                if (entry != null && entry.Time > now - Retention && !string.IsNullOrEmpty(entry.Kind))
                                    saved.Add(entry);
                                else _dirty = true;
                            }
                            catch (JsonException) { _dirty = true; }
                        }
                        var sorted = _entries.Concat(saved).OrderByDescending(x => x.Time).ToList();
                        _entries.Clear();
                        foreach (var entry in sorted) _entries.Add(entry);
                    }
                    _loaded = true;
                }
                if (!_dirty) return;
                Directory.CreateDirectory(Path.GetDirectoryName(_file));
                File.WriteAllLines(_file + ".tmp", _entries.Select(x => JsonSerializer.Serialize(x)));
                File.Move(_file + ".tmp", _file, true);
                _dirty = false;
            }
            catch (IOException) { _retryAfter = now.AddSeconds(10); }
            catch (UnauthorizedAccessException) { _retryAfter = now.AddSeconds(10); }
        }

        private void Trim(DateTimeOffset now)
        {
            while (_entries.Count > 0 && _entries[^1].Time <= now - Retention)
            {
                _entries.RemoveAt(_entries.Count - 1);
                _dirty = true;
            }
        }
    }
}
