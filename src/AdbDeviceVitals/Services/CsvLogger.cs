using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using AdbDeviceVitals.Models;

namespace AdbDeviceVitals.Services
{
    public sealed class CsvLogger
    {
        private const string LegacyHeader = "timestamp,battery_percent,temperature_c,voltage_v,power_source,network,rsrp_dbm,rsrq_db,sinr_db,download_mbps,upload_mbps,hotspot_clients,thermal_status";
        private const string Header = LegacyHeader + ",device_serial,usb_tether_clients";
        // 采集每 2.5 秒写一次，和 tether.log 一样可能被外部程序瞬时独占；日志失败不能影响采集。
        private static readonly object Gate = new object();
        private const int Attempts = 4;

        private string _cachedFilePath = string.Empty;
        private bool _cachedHasExtendedColumns;

        public string LogDirectory { get; private set; }

        public CsvLogger()
            : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AdbDeviceVitals", "logs")) { }

        /// <summary>测试可注入临时目录。</summary>
        public CsvLogger(string directory)
        {
            LogDirectory = directory;
        }

        public void Append(DeviceSnapshot value)
        {
            if (value == null || !value.Connected || string.IsNullOrEmpty(LogDirectory)) return;
            string file = Path.Combine(LogDirectory,
                value.Timestamp.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".csv");

            lock (Gate)
            {
                for (int attempt = 0; attempt < Attempts; attempt++)
                {
                    try
                    {
                        Directory.CreateDirectory(LogDirectory);
                        bool writeHeader = !File.Exists(file);
                        bool extendedColumns;
                        if (writeHeader)
                        {
                            extendedColumns = true;
                        }
                        else if (string.Equals(_cachedFilePath, file, StringComparison.OrdinalIgnoreCase))
                        {
                            extendedColumns = _cachedHasExtendedColumns;
                        }
                        else
                        {
                            extendedColumns = FileHasDeviceSerialColumn(file);
                        }

                        string row = BuildRow(value, extendedColumns);
                        using (FileStream stream = new FileStream(file, FileMode.Append, FileAccess.Write,
                            FileShare.ReadWrite | FileShare.Delete))
                        using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false)))
                        {
                            if (writeHeader) writer.WriteLine(Header);
                            writer.WriteLine(row);
                        }
                        _cachedFilePath = file;
                        _cachedHasExtendedColumns = extendedColumns;
                        return;
                    }
                    catch (IOException)
                    {
                        if (attempt == Attempts - 1) return;
                    }
                    catch (Exception)
                    {
                        return;
                    }
                    Thread.Sleep(10 * (attempt + 1));
                }
            }
        }

        private static bool FileHasDeviceSerialColumn(string file)
        {
            using (FileStream stream = new FileStream(file, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
            {
                string firstLine = reader.ReadLine() ?? string.Empty;
                return firstLine.IndexOf("device_serial", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }

        private static string BuildRow(DeviceSnapshot value, bool extended)
        {
            string baseRow = string.Join(",", new string[]
            {
                value.Timestamp.ToString("o", CultureInfo.InvariantCulture),
                Number(value.BatteryLevel), Number(value.BatteryTemperatureC), Number(value.BatteryVoltageV),
                Csv(value.PowerSource), Csv(value.NetworkType), Number(value.RsrpDbm), Number(value.RsrqDb), Number(value.SinrDb),
                value.DownloadMbps.ToString("0.###", CultureInfo.InvariantCulture),
                value.UploadMbps.ToString("0.###", CultureInfo.InvariantCulture),
                value.ConnectedClients.ToString(CultureInfo.InvariantCulture), Number(value.ThermalStatus)
            });
            if (!extended) return baseRow;
            return baseRow + "," + Csv(value.DeviceSerial) + "," + value.UsbTetheringClients.ToString(CultureInfo.InvariantCulture);
        }

        private static string Number(object value)
        {
            if (value == null) return string.Empty;
            IFormattable formattable = value as IFormattable;
            return formattable != null ? formattable.ToString(null, CultureInfo.InvariantCulture) : value.ToString();
        }

        private static string Csv(string value)
        {
            value = value ?? string.Empty;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }
}

