using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace AdbDeviceVitals.Services
{
    /// <summary>
    /// 诊断日志。底层统一走 RotatingFileLog（进程级互斥 + FileShare.ReadWrite + 1 MB 定长滚动），
    /// 日志写失败只丢这一行，绝不阻断业务。
    /// </summary>
    public sealed class TetherLog
    {
        private readonly string _path;

        public TetherLog() : this(DefaultPath()) { }

        /// <summary>测试可注入临时路径，避免碰用户真实的日志目录。</summary>
        public TetherLog(string path)
        {
            _path = path;
        }

        public string FilePath { get { return _path ?? string.Empty; } }

        public void Write(string message)
        {
            if (string.IsNullOrEmpty(_path)) return;
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                + " " + (message ?? string.Empty);
            RotatingFileLog.AppendLine(_path, line);
        }

        private static string DefaultPath()
        {
            try
            {
                string directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AdbDeviceVitals", "logs");
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, "tether.log");
                RotatingFileLog.TrimIfOversized(path);
                return path;
            }
            catch
            {
                return null;
            }
        }

        public void Command(string command, CommandResult result, long elapsedMs)
        {
            int exit = result == null ? -1 : result.ExitCode;
            string output = result == null ? string.Empty : result.Output;
            string error = result == null ? string.Empty : result.Error;
            Write("cmd " + command + " exit=" + exit.ToString(CultureInfo.InvariantCulture)
                + " ms=" + elapsedMs.ToString(CultureInfo.InvariantCulture)
                + " stdout=" + (output ?? string.Empty).Length.ToString(CultureInfo.InvariantCulture)
                + " stderr=" + (error ?? string.Empty).Length.ToString(CultureInfo.InvariantCulture));
            WriteBlock("stdout", output);
            WriteBlock("stderr", error);
        }

        private void WriteBlock(string name, string text)
        {
            string interesting = Interesting(text);
            if (interesting.Length == 0) return;
            Write(name + ": " + interesting.Replace("\r", " ").Replace("\n", " | "));
        }

        private static string Interesting(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            string normalized = text.Replace("\r", string.Empty).Trim();
            if (normalized.Length <= 160 && normalized.IndexOf('\n') < 0) return normalized;

            StringBuilder builder = new StringBuilder();
            string[] lines = normalized.Split('\n');
            int kept = 0;
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (!KeepLine(line)) continue;
                if (builder.Length > 0) builder.Append('\n');
                builder.Append(line);
                kept++;
                if (kept >= 6) break;
            }
            if (builder.Length > 0) return builder.ToString();

            Match state = Regex.Match(
                normalized,
                @"(?:rndis|ncm|usb)\d+\s+-\s+\S*State\s+-\s+lastError\s*=\s*\d+",
                RegexOptions.IgnoreCase);
            if (state.Success) return state.Value;
            Match wanted = Regex.Match(normalized, @"Upstream wanted:\s*\w+", RegexOptions.IgnoreCase);
            if (wanted.Success) return wanted.Value;
            if (normalized.IndexOf("setCurrentFunctions", StringComparison.OrdinalIgnoreCase) >= 0) return "setCurrentFunctions";
            return string.Empty;
        }

        private static bool KeepLine(string line)
        {
            if (string.IsNullOrEmpty(line) || line.Length > 180) return false;
            if (line.IndexOf("setCurrentFunctions", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (line.IndexOf("Upstream wanted:", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return Regex.IsMatch(line, @"^(?:rndis|ncm|usb)\d+\s+-\s+\S*State\b", RegexOptions.IgnoreCase);
        }
    }
}
