using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media.Imaging;

namespace WeChat
{
    internal sealed class MediaPreview
    {
        private readonly HttpClient http;

        internal MediaPreview(HttpMessageHandler handler = null)
        {
            http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        }

        private readonly SemaphoreSlim downloads = new SemaphoreSlim(3);
        private readonly Dictionary<string, Task<BitmapImage>> cache = new Dictionary<string, Task<BitmapImage>>();
        private const int Limit = 1024 * 1024;

        internal void Clear() => cache.Clear();

        internal Task<BitmapImage> Avatar(string value, CancellationToken token)
        {
            Uri uri;
            if (string.IsNullOrEmpty(value) || value.Length > 2048 || !Uri.TryCreate(value, UriKind.Absolute, out uri) ||
                !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo) ||
                (uri.Scheme != "http" && uri.Scheme != "https") ||
                !(uri.Host.EndsWith(".qlogo.cn", StringComparison.OrdinalIgnoreCase) ||
                  uri.Host.EndsWith(".qpic.cn", StringComparison.OrdinalIgnoreCase) ||
                  uri.Host == "mmhead.c2c.wechat.com" || uri.Host == "mmhead.hk.wechat.com"))
                return Task.FromResult<BitmapImage>(null);
            Task<BitmapImage> result;
            if (cache.TryGetValue(value, out result))
            {
                // Share in-flight downloads and successful images only. A
                // cancelled view or a brief network failure should be retryable.
                if (!result.IsCompleted || result.Status == TaskStatus.RanToCompletion && result.Result != null)
                    return result;
            }
            if (cache.Count >= 128) cache.Clear();
            return cache[value] = Download(uri, token);
        }

        internal Task<byte[]> Emoji(Core.MessageCard card, CancellationToken token, int limit = Core.MessageCard.StickerLimit) =>
            Core.StickerData.Fetch(card, limit, token, LoadSticker);

        private Task<byte[]> LoadSticker(Uri uri, int limit, CancellationToken token) => FetchMedia(uri, limit, token, null);

        internal async Task<byte[]> Moment(Core.MomentSource source, bool small, CancellationToken token)
        {
            Core.Proto.Require(source != null, "这条动态没有可用的媒体信息");
            await downloads.WaitAsync(token);
            try
            {
                int limit = small ? 2 * Limit : source.Video ? Core.CdnChannel.Limit : 16 * Limit;
                return await FetchMedia(source.Address, limit, token, source);
            }
            finally { downloads.Release(); }
        }

        private static long HeaderNumber(HttpResponseMessage response, string name)
        {
            IEnumerable<string> values;
            if (!response.Headers.TryGetValues(name, out values)) return 0;
            long result;
            Core.Proto.Require(long.TryParse(values.Single(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out result), "媒体响应头格式不正确");
            return result;
        }

        private async Task<byte[]> FetchMedia(Uri uri, int limit, CancellationToken token, Core.MomentSource moment)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
            {
                // Preserve the scheme on the authenticated message's CDN address.
                // Do not guess a TLS endpoint or follow redirects to another host.
                request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
                request.Headers.TryAddWithoutValidation("Accept", "*/*");
                if (moment != null) request.Headers.TryAddWithoutValidation("User-Agent", "MicroMessenger Client");
                timeout.CancelAfter(TimeSpan.FromSeconds(moment?.Video == true ? 50 : 18));
                try
                {
                    using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token))
                    {
                        Core.Proto.Require(response.StatusCode == System.Net.HttpStatusCode.OK, "无法获取媒体 · HTTP " + (int)response.StatusCode);
                        foreach (var encoding in response.Content.Headers.ContentEncoding)
                            Core.Proto.Require(encoding.Equals("identity", StringComparison.OrdinalIgnoreCase), "不支持此媒体传输格式");
                        long? length = response.Content.Headers.ContentLength;
                        Core.Proto.Require(!length.HasValue || length <= limit, "媒体文件太大");
                        using (var source = await response.Content.ReadAsStreamAsync())
                        using (var output = new MemoryStream())
                        {
                            int count;
                            var buffer = new byte[16384];
                            while ((count = await source.ReadAsync(buffer, 0, buffer.Length, timeout.Token)) > 0)
                            {
                                Core.Proto.Require(output.Length + count <= limit, "媒体文件太大");
                                output.Write(buffer, 0, count);
                            }
                            Core.Proto.Require(!length.HasValue || length == output.Length, "媒体下载不完整");
                            byte[] data = output.ToArray();
                            if (moment != null)
                            {
                                bool whole = HeaderNumber(response, "x-Enc") != 0;
                                int prefix = !whole && moment.Video && HeaderNumber(response, "X-encflag") != 0 ?
                                    (int)Math.Min(data.Length, Math.Max(0, HeaderNumber(response, "X-enclen"))) : 0;
                                await Task.Run(() => moment.Decode(data, whole, prefix), token);
                            }
                            return data;
                        }
                    }
                }
                catch (HttpRequestException ex) { throw new IOException("媒体连接失败", ex); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                { throw new TimeoutException("媒体连接超时"); }
            }
        }

        private async Task<BitmapImage> Download(Uri uri, CancellationToken token)
        {
            try
            {
                await downloads.WaitAsync(token);
                try
                {
                    var url = new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri;
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(10));
                        using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token))
                        {
                            Protocol.TraceLog.Write("avatar http=" + (int)response.StatusCode);
                            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > Limit) return null;
                            using (var source = await response.Content.ReadAsStreamAsync())
                            using (var output = new MemoryStream())
                            {
                                var buffer = new byte[8192];
                                int n;
                                while ((n = await source.ReadAsync(buffer, 0, buffer.Length, timeout.Token)) > 0)
                                {
                                    if (output.Length + n > Limit) return null;
                                    output.Write(buffer, 0, n);
                                }
                                return await Decode(output.ToArray(), 96);
                            }
                        }
                    }
                }
                finally { downloads.Release(); }
            }
            catch (Exception) { return null; }
        }

        internal static async void Thumbnail(Image image, byte[] data)
        {
            try { image.Source = await PhotoTools.Preview(data, 380); }
            catch (Exception) { image.Source = null; }
        }

        private static async Task<BitmapImage> Decode(byte[] data, int edge)
        {
            if (data.Length < 12 || data.Length > Limit) return null;
            using (var stream = new InMemoryRandomAccessStream())
            {
                using (var writer = new DataWriter(stream))
                {
                    writer.WriteBytes(data);
                    await writer.StoreAsync();
                    writer.DetachStream();
                }
                stream.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(stream);
                if (decoder.PixelHeight > 4096 || decoder.PixelWidth > 4096 ||
                    decoder.PixelWidth * decoder.PixelHeight > 8000000 || decoder.FrameCount > 1) return null;
                stream.Seek(0);
                var bitmap = new BitmapImage();
                if (decoder.PixelWidth >= decoder.PixelHeight) bitmap.DecodePixelWidth = edge;
                else bitmap.DecodePixelHeight = edge;
                await bitmap.SetSourceAsync(stream);
                return bitmap;
            }
        }
    }
}
