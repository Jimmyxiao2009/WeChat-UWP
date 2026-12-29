using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    public sealed partial class Mailbox
    {
        internal void ImportBot(IEnumerable<ChatMessage> messages)
        {
            lock (gate)
            {
                foreach (var message in messages)
                {
                    Get(message.Peer).Add(message, false);
                    revision++;
                }
            }
        }
    }

    public sealed partial class AccountClient
    {
        private byte[] botPosition = Empty;
        private ulong typingPosition;
        private readonly Dictionary<string, byte[]> typingContacts = new Dictionary<string, byte[]>();

        internal async Task<int> SyncBotsAsync(CancellationToken ct)
        {
            await syncGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var seen = new HashSet<string> { Convert.ToBase64String(botPosition) };
                int count = 0;
                for (int i = 0; i < 32; i++)
                {
                    var p = await Exchange(3673, "bypsync", Request().UInt(2, 24).Bytes(3, botPosition).UInt(4, 3), ct)
                        .ConfigureAwait(false);
                    var cursor = p.Bytes(3);
                    bool more = p.Numbers(2).Contains(24UL);
                    Require(cursor.Length > 0 && cursor.Length <= 65536 && (!more || seen.Add(Convert.ToBase64String(cursor))),
                        "独立消息同步位置无效");
                    var messages = new List<ChatMessage>();
                    foreach (var row in p.Children(4, 2048))
                    {
                        if (row.Optional(2) != 1) continue;
                        var envelope = row.Child(3);
                        var destination = Identity(envelope.Text(2), 256);
                        if (!destination.EndsWith("@weclaw", StringComparison.Ordinal)) continue;
                        var raw = envelope.Child(1);
                        if (!new[] { 1, 3, 34, 42, 43, 47, 48, 49, 10000 }.Contains(raw.Int32(4))) continue;
                        var message = new ChatMessage(raw, Mail.Account);
                        Require(message.ServerId != 0 && destination == message.Peer, "独立消息会话不匹配");
                        messages.Add(message);
                    }
                    ct.ThrowIfCancellationRequested();
                    Mail.ImportBot(messages);
                    count += messages.Count;
                    botPosition = cursor;
                    if (!more) return count;
                }
                throw new System.IO.InvalidDataException("本次同步达到页数上限，请继续同步");
            }
            finally { syncGate.Release(); }
        }

        internal async Task<int> SyncTypingAsync(CancellationToken ct)
        {
            await syncGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var seen = new HashSet<ulong> { typingPosition };
                for (int i = 0; i < 32; i++)
                {
                    var basis = new Proto(transport.CreateBaseRequest()).ChangeNumbers(new Dictionary<int, ulong> { [6] = 1 });
                    var request = new Writer().Bytes(1, basis).UInt(2, typingPosition).UInt(3, 1);
                    var p = await Exchange(17849, "bypinfosynctypingcontactticket", request, ct).ConfigureAwait(false);
                    bool more = (p.Optional(2) ?? 0) != 0;
                    ulong next = p.Optional(3) ?? 0;
                    Require(!more || seen.Add(next), "输入状态同步未前进");
                    var updates = new Dictionary<string, byte[]>();
                    foreach (var item in p.Children(4, 4096))
                    {
                        string id = item.Limited(1, 512);
                        if (string.IsNullOrWhiteSpace(id)) continue;
                        var data = item.MaybeBytes(2) ?? Empty;
                        Require(data.Length <= 2048, "输入状态数据过大");
                        updates[Identity(id)] = data;
                    }
                    ct.ThrowIfCancellationRequested();
                    if ((p.Optional(5) ?? 0) != 0) typingContacts.Clear();
                    Require(typingContacts.Count + updates.Keys.Count(k => !typingContacts.ContainsKey(k)) <= 20000, "联系人过多");
                    foreach (var pair in updates)
                        if (pair.Value.Length == 0) typingContacts.Remove(pair.Key);
                        else typingContacts[pair.Key] = pair.Value;
                    typingPosition = next;
                    if (!more) return typingContacts.Count;
                }
                throw new System.IO.InvalidDataException("请继续同步输入状态");
            }
            finally { syncGate.Release(); }
        }

        private async Task<int> BotReadAsync(string peer, string id, bool unread, byte[] regular, CancellationToken ct)
        {
            var arg = new Proto(regular);
            var status = new Writer().UInt(2, unread ? 13u : arg.Has(8) ? 1u : 14u);
            if (arg.Has(8)) status.Bytes(3, arg.Bytes(8));
            var pack = new Writer().UInt(1, 51).Text(2, Mail.Account, 256).Text(3, peer, 256).Text(4, id, 256)
                .Text(7, peer, 256).Child(108, status);
            var raw = await Call(3862, "bypsend", Request().UInt(2, 24).Child(3, pack).Build(), ct).ConfigureAwait(false);
            return new Proto(raw).Child(1).Int32(1);
        }
    }
}
