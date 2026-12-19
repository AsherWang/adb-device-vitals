using System;
using System.Globalization;
using System.Text.Json;

namespace AdbDeviceVitals.Services
{
    /// <summary>
    /// 中国广电 10099 接口响应与 DOM 提取结果的纯解析（无 WebView2 依赖，单测可直接编译覆盖）。
    /// </summary>
    internal static class BroadnetTrafficParser
    {
        /// <summary>
        /// 解析拦截到的业务接口 JSON。qryUserRes 的 userResList 每项：
        /// discntName 名称、highFee 总量(KB)、balance 剩余(KB)、addupValue 已用(KB)，
        /// 除以 1024*1024 得 G；qryBillInfo 的 balance 直接是「85.40」元。
        /// 任一关键字段结构不匹配就返回 null，让调用方回退 DOM。
        /// </summary>
        internal static BroadnetTraffic ParseApi(string resBody, string billBody)
        {
            if (string.IsNullOrWhiteSpace(resBody)) return null;
            BroadnetTraffic result = new BroadnetTraffic();
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(resBody))
                {
                    JsonElement root = doc.RootElement;
                    JsonElement list;
                    // 兼容两种常见包裹：data.intfResultBean.userResList 或 data.userResList。
                    if (!TryGetProperty(root, "data", out JsonElement data)) return null;
                    if (!TryGetProperty(data, "intfResultBean", out JsonElement bean)) bean = data;
                    if (!TryGetProperty(bean, "userResList", out list) || list.ValueKind != JsonValueKind.Array)
                        return null;
                    double totalUsedKb = 0;
                    foreach (JsonElement item in list.EnumerateArray())
                    {
                        JsonElement nameEl, highEl, balEl, addEl;
                        string name = TryGetProperty(item, "discntName", out nameEl)
                            ? (nameEl.GetString() ?? string.Empty) : string.Empty;
                        if (name.Length == 0) continue;
                        double high = TryGetProperty(item, "highFee", out highEl) ? Num(highEl) : 0;
                        if (!TryGetProperty(item, "balance", out balEl) ||
                            !double.TryParse(balEl.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double bal)
                            || !double.IsFinite(bal)) return null;
                        bal = Math.Max(0, bal);
                        if (high <= 0 && bal <= 0) continue;
                        // addupValue 是站点给出的「已用」（KB），实测恒等于 highFee-balance；
                        // 优先用它，缺失时退回差值，避免站点改口径后拿不到已用。
                        double used = TryGetProperty(item, "addupValue", out addEl) ? Num(addEl) : -1;
                        if (used < 0) used = high > bal ? high - bal : 0;
                        totalUsedKb += used;
                        result.Packages.Add(new BroadnetPackage
                        {
                            Name = name,
                            Total = NumberG(high),
                            Remain = NumberG(bal),
                            Used = NumberG(used),
                            Unit = "G",
                            TotalKb = high,
                            RemainKb = bal,
                            UsedKb = used
                        });
                    }
                    result.MonthlyUsed = BroadnetTraffic.FormatG(totalUsedKb);
                    result.MonthlyUsedKb = totalUsedKb;
                }
            }
            catch
            {
                return null;
            }
            if (result.Packages.Count == 0) return null;

            if (!string.IsNullOrWhiteSpace(billBody))
            {
                try
                {
                    using (JsonDocument doc = JsonDocument.Parse(billBody))
                    {
                        JsonElement root = doc.RootElement;
                        if (TryGetProperty(root, "data", out JsonElement data))
                        {
                            if (TryGetProperty(data, "balance", out JsonElement bal))
                                result.Balance = bal.ValueKind == JsonValueKind.String
                                    ? (bal.GetString() ?? string.Empty) : Num(bal).ToString("0.00", CultureInfo.InvariantCulture);
                            if (TryGetProperty(data, "contentList", out JsonElement list2) && list2.ValueKind == JsonValueKind.Array)
                            {
                                foreach (JsonElement item in list2.EnumerateArray())
                                {
                                    string label = TryGetProperty(item, "title", out JsonElement t) ? (t.GetString() ?? "") : "";
                                    if (label.IndexOf("消费", StringComparison.Ordinal) < 0) continue;
                                    if (!TryGetProperty(item, "list", out JsonElement inner)
                                        || inner.ValueKind != JsonValueKind.Array) continue;
                                    foreach (JsonElement sub in inner.EnumerateArray())
                                    {
                                        if (!TryGetProperty(sub, "value", out JsonElement v)) continue;
                                        result.MonthlySpend = v.ValueKind == JsonValueKind.String
                                            ? (v.GetString() ?? "") : Num(v).ToString("0.00", CultureInfo.InvariantCulture);
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
                catch
                {
                    // 话费解析失败不影响流量数据。
                }
            }
            return result;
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
                    if (root.TryGetProperty("spend", out value)) result.MonthlySpend = value.GetString() ?? string.Empty;
                    double totalUsedKb = 0;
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

                            double usedKb = 0;
                            if (BroadnetPackage.TryParseKb(pkg.Used, pkg.Unit, out double parsedUsed) && parsedUsed >= 0)
                            {
                                anyUsed = true;
                                usedKb = parsedUsed;
                                totalUsedKb += usedKb;
                            }
                            pkg.UsedKb = usedKb;
                            pkg.RemainKb = BroadnetPackage.TryParseKb(pkg.Remain, pkg.Unit, out double parsedRemain)
                                ? parsedRemain : double.NaN;
                            pkg.TotalKb = BroadnetPackage.TryParseKb(pkg.Total, pkg.Unit, out double parsedTotal)
                                ? parsedTotal : 0;
                            result.Packages.Add(pkg);
                        }
                    }
                    result.MonthlyUsed = anyUsed && totalUsedKb > 0
                        ? BroadnetTraffic.FormatG(totalUsedKb)
                        : (anyUsed ? "0 G" : string.Empty);
                    result.MonthlyUsedKb = totalUsedKb;
                }
                return result;
            }
            catch
            {
                return null;
            }
        }

        private static bool TryGetProperty(JsonElement el, string name, out JsonElement value)
        {
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out value)) return true;
            value = default(JsonElement);
            return false;
        }

        private static double Num(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Number)
            {
                double d;
                return el.TryGetDouble(out d) ? d : 0;
            }
            if (el.ValueKind == JsonValueKind.String)
            {
                double d;
                return double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : 0;
            }
            return 0;
        }

        private static string NumberG(double kb)
        {
            return (kb / 1048576.0).ToString("0.##", CultureInfo.InvariantCulture);
        }
    }
}
