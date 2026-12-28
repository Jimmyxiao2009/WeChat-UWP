using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    public enum ChatSetting { Pin, Mute, Fold }

    public sealed partial class Contact
    {
        internal Contact(string account, byte[] profile)
        {
            var reply = new Proto(profile);
            reply.CheckStatus();
            var p = reply.Child(2);
            Id = Identity(p.SkString(2));
            Require(Id == account, "资料账号不符");
            Nickname = p.SkString(3);
            Gender = (uint?)p.Optional(10);
            Province = p.Text(11);
            City = p.Text(12);
            Signature = p.Text(13);
            Alias = p.Text(27);
            Country = p.Text(38);
            if (reply.Has(3))
            {
                var extra = reply.Child(3);
                LargeAvatarUrl = extra.Text(9);
                SmallAvatarUrl = extra.Text(10);
            }
        }

        internal bool? Setting(ChatSetting setting) => setting == ChatSetting.Pin ? Pinned :
            setting == ChatSetting.Mute ? Muted : Folded;

        private static byte[] Log(uint op, byte[] payload) => new Writer().Child(1,
            new Writer().UInt(1, 1).Child(2, new Writer().UInt(1, op).Buffer(2, payload))).Build();

        private byte[] GroupFlag(uint op, bool on) => Log(op, new Writer()
            .Child(1, new Writer().Text(1, Id, 256)).UInt(2, on ? 1u : 0u).Build());

        internal List<byte[]> Changes(ChatSetting action, bool on)
        {
            var requests = new List<byte[]>();
            var p = Snapshot;
            bool room = Id.EndsWith("@chatroom", StringComparison.Ordinal);
            Require(p != null && p.SkString(1) == Id && (room || !Id.Contains("@")) &&
                Id != "filehelper" && !Id.Any(char.IsWhiteSpace) && PeerClassifier.Classify(Id, this) ==
                (room ? PeerKind.Group : PeerKind.Personal), "仅支持普通好友及已加入的微信群");
            if (Setting(action) == on) return requests;
            const uint pin = 0x800, mute = 0x200, groupFold = 0x10000000, directFold = 0x80;
            Require(p.UInt(7) == uint.MaxValue && (p.UInt32(8) & (room ? 2u : 1u)) != 0, "联系人标志不完整");
            var flag = p.UInt32(8);
            if (room && action == ChatSetting.Mute)
            {
                requests.Add(GroupFlag(20, !on));
                if (!on && Folded == true) requests.Add(GroupFlag(74, false));
                return requests;
            }
            if (room && action == ChatSetting.Fold)
            {
                requests.Add(GroupFlag(74, on));
                if (!on || Pinned != true) return requests;
            }
            Require(Enumerable.Range(1, 14).All(p.Has), "联系人快照不完整");
            if (p.Has(89))
            {
                foreach (var control in p.Child(89).Items(2))
                    foreach (var field in new Proto(control).Items(4))
                    {
                        ulong id = new Proto(field).Optional(1) ?? 0;
                        Require(id != 8 && id != 83, "设置受版本控制，请在官方微信中修改");
                    }
            }
            uint? secondary = null;
            if (p.Has(82) || p.Has(83))
            {
                Require(p.UInt(82) == ulong.MaxValue || p.UInt(82) == uint.MaxValue, "联系人附加标志不完整");
                secondary = p.UInt32(83);
            }
            switch (action)
            {
                case ChatSetting.Pin:
                    flag = on ? flag | pin : flag & ~pin;
                    if (on && Folded == true)
                    {
                        if (room) requests.Add(GroupFlag(74, false));
                        else if (secondary.HasValue) secondary &= ~directFold;
                        flag &= ~groupFold;
                    }
                    break;
                case ChatSetting.Mute:
                    flag = on ? flag | mute : flag & ~mute;
                    if (!on && secondary.HasValue) secondary &= ~directFold;
                    break;
                case ChatSetting.Fold:
                    if (room) flag = (flag | groupFold) & ~pin;
                    else
                    {
                        Require(secondary.HasValue, "缺少会话折叠标志");
                        flag = on ? flag & ~pin : flag & ~groupFold;
                        secondary = on ? secondary | directFold : secondary & ~directFold;
                    }
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(action));
            }
            var changes = new Dictionary<int, ulong> { [8] = flag };
            if (secondary.HasValue && (action != ChatSetting.Mute || p.UInt(83) != secondary.Value))
            {
                changes[82] = ulong.MaxValue;
                changes[83] = secondary.Value;
            }
            requests.Add(Log(2, p.ChangeNumbers(changes)));
            return requests;
        }
    }

    public sealed partial class AccountClient
    {
        private readonly SemaphoreSlim settingGate = new SemaphoreSlim(1, 1);

        public async Task<Contact> ProfileAsync(string id, CancellationToken ct)
        {
            if (id == Mail.Account)
            {
                var req = new Writer().Bytes(1, transport.CreateBaseRequest()).Text(2, id, 512).Build();
                var contact = new Contact(id, await Call(302, "getprofile", req, ct).ConfigureAwait(false));
                Mail.UpdateContact(contact);
                return Mail.FindContact(id);
            }
            return (await ContactsAsync(new[] { id }, ct).ConfigureAwait(false)).Contacts.SingleOrDefault();
        }

        // One explicit UI gesture, a fresh exact lookup, and at most one submission
        // of each command. Partial or ambiguous receipts must never go into a retry loop.
        public async Task<bool> ChangeSettingAsync(string id, ChatSetting setting, bool on, CancellationToken ct)
        {
            await settingGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Require(id != Mail.Account, "不能修改自己的会话设置");
                var contact = await ProfileAsync(id, ct).ConfigureAwait(false);
                Require(contact != null, "无法取得会话最新设置");
                var requests = contact.Changes(setting, on);
                foreach (var request in requests)
                {
                    var reply = new Proto(await Call(681, "oplog", request, ct).ConfigureAwait(false));
                    int code = reply.Int32(1);
                    if (code != 0) throw new ServiceException(code);
                    var ret = reply.Child(2);
                    var values = ret.Numbers(2).Take(2).ToList();
                    Require(ret.UInt(1) == 1 && values.Count == 1, "会话设置回执数量不符");
                    int item = unchecked((int)values[0]);
                    if (item != 0) throw new ServiceException(item);
                }
                if (requests.Count == 0) return true;
                return (await ProfileAsync(id, ct).ConfigureAwait(false))?.Setting(setting) == on;
            }
            finally { settingGate.Release(); }
        }
    }
}
