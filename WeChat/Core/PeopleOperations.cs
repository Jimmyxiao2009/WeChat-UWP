using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    internal sealed class FriendRequest
    {
        internal string User, Name, Ticket, Greeting;
        internal uint Scene;
        internal ChatMessage Invitation;
    }

    public sealed partial class AccountClient
    {
        private readonly HashSet<ulong> acceptedInvites = new HashSet<ulong>();

        private static bool PersonalId(string id)
        {
            const string suffix = "@stranger";
            if (string.IsNullOrWhiteSpace(id) || id.Any(char.IsWhiteSpace) || id.Any(char.IsControl) || Utf8.GetByteCount(id) > 512) return false;
            if (id.EndsWith(suffix, StringComparison.Ordinal)) id = id.Substring(0, id.Length - suffix.Length);
            return id.Length > 0 && !id.Contains("@");
        }

        internal async Task<FriendRequest> FindPersonAsync(string query, CancellationToken ct)
        {
            var req = Request().Child(2, new Writer().Text(1, Identity(query.Trim()), 512)).UInt(6, 1);
            var p = await Exchange(106, "searchcontact", req, ct).ConfigureAwait(false);
            string id = Identity(p.SkString(2));
            Require(PersonalId(id) && id != Mail.Account, "没有匹配的普通用户");
            string nickname = p.Has(3) ? p.Child(3).Limited(1, 1024) : null;
            return new FriendRequest { User = id, Name = nickname, Ticket = p.Limited(30, 65536), Scene = 3 };
        }

        internal FriendRequest Invitation(ChatMessage m)
        {
            if (!Mail.Available(m) || m.Outgoing || m.Peer != "fmessage" || (m.Type != 37 && m.Type != 65)) return null;
            lock (acceptedInvites) if (acceptedInvites.Contains(m.ServerId)) return null;
            try
            {
                var root = ChatMessage.Xml(m.Body, 262144, 4096);
                string id = (string)root.Attribute("fromusername");
                if (string.IsNullOrEmpty(id)) id = (string)root.Attribute("encryptusername");
                string ticket = (string)root.Attribute("ticket"), greeting = (string)root.Attribute("content");
                uint scene;
                if (root.Name != "msg" || (string)root.Attribute("opcode") != "2" || id == Mail.Account ||
                    !PersonalId(id) || string.IsNullOrEmpty(ticket) || Utf8.GetByteCount(ticket) > 65536 ||
                    greeting == null || Utf8.GetByteCount(greeting) > 4096 ||
                    !uint.TryParse((string)root.Attribute("scene"), out scene)) return null;
                return new FriendRequest { User = id, Name = (string)root.Attribute("fromnickname"), Ticket = ticket,
                    Scene = scene, Greeting = greeting, Invitation = m };
            }
            catch (System.Xml.XmlException) { return null; }
            catch (System.IO.InvalidDataException) { return null; }
        }

        internal async Task VerifyPersonAsync(FriendRequest target, string greeting, CancellationToken ct)
        {
            bool accept = target.Invitation != null;
            Require(target.User != Mail.Account && PersonalId(target.User) && !string.IsNullOrEmpty(target.Ticket), "申请资料不完整");
            if (accept)
            {
                var latest = Invitation(target.Invitation);
                Require(Mail.FindContact(target.User)?.OrdinaryFriend != true && latest != null && latest.User == target.User && latest.Ticket == target.Ticket &&
                    latest.Scene == target.Scene, "好友申请已失效");
            }
            var person = new Writer().Text(1, target.User, 512).Text(accept ? 2 : 3, target.Ticket, 65536);
            var req = Request().UInt(2, accept ? 3u : 2u).UInt(3, 1).Child(4, person);
            if (accept || string.IsNullOrEmpty(greeting)) req.Bytes(5, Empty);
            else req.Text(5, greeting, 4096);
            await Exchange(137, "verifyuser", req.UInt(6, 1).Packed(7, new[] { target.Scene }), ct).ConfigureAwait(false);
            if (accept) lock (acceptedInvites) acceptedInvites.Add(target.Invitation.ServerId);
        }

        internal async Task DeleteFriendAsync(string id, CancellationToken ct)
        {
            await settingGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await ExactFriend(id, ct).ConfigureAwait(false);
                var value = new Writer().Child(1, new Writer().Text(1, id, 256));
                await WriteContact(Contact.Log(4, value.Build()), ct).ConfigureAwait(false);
            }
            finally { settingGate.Release(); }
        }

        internal async Task<byte[]> OpenImRawAsync(string id, string room, CancellationToken ct)
        {
            Require(Identity(id, 256).EndsWith("@openim", StringComparison.Ordinal) && id.IndexOf('@') == id.Length - 7 && id.Length > 7,
                "企业联系人无效");
            var request = new Writer().Text(1, id, 256);
            if (room != null)
            {
                Require(ChatMessage.Group(room), "群聊无效");
                request.Text(2, room, 256);
            }
            return await Call(881, "getopenimcontact", request.Build(), ct).ConfigureAwait(false);
        }

        internal async Task<Contact> OpenImAsync(string id, string room, CancellationToken ct)
        {
            var reply = new Proto(await OpenImRawAsync(id, room, ct).ConfigureAwait(false));
            CheckWrite(reply.UInt(1));
            var p = reply.Child(2);
            Require(p.Limited(1, 256, true) == id, "企业联系人不匹配");
            var person = new Writer().Child(1, new Writer().Text(1, id, 256));
            foreach (int field in new[] { 2, 4, 5, 6 })
            {
                var text = p.Limited(field, field < 5 ? 4096 : 8192);
                if (text == null) continue;
                if (field < 5) person.Child(field == 2 ? 2 : 10, new Writer().Bytes(1, Utf8.GetBytes(text)));
                else person.Bytes(field == 5 ? 39 : 40, Utf8.GetBytes(text));
            }
            ct.ThrowIfCancellationRequested();
            Mail.UpdateContact(new Contact(new Proto(person.Build())));
            return Mail.FindContact(id);
        }

        internal async Task<Dictionary<string, byte[]>> AvatarsAsync(string[] users, CancellationToken ct)
        {
            var ids = users.ToArray();
            Require(ids.Length >= 1 && ids.Length <= 2 && ids.Distinct().Count() == ids.Length, "头像数量无效");
            var request = Request().UInt(2, (uint)ids.Length);
            foreach (var id in ids) request.Child(3, new Writer().Text(1, Identity(id, 256), 256));
            var p = await Exchange(123, "batchgetheadimg", request, ct).ConfigureAwait(false);
            var result = new Dictionary<string, byte[]>();
            foreach (var pair in p.Children(3, ids.Length))
            {
                string id = pair.SkString(2);
                byte[] bytes = pair.Unbuffer(1);
                Require(ids.Contains(id) && !result.ContainsKey(id) && bytes.Length > 0 && bytes.Length <= 2097152, "头像不匹配");
                result.Add(id, bytes);
            }
            Require(p.UInt(2) == (uint)result.Count, "头像数量不匹配");
            return result;
        }

        internal async Task<byte[]> ProfileCodeAsync(string id, CancellationToken ct)
        {
            Require(id == Mail.Account || IsRoom(id), "只能查看本人或普通群聊二维码");
            var p = await Exchange(168, "getqrcode", Request().Child(2, new Writer().Text(1, id, 256))
                .UInt(3, 994).UInt(4, 0), ct).ConfigureAwait(false);
            Require(p.Has(2), "服务端未返回二维码图片");
            var bytes = p.Unbuffer(2);
            Require(bytes.Length > 0 && bytes.Length <= 2097152, "二维码图片无效");
            return bytes;
        }

        internal async Task SetPersonalFieldAsync(int field, string value, CancellationToken ct)
        {
            Require(field >= 1 && field <= 3 && value != null && !value.Any(c => char.IsControl(c) &&
                !(field == 2 && c == '\n')), "个人资料格式错误");
            if (field == 1) Require(!string.IsNullOrWhiteSpace(value) && Utf8.GetByteCount(value) <= 64, "昵称为空或过长");
            if (field == 2) Require(value.Sum(c => char.IsLowSurrogate(c) ? 0 : c <= 127 ? 1 : 2) <= 60, "签名不能超过 30 个汉字或 60 个英文字母");
            if (field == 3) Require(Utf8.GetByteCount(value) <= 16, "拍一拍后缀过长");
            var payload = field == 3 ? new Writer().Bytes(1, Utf8.GetBytes(value)) :
                new Writer().UInt(1, (uint)field).Bytes(2, Utf8.GetBytes(value));
            await WriteContact(Contact.Log(field == 3 ? 222u : 64u, payload.Build()), ct).ConfigureAwait(false);
        }

        internal async Task UploadAvatarAsync(byte[] jpeg, CancellationToken ct)
        {
            Require(jpeg.Length >= 4 && jpeg.Length <= 10485760 && jpeg[0] == 255 && jpeg[1] == 216 &&
                jpeg[jpeg.Length - 2] == 255 && jpeg[jpeg.Length - 1] == 217, "头像格式无效");
            string digest = CdnChannel.Digest(jpeg);
            int rounds = 0;
            for (int offset = 0; offset < jpeg.Length; )
            {
                Require(++rounds <= 128, "头像分片过多");
                int count = Math.Min(192 * 1024, jpeg.Length - offset);
                var bytes = new byte[count];
                Buffer.BlockCopy(jpeg, offset, bytes, 0, count);
                var request = Request().UInt(2, (uint)jpeg.Length).UInt(3, (uint)offset).UInt(4, 1)
                    .Buffer(5, bytes).Text(6, digest, 32).Text(7, Mail.Account, 256).Text(10, digest, 32).UInt(11, 0);
                var reply = await Exchange(157, "uploadhdheadimg", request, ct).ConfigureAwait(false);
                var total = reply.Optional(2) ?? 0;
                var next = Narrow(reply.Optional(3) ?? 0);
                Require((total == 0 || total == (uint)jpeg.Length) && next <= offset + count, "头像分片长度不匹配");
                if (!string.IsNullOrEmpty(reply.Limited(5, 8192)))
                {
                    Require(offset + count == jpeg.Length, "头像提前结束");
                    return;
                }
                Require(next > offset, "头像分片没有进展");
                offset = (int)next;
            }
        }
    }
}
