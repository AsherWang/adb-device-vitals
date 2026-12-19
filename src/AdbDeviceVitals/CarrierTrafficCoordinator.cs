using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using AdbDeviceVitals.Services;

namespace AdbDeviceVitals
{
    /// <summary>
    /// 集中管理双运营商（广电 / 电信）的套餐余量缓存、用量采样落盘节流与月度统计聚合。
    /// 从 MainWindow 抽离以降低主窗口状态复杂度，与 WPF 控件无耦合。
    /// </summary>
    internal sealed class CarrierTrafficCoordinator
    {
        private readonly TetherQuota _quota;
        private readonly Dictionary<TrafficCarrier, BroadnetUsageStore> _usageStoresByCarrier = new();
        private readonly Dictionary<TrafficCarrier, DateTime> _lastUsageAppendedAtByCarrier = new();
        private readonly Dictionary<TrafficCarrier, double> _lastUsageAppendedKbByCarrier = new();
        private readonly Dictionary<TrafficCarrier, BroadnetTraffic> _trafficByCarrier = new();
        private readonly Dictionary<TrafficCarrier, UsageStats> _statsByCarrier = new();

        internal CarrierTrafficCoordinator(TetherQuota quota)
        {
            _quota = quota;
        }

        internal void CacheTraffic(TrafficCarrier carrier, BroadnetTraffic traffic, Action<string> trace)
        {
            if (carrier == TrafficCarrier.None || traffic == null) return;
            _quota?.Record(carrier, traffic);
            _trafficByCarrier[carrier] = traffic;
            RecordUsageSample(carrier, traffic, trace);
            _statsByCarrier[carrier] = BuildUsageStats(carrier);
        }

        internal void ClearCarrier(TrafficCarrier carrier)
        {
            _trafficByCarrier.Remove(carrier);
            _statsByCarrier.Remove(carrier);
        }

        internal BroadnetTraffic GetCachedTraffic(TrafficCarrier carrier)
        {
            return _trafficByCarrier.TryGetValue(carrier, out BroadnetTraffic traffic) ? traffic : null;
        }

        internal UsageStats GetCachedStats(TrafficCarrier carrier)
        {
            var today = DateTime.Today;
            if (!_statsByCarrier.TryGetValue(carrier, out UsageStats stats)
                || stats.MonthStart.Year != today.Year
                || stats.MonthStart.Month != today.Month)
            {
                stats = BuildUsageStats(carrier);
                _statsByCarrier[carrier] = stats;
            }
            return stats;
        }

        private BroadnetUsageStore StoreFor(TrafficCarrier carrier)
        {
            if (!_usageStoresByCarrier.TryGetValue(carrier, out BroadnetUsageStore store) || store == null)
            {
                store = new BroadnetUsageStore(carrier);
                _usageStoresByCarrier[carrier] = store;
            }
            return store;
        }

        private void RecordUsageSample(TrafficCarrier carrier, BroadnetTraffic traffic, Action<string> trace)
        {
            try
            {
                double? allowanceG = traffic.PackageAllowanceG;
                if (traffic.Packages.Count == 0 || !double.IsFinite(traffic.MonthlyUsedKb) || traffic.MonthlyUsedKb < 0
                    || (traffic.MonthlyUsedKb == 0 && (!allowanceG.HasValue || traffic.Packages.Exists(pkg =>
                        !BroadnetPackage.TryParseKb(pkg.Used, pkg.Unit, out double used) || used != 0))))
                {
                    trace?.Invoke("RecordUsageSample skipped: no valid packages / zero used ("
                        + CarrierMapping.CodeName(carrier) + ")");
                    return;
                }
                DateTime now = DateTime.Now;
                _lastUsageAppendedAtByCarrier.TryGetValue(carrier, out DateTime lastAt);
                _lastUsageAppendedKbByCarrier.TryGetValue(carrier, out double lastKb);
                if (now - lastAt < TimeSpan.FromMinutes(1)
                    && Math.Abs(traffic.MonthlyUsedKb - lastKb) < 0.01) return;

                List<KeyValuePair<string, double>> packages = new List<KeyValuePair<string, double>>();
                foreach (BroadnetPackage pkg in traffic.Packages)
                {
                    string name = pkg.Name ?? string.Empty;
                    if (name.Length == 0) continue;
                    packages.Add(new KeyValuePair<string, double>(name, pkg.UsedKb));
                }
                StoreFor(carrier).Append(now, traffic.MonthlyUsedKb, traffic.Balance ?? string.Empty, packages,
                    allowanceG, traffic.RemainingG);
                _lastUsageAppendedAtByCarrier[carrier] = now;
                _lastUsageAppendedKbByCarrier[carrier] = traffic.MonthlyUsedKb;
            }
            catch (Exception ex)
            {
                trace?.Invoke("RecordUsageSample THREW: " + ex.Message);
            }
        }

        private UsageStats BuildUsageStats(TrafficCarrier carrier)
        {
            try
            {
                DateTime now = DateTime.Now;
                return BroadnetUsageStore.Analyze(StoreFor(carrier).ReadCurrentMonth(now), now);
            }
            catch
            {
                return new UsageStats();
            }
        }

        /// <summary>卡片主读数：只累计还能用的包，按 G 求和；显示成一行的「xx G」。</summary>
        internal static string RemainSummary(BroadnetTraffic traffic)
        {
            double? remaining = traffic?.RemainingG;
            return remaining.HasValue ? remaining.Value.ToString("0.##", CultureInfo.InvariantCulture) + " G" : "暂无余量";
        }

        /// <summary>把套餐余量拼成气泡可读摘要：只留有剩余的包 + 话费，避免文本过长。</summary>
        internal static string FormatBalloonSummary(BroadnetTraffic traffic)
        {
            if (traffic == null || traffic.Packages.Count == 0)
                return "已登录，但暂时读不到套餐数据；可能是站点临时风控或页面改版，请稍后重试。";

            StringBuilder sb = new StringBuilder();
            if (!string.IsNullOrEmpty(traffic.MonthlyUsed))
                sb.Append("本月已用 ").Append(traffic.MonthlyUsed).Append('\n');
            if (!string.IsNullOrEmpty(traffic.Balance))
                sb.Append("话费余额 ").Append(traffic.Balance).Append(" 元\n");
            int shown = 0;
            foreach (BroadnetPackage pkg in traffic.Packages)
            {
                if (!double.TryParse(pkg.Remain, NumberStyles.Float, CultureInfo.InvariantCulture, out double remain) || remain <= 0)
                    continue;
                string name = pkg.Name.Length > 16 ? pkg.Name.Substring(0, 16) + "…" : pkg.Name;
                sb.Append(name).Append(" 剩余 ").Append(pkg.Remain).Append(' ').Append(pkg.Unit)
                  .Append(" / 共 ").Append(pkg.Total).Append('\n');
                shown++;
            }
            if (shown == 0) sb.Append("当前没有可用流量包（剩余均为 0）\n");
            return sb.ToString().TrimEnd('\n');
        }
    }
}
