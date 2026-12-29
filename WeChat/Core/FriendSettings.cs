using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    internal enum FriendOption : uint
    {
        Block = 8, Star = 64, HideMyPosts = 0x100, HideTheirPosts = 0x10000, ChatsOnly = 0x800000
    }

    public sealed partial class Contact
    {
        internal bool OrdinaryFriend => Saved == true && !Id.Contains("@") && Id != "filehelper" &&
            !Id.Any(char.IsWhiteSpace) && PeerClassifier.Classify(Id, this) == PeerKind.Personal;

        internal void CheckFriend()
        {
            Require(OrdinaryFriend && Snapshot != null && Snapshot.SkString(1) == Id &&
                Snapshot.UInt(7) == uint.MaxValue && Snapshot.UInt32(8) == Flags, "请先刷新普通好友资料");
            if (Snapshot.Has(89))
                foreach (var row in Snapshot.Child(89).Items(2))
                    foreach (var field in new Proto(row).Items(4))
                    {
                        uint n = Narrow(new Proto(field).UInt(1));
                        Require(n != 8, "此设置需要在官方微信中修改");
                    }
        }

        internal byte[] FriendChange(FriendOption setting, bool on)
        {
            Require(setting == FriendOption.Star || setting == FriendOption.Block, "无效的好友设置");
            CheckFriend();
            Require(Enumerable.Range(1, 14).All(Snapshot.Has), "好友资料不完整");
            var bit = (uint)setting;
            uint next = on ? Flags | bit : Flags & ~bit;
            if (next == Flags) return null;
            return Log(2, Snapshot.ChangeNumbers(new Dictionary<int, ulong> { [8] = next }));
        }

        internal byte[] Rename(string oldValue, string next)
        {
            // A fresh complete ModContact can carry remark metadata in field 89.
            // Only unresolved contact flags prevent the opcode 2 submission.
            CheckFriend();
            Require(Enumerable.Range(1, 14).All(Snapshot.Has), "好友资料不完整");
            Require(next != null && next == next.Trim() && !next.Any(char.IsControl) &&
                Utf8.GetByteCount(next) <= 256, "备注含有无效字符或超过 256 字节");
            if (Remark == next) return null;
            Require((Remark ?? "") == (oldValue ?? ""), "备注已在其他设备上更改，请刷新后重试");
            return Log(2, Snapshot.ChangeStrings(new Dictionary<int, string>
                { [10] = next, [11] = "", [12] = "" }));
        }
    }

    public sealed partial class AccountClient
    {
        private Task<byte[]> ContactRpcRawAsync(int op, byte[] body, CancellationToken ct)
        {
            switch (op)
            {
                case 681: return Call(op, "oplog", body, ct);
                case 3990: return Call(op, "batchmodcontacttype", body, ct);
                default: throw new ArgumentOutOfRangeException(nameof(op));
            }
        }

        private static void CheckWrite(ulong value)
        {
            int code = unchecked((int)value);
            Require(value <= uint.MaxValue || unchecked((ulong)(long)code) == value, "设置回执无效");
            if (code != 0) throw new ServiceException(code);
        }

        private async Task WriteContact(byte[] request, CancellationToken ct)
        {
            var reply = new Proto(await ContactRpcRawAsync(681, request, ct).ConfigureAwait(false));
            CheckWrite(reply.UInt(1));
            var ret = reply.Child(2);
            var values = ret.Numbers(2).Take(2).ToList();
            Require(ret.UInt(1) == 1 && values.Count == 1, "设置回执数量不符");
            CheckWrite(values[0]);
        }

        private async Task<Contact> ExactFriend(string id, CancellationToken ct)
        {
            Require(id != Mail.Account && id != "filehelper" && !Identity(id, 256).Contains("@") &&
                PeerClassifier.Classify(id, Mail.FindContact(id)) == PeerKind.Personal, "只能修改普通好友资料");
            var friend = await ProfileAsync(id, ct).ConfigureAwait(false);
            Require(friend != null && friend.Id == id && friend.OrdinaryFriend, "未找到匹配的普通好友");
            return friend;
        }

        internal async Task<bool> ChangeRemarkAsync(string id, string previous, string next, CancellationToken ct)
        {
            await settingGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var before = await ExactFriend(id, ct).ConfigureAwait(false);
                var change = before.Rename(previous, next);
                if (change == null) return true;
                await WriteContact(change, ct).ConfigureAwait(false);
                return (await ExactFriend(id, ct).ConfigureAwait(false)).Remark == next;
            }
            finally { settingGate.Release(); }
        }

        internal async Task<bool> ChangeFriendAsync(string id, FriendOption option, bool on, CancellationToken ct)
        {
            await settingGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var before = await ExactFriend(id, ct).ConfigureAwait(false);
                before.CheckFriend();
                if (option == FriendOption.Star || option == FriendOption.Block)
                {
                    var change = before.FriendChange(option, on);
                    if (change == null) return true;
                    await WriteContact(change, ct).ConfigureAwait(false);
                }
                else
                {
                    Require(option == FriendOption.HideMyPosts || option == FriendOption.HideTheirPosts ||
                        option == FriendOption.ChatsOnly, "好友权限选项无效");
                    if (before.Flag((uint)option) == on) return true;
                    uint action = on ? 1u : 2u;
                    var item = new Writer().Text(1, id, 256).UInt(2, (uint)option).UInt(3, action);
                    var request = new Writer().Bytes(1, transport.CreateBaseRequest()).UInt(2, 1).Child(3, item);
                    var p = new Proto(await ContactRpcRawAsync(3990, request.Build(), ct).ConfigureAwait(false));
                    CheckWrite(p.Child(1).UInt(1));
                    Require(p.UInt(2) == 1, "好友权限回执数量不符");
                    var result = p.Child(3);
                    var echo = result.Child(2);
                    Require(echo.Text(1) == id && echo.UInt(2) == (uint)option && echo.UInt(3) == action,
                        "好友权限回执不匹配");
                    result.Optional(3);
                    CheckWrite(result.UInt(1));
                }
                return (await ExactFriend(id, ct).ConfigureAwait(false)).Flag((uint)option) == on;
            }
            finally { settingGate.Release(); }
        }
    }
}
