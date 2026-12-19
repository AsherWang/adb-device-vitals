using System;
using System.Globalization;
using AdbDeviceVitals.Models;

namespace AdbDeviceVitals.Services
{
    /// <summary>
    /// 格式化系统托盘图标的悬停提示文本（纯字符串逻辑，无 WinForms 依赖）。
    /// WinForms NotifyIcon.Text 在 .NET Framework 限制 63 字符、现代 Windows 支持 127 字符，
    /// 因此提供可配置的 maxLength 并在调用侧兜底回退。
    /// </summary>
    internal static class TrayTooltipFormatter
    {
        internal static string Format(DeviceSnapshot snapshot, string remainSummary, string statusText, int maxLength = 126)
        {
            if (maxLength < 8) maxLength = 8;

            string text;
            if (snapshot == null || !snapshot.Connected)
            {
                string reason = string.IsNullOrWhiteSpace(statusText) ? "设备未连接" : statusText.Trim();
                text = "ADB Device Vitals\n" + reason;
            }
            else
            {
                string device = string.IsNullOrWhiteSpace(snapshot.DeviceModel)
                    ? DeviceSelection.ShortSerial(snapshot.DeviceSerial)
                    : snapshot.DeviceModel.Trim();
                if (string.IsNullOrWhiteSpace(device)) device = "Android 设备";
                string net = string.IsNullOrWhiteSpace(snapshot.NetworkType) ? "在线" : snapshot.NetworkType.Trim();
                string battery = snapshot.BatteryLevel.HasValue
                    ? snapshot.BatteryLevel.Value.ToString(CultureInfo.InvariantCulture) + "%"
                    : "—";
                string temp = snapshot.BatteryTemperatureC.HasValue
                    ? snapshot.BatteryTemperatureC.Value.ToString("0.0", CultureInfo.InvariantCulture) + "°C"
                    : "—";
                string line2 = battery + " · " + temp;
                if (!string.IsNullOrWhiteSpace(remainSummary) && remainSummary.EndsWith(" G", StringComparison.Ordinal))
                    line2 += " · 余 " + remainSummary.Trim();
                string line3 = "↓ " + FormatCompactSpeed(snapshot.DownloadMbps) + "  ↑ " + FormatCompactSpeed(snapshot.UploadMbps);
                text = device + " · " + net + "\n" + line2 + "\n" + line3;
            }

            if (text.Length > maxLength)
                return text.Substring(0, maxLength - 1) + "…";
            return text;
        }

        private static string FormatCompactSpeed(double mbps)
        {
            double bytesPerSecond = Math.Max(0, mbps) * 1000000.0 / 8.0;
            if (bytesPerSecond >= 1024.0 * 1024.0)
                return (bytesPerSecond / (1024.0 * 1024.0)).ToString("0.00", CultureInfo.InvariantCulture) + " MB/s";
            return (bytesPerSecond / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB/s";
        }
    }
}
