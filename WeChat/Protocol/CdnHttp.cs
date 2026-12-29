using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WeChat.Core;

namespace WeChat.Protocol
{
    internal sealed class CdnHttp : ICdnTransport
    {
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler
            { UseCookies = false, AllowAutoRedirect = false });

        public async Task<byte[]> Post(string ip, string path, int sequence, byte[] body, CancellationToken token)
        {
            if (!CdnTicket.PublicAddress(ip) || (path != "/download" && path != "/uploadv3" && path != "/downloadstorage" && !CdnChannel.LargePath(path, sequence)) ||
                sequence < 1 || body.Length > CdnFields.Max) throw new ArgumentException("CDN 请求参数错误");
            // The upstream chat CDN uses a binary HTTP carrier on TCP 443. Object
            // data is encrypted separately. Don't follow redirects or forward cookies.
            using (var request = new HttpRequestMessage(HttpMethod.Post, new Uri("http://" + ip + ":443" + path)))
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                request.Headers.TryAddWithoutValidation("Accept", "*/*");
                request.Headers.TryAddWithoutValidation("User-Agent", "MicroMessenger Client");
                request.Headers.TryAddWithoutValidation("C-Seq", sequence.ToString(CultureInfo.InvariantCulture));
                request.Headers.ExpectContinue = false;
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                try
                {
                    using (var reply = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token))
                    {
                        if (!reply.IsSuccessStatusCode) throw new IOException("CDN HTTP " + (int)reply.StatusCode);
                        Proto.Require(reply.Content.Headers.ContentLength <= CdnFields.Max || !reply.Content.Headers.ContentLength.HasValue,
                            "CDN 回复过大");
                        using (var stream = await reply.Content.ReadAsStreamAsync())
                        using (var output = new MemoryStream())
                        {
                            var buf = new byte[8192];
                            int n;
                            while ((n = await stream.ReadAsync(buf, 0, buf.Length, timeout.Token)) > 0)
                            {
                                Proto.Require(output.Length + n <= CdnFields.Max, "CDN 回复过大");
                                output.Write(buf, 0, n);
                            }
                            return output.ToArray();
                        }
                    }
                }
                catch (HttpRequestException e) { throw new IOException("媒体连接失败", e); }
                catch (OperationCanceledException e) when (!token.IsCancellationRequested)
                { throw new IOException("媒体连接超时", e); }
            }
        }
    }
}
