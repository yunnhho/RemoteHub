using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RemoteHub.Setup.Core
{
    /// <summary>
    /// Can this PC open a TCP connection to the server (through the proxy if set)? The certificate is checked later by the Agent:
    /// TLS 1.2 is not dependable on the .NET 3.5 of a Windows 7 PC.
    /// </summary>
    public static class Reachability
    {
        private const int MaxStatusLine = 200;

        /// <summary>Null when reachable, else a Korean message: cause and what to do.</summary>
        public static string Check(SetupConfig config, int timeoutMs)
        {
            var server = config.ServerUri;
            var target = config.ProxyUri ?? server;
            var label = config.ProxyUri == null ? "서버" : "프록시";
            IPAddress[] addresses;
            try { addresses = Dns.GetHostAddresses(target.Host); }
            catch (SocketException) { addresses = new IPAddress[0]; }
            if (addresses.Length == 0) return label + " 주소(" + target.Host + ")를 찾을 수 없습니다. 네트워크 케이블, VPN 연결, DNS 설정을 확인하세요.";

            string error = null;
            foreach (var address in addresses)
            {
                error = TryConnect(address, target, server, config.ProxyUri != null, label, timeoutMs);
                if (error == null) return null;
            }
            return error;
        }

        private static string TryConnect(IPAddress address, Uri target, Uri server, bool viaProxy, string label, int timeoutMs)
        {
            var name = label + "(" + target.Host + ":" + target.Port + ")";
            using (var tcp = new TcpClient(address.AddressFamily))
            {
                try
                {
                    var pending = tcp.BeginConnect(address, target.Port, null, null);
                    if (!pending.AsyncWaitHandle.WaitOne(timeoutMs, false)) return name + "가 응답하지 않습니다. 인터넷 또는 VPN 연결과 방화벽을 확인하세요.";
                    tcp.EndConnect(pending);
                    return viaProxy ? Tunnel(tcp, server, timeoutMs) : null;
                }
                catch (SocketException)
                {
                    return name + "에 연결할 수 없습니다. 주소와 방화벽을 확인하거나 본사에 서버가 켜져 있는지 문의하세요.";
                }
                catch (IOException)
                {
                    return "프록시가 응답하지 않습니다. 프록시 주소를 확인하세요.";
                }
            }
        }

        private static string Tunnel(TcpClient tcp, Uri server, int timeoutMs)
        {
            tcp.ReceiveTimeout = tcp.SendTimeout = timeoutMs;
            var host = server.Host + ":" + server.Port;
            var request = Encoding.ASCII.GetBytes("CONNECT " + host + " HTTP/1.1\r\nHost: " + host + "\r\n\r\n");
            var stream = tcp.GetStream();
            stream.Write(request, 0, request.Length);
            var line = new StringBuilder();
            int b;
            while (line.Length < MaxStatusLine && (b = stream.ReadByte()) > 0 && b != '\n') line.Append((char)b);
            var parts = line.ToString().Split(' ');
            if (parts.Length >= 2 && parts[0].StartsWith("HTTP/", StringComparison.Ordinal) && parts[1] == "200") return null;
            return "프록시가 서버 연결을 거부했습니다. 네트워크 담당자에게 " + host + " 접속 허용을 요청하세요. (" + line.ToString().Trim() + ")";
        }
    }
}
