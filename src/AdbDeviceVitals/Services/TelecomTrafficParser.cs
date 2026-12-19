using System;
using System.Globalization;
using System.Text.Json;

namespace AdbDeviceVitals.Services
{
    /// <summary>
    /// 电信 189.cn 接口响应的纯解析（无 WebView2 依赖，测试项目可直接链接）。
    /// 实测响应（2026-11-21）：
    ///   queryMobileUsageInfo.do → data.remainingGeneralData "138.85GB" / usedGeneralData "16.15GB" /
    ///                             remainingDedicatedData "4.52GB" / usedDedicatedData "26.80GB"
    ///   queryMobileBalance.do   → data.mobileBalance "57.09"
    /// 值自带单位字符串，统一换算成 KB 数值供差分统计。
    /// </summary>
    internal static class TelecomTrafficParser
    {
        internal static BroadnetTraffic ParseUsage(string usageBody, string balanceBody)
        {
            if (string.IsNullOrWhiteSpace(usageBody)) return null;
            BroadnetTraffic result = new BroadnetTraffic();
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(usageBody))
                {
                    JsonElement root = doc.RootElement;
                    if (!TryGet(root, "data", out JsonElement data)) return null;
                    double usedGeneral = UnitToKb(GetString(data, "usedGeneralData"));
                    double usedDedicated = UnitToKb(GetString(data, "usedDedicatedData"));
                    if (!TryRemaining(data, "remainingGeneralData", usedGeneral, out double remainGeneral)
                        || !TryRemaining(data, "remainingDedicatedData", usedDedicated, out double remainDedicated))
                        return null;
                    if (remainGeneral <= 0 && remainDedicated <= 0 && usedGeneral <= 0 && usedDedicated <= 0)
                        return null;
                    if (usedGeneral > 0 || remainGeneral > 0)
                        result.Packages.Add(MakePackage("通用流量", usedGeneral, remainGeneral));
                    if (usedDedicated > 0 || remainDedicated > 0)
                        result.Packages.Add(MakePackage("专用流量", usedDedicated, remainDedicated));
                    result.MonthlyUsedKb = usedGeneral + usedDedicated;
                    result.MonthlyUsed = BroadnetTraffic.FormatG(result.MonthlyUsedKb);
                }
            }
            catch { return null; }
            if (result.Packages.Count == 0) return null;

            if (!string.IsNullOrWhiteSpace(balanceBody))
            {
                try
                {
                    using (JsonDocument doc = JsonDocument.Parse(balanceBody))
                    {
                        JsonElement root = doc.RootElement;
                        if (TryGet(root, "data", out JsonElement data))
                        {
                            string bal = GetString(data, "mobileBalance");
                            if (bal.Length == 0) bal = GetString(data, "generalCallBalance");
                            if (bal.Length > 0) result.Balance = bal;
                        }
                    }
                }
                catch { }
            }
            return result;
        }

        private static bool TryRemaining(JsonElement data, string field, double used, out double kb)
        {
            string raw = GetString(data, field);
            kb = 0;
            if (raw.Length == 0 && used == 0) return true;
            return BroadnetPackage.TryParseKb(raw, "G", out kb);
        }

        private static BroadnetPackage MakePackage(string name, double usedKb, double remainKb)
        {
            return new BroadnetPackage
            {
                Name = name,
                Used = G(usedKb),
                Remain = G(remainKb),
                Total = G(usedKb + remainKb),
                Unit = "G",
                UsedKb = usedKb,
                RemainKb = remainKb,
                TotalKb = usedKb + remainKb
            };
        }

        /// <summary>"138.85GB" / "0.00KB" → KB 数值。电信字段自带单位。</summary>
        internal static double UnitToKb(string raw)
        {
            return BroadnetPackage.TryParseKb(raw, "G", out double kb) ? kb : 0;
        }

        private static string G(double kb)
        {
            return (kb / 1048576.0).ToString("0.##", CultureInfo.InvariantCulture);
        }

        internal static BroadnetTraffic ParseDom(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            BroadnetTraffic result = new BroadnetTraffic();
            try
            {
                string json = raw;
                if (json.StartsWith("\"", StringComparison.Ordinal) && json.EndsWith("\"", StringComparison.Ordinal))
                    json = JsonSerializer.Deserialize<string>(json) ?? string.Empty;
                using (JsonDocument doc = JsonDocument.Parse(json))
                {
                    JsonElement root = doc.RootElement;
                    JsonElement value;
                    if (root.TryGetProperty("phone", out value)) result.Phone = value.GetString() ?? string.Empty;
                    if (root.TryGetProperty("balance", out value)) result.Balance = value.GetString() ?? string.Empty;
                    bool anyUsed = false;
                    JsonElement field;
                    if (root.TryGetProperty("packages", out value) && value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in value.EnumerateArray())
                        {
                            BroadnetPackage pkg = new BroadnetPackage();
                            if (item.TryGetProperty("name", out field)) pkg.Name = field.GetString() ?? string.Empty;
                            if (item.TryGetProperty("used", out field)) pkg.Used = field.GetString() ?? string.Empty;
                            if (item.TryGetProperty("remain", out field)) pkg.Remain = field.GetString() ?? string.Empty;
                            if (item.TryGetProperty("total", out field)) pkg.Total = field.GetString() ?? string.Empty;
                            if (item.TryGetProperty("unit", out field)) pkg.Unit = field.GetString() ?? string.Empty;
                            if (string.IsNullOrWhiteSpace(pkg.Unit)) pkg.Unit = "G";

                            if (BroadnetPackage.TryParseKb(pkg.Used, pkg.Unit, out double usedKb) && usedKb >= 0)
                            {
                                anyUsed = true;
                                pkg.UsedKb = usedKb;
                            }
                            pkg.RemainKb = BroadnetPackage.TryParseKb(pkg.Remain, pkg.Unit, out double remainKb) ? remainKb : double.NaN;
                            pkg.TotalKb = BroadnetPackage.TryParseKb(pkg.Total, pkg.Unit, out double totalKb) ? totalKb : 0;
                            result.MonthlyUsedKb += pkg.UsedKb;
                            result.Packages.Add(pkg);
                        }
                    }
                    result.MonthlyUsed = anyUsed ? BroadnetTraffic.FormatG(result.MonthlyUsedKb) : string.Empty;
                }
                return result;
            }
            catch { return null; }
        }

        private static bool TryGet(JsonElement el, string name, out JsonElement value)
        {
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out value)) return true;
            value = default(JsonElement);
            return false;
        }

        private static string GetString(JsonElement el, string name)
        {
            JsonElement value;
            if (!TryGet(el, name, out value)) return string.Empty;
            return value.ValueKind == JsonValueKind.String ? (value.GetString() ?? string.Empty) : value.ToString();
        }
    }
}
