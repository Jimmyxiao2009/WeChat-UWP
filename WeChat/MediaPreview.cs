using System;
using System.Collections.Generic;
using System.IO;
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
        private readonly HttpClient http = new HttpClient(new HttpClientHandler
            { AllowAutoRedirect = false, UseCookies = false });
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
                  uri.Host.EndsWith(".qpic.cn", StringComparison.OrdinalIgnoreCase)))
                return Task.FromResult<BitmapImage>(null);
            Task<BitmapImage> result;
            if (cache.TryGetValue(value, out result)) return result;
            if (cache.Count >= 128) cache.Clear();
            return cache[value] = Download(uri, token);
        }

        internal async Task<byte[]> Emoji(Core.MessageCard card, CancellationToken token)
        {
            var url = card.Link;
            Core.Proto.Require(url != null && url.IsDefaultPort &&
                (url.Host.EndsWith(".qpic.cn", StringComparison.OrdinalIgnoreCase) ||
                 url.Host.EndsWith(".weixin.qq.com", StringComparison.OrdinalIgnoreCase) ||
                 url.Host.EndsWith(".qlogo.cn", StringComparison.OrdinalIgnoreCase)) &&
                Core.MediaRef.Hex32(card.Primary?.Md5), "此表情没有可校验的下载地址");
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(18));
                var uri = new UriBuilder(url) { Scheme = "https", Port = -1 }.Uri;
                using (var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token))
                {
                    Core.Proto.Require(response.IsSuccessStatusCode, "无法获取表情");
                    using (var source = await response.Content.ReadAsStreamAsync())
                    using (var output = new MemoryStream())
                    {
                        int count;
                        var buffer = new byte[16384];
                        while ((count = await source.ReadAsync(buffer, 0, buffer.Length, timeout.Token)) > 0)
                        {
                            Core.Proto.Require(output.Length + count <= Limit * 4, "表情太大");
                            output.Write(buffer, 0, count);
                        }
                        byte[] bytes = output.ToArray();
                        Core.CdnChannel.Verify(bytes, card.Primary);
                        return bytes;
                    }
                }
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
            try { image.Source = await Decode(data, 380); }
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
