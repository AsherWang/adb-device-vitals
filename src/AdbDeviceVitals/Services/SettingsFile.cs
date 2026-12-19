using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using AdbDeviceVitals.Models;

namespace AdbDeviceVitals.Services
{
    /// <summary>程序的用户配置，字段名与旧注册表值名保持一致，迁移时不需要做映射。</summary>
    public sealed class SettingsData
    {
        public const int CurrentSchema = 2;

        public SettingsData()
        {
            Schema = CurrentSchema;
            AdbDirectory = string.Empty;
            TargetDeviceSerial = string.Empty;
            DevicePriority = string.Empty;
            CarrierByDevice = string.Empty;
            ManagedDevices = string.Empty;
            SmsSenderFilter = string.Empty;
            // 读短信属于需要显式授权的能力：默认关闭，旧配置文件缺这个字段也按关闭处理。
            SmsSyncEnabled = false;
            // Windows 通知在部分系统上不可用，失败时会自动回退到托盘气泡。
            SmsToastEnabled = true;
        }

        public int Schema;
        public string AdbDirectory;
        public string TargetDeviceSerial;
        /// <summary>设备优先级，serial 列表按分号分隔，靠前的优先。高优先级设备上线时自动切过去。</summary>
        public string DevicePriority;
        public string CarrierByDevice;
        /// <summary>受管设备（兼容旧版管道串）：serial|slot|priority|carrier;... 每条一台，含卡槽与数字优先级。</summary>
        public string ManagedDevices;
        public bool RunAtStartup;
        public bool AutoEnableUsbTethering;
        public bool AutoStartPcHotspot;
        public bool AutoRecoverUsbTethering;
        public bool SmsSyncEnabled;
        public bool SmsToastEnabled;
        public string SmsSenderFilter;
        public DateTime? LastUpdateCheckUtc;

        public SettingsData Copy()
        {
            return new SettingsData
            {
                Schema = Schema,
                AdbDirectory = AdbDirectory,
                TargetDeviceSerial = TargetDeviceSerial,
                DevicePriority = DevicePriority ?? string.Empty,
                CarrierByDevice = CarrierByDevice ?? string.Empty,
                ManagedDevices = ManagedDevices ?? string.Empty,
                RunAtStartup = RunAtStartup,
                AutoEnableUsbTethering = AutoEnableUsbTethering,
                AutoStartPcHotspot = AutoStartPcHotspot,
                AutoRecoverUsbTethering = AutoRecoverUsbTethering,
                SmsSyncEnabled = SmsSyncEnabled,
                SmsToastEnabled = SmsToastEnabled,
                SmsSenderFilter = SmsSenderFilter,
                LastUpdateCheckUtc = LastUpdateCheckUtc
            };
        }
    }

    /// <summary>
    /// settings.json 的编解码（Schema 2）。
    /// 优先使用 System.Text.Json 读写标准 JSON（含结构化的 Devices 数组，同时同步输出旧字段以兼容回滚）；
    /// 用户手改破坏了 JSON 语法时，自动回退到容错正则提取，坏一项不至于丢掉整份配置。
    /// </summary>
    public static class SettingsFile
    {
        private static readonly JsonWriterOptions WriterOptions = new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static readonly JsonDocumentOptions DocumentOptions = new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        };

        private static readonly Regex StringPair = new Regex(
            @"""(?<key>[A-Za-z0-9_]+)""\s*:\s*""(?<value>(?:\\.|[^""\\])*)""",
            RegexOptions.Compiled);

        private static readonly Regex BoolPair = new Regex(
            @"""(?<key>[A-Za-z0-9_]+)""\s*:\s*(?<value>true|false)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex SchemaPair = new Regex(
            @"""schema""\s*:\s*(?<value>\d+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // 旧设备记录在阈值后追加了手机号和短信登录开关。只更新这些记录，保留其余配置原文。
        internal static string RemoveLegacyLoginFields(string json)
        {
            return StringPair.Replace(json, match =>
            {
                if (!string.Equals(match.Groups["key"].Value, "ManagedDevices", StringComparison.OrdinalIgnoreCase))
                    return match.Value;
                Group value = match.Groups["value"];
                string[] records = Unescape(value.Value).Split(';');
                bool changed = false;
                for (int i = 0; i < records.Length; i++)
                {
                    string[] fields = records[i].Split('|');
                    if (fields.Length != 8 && fields.Length != 9) continue;
                    records[i] = string.Join("|", fields, 0, 7);
                    changed = true;
                }
                return changed ? match.Value.Substring(0, value.Index - match.Index)
                    + Escape(string.Join(";", records)) + "\"" : match.Value;
            });
        }

        public static SettingsData Parse(string text)
        {
            SettingsData data = new SettingsData { Schema = 1 };
            if (string.IsNullOrEmpty(text)) return data;

            bool parsedJson = false;
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(text, DocumentOptions))
                {
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        ParseJsonObject(doc.RootElement, data);
                        parsedJson = true;
                    }
                }
            }
            catch (JsonException)
            {
                // 文件被手改写坏半截时，回退到容错正则提取，保住其余合法字段。
            }

            if (!parsedJson)
                ParseTolerant(text, data);

            // 旧配置没有 ManagedDevices 也没有 Devices：用优先级/预设设备/运营商映射还原一次，避免用户重配。
            if (string.IsNullOrWhiteSpace(data.ManagedDevices))
            {
                IList<ManagedDevice> migrated = ManagedDeviceStore.Migrate(
                    data.DevicePriority, data.TargetDeviceSerial, data.CarrierByDevice);
                if (migrated.Count > 0) data.ManagedDevices = ManagedDeviceStore.Serialize(migrated);
            }

            return data;
        }

        private static void ParseJsonObject(JsonElement root, SettingsData data)
        {
            IList<ManagedDevice> structuredDevices = null;
            bool hasStructuredDevices = false;

            foreach (JsonProperty prop in root.EnumerateObject())
            {
                string key = prop.Name;
                JsonElement val = prop.Value;

                if (string.Equals(key, "schema", StringComparison.OrdinalIgnoreCase))
                {
                    if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int schemaValue) && schemaValue > 0)
                        data.Schema = schemaValue;
                }
                else if (val.ValueKind == JsonValueKind.True || val.ValueKind == JsonValueKind.False)
                {
                    ApplyBoolean(data, key, val.GetBoolean());
                }
                else if (val.ValueKind == JsonValueKind.String)
                {
                    ApplyString(data, key, val.GetString());
                }
                else if (string.Equals(key, "Devices", StringComparison.OrdinalIgnoreCase) && val.ValueKind == JsonValueKind.Array)
                {
                    hasStructuredDevices = true;
                    structuredDevices = ParseDevicesArray(val);
                }
            }

            // 结构化 Devices 数组优先于旧 ManagedDevices 管道串（方便用户在 settings.json 直接编辑）。
            if (hasStructuredDevices && structuredDevices != null &&
                (structuredDevices.Count > 0 || string.IsNullOrWhiteSpace(data.ManagedDevices)))
            {
                data.ManagedDevices = ManagedDeviceStore.Serialize(structuredDevices);
                Normalize(data);
            }
        }

        private static IList<ManagedDevice> ParseDevicesArray(JsonElement array)
        {
            List<ManagedDevice> list = new List<ManagedDevice>();
            int fallbackPriority = 1;

            foreach (JsonElement item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string serial = string.Empty;
                int slot = ManagedDevice.AutoSlot;
                int priority = fallbackPriority;
                TrafficCarrier carrier = TrafficCarrier.None;
                bool meteredOnUsb = true;
                bool autoScreenOff = false;
                double threshold = ManagedDevice.DefaultRemainingThresholdG;

                foreach (JsonProperty prop in item.EnumerateObject())
                {
                    string name = prop.Name;
                    JsonElement v = prop.Value;
                    if (string.Equals(name, "Serial", StringComparison.OrdinalIgnoreCase) && v.ValueKind == JsonValueKind.String)
                        serial = (v.GetString() ?? string.Empty).Trim();
                    else if (string.Equals(name, "Slot", StringComparison.OrdinalIgnoreCase) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int s))
                        slot = s;
                    else if (string.Equals(name, "Priority", StringComparison.OrdinalIgnoreCase) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int p))
                        priority = p;
                    else if (string.Equals(name, "Carrier", StringComparison.OrdinalIgnoreCase))
                        carrier = ParseCarrier(v);
                    else if (string.Equals(name, "MeteredOnUsb", StringComparison.OrdinalIgnoreCase) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False))
                        meteredOnUsb = v.GetBoolean();
                    else if (string.Equals(name, "AutoScreenOff", StringComparison.OrdinalIgnoreCase) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False))
                        autoScreenOff = v.GetBoolean();
                    else if (string.Equals(name, "RemainingThresholdG", StringComparison.OrdinalIgnoreCase) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double t))
                        threshold = t;
                }

                if (!DeviceSelection.IsValidSerial(serial)) continue;
                bool duplicate = false;
                foreach (ManagedDevice existing in list)
                    if (string.Equals(existing.Serial, serial, StringComparison.OrdinalIgnoreCase)) { duplicate = true; break; }
                if (duplicate) continue;

                list.Add(new ManagedDevice(serial, slot, priority, carrier, meteredOnUsb, autoScreenOff, threshold));
                fallbackPriority = Math.Max(fallbackPriority + 1, priority + 1);
            }
            return list;
        }

        private static TrafficCarrier ParseCarrier(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                string text = (value.GetString() ?? string.Empty).Trim();
                if (Enum.TryParse(text, true, out TrafficCarrier parsed) && Enum.IsDefined(typeof(TrafficCarrier), parsed))
                    return parsed;
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num)
                    && Enum.IsDefined(typeof(TrafficCarrier), num))
                    return (TrafficCarrier)num;
            }
            else if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int code)
                && Enum.IsDefined(typeof(TrafficCarrier), code))
            {
                return (TrafficCarrier)code;
            }
            return TrafficCarrier.None;
        }

        private static void ParseTolerant(string text, SettingsData data)
        {
            Match schema = SchemaPair.Match(text);
            if (schema.Success && int.TryParse(schema.Groups["value"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int schemaValue))
                data.Schema = schemaValue > 0 ? schemaValue : 1;

            foreach (Match match in BoolPair.Matches(text))
                ApplyBoolean(data, match.Groups["key"].Value,
                    string.Equals(match.Groups["value"].Value, "true", StringComparison.OrdinalIgnoreCase));

            foreach (Match match in StringPair.Matches(text))
                ApplyString(data, match.Groups["key"].Value, Unescape(match.Groups["value"].Value));
        }

        /// <summary>ManagedDevices 是兼容真值：由它刷新三个旧字段，保证自动切换/运营商读取跟设置页一致。</summary>
        public static void Normalize(SettingsData data)
        {
            if (data == null || string.IsNullOrWhiteSpace(data.ManagedDevices)) return;
            IList<ManagedDevice> managed = ManagedDeviceStore.Parse(data.ManagedDevices);
            IList<string> serials = ManagedDeviceStore.PrioritySerials(managed);
            data.DevicePriority = string.Join(";", new List<string>(serials).ToArray());
            data.TargetDeviceSerial = serials.Count > 0 ? serials[0] : string.Empty;
            Dictionary<string, TrafficCarrier> carriers = new Dictionary<string, TrafficCarrier>(StringComparer.OrdinalIgnoreCase);
            foreach (ManagedDevice device in managed)
                carriers[device.Serial] = device.Carrier;
            data.CarrierByDevice = CarrierMapping.Serialize(carriers);
        }

        public static string Serialize(SettingsData value)
        {
            SettingsData data = value ?? new SettingsData();
            Normalize(data);
            IList<ManagedDevice> devices = ManagedDeviceStore.Parse(data.ManagedDevices);

            using (MemoryStream stream = new MemoryStream())
            using (Utf8JsonWriter writer = new Utf8JsonWriter(stream, WriterOptions))
            {
                writer.WriteStartObject();
                writer.WriteNumber("schema", data.Schema > 0 ? data.Schema : SettingsData.CurrentSchema);
                writer.WriteString("AdbDirectory", data.AdbDirectory ?? string.Empty);
                writer.WriteString("TargetDeviceSerial", data.TargetDeviceSerial ?? string.Empty);
                writer.WriteString("DevicePriority", data.DevicePriority ?? string.Empty);
                writer.WriteString("CarrierByDevice", data.CarrierByDevice ?? string.Empty);
                writer.WriteString("ManagedDevices", data.ManagedDevices ?? string.Empty);

                writer.WritePropertyName("Devices");
                writer.WriteStartArray();
                foreach (ManagedDevice device in devices)
                {
                    writer.WriteStartObject();
                    writer.WriteString("Serial", device.Serial);
                    writer.WriteNumber("Slot", device.Slot);
                    writer.WriteNumber("Priority", device.Priority);
                    writer.WriteString("Carrier", device.Carrier.ToString());
                    writer.WriteBoolean("MeteredOnUsb", device.MeteredOnUsb);
                    writer.WriteBoolean("AutoScreenOff", device.AutoScreenOff);
                    writer.WriteNumber("RemainingThresholdG", device.RemainingThresholdG);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                writer.WriteBoolean("RunAtStartup", data.RunAtStartup);
                writer.WriteBoolean("AutoEnableUsbTethering", data.AutoEnableUsbTethering);
                writer.WriteBoolean("AutoStartPcHotspot", data.AutoStartPcHotspot);
                writer.WriteBoolean("AutoRecoverUsbTethering", data.AutoRecoverUsbTethering);
                writer.WriteBoolean("SmsSyncEnabled", data.SmsSyncEnabled);
                writer.WriteBoolean("SmsToastEnabled", data.SmsToastEnabled);
                writer.WriteString("SmsSenderFilter", data.SmsSenderFilter ?? string.Empty);
                if (data.LastUpdateCheckUtc.HasValue)
                    writer.WriteString("LastUpdateCheckUtc", data.LastUpdateCheckUtc.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
                else
                    writer.WriteNull("LastUpdateCheckUtc");
                writer.WriteEndObject();
                writer.Flush();

                return Encoding.UTF8.GetString(stream.ToArray()) + Environment.NewLine;
            }
        }

        private static void ApplyBoolean(SettingsData data, string key, bool value)
        {
            if (string.Equals(key, "RunAtStartup", StringComparison.OrdinalIgnoreCase)) data.RunAtStartup = value;
            else if (string.Equals(key, "AutoEnableUsbTethering", StringComparison.OrdinalIgnoreCase)) data.AutoEnableUsbTethering = value;
            else if (string.Equals(key, "AutoStartPcHotspot", StringComparison.OrdinalIgnoreCase)) data.AutoStartPcHotspot = value;
            else if (string.Equals(key, "AutoRecoverUsbTethering", StringComparison.OrdinalIgnoreCase)) data.AutoRecoverUsbTethering = value;
            else if (string.Equals(key, "SmsSyncEnabled", StringComparison.OrdinalIgnoreCase)) data.SmsSyncEnabled = value;
            else if (string.Equals(key, "SmsToastEnabled", StringComparison.OrdinalIgnoreCase)) data.SmsToastEnabled = value;
        }

        private static void ApplyString(SettingsData data, string key, string value)
        {
            if (string.Equals(key, "AdbDirectory", StringComparison.OrdinalIgnoreCase))
                data.AdbDirectory = (value ?? string.Empty).Trim();
            else if (string.Equals(key, "TargetDeviceSerial", StringComparison.OrdinalIgnoreCase))
                data.TargetDeviceSerial = (value ?? string.Empty).Trim();
            else if (string.Equals(key, "DevicePriority", StringComparison.OrdinalIgnoreCase))
                data.DevicePriority = (value ?? string.Empty).Trim();
            else if (string.Equals(key, "CarrierByDevice", StringComparison.OrdinalIgnoreCase))
                data.CarrierByDevice = (value ?? string.Empty).Trim();
            else if (string.Equals(key, "ManagedDevices", StringComparison.OrdinalIgnoreCase))
                data.ManagedDevices = (value ?? string.Empty).Trim();
            else if (string.Equals(key, "SmsSenderFilter", StringComparison.OrdinalIgnoreCase))
                data.SmsSenderFilter = (value ?? string.Empty).Trim();
            else if (string.Equals(key, "LastUpdateCheckUtc", StringComparison.OrdinalIgnoreCase))
            {
                if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed))
                    data.LastUpdateCheckUtc = parsed.ToUniversalTime();
            }
        }

        private static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            StringBuilder text = new StringBuilder(value.Length);
            foreach (char character in value)
            {
                switch (character)
                {
                    case '"': text.Append("\\\""); break;
                    case '\\': text.Append("\\\\"); break;
                    case '\b': text.Append("\\b"); break;
                    case '\f': text.Append("\\f"); break;
                    case '\n': text.Append("\\n"); break;
                    case '\r': text.Append("\\r"); break;
                    case '\t': text.Append("\\t"); break;
                    default:
                        if (character < ' ')
                            text.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            text.Append(character);
                        break;
                }
            }
            return text.ToString();
        }

        private static string Unescape(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            StringBuilder text = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char character = value[i];
                if (character != '\\' || i + 1 >= value.Length)
                {
                    text.Append(character);
                    continue;
                }

                char next = value[++i];
                switch (next)
                {
                    case '"': text.Append('"'); break;
                    case '\\': text.Append('\\'); break;
                    case '/': text.Append('/'); break;
                    case 'b': text.Append('\b'); break;
                    case 'f': text.Append('\f'); break;
                    case 'n': text.Append('\n'); break;
                    case 'r': text.Append('\r'); break;
                    case 't': text.Append('\t'); break;
                    case 'u':
                        if (i + 4 < value.Length
                            && int.TryParse(value.Substring(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
                        {
                            text.Append((char)code);
                            i += 4;
                        }
                        else
                        {
                            text.Append('u');
                        }
                        break;
                    default: text.Append(next); break;
                }
            }
            return text.ToString();
        }
    }
}
