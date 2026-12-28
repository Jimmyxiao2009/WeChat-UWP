using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using WeChat.Core;
using static WeChat.Core.Proto;

namespace WeChat.Protocol
{
    // The native module is only the portable codec. Packet parsing, recording,
    // session handling and all network operations remain managed.
    internal static class VoiceCodec
    {
        [DllImport("WeChatSilk.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int aw_silk_encode([In] short[] pcm, int samples, int rate,
            [Out] byte[] output, int capacity, out int length);

        [DllImport("WeChatSilk.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int aw_silk_decode([In] byte[] input, int length,
            [Out] short[] pcm, int capacity, out int samples);

        internal static byte[] Encode(short[] pcm)
        {
            Require(pcm.Length > 0 && pcm.Length <= 960000, "语音应在 60 秒以内");
            int bitRate = (int)Math.Min(40000, 160000L * 8 * 16000 / pcm.Length);
            var bytes = new byte[512 * 1024];
            int length;
            Require(aw_silk_encode(pcm, pcm.Length, bitRate, bytes, bytes.Length, out length) == 0 &&
                    length > 10 && length <= 456010, "语音编码失败");
            Array.Resize(ref bytes, length);
            Validate(bytes);
            return bytes;
        }

        internal static int Validate(byte[] data)
        {
            Require(data != null && data.Length >= 12 && data.Length <= 4 * 1024 * 1024, "语音长度不符");
            int i = data[0] == 2 ? 1 : 0;
            Require(Encoding.ASCII.GetString(data, i, 9) == "#!SILK_V3", "仅支持 SILK 语音");
            i += 9;
            int frames = 0;
            while (i < data.Length)
            {
                Require(i + 2 <= data.Length, "语音包不完整");
                int size = data[i] | (data[i + 1] << 8);
                i += 2;
                if (size == 65535 && i == data.Length) break;
                Require(size <= 5120 && i + size <= data.Length && ++frames <= 15000, "语音包长度错误");
                i += size;
            }
            Require(frames > 0, "语音为空");
            return frames;
        }

        internal static byte[] Decode(byte[] bytes)
        {
            int frames = Validate(bytes);
            var pcm = new short[Math.Min(16000 * 300, frames * 1600)];
            int count;
            Require(aw_silk_decode(bytes, bytes.Length, pcm, pcm.Length, out count) == 0 &&
                count > 0 && count <= pcm.Length, "无法解码这条语音");
            return Wav(pcm, count);
        }

        internal static byte[] Wav(short[] pcm, int count)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF"));
                writer.Write(36 + count * 2);
                writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                writer.Write(16);
                writer.Write((ushort)1);
                writer.Write((ushort)1);
                writer.Write(16000);
                writer.Write(32000);
                writer.Write((ushort)2);
                writer.Write((ushort)16);
                writer.Write(Encoding.ASCII.GetBytes("data"));
                writer.Write(count * 2);
                var result = new byte[44 + count * 2];
                Buffer.BlockCopy(stream.ToArray(), 0, result, 0, 44);
                Buffer.BlockCopy(pcm, 0, result, 44, count * 2);
                return result;
            }
        }

        internal static short[] ReadRecording(byte[] wav)
        {
            Require(wav.Length >= 44 && wav.Length <= 4 * 1024 * 1024 &&
                Encoding.ASCII.GetString(wav, 0, 4) == "RIFF" && Encoding.ASCII.GetString(wav, 8, 4) == "WAVE",
                "录音格式异常");
            bool valid = false;
            for (int at = 12; at <= wav.Length - 8; )
            {
                string key = Encoding.ASCII.GetString(wav, at, 4);
                int size = BitConverter.ToInt32(wav, at + 4);
                at += 8;
                Require(size >= 0 && size <= wav.Length - at, "录音数据不完整");
                if (key == "fmt " && size >= 16)
                {
                    int format = BitConverter.ToUInt16(wav, at);
                    valid = (format == 1 || (format == 65534 && size >= 40 && BitConverter.ToUInt32(wav, at + 24) == 1))
                        && BitConverter.ToUInt16(wav, at + 2) == 1 && BitConverter.ToUInt32(wav, at + 4) == 16000 &&
                        BitConverter.ToUInt16(wav, at + 14) == 16;
                }
                if (key == "data")
                {
                    Require(valid && size % 2 == 0, "录音设备未提供 16 kHz 单声道 PCM");
                    Require(size >= 16000, "录音太短，请至少说半秒");
                    var samples = new short[Math.Min(size / 2, 960000)];
                    Buffer.BlockCopy(wav, at, samples, 0, samples.Length * 2);
                    return samples;
                }
                at += size + (size & 1);
            }
            throw new InvalidDataException("未找到录音数据");
        }
    }
}
