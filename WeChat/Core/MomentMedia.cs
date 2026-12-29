using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    internal sealed class MomentMedia
    {
        internal readonly MomentSource Thumbnail, Full;
        internal readonly bool Video;
        private readonly string id;

        // Signed query parameters can be renewed between page and detail.
        internal bool SameContent(MomentMedia other)
        {
            if (Video != other.Video || id != other.id) return false;
            if (!string.IsNullOrEmpty(id) && id != "0") return true;
            var first = (Full ?? Thumbnail)?.Address;
            var second = (other.Full ?? other.Thumbnail)?.Address;
            return first != null && second != null && first.Host == second.Host &&
                first.AbsolutePath == second.AbsolutePath;
        }

        internal MomentMedia(XElement node, bool channel = false)
        {
            id = (string)node.Element("id");
            Video = (string)node.Element("type") == "6";
            var enc = node.Element("enc");
            ulong? key = null;
            ulong n;
            if (enc?.Value.Trim() == "1" && ulong.TryParse((string)enc.Attribute("key"),
                NumberStyles.None, CultureInfo.InvariantCulture, out n)) key = n;
            Thumbnail = MomentSource.Read(node.Element("thumb"), false, key);
            if (Video || (string)node.Element("type") == "2")
                Full = MomentSource.Read(node.Element("url"), Video, key);
            if (channel)
            {
                Require(Full != null && Full.Video && Full.Address.Host == "finder.video.qq.com", "视频地址无效");
                Full.Channel = true;
            }
            if (!Video && Thumbnail == null) Thumbnail = Full;
        }
    }

    internal sealed class MomentSource
    {
        internal readonly Uri Address;
        internal readonly bool Video;
        private readonly ulong key;
        internal bool Channel;
        private MomentSource(Uri address, bool video, ulong key)
        {
            Address = address; Video = video; this.key = key;
        }

        internal static MomentSource Read(XElement node, bool video, ulong? overrideKey)
        {
            string src = node?.Value.Trim();
            if (string.IsNullOrEmpty(src) || src.Length > 16384 || src.Any(char.IsControl) ||
                src.Contains("\\") || src.Contains("#")) return null;
            Uri uri;
            if (!Uri.TryCreate(src, UriKind.Absolute, out uri) || !uri.IsDefaultPort ||
                uri.UserInfo.Length != 0 || uri.IsLoopback || uri.HostNameType != UriHostNameType.Dns ||
                (uri.Scheme != "https" && uri.Scheme != "http") ||
                !new[] { ".qpic.cn", ".qq.com", ".wechat.com" }.Any(domain =>
                    uri.Host.EndsWith(domain, StringComparison.OrdinalIgnoreCase))) return null;
            int index;
            ulong seed;
            int.TryParse((string)node.Attribute("enc_idx"), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out index);
            ulong.TryParse((string)node.Attribute("key"), NumberStyles.None, CultureInfo.InvariantCulture, out seed);
            var token = (string)node.Attribute("token") ?? "";
            if (token.Length > 4096 || token.Any(char.IsControl)) return null;
            var url = new UriBuilder(uri) { Scheme = "https", Port = -1 };
            if (index != 0 && seed != 0)
            {
                var args = uri.Query.TrimStart('?').Split('&').Where(p => p.Length != 0 &&
                    Uri.UnescapeDataString(p.Split('=')[0]) != "idx" &&
                    (token.Length == 0 || Uri.UnescapeDataString(p.Split('=')[0]) != "token")).ToList();
                args.Add("idx=" + index.ToString(CultureInfo.InvariantCulture));
                if (token.Length != 0) args.Add("token=" + Uri.EscapeDataString(token));
                url.Query = string.Join("&", args);
            }
            var actual = overrideKey ?? (video ? index >= 0 ? seed : 0UL :
                index != 0 && token.Length != 0 ? seed : 0UL);
            return new MomentSource(url.Uri, video, actual);
        }

        internal void Decode(byte[] bytes, bool whole, int prefix)
        {
            int count = Channel ? Math.Min(131072, bytes.Length) : whole ? bytes.Length : Video ? Math.Min(prefix, bytes.Length) : 0;
            if (count <= 0) return;
            Require(key != 0, "动态缺少媒体信息");
            MomentStream.Apply(bytes, count, key);
            if (Channel)
                Require(bytes.Length >= 12 && new[] { "ftyp", "moov", "mdat", "free", "skip", "wide", "pnot", "uuid" }
                    .Contains(Utf8.GetString(bytes, 4, 4)), "视频格式不支持");
        }
    }

    // Compatible with wechat-media/src/isaac64.rs. The post supplies the
    // authorized object's key. Results are read in reverse word order, MSB first.
    internal static class MomentStream
    {
        private static void Mix(ulong[] v)
        {
            unchecked
            {
                ulong a=v[0], b=v[1], c=v[2], d=v[3], e=v[4], f=v[5], g=v[6], h=v[7];
                a-=e; f^=h>>9; h+=a;
                b-=f; g^=a<<9; a+=b;
                c-=g; h^=b>>23; b+=c;
                d-=h; a^=c<<15; c+=d;
                e-=a; b^=d>>14; d+=e;
                f-=b; c^=e<<20; e+=f;
                g-=c; d^=f>>17; f+=g;
                h-=d; e^=g<<14; g+=h;
                v[0]=a; v[1]=b; v[2]=c; v[3]=d; v[4]=e; v[5]=f; v[6]=g; v[7]=h;
            }
        }

        internal static void Apply(byte[] data, int count, ulong key)
        {
            Require(count >= 0 && count <= data.Length && key != 0, "动态媒体长度无效");
            var memory = new ulong[256];
            var words = new ulong[256];
            var state = Enumerable.Repeat(0x9e3779b97f4a7c13UL, 8).ToArray();
            try
            {
                unchecked
                {
                    words[0] = key;
                    for (int i = 0; i < 4; i++) Mix(state);
                    for (int pass = 0; pass < 2; pass++)
                    {
                        var source = pass == 0 ? words : memory;
                        for (int start = 0; start < 256; start += 8)
                        {
                            for (int j = 0; j < 8; j++) state[j] += source[start + j];
                            Mix(state);
                            Array.Copy(state, 0, memory, start, 8);
                        }
                    }
                    ulong a = 0, b = 0, c = 0;
                    int at = 0;
                    while (at < count)
                    {
                        b += ++c;
                        for (int i = 0; i < 256; i++)
                        {
                            ulong x = memory[i];
                            switch (i & 3)
                            {
                                case 0: a = ~(a ^ a << 21); break;
                                case 1: a ^= a >> 5; break;
                                case 2: a ^= a << 12; break;
                                case 3: a ^= a >> 33; break;
                            }
                            a += memory[(i + 128) & 255];
                            ulong y = memory[i] = memory[(x >> 3) & 255] + a + b;
                            words[i] = b = memory[(y >> 11) & 255] + x;
                        }
                        for (int i = 255; i >= 0 && at < count; i--)
                            for (int shift = 56; shift >= 0 && at < count; shift -= 8)
                                data[at++] ^= (byte)(words[i] >> shift);
                    }
                }
            }
            finally
            {
                Array.Clear(memory, 0, memory.Length);
                Array.Clear(words, 0, words.Length);
                Array.Clear(state, 0, state.Length);
            }
        }
    }
}
