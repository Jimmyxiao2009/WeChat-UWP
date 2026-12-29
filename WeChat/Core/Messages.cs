using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace WeChat.Core
{
    public sealed partial class ChatMessage
    {
        public string Peer { get; }
        public string Sender { get; }
        public bool Outgoing { get; }
        public ulong ServerId { get; }
        internal uint LocalId { get; set; }
        public uint? Sequence { get; }
        public uint CreatedAt { get; }
        public int Type { get; }
        public int Subtype { get; private set; }
        public string Body { get; }
        public string Preview { get; private set; }
        public string Description { get; private set; }
        public MessageCard Card { get; private set; }
        internal bool IsSticker => Type == 47 || Type == 49 && Subtype == 8;
        public bool Recalled { get; }
        public byte[] InlineData { get; }
        public byte[] Source { get; }

        internal static bool Group(string id) => id.EndsWith("@chatroom", StringComparison.Ordinal) ||
            id.EndsWith("@im.chatroom", StringComparison.Ordinal);

        internal ChatMessage(string own, OutgoingMessage sent, ulong serverId)
        {
            Peer = sent.Destination;
            Sender = own;
            Outgoing = true;
            Type = (int)sent.Type;
            CreatedAt = sent.CreatedAt;
            ServerId = serverId;
            LocalId = sent.ClientId;
            Body = sent.Content;
            Project();
            Source = sent.Source == null ? null : Proto.Utf8.GetBytes(sent.Source);
        }

        internal ChatMessage(ChatMessage original, string notice)
        {
            Peer = original.Peer;
            Sender = original.Sender;
            Outgoing = original.Outgoing;
            ServerId = original.ServerId;
            LocalId = original.LocalId;
            Sequence = original.Sequence;
            CreatedAt = original.CreatedAt;
            Type = 10000;
            Recalled = true;
            Body = Preview = notice;
        }

        internal ChatMessage(Proto p, string own)
        {
            LocalId = unchecked((uint)p.Int32(1));
            var from = Proto.Identity(p.SkString(2));
            var to = Proto.Identity(p.SkString(3));
            Type = p.Int32(4);
            Outgoing = from == own;
            Peer = Type == 10000 || !Outgoing ? from : to;
            Proto.Require(Outgoing || to == own || Group(Peer), "Message for a different account");
            var content = p.Child(5).MaybeBytes(1) ?? Proto.Empty;
            Proto.Require(content.Length <= 4 * 1024 * 1024, "Oversized message body");
            p.UInt32(6);
            p.UInt32(7);
            InlineData = p.Unbuffer(8);
            CreatedAt = p.UInt32(9);
            Source = p.MaybeBytes(10);
            p.MaybeBytes(11);
            ServerId = p.Optional(12) ?? 0;
            var seq = p.Optional(13);
            if (seq.HasValue) Sequence = Proto.Narrow(seq.Value);

            string text = Proto.Utf8.GetString(content);
            Sender = Type == 10000 ? null : from;
            if (Group(from) && !Outgoing && Type != 10000)
            {
                int end = text.IndexOf(":\n", StringComparison.Ordinal);
                if (Type != 10002 || !text.TrimStart().StartsWith("<", StringComparison.Ordinal))
                {
                    Proto.Require(end > 0 && end <= 512, "Missing group sender");
                    Sender = Proto.Identity(text.Substring(0, end));
                    Proto.Require(!Group(Sender) || Type == 10002 && Sender == Peer, "Nested group sender");
                    text = text.Substring(end + 2);
                }
            }
            Body = text;
            Project();
        }

        internal ChatMessage(string account, string peer, ulong id, uint createdAt, int type, string body, byte[] inline = null)
        {
            Sender = account;
            Peer = Proto.Identity(peer);
            ServerId = id;
            CreatedAt = createdAt;
            Type = type;
            Body = body;
            InlineData = inline;
            Outgoing = true;
            Project();
        }

        private void Project()
        {
            if (Type == 37 || Type == 65) { Preview = "[好友验证] 请到通讯录的「新的朋友」查看"; return; }
            if (Type == 1 || Type == 10000) { Preview = Body; return; }
            if (Type == 49)
            {
                var root = Xml(Body, 1024 * 1024, 20000);
                var app = root.Name == "appmsg" ? root : Unique(root, "appmsg");
                int subtype;
                Proto.Require(int.TryParse(Unique(app, "type").Value.Trim(), NumberStyles.None,
                    CultureInfo.InvariantCulture, out subtype), "Invalid app subtype");
                Subtype = subtype;
                Card = MessageCard.Read(Type, subtype, app);
            }
            else if (Type == 3 || Type == 34 || Type == 42 || Type == 43 || Type == 47 || Type == 48 ||
                Type == 66 || Type == 67)
            {
                XElement data = null;
                if (Body.TrimStart().StartsWith("<", StringComparison.Ordinal))
                {
                    try { data = Xml(Body, 1024 * 1024, 10000); }
                    catch (Exception e) when (e is XmlException || e is InvalidDataException) { }
                }
                Card = MessageCard.Read(Type, 0, data ?? new XElement("msg"));
            }
            Preview = Card?.Caption ?? (Type == 50 || Type == 64 ? "[通话]" : "[未支持的消息]");
            Description = Card?.Detail;
        }

        internal static XElement Xml(string text, int limit, int maxNodes)
        {
            Proto.Require(Proto.Utf8.GetByteCount(text) <= limit, "XML too large");
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit,
                MaxCharactersInDocument = limit };
            // Check depth before building a tree on a small mobile thread stack.
            using (var reader = XmlReader.Create(new StringReader(text), settings))
            {
                int nodes = 0;
                while (reader.Read())
                    Proto.Require(++nodes <= maxNodes && reader.Depth < 32, "XML too complex");
            }
            using (var reader = XmlReader.Create(new StringReader(text), settings))
                return XElement.Load(reader);
        }

        private static XElement Unique(XElement parent, string name, bool required = true)
        {
            var found = parent.Elements(name).Take(2).ToList();
            Proto.Require(found.Count <= 1 && (!required || found.Count == 1), "Invalid XML field " + name);
            return found.FirstOrDefault();
        }

        internal bool StickerUpdate(XElement root)
        {
            if (Type != 10002 || Outgoing || Peer != "weixin" || Sender != Peer || CreatedAt == 0 ||
                Body.Length > 65536 || root.Name != "sysmsg" || root.Attributes().Count() != 1 ||
                root.Elements().Count() != 1) return false;
            string type = (string)root.Attribute("type");
            if (type != "EmojiBackup" && type != "EmotionBackup") return false;
            var command = root.Element(type);
            if (command == null || command.HasAttributes || command.Elements().Any(e => e.HasElements) ||
                command.Elements().GroupBy(e => e.Name).Any(g => g.Count() != 1) ||
                !MediaRef.Hex32((string)command.Element("DeviceID"))) return false;
            string code = (string)command.Element("OpCode");
            int count = command.Elements().Count();
            if (type == "EmojiBackup") return code == "3" && count == 2 ||
                code == "2" && count == 3 && MediaRef.Hex32((string)command.Element("EmojiMd5"));
            string id = (string)command.Element("ProductID");
            return (code == "1" || code == "2") && count == 3 &&
                !string.IsNullOrWhiteSpace(id) && id.Length <= 1024 && !id.Any(char.IsControl);
        }

        internal Recall ParseRecall(Proto p, string own, XElement root)
        {
            if (root.Name != "sysmsg" || (string)root.Attribute("type") != "revokemsg") return null;
            Proto.Require(root.Elements().All(e => e.Name == "revokemsg"), "Unexpected recall command");
            Proto.Require(Proto.Utf8.GetByteCount(Body) <= 128 * 1024, "Recall too large");
            var revoke = Unique(root, "revokemsg");
            string[] names = { "session", "msgid", "newmsgid", "replacemsg", "revoketime", "announcement_id" };
            Proto.Require(revoke.Elements().All(e => !e.HasElements && names.Contains(e.Name.ToString())) &&
                revoke.Elements().GroupBy(e => e.Name).All(g => g.Count() == 1), "Invalid recall fields");
            var announcement = revoke.Element("announcement_id");
            Proto.Require(announcement == null || (!announcement.HasAttributes && announcement.Value == "" &&
                revoke.Element("revoketime") == null), "Unsupported announcement change");
            var peer = Proto.Identity(Unique(revoke, "session").Value);
            Proto.Require(!peer.Any(char.IsWhiteSpace) && (peer == Peer || (Outgoing && p.SkString(3) == own)),
                "Cross-conversation recall");
            if (Group(Peer) && !Outgoing)
                Proto.Require(p.SkString(3) == own && !Sender.Any(char.IsWhiteSpace), "Foreign recall");
            var target = Unique(revoke, "newmsgid").Value.Trim();
            ulong id;
            Proto.Require(ulong.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out id) &&
                id != 0 && id.ToString(CultureInfo.InvariantCulture) == target, "Invalid recall identity");
            string notice = revoke.Element("replacemsg")?.Value;
            if (string.IsNullOrEmpty(notice)) notice = "[消息已撤回]";
            Proto.Require(Proto.Utf8.GetByteCount(notice) <= 16384, "Recall notice too long");
            return new Recall { Peer = peer, ServerId = id, Notice = notice };
        }
    }

    internal sealed class Recall
    {
        internal string Peer, Notice;
        internal ulong ServerId;
    }
}
