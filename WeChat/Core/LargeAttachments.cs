using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    using System.Security.Cryptography;

    internal sealed class FileSlot
    {
        internal string Token, Client;
        internal ulong Message;
        internal MediaRef Media;
    }

    internal sealed partial class CdnChannel
    {
        internal const int FileLimit = 64 * 1024 * 1024;

        internal static bool LargePath(string path, int sequence)
        {
            var parts = path.Split('/');
            uint account;
            return parts.Length == 6 && parts[0] == "" && parts[1] == "cdn" && uint.TryParse(parts[2], out account)
                && account != 0 && account.ToString() == parts[2] && sequence.ToString() == parts[3]
                && (parts[4] == "5" || parts[4] == "7") && new[] { "apply", "uploadblock", "fin", "complete" }.Contains(parts[5]);
        }

        private static byte[] Required(CdnFields reply, string name, int max)
        {
            byte[] value;
            Require(reply.TryGetValue(name, out value) && value.Length > 0 && value.Length <= max, "大文件回执缺失");
            return value;
        }

        internal async Task<MediaRef> LargeUpload(string peer, string extension, byte[] data, string digest,
            CancellationToken ct, IProgress<int> progress)
        {
            Require(data.Length > Limit - 17 && data.Length <= FileLimit && ticket.Front != 0, "大文件大小或路由无效");
            int seq = 0, kind = data.Length > Limit ? 7 : 5, total = (data.Length / 16 + 1) * 16;
            string fileKey = Hex(Random());
            ulong task = Math.Max(1UL, BitConverter.ToUInt64(Random(), 0));
            Func<string, CdnFields, Task<CdnFields>> send = async (phase, fields) =>
            {
                int current = ++seq;
                foreach (string key in new[] { "ipseq", "retrycnt", "lastretcode", "waitsec", "from", "appid",
                    "optype", "expectbizid", "expectappid", "expectoptype" }) fields.Set(key, 0);
                fields.Set("ver", ticket.Version); fields.Set("weixinnum", ticket.User); fields.Set("seq", current);
                fields.Set("nettype", 1); fields.Set("clientversion", ticket.ClientVersion); fields.Set("taskid", task);
                fields.Set("bizid", 1); fields.Set("filetype", kind); fields.Set("expectfiletype", kind);
                fields.Set("frontid", ticket.Front); fields.Set("authkey", ticket.Auth); fields.Set("clientostype", ticket.Os);
                fields.Set("filekey", fileKey); fields.Set("province", ticket.Province);
                fields.Set("city", ticket.City); fields.Set("isp", ticket.Isp);
                var path = "/cdn/" + ticket.User + "/" + current + "/" + kind + "/" + phase;
                var reply = await Post(fields, path, current, ct).ConfigureAwait(false);
                Require(reply.Number("seq") == current && reply.Number("ver") == ticket.Version, "大文件服务回执不匹配");
                return reply;
            };
            var apply = new CdnFields();
            foreach (string key in new[] { "apptype", "chatnum", "num" }) apply.Set(key, 1);
            foreach (string key in new[] { "reqtype", "prepare", "cpr_0", "format_0" }) apply.Set(key, 0);
            apply.Set("type", kind); apply.Set("type_0", kind); apply.Set("size_0", total); apply.Set("rawsize_0", data.Length);
            apply.Set("chatid", "@cdn2_" + Hex(Transform(Utf8.GetBytes(peer), Utf8.GetBytes("wxusrname2016cdn"), true, true)));
            apply.Set("rawfilemd5_0", digest);
            if (extension.Length > 0) apply.Set("ext_0", extension);
            var start = await send("apply", apply).ConfigureAwait(false);
            int size = checked((int)start.Number("blocksize_0"));
            Require(start.Number("hit") == 0 && start.Number("type") == kind && start.Number("num") == 1 &&
                start.Number("type_0") == kind && start.Number("fin_0") == 0 && (size == 524288 || size == 1048576),
                "不支持此大文件上传方式");
            var info = Required(start, "upinfo_0", 65536);
            var finish = new CdnFields();
            finish.Set("upinfo", info);
            int blocks = 0;
            byte[] aesKey = Random();
            using (var aes = Aes.Create())
            {
                aes.Mode = CipherMode.ECB;
                aes.Padding = PaddingMode.PKCS7;
                using (var encoder = aes.CreateEncryptor(aesKey, aesKey))
                for (int offset = 0; offset < total; offset += size)
                {
                    ct.ThrowIfCancellationRequested();
                    byte[] chunk;
                    if (offset + size >= total) chunk = encoder.TransformFinalBlock(data, offset, data.Length - offset);
                    else
                    {
                        chunk = new byte[size];
                        Require(encoder.TransformBlock(data, offset, size, chunk, 0) == size, "文件分片长度错误");
                    }
                    var bitmap = new byte[(blocks / 128 + 1) * 16];
                    for (int j = 0; j < blocks; j++) bitmap[j / 8] |= (byte)(1 << (j % 8));
                    var block = new CdnFields();
                    block.Set("alreadyupsize", offset); block.Set("alreadyupbit", bitmap);
                    block.Set("upinfo", info); block.Set("offset", offset); block.Set("blockmd5", Digest(chunk));
                    block.Set("blockdata", chunk);
                    var ack = await send("uploadblock", block).ConfigureAwait(false);
                    Require(ack.Number("offset") == offset && ack.Number("fin") == 0, "文件分片回执错误");
                    finish.Set("etag_" + blocks++, Required(ack, "etag", 8192));
                    progress?.Report((int)((offset + chunk.Length) * 94L / total));
                }
            }
            finish.Set("blocksum", blocks);
            var done = await send("fin", finish).ConfigureAwait(false);
            var complete = new CdnFields();
            complete.Set("type", kind); complete.Set("num", 1);
            complete.Set("upinfo_0", Required(done, "upinfo", 65536));
            var final = await send("complete", complete).ConfigureAwait(false);
            var fileId = Identity(Utf8.GetString(Required(final, "fileid", 2048)), 2048);
            return new MediaRef(kind, fileId, Hex(aesKey), data.Length, digest);
        }
    }

    public sealed partial class AccountClient
    {
        private async Task<FileSlot> UploadLargeAsync(string peer, string name, byte[] data, uint time,
            ICdnTransport http, CancellationToken ct, IProgress<int> progress)
        {
            Require(data.Length <= CdnChannel.FileLimit && !string.IsNullOrWhiteSpace(name) && name != "." && name != ".."
                && !name.Any(char.IsControl) && !name.Contains("/") && !name.Contains("\\") && Utf8.GetByteCount(name) <= 255,
                "文件过大或文件名无效");
            var basis = transport.CreateBaseRequest();
            var raw = await Call(379, "getcdndns", new Writer().Bytes(1, basis).Build(), ct).ConfigureAwait(false);
            using (var config = CdnTicket.Resolve(raw, basis, true, 1, 7, 1))
            {
                string digest = CdnChannel.Digest(data), ext = System.IO.Path.GetExtension(name).TrimStart('.');
                string task = peer + "_" + time + "_" + Math.Max(1u, BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(), 0));
                var info = new Writer().Text(1, name, 255).Bytes(2, Utf8.GetBytes(ext)).Text(3, digest, 32).UInt(4, (uint)data.Length);
                var req = Request().Text(2, peer, 256).Text(3, task, 1024).UInt(4, 1).Child(5, info).UInt(7, 0).UInt(12, 0);
                var slot = await Exchange(6691, "sendfileuploadmsg", req, ct).ConfigureAwait(false);
                string token = slot.Limited(2, 16384, true);
                ulong message = slot.UInt(3);
                Require(message != 0 && token.StartsWith("v1_", StringComparison.Ordinal) && !token.Any(char.IsWhiteSpace)
                    && Convert.FromBase64String(token.Substring(3)).Length > 0, "文件上传占位回执无效");
                var uploaded = await new CdnChannel(config, http).LargeUpload(peer, ext, data, digest, ct, progress).ConfigureAwait(false);
                return new FileSlot { Token = token, Client = task + "_xwechat_1", Message = message, Media = uploaded };
            }
        }
    }
}
