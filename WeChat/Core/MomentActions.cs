using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    internal enum MomentAction { Like, Unlike, Comment, Reply, RemoveComment }

    internal sealed class MomentUnavailableException : Exception
    {
        internal MomentUnavailableException() : base("这条动态的详情暂不可用") { }
    }

    internal sealed class MomentResult
    {
        internal Moment Post;
        internal bool Verified;
    }

    public sealed partial class AccountClient
    {
        private static long momentSequence;
        private readonly SemaphoreSlim momentWrite = new SemaphoreSlim(1, 1);

        // The timeline can contain entries that are not ordinary personal posts.
        // A readable entry is not necessarily a valid target for a reaction.
        internal bool CanInteract(Moment post)
        {
            return post != null && post.Reader == Mail.Account && post.Id != 0 && post.Time != 0 &&
                Utf8.GetByteCount(post.Author) <= 256 && !post.Author.Any(char.IsWhiteSpace) &&
                !post.Author.Contains("@") && post.Author != "filehelper" && !Mail.Account.Contains("@") &&
                (post.Author == Mail.Account ||
                    PeerClassifier.Classify(post.Author, Mail.FindContact(post.Author)) == PeerKind.Personal);
        }

        internal async Task<Moment> PostAsync(Moment previous, CancellationToken ct)
        {
            Require(CanInteract(previous), "动态与账号不匹配");
            var req = new Writer().Bytes(1, transport.CreateBaseRequest()).UInt(2, previous.Id).UInt(3, 0);
            var p = new Proto(await Call(210, "mmsnsobjectdetail", req.Build(), ct).ConfigureAwait(false));
            p.CheckStatus();
            var bytes = p.MaybeBytes(2);
            if (bytes == null || bytes.Length == 0) throw new MomentUnavailableException();
            var item = new Proto(bytes);
            var id = item.Optional(1) ?? 0;
            if (id == 0) throw new MomentUnavailableException();
            Require(id == previous.Id, "动态编号不匹配");
            if ((item.Optional(17) ?? 0) != 0 || (item.Optional(25) ?? 0) != 0)
                throw new MomentUnavailableException();
            Require(item.Text(2) == previous.Author && item.UInt(4) == previous.Time, "动态已改变或不可见");
            return new Moment(item, Mail.Account);
        }

        private static ulong SignedId(int n) => unchecked((ulong)(long)n);

        private byte[] PostReaction(Moment post, MomentAction action, string text, MomentReply target, string nickname)
        {
            var basis = new Writer().Bytes(1, transport.CreateBaseRequest());
            if (action == MomentAction.Unlike || action == MomentAction.RemoveComment)
            {
                var op = new Writer().UInt(1, post.Id).UInt(2, action == MomentAction.Unlike ? 5u : 4u);
                if (action == MomentAction.RemoveComment)
                    op.Buffer(3, new Writer().UInt(1, SignedId(target.Id)).Build());
                return basis.UInt(2, 1).Child(3, op).Build();
            }
            var utc = Now;
            var tag = string.Format(CultureInfo.InvariantCulture, "sns_comment:{0}_{1}_{2}", post.Id, utc,
                Interlocked.Increment(ref momentSequence));
            var actor = new Writer().Text(1, Mail.Account, 256).Text(2, post.Author, 256).Text(3, nickname, 1024)
                .Text(4, post.Author, 256).UInt(5, action == MomentAction.Like ? 1u : 2u)
                .UInt(6, 0).UInt(7, target?.Time ?? utc).Bytes(8, Utf8.GetBytes(text ?? ""));
            if (target != null)
            {
                tag += target.Id.ToString(CultureInfo.InvariantCulture);
                actor.UInt(9, SignedId(target.Id)).UInt(12, target.LongId);
            }
            var group = new Writer().UInt(1, post.Id).Child(3, actor.UInt(23, 0));
            if (target != null)
            {
                Require(Utf8.GetByteCount(target.Nickname ?? "") <= 1024, "评论昵称过长");
                group.Child(4, new Writer().Text(1, target.Author, 256).Bytes(3, Utf8.GetBytes(target.Nickname ?? ""))
                    .UInt(5, target.Kind).UInt(6, target.Source));
            }
            return basis.Child(2, group).Text(3, tag, 256).Build();
        }

        private bool ReactionConfirmed(Moment before, Moment after, MomentAction action, string text, MomentReply target)
        {
            if (action == MomentAction.Like) return after.Liked;
            if (action == MomentAction.Unlike) return !after.Liked && after.AllLikes;
            if (action == MomentAction.RemoveComment)
                return after.AllComments && !after.Responses.Any(c => c.Id == target.Id ||
                    target.LongId != 0 && c.LongId == target.LongId);
            return before.AllComments && after.Responses.Count(c => c.Author == Mail.Account && c.Identified &&
                c.Text == text && c.Answers(target) && !before.Responses.Any(old =>
                    c.Id != 0 && old.Id == c.Id || c.LongId != 0 && old.LongId == c.LongId)) == 1;
        }

        // A button press authorizes at most one request. Preflight and readback
        // are reads only, even if the original response was ambiguous.
        internal async Task<MomentResult> ReactAsync(Moment post, MomentAction action, string text,
            MomentReply target, CancellationToken ct)
        {
            Require(CanInteract(post), "动态与账号不匹配");
            bool comment = action == MomentAction.Comment || action == MomentAction.Reply;
            bool remove = action == MomentAction.RemoveComment;
            Require(comment || remove || action == MomentAction.Like || action == MomentAction.Unlike, "无效的朋友圈操作");
            Require(comment ? !string.IsNullOrWhiteSpace(text) && !text.Contains("\0") &&
                Utf8.GetByteCount(text) <= 65536 : string.IsNullOrEmpty(text), "评论为空或过长");
            Require((target != null) == (remove || action == MomentAction.Reply), "评论目标不符");
            if (target != null)
                Require(post.Responses.Contains(target) && target.Identified && !string.IsNullOrEmpty(target.Author) &&
                    (remove ? target.Author == Mail.Account && target.Id != 0 : target.Time != 0), "不能操作该评论");
            Require(await momentWrite.WaitAsync(0, ct).ConfigureAwait(false), "有一条朋友圈操作正在处理中");
            try
            {
                var before = await PostAsync(post, ct).ConfigureAwait(false);
                Require(before.SameContent(post), "动态内容已改变，请刷新后重试");
                if (target != null)
                {
                    var exact = before.Responses.Where(c => c.Same(target)).ToList();
                    Require(exact.Count == 1, "原评论已改变或不可见");
                    target = exact[0];
                    if (remove) Require(before.AllComments && before.Responses.Count(c => c.Id == target.Id) == 1,
                        "无法核对评论编号");
                    else if (target.Author != Mail.Account)
                    {
                        var friend = await ExactFriend(target.Author, ct).ConfigureAwait(false);
                        Require(friend.Blocked == false, "对方在黑名单中");
                    }
                }
                if (action == MomentAction.Like || action == MomentAction.Unlike)
                {
                    Require(before.Liked || before.AllLikes, "无法核对点赞状态");
                    if (before.Liked == (action == MomentAction.Like))
                        return new MomentResult { Post = before, Verified = true };
                }
                bool undo = remove || action == MomentAction.Unlike;
                string nickname = null;
                if (!undo)
                {
                    var own = await ProfileAsync(Mail.Account, ct).ConfigureAwait(false);
                    nickname = own?.Nickname;
                    Require(!string.IsNullOrWhiteSpace(nickname), "未能读取本人昵称");
                }
                var data = PostReaction(before, action, text, target, nickname);
                var raw = await Call(undo ? 218 : 213, undo ? "mmsnsobjectop" : "mmsnscomment", data, ct).ConfigureAwait(false);
                new Proto(raw).CheckStatus();
                var result = new MomentResult();
                try
                {
                    result.Post = await PostAsync(before, ct).ConfigureAwait(false);
                    result.Verified = before.SameContent(result.Post) &&
                        ReactionConfirmed(before, result.Post, action, text, target);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // The write already received a success status. A failed
                    // readback must not present the submission as safe to retry.
                }
                return result;
            }
            finally { momentWrite.Release(); }
        }
    }
}
