using System;
using System.Collections.Generic;
using System.Linq;

namespace WeChat.Core
{
    public sealed class Conversation
    {
        public string Peer { get; }
        public ChatMessage Latest { get; }
        public int Unread { get; }
        public bool MarkedUnread { get; }

        internal Conversation(string peer, ChatMessage latest, int unread, bool markedUnread)
        {
            Peer = peer;
            Latest = latest;
            Unread = unread;
            MarkedUnread = markedUnread;
        }
    }

    // One account per mailbox. All mutable state is owned by this instance.
    public sealed partial class Mailbox
    {
        private sealed class ThreadState
        {
            internal readonly Dictionary<ulong, ChatMessage> Messages = new Dictionary<ulong, ChatMessage>();
            internal readonly Dictionary<ulong, string> Recalls = new Dictionary<ulong, string>();
            internal readonly HashSet<ulong> Unread = new HashSet<ulong>();
            internal uint ClearThrough;
            internal bool MarkedUnread;
            internal readonly HashSet<ulong> ReceivedMarks = new HashSet<ulong>();
            private readonly Dictionary<ulong, long> arrival = new Dictionary<ulong, long>();
            internal ChatMessage Latest;
            private uint localSequence;

            internal void Add(ChatMessage message, bool live)
            {
                ulong id = message.ServerId;
                ChatMessage existing;
                if (Messages.TryGetValue(id, out existing))
                {
                    // A server echo can complete an already acknowledged local send.
                    if (existing.Recalled || !existing.Outgoing || !message.Outgoing ||
                        existing.Sequence.HasValue || !message.Sequence.HasValue) return;
                    message.LocalId = existing.LocalId;
                    Messages[id] = message;
                    if (Latest == existing) Latest = null;
                    else if (!Newer(message, Latest)) return;
                }
                else
                {
                    string notice;
                    if (Recalls.TryGetValue(id, out notice)) message = new ChatMessage(message, notice);
                    if (message.LocalId == 0) message.LocalId = ++localSequence;
                    else if (message.LocalId < int.MaxValue) localSequence = Math.Max(localSequence, message.LocalId);
                    Messages.Add(id, message);
                    arrival.Add(id, arrival.Count);
                    if (live && !message.Outgoing && !message.Recalled && message.Type != 10000 && message.Subtype != 62 &&
                        message.CreatedAt > ClearThrough) Unread.Add(id);
                }
                if (Latest == null && Messages.Count > 1) Latest = Ordered().First();
                else if (Latest == null || Newer(message, Latest)) Latest = message;
            }

            // Server IDs are opaque. Use local arrival order to break exact ties.
            private bool Newer(ChatMessage a, ChatMessage b) =>
                a.CreatedAt > b.CreatedAt || a.CreatedAt == b.CreatedAt &&
                ((a.Sequence ?? 0) > (b.Sequence ?? 0) ||
                 (a.Sequence ?? 0) == (b.Sequence ?? 0) && arrival[a.ServerId] > arrival[b.ServerId]);

            internal IOrderedEnumerable<ChatMessage> Ordered() => Messages.Values
                .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Sequence ?? 0)
                .ThenByDescending(m => arrival[m.ServerId]);

            internal void Recall(Recall recall)
            {
                if (Recalls.ContainsKey(recall.ServerId)) return;
                Recalls.Add(recall.ServerId, recall.Notice);
                ChatMessage message;
                if (!Messages.TryGetValue(recall.ServerId, out message)) return;
                var replacement = new ChatMessage(message, recall.Notice);
                Messages[recall.ServerId] = replacement;
                Unread.Remove(recall.ServerId);
                if (Latest == message) Latest = replacement;
            }
        }

        private readonly object gate = new object();
        private readonly Dictionary<string, ThreadState> chats = new Dictionary<string, ThreadState>();
        private readonly Dictionary<string, Contact> contacts = new Dictionary<string, Contact>();
        // Room aliases are private to this account and this room. Keep full snapshots
        // bounded on phones, and never copy an alias into the global contact list.
        private readonly Dictionary<string, RoomRoster> rooms = new Dictionary<string, RoomRoster>();
        private readonly LinkedList<string> recentRooms = new LinkedList<string>();
        private readonly List<SyncCommand> pending = new List<SyncCommand>();
        private byte[] cursor = Proto.Empty, contactCursor = Proto.Empty;
        private bool importingHistory;
        internal bool ImportingHistory { get { lock (gate) return importingHistory; } }
        internal byte[] ContactCursor { get { lock (gate) return (byte[])contactCursor.Clone(); } }
        private int pendingBytes;

        public string Account { get; }
        public Mailbox(string account) { Account = Proto.Identity(account); }
        public byte[] Cursor { get { lock (gate) return (byte[])cursor.Clone(); } }
        public IReadOnlyList<SyncCommand> Pending { get { lock (gate) return pending.ToArray(); } }

        public Contact FindContact(string id)
        {
            lock (gate)
            {
                Contact value;
                contacts.TryGetValue(id, out value);
                return value;
            }
        }

        internal void CacheRoom(RoomRoster room)
        {
            lock (gate)
            {
                rooms[room.Id] = room;
                savedAliases.Remove(room.Id);
                revision++;
                recentRooms.Remove(room.Id);
                recentRooms.AddFirst(room.Id);
                while (rooms.Count > 24 || (rooms.Count > 1 && rooms.Values.Sum(r => r.Members.Count) > 12000))
                    ForgetRoom(recentRooms.Last.Value);
            }
        }

        private void ForgetRoom(string id)
        {
            if (rooms.Remove(id)) recentRooms.Remove(id);
        }

        public RoomRoster FindRoom(string id)
        {
            lock (gate)
            {
                RoomRoster room;
                rooms.TryGetValue(id, out room);
                return room;
            }
        }

        private static string Label(string id, params string[] candidates)
        {
            foreach (var value in candidates)
            {
                if (string.IsNullOrWhiteSpace(value)) continue;
                var name = value.Trim();
                if (name != id && !name.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase) &&
                    !ChatMessage.Group(name)) return name.Replace('\r', ' ').Replace('\n', ' ');
            }
            return null;
        }

        internal string MemberLabel(RoomRoster room, string sender)
        {
            RoomMember member = null;
            if (room != null) room.Members.TryGetValue(sender, out member);
            var person = FindContact(sender);
            return Label(sender, person?.Remark, member?.RoomName, member?.Nickname, person?.Nickname);
        }

        public string SenderName(ChatMessage message)
        {
            if (message.Type == 10000 || message.Sender == null) return "系统消息";
            if (message.Outgoing || message.Sender == Account) return "我";
            if (!ChatMessage.Group(message.Peer)) return PeerName(message.Sender);
            return MemberLabel(FindRoom(message.Peer), message.Sender) ?? SavedAlias(message.Peer, message.Sender) ?? "群成员";
        }

        public string PeerName(string id)
        {
            if (id == "filehelper") return "文件传输助手";
            var contact = FindContact(id);
            var name = Label(id, contact?.Remark, contact?.Nickname);
            if (!ChatMessage.Group(id)) return name ?? id;
            if (name != null) return name;
            var room = FindRoom(id);
            if (room == null) return "群聊";
            var names = room.Members.Keys.Where(k => k != Account).OrderBy(k => k, StringComparer.Ordinal)
                .Select(k => MemberLabel(room, k)).Where(n => n != null).Take(4).ToList();
            return names.Count == 0 ? "群聊" : string.Join("、", names.Take(3)) + (names.Count > 3 ? "…" : "");
        }

        public string Summary(ChatMessage message)
        {
            if (!ChatMessage.Group(message.Peer) || message.Type == 10000 || message.Outgoing)
                return message.Preview;
            return SenderName(message) + "：" + message.Preview;
        }

        internal int ContactCount { get { lock (gate) return contacts.Count; } }

        internal IReadOnlyList<Contact> EmptyPinnedOrFolded()
        {
            lock (gate)
                return contacts.Values.Where(c => (c.Pinned == true || c.Folded == true) &&
                    c.Id != Account && (!chats.ContainsKey(c.Id) || chats[c.Id].Latest == null))
                    .OrderByDescending(c => c.Pinned == true).ThenBy(c => c.DisplayName).ToList();
        }

        public IReadOnlyList<Contact> Contacts(string query = "")
        {
            lock (gate)
                return contacts.Values.Where(c => new[] { c.Id, c.Remark, c.Nickname, c.Alias }
                    .Any(s => s != null && s.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0))
                    .OrderBy(c => c.DisplayName).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();
        }

        public IReadOnlyList<Conversation> Conversations()
        {
            lock (gate)
                return chats.Where(c => c.Value.Latest != null)
                    .Select(c => new Conversation(c.Key, c.Value.Latest, c.Value.Unread.Count, c.Value.MarkedUnread))
                    .OrderByDescending(c => FindContact(c.Peer)?.Pinned == true)
                    .ThenByDescending(c => c.Latest.CreatedAt).ThenBy(c => c.Peer, StringComparer.Ordinal).ToList();
        }

        public IReadOnlyList<ChatMessage> History(string peer, int skip = 0, int limit = 50, string search = "")
        {
            if (skip < 0 || limit < 1 || limit > 500) throw new ArgumentOutOfRangeException();
            lock (gate)
            {
                ThreadState state;
                if (!chats.TryGetValue(peer, out state)) return new ChatMessage[0];
                return state.Ordered().Where(m => m.Matches(search))
                    .Skip(skip).Take(limit).ToList();
            }
        }

        public void MarkRead(string peer, uint through)
        {
            lock (gate)
            {
                var state = Get(Proto.Identity(peer));
                if (through > state.ClearThrough || state.MarkedUnread) revision++;
                if (through >= state.ClearThrough) state.MarkedUnread = false;
                state.ClearThrough = Math.Max(state.ClearThrough, through);
                state.Unread.RemoveWhere(id => state.Messages[id].CreatedAt <= state.ClearThrough);
            }
        }

        public void MarkUnread(string peer)
        {
            lock (gate) { Get(Proto.Identity(peer)).MarkedUnread = true; revision++; }
        }

        private void ApplyRead(ReadControl control)
        {
            var state = Get(control.Peer);
            if (control.Id != 0 && !state.ReceivedMarks.Add(control.Id)) return;
            if (control.Unread) state.MarkedUnread = true;
            else MarkRead(control.Peer, control.Through);
        }

        private ThreadState Get(string peer)
        {
            ThreadState state;
            if (!chats.TryGetValue(peer, out state)) chats.Add(peer, state = new ThreadState());
            return state;
        }

        internal void RecordSend(OutgoingMessage message, SendReceipt receipt)
        {
            if (!receipt.Accepted) return;
            lock (gate)
            {
                Get(message.Destination).Add(new ChatMessage(Account, message, receipt.ServerId.Value), false);
                revision++;
            }
        }

        internal void UpdateContact(Contact patch)
        {
            lock (gate) { contacts[patch.Id] = new Contact(patch, FindContact(patch.Id)); revision++; }
        }

        // Parse every command before mutating state. A malformed command leaves the
        // previous cursor and all chats intact. Unknown controls stay available for replay.
        public SyncPage Apply(byte[] response, byte[] expectedCursor, bool live = true, bool deferInvalid = false)
            => ApplyPage(response, expectedCursor, live, deferInvalid, false);

        internal SyncPage ApplyPage(byte[] response, byte[] expectedCursor, bool live, bool deferInvalid, bool replay,
            bool contactStream = false, byte[] contactRequestCursor = null)
        {
            // Manual refresh requests start from zero. Compare with the sent
            // position for progress, but preserve the last committed cursor on failure.
            var page = contactStream ? new SyncPage(new Proto(response), contactRequestCursor ?? expectedCursor) :
                new SyncPage(response, expectedCursor);
            var updates = new List<InboxChange>();
            var deferred = new List<SyncCommand>();
            foreach (var cmd in page.Commands)
            {
                int type = 0;
                try
                {
                    // Historical contacts and read markers must not override the current account state.
                    if (replay && cmd.Id != 5) continue;
                    switch (cmd.Id)
                    {
                        case 2: case 17:
                            var contact = new Contact(new Proto(cmd.Payload));
                            updates.Add(new InboxChange { Contact = contact });
                            break;
                        case 4:
                            var id = Contact.DeletedId(new Proto(cmd.Payload));
                            updates.Add(new InboxChange { Deleted = id });
                            break;
                        case 5:
                            var raw = new Proto(cmd.Payload);
                            type = raw.Int32(4);
                            if (type == 51)
                            {
                                if (replay) continue;
                                var control = ReadControl.TryParse(raw, Account);
                                if (control != null) updates.Add(new InboxChange { Read = control });
                                else deferred.Add(cmd);
                                break;
                            }
                            switch (type)
                            {
                                case 1: case 3: case 34: case 37: case 65: case 42: case 43: case 47: case 48:
                                case 49: case 50: case 64: case 66: case 67: case 10000: case 10002: break;
                                default: deferred.Add(cmd); continue;
                            }
                            var message = new ChatMessage(raw, Account);
                            if (type == 10002)
                            {
                                var root = ChatMessage.Xml(message.Body, 1024 * 1024, 20000);
                                if (message.StickerUpdate(root))
                                {
                                    // A notice only invalidates our reads. Never apply any
                                    // content, order or download address from a push.
                                    if (!replay) page.StickersChanged = true;
                                    break;
                                }
                                var recall = message.ParseRecall(raw, Account, root);
                                if (recall != null)
                                {
                                    page.Recalled++;
                                    updates.Add(new InboxChange { Recall = recall });
                                }
                                else
                                {
                                    var notice = message.Notice(root, this);
                                    if (notice == null)
                                    {
                                        page.OtherControls++;
                                        deferred.Add(cmd);
                                    }
                                    else
                                    {
                                        page.Notices++;
                                        updates.Add(new InboxChange { Message = notice });
                                    }
                                }
                            }
                            else
                            {
                                Proto.Require(message.ServerId != 0, "No server message ID");
                                page.Messages++;
                                updates.Add(new InboxChange { Message = message });
                            }
                            break;
                        default: deferred.Add(cmd); break;
                    }
                }
                catch (Exception e) when (deferInvalid && (e is System.Xml.XmlException ||
                    e is System.IO.InvalidDataException || e is System.Text.DecoderFallbackException))
                {
                    // Keep unrecognized payloads out of the projection. Never apply a partial control.
                    page.Failure(cmd.Id, type, e);
                    deferred.Add(cmd);
                }
            }
            lock (gate)
            {
                var position = contactStream ? contactCursor : cursor;
                if (!replay && !position.SequenceEqual(expectedCursor)) throw new InvalidOperationException("Stale sync page");
                // An initial or reset sync can span multiple launches. Only
                // the message stream can finish an outstanding history import.
                bool importing = !replay && !contactStream && (!live || importingHistory || page.Code != 0);
                foreach (var update in updates) ApplyChange(update, live && !replay && !importing, page);
                if (background != null && !position.SequenceEqual(page.Cursor))
                    background.Changes.AddRange(updates);
                page.Deferred = deferred.Count;
                if (replay)
                {
                    if (updates.Count > 0) revision++;
                    return page;
                }
                // A running client must not freeze after many unknown controls. Keep
                // a bounded in-memory diagnostic window without persisting payloads.
                pending.AddRange(deferred);
                pendingBytes += deferred.Sum(c => c.Payload.Length);
                int expired = 0;
                while (pendingBytes > Proto.MaxBytes || pending.Count - expired > 65536)
                    pendingBytes -= pending[expired++].Payload.Length;
                if (expired > 0) pending.RemoveRange(0, expired);
                if (updates.Count != 0 || !position.SequenceEqual(page.Cursor)) revision++;
                if (contactStream) contactCursor = (byte[])page.Cursor.Clone();
                else
                {
                    bool pendingImport = importing && page.More;
                    if (pendingImport != importingHistory) revision++;
                    importingHistory = pendingImport;
                    cursor = (byte[])page.Cursor.Clone();
                }
            }
            return page;
        }
    }
}
