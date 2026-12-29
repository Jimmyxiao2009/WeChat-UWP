using System;
using System.Linq;
using System.Collections.Generic;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    public enum HistoryFilter { All, Pictures, Files, Links, Voice, Cards }

    public sealed partial class ChatMessage
    {
        internal bool Matches(string query, HistoryFilter filter = HistoryFilter.All)
        {
            if (filter == HistoryFilter.Pictures && Type != 3 && Type != 43 && !IsSticker ||
                filter == HistoryFilter.Files && Subtype != 6 ||
                filter == HistoryFilter.Links && Card?.Link == null ||
                filter == HistoryFilter.Voice && Type != 34 ||
                filter == HistoryFilter.Cards && Card == null) return false;
            if (string.IsNullOrWhiteSpace(query)) return true;
            return (Preview?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
                (Description?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
                (Card?.Transcript?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0;
        }

        internal byte[] Archive(bool unread, bool includeInline)
        {
            var p = new Writer().Text(1, Peer, 512).UInt(2, ServerId).UInt(3, CreatedAt)
                .UInt(4, (uint)Type).Bytes(5, Utf8.GetBytes(Body)).UInt(6, Outgoing ? 1u : 0u)
                .UInt(7, unread ? 1u : 0u).UInt(8, Recalled ? 1u : 0u);
            p.UInt(12, LocalId);
            if (Sender != null) p.Text(9, Sender, 512);
            if (Sequence.HasValue) p.UInt(10, Sequence.Value);
            if (includeInline && InlineData?.Length > 0 && InlineData.Length <= 512 * 1024) p.Bytes(11, InlineData);
            return p.Build();
        }

        internal ChatMessage(string account, Proto archived)
        {
            Peer = Identity(archived.Text(1));
            ServerId = archived.UInt(2);
            CreatedAt = archived.UInt32(3);
            Type = archived.Int32(4);
            Body = archived.Text(5);
            Outgoing = archived.UInt(6) == 1;
            Recalled = archived.UInt(8) == 1;
            Sender = archived.Text(9);
            if (archived.Has(10)) Sequence = archived.UInt32(10);
            InlineData = archived.MaybeBytes(11);
            LocalId = (uint)(archived.Optional(12) ?? 0);
            Require(ServerId != 0 && Body != null && Utf8.GetByteCount(Body) <= 4194304 &&
                (Type == 10000 || (Outgoing ? Sender == account : Sender == Peer || Group(Peer))) &&
                (!Recalled || Type == 10000), "历史消息无效");
            if (Type != 10000) Identity(Sender);
            Project();
        }
    }

    public sealed partial class Contact
    {
        internal byte[] Archive()
        {
            var p = new Writer().Text(1, Id, 512);
            string[] fields = { Nickname, Remark, Alias, Country, Province, City, Signature, SmallAvatarUrl, LargeAvatarUrl };
            for (int i = 0; i < fields.Length; i++)
                if (fields[i] != null && fields[i].Length <= 4096) p.Bytes(i + 2, Utf8.GetBytes(fields[i]));
            if (Gender.HasValue) p.UInt(11, Gender.Value);
            if (BusinessType.HasValue) p.UInt(12, (uint)BusinessType.Value);
            if (Pinned.HasValue) p.UInt(13, Pinned.Value ? 1u : 0u);
            if (Muted.HasValue) p.UInt(14, Muted.Value ? 1u : 0u);
            if (Folded.HasValue) p.UInt(15, Folded.Value ? 1u : 0u);
            if (HasFlags) p.UInt(16, FlagMask).UInt(17, Flags);
            return p.Build();
        }

        internal Contact(byte[] archived)
        {
            var p = new Proto(archived);
            Id = Identity(p.Text(1));
            Nickname = p.Text(2); Remark = p.Text(3); Alias = p.Text(4);
            Country = p.Text(5); Province = p.Text(6); City = p.Text(7); Signature = p.Text(8);
            SmallAvatarUrl = p.Text(9); LargeAvatarUrl = p.Text(10);
            if (p.Has(11)) Gender = p.UInt32(11);
            if (p.Has(12)) { BusinessType = p.Int32(12); hasVerification = true; }
            if (p.Has(13)) Pinned = p.UInt(13) == 1;
            if (p.Has(14)) { Muted = p.UInt(14) == 1; hasRoomSetting = ChatMessage.Group(Id); }
            if (p.Has(15)) Folded = p.UInt(15) == 1;
            if (p.Has(16)) { HasFlags = true; FlagMask = p.UInt32(16); Flags = p.UInt32(17) & FlagMask; }
        }
    }

    public sealed partial class Mailbox
    {
        private long revision;
        private readonly Dictionary<string, Dictionary<string, string>> savedAliases =
            new Dictionary<string, Dictionary<string, string>>();

        internal string SavedAlias(string room, string sender)
        {
            lock (gate)
            {
                Dictionary<string, string> aliases;
                string value;
                return savedAliases.TryGetValue(room, out aliases) && aliases.TryGetValue(sender, out value) ? value : null;
            }
        }
        internal long Revision { get { lock (gate) return revision; } }
        internal bool HistoryLimited { get; private set; }
        internal bool NeedsContactFlags { get; private set; }
        public int MessageCount { get { lock (gate) return chats.Sum(c => c.Value.Messages.Count); } }

        public IReadOnlyList<ChatMessage> Search(string query, string peer = null,
            HistoryFilter filter = HistoryFilter.All, int limit = 100, int skip = 0)
        {
            if (limit < 1 || limit > 500 || skip < 0) throw new ArgumentOutOfRangeException();
            query = (query ?? "").Trim();
            lock (gate)
            {
                return chats.Where(x => peer == null || x.Key == peer)
                    .SelectMany(x => x.Value.Ordered()).Where(m => m.Matches(query, filter) ||
                        (!string.IsNullOrEmpty(query) && m.Matches("", filter) &&
                         SenderName(m).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0))
                    .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Sequence ?? 0)
                    .Skip(skip).Take(limit).ToList();
            }
        }

        public int Position(string peer, ulong id)
        {
            lock (gate)
            {
                ThreadState state;
                if (!chats.TryGetValue(peer, out state)) return -1;
                int n = 0;
                foreach (var message in state.Ordered())
                {
                    if (message.ServerId == id) return n;
                    n++;
                }
                return -1;
            }
        }

        // Save one bounded, consistent point in time. A cursor is never committed
        // separately from the messages it acknowledges. Do not cache raw protocol
        // replies, unhandled controls, contact write snapshots or login credentials.
        internal byte[] SaveHistory()
        {
            lock (gate)
            {
                var p = new Writer().UInt(1, 1).Text(2, Account, 512).Bytes(3, cursor);
                if (importingHistory) p.UInt(12, 1);
                int available = 13 * 1024 * 1024, cached = 0, inline = 0;
                var active = new HashSet<string>();
                foreach (var m in chats.Values.SelectMany(x => x.Ordered()).OrderByDescending(x => x.CreatedAt)
                    .ThenByDescending(x => x.Sequence ?? 0))
                {
                    if (cached >= 12000 || available < 96) break;
                    var state = chats[m.Peer];
                    bool withData = inline + (m.InlineData?.Length ?? 0) <= 2 * 1024 * 1024;
                    var raw = m.Archive(state.Unread.Contains(m.ServerId), withData);
                    if (raw.Length + 8 > available) continue;
                    p.Bytes(4, raw);
                    available -= raw.Length + 8;
                    if (withData) inline += m.InlineData?.Length ?? 0;
                    active.Add(m.Peer);
                    if (m.Sender != null) active.Add(m.Sender);
                    cached++;
                }
                HistoryLimited |= cached < MessageCount;
                p.UInt(7, HistoryLimited ? 1u : 0u);
                foreach (var row in chats.OrderByDescending(pair => pair.Value.Latest?.CreatedAt ?? 0).Take(12000))
                {
                    var state = row.Value;
                    if (!state.MarkedUnread && state.ClearThrough == 0 && state.Recalls.Count == 0 && state.ReceivedMarks.Count == 0)
                        continue;
                    var flags = new Writer().Text(1, row.Key, 512).UInt(2, state.ClearThrough).UInt(3, state.MarkedUnread ? 1u : 0u);
                    foreach (var recall in state.Recalls.Take(128))
                        flags.Child(4, new Writer().UInt(1, recall.Key).Bytes(2, Utf8.GetBytes(recall.Value)));
                    foreach (var mark in state.ReceivedMarks.Take(128)) flags.UInt(5, mark);
                    var data = flags.Build();
                    if (data.Length + 8 > available + 1048576) continue;
                    available -= data.Length + 8;
                    p.Bytes(5, data);
                }
                available += 2 * 1024 * 1024;
                int savedContacts = 0;
                foreach (var person in contacts.Values.OrderByDescending(x => active.Contains(x.Id) || x.Pinned == true ||
                    x.Folded == true || x.Starred == true || x.Blocked == true).Take(10000))
                {
                    var data = person.Archive();
                    if (data.Length + 8 > available) continue;
                    p.Bytes(6, data);
                    savedContacts++;
                    available -= data.Length + 8;
                }
                // Cursor version 2 includes relationship and privacy flags. An
                // older cache needs one full contact pass, even if names exist.
                if (savedContacts == contacts.Count) p.Bytes(9, contactCursor).UInt(10, 2);
                if (!NeedsContactFlags) p.UInt(11, 1);
                // Cache names only, never use an old membership list for permissions or mentions.
                available += 512 * 1024;
                foreach (var chat in chats.Where(x => active.Contains(x.Key) && ChatMessage.Group(x.Key)).Take(500))
                {
                    if (available < 1024) break;
                    var room = FindRoom(chat.Key);
                    var names = new Writer().Text(1, chat.Key, 512);
                    foreach (var id in chat.Value.Ordered().Where(x => !x.Outgoing && x.Sender != null)
                        .Select(x => x.Sender).Distinct().Take(500))
                    {
                        RoomMember member = null;
                        if (room != null) room.Members.TryGetValue(id, out member);
                        var label = Label(id, member?.RoomName, member?.Nickname, SavedAlias(chat.Key, id));
                        if (label == null || Utf8.GetByteCount(label) > 512) continue;
                        names.Child(2, new Writer().Text(1, id, 512).Text(2, label, 512));
                    }
                    var data = names.Build();
                    if (data.Length + 8 > available) continue;
                    p.Bytes(8, data);
                    available -= data.Length + 8;
                }
                return p.Build();
            }
        }

        internal static Mailbox RestoreHistory(string account, byte[] bytes)
        {
            var p = new Proto(bytes);
            Require(p.UInt(1) == 1 && p.Text(2) == account, "本机聊天记录与当前账号不符");
            var box = new Mailbox(account) { cursor = p.Bytes(3), HistoryLimited = p.Optional(7) == 1,
                importingHistory = p.Optional(12) == 1 };
            if (box.cursor.Length != 0) SyncPage.Merge(Empty, box.cursor, false);
            box.contactCursor = p.Optional(10) == 2 ? p.MaybeBytes(9) ?? Empty : Empty;
            SyncPage.CheckContactCursor(box.contactCursor);
            foreach (var raw in p.Items(6))
            {
                var person = new Contact(raw);
                box.contacts.Add(person.Id, person);
            }
            box.NeedsContactFlags = p.Optional(11) != 1 && box.contacts.Values.Any(c => !c.HasFlags);
            foreach (var raw in p.Items(8))
            {
                var group = new Proto(raw);
                var id = Identity(group.Text(1));
                Require(ChatMessage.Group(id), "群昵称无效");
                var names = new Dictionary<string, string>();
                foreach (var pair in group.Items(2))
                {
                    var entry = new Proto(pair);
                    names[Identity(entry.Text(1))] = entry.Text(2);
                }
                box.savedAliases[id] = names;
            }
            foreach (var raw in p.Items(5))
            {
                var s = new Proto(raw);
                var state = box.Get(Identity(s.Text(1)));
                state.ClearThrough = s.UInt32(2);
                state.MarkedUnread = s.UInt(3) == 1;
                foreach (var entry in s.Items(4))
                {
                    var pair = new Proto(entry);
                    state.Recalls.Add(pair.UInt(1), pair.Text(2) ?? "[消息已撤回]");
                }
                foreach (var key in s.Numbers(5)) state.ReceivedMarks.Add(key);
            }
            foreach (var raw in p.Items(4).Reverse())
            {
                var data = new Proto(raw);
                var message = new ChatMessage(account, data);
                var state = box.Get(message.Peer);
                Require(!state.Messages.ContainsKey(message.ServerId), "历史消息重复");
                state.Add(message, data.UInt(7) == 1);
            }
            return box;
        }
    }
}
