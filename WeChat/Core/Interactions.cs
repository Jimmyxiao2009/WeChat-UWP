using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    public sealed partial class Mailbox
    {
        internal bool Available(ChatMessage message)
        {
            if (message == null || message.Recalled || message.ServerId == 0) return false;
            lock (gate)
            {
                ThreadState state;
                ChatMessage current;
                return chats.TryGetValue(message.Peer, out state) && state.Messages.TryGetValue(message.ServerId, out current)
                    && current == message && !state.Recalls.ContainsKey(message.ServerId);
            }
        }

        internal void Revoke(ChatMessage message)
        {
            lock (gate)
            {
                Get(message.Peer).Recall(new Recall { ServerId = message.ServerId, Notice = "你撤回了一条消息。" });
                revision++;
            }
        }

        internal string PublicName(ChatMessage message)
        {
            RoomMember member = null;
            if (ChatMessage.Group(message.Peer)) FindRoom(message.Peer)?.Members.TryGetValue(message.Sender, out member);
            return Label(message.Sender, member?.RoomName, member?.Nickname, FindContact(message.Sender)?.Nickname) ?? "";
        }
    }

    public sealed partial class AccountClient
    {
        internal static bool CanQuote(ChatMessage m) => m != null && !m.Recalled &&
            new[] { 1, 3, 34, 42, 43, 47, 48, 49 }.Contains(m.Type) &&
            m.Subtype != 2000 && m.Subtype != 2001 && m.Subtype != 2002 &&
            !string.IsNullOrEmpty(m.Body) && Utf8.GetByteCount(m.Body) <= 128 * 1024 && m.CreatedAt > 0 &&
            m.CreatedAt <= int.MaxValue && m.Sender != null;

        internal async Task<ChatMessage> QuoteAsync(ChatMessage reference, OutgoingMessage reply, CancellationToken ct)
        {
            Require(CanQuote(reference) && Mail.Available(reference) && reply.Destination == reference.Peer &&
                !string.IsNullOrWhiteSpace(reply.Content) && Utf8.GetByteCount(reply.Content) <= 16384 &&
                reply.Type == 1, "引用的消息或回复无效");
            reply.Encode(Mail.Account);
            var quote = new XElement("refermsg", new XElement("type", reference.Type),
                new XElement("svrid", reference.ServerId),
                new XElement("fromusr", reference.Outgoing ? Mail.Account : reference.Peer),
                new XElement("chatusr", reference.Sender),
                new XElement("displayname", Mail.PublicName(reference)),
                new XElement("content", reference.Body), new XElement("createtime", reference.CreatedAt));
            var app = new XElement("appmsg", new XAttribute("appid", ""), new XAttribute("sdkver", 0),
                new XElement("title", reply.Content), new XElement("des", ""), new XElement("action", ""),
                new XElement("type", 57), new XElement("showtype", 0), new XElement("url", ""),
                new XElement("lowurl", ""), quote);
            var xml = app.ToString(SaveOptions.DisableFormatting) +
                new XElement("fromusername", Mail.Account).ToString(SaveOptions.DisableFormatting);
            return await SendAppWithSourceAsync(reply, 57, xml, ct).ConfigureAwait(false);
        }

        internal Task<ChatMessage> ShareAsync(OutgoingMessage link, string title, string description, CancellationToken ct)
        {
            var uri = MessageCard.WebLink(link.Content);
            Require(link.Source == null && link.Type == 1 && uri != null, "链接无效");
            title = MessageCard.Clean(title, 512) ?? uri.Host;
            var app = new XElement("appmsg", new XAttribute("appid", ""), new XAttribute("sdkver", 0),
                new XElement("title", title), new XElement("des", MessageCard.Clean(description, 2048) ?? ""),
                new XElement("action", "view"), new XElement("type", 5), new XElement("showtype", 0),
                new XElement("url", uri.AbsoluteUri), new XElement("lowurl", ""), new XElement("thumburl", ""),
                new XElement("sourceusername", ""), new XElement("sourcedisplayname", ""));
            var xml = app.ToString(SaveOptions.DisableFormatting) +
                new XElement("fromusername", Mail.Account).ToString(SaveOptions.DisableFormatting);
            return SendAppWithSourceAsync(link, 5, xml, ct);
        }

        private async Task<ChatMessage> SendAppWithSourceAsync(OutgoingMessage reply, uint subtype,
            string xml, CancellationToken ct)
        {
            var id = TaskId();
            var entry = new Writer().Text(1, Mail.Account, 256).Bytes(2, Empty).UInt(3, 0).Text(4, reply.Destination, 256)
                .UInt(5, subtype).Text(6, xml, 256 * 1024).UInt(7, reply.CreatedAt).Text(8, id, 128).UInt(10, 1);
            if (reply.Source != null) entry.Text(12, reply.Source, 65536);
            entry.Bytes(13, Empty).Bytes(14, Empty).Bytes(15, Empty);
            var req = new Writer().Bytes(1, transport.CreateBaseRequest()).Child(2, entry);
            if (subtype == 57) req.Bytes(5, Empty);
            req.UInt(9, 0).UInt(10, 0).UInt(11, 2);
            var p = new Proto(await Call(222, "sendappmsg", req.Build(), ct).ConfigureAwait(false));
            p.CheckStatus();
            p.UInt32(5); p.UInt32(7);
            Require(p.UInt(9) != 0 && p.Text(6) == id && (p.Text(3) ?? Mail.Account) == Mail.Account &&
                (p.Text(4) ?? reply.Destination) == reply.Destination, "卡片回执无法确认");
            return Mail.RecordMedia(new ChatMessage(Mail.Account, reply.Destination, p.UInt(9),
                reply.CreatedAt, 49, "<msg>" + xml + "</msg>") { LocalId = reply.ClientId });
        }

        internal bool CanRecall(ChatMessage m) => m != null && m.Outgoing && m.Sender == Mail.Account &&
            m.Type != 10000 && m.LocalId != 0 && m.CreatedAt <= Now && Now - m.CreatedAt < 120 && Mail.Available(m);

        internal async Task RecallAsync(ChatMessage m, CancellationToken ct)
        {
            Require(CanRecall(m), "只能撤回两分钟内自己发出的消息");
            var tag = m.Peer + "_" + m.CreatedAt + "_" + m.LocalId;
            var req = new Writer().Bytes(1, transport.CreateBaseRequest()).Text(2, tag, 1024)
                .UInt(3, m.LocalId).UInt(4, m.CreatedAt).UInt(5, 0).Text(6, Mail.Account, 256)
                .Text(7, m.Peer, 512).UInt(8, 0).UInt(9, m.ServerId);
            var p = new Proto(await Call(594, "revokemsg", req.Build(), ct).ConfigureAwait(false));
            p.CheckStatus();
            p.MaybeBytes(2); p.MaybeBytes(3);
            Mail.Revoke(m);
        }
    }
}
