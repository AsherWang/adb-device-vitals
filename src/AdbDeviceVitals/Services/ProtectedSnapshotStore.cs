using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AdbDeviceVitals.Services
{
    /// <summary>
    /// 使用 Windows DPAPI（当前登录用户作用域）透明加密存储运营商会话与 Cookie 快照。
    /// 直接通过 P/Invoke 调用 crypt32.dll，避免测试工程引入额外桌面程序集依赖。
    /// 读取到历史明文文件时原样返回，并立即原地重写为 DPAPI1 密文，无需用户重新登录。
    /// </summary>
    internal static class ProtectedSnapshotStore
    {
        internal const string Prefix = "DPAPI1:";
        private const uint CryptProtectUiForbidden = 0x1;
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        internal static void WriteText(string path, string plaintext)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(plaintext)) return;
            byte[] plainBytes = Utf8NoBom.GetBytes(plaintext);
            byte[] cipherBytes = Protect(plainBytes);
            string encoded = Prefix + Convert.ToBase64String(cipherBytes);

            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string temp = path + ".tmp";
            File.WriteAllText(temp, encoded, Utf8NoBom);
            File.Move(temp, path, true);
        }

        internal static string ReadText(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return string.Empty;
            string raw;
            try { raw = File.ReadAllText(path, Encoding.UTF8); }
            catch { return string.Empty; }
            if (string.IsNullOrEmpty(raw)) return string.Empty;

            if (raw.StartsWith(Prefix, StringComparison.Ordinal))
            {
                try
                {
                    string base64 = raw.Substring(Prefix.Length).Trim();
                    byte[] cipherBytes = Convert.FromBase64String(base64);
                    byte[] plainBytes = Unprotect(cipherBytes);
                    return plainBytes.Length == 0 ? string.Empty : Encoding.UTF8.GetString(plainBytes);
                }
                catch
                {
                    return string.Empty;
                }
            }

            // 兼容旧版明文 JSON 快照：读取成功后原地透明升级为 DPAPI 密文。
            try { WriteText(path, raw); } catch { }
            return raw;
        }

        private static byte[] Protect(byte[] plaintext)
        {
            GCHandle inputHandle = GCHandle.Alloc(plaintext, GCHandleType.Pinned);
            DataBlob input = new DataBlob
            {
                cbData = plaintext.Length,
                pbData = inputHandle.AddrOfPinnedObject()
            };
            DataBlob output = default;
            try
            {
                if (!CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output))
                    throw new InvalidOperationException("DPAPI CryptProtectData failed: " + Marshal.GetLastWin32Error());
                byte[] result = new byte[output.cbData];
                if (output.cbData > 0)
                    Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                inputHandle.Free();
                if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
            }
        }

        private static byte[] Unprotect(byte[] ciphertext)
        {
            GCHandle inputHandle = GCHandle.Alloc(ciphertext, GCHandleType.Pinned);
            DataBlob input = new DataBlob
            {
                cbData = ciphertext.Length,
                pbData = inputHandle.AddrOfPinnedObject()
            };
            DataBlob output = default;
            try
            {
                if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output))
                    throw new InvalidOperationException("DPAPI CryptUnprotectData failed: " + Marshal.GetLastWin32Error());
                byte[] result = new byte[output.cbData];
                if (output.cbData > 0)
                    Marshal.Copy(output.pbData, result, 0, output.cbData);
                return result;
            }
            finally
            {
                inputHandle.Free();
                if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DataBlob pDataIn,
            string szDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            uint dwFlags,
            out DataBlob pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DataBlob pDataIn,
            IntPtr ppszDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            uint dwFlags,
            out DataBlob pDataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);
    }
}
