using System.Collections.Generic;
using System.Globalization;

namespace AdbDeviceVitals.Services
{
    /// <summary>套餐余量查询结果（广电/电信通用）。类名是历史遗留，内容为通用数据。</summary>
    public sealed class BroadnetTraffic
    {
        public double? RemainingG
        {
            get
            {
                if (Packages.Count == 0) return null;
                double kb = 0;
                foreach (BroadnetPackage package in Packages)
                {
                    if (!double.IsFinite(package.RemainKb) || package.RemainKb < 0) return null;
                    kb += package.RemainKb;
                }
                return kb / 1048576.0;
            }
        }

        public string Phone = string.Empty;
        internal double? PackageAllowanceG
        {
            get
            {
                double total = 0;
                foreach (var package in Packages)
                {
                    double kb = package.TotalKb > 0 ? package.TotalKb : package.UsedKb + package.RemainKb;
                    if (!double.IsFinite(kb) || kb < 0) return null;
                    total += kb;
                }
                return total > 0 && double.IsFinite(total) ? BroadnetUsageStore.ToG(total) : null;
            }
        }

        public static string FormatG(double kb)
        {
            return (kb / 1048576.0).ToString("0.##", CultureInfo.InvariantCulture) + " G";
        }

        public string Balance = string.Empty;       // 话费余额，元
        public string MonthlySpend = string.Empty;  // 当月消费，元
        public string MonthlyUsed = string.Empty;   // 本月已用流量，形如 "120.19 G"（各包之和）
        public double MonthlyUsedKb;                // 本月已用原始 KB（未四舍五入），供用量统计差分
        public List<BroadnetPackage> Packages = new List<BroadnetPackage>();
    }

    public sealed class BroadnetPackage
    {
        internal static bool TryParseKb(string raw, string defaultUnit, out double kb)
        {
            kb = 0;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string text = raw.Trim();
            int i = 0;
            while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.')) i++;
            double value;
            if (!double.TryParse(text.Substring(0, i), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                return false;
            string unit = text.Substring(i).Trim();
            switch ((unit.Length == 0 ? defaultUnit : unit).ToUpperInvariant())
            {
                case "K": case "KB": kb = value; break;
                case "M": case "MB": kb = value * 1024; break;
                case "G": case "GB": kb = value * 1048576; break;
                case "T": case "TB": kb = value * 1073741824; break;
                default: return false;
            }
            return double.IsFinite(kb);
        }

        public string Name = string.Empty;
        public string Used = string.Empty;
        public string Remain = string.Empty;
        public string Total = string.Empty;
        public string Unit = string.Empty;
        // 原始 KB 数值（未格式化），只用于用量统计的按包差分。
        public double UsedKb;
        public double RemainKb = double.NaN;
        public double TotalKb;
    }
}
