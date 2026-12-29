using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation.Metadata;
using Windows.Graphics.Imaging;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media.Imaging;
using WeChat.Core;

namespace WeChat
{
    // Windows 10 build 10240 exposes BitmapDecoder frames but has no native
    // animated BitmapImage. Keep a compact set of frames for each visible GIF.
    internal sealed class GifPlayback
    {
        private static readonly SemaphoreSlim decoding = new SemaphoreSlim(1);
        internal static bool Native => ApiInformation.IsPropertyPresent(
            "Windows.UI.Xaml.Media.Imaging.BitmapImage", "IsAnimatedBitmap");
        internal static bool Needed(byte[] data) => data != null && PhotoTools.Extension(data) == ".gif" && !Native;
        internal static async void Start(Image image, byte[] bytes, int edge, CancellationToken token)
        {
            if (Needed(bytes)) await Play(image, bytes, edge, token);
        }

        internal readonly List<byte[]> Pixels = new List<byte[]>();
        internal int Width, Height;
        private GifLayout layout;

        private byte[] Sample(byte[] canvas)
        {
            if (Width == layout.Width && Height == layout.Height) return (byte[])canvas.Clone();
            var output = new byte[Width * Height * 4];
            int scaleX = layout.Width, scaleY = layout.Height;
            for (int y = 0; y < Height; y++)
            {
                int row = (2 * y + 1) * scaleY / (2 * Height) * layout.Width;
                for (int x = 0; x < Width; x++)
                {
                    int src = (row + (2 * x + 1) * scaleX / (2 * Width)) * 4;
                    int dst = (y * Width + x) * 4;
                    for (int i = 0; i < 4; i++) output[dst+i] = canvas[src+i];
                }
            }
            return output;
        }

        internal static async Task<GifPlayback> Decode(byte[] bytes, int edge, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var layout = new GifLayout(bytes);
            if (layout.Frames.Count < 2) return null;
            // Bound the total decoded loop independently of the input file size.
            int budget = edge <= 400 ? 1200000 : 3600000;
            double scale = Math.Min(1, Math.Min(edge / (double)Math.Max(layout.Width, layout.Height),
                Math.Sqrt(budget / ((double)layout.Width * layout.Height * layout.Frames.Count))));
            var animation = new GifPlayback { layout = layout, Width = Math.Max(1, (int)(layout.Width * scale)),
                Height = Math.Max(1, (int)(layout.Height * scale)) };
            using (var stream = await PhotoTools.StreamOf(bytes))
            {
                var decoder = await BitmapDecoder.CreateAsync(stream);
                Proto.Require(decoder.FrameCount == layout.Frames.Count, "GIF 帧数不一致");
                var canvas = new byte[4 * layout.Width * layout.Height];
                layout.Clear(canvas, layout.Frames[0], true);
                byte[] previous = null;
                for (int i = 0; i < layout.Frames.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var f = layout.Frames[i];
                    var frame = await decoder.GetFrameAsync((uint)i);
                    Proto.Require(frame.PixelWidth == f.Width && frame.PixelHeight == f.Height, "GIF 帧尺寸不一致");
                    var source = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                        new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                    ct.ThrowIfCancellationRequested();
                    if (f.Disposal == 3)
                    {
                        if (previous == null) previous = new byte[canvas.Length];
                        Buffer.BlockCopy(canvas, 0, previous, 0, canvas.Length);
                    }
                    layout.Draw(canvas, f, source.DetachPixelData());
                    animation.Pixels.Add(animation.Sample(canvas));
                    if (f.Disposal == 2) layout.Clear(canvas, f);
                    if (f.Disposal == 3) Buffer.BlockCopy(previous, 0, canvas, 0, canvas.Length);
                }
            }
            return animation;
        }

        internal static async Task Play(Image image, byte[] data, int edge, CancellationToken token)
        {
            var poster = image.Source;
            WriteableBitmap bitmap = null;
            try
            {
                GifPlayback animation;
                await decoding.WaitAsync(token);
                try { animation = await Task.Run(() => Decode(data, edge, token), token); }
                finally { decoding.Release(); }
                if (animation == null || token.IsCancellationRequested || image.Source != poster) return;
                bitmap = new WriteableBitmap(animation.Width, animation.Height);
                data = null;
                using (var stream = bitmap.PixelBuffer.AsStream())
                {
                    for (int loop = 0; animation.layout.Plays == 0 || loop < animation.layout.Plays; loop++)
                    {
                        for (int i = 0; i < animation.Pixels.Count; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            if ((loop != 0 || i != 0) && image.Source != bitmap) return;
                            var pixels = animation.Pixels[i];
                            stream.Position = 0;
                            stream.Write(pixels, 0, pixels.Length);
                            bitmap.Invalidate();
                            if (loop == 0 && i == 0) image.Source = bitmap;
                            await Task.Delay(animation.layout.Frames[i].Delay, token);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception)
            {
                if (!token.IsCancellationRequested && bitmap != null && image.Source == bitmap) image.Source = poster;
            }
        }
    }
}
