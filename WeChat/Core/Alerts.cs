using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    // The only data the Windows shell receives is a count. In particular,
    // neither the activation URI nor a tile contains an account or peer ID.
    internal sealed class AlertSummary
    {
        internal int Messages, Chats, Arrivals;
        internal bool More { get; set; }
        internal string BadgeXml => "<badge value=\"" + Math.Min(99, Messages).ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"/>";
        private string Count => Messages > 999 ? "999+" : Messages.ToString(System.Globalization.CultureInfo.InvariantCulture);
        internal string ToastXml => "<toast launch=\"inbox\"><visual><binding template=\"ToastGeneric\">" +
            "<text>微信有新消息</text><text>共 " + Count + " 条未读，点击查看</text></binding></visual></toast>";
        internal string TileXml
        {
            get
            {
                string body = "<text hint-style=\"title\">" + Count +
                    " 条未读</text><text hint-style=\"captionSubtle\">" + Chats + " 个会话</text></binding>";
                return "<tile><visual branding=\"name\"><binding template=\"TileMedium\">" + body +
                    "<binding template=\"TileWide\">" + body + "<binding template=\"TileLarge\">" + body +
                    "</visual></tile>";
            }
        }
    }

    public sealed partial class Mailbox
    {
        private bool Silent(string peer)
        {
            Contact c;
            return peer == Account || contacts.TryGetValue(peer, out c) &&
                (c.Blocked == true || c.Folded == true || c.Muted == true);
        }

        // Evaluate after processing the entire batch. A later recall, read mark,
        // or change to Do Not Disturb in the same batch can suppress an alert.
        internal AlertSummary Alerts(IEnumerable<ChatMessage> arrivals = null, string visible = null)
        {
            lock (gate)
            {
                var counts = new AlertSummary();
                foreach (var row in chats)
                {
                    var state = row.Value;
                    if (Silent(row.Key)) continue;
                    int unread = state.Unread.Count;
                    if (unread == 0 && state.MarkedUnread && state.Latest != null) unread = 1;
                    if (unread <= 0) continue;
                    counts.Messages += unread;
                    counts.Chats++;
                }
                if (arrivals != null)
                    foreach (var m in arrivals)
                    {
                        ThreadState thread;
                        if (!m.Outgoing && m.Sender != Account && m.Peer != visible &&
                            !Silent(m.Peer) && FindContact(m.Sender)?.Blocked != true &&
                            chats.TryGetValue(m.Peer, out thread) && thread.Unread.Contains(m.ServerId))
                            counts.Arrivals++;
                    }
                return counts;
            }
        }
    }
}
