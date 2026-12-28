using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace WeChat.Core
{
    public struct MentionSpan
    {
        public int Start { get; }
        public int End { get; }
        public int Index { get; }

        public MentionSpan(int start, int end, int index)
        {
            Start = start;
            End = end;
            Index = index;
        }
    }

    public sealed class OutgoingMessage
    {
        public string Destination { get; }
        public string Content { get; }
        public uint Type { get; }
        public uint CreatedAt { get; }
        public uint ClientId { get; }
        public string Source { get; }
        private readonly string author;

        internal OutgoingMessage(string peer, string content, uint time, uint clientId,
            string source = null, uint type = 1, string authorId = null)
        {
            if (time == 0 || clientId == 0) throw new ArgumentException("Missing time or client ID");
            Destination = Proto.Identity(peer, 256);
            Content = content;
            CreatedAt = time;
            ClientId = clientId;
            Source = source;
            Type = type;
            author = authorId;
        }

        public static OutgoingMessage Text(string peer, string text, uint time, uint clientId) =>
            new OutgoingMessage(peer, text, time, clientId);

        public static OutgoingMessage Card(string peer, uint type, string xml, uint time, uint clientId)
        {
            if ((type != 42 && type != 66 && type != 67) || string.IsNullOrWhiteSpace(xml))
                throw new ArgumentException("Invalid contact card");
            return new OutgoingMessage(peer, xml, time, clientId, null, type);
        }

        private static bool SafeLabel(string name) =>
            !string.IsNullOrWhiteSpace(name) && name.Length <= 1024 &&
            Proto.Utf8.GetByteCount(name) <= 1024 && !name.Any(char.IsControl) && !name.Contains("\u2005");

        private static bool ValidId(string id) =>
            !string.IsNullOrEmpty(id) && id.Length <= 256 && id != "notify@all" &&
            id.All(c => c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' ||
                c >= '0' && c <= '9' || "_-@.".IndexOf(c) >= 0);

        public static OutgoingMessage Mention(RoomRoster room, string ownId, string text, uint time,
            uint clientId, string[] userIds, bool all = false, MentionSpan[] positions = null)
        {
            if (room == null || !room.Id.EndsWith("@chatroom", StringComparison.Ordinal) ||
                !room.Members.ContainsKey(ownId)) throw new InvalidOperationException("Not a member of this group");
            if (all && room.Owner != ownId && room.Administrators?.Contains(ownId) != true)
                throw new InvalidOperationException("Mention-all permission not established");
            if (userIds == null || all != (userIds.Length == 0) || userIds.Length > 128 ||
                userIds.Distinct().Count() != userIds.Length || !userIds.All(ValidId))
                throw new ArgumentException("Invalid mention list");
            if (string.IsNullOrEmpty(text) || text.Contains("\0") || Proto.Utf8.GetByteCount(text) > 65536)
                throw new ArgumentException("Invalid message text");

            var names = new List<string>();
            if (all) names.Add("all");
            foreach (var id in userIds)
            {
                RoomMember member;
                if (!room.Members.TryGetValue(id, out member))
                    throw new InvalidOperationException("Mentioned member unavailable");
                // Never put private contact remarks into an outgoing message.
                string label = string.IsNullOrEmpty(member.RoomName) ? member.Nickname : member.RoomName;
                names.Add(SafeLabel(label) ? label : id);
            }

            var output = new StringBuilder();
            int offset = 0;
            if (positions == null || positions.Length == 0)
            {
                foreach (var name in names) output.Append('@').Append(name).Append('\u2005');
            }
            else
            {
                if (positions.Length > 256) throw new ArgumentException("Too many mentions");
                var covered = new HashSet<int>();
                foreach (var span in positions)
                {
                    // .NET string offsets are UTF-16. The delimiters also guarantee scalar boundaries.
                    if (span.Start < offset || span.End <= span.Start || span.End > text.Length ||
                        span.End - span.Start < 3 ||
                        span.Index < 0 || span.Index >= names.Count || text[span.Start] != '@' ||
                        text[span.End - 1] != '\u2005' ||
                        !SafeLabel(text.Substring(span.Start + 1, span.End - span.Start - 2)))
                        throw new ArgumentException("Invalid inline mention");
                    output.Append(text, offset, span.Start - offset).Append('@')
                        .Append(names[span.Index]).Append('\u2005');
                    covered.Add(span.Index);
                    offset = span.End;
                }
                if (covered.Count != names.Count) throw new ArgumentException("Missing mention position");
            }
            output.Append(text, offset, text.Length - offset);
            var content = output.ToString();
            if (Proto.Utf8.GetByteCount(content) > 65536) throw new ArgumentException("Message too long");
            var list = all ? "notify@all" : string.Join(",", userIds);
            var source = "<msgsource><atuserlist>" + list + "</atuserlist><alnode><fr>1</fr></alnode></msgsource>";
            return new OutgoingMessage(room.Id, content, time, clientId, source, 1, ownId);
        }

        internal byte[] Encode(string account)
        {
            if (author != null && account != author) throw new InvalidOperationException("Wrong sending account");
            var item = new Writer().Child(1, new Writer().Text(1, Destination, 256))
                .Text(2, Content, 65536).UInt(3, Type).UInt(4, CreatedAt).UInt(5, ClientId);
            if (!string.IsNullOrEmpty(Source)) item.Text(6, Source, 256 * 1024);
            return new Writer().UInt(1, 1).Child(2, item).Build();
        }

        // SuperFastHash over the persisted task ID. Tail bytes are signed in the original client.
        public static uint ComputeClientId(byte[] taskId)
        {
            unchecked
            {
                uint h = (uint)taskId.Length;
                int i = 0;
                while (i + 3 < taskId.Length)
                {
                    h += (uint)(taskId[i] | taskId[i + 1] << 8);
                    h ^= h << 16 ^ (uint)(taskId[i + 2] | taskId[i + 3] << 8) << 11;
                    h += h >> 11;
                    i += 4;
                }
                if (taskId.Length - i >= 2) h += (uint)(taskId[i] | taskId[i + 1] << 8);
                switch (taskId.Length - i)
                {
                    case 3: h ^= h << 16 ^ (uint)(sbyte)taskId[i + 2] << 18; h += h >> 11; break;
                    case 2: h ^= h << 11; h += h >> 17; break;
                    case 1: h += (uint)(sbyte)taskId[i]; h ^= h << 10; h += h >> 1; break;
                }
                h ^= h << 3;
                h += h >> 5;
                h ^= h << 4;
                h += h >> 17;
                h ^= h << 25;
                return h + (h >> 6);
            }
        }
    }

    public sealed class SendReceipt
    {
        public int OuterCode { get; }
        public int? ItemCode { get; }
        public ulong? ServerId { get; }
        public bool Matches { get; }
        public bool Accepted => Matches && OuterCode == 0 && ItemCode == 0 && ServerId.HasValue;

        internal SendReceipt(byte[] raw, OutgoingMessage sent)
        {
            var p = new Proto(raw);
            OuterCode = p.Child(1).Int32(1);
            var count = p.UInt(2);
            if (OuterCode != 0) return;
            Proto.Require(count == 1, "Wrong send result count");
            var item = p.Child(3);
            ItemCode = item.Int32(1);
            var dest = item.Child(2).Bytes(1);
            for (int n = 3; n <= 7; n++) item.UInt32(n);
            Matches = dest.SequenceEqual(Proto.Utf8.GetBytes(sent.Destination)) && item.UInt32(4) == sent.ClientId;
            if (ItemCode == 0)
            {
                ServerId = item.UInt(8);
                Proto.Require(ServerId != 0, "Missing server message ID");
            }
        }
    }
}
