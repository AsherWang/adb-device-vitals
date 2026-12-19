using System;
using System.IO;
using System.Text;
using System.Threading;

namespace AdbDeviceVitals.Services
{
    /// <summary>
    /// 进程级线程安全的定长滚动日志文件写入器。
    /// 超过 maxBytes 时只从文件尾部读取 keepBytes 并对齐到完整行首原地截断，
    /// 避免整文件读入内存（兼容数百 MB 的历史诊断日志）。
    /// 任何 I/O 异常均静默忽略，确保日志绝不阻断主业务流程。
    /// </summary>
    internal static class RotatingFileLog
    {
        public const int DefaultMaxBytes = 1024 * 1024;
        public const int DefaultKeepBytes = 512 * 1024;

        private static readonly object Gate = new object();
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private const int Attempts = 4;

        internal static void AppendLine(
            string path,
            string line,
            int maxBytes = DefaultMaxBytes,
            int keepBytes = DefaultKeepBytes)
        {
            WriteCore(path, line, maxBytes, keepBytes);
        }

        internal static void TrimIfOversized(
            string path,
            int maxBytes = DefaultMaxBytes,
            int keepBytes = DefaultKeepBytes)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            WriteCore(path, null, maxBytes, keepBytes);
        }

        private static void WriteCore(string path, string line, int maxBytes, int keepBytes)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (maxBytes <= 0) maxBytes = DefaultMaxBytes;
            if (keepBytes <= 0) keepBytes = Math.Min(DefaultKeepBytes, maxBytes);

            lock (Gate)
            {
                for (int attempt = 0; attempt < Attempts; attempt++)
                {
                    try
                    {
                        string directory = Path.GetDirectoryName(path);
                        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                        using (FileStream stream = new FileStream(
                            path,
                            FileMode.OpenOrCreate,
                            FileAccess.ReadWrite,
                            FileShare.ReadWrite | FileShare.Delete))
                        {
                            if (stream.Length > maxBytes)
                                TrimStream(stream, keepBytes);

                            if (line != null)
                            {
                                stream.Seek(0, SeekOrigin.End);
                                byte[] bytes = Utf8NoBom.GetBytes(line + Environment.NewLine);
                                stream.Write(bytes, 0, bytes.Length);
                            }
                        }
                        return;
                    }
                    catch (IOException)
                    {
                        // 杀软扫描、旧版本进程或用户正用记事本查看时可能瞬时独占，重试几次。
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

        private static void TrimStream(FileStream stream, int keepBytes)
        {
            int toRead = (int)Math.Min(stream.Length, Math.Max(1024, keepBytes));
            byte[] buffer = new byte[toRead];
            stream.Seek(-toRead, SeekOrigin.End);

            int totalRead = 0;
            while (totalRead < toRead)
            {
                int n = stream.Read(buffer, totalRead, toRead - totalRead);
                if (n <= 0) break;
                totalRead += n;
            }

            if (totalRead <= 0)
            {
                stream.SetLength(0);
                return;
            }

            // 从首个换行符之后开始保留，确保首行完整且不截断多字节 UTF-8 字符。
            int nl = Array.IndexOf(buffer, (byte)'\n', 0, totalRead);
            int offset = nl >= 0 && nl + 1 < totalRead ? nl + 1 : 0;
            int kept = totalRead - offset;

            stream.Seek(0, SeekOrigin.Begin);
            stream.Write(buffer, offset, kept);
            stream.SetLength(kept);
        }
    }
}
