using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.Networking.Connectivity;

namespace AdbDeviceVitals.Services
{
    internal enum UsbInternetState { Unknown, Internet, GatewayUnavailable, NoInternet }

    internal static class UsbInternetProbe
    {
        internal static async Task<string> PhoneNetworkAsync(AdbClient adb, string serial)
        {
            var result = await adb.RunShellAsync(serial,
                "dumpsys connectivity | grep -E 'Active default network:|NetworkAgentInfo.*network\\{[0-9]+\\}'", 5000);
            if (!result.Success) return "手机默认网络状态未知";
            var active = Regex.Match(result.Output, @"Active default network:\s*(\d+)");
            if (!active.Success) return "未识别到手机默认网络";
            string key = "network{" + active.Groups[1].Value + "}";
            var line = result.Output.Split('\n').FirstOrDefault(s => s.Contains("NetworkAgentInfo") && s.Contains(key));
            if (line == null) return "手机默认网络状态未知";
            string transport = line.Contains("Transports: CELLULAR") ? "手机移动数据" : "手机默认网络";
            return transport + (Regex.IsMatch(line, @"\bVALIDATED\b") ? "已通过 Android 联网验证" : "未显示 Android 联网验证");
        }

        internal static async Task<UsbInternetState> CheckAsync(string serial, CancellationToken token)
        {
            // 网卡枚举、PnP 查询和 ARP 都可能阻塞，调用方在工作线程运行本方法。
            var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
                n.NetworkInterfaceType == NetworkInterfaceType.Ethernet && n.OperationalStatus == OperationalStatus.Up &&
                Guid.TryParse(n.Id, out Guid id) && string.Equals(UsbTetherAdapter.FindPhoneSerial(id), serial, StringComparison.OrdinalIgnoreCase));
            if (nic == null) return UsbInternetState.GatewayUnavailable;
            var props = nic.GetIPProperties();
            bool hasRoute = false;
            bool arpFailed = false;
            bool hasV6 = false;
            foreach (var family in new[] { AddressFamily.InterNetwork, AddressFamily.InterNetworkV6 })
            {
                bool v4 = family == AddressFamily.InterNetwork;
                var source = props.UnicastAddresses.Select(a => a.Address).FirstOrDefault(a =>
                    a.AddressFamily == family && (v4 || !a.IsIPv6LinkLocal));
                var gateway = props.GatewayAddresses.Select(g => g.Address).FirstOrDefault(a => a.AddressFamily == family);
                if (source == null || gateway == null) continue;
                hasRoute = true;
                int index = v4 ? props.GetIPv4Properties().Index : props.GetIPv6Properties().Index;
                if (await HttpProbeAsync(source, index, token).ConfigureAwait(false)) return UsbInternetState.Internet;
                if (v4)
                {
                    uint length = 8;
                    arpFailed = SendARP(BitConverter.ToUInt32(gateway.GetAddressBytes()), BitConverter.ToUInt32(source.GetAddressBytes()),
                        new byte[8], ref length) != 0;
                }
                else hasV6 = true;
            }
            token.ThrowIfCancellationRequested();
            if (!hasRoute) return UsbInternetState.GatewayUnavailable;
            bool windowsOnline = HasInternetProfile(Guid.Parse(nic.Id));
            if (arpFailed && (!hasV6 || !windowsOnline)) return UsbInternetState.GatewayUnavailable;
            // Windows 仍判定这张网卡有公网时，单个探测站故障不足以触发重置/切换。
            return windowsOnline ? UsbInternetState.Unknown : UsbInternetState.NoInternet;
        }

        private static bool HasInternetProfile(Guid adapter) =>
            NetworkInformation.GetConnectionProfiles().Any(p => p.NetworkAdapter?.NetworkAdapterId == adapter &&
                p.GetNetworkConnectivityLevel() == NetworkConnectivityLevel.InternetAccess);

        private static async Task<bool> HttpProbeAsync(IPAddress source, int index, CancellationToken token)
        {
            bool v4 = source.AddressFamily == AddressFamily.InterNetwork;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
            handler.ConnectCallback = async (context, ct) =>
            {
                var socket = new Socket(source.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    // IP_UNICAST_IF uses network byte order for IPv4, host byte order for IPv6.
                    socket.SetSocketOption(v4 ? SocketOptionLevel.IP : SocketOptionLevel.IPv6,
                        (SocketOptionName)31, v4 ? IPAddress.HostToNetworkOrder(index) : index);
                    socket.Bind(new IPEndPoint(source, 0));
                    var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, source.AddressFamily, ct);
                    await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            };
            using var client = new HttpClient(handler) { MaxResponseContentBufferSize = 1024 };
            string uri = v4 ? "http://www.msftconnecttest.com/connecttest.txt" : "http://ipv6.msftconnecttest.com/connecttest.txt";
            try
            {
                using var response = await client.GetAsync(uri, timeout.Token).ConfigureAwait(false);
                return response.StatusCode == HttpStatusCode.OK &&
                    await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false) == "Microsoft Connect Test";
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
            catch (HttpRequestException) { return false; }
        }

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int SendARP(uint destIp, uint srcIp, [Out] byte[] mac, ref uint length);
    }
}
