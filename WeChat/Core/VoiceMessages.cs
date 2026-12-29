using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    public sealed partial class AccountClient
    {
        private static uint Now => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        private static string TaskId() => Guid.NewGuid().ToString("N");

        // Requires the server's strong message ID and a correlated receipt before
        // the local echo is displayed. Never replay a partially uploaded message.
        public async Task<ChatMessage> SendVoiceAsync(string peer, byte[] silk, int milliseconds,
            CancellationToken token, IProgress<int> progress = null, ChatMessage replyTo = null)
        {
            Identity(peer, 256);
            Require(silk != null && silk.Length >= 12 && silk.Length <= 456010 && silk[0] == 2 &&
                Utf8.GetString(silk, 1, 9) == "#!SILK_V3" && milliseconds > 0 && milliseconds <= 60000,
                "语音时长或格式错误");
            string id = TaskId();
            uint created = Now;
            ulong shortId = 0, server = 0;
            for (int offset = 0; offset < silk.Length; )
            {
                int size = Math.Min(32768, silk.Length - offset);
                var chunk = new byte[size];
                Buffer.BlockCopy(silk, offset, chunk, 0, size);
                bool last = offset + size == silk.Length;
                var req = new Writer().Text(1, Mail.Account, 512).Text(2, peer, 256).UInt(3, (uint)offset)
                    .UInt(4, (uint)size).Text(5, id, 128);
                if (shortId != 0) req.UInt(6, shortId);
                req.UInt(7, (uint)milliseconds).Buffer(8, chunk).UInt(9, last ? 1u : 0u)
                    .Bytes(10, transport.CreateBaseRequest()).UInt(11, 0).UInt(13, 4)
                    .UInt(15, 0).UInt(16, 0).UInt(17, created);
                if (offset == 0) req.Buffer(18, Utf8.GetBytes(id));
                req.Bytes(21, Empty);
                MediaOptions(req, 24, peer, replyTo);
                var reply = new Proto(await Call(127, "uploadvoice", req.Build(), token).ConfigureAwait(false));
                int status = reply.Child(10).Int32(1);
                if (status != 0) throw new ServiceException(status);
                var shortEcho = Narrow(reply.Optional(7) ?? 0);
                var echo = reply.Optional(12) ?? 0;
                Require((shortId == 0 || shortEcho == 0 || shortEcho == shortId) &&
                    (server == 0 || echo == 0 || echo == server), "语音分片回执不一致");
                if (shortEcho != 0) shortId = shortEcho;
                if (echo != 0) server = echo;
                if (!last) Require((reply.Optional(9) ?? 0) == 0, "语音提前结束");
                else
                {
                    foreach (int field in new[] { 3, 4, 5, 7, 8, 9 }) reply.UInt32(field);
                    Require(echo != 0 && new[] { 1, 2, 6 }.Count(k => reply.Text(k) == id) == 1, "语音回执无法确认");
                }
                offset += size;
                progress?.Report(offset * 100 / silk.Length);
            }
            string xml = new XElement("msg", new XElement("voicemsg",
                new XAttribute("voiceformat", 4), new XAttribute("length", silk.Length),
                new XAttribute("voicelength", milliseconds), new XAttribute("endflag", 1))).ToString(SaveOptions.DisableFormatting);
            return Mail.RecordMedia(new ChatMessage(Mail.Account, peer, server, created, 34, xml, silk));
        }

        public async Task<byte[]> DownloadVoiceAsync(ChatMessage message, CancellationToken token,
            IProgress<int> progress = null)
        {
            Require(message.Type == 34 && message.ServerId != 0 && message.Card != null && !message.Recalled,
                "无可用语音");
            var inline = message.InlineData;
            if (inline != null && inline.Length > 11 && inline.Length <= 4 * 1024 * 1024 &&
                (inline[0] == 2 || inline[0] == 35) && (message.Card.Size <= 0 || inline.Length >= message.Card.Size))
                return inline;
            long total = message.Card.Size;
            Require(total > 0 && total <= 4 * 1024 * 1024, "语音长度异常");
            using (var output = new MemoryStream())
            {
                int requests = 0, empty = 0;
                while (output.Length < total)
                {
                    Require(++requests <= 256, "语音分片过多");
                    uint offset = (uint)output.Length;
                    var req = new Writer().UInt(1, 0).UInt(2, offset).UInt(3, (uint)Math.Min(total - offset, 32768))
                        .Bytes(5, transport.CreateBaseRequest()).UInt(6, message.ServerId).Build();
                    var p = new Proto(await Call(128, "downloadvoice", req, token).ConfigureAwait(false));
                    int code = p.Child(9).Int32(1);
                    if (code != 0) throw new ServiceException(code);
                    var echo = p.Optional(11) ?? 0;
                    Require(p.Optional(10) != 1 && (echo == 0 || echo == message.ServerId) &&
                        (p.Optional(2) ?? offset) == offset, "收到不匹配的语音分片");
                    var chunk = p.MaybeBytes(7) == null ? Empty : p.Child(7).MaybeBytes(2) ?? Empty;
                    // Transcoded clips may end before the advertised byte length.
                    // Probe the same offset up to three times before accepting EOF.
                    if (chunk.Length == 0)
                    {
                        if (++empty < 3) continue;
                        Require(output.Length > 0, "未收到语音数据");
                        break;
                    }
                    empty = 0;
                    Require(output.Length + chunk.Length <= 4 * 1024 * 1024, "语音数据不可用");
                    output.Write(chunk, 0, chunk.Length);
                    progress?.Report((int)Math.Min(100, output.Length * 100 / total));
                }
                return output.ToArray();
            }
        }

        internal async Task<byte[]> DownloadAttachmentAsync(ChatMessage message, CancellationToken token,
            IProgress<int> progress = null)
        {
            var card = message.Card;
            Require(message.Type == 49 && message.ServerId != 0 && (message.Subtype == 6 || message.Subtype == 40)
                && card != null && !message.Recalled && Utf8.GetByteCount(card.AttachId) <= 2048 &&
                Utf8.GetByteCount(card.AppId) <= 512 && card.Size <= 1048576, "附件超出分片接口范围");
            uint total = (uint)card.Size;
            using (var output = new MemoryStream())
            {
                int requests = 0;
                do
                {
                    Require(++requests <= 128, "附件分片过多");
                    uint at = (uint)output.Length;
                    var req = new Writer().Bytes(1, transport.CreateBaseRequest()).Bytes(2, Utf8.GetBytes(card.AppId))
                        .UInt(3, card.SdkVersion).Bytes(4, Utf8.GetBytes(card.AttachId)).Text(5, message.Peer, 512)
                        .UInt(6, total).UInt(7, at).UInt(8, 0).UInt(11, (uint)message.Subtype).UInt(13, message.ServerId);
                    var p = new Proto(await Call(221, "downloadappattach", req.Build(), token).ConfigureAwait(false));
                    p.CheckStatus();
                    uint reported = p.UInt32(5);
                    var chunk = p.Unbuffer(8);
                    Require(reported > 0 && reported <= 1048576 && (total == 0 || total == reported)
                        && (p.Optional(6) ?? at) == at && (p.Optional(7) ?? (ulong)chunk.Length) == (ulong)chunk.Length
                        && chunk.Length > 0 && at + chunk.Length <= reported, "附件分片校验失败");
                    output.Write(chunk, 0, chunk.Length);
                    total = reported;
                    progress?.Report((int)(output.Length * 100 / total));
                } while (output.Length < total);
                return output.ToArray();
            }
        }
    }

    public sealed partial class Mailbox
    {
        internal ChatMessage RecordMedia(ChatMessage message)
        {
            Require(message.Sender == Account && message.Outgoing && message.ServerId != 0, "无效的媒体回执");
            lock (gate)
            {
                var state = Get(message.Peer);
                state.Add(message, false);
                revision++;
                return state.Messages[message.ServerId];
            }
        }
    }
}
