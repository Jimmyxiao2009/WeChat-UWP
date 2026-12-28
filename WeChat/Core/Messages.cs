using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace WeChat.Core
{
    public sealed class ChatMessage
    {
        public string Peer { get; }
        public string Sender { get; }
        public bool Outgoing { get; }
        public ulong ServerId { get; }
        public uint? Sequence { get; }
        public uint CreatedAt { get; }
        public int Type { get; }
        public int Subtype { get; }
        public string Body { get; }
        public string Preview { get; }
        public string Description { get; }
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
            Body = sent.Content;
            Preview = Type == 1 ? Body : "[名片]";
            Source = sent.Source == null ? null : Proto.Utf8.GetBytes(sent.Source);
        }

        internal ChatMessage(ChatMessage original, string notice)
        {
            Peer = original.Peer;
            Sender = original.Sender;
            Outgoing = original.Outgoing;
            ServerId = original.ServerId;
            Sequence = original.Sequence;
            CreatedAt = original.CreatedAt;
            Type = 10000;
            Recalled = true;
            Body = Preview = notice;
        }

        internal ChatMessage(Proto p, string own)
        {
            p.Int32(1);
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
                    Proto.Require(!Group(Sender), "Nested group sender");
                    text = text.Substring(end + 2);
                }
            }
            Body = text;
            switch (Type)
            {
                case 1: case 10000: Preview = text; break;
                case 3: Preview = "[图片]"; break;
                case 34: Preview = "[语音]"; break;
                case 42: case 66: case 67: Preview = "[名片]"; break;
                case 43: Preview = "[视频]"; break;
                case 47: Preview = "[表情]"; break;
                case 48: Preview = "[位置]"; break;
                case 49:
                    var root = Xml(text, 1024 * 1024, 20000);
                    var app = root.Name == "appmsg" ? root : Unique(root, "appmsg");
                    int subtype;
                    Proto.Require(int.TryParse(Unique(app, "type").Value, NumberStyles.None,
                        CultureInfo.InvariantCulture, out subtype), "Invalid app subtype");
                    Subtype = subtype;
                    string title = Unique(app, "title", false)?.Value ?? "";
                    var detail = app.Element("des")?.Value;
                    if (subtype == 57) detail = app.Element("refermsg")?.Element("content")?.Value ?? detail;
                    if (!string.IsNullOrWhiteSpace(detail) && !detail.TrimStart().StartsWith("<", StringComparison.Ordinal))
                        Description = detail.Length <= 240 ? detail : detail.Substring(0, 239) + "…";
                    if (string.IsNullOrWhiteSpace(title)) title = app.Descendants("item").FirstOrDefault()?.Element("title")?.Value ?? "[应用消息]";
                    Preview = (subtype == 6 ? "[文件] " : subtype == 57 ? "[引用] " :
                        subtype == 5 ? "[链接] " : subtype == 33 || subtype == 36 ? "[小程序] " :
                        subtype == 62 ? "[拍一拍] " : "") + title;
                    break;
                default: Preview = "[未支持的消息]"; break;
            }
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

        internal Recall ParseRecall(Proto p, string own)
        {
            var root = Xml(Body, 128 * 1024, 256);
            if (root.Name != "sysmsg" || (string)root.Attribute("type") != "revokemsg") return null;
            Proto.Require(root.Elements().All(e => e.Name == "revokemsg"), "Unexpected recall command");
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
