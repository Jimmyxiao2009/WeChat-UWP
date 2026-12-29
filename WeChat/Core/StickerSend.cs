using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    public sealed partial class AccountClient
    {
        internal static int StickerFormat(byte[] bytes)
        {
            Require(bytes != null && bytes.Length >= 12 && bytes.Length <= MessageCard.StickerLimit,
                "表情大小须在 16 MB 以内");
            if (bytes.Take(8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10})) return 1;
            if (bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff) return 5;
            Require(bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == '8' &&
                (bytes[4] == '7' || bytes[4] == '9') && bytes[5] == 'a', "请选择 GIF、PNG 或 JPEG 表情");
            return 2;
        }

        // One empty probe and only the requested continuations. A failure can
        // mean the send already committed, so don't retry an ambiguous request.
        internal async Task<ChatMessage> SendStickerAsync(string peer, byte[] bytes, byte[] poster, CancellationToken ct,
            IProgress<int> progress = null, bool verifiedOnline = false, ChatMessage reply = null)
        {
            ct.ThrowIfCancellationRequested();
            Identity(peer, 256);
            int format = verifiedOnline && StickerArchive.IsWxgf(bytes) ? 2 : StickerFormat(bytes);
            Require(poster?.Length > 0 && poster.Length <= 512 * 1024, "表情缩略图无效");
            string id = CdnChannel.Digest(bytes), tag = TaskId();
            int offset = 0;
            uint created = Now;
            const int block = 8192;
            int limit = 8 + 2 * ((bytes.Length + block - 1) / block);
            for (int i = 0; i < limit; i++)
            {
                ct.ThrowIfCancellationRequested();
                int count = i == 0 ? 0 : Math.Min(bytes.Length - offset, block);
                byte[] part = new byte[count];
                if (count != 0) Buffer.BlockCopy(bytes, offset, part, 0, count);
                var item = new Writer().Text(1, id, 32).UInt(2, (uint)offset).UInt(3, (uint)bytes.Length)
                    .Buffer(4, part).UInt(5, (uint)format).Text(6, peer, 256)
                    .Text(7, "<gameext type=\"0\" content=\"0\" ></gameext>", 128).Text(9, tag, 128);
                MediaOptions(item, 16, peer, reply);
                var req = new Writer().Bytes(1, transport.CreateBaseRequest()).UInt(2, 1).Child(3, item);
                var response = new Proto(await Call(175, "sendemoji", req.Build(), ct).ConfigureAwait(false));
                response.CheckStatus();
                Require(response.UInt(2) == 1, "表情回执数量不符");
                var receipt = response.Child(3);
                int code = receipt.Int32(1);
                if (code != 0) throw new ServiceException(code);
                uint next = receipt.UInt32(2);
                receipt.UInt32(5);
                Require(receipt.UInt32(3) == bytes.Length && string.Equals(receipt.Text(4), id,
                    StringComparison.OrdinalIgnoreCase) && next <= bytes.Length &&
                    (i == 0 || next > offset && next <= offset + count), "表情回执与发送内容不符");
                offset = (int)next;
                progress?.Report((int)(offset * 100L / bytes.Length));
                if (offset != bytes.Length) continue;
                var server = receipt.UInt(6);
                Require(server != 0, "缺少表情消息回执");
                var xml = new XElement("msg", new XElement("emoji", new XAttribute("type", format),
                    new XAttribute("md5", id), new XAttribute("len", bytes.Length)));
                return Mail.RecordMedia(new ChatMessage(Mail.Account, peer, server, created, 47,
                    xml.ToString(SaveOptions.DisableFormatting), poster));
            }
            throw new System.IO.InvalidDataException("表情上传未完成");
        }
    }
}
