using System;
using System.Collections.Generic;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    // Frame geometry, timing, disposal and loop metadata only. Pixel data and
    // palettes are decoded by the Windows image codec, including interlacing.
    internal sealed class GifLayout
    {
        internal sealed class Frame
        {
            internal int Left, Top, Width, Height, Delay, Disposal;
            internal bool Transparent;
        }

        internal int Width, Height, Plays = 1;
        internal readonly List<Frame> Frames = new List<Frame>();
        private readonly byte[] background = new byte[4];

        private static int Number(byte[] data, int i) => data[i] | data[i + 1] << 8;
        // The first frame may be a tiny patch on a much larger logical screen.
        internal static long CanvasPixels(byte[] data)
        {
            Require(data?.Length >= 13, "GIF 头部不完整");
            int width = Number(data, 6), height = Number(data, 8);
            Require(width > 0 && height > 0, "GIF 画布无效");
            return (long)width * height;
        }

        private static int TableSize(int packed) => (packed & 128) == 0 ? 0 : 6 << (packed & 7);
        private static void SkipBlocks(byte[] file, ref int pos)
        {
            for (;;)
            {
                Require(pos < file.Length, "GIF 分块不完整");
                int n = file[pos++];
                if (n == 0) return;
                pos += n;
            }
        }

        internal GifLayout(byte[] file)
        {
            Require(file?.Length >= 14 && file.Length <= MessageCard.StickerLimit &&
                (Utf8.GetString(file, 0, 6) == "GIF89a" || Utf8.GetString(file, 0, 6) == "GIF87a"), "GIF 格式错误");
            Width = Number(file, 6);
            Height = Number(file, 8);
            Require(Width > 0 && Height > 0 && Width <= 2048 && Height <= 2048 &&
                Width * Height <= 2097152, "GIF 画布过大");
            int size = TableSize(file[10]), pos = 13 + size;
            Require(pos <= file.Length, "GIF 调色板不完整");
            int color = file[11] * 3;
            if (color < size)
            {
                for (int c = 0; c < 3; c++) background[c] = file[13 + color + 2 - c];
                background[3] = 255;
            }
            var frame = new Frame { Delay = 100 };
            long decoded = 0;
            while (pos < file.Length)
            {
                byte introducer = file[pos++];
                if (introducer == 0x3b) { Require(Frames.Count > 0, "GIF 没有图像"); return; }
                if (introducer == 0x21)
                {
                    Require(pos < file.Length, "GIF 扩展块不完整");
                    byte label = file[pos++];
                    if (label == 0xf9)
                    {
                        Require(pos + 6 <= file.Length && file[pos] == 4 && file[pos + 5] == 0, "GIF 控制块无效");
                        frame.Disposal = file[pos + 1] >> 2 & 7;
                        frame.Transparent = (file[pos + 1] & 1) != 0;
                        int delay = Number(file, pos + 2);
                        frame.Delay = delay < 2 ? 100 : Math.Max(40, delay * 10);
                    }
                    else if (label == 0xff && pos + 17 <= file.Length && file[pos] == 11 &&
                        file[pos + 12] == 3 && file[pos + 13] == 1)
                    {
                        var name = System.Text.Encoding.ASCII.GetString(file, pos + 1, 11);
                        if (name == "NETSCAPE2.0" || name == "ANIMEXTS1.0")
                        {
                            int loops = Number(file, pos + 14);
                            Plays = loops == 0 ? 0 : loops + 1;
                        }
                    }
                    SkipBlocks(file, ref pos);
                    continue;
                }
                Require(introducer == 0x2c && pos + 10 <= file.Length, "GIF 图像块无效");
                frame.Left = Number(file, pos);
                frame.Top = Number(file, pos + 2);
                frame.Width = Number(file, pos + 4);
                frame.Height = Number(file, pos + 6);
                Require(frame.Width > 0 && frame.Height > 0 && frame.Left + frame.Width <= Width &&
                    frame.Top + frame.Height <= Height && Frames.Count < 180, "GIF 帧范围超限");
                decoded += frame.Width * frame.Height;
                Require(decoded <= 24000000, "GIF 帧过多");
                pos += 10 + TableSize(file[pos + 8]);
                SkipBlocks(file, ref pos);
                Frames.Add(frame);
                frame = new Frame { Delay = 100 };
            }
            throw new System.IO.InvalidDataException("GIF 缺少结束标记");
        }

        internal void Clear(byte[] canvas, Frame f, bool whole = false)
        {
            int top = whole ? 0 : f.Top, left = whole ? 0 : f.Left;
            int rows = whole ? Height : f.Height, cols = whole ? Width : f.Width;
            int first = (top * Width + left) * 4;
            if (f.Transparent || background[3] == 0)
            {
                if (cols == Width) Array.Clear(canvas, first, rows * cols * 4);
                else for (int y = 0; y < rows; y++) Array.Clear(canvas, first + y * Width * 4, cols * 4);
                return;
            }
            Buffer.BlockCopy(background, 0, canvas, first, 4);
            for (int n = 1; n < cols; n *= 2)
                Buffer.BlockCopy(canvas, first, canvas, first + n * 4, Math.Min(cols - n, n) * 4);
            for (int y = 1; y < rows; y++)
                Buffer.BlockCopy(canvas, first, canvas, first + y * Width * 4, cols * 4);
        }

        internal void Draw(byte[] canvas, Frame f, byte[] pixels)
        {
            Require(pixels.Length == f.Width * f.Height * 4 && canvas.Length == Width * Height * 4,
                "GIF 解码尺寸不匹配");
            for (int y = 0; y < f.Height; y++)
            {
                int source = y * f.Width * 4, target = ((f.Top + y) * Width + f.Left) * 4;
                if (!f.Transparent) Buffer.BlockCopy(pixels, source, canvas, target, f.Width * 4);
                else for (int x = 0; x < f.Width; x++, source += 4, target += 4)
                {
                    if (pixels[source + 3] == 0) continue;
                    canvas[target] = pixels[source];
                    canvas[target + 1] = pixels[source + 1];
                    canvas[target + 2] = pixels[source + 2];
                    canvas[target + 3] = pixels[source + 3];
                }
            }
        }
    }
}
