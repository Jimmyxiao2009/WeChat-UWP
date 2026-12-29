using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    using System.Xml.Linq;

    internal sealed class MomentNotices
    {
        internal readonly List<string> Lines = new List<string>();
        internal uint Through;
        internal int Changed, Skipped;
        internal byte[] Cursor;
        internal bool More;
    }

    public sealed partial class AccountClient
    {
        internal async Task<Moment[]> PinnedPostsAsync(string author, CancellationToken ct)
        {
            Identity(author, 256);
            var result = new List<Moment>();
            var seen = new HashSet<ulong> { 0 };
            ulong cursor = 0;
            for (int page = 0; page < 10; page++)
            {
                var p = await Exchange(7678, "mmsnstoplist", Request().Text(2, author, 256).UInt(3, cursor), ct).ConfigureAwait(false);
                result.AddRange(ReadPinned(p, 2, author, Mail.Account));
                cursor = p.Optional(3) ?? 0;
                if (cursor == 0) cursor = p.Optional(4) ?? 0;
                if (cursor == 0) return result.GroupBy(m => m.Id).Select(g => g.First()).ToArray();
                Require(seen.Add(cursor), "置顶列表翻页未前进");
            }
            throw new System.IO.InvalidDataException("置顶列表页数过多");
        }

        internal static IEnumerable<Moment> ReadPinned(Proto p, int field, string author, string owner)
        {
            var posts = new List<Moment>();
            foreach (var raw in p.Children(field, 100))
            {
                if ((raw.Optional(17) ?? 0) != 0 || (raw.Optional(25) ?? 0) != 0 || raw.Text(2) != author) continue;
                try { posts.Add(new Moment(raw, owner)); }
                catch (Exception ex) when (ex is System.IO.InvalidDataException || ex is System.Xml.XmlException ||
                    ex is System.Text.DecoderFallbackException || ex is UriFormatException) { }
            }
            return posts;
        }

        internal async Task ChangeOwnPostAsync(Moment post, bool? pin, CancellationToken ct)
        {
            Require(CanInteract(post) && post.Author == Mail.Account, "只能操作自己的动态");
            await momentWrite.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var fresh = await PostAsync(post, ct).ConfigureAwait(false);
                Require(post.SameContent(fresh), "动态已改变，请刷新后重试");
                if (pin.HasValue)
                    await Exchange(11969, "mmsnsstickyontop", Request().UInt(2, post.Id).UInt(3, pin.Value ? 1u : 2u), ct)
                        .ConfigureAwait(false);
                else
                    await Exchange(218, "mmsnsobjectop", Request().UInt(2, 1).Child(3, new Writer().UInt(1, post.Id).UInt(2, 1)), ct)
                        .ConfigureAwait(false);
            }
            finally { momentWrite.Release(); }
        }

        internal async Task<Moment> PublishMomentAsync(string text, bool onlyMe, CancellationToken ct)
        {
            Require(!string.IsNullOrWhiteSpace(text) && Utf8.GetByteCount(text) <= 65536, "请输入有效的朋友圈文字");
            uint time = Now, privacy = onlyMe ? 1u : 0u;
            string tag = CdnChannel.Digest(Utf8.GetBytes("publish_" + time + "_1"));
            var xml = new XElement("TimelineObject", new XElement("id", 0), new XElement("username", Mail.Account),
                new XElement("createTime", time), new XElement("contentDesc", text), new XElement("contentDescShowType", 0),
                new XElement("contentDescScene", 0), new XElement("private", privacy),
                new XElement("sourceUserName", ""), new XElement("sourceNickName", ""),
                new XElement("publicPhotoAccountUserName", ""), new XElement("publicPhotoAccountNickName", ""),
                new XElement("sightFolded", 0), new XElement("showFlag", 0),
                new XElement("ContentObject", new XElement("contentStyle", 2), new XElement("title", ""),
                    new XElement("description", ""), new XElement("mediaList")));
            var req = Request().Buffer(2, Utf8.GetBytes(xml.ToString(SaveOptions.DisableFormatting)))
                .UInt(5, privacy).UInt(6, 0).Text(7, tag, 32).UInt(9, 0);
            var p = await Exchange(209, "mmsnspost", req, ct).ConfigureAwait(false);
            var post = new Moment(p.Child(2), Mail.Account);
            Require(post.Author == Mail.Account && post.Time > 0 && post.Body == text, "发布结果不匹配，请先核对相册");
            return post;
        }

        internal async Task<MomentNotices> MomentChangesAsync(MomentNotices previous, CancellationToken ct)
        {
            var before = previous?.Cursor ?? Empty;
            var p = await Exchange(214, "mmsnssync", Request().UInt(2, 256)
                .Buffer(3, before.Length == 0 ? new byte[] { 0 } : before), ct).ConfigureAwait(false);
            var page = new MomentNotices { More = (p.Optional(3) ?? 0) != 0 };
            page.Cursor = SyncPage.Merge(before, p.Has(4) ? p.Unbuffer(4) : Empty, false);
            Require(!page.More || !page.Cursor.SequenceEqual(before), "朋友圈同步未前进");
            if (!p.Has(2)) return page;
            var list = p.Child(2);
            var commands = list.Children(2, 2048).ToArray();
            Require((list.Optional(1) ?? (uint)commands.Length) == (uint)commands.Length, "朋友圈通知数量不符");
            foreach (var cmd in commands)
            {
                var op = cmd.Int32(1);
                if (op != 45 && op != 46) { page.Skipped++; continue; }
                var payload = new Proto(cmd.Unbuffer(2));
                Require(payload.UInt(1) != 0, "动态编号无效");
                if (op == 45) { page.Changed++; continue; }
                var action = payload.Child(3);
                var kind = action.Optional(5);
                if (kind != 1 && kind != 2) { page.Skipped++; continue; }
                uint time = action.UInt32(7);
                string from = Identity(action.Limited(1, 512, true));
                if (time == 0 || time > Now + 300) { page.Skipped++; continue; }
                if (from == Mail.Account) continue;
                string name = MessageCard.Clean(action.Limited(3, 1024), 80) ?? Mail.PeerName(from);
                string summary = kind == 1 ? "赞了动态" : "评论  " + action.Limited(8, 65536);
                page.Through = Math.Max(page.Through, time);
                page.Lines.Add(DateTimeOffset.FromUnixTimeSeconds(time).ToLocalTime().ToString("MM-dd HH:mm") +
                    "  " + name + "\n" + summary);
            }
            return page;
        }

        internal async Task ReadMomentNoticesAsync(MomentNotices page, CancellationToken ct)
        {
            Require(page != null && page.Through > 0 && page.Skipped == 0 && !page.More, "请先加载完整通知");
            var function = new Writer().Text(1, "MomentsUnreadMsgStatus", 64)
                .Text(2, page.Through.ToString(System.Globalization.CultureInfo.InvariantCulture), 32);
            var req = Request().UInt(2, 7).Text(3, Mail.Account, 256).Text(4, Mail.Account, 256)
                .Text(5, TaskId(), 64).Child(8, function);
            await Exchange(251, "statusnotify", req, ct).ConfigureAwait(false);
        }
    }
}
