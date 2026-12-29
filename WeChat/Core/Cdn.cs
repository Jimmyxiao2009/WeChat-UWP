using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    // Addresses come exclusively from getcdndns on the authenticated account.
    // Message XML supplies object identifiers, never hosts, paths or headers.
    internal sealed partial class CdnTicket : IDisposable
    {
        internal readonly uint Version, User, ClientVersion;
        internal readonly string Os;
        internal readonly byte[] Auth;
        internal readonly string[] Addresses;

        internal CdnTicket(byte[] response, byte[] request)
        {
            var device = new Proto(request);
            User = device.UInt32(2);
            ClientVersion = unchecked((uint)device.UInt(4));
            Os = device.Text(5);
            var reply = new Proto(response);
            reply.CheckStatus();
            var group = reply.Child(2);
            Version = group.UInt32(1);
            Require(User != 0 && group.UInt(2) == User && !string.IsNullOrEmpty(Os), "CDN 账号不符");
            Auth = group.Unbuffer(8);
            Addresses = group.Items(6).Take(33).Select(b => new Proto(b).Text(1)).Distinct().ToArray();
            Require(Auth.Length > 0 && Auth.Length <= 65536 && Addresses.Length > 0 && Addresses.Length <= 32 &&
                Addresses.All(PublicAddress), "CDN 地址不可用");
        }

        internal static bool PublicAddress(string address)
        {
            if (string.IsNullOrEmpty(address) || address.Length > 15) return false;
            var parts = address.Split('.');
            if (parts.Length != 4) return false;
            var octets = new byte[4];
            for (int i = 0; i < 4; i++)
                if (!byte.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out octets[i])
                    || octets[i].ToString(CultureInfo.InvariantCulture) != parts[i]) return false;
            int a = octets[0], b = octets[1], c = octets[2];
            return !(a == 0 || a == 10 || a == 127 || a >= 224 || a == 100 && b >= 64 && b <= 127 ||
                a == 169 && b == 254 || a == 172 && b >= 16 && b <= 31 ||
                a == 192 && (b == 0 || b == 168 || b == 88 && c == 99) ||
                a == 198 && (b == 18 || b == 19 || b == 51 && c == 100) || a == 203 && b == 0 && c == 113);
        }

        public void Dispose() { Array.Clear(Auth, 0, Auth.Length); }
    }

    internal interface ICdnTransport
    {
        Task<byte[]> Post(string ip, string path, int sequence, byte[] body, CancellationToken token);
    }

    internal sealed class CdnFields : SortedDictionary<string, byte[]>
    {
        internal const int Max = 2 * 1024 * 1024;
        internal CdnFields() : base(StringComparer.Ordinal) { }
        internal void Set(string key, object value)
        {
            this[key] = value as byte[] ?? Utf8.GetBytes(Convert.ToString(value, CultureInfo.InvariantCulture));
        }
        internal long Number(string key)
        {
            byte[] raw;
            long result;
            Require(TryGetValue(key, out raw) && raw.Length <= 16, "缺少媒体字段");
            if (!long.TryParse(Utf8.GetString(raw), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out result))
                throw new InvalidDataException("CDN 数值格式错误");
            return result;
        }
        private static bool ValidKey(string key) => key.Length > 0 && key.Length <= 128 && key.All(c =>
            c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '_' || c == '-');

        internal byte[] Pack()
        {
            using (var output = new MemoryStream())
            {
                foreach (var pair in this)
                {
                    Require(ValidKey(pair.Key), "CDN 字段名无效");
                    foreach (var raw in new[] { Utf8.GetBytes(pair.Key), pair.Value })
                    {
                        Require(output.Length + 4 + raw.Length <= Max, "CDN 请求过大");
                        for (int shift = 24; shift >= 0; shift -= 8) output.WriteByte((byte)(raw.Length >> shift));
                        output.Write(raw, 0, raw.Length);
                    }
                }
                return output.ToArray();
            }
        }
        private static byte[] Read(byte[] input, ref int at, int max)
        {
            Require(at <= input.Length - 4, "CDN 字段被截断");
            int len = 0;
            for (int i = 0; i < 4; i++) len = (len << 8) | input[at++];
            Require(len >= 0 && len <= max && len <= input.Length - at, "CDN 字段长度错误");
            var result = new byte[len];
            Buffer.BlockCopy(input, at, result, 0, len);
            at += len;
            return result;
        }
        internal static CdnFields Unpack(byte[] raw)
        {
            Require(raw != null && raw.Length <= Max, "CDN 数据超限");
            var fields = new CdnFields();
            int at = 0;
            while (at < raw.Length)
            {
                var key = Utf8.GetString(Read(raw, ref at, 128));
                Require(ValidKey(key) && !fields.ContainsKey(key) && fields.Count < 256, "CDN 字段重复或无效");
                fields.Add(key, Read(raw, ref at, Max));
            }
            return fields;
        }
    }

    internal sealed partial class CdnChannel
    {
        internal const int Limit = 25 * 1024 * 1024;
        private readonly CdnTicket ticket;
        private readonly ICdnTransport transport;
        private int address;
        internal CdnChannel(CdnTicket ticket, ICdnTransport transport)
        {
            this.ticket = ticket;
            this.transport = transport;
        }
        private CdnFields Request(int seq, int kind)
        {
            var f = new CdnFields();
            f.Set("ver", ticket.Version); f.Set("weixinnum", ticket.User); f.Set("seq", seq);
            f.Set("clientversion", ticket.ClientVersion); f.Set("clientostype", ticket.Os);
            f.Set("authkey", ticket.Auth); f.Set("filetype", kind);
            foreach (var key in new[] { "nettype", "acceptdupack", "safeproto" }) f.Set(key, 1);
            foreach (var key in new[] { "wxchattype", "lastretcode", "ipseq", "largesvideo", "sourceflag" }) f.Set(key, 0);
            return f;
        }

        private async Task<CdnFields> Post(CdnFields fields, string path, int seq, CancellationToken ct)
        {
            var body = fields.Pack();
            byte[] data;
            int attempts = 0;
            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        data = await transport.Post(ticket.Addresses[address], path, seq, body, ct).ConfigureAwait(false);
                        break;
                    }
                    catch (IOException) when ((path == "/download" || path == "/downloadstorage") &&
                        ++attempts < Math.Min(3, ticket.Addresses.Length))
                    {
                        address = (address + 1) % ticket.Addresses.Length;
                    }
                }
            }
            finally { Array.Clear(body, 0, body.Length); }
            var reply = CdnFields.Unpack(data);
            var code = reply.Number("retcode");
            if (code != 0) throw new ServiceException(checked((int)code));
            Require(!reply.ContainsKey("seq") || reply.Number("seq") == seq, "CDN 分片序号不符");
            return reply;
        }

        internal static string Digest(byte[] bytes)
        {
            using (var hash = MD5.Create()) return Hex(hash.ComputeHash(bytes));
        }
        internal static string Hex(byte[] b) => BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();

        internal static byte[] Key(string key)
        {
            Require(MediaRef.Hex32(key), "媒体信息不完整");
            var result = new byte[16];
            for (int i = 0; i < result.Length; i++) result[i] = Convert.ToByte(key.Substring(i * 2, 2), 16);
            return result;
        }
        private static byte[] Random()
        {
            var result = new byte[16];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(result);
            return result;
        }
        internal static byte[] Transform(byte[] input, byte[] key, bool encrypt, bool recipient = false)
        {
            using (var aes = Aes.Create())
            {
                aes.Mode = recipient ? CipherMode.CBC : CipherMode.ECB;
                aes.Padding = PaddingMode.PKCS7;
                using (var transform = encrypt ? aes.CreateEncryptor(key, key) : aes.CreateDecryptor(key, key))
                    return transform.TransformFinalBlock(input, 0, input.Length);
            }
        }

        internal static void Verify(byte[] bytes, MediaRef media)
        {
            Require(bytes.Length > 0 && bytes.Length <= Limit, "媒体文件大小异常");
            if (media.Length > 0 && media.Kind != 15)
                Require(media.Length == bytes.Length, "媒体文件长度不符");
            if (!string.IsNullOrEmpty(media.Md5))
                Require(string.Equals(Digest(bytes), media.Md5, StringComparison.OrdinalIgnoreCase), "媒体文件校验失败");
        }

        private static long Representation(CdnFields response, string field, long current)
        {
            if (!response.ContainsKey(field)) return current;
            var next = response.Number(field);
            if (next == 0) return current;
            Require(next > 0 && next <= uint.MaxValue && (current == 0 || current == next),
                "媒体分片返回了不同版本");
            return next;
        }

        // Some encoders append auxiliary data after EOI. Only accept a real
        // end-of-image marker reached through a scan, never one embedded in
        // EXIF, ICC, a comment, or an arbitrary truncated byte sequence.
        internal static bool CompleteJpeg(byte[] data)
        {
            if (data.Length < 4 || data[0] != 255 || data[1] != 216 || data[2] != 255) return false;
            bool scan = false, sawScan = false, sawFrame = false;
            int i = 2;
            while (i < data.Length)
            {
                if (data[i++] != 255) { if (scan) continue; return false; }
                while (i < data.Length && data[i] == 255) i++;
                if (i == data.Length) return false;
                byte marker = data[i++];
                if (scan && (marker == 0 || marker >= 208 && marker <= 215)) continue;
                if (marker == 217) return sawFrame && sawScan;
                if (marker == 0 || marker == 216 || i + 1 >= data.Length) return false;
                int size = (data[i] << 8) + data[i + 1];
                if (size < 2 || size > data.Length - i) return false;
                if (marker >= 192 && marker <= 207 && marker != 196 && marker != 200 && marker != 204)
                    sawFrame = size >= 11;
                scan = marker == 218;
                if (scan)
                {
                    if (!sawFrame || size < 8) return false;
                    sawScan = true;
                }
                i += size;
            }
            return false;
        }

        internal static void VerifyDownload(byte[] bytes, MediaRef media, long pictureFormat, long substitution)
        {
            // A chat thumbnail or standard copy can be recompressed after the
            // message is sent. Keep the complete range, padding and digest checks.
            // An original is replaceable only for the explicit CDN JPEG conversion.
            bool jpeg = media.Kind >= 1 && media.Kind <= 3 && CompleteJpeg(bytes);
            bool rendered = media.Kind == 1 && media.Length > 0 && bytes.Length != media.Length &&
                pictureFormat == 1 && substitution == 1 && jpeg;
            bool resized = (media.Kind == 2 || media.Kind == 3) && pictureFormat == 1 && substitution == media.Kind && jpeg;
            if (resized || rendered)
                Verify(bytes, new MediaRef(media.Kind, null, null, 0, rendered ? null : media.Md5));
            else Verify(bytes, media);
        }

        internal async Task<byte[]> Download(MediaRef media, CancellationToken ct, IProgress<int> progress,
            int maxBytes = Limit, string storageKey = null)
        {
            Require(media != null && media.Valid && media.Kind > 0 && media.Length <= Limit, "媒体信息缺失或超出 25 MB");
            int ceiling = media.Kind == 3 ? 1048576 : media.Kind == 15 ? 4194304 : Limit;
            Require(maxBytes > 0 && maxBytes <= Limit, "媒体下载限制无效");
            if (storageKey != null)
                Require(media.Kind == 5 && media.Length > 0 && media.Length <= maxBytes &&
                    Identity(storageKey, 1026).StartsWith("2_", StringComparison.Ordinal), "存储任务无效");
            ceiling = Math.Min(ceiling, maxBytes);
            long pictureFormat = 0, substitution = 0;
            byte[] buffer = null;
            int offset = 0, seq = 0;
            do
            {
                Require(++seq <= 1024, "媒体分片过多");
                int end = Math.Min((buffer?.Length ?? ceiling + 16) - 1, offset + 65535);
                var f = Request(seq, media.Kind);
                f.Set("wxautostart", 0); f.Set("downpicformat", 1);
                f.Set("rangestart", offset); f.Set("rangeend", end);
                f.Set("wxmsgflag", Empty); f.Set("fileid", media.FileId);
                if (storageKey != null)
                {
                    f.Set("apptype", 10); f.Set("isstorevideo", 0); f.Set("nocheckaeskey", 1);
                    f.Set("enablehit", 1); f.Set("existancecheck", 0); f.Set("filekey", storageKey);
                }
                var r = await Post(f, storageKey != null ? "/downloadstorage" : "/download", seq, ct).ConfigureAwait(false);
                pictureFormat = Representation(r, "rsppicformat", pictureFormat);
                substitution = Representation(r, "substituteftype", substitution);
                var total = r.Number("totalsize");
                Require(total > 0 && total <= ceiling + 16 && total % 16 == 0 &&
                    (buffer == null || buffer.Length == total), "媒体总长度异常");
                byte[] block;
                Require(r.TryGetValue("filedata", out block) && block.Length > 0 && block.Length <= end + 1 - offset &&
                    r.Number("rangestart") == offset && r.Number("rangeend") == offset + block.Length - 1 &&
                    offset + block.Length <= total, "收到错误的媒体分片");
                if (buffer == null) buffer = new byte[(int)total];
                Buffer.BlockCopy(block, 0, buffer, offset, block.Length);
                offset += block.Length;
                progress?.Report((int)(offset * 100L / total));
            } while (offset < buffer.Length);
            ct.ThrowIfCancellationRequested();
            var result = Transform(buffer, Key(media.AesKey), false);
            if (storageKey != null) Require(substitution == 0 || substitution == 5, "表情包文件类型不符");
            Require(result.Length <= ceiling, "媒体文件过大");
            VerifyDownload(result, media, pictureFormat, substitution);
            return result;
        }

        private static uint Checksum(byte[] bytes)
        {
            uint a = 0, b = 0;
            foreach (byte value in bytes) { a = (a + value) % 65521; b = (b + a) % 65521; }
            return (b << 16) | a;
        }
        internal async Task<MediaRef> Upload(string peer, string name, byte[] bytes, byte[] thumb,
            CancellationToken ct, IProgress<int> progress, byte[] standard = null, int width = 0, int height = 0, bool video = false)
        {
            Require(bytes != null && bytes.Length > 0 && bytes.Length <= Limit - 17, "文件须小于 25 MB");
            Require(!string.IsNullOrWhiteSpace(name) && name != "." && name != ".." &&
                !name.Contains("/") && !name.Contains("\\") && Utf8.GetByteCount(name) <= 255 &&
                !name.Any(char.IsControl), "文件名无效");
            Require(standard == null || thumb != null && standard.Length > 0 && standard.Length <= 1500000 &&
                width > 0 && height > 0, "图片尺寸异常");
            Require(thumb == null || thumb.Length > 0 && thumb.Length <= 256 * 1024, "缩略图过大");
            var kind = video ? 4 : thumb == null ? 5 : standard == null ? 2 : 1;
            var aesKey = Random();
            var fileKey = Hex(Random());
            var hash = Digest(bytes);
            var payload = Transform(bytes, aesKey, true);
            var recipient = "@cdn2_" + Hex(Transform(Utf8.GetBytes(Identity(peer, 256)), Utf8.GetBytes("wxusrname2016cdn"), true, true));
            string fileId = null;
            int seq = 0;
            for (int pos = 0; pos < payload.Length; pos += 65536)
            {
                ct.ThrowIfCancellationRequested();
                var block = new byte[Math.Min(65536, payload.Length - pos)];
                Buffer.BlockCopy(payload, pos, block, 0, block.Length);
                int end = pos + block.Length - 1;
                var f = Request(++seq, kind);
                foreach (var k in new[] { "hasthumb", "compresstype", "enablehit", "existancecheck", "apptype",
                    "thumbtotalsize", "rawthumbsize", "encthumbcrc", "advideoflag" }) f.Set(k, 0);
                f.Set("nocheckaeskey", 1); f.Set("totalsize", payload.Length); f.Set("rawtotalsize", bytes.Length);
                f.Set("rangestart", pos); f.Set("rangeend", end); f.Set("touser", recipient);
                f.Set("filekey", fileKey); f.Set("localname", Uri.EscapeDataString(name));
                f.Set("filedatamd5", Digest(block)); f.Set("blockmd5", f["filedatamd5"]);
                f.Set("filemd5", hash); f.Set("rawfilemd5", hash); f.Set("rawthumbmd5", Empty);
                f.Set("filedata", block);
                if (pos == 0 && thumb != null)
                {
                    var small = Transform(thumb, aesKey, true);
                    f.Set("hasthumb", 1); f.Set("thumbfiletype", 3); f.Set("thumbtotalsize", small.Length);
                    f.Set("rawthumbsize", thumb.Length); f.Set("thumbcrc", Checksum(thumb)); f.Set("encthumbcrc", Checksum(small));
                    f.Set("rawthumbmd5", Digest(thumb)); f.Set("thumbdata", small);
                    if (!video) { f.Set("file_format", 0); f.Set("mid_format", 0); }
                    if (standard != null)
                    {
                        var middle = Transform(standard, aesKey, true);
                        f.Set("imgwidth", width); f.Set("imgheight", height); f.Set("midimgrawsize", standard.Length);
                        f.Set("midimgtotalsize", middle.Length); f.Set("midimgchecksum", Checksum(middle));
                        f.Set("midimgmd5", Digest(standard)); f.Set("midimgdata", middle);
                    }
                }
                var reply = await Post(f, "/uploadv3", seq, ct).ConfigureAwait(false);
                Require((!reply.ContainsKey("rangestart") || reply.Number("rangestart") == pos) &&
                    (!reply.ContainsKey("rangeend") || reply.Number("rangeend") == end), "上传回执范围不符");
                byte[] rawId;
                if (reply.TryGetValue("fileid", out rawId))
                {
                    var value = Utf8.GetString(rawId);
                    Require(value.Length > 0 && value.Length <= 2048 && (fileId == null || value == fileId) &&
                        value.All(c => c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' ||
                            "-_@.+/=".IndexOf(c) >= 0), "上传回执文件标识不符");
                    fileId = value;
                }
                progress?.Report((int)((end + 1) * 95L / payload.Length));
            }
            Require(fileId != null, "上传无文件回执");
            return new MediaRef(kind, fileId, Hex(aesKey), bytes.Length, hash);
        }
    }
}
