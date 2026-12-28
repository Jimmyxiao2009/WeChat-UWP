using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace WeChat.Core
{
    internal sealed class ReadControl
    {
        internal string Peer;
        internal uint Through;
        internal bool Unread;
        internal ulong Id;

        private static bool ElementsOnly(XElement parent) => parent.Nodes().All(n =>
            n is XElement || (n is XText && string.IsNullOrWhiteSpace(((XText)n).Value)));

        // The observed lastMessage argument contains exactly two quoted decimal
        // values. Leave other JSON shapes pending instead of clearing unread state.
        private const string Field = @"""(messageSvrId|MsgCreateTime)""\s*:\s*""(0|[1-9][0-9]{0,19})""";
        private static readonly Regex Argument = new Regex(
            @"\A\s*\{\s*" + Field + @"\s*,\s*" + Field + @"\s*\}\s*\z");

        internal static ReadControl TryParse(Proto raw, string own)
        {
            if (raw.SkString(2) != own || raw.SkString(3) == own) return null;
            try
            {
                var message = new ChatMessage(raw, own);
                var root = ChatMessage.Xml(message.Body, 1024 * 1024, 4096);
                if (root.Name != "msg" || root.HasAttributes || !ElementsOnly(root) ||
                    root.Elements().Count() != 1) return null;
                var op = root.Element("op");
                if (op == null || op.Attributes().Count() != 1 || !ElementsOnly(op)) return null;
                string code = (string)op.Attribute("id");
                var children = op.Elements().ToList();
                if (children.Count > 3 || children.GroupBy(e => e.Name).Any(g => g.Count() != 1) ||
                    children.Any(e => e.HasAttributes || (e.Name != "username" && e.Name != "name" && e.Name != "arg") ||
                        e.Nodes().Count() > 1 || e.Nodes().Any(n => !(n is XText)))) return null;
                var username = (string)op.Element("username");
                var function = (string)op.Element("name");
                if (username != null && username != message.Peer) return null;
                if (code == "13")
                {
                    if (!string.IsNullOrEmpty(function) && function != "lastMessage") return null;
                    return new ReadControl { Peer = message.Peer, Id = message.ServerId, Unread = true };
                }
                if (code != "1" && code != "2" && code != "5") return null;
                if (code == "2" && message.Peer == "fmessage") return null;
                if (message.CreatedAt == 0 || children.Count != 3 || function != "lastMessage") return null;
                string json = op.Element("arg").Value;
                if (json.Length > 4096) return null;
                var match = Argument.Match(json);
                if (!match.Success || match.Groups[1].Value == match.Groups[3].Value) return null;
                for (int i = 1; i <= 3; i += 2)
                {
                    ulong number;
                    if (!ulong.TryParse(match.Groups[i + 1].Value, NumberStyles.None,
                        CultureInfo.InvariantCulture, out number)) return null;
                    if (number == 0 && (code == "1" || match.Groups[i].Value == "MsgCreateTime")) return null;
                }
                // The notice time, not the timestamp embedded in JSON, controls the local read boundary.
                return new ReadControl { Peer = message.Peer, Id = message.ServerId, Through = message.CreatedAt };
            }
            catch (XmlException) { return null; }
            catch (InvalidDataException) { return null; }
            catch (DecoderFallbackException) { return null; }
        }

        internal static byte[] Encode(byte[] baseRequest, string own, string peer, string clientId,
            bool unread, ChatMessage through)
        {
            if (own == peer || (through != null && (unread || peer != through.Peer ||
                through.CreatedAt == 0 || through.ServerId == 0))) throw new ArgumentException("Invalid read boundary");
            var request = new Writer().Bytes(1, baseRequest).UInt(2, unread ? 13u : 1u)
                .Text(3, Proto.Identity(own, 256), 256).Text(4, Proto.Identity(peer), 512)
                .Text(5, Proto.Identity(clientId, 256), 256);
            if (through != null)
            {
                var arg = "{\"MsgCreateTime\":\"" + through.CreatedAt.ToString(CultureInfo.InvariantCulture) +
                    "\",\"messageSvrId\":\"" + through.ServerId.ToString(CultureInfo.InvariantCulture) + "\"}";
                request.Child(8, new Writer().Text(1, "lastMessage", 32).Text(2, arg, 256));
            }
            return request.Build();
        }
    }
}
