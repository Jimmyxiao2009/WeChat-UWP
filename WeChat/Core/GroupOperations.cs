using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    using System.Xml.Linq;

    internal sealed class RoomInfo
    {
        internal string Announcement, Editor;
        internal uint Published;
        internal Dictionary<ulong, string> Pins = new Dictionary<ulong, string>();
    }

    public sealed partial class AccountClient
    {
        internal static bool IsRoom(string id) => id != null && id.Length > 9 && id.Length <= 256 &&
            id.EndsWith("@chatroom", StringComparison.Ordinal) && id.IndexOf('@') == id.Length - 9 &&
            !id.Any(char.IsWhiteSpace) && !id.Any(char.IsControl);

        internal async Task<Contact[]> GroupsAsync(CancellationToken ct)
        {
            var cursor = new byte[] { 0 };
            var seen = new HashSet<string> { Convert.ToBase64String(cursor) };
            var groups = new Dictionary<string, Contact>();
            for (int page = 0; page < 40; page++)
            {
                var p = await Exchange(15595, "syncsimplechatroomdata", Request().Bytes(2, cursor), ct).ConfigureAwait(false);
                var unique = new HashSet<string>();
                foreach (var raw in p.Children(2, 5000))
                {
                    var contact = new Contact(raw);
                    Require(unique.Add(contact.Id) && groups.Count < 20000, "群资料重复或过多");
                    if (IsRoom(contact.Id)) groups[contact.Id] = contact;
                }
                var control = new Proto(p.MaybeBytes(4) ?? Empty);
                if ((control.Optional(1) ?? 0) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var contact in groups.Values) Mail.UpdateContact(contact);
                    return groups.Values.OrderBy(g => g.DisplayName).ToArray();
                }
                cursor = p.Bytes(3);
                var pause = control.Optional(2) ?? 0;
                Require(cursor.Length > 0 && cursor.Length <= 65536 && seen.Add(Convert.ToBase64String(cursor)) && pause <= 30,
                    "群清单同步暂停，请稍后再试");
                if (pause > 0) await Task.Delay(TimeSpan.FromSeconds(pause), ct).ConfigureAwait(false);
            }
            throw new System.IO.InvalidDataException("群清单页数过多");
        }

        internal async Task<RoomInfo> RoomInfoAsync(string id, CancellationToken ct)
        {
            Require(IsRoom(id), "普通群聊无效");
            var reply = await Exchange(223, "getchatroominfodetail", Request().Text(2, id, 256), ct).ConfigureAwait(false);
            var room = new RoomInfo { Announcement = reply.Limited(2, 131072), Editor = reply.Limited(4, 512),
                Published = Narrow(reply.Optional(5) ?? 0) };
            if (reply.MaybeBytes(14)?.Length > 0)
            {
                foreach (var pin in new Proto(reply.Unbuffer(14)).Children(1, 256))
                {
                    ulong message = pin.UInt(3);
                    Require(message != 0 && !room.Pins.ContainsKey(message), "群置顶编号无效");
                    room.Pins.Add(message, pin.Limited(5, 65536) ?? "");
                }
            }
            return room;
        }

        private RoomRoster JoinedRoom(string id)
        {
            var room = Mail.FindRoom(id);
            Require(IsRoom(id) && room != null && room.Members.ContainsKey(Mail.Account), "请先刷新群成员");
            return room;
        }

        internal async Task PinMessageAsync(string id, ulong serverId, ChatMessage message, CancellationToken ct)
        {
            var room = JoinedRoom(id);
            bool pin = message != null;
            Require(serverId != 0 && (!pin || Mail.Available(message) && message.Peer == id && message.ServerId == serverId &&
                message.Sender != null && room.Members.ContainsKey(message.Sender) && message.Type > 0 && message.Type < 10000),
                "群消息已失效");
            var req = Request().Text(2, id, 256).UInt(3, pin ? 1u : 2u).UInt(4, serverId)
                .UInt(5, pin ? (uint)message.Type : 0u).Bytes(6, pin ? Utf8.GetBytes(message.Preview) : Empty)
                .Bytes(7, pin ? Utf8.GetBytes(message.Sender) : Empty);
            await Exchange(11965, "chatroomtopmsg", req, ct).ConfigureAwait(false);
        }

        internal async Task UpdateRoomAsync(string id, int field, string value, CancellationToken ct)
        {
            JoinedRoom(id);
            Require(!string.IsNullOrWhiteSpace(value) && value == value.Trim(), "群资料不能为空");
            if (field == 993)
            {
                Require(value.Length <= 2000 && !value.Any(c => char.IsControl(c) && c != '\n'), "群公告过长或含有控制字符");
                string source = CdnChannel.Digest(Utf8.GetBytes(id + Mail.Account + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "000"));
                var xml = new XElement("group_notice_item", new XElement("edittime", Now),
                    new XElement("source", new XElement("tousr", id), new XElement("fromusr", Mail.Account), new XElement("sourceid", source)),
                    new XElement("datalist", new XAttribute("count", 1), new XElement("dataitem",
                        new XAttribute("datatype", 1), new XAttribute("dataid", TaskId()), new XAttribute("htmlid", -1),
                        new XElement("datadesc", value))));
                var req = Request().Text(2, id, 256).Text(3, value, 8192).Text(5, xml.ToString(SaveOptions.DisableFormatting), 32768)
                    .UInt(6, 0).UInt(8, 1);
                await Exchange(993, "setchatroomannouncement", req, ct).ConfigureAwait(false);
                return;
            }
            Require((field == 27 || field == 48) && !value.Any(char.IsControl), "群资料格式错误");
            var payload = field == 27 ? new Writer().Child(1, new Writer().Text(1, id, 256)).Child(2, new Writer().Text(1, value, 512)) :
                new Writer().Text(1, id, 256).Text(2, Mail.Account, 256).Text(3, value, 512);
            await WriteContact(Contact.Log((uint)field, payload.Build()), ct).ConfigureAwait(false);
        }

        internal async Task<string> ChangeMembersAsync(string id, bool remove, string[] members, string title, CancellationToken ct)
        {
            bool create = id == null;
            var users = members.ToArray();
            Require(users.Length >= (create ? 2 : 1) && users.Length <= 40 && users.Distinct().Count() == users.Length &&
                users.All(user => user != Mail.Account && PersonalId(user) && !user.Contains("@")), "成员名单有误");
            var room = create ? null : JoinedRoom(id);
            Require(!remove || !create && room.Owner == Mail.Account, "仅支持群主移出成员");
            foreach (var user in users)
                Require(remove ? room.Members.ContainsKey(user) : Mail.FindContact(user)?.OrdinaryFriend == true &&
                    (create || !room.Members.ContainsKey(user)), "请刷新后重新选择成员");
            var request = Request();
            if (create)
            {
                Require(!title.Any(char.IsControl) && Utf8.GetByteCount(title) <= 512, "群名无效");
                request.Child(2, new Writer().Bytes(1, Utf8.GetBytes(title)));
            }
            request.UInt(create ? 3 : 2, (uint)users.Length);
            foreach (string user in users)
                request.Child(create ? 4 : 3, new Writer().Child(1, new Writer().Text(1, user, 256)));
            if (remove) request.Text(4, id, 256).UInt(5, 0);
            else if (!create) request.Child(4, new Writer().Text(1, id, 256));
            var p = await Exchange(create ? 119 : remove ? 179 : 120,
                create ? "createchatroom" : remove ? "delchatroommember" : "addchatroommember", request, ct).ConfigureAwait(false);
            string result = create ? p.SkString(7) : id;
            Require(IsRoom(result), "群编号未确认，请核实群列表");
            var confirmed = new HashSet<string>();
            foreach (var row in p.Children(create ? 6 : 3, 40))
            {
                var user = row.SkString(1);
                Require(users.Contains(user) && confirmed.Add(user) && (remove || row.UInt32(2) == 0),
                    "部分成员未确认，请核实群列表");
            }
            Require(p.UInt(create ? 5 : 2) == (uint)users.Length && confirmed.Count == users.Length, "群成员回执不完整，请先核实");
            return result;
        }
    }
}
