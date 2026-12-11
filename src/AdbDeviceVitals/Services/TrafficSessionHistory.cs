using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AdbDeviceVitals.Services
{
    internal sealed class TrafficSessionRun
    {
        public DateTimeOffset FirstSuccess { get; set; }
        public DateTimeOffset LastSuccess { get; set; }
        public DateTimeOffset? ExpiredAt { get; set; }
        public bool ReplacedByLogin { get; set; }
        public int Failures { get; set; }
        public string LoginMethod { get; set; } = "未标记";

        public string Summary
        {
            get
            {
                var span = LastSuccess - FirstSuccess;
                string duration = (span.Days > 0 ? span.Days + " 天 " : "")
                    + (span.TotalHours >= 1 ? span.Hours + " 小时 " : "") + span.Minutes + " 分钟";
                string state = ReplacedByLogin ? "已重新登录" : ExpiredAt.HasValue ? "疑似过期"
                    : Failures > 0 ? "连续失败 " + Failures + "/" + TrafficSessionHistory.FailureLimit : "观察中";
                return state + " · 已验证 " + duration;
            }
        }

        public string Times => "首次成功 " + Local(FirstSuccess) + "　最后成功 " + Local(LastSuccess)
            + (ExpiredAt.HasValue ? "　判定时间 " + Local(ExpiredAt.Value) : "");

        private static string Local(DateTimeOffset time) => time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    }

    // 每个运营商持有一份，查询结果在该运营商的查询锁内按完成顺序写入。
    internal sealed class TrafficSessionHistory
    {
        public const int FailureLimit = 3;
        private readonly string _path;
        private readonly Action<string> _trace;
        private readonly List<TrafficSessionRun> _runs;
        private int _initialFailures;
        private static readonly JsonSerializerOptions Options = new() { IgnoreReadOnlyProperties = true };

        public TrafficSessionHistory(string path, Action<string> trace)
        {
            _path = path;
            _trace = trace;
            try
            {
                if (File.Exists(path))
                    _runs = JsonSerializer.Deserialize<List<TrafficSessionRun>>(File.ReadAllText(path), Options);
            }
            catch (Exception ex) { _trace("读取查询持续时间失败：" + ex.Message); }
            _runs ??= new();
            _runs.RemoveAll(run => run == null || run.FirstSuccess == default || run.LastSuccess < run.FirstSuccess);
            if (_runs.Count > 0 && _runs[0].ExpiredAt.HasValue) _initialFailures = FailureLimit;
        }

        public IReadOnlyList<TrafficSessionRun> Runs => _runs;
        public event Action Updated;

        // 返回本次查询后是否已达到过期门槛。一次查询内部的导航和重试合并为一个结果。
        public bool Record(bool success, DateTimeOffset now)
        {
            var latest = _runs.Count > 0 ? _runs[0] : null;
            if (success)
            {
                _initialFailures = 0;
                if (latest == null || latest.ExpiredAt.HasValue || latest.ReplacedByLogin)
                    _runs.Insert(0, new TrafficSessionRun { FirstSuccess = now, LastSuccess = now });
                else
                {
                    if (now > latest.LastSuccess) latest.LastSuccess = now;
                    latest.Failures = 0;
                }
                Save();
                Updated?.Invoke();
                return false;
            }
            if (latest == null || latest.ReplacedByLogin || latest.ExpiredAt.HasValue)
            {
                _initialFailures = Math.Min(_initialFailures + 1, FailureLimit);
                return _initialFailures == FailureLimit;
            }
            if (++latest.Failures >= FailureLimit)
            {
                latest.ExpiredAt = now;
                _initialFailures = FailureLimit;
            }
            Save();
            Updated?.Invoke();
            return latest.ExpiredAt.HasValue;
        }

        public void Reauthenticated()
        {
            _initialFailures = 0;
            if (_runs.Count == 0 || _runs[0].ExpiredAt.HasValue || _runs[0].ReplacedByLogin) return;
            _runs[0].ReplacedByLogin = true;
            Save();
            Updated?.Invoke();
        }

        public void SetLoginMethod(TrafficSessionRun run, string method)
        {
            if (!_runs.Contains(run) || run.LoginMethod == method) return;
            run.LoginMethod = method;
            Save();
        }

        private void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(_runs, Options));
                File.Move(_path + ".tmp", _path, true);
            }
            catch (Exception ex) { _trace("保存查询持续时间失败：" + ex.Message); }
        }
    }
}
