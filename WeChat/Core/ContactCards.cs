using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    // A selection is bound to one account and destination. Keep the public
    // fields only. Contact remarks, signatures and tickets never enter the XML.
    internal sealed class ContactCard
    {
        internal readonly string Owner, Destination, Id, Nickname, Alias, Avatar;

        internal static Uri AvatarUri(string address)
        {
            Uri uri;
            if (string.IsNullOrEmpty(address) || address.Length > 2048 || address.Any(char.IsControl) ||
                address.Contains("\\") || address.Contains("#") ||
                !Uri.TryCreate(address, UriKind.Absolute, out uri) || uri.IsLoopback || !uri.IsDefaultPort ||
                uri.HostNameType != UriHostNameType.Dns || !string.IsNullOrEmpty(uri.UserInfo) ||
                (uri.Scheme != "http" && uri.Scheme != "https") ||
                !(uri.Host.EndsWith(".qlogo.cn", StringComparison.OrdinalIgnoreCase) ||
                  uri.Host.EndsWith(".qpic.cn", StringComparison.OrdinalIgnoreCase) ||
                  uri.Host == "mmhead.c2c.wechat.com" || uri.Host == "mmhead.hk.wechat.com"))
                return null;
            return uri;
        }

        internal ContactCard(string owner, string destination, Contact contact)
        {
            Owner = Identity(owner, 256);
            Destination = Identity(destination, 256);
            Require(contact?.OrdinaryFriend == true && contact.Blocked == false && contact.Id != owner &&
                (contact.FlagMask & 9) == 9, "仅支持分享普通好友名片");
            Id = Identity(contact.Id, 256);
            Nickname = contact.Nickname;
            Require(!string.IsNullOrWhiteSpace(Nickname) && !Nickname.Any(char.IsControl) &&
                Utf8.GetByteCount(Nickname) <= 4096, "没有可用的好友昵称");
            Alias = contact.Alias ?? "";
            Require(!Alias.Any(char.IsControl) && Utf8.GetByteCount(Alias) <= 256, "公开微信号无效");
            var uri = AvatarUri(contact.SmallAvatarUrl);
            Avatar = uri != null && uri.Query.Length == 0 ? uri.AbsoluteUri : "";
        }

        internal string Xml()
        {
            var node = new XElement("msg", new XAttribute("bigheadimgurl",""), new XAttribute("smallheadimgurl",Avatar),
                new XAttribute("username",Id), new XAttribute("nickname",Nickname), new XAttribute("sex",0),
                new XAttribute("antispamticket",""), new XAttribute("fullpy",""), new XAttribute("shortpy",""),
                new XAttribute("alias",Alias), new XAttribute("imagestatus",Avatar.Length == 0 ? 0 : 3),
                new XAttribute("scene",17), new XAttribute("province",""), new XAttribute("city",""),
                new XAttribute("sign",""), new XAttribute("certflag",0), new XAttribute("certinfo",""),
                new XAttribute("brandIconUrl",""), new XAttribute("brandHomeUrl",""),
                new XAttribute("brandSubscriptConfigUrl",""), new XAttribute("brandFlags",""),
                new XAttribute("regionCode",""), new XAttribute("biznamecardinfo",""));
            var xml = "<?xml version=\"1.0\"?>\n" + node.ToString(SaveOptions.DisableFormatting);
            Require(Utf8.GetByteCount(xml) <= 65536, "名片内容过长");
            return xml;
        }
    }

    public sealed partial class AccountClient
    {
        internal bool CanShareCard(string destination)
        {
            if (string.IsNullOrEmpty(destination) || destination == Mail.Account || destination.Any(char.IsWhiteSpace))
                return false;
            var person = Mail.FindContact(destination);
            var kind = PeerClassifier.Classify(destination, person);
            return kind == PeerKind.Group || kind == PeerKind.Personal &&
                !destination.Contains("@") && person?.Blocked != true;
        }

        internal async Task<ContactCard> PrepareCardAsync(string destination, string id, CancellationToken ct)
        {
            Require(CanShareCard(destination), "当前会话不支持发送好友名片");
            var person = await ExactFriend(id, ct).ConfigureAwait(false);
            return new ContactCard(Mail.Account, destination, person);
        }

        internal async Task SendCardAsync(ContactCard preview, string destination, CancellationToken ct)
        {
            Require(preview != null && preview.Owner == Mail.Account && preview.Destination == destination,
                "名片或接收会话已改变");
            var current = await PrepareCardAsync(destination, preview.Id, ct).ConfigureAwait(false);
            string xml = preview.Xml();
            Require(current.Xml() == xml && CanShareCard(destination), "资料已变化，请重新选择名片");
            var item = OutgoingMessage.Card(destination, 42, xml, Now,
                OutgoingMessage.ComputeClientId(Guid.NewGuid().ToByteArray()));
            var result = await SendAsync(item, ct).ConfigureAwait(false);
            Require(result.Accepted, "未取得名片发送回执");
        }
    }
}
