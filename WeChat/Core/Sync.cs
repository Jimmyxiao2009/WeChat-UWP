using System;
using System.Collections.Generic;
using System.Linq;

namespace WeChat.Core
{
    public sealed class SyncCommand
    {
        public int Id { get; }
        public byte[] Payload { get; }

        internal SyncCommand(byte[] raw)
        {
            var item = new Proto(raw);
            Id = item.Int32(1);
            Payload = item.Unbuffer(2);
        }
    }

    public sealed class SyncPage
    {
        public int Code { get; }
        public uint Flags { get; }
        public bool More { get; }
        public int Deferred { get; internal set; }
        public int Invalid { get; internal set; }
        public int ComplexXml { get; internal set; }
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
            var sent = previous.Length == 0 ? new byte[] { 0 } : previous;
            More = (Flags & 7) != 0 && !incoming.SequenceEqual(sent);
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
