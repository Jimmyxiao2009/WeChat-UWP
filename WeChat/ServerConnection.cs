using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Networking;
using Windows.Networking.Connectivity;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace WeChat
{
    // Raw byte stream for the upstream MMTLS endpoints. No auth payloads
    // should ever be sent directly over this stream without the protocol layer.
    internal sealed class ServerConnection : IDisposable
    {
        internal const string LongHost = "long.weixin.qq.com";
        internal const string ShortHost = "short.weixin.qq.com";
        private readonly StreamSocket socket = new StreamSocket();
        internal StreamSocket Socket => socket;
        internal string Route { get; private set; }

        internal static async Task<ServerConnection> ConnectAsync(string host, CancellationToken token)
        {
            if (string.IsNullOrEmpty(host) || host.Length > 253 ||
                !(host.EndsWith(".weixin.qq.com", StringComparison.Ordinal) ||
                  host.EndsWith(".wechat.com", StringComparison.Ordinal)) ||
                host.Split('.').Any(s => s.Length == 0 || s.Length > 63 || s[0] == '-' ||
                    s[s.Length - 1] == '-' || s.Any(c => !(c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '-'))))
                throw new ArgumentException("Unexpected endpoint");
            var server = new Uri("http://" + host + "/");
            var config = await NetworkInformation.GetProxyConfigurationAsync(server).AsTask(token);
            var proxy = config.ProxyUris.FirstOrDefault();
            var connection = new ServerConnection();
            try
            {
                if (proxy == null)
                {
                    if (!config.CanConnectDirectly) throw new IOException("No usable proxy route");
                    connection.Route = "direct";
                    await connection.socket.ConnectAsync(new HostName(host), "80").AsTask(token);
                }
                else
                {
                    if (proxy.Scheme != "http" || !string.IsNullOrEmpty(proxy.UserInfo))
                        throw new NotSupportedException("HTTP proxy required");
                    string port = proxy.Port.ToString(CultureInfo.InvariantCulture);
                    connection.Route = "proxy " + proxy.Host + ":" + port;
                    await connection.socket.ConnectAsync(new HostName(proxy.DnsSafeHost), port).AsTask(token);
                    string target = host + ":80";
                    await connection.WriteAsync("CONNECT " + target + " HTTP/1.1\r\nHost: " + target + "\r\n\r\n", token);
                    int status = await connection.ReadHeadersAsync(token);
                    if (status != 200) throw new IOException("Proxy CONNECT HTTP " + status);
                    connection.Route += " CONNECT 200";
                }
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        private async Task WriteAsync(string request, CancellationToken token)
        {
            using (var writer = new DataWriter(socket.OutputStream))
            {
                writer.WriteString(request);
                await writer.StoreAsync().AsTask(token);
                writer.DetachStream();
            }
        }

        private async Task<int> ReadHeadersAsync(CancellationToken token)
        {
            using (var reader = new DataReader(socket.InputStream))
            {
                reader.InputStreamOptions = InputStreamOptions.Partial;
                var header = new List<byte>();
                while (header.Count < 16384)
                {
                    uint count = await reader.LoadAsync(1024).AsTask(token);
                    if (count == 0) throw new EndOfStreamException("Incomplete HTTP response");
                    var chunk = new byte[count];
                    reader.ReadBytes(chunk);
                    header.AddRange(chunk);
                    int n = header.Count;
                    if (n < 4 || header[n-4] != 13 || header[n-3] != 10 || header[n-2] != 13 || header[n-1] != 10)
                        continue;
                    reader.DetachStream();
                    var line = Encoding.ASCII.GetString(header.ToArray()).Split('\r')[0].Split(' ');
                    int status;
                    if (line.Length < 2 || (line[0] != "HTTP/1.1" && line[0] != "HTTP/1.0") ||
                        line[1].Length != 3 || !int.TryParse(line[1], NumberStyles.None,
                            CultureInfo.InvariantCulture, out status) || status < 100 || status > 599)
                        throw new IOException("Unexpected HTTP response");
                    return status;
                }
                throw new IOException("HTTP header too large");
            }
        }

        internal static async Task<string> CheckAsync(string host)
        {
            var timer = Stopwatch.StartNew();
            string route = "";
            try
            {
                using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12)))
                using (var connection = await ConnectAsync(host, deadline.Token))
                {
                    route = connection.Route;
                    if (host == ShortHost)
                    {
                        await connection.WriteAsync("HEAD / HTTP/1.1\r\nHost: " + host +
                            "\r\nConnection: close\r\n\r\n", deadline.Token);
                        route += " HEAD / HTTP " + await connection.ReadHeadersAsync(deadline.Token);
                    }
                    return host + ":80 " + route + " (" + timer.ElapsedMilliseconds + " ms)";
                }
            }
            catch (Exception error)
            {
                return host + ":80 " + route + " ERROR " + error.GetType().Name +
                    " 0x" + error.HResult.ToString("X8") + " " + error.Message;
            }
        }

        public void Dispose() => socket.Dispose();
    }
}
