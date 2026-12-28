using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    public sealed partial class ChatMessage
    {
        private ChatMessage(ChatMessage original, string text, int type)
        {
            Peer = original.Peer;
            CreatedAt = original.CreatedAt;
            Type = type;
            ServerId = original.ServerId;
            Sequence = original.Sequence;
            Body = Preview = text;
        }

        private static string Leaf(XElement parent, string field)
        {
            if (parent == null) return null;
            var child = Unique(parent, field, false);
            return child == null || child.HasElements ? null : child.Value;
        }

        private static string Readable(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 16384 || Utf8.GetByteCount(text) > 16384 ||
                text.Contains("_wc_custom_link_") || text.Contains("]]>") || text.Contains("$" + "{")) return null;
            for (int i = 0; i < text.Length - 1; i++)
            {
                if (text[i] == '<' && (char.IsLetter(text[i + 1]) || "/_!?".Contains(text[i + 1])) &&
                    text.IndexOf('>', i + 2) >= 0) return null;
                if (text[i] == '$' && (char.IsLetter(text[i + 1]) || text[i + 1] == '_') &&
                    text.IndexOf('$', i + 1) >= 0) return null;
            }
            return text.Trim();
        }

        // Expand only recognized placeholders, once, and bound the result even
        // if the same long alias is referenced many times.
        private static string Expand(string pattern, Func<string,string> resolve, bool braces)
        {
            if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > 16384) return null;
            var output = new StringBuilder();
            for (int at = 0; at < pattern.Length;)
            {
                if (output.Length > 16384) return null;
                if (pattern[at] != '$' || (braces && (at + 1 == pattern.Length || pattern[at + 1] != '{')))
                {
                    output.Append(pattern[at++]);
                    continue;
                }
                int start = at + (braces ? 2 : 1);
                int end = pattern.IndexOf(braces ? '}' : '$', start);
                if (end <= start || end - start > 512) { output.Append(pattern[at++]); continue; }
                string value = resolve(pattern.Substring(start, end - start));
                if (value == null) return null;
                output.Append(value);
                at = end + 1;
            }
            return Readable(output.ToString());
        }

        private string Member(Mailbox box, string id)
        {
            if (id == box.Account) return "你";
            if (string.IsNullOrWhiteSpace(id) || id == Peer && Group(Peer)) return "群成员";
            var name = box.MemberLabel(box.FindRoom(Peer), id) ?? box.SavedAlias(Peer, id);
            return name ?? (Group(Peer) ? "群成员" : "对方");
        }

        private string Template(XElement content, Mailbox box)
        {
            string type = (string)content?.Attribute("type");
            if (string.IsNullOrEmpty(type)) return null;
            if (type != "tmpl_type_profile" && type != "tmpl_type_profilewithrevoke" &&
                type != "tmpl_type_profilewithrevokeqrcode") return Readable(Leaf(content, "pc_plain"));
            var links = new Dictionary<string, string>();
            var list = Unique(content, "link_list", false);
            if (list != null)
            {
                foreach (var link in list.Elements("link"))
                {
                    string key = (string)link.Attribute("name");
                    if (key == null || key.Length > 128 || links.ContainsKey(key)) return null;
                    string value = "";
                    switch ((string)link.Attribute("type"))
                    {
                        case "link_plain": value = Leaf(link, "plain"); break;
                        case "link_history": value = Leaf(link, "title"); break;
                        case "link_profile":
                            var people = Unique(link, "memberlist", false);
                            if (people == null) break;
                            var sep = Leaf(link, "separator") ?? "";
                            if (sep.Length > 64) return null;
                            var names = new List<string>();
                            foreach (var member in people.Elements("member").Take(256))
                            {
                                string id = Leaf(member, "username");
                                string name = Leaf(member, "nickname");
                                if (id == box.Account || string.IsNullOrWhiteSpace(name) ||
                                    name.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase)) name = Member(box, id);
                                names.Add(name);
                            }
                            value = string.Join(sep, names);
                            break;
                    }
                    links.Add(key, value ?? "");
                }
            }
            return Expand(Leaf(content, "template"), key =>
            {
                string label;
                return links.TryGetValue(key, out label) ? label : null;
            }, false);
        }

        internal ChatMessage Notice(XElement root, Mailbox box)
        {
            if (root.Name != "sysmsg" || ServerId == 0 || CreatedAt == 0) return null;
            string kind = (string)root.Attribute("type");
            string text = null;
            switch (kind)
            {
                case "sysmsgtemplate":
                    text = Template(Unique(Unique(root, kind), "content_template"), box);
                    break;
                case "mmchatroomtopmsg":
                    if (!Group(Peer)) break;
                    var pin = Unique(root, kind);
                    int op;
                    if (!int.TryParse(Leaf(pin, "op"), NumberStyles.Integer, CultureInfo.InvariantCulture, out op) || op == 0) break;
                    var id = Leaf(pin, "username");
                    var name = Leaf(pin, "nickname");
                    if (id == box.Account || string.IsNullOrWhiteSpace(name) || name.StartsWith("wxid_"))
                        name = Member(box, id);
                    text = Readable(name + (op == 1 ? "置顶了一条群消息" : "取消了群消息置顶"));
                    break;
                case "pat":
                    var pat = Unique(root, kind);
                    var from = Leaf(pat, "fromusername");
                    var to = Leaf(pat, "pattedusername");
                    var chat = Leaf(pat, "chatusername");
                    if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to) ||
                        !string.IsNullOrEmpty(chat) && chat != Peer && chat != box.Account) break;
                    if (!Group(Peer) && (from != Peer && from != box.Account || to != Peer && to != box.Account)) break;
                    text = Expand(Leaf(pat, "template"), key => key == from || key == to ? Member(box, key) : null, true);
                    if (text == null) text = Readable(Member(box, from) + "拍了拍" +
                        (from == to ? "自己" : Member(box, to)) + (Leaf(pat, "patsuffix") ?? ""));
                    break;
            }
            return string.IsNullOrWhiteSpace(text) ? null : new ChatMessage(this, text, 10000);
        }
    }
}
