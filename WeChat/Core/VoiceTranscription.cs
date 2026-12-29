using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    public sealed partial class AccountClient
    {
        private static int VoiceChunk(Proto range, int fallback)
        {
            uint size = Narrow(range.Optional(3) ?? 0);
            return size > 0 && size <= 16384 ? (int)size : fallback;
        }

        private static string Transcript(Proto reply, int field)
        {
            var result = new Proto(reply.MaybeBytes(field) ?? Empty);
            return Narrow(result.Optional(2) ?? 0) == 0 ? null : (result.Limited(3, 65536) ?? "").Trim();
        }

        internal async Task<string> TranscribeAsync(ChatMessage m, CancellationToken token)
        {
            Require(Mail.Available(m) && m.Type == 34, "语音已失效");
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(90));
                var ct = timeout.Token;
                var audio = await DownloadVoiceAsync(m, ct).ConfigureAwait(false);
                bool silk = audio.Skip(audio[0] == 2 ? 1 : 0).Take(9).SequenceEqual(Utf8.GetBytes("#!SILK_V3"));
                Require(silk || audio.Take(6).SequenceEqual(Utf8.GetBytes("#!AMR\n")), "不支持的语音格式");
                uint codec = silk ? 6u : 5u, scene = ChatMessage.Group(m.Peer) ? 2u : 1u;
                var attr = new Writer().UInt(1, codec).UInt(2, codec).UInt(3, silk ? 16000u : 8000u).UInt(4, 16);
                string id = "wx_" + m.ServerId, from = m.Outgoing ? Mail.Account : m.Peer, to = m.Outgoing ? m.Peer : Mail.Account;
                Func<Writer> start = () =>
                {
                    Require(Mail.Available(m), "语音已失效");
                    return Request().Text(2, id, 256);
                };
                var req = start().UInt(3, (uint)audio.Length).UInt(4, m.LocalId).Child(5, attr)
                    .UInt(6, m.ServerId).UInt(7, scene).Text(8, from, 512).Text(9, to, 512);
                Proto reply;
                try { reply = await Exchange(546, "checkvoicetrans", req, ct).ConfigureAwait(false); }
                catch (ServiceException ex) when (ex.Code == -104) { return ""; }
                string text = Transcript(reply, 3);
                if (text != null) return text;
                if (reply.Optional(2) == 1)
                {
                    var range = new Proto(reply.MaybeBytes(4) ?? Empty);
                    uint offset = Narrow(range.Optional(2) ?? 0);
                    Require(offset < audio.Length, "语音起始位置错误");
                    int size = VoiceChunk(range, 16384), pieces = 0;
                    while (offset < audio.Length)
                    {
                        Require(++pieces <= 512, "语音分片过多");
                        int length = Math.Min(size, audio.Length - (int)offset);
                        var chunk = new byte[length];
                        Buffer.BlockCopy(audio, (int)offset, chunk, 0, length);
                        var context = new Writer().UInt(1, (uint)audio.Length).UInt(2, offset).UInt(3, (uint)length);
                        var upload = start().Child(3, attr).Child(4, context).Buffer(5, chunk).UInt(6, scene)
                            .Text(7, from, 512).Text(8, to, 512);
                        var ack = await Exchange(547, "uploadvoicefortrans", upload, ct).ConfigureAwait(false);
                        range = new Proto(ack.MaybeBytes(2) ?? Empty);
                        uint sent = offset + (uint)length, next = Narrow(range.Optional(2) ?? sent);
                        if (sent == audio.Length && next == 0 && (range.Optional(3) ?? 0) == 0) break;
                        Require(next > offset && next <= sent, "语音分片回执错误");
                        offset = next;
                        size = VoiceChunk(range, size);
                    }
                }
                for (int round = 0; round < 25; round++)
                {
                    var timing = new Proto(reply.MaybeBytes(round == 0 ? 5 : 3) ?? Empty);
                    uint delay = Narrow(timing.Optional(1) ?? 1);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(1u, Math.Min(5u, delay))), ct).ConfigureAwait(false);
                    try { reply = await Exchange(548, "getvoicetransres", start(), ct).ConfigureAwait(false); }
                    catch (ServiceException ex) when (ex.Code == -104) { return ""; }
                    text = Transcript(reply, 2);
                    if (text != null) return text;
                }
                throw new TimeoutException();
            }
        }
    }
}
