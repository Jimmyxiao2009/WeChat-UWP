using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI.Xaml.Media.Imaging;
using WeChat.Core;
using static WeChat.Core.Proto;

namespace WeChat
{
    internal static class PhotoTools
    {
        internal static async Task<InMemoryRandomAccessStream> StreamOf(byte[] bytes)
        {
            var stream = new InMemoryRandomAccessStream();
            try
            {
                await stream.WriteAsync(bytes.AsBuffer());
                stream.Seek(0);
                return stream;
            }
            catch { stream.Dispose(); throw; }
        }

        internal static async Task<byte[]> Bytes(IRandomAccessStream stream, uint limit)
        {
            Require(stream.Size > 0 && stream.Size <= limit, "文件为空或过大");
            stream.Seek(0);
            using (var reader = new DataReader(stream.GetInputStreamAt(0)))
            {
                var bytes = new byte[(int)stream.Size];
                Require(await reader.LoadAsync((uint)bytes.Length) == bytes.Length, "文件没有读完");
                reader.ReadBytes(bytes);
                return bytes;
            }
        }

        private static void Check(BitmapDecoder decoder)
        {
            Require(decoder.PixelHeight > 0 && decoder.PixelWidth > 0 &&
                decoder.PixelHeight <= 16384 && decoder.PixelWidth <= 16384 &&
                (long)decoder.PixelHeight * decoder.PixelWidth <= 50000000, "图片分辨率过高");
        }

        private static async Task<byte[]> Jpeg(BitmapDecoder decoder, uint edge, Action<int,int> dimensions)
        {
            double scale = Math.Min(1, (double)edge / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
            uint w = Math.Max(1, (uint)Math.Round(decoder.PixelWidth * scale));
            uint h = Math.Max(1, (uint)Math.Round(decoder.PixelHeight * scale));
            var transform = new BitmapTransform { ScaledWidth = w, ScaledHeight = h, InterpolationMode = BitmapInterpolationMode.Fant };
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, transform,
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
            byte[] pixels = data.DetachPixelData();
            if (decoder.OrientedPixelWidth != decoder.PixelWidth) { var t = w; w = h; h = t; }
            Require(pixels.Length == w * h * 4, "像素数量不符");
            // Composite transparency on white before JPEG encoding.
            for (int i = 0; i < pixels.Length; i += 4)
            {
                int a = pixels[i+3];
                if (a == 255) continue;
                for (int j = i; j < i + 3; j++)
                    pixels[j] = (byte)((pixels[j] * a + 127) / 255 + 255 - a);
                pixels[i + 3] = 255;
            }
            using (var memory = new InMemoryRandomAccessStream())
            {
                var encode = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, memory);
                encode.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, w, h, 96, 96, pixels);
                await encode.FlushAsync();
                dimensions((int)w, (int)h);
                return await Bytes(memory, CdnChannel.Limit - 17);
            }
        }

        internal static async Task<PhotoUpload> Prepare(byte[] bytes)
        {
            using (var memory = await StreamOf(bytes))
            {
                var decoder = await BitmapDecoder.CreateAsync(memory);
                Check(decoder);
                var photo = new PhotoUpload();
                uint edge = 1600;
                do
                {
                    photo.Standard = await Jpeg(decoder, edge, (w,h) => { photo.Width = w; photo.Height = h; });
                    edge = edge * 3 / 4;
                } while (photo.Standard.Length > 1500000 && edge >= 640);
                Require(photo.Standard.Length <= 1500000, "标准图片仍然过大，请作为文件发送");
                photo.Thumbnail = await Jpeg(decoder, 240, (w,h) => { photo.ThumbWidth = w; photo.ThumbHeight = h; });
                return photo;
            }
        }

        // Provide a still immediately while the legacy player prepares the
        // loop, or when an image would exceed the phone's frame buffer budget.
        private static async Task<byte[]> PosterBytes(BitmapDecoder decoder, int edge)
        {
            double scale = Math.Min(1, (double)edge / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
            uint w = Math.Max(1, (uint)Math.Round(decoder.PixelWidth * scale));
            uint h = Math.Max(1, (uint)Math.Round(decoder.PixelHeight * scale));
            var t = new BitmapTransform { ScaledWidth = w, ScaledHeight = h };
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, t,
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            using (var png = new InMemoryRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, png);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, w, h, 96, 96, pixels.DetachPixelData());
                await encoder.FlushAsync();
                return await Bytes(png, 1024 * 1024 * 16);
            }
        }

        private static async Task<BitmapImage> Poster(BitmapDecoder decoder, int edge)
        {
            using (var stream = await StreamOf(await PosterBytes(decoder, edge)))
            {
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                return bitmap;
            }
        }

        internal static async Task<byte[]> StickerPoster(byte[] bytes)
        {
            AccountClient.StickerFormat(bytes);
            using (var stream = await StreamOf(bytes))
            {
                var decoder = await BitmapDecoder.CreateAsync(stream);
                Check(decoder);
                return bytes.Length <= 512 * 1024 ? bytes : await PosterBytes(decoder, 240);
            }
        }

        internal static async Task<byte[]> StickerStill(byte[] bytes)
        {
            using (var stream = await StreamOf(bytes))
            {
                var decoder = await BitmapDecoder.CreateAsync(stream);
                Check(decoder);
                Require((long)decoder.PixelWidth * decoder.PixelHeight <= 8000000, "表情预览分辨率过高");
                return await PosterBytes(decoder, 144);
            }
        }

        internal static async Task<BitmapImage> Preview(byte[] bytes, int edge = 2048)
        {
            using (var memory = await StreamOf(bytes))
            {
                var decoder = await BitmapDecoder.CreateAsync(memory);
                Check(decoder);
                bool multi = decoder.FrameCount > 1;
                long area = (long)decoder.PixelWidth * decoder.PixelHeight;
                if (Extension(bytes) == ".gif")
                    area = Math.Max(area, GifLayout.CanvasPixels(bytes));
                if (area > 50000000 || multi && (decoder.FrameCount > 180 ||
                    area * decoder.FrameCount > (edge <= 400 ? 3000000 : 8000000) || !GifPlayback.Native))
                    return await Poster(decoder, edge);
                var bitmap = new BitmapImage();
                if (decoder.PixelWidth >= decoder.PixelHeight) bitmap.DecodePixelWidth = Math.Min(edge, (int)decoder.PixelWidth);
                else bitmap.DecodePixelHeight = Math.Min(edge, (int)decoder.PixelHeight);
                memory.Seek(0);
                try
                {
                    await bitmap.SetSourceAsync(memory);
                    Require(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, "图片无法解码");
                    return bitmap;
                }
                catch (Exception) when (multi)
                {
                    memory.Seek(0);
                    return await Poster(await BitmapDecoder.CreateAsync(memory), edge);
                }
            }
        }

        internal static string Extension(byte[] data)
        {
            if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4e && data[3] == 0x47) return ".png";
            if (data.Length >= 6 && data[0] == 71 && data[1] == 73 && data[2] == 70) return ".gif";
            if (data.Length >= 3 && data[0] == 255 && data[1] == 216 && data[2] == 255) return ".jpg";
            if (data.Length >= 12 && data[8] == 87 && data[9] == 69 && data[10] == 66 && data[11] == 80) return ".webp";
            return ".bin";
        }

        internal static string SafeName(string name)
        {
            string safe = new string((name ?? "").Where(c => !char.IsControl(c) && !"<>:\"/\\|?*".Contains(c)
                && !(c >= '\u200b' && c <= '\u200f') && !(c >= '\u202a' && c <= '\u202e')
                && !(c >= '\u2060' && c <= '\u206f') && c != '\uFEFF' && c != '\u061c').ToArray()).Trim(' ', '.');
            if (safe.Length == 0) return "附件.bin";
            var root = safe.Split('.')[0].Trim().ToUpperInvariant();
            if (root == "CON" || root == "PRN" || root == "AUX" || root == "NUL" ||
                (root.Length == 4 && (root.StartsWith("COM") || root.StartsWith("LPT")) && char.IsDigit(root[3])))
                safe = "_" + safe;
            if (safe.Length > 160)
            {
                var ext = Path.GetExtension(safe);
                safe = safe.Substring(0, char.IsHighSurrogate(safe[129]) ? 129 : 130) + (ext.Length <= 18 ? ext : ".bin");
            }
            return safe;
        }
    }
}
