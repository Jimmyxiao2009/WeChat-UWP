using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    using System.Xml.Linq;

    public sealed partial class AccountClient
    {
        internal async Task<uint> SaveFavoriteAsync(ChatMessage message, string note, ICdnTransport http, CancellationToken ct)
        {
            bool standalone = message == null;
            Require(standalone || Mail.Available(message) && (message.Type == 1 || message.Type == 3), "原消息不可用");
            string own = Mail.Account, peer = message?.Peer, to = standalone || !message.Outgoing ? own : peer;
            bool group = !standalone && ChatMessage.Group(peer);
            uint kind = message?.Type == 3 ? 2u : 1u;
            uint sourceType = standalone ? 6u : group ? 22u : peer.StartsWith("gh_", StringComparison.Ordinal) ? 23u : 21u;
            if (standalone) Require(!string.IsNullOrWhiteSpace(note) && note.Length <= 16384, "收藏内容为空或过长");
            string sourceId = standalone ? CdnChannel.Digest(Utf8.GetBytes(note)) :
                (to == own || to == "filehelper" || group ? "" : to + "#") + message.ServerId;
            var source = new XElement("source", new XAttribute("sourcetype", sourceType), new XAttribute("sourceid", sourceId),
                new XElement("fromusr", standalone || group && message.Outgoing ? own : peer));
            if (!standalone)
                source.Add(new XElement("tousr", to), new XElement("realchatname", message.Sender), new XElement("msgid", message.ServerId));
            source.Add(new XElement("createtime", Now));
            var xml = new XElement("favitem", new XAttribute("type", kind), new XElement("ctrlflag", 0), new XElement("version", 0));
            if (kind == 1) xml.Add(new XElement("desc", standalone ? note : message.Body));
            xml.Add(source);
            if (kind == 2)
            {
                var media = message.Card?.Primary;
                Require(media?.Valid == true, "图片不可用");
                var bytes = await FetchAsync(message, media, http, ct, null).ConfigureAwait(false);
                var head = new byte[256];
                Array.Copy(bytes, head, Math.Min(bytes.Length, 256));
                string id = TaskId(), full = CdnChannel.Digest(bytes), first = CdnChannel.Digest(head);
                var file = new Writer().Text(1, id + "0", 64).Text(2, first, 32).Text(3, full, 32).UInt(4, (uint)bytes.Length)
                    .Child(5, new Writer().UInt(2, sourceType).Text(3, sourceId, 512));
                Require(Mail.Available(message), "原消息已失效");
                var reply = await Exchange(8756, "batchcheckfastupload", Request().Child(2, file), ct).ConfigureAwait(false);
                var result = reply.Child(2);
                Require(result.Text(1) == id + "0" && (result.Optional(6) ?? 0) == 0 && result.Has(5), "此图片暂不支持秒传，未收藏");
                var copy = result.Child(5);
                string url = copy.Limited(1, 4096), key = copy.Limited(2, 4096);
                Require(!string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(key), "未找到可复用的图片，未收藏");
                xml.Add(new XElement("datalist", new XElement("dataitem", new XAttribute("datatype", 2),
                    new XAttribute("dataid", id), new XAttribute("datasourceid", sourceId),
                    new XElement("cdn_dataurl", url), new XElement("cdn_datakey", key),
                    new XElement("head256md5", first), new XElement("fullmd5", full), new XElement("fullsize", bytes.Length))));
            }
            var req = Request().Text(2, TaskId(), 64).UInt(3, kind).UInt(4, sourceType).Text(5, sourceId, 512)
                .Text(6, xml.ToString(SaveOptions.DisableFormatting), 4194304);
            Require(standalone || Mail.Available(message), "原消息已失效");
            var added = await Exchange(401, "addfavitem", req, ct).ConfigureAwait(false);
            uint newId = unchecked((uint)added.Int32(2));
            Require(newId != 0 && !added.Has(9), "未确认收藏");
            return newId;
        }
    }
}
