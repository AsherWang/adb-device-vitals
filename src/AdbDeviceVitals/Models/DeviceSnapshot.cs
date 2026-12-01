using System;

namespace AdbDeviceVitals.Models
{
    public sealed class DeviceSnapshot
    {
        public DateTime Timestamp { get; set; }
        public bool Connected { get; set; }
        public string DeviceSerial { get; set; }
        public string DeviceModel { get; set; }
        public string Error { get; set; }

        /// <summary>当前连接状态是因为「需要用户指定设备」而不是设备真的掉线。</summary>
        public bool NeedsDeviceSelection { get; set; }

        /// <summary>设置里记录的序列号已不在当前设备列表中。</summary>
        public bool PreferredSerialMissing { get; set; }

        /// <summary>本轮因预设设备掉线而临时切到了备用机；只在切换当轮为真。</summary>
        public bool AutoSwitchedToFallback { get; set; }

        /// <summary>本轮预设设备重新上线，已从备用机切回。</summary>
        public bool SwitchedBackToPreferred { get; set; }

        /// <summary>切换来源序列号，空表示冷启动或无法追溯。</summary>
        public string SwitchFromSerial { get; set; }

        public int? BatteryLevel { get; set; }
        public double? BatteryTemperatureC { get; set; }
        public double? BatteryVoltageV { get; set; }
        public double? LearnedCapacityMah { get; set; }
        public string BatteryStatus { get; set; }
        public string BatteryHealth { get; set; }
        public bool UsbPowered { get; set; }
        public bool AcPowered { get; set; }
        public bool WirelessPowered { get; set; }
        public int? ThermalStatus { get; set; }

        public string OperatorName { get; set; }
        public string NetworkType { get; set; }
        public int? RsrpDbm { get; set; }
        public int? RsrqDb { get; set; }
        public int? SinrDb { get; set; }
        public int? SignalLevel { get; set; }

        /// <summary>当前活跃数据卡的 subId；信号读数应来自它对应的 phoneId。</summary>
        public int? ActiveDataSubId { get; set; }

        /// <summary>本次信号读数实际来自哪个 phoneId（双卡时避免误读另一张卡）。</summary>
        public int? SignalPhoneId { get; set; }

        public bool HotspotActive { get; set; }
        public int ConnectedClients { get; set; }
        public int? HotspotFrequencyMhz { get; set; }
        public string HotspotBand { get; set; }
        public bool UsbTetheringActive { get; set; }
        public int UsbTetheringClients { get; set; }
        public string UpstreamInterface { get; set; }

        public long? CellularRxBytes { get; set; }
        public long? CellularTxBytes { get; set; }
        public double DownloadMbps { get; set; }
        public double UploadMbps { get; set; }

        public DeviceSnapshot()
        {
            Timestamp = DateTime.Now;
            DeviceSerial = string.Empty;
            DeviceModel = string.Empty;
            Error = string.Empty;
            NeedsDeviceSelection = false;
            PreferredSerialMissing = false;
            SwitchFromSerial = string.Empty;
            BatteryStatus = "未知";
            BatteryHealth = "未知";
            OperatorName = string.Empty;
            NetworkType = string.Empty;
            HotspotBand = string.Empty;
            UpstreamInterface = string.Empty;
        }

        public bool BatteryHot => BatteryTemperatureC >= 45;
        public bool ThermallyLimited => ThermalStatus >= 3;

        internal int? SignalScore
        {
            get
            {
                if (!Connected || (!RsrpDbm.HasValue && !SinrDb.HasValue)) return null;
                return Math.Min(RsrpDbm.HasValue ? RsrpScore(RsrpDbm.Value) : 4,
                    SinrDb.HasValue ? SinrScore(SinrDb.Value) : 4);
            }
        }

        private static int RsrpScore(int dbm)
        {
            if (dbm >= -80) return 4;
            if (dbm >= -90) return 3;
            if (dbm >= -105) return 2;
            if (dbm >= -110) return 1;
            return 0;
        }

        private static int SinrScore(int db)
        {
            if (db >= 20) return 4;
            if (db >= 13) return 3;
            if (db >= 5) return 2;
            if (db >= 0) return 1;
            return 0;
        }

        public DeviceSnapshot Copy()
        {
            return (DeviceSnapshot)MemberwiseClone();
        }

        /// <summary>CSV 里使用的稳定取值，界面显示请用 MainForm 的中文映射。</summary>
        public string PowerSource
        {
            get
            {
                if (UsbPowered) return "USB";
                if (AcPowered) return "AC";
                if (WirelessPowered) return "Wireless";
                return "Battery";
            }
        }
    }
}

