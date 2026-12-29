using System;
using System.Collections.Generic;
using System.Linq;

namespace WeChat.Core
{
    public sealed class SyncCommand
    {
        public int Id { get; }
        public byte[] Payload { get; }

        internal SyncCommand(byte[] raw, bool contact = false)
        {
            var item = new Proto(raw);
            Id = item.Int32(1);
            Payload = contact ? item.Bytes(2) : item.Unbuffer(2);
        }
    }

    public sealed class SyncPage
    {
        internal bool ContactStream { get; }
        public int Code { get; }
        public uint Flags { get; }
        public bool More { get; }
        public int Deferred { get; internal set; }
        public int Invalid { get; internal set; }
        public int ComplexXml { get; internal set; }
        internal bool StickersChanged;
        internal readonly List<ChatMessage> Arrivals = new List<ChatMessage>();
        internal int Messages, Notices, Recalled, OtherControls;
        private readonly SortedDictionary<string, int> issues = new SortedDictionary<string, int>();
        internal string Issues => string.Join(", ", issues.Select(p => p.Key + "×" + p.Value));
        internal void Failure(int command, int messageType, Exception error)
        {
            Invalid++;
            // Only protocol numbers and fixed local labels. Do not include XML,
            // server strings, contact IDs, exception text, or actual message IDs.
            string category = error is System.Xml.XmlException ? "xml" :
                error is System.Text.DecoderFallbackException ? "utf8" : "structure";
            if (error.Message == "XML too complex") { ComplexXml++; category = "limit"; }
            if (error.Message == "Missing group sender" || error.Message == "Nested group sender") category = "sender";
            if (error.Message == "No server message ID") category = "identity";
            string key = (command == 5 ? "m" + messageType : "c" + command) + "-" + category;
            int count;
            issues.TryGetValue(key, out count);
            if (issues.Count < 16 || count > 0) issues[key] = count + 1;
        }
        public byte[] Cursor { get; }
        public IReadOnlyList<SyncCommand> Commands { get; }

        internal static byte[] Request(byte[] cursor, string deviceType, uint scene)
        {
            if (scene != 6 && scene != 7) throw new ArgumentOutOfRangeException(nameof(scene));
            Proto.Require(cursor.Length <= 65536, "Cursor too large");
            return new Writer().Child(1, new Writer().UInt(1, 0)).UInt(2, 7)
                .Buffer(3, cursor.Length == 0 ? new byte[] { 0 } : cursor)
                .UInt(4, scene).Text(5, deviceType, 1024).UInt(9, 0).Build();
        }

        internal static void CheckContactCursor(byte[] position)
        {
            Proto.Require(position != null && position.Length <= 65536, "联系人同步位置过长");
            var seen = new HashSet<uint>();
            foreach (var raw in new Proto(position).Items(1))
            {
                var pair = new Proto(raw);
                Proto.Require(seen.Add(pair.UInt32(1)) && seen.Count <= 256, "联系人同步位置重复");
                pair.UInt(2);
            }
        }

        internal SyncPage(Proto response, byte[] previous)
        {
            ContactStream = true;
            response.CheckStatus();
            Cursor = response.Bytes(3);
            CheckContactCursor(Cursor);
            var flags = response.Numbers(2).Take(65).ToList();
            Proto.Require(flags.Count <= 64, "联系人同步标记超限");
            More = flags.Any(n => n != 0);
            Proto.Require(!More || !Cursor.SequenceEqual(previous), "联系人同步位置没有变化");
            var contacts = response.Items(4).Take(10001).Select(item => new SyncCommand(item, true)).ToList();
            Proto.Require(contacts.Count <= 10000 && !contacts.Any(c => c.Id == 5), "联系人同步返回无效指令");
            Commands = contacts.AsReadOnly();
        }

        internal SyncPage(byte[] raw, byte[] previous)
        {
            var p = new Proto(raw);
            Code = p.Int32(1);
            if (Code != 0 && Code != -2006) throw new ServiceException(Code);
            var list = p.Child(2);
            Flags = p.UInt32(3);
            var incoming = p.Unbuffer(4);
            var commands = list.Items(2).Select(item => new SyncCommand(item)).ToList();
            Proto.Require(list.UInt(1) == (ulong)commands.Count, "Sync count mismatch");
            Commands = commands.AsReadOnly();
            Cursor = Merge(previous, incoming, Code == -2006);
            More = (Flags & 7) != 0 && !Cursor.SequenceEqual(previous);
        }

        private static IEnumerable<KeyValuePair<uint, uint>> Entries(byte[] cursor)
        {
            var p = new Proto(cursor);
            p.UInt32(1);
            foreach (var bytes in p.Items(2))
            {
                var entry = new Proto(bytes);
                yield return new KeyValuePair<uint, uint>(entry.UInt32(1), entry.UInt32(2));
            }
        }

        internal static byte[] Merge(byte[] prior, byte[] incoming, bool reset)
        {
            Proto.Require(incoming.Length <= 65536 && prior.Length <= 65536, "Cursor too large");
            if (incoming.Length == 0) return reset ? Proto.Empty : prior;
            var entries = Entries(incoming).ToList();
            if (reset || prior.Length == 0) return incoming;
            var merged = new SortedDictionary<uint, uint>();
            foreach (var pair in Entries(prior))
                if (!merged.ContainsKey(pair.Key)) merged.Add(pair.Key, pair.Value);
            foreach (var pair in entries)
            {
                uint old;
                merged.TryGetValue(pair.Key, out old);
                merged[pair.Key] = Math.Max(old, pair.Value);
            }
            var result = new Writer().UInt(1, (ulong)merged.Count);
            foreach (var pair in merged)
                result.Child(2, new Writer().UInt(1, pair.Key).UInt(2, pair.Value));
            var bytes = result.Build();
            Proto.Require(bytes.Length <= 65536, "Merged cursor too large");
            return bytes;
        }
    }
}
