using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    // Persist projected changes only. No wire replies, login state, contact
    // write snapshots or unhandled controls go in the handoff between processes.
    internal sealed class InboxChange
    {
        internal Contact Contact;
        internal string Deleted;
        internal ReadControl Read;
        internal Recall Recall;
        internal ChatMessage Message;

        internal byte[] Save()
        {
            var w = new Writer();
            if (Contact != null) w.Bytes(1, Contact.Archive());
            else if (Deleted != null) w.Text(2, Deleted, 512);
            else if (Read != null) w.Child(3, new Writer().Text(1, Read.Peer, 512).UInt(2, Read.Id)
                .UInt(3, Read.Through).UInt(4, Read.Unread ? 1u : 0u));
            else if (Recall != null) w.Child(4, new Writer().Text(1, Recall.Peer, 512)
                .UInt(2, Recall.ServerId).Text(3, Recall.Notice, 16384));
            else w.Bytes(5, Message.Archive(false, true));
            return w.Build();
        }

        internal static InboxChange Load(string account, byte[] bytes)
        {
            var p = new Proto(bytes);
            Require(Enumerable.Range(1, 5).Count(p.Has) == 1, "后台增量类型无效");
            if (p.Has(1)) return new InboxChange { Contact = new Contact(p.Bytes(1)) };
            if (p.Has(2)) return new InboxChange { Deleted = Identity(p.Text(2)) };
            if (p.Has(3))
            {
                var r = p.Child(3);
                return new InboxChange { Read = new ReadControl { Peer = Identity(r.Text(1)),
                    Id = r.UInt(2), Through = r.UInt32(3), Unread = r.UInt(4) == 1 } };
            }
            if (p.Has(4))
            {
                var r = p.Child(4);
                Require(r.UInt(2) != 0 && !string.IsNullOrEmpty(r.Text(3)), "后台撤回记录无效");
                return new InboxChange { Recall = new Recall { Peer = Identity(r.Text(1)),
                    ServerId = r.UInt(2), Notice = r.Text(3) } };
            }
            // Local IDs belong to the destination mailbox, never the worker.
            return new InboxChange { Message = new ChatMessage(account, p.Child(5)) { LocalId = 0 } };
        }
    }

    internal sealed class BackgroundBatch
    {
        internal const int MaxSize = 4 * 1024 * 1024;
        internal readonly List<InboxChange> Changes = new List<InboxChange>();
        internal byte[] Snapshot, Anchor, Position;

        internal byte[] Save(string account)
        {
            Require(Changes.Count <= 4096 && Snapshot.Length <= 2 * 1024 * 1024, "后台增量已满");
            var data = new Writer().UInt(1, 1).Text(2, account, 512).Bytes(3, Anchor)
                .Bytes(4, Snapshot).Bytes(6, Position);
            int size = Snapshot.Length;
            foreach (var change in Changes)
            {
                byte[] value = change.Save();
                size += value.Length + 8;
                Require(size <= MaxSize, "后台增量已满");
                data.Bytes(5, value);
            }
            var bytes = data.Build();
            Require(bytes.Length <= MaxSize, "后台增量已满");
            return bytes;
        }

        internal static BackgroundBatch Load(string account, byte[] raw)
        {
            Require(raw.Length <= MaxSize, "后台增量过大");
            var p = new Proto(raw);
            Require(p.UInt(1) == 1 && p.Text(2) == account, "后台账号不匹配");
            var batch = new BackgroundBatch { Anchor = p.Bytes(3), Position = p.Bytes(6),
                Snapshot = p.Bytes(4) };
            Require(batch.Anchor.Length > 0 && batch.Position.Length > 0, "后台同步位置无效");
            SyncPage.Merge(Empty, batch.Anchor, false);
            SyncPage.Merge(Empty, batch.Position, false);
            foreach (var change in p.Items(5))
            {
                Require(batch.Changes.Count < 4096, "后台消息过多");
                batch.Changes.Add(InboxChange.Load(account, change));
            }
            return batch;
        }
    }

    public sealed partial class ChatMessage
    {
        // Minimal placeholders allow the worker to process recalls and read
        // boundaries without loading or parsing the user's message history.
        internal ChatMessage(string peer, ulong id, uint time)
        {
            Peer = Sender = peer;
            CreatedAt = time;
            ServerId = id;
            Type = 1;
            Body = Preview = "";
        }
    }

    public sealed partial class Mailbox
    {
        private BackgroundBatch background;

        private void ApplyChange(InboxChange change, bool live, SyncPage page)
        {
            if (change.Contact != null) UpdateContact(change.Contact);
            else if (change.Deleted != null)
            {
                contacts.Remove(change.Deleted);
                savedAliases.Remove(change.Deleted);
                ForgetRoom(change.Deleted);
            }
            else if (change.Read != null) ApplyRead(change.Read);
            else if (change.Recall != null) Get(change.Recall.Peer).Recall(change.Recall);
            else
            {
                var message = change.Message;
                var state = Get(message.Peer);
                bool fresh = live && !state.Messages.ContainsKey(message.ServerId);
                state.Add(message, live && message.Sender != Account);
                if (fresh && state.Unread.Contains(message.ServerId)) page?.Arrivals.Add(message);
            }
        }

        // A checkpoint carries the same cursor as an already committed history
        // file. Keep only recent IDs, unread timestamps and notification flags.
        internal byte[] BackgroundCheckpoint()
        {
            lock (gate)
            {
                Require(cursor.Length != 0 && !importingHistory && background == null, "请先同步消息");
                var data = new Writer();
                int remaining = 12000;
                foreach (var row in chats.OrderByDescending(x => x.Value.Latest?.CreatedAt ?? 0).Take(12000))
                {
                    var s = row.Value;
                    var t = new Writer().Text(1, row.Key, 512).UInt(2, s.ClearThrough).UInt(3, s.MarkedUnread ? 1u : 0u);
                    // Keep every counted unread before using the remaining
                    // budget for recent read IDs used in duplicate detection.
                    foreach (var m in s.Ordered().OrderByDescending(m => s.Unread.Contains(m.ServerId))
                        .Take(Math.Min(remaining, Math.Max(64, s.Unread.Count))))
                    {
                        if (s.Unread.Contains(m.ServerId))
                            t.Child(4, new Writer().UInt(1, m.ServerId).UInt(2, m.CreatedAt));
                        else t.UInt(5, m.ServerId);
                        remaining--;
                    }
                    foreach (var id in s.Recalls.Keys.Take(128)) t.UInt(6, id);
                    foreach (var id in s.ReceivedMarks.Take(128)) t.UInt(7, id);
                    data.Child(1, t);
                }
                foreach (var c in contacts.Values.Where(x => Silent(x.Id)))
                {
                    var flags = new Writer().Text(1, c.Id, 512);
                    if (c.Muted == true) flags.UInt(14, 1);
                    if (c.Folded == true) flags.UInt(15, 1);
                    if (c.Blocked == true) flags.UInt(16, c.FlagMask).UInt(17, c.Flags);
                    data.Child(2, flags);
                }
                return new BackgroundBatch { Anchor = cursor, Position = cursor, Snapshot = data.Build() }.Save(Account);
            }
        }

        internal static Mailbox OpenBackground(string account, byte[] raw)
        {
            var batch = BackgroundBatch.Load(account, raw);
            var box = new Mailbox(account) { cursor = batch.Anchor };
            var data = new Proto(batch.Snapshot);
            foreach (var entry in data.Items(1))
            {
                var t = new Proto(entry);
                string peer = Identity(t.Text(1));
                var s = box.Get(peer);
                s.ClearThrough = t.UInt32(2);
                s.MarkedUnread = t.UInt(3) == 1;
                foreach (var item in t.Items(4))
                {
                    var m = new Proto(item);
                    s.Add(new ChatMessage(peer, m.UInt(1), m.UInt32(2)), true);
                }
                foreach (var id in t.Numbers(5)) s.Add(new ChatMessage(peer, id, 0), false);
                foreach (var id in t.Numbers(6)) s.Recalls[id] = "[消息已撤回]";
                foreach (var id in t.Numbers(7)) s.ReceivedMarks.Add(id);
            }
            foreach (var item in data.Items(2))
            {
                var c = new Contact(item);
                box.contacts.Add(c.Id, c);
            }
            box.MergeBackground(batch);
            box.background = batch;
            return box;
        }

        internal byte[] SaveBackground()
        {
            lock (gate)
            {
                background.Position = cursor;
                return background.Save(Account);
            }
        }

        internal bool MergeBackground(byte[] bytes) => MergeBackground(BackgroundBatch.Load(Account, bytes));

        private bool MergeBackground(BackgroundBatch batch)
        {
            lock (gate)
            {
                if (importingHistory || !cursor.SequenceEqual(batch.Anchor) || cursor.SequenceEqual(batch.Position)) return false;
                foreach (var change in batch.Changes) ApplyChange(change, true, null);
                cursor = batch.Position;
                revision++;
                return true;
            }
        }
    }
}
