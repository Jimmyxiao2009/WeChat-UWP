using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    internal sealed class ChatReminder
    {
        internal string Id, Peer, Name, Text;
        internal ulong Message;
        internal uint At;
    }

    public sealed partial class AccountClient
    {
        internal async Task<string> DetectAsync(ChatMessage message, CancellationToken ct)
        {
            Require(Mail.Available(message) && message.Type == 1, "原消息已改变");
            var req = Request().Text(2, message.Body.Trim(), 16384).UInt(3, 1).UInt(5, 1);
            var p = await Exchange(15957, "/cgi-bin/spr-bin/textlangdetect", req, ct).ConfigureAwait(false);
            return p.Limited(3, 64) ?? "未知";
        }

        internal async Task<string> TranslateAsync(ChatMessage message, string target, CancellationToken ct)
        {
            Require(Mail.Available(message) && message.Type == 1 && !string.IsNullOrWhiteSpace(message.Body), "原消息已改变");
            uint id = OutgoingMessage.ComputeClientId(Guid.NewGuid().ToByteArray());
            var entry = new Writer().UInt(1, id).Text(2, message.Body, 16384);
            if (ChatMessage.Group(message.Peer)) entry.Text(3, message.Peer, 256);
            var req = Request().UInt(2, 1).Child(3, entry.UInt(4, 0)).Text(4, target, 16);
            var p = await Exchange(631, "gettranstext", req, ct).ConfigureAwait(false);
            var result = p.Child(3);
            var echo = p.Limited(4, 32);
            Require(result.UInt32(1) == id && (string.IsNullOrEmpty(echo) || echo == target), "翻译结果不匹配");
            if (result.Has(3) && result.Int32(3) != 0) throw new ServiceException(result.Int32(3));
            return result.Limited(2, 65536, true);
        }

        internal bool CanPat(ChatMessage m)
        {
            if (!Mail.Available(m) || m.Outgoing || m.CreatedAt == 0 || m.Sender == null || m.Sender == Mail.Account) return false;
            if (!ChatMessage.Group(m.Peer)) return m.Sender == m.Peer && Mail.FindContact(m.Peer)?.OrdinaryFriend == true;
            var room = Mail.FindRoom(m.Peer);
            return room != null && room.Members.ContainsKey(m.Sender) && room.Members.ContainsKey(Mail.Account);
        }

        internal async Task PatAsync(ChatMessage m, CancellationToken ct)
        {
            Require(CanPat(m), "请先刷新好友或群成员资料");
            var tag = m.Peer + "_" + m.CreatedAt + "_" + m.LocalId + "_" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var req = Request().Text(2, Mail.Account, 256).Text(3, m.Peer, 256).Text(4, m.Sender, 256)
                .Text(5, tag, 512).UInt(6, 0);
            var p = await Exchange(849, "sendpat", req, ct).ConfigureAwait(false);
            p.Limited(3, 65536);
            p.MaybeBytes(4);
            p.Optional(5);
            p.Optional(6);
        }

        internal async Task<int> RecallManyAsync(ChatMessage[] selected, CancellationToken ct)
        {
            var messages = selected.ToArray();
            Require(messages.Length > 0 && messages.Length <= 100 && messages.All(m => CanRecall(m) &&
                m.Peer == messages[0].Peer) && messages.Select(m => m.ServerId).Distinct().Count() == messages.Length,
                "请选择同一会话中两分钟内发出的消息");
            var req = Request().Text(2, Mail.Account, 256).Text(3, messages[0].Peer, 512)
                .UInt(4, (uint)messages.Length).UInt(5, Now);
            foreach (var m in messages) req.Child(6, new Writer().UInt(1, m.ServerId));
            var p = await Exchange(24609, "batchrevokemsg", req, ct).ConfigureAwait(false);
            var replies = p.Children(3, 200).ToLookup(item => item.UInt(2),
                item => item.Has(1) && item.Child(1).Int32(1) == 0);
            var confirmed = messages.Where(m => replies[m.ServerId].Count() == 1 && replies[m.ServerId].First()).ToArray();
            foreach (var m in confirmed) Mail.Revoke(m);
            return confirmed.Length;
        }

        internal async Task<string> RemindAsync(ChatMessage m, uint at, CancellationToken ct)
        {
            Require(Mail.Available(m) && at > Now, "原消息或提醒时间已失效");
            var body = new Writer().Text(1, m.Type == 1 ? m.Body : m.Preview, 4096).Text(3, m.Peer, 256).UInt(4, m.ServerId);
            var reminder = new Writer().Bytes(1, Empty).UInt(2, 1).UInt(3, at).UInt(4, 1).Child(5, body);
            var p = await Exchange(525, "setmsgremind", Request().UInt(2, 1).Child(3, reminder).UInt(4, 2), ct)
                .ConfigureAwait(false);
            return Identity(p.Limited(2, 256, true), 256);
        }

        internal async Task RemoveReminderAsync(string id, CancellationToken ct)
        {
            var entry = new Writer().Text(1, Identity(id, 256), 256);
            await Exchange(525, "setmsgremind", Request().UInt(2, 2).Child(3, entry).UInt(4, 2), ct).ConfigureAwait(false);
        }

        internal async Task<ChatReminder[]> RemindersAsync(CancellationToken ct)
        {
            var p = await Exchange(866, "getremind", Request(), ct).ConfigureAwait(false);
            var entries = new Dictionary<string, ChatReminder>();
            foreach (var row in p.Children(2, 1024))
            {
                if (row.Optional(4) != 1 || !row.Has(5)) continue;
                var data = row.Child(5);
                var item = new ChatReminder {
                    Id = Identity(row.Limited(1, 256, true), 256), At = row.UInt32(3),
                    Peer = Identity(data.Limited(3, 256, true), 256), Message = data.UInt(4),
                    Name = data.Limited(5, 1024), Text = data.Limited(1, 4096) ?? ""
                };
                Require(item.Message != 0 && item.At != 0 && !entries.ContainsKey(item.Id), "提醒编号无效");
                entries.Add(item.Id, item);
            }
            return entries.Values.OrderBy(r => r.At).ToArray();
        }
    }
}
