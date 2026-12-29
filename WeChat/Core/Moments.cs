using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace WeChat.Core
{
    internal sealed class MomentReply
    {
        internal readonly string Author, Nickname, Text, ReplyTo;
        internal readonly int Id, Parent;
        internal readonly ulong LongId, LongParent;
        internal readonly uint Time, Kind, Source;
        internal bool Identified => Id != 0 || LongId != 0;
        internal bool Same(MomentReply other) => other != null && Identified && Author == other.Author &&
            Id == other.Id && LongId == other.LongId && Time == other.Time && Text == other.Text &&
            Parent == other.Parent && LongParent == other.LongParent && ReplyTo == other.ReplyTo &&
            Kind == other.Kind && Source == other.Source;
        internal bool Answers(MomentReply other) => other == null ?
            Parent == 0 && LongParent == 0 && string.IsNullOrEmpty(ReplyTo) :
            (LongParent != 0 || Parent != 0) && (LongParent == 0 || LongParent == other.LongId) &&
            (Parent == 0 || Parent == other.Id) && (string.IsNullOrEmpty(ReplyTo) || ReplyTo == other.Author);

        private static int CommentId(ulong value)
        {
            // Accept a 32-bit value or a sign-extended negative int32. Never
            // turn a different, out-of-range ID into an actionable comment.
            int id = unchecked((int)value);
            Proto.Require(value <= uint.MaxValue || value == unchecked((ulong)(long)id), "评论编号越界");
            return id;
        }

        internal MomentReply(Proto item)
        {
            Author = item.Text(1);
            Nickname = item.Text(2);
            Text = item.Text(5);
            ReplyTo = item.Text(9);
            Kind = Proto.Narrow(item.Optional(4) ?? 0);
            Source = Proto.Narrow(item.Optional(3) ?? 0);
            Time = Proto.Narrow(item.Optional(6) ?? 0);
            Id = CommentId(item.Optional(7) ?? 0);
            Parent = CommentId(item.Optional(8) ?? 0);
            LongId = item.Optional(12) ?? 0;
            LongParent = item.Optional(11) ?? 0;
        }

        internal static List<MomentReply> Read(Proto item, int field, out bool complete)
        {
            var list = new List<MomentReply>();
            complete = true;
            int count = 0;
            foreach (var raw in item.Items(field))
            {
                if (++count > 256) { complete = false; break; }
                try
                {
                    var p = new Proto(raw);
                    if ((p.Optional(13) ?? 0) == 0) list.Add(new MomentReply(p));
                }
                catch (Exception e) when (e is System.IO.InvalidDataException || e is System.Text.DecoderFallbackException)
                { complete = false; }
            }
            return list;
        }
    }

    public sealed class Moment
    {
        public ulong Id { get; }
        public string Author { get; }
        public string Nickname { get; }
        public uint Time { get; }
        public string Body { get; }
        public uint Likes { get; }
        public uint Comments { get; }
        internal IReadOnlyList<MomentReply> LikedBy, Responses;
        internal IReadOnlyList<MomentMedia> Media;
        internal Uri Link;
        internal string Location;
        internal string Reader { get; }
        internal bool Liked => LikedBy.Any(c => c.Author == Reader);
        internal readonly bool AllLikes, AllComments;

        internal bool SameContent(Moment other) => other != null && Reader == other.Reader && Id == other.Id &&
            Time == other.Time && Author == other.Author && Body == other.Body && Link == other.Link &&
            Location == other.Location && Media.Count == other.Media.Count &&
            Media.Select((item, i) => item.SameContent(other.Media[i])).All(same => same);

        internal Moment(Proto item, string reader)
        {
            Reader = Proto.Identity(reader);
            Id = item.UInt(1);
            Proto.Require(Id != 0, "Missing post ID");
            Author = Proto.Identity(item.Text(2));
            Nickname = item.Text(3);
            Time = item.UInt32(4);
            Likes = Proto.Narrow(item.Optional(7) ?? 0);
            Comments = Proto.Narrow(item.Optional(10) ?? 0);
            bool complete;
            LikedBy = MomentReply.Read(item, 9, out complete);
            AllLikes = complete && Likes <= LikedBy.Count;
            Responses = MomentReply.Read(item, 12, out complete);
            AllComments = complete && Comments <= Responses.Count;
            var raw = item.Unbuffer(5);
            Proto.Require(raw.Length <= 1024 * 1024, "Oversized post");
            var xml = ChatMessage.Xml(Proto.Utf8.GetString(raw).TrimEnd('\0'), 1024 * 1024, 20000);
            if (xml.Name == "SnsDataItem") xml = xml.Element("TimelineObject");
            Proto.Require(xml != null && xml.Name == "TimelineObject", "Unknown post type");
            var content = xml.Element("ContentObject");
            var title = content?.Element("title")?.Value;
            var text = xml.Element("contentDesc")?.Value;
            var entries = content?.Element("mediaList")?.Elements("media").Take(18).ToList();
            Media = entries?.Select(n => new MomentMedia(n)).Where(m => m.Full != null || m.Thumbnail != null)
                .ToList() ?? new List<MomentMedia>();
            Location = MessageCard.Clean((string)xml.Element("location")?.Attribute("poiName"), 120);
            if (content?.Element("type")?.Value == "3") Link = MessageCard.WebLink((string)content.Element("contentUrl"));
            Body = string.Join("\n", new[] { text, title }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
            if (Body.Length == 0 && Media.Count == 0) Body = entries?.Count > 0 ? "[暂不支持的媒体]" : "[暂不支持的动态]";
        }
    }

    public sealed class MomentsPage
    {
        public IReadOnlyList<Moment> Posts { get; }
        internal IReadOnlyList<Moment> Pinned { get; }
        public ulong Oldest { get; }
        public int Skipped { get; }
        internal byte[] Session { get; }
        internal string Owner { get; }
        internal string Album { get; }
        internal string Notice { get; }
        internal ulong ContinueId { get; }
        internal bool More { get; }
        internal ulong NextId => ContinueId == 0 ? Oldest : ContinueId;

        internal static byte[] AlbumRequest(byte[] basis, string id, MomentsPage previous)
        {
            return new Writer().Bytes(1, basis).Bytes(2, Proto.Empty).Text(3, Proto.Identity(id, 256), 256)
                .UInt(4, previous?.NextId ?? 0).UInt(5, 0).UInt(6, 0).UInt(7, 0).UInt(9, 0).Build();
        }
        internal static byte[] Request(byte[] basis, MomentsPage previous)
        {
            var request = new Writer().Bytes(1, basis);
            if (previous == null) request.Bytes(2, Proto.Empty);
            return request.UInt(3, previous?.Oldest ?? 0).UInt(4, 0).UInt(5, 0).UInt(6, 0)
                .Buffer(7, previous?.Session ?? Proto.Empty).UInt(8, 0).UInt(11, 0).UInt(13, 0)
                .UInt(14, previous == null ? 1u : 0u).UInt(15, 0).UInt(16, 0).Buffer(29, Proto.Empty).Build();
        }
        internal MomentsPage(string owner, byte[] raw, MomentsPage previous, string album = null)
        {
            Owner = owner;
            var reply = new Proto(raw);
            Album = album;
            int code = reply.Child(1).Int32(1);
            bool limited = code >= 2001 && code <= 2005 && code != 2002;
            if (album == null) reply.CheckStatus();
            else
            {
                if (code != 0 && code != 202 && code != 203 && code != 207 && code != 2002 && !limited)
                    throw new ServiceException(code);
                ContinueId = reply.Optional(11) ?? 0;
                Proto.Require(ContinueId == 0 || previous == null || ContinueId < previous.NextId, "朋友圈翻页未前进");
                Notice = MessageCard.Clean(reply.Text(12), 256) ?? (limited ? "对方限制了可见范围" : null);
            }
            Session = album != null ? Proto.Empty : reply.MaybeBytes(11) == null ? previous?.Session ?? Proto.Empty : reply.Unbuffer(11);
            Proto.Require(Session.Length <= 1024 * 1024, "Oversized feed cursor");
            var posts = new List<Moment>();
            var seen = new HashSet<ulong>();
            int total = 0;
            foreach (var data in reply.Items(4))
            {
                Proto.Require(++total <= 500, "Too many posts");
                try
                {
                    var item = new Proto(data);
                    var id = item.UInt(1);
                    if (id == 0 || previous != null && id >= previous.NextId || !seen.Add(id)) continue;
                    if (Oldest == 0 || id < Oldest) Oldest = id;
                    if ((item.Optional(17) ?? 0) != 0 || (item.Optional(25) ?? 0) != 0) continue;
                    if (album != null && item.Text(2) != album) { Skipped++; continue; }
                    posts.Add(new Moment(item, owner));
                }
                catch (Exception e) when (e is System.IO.InvalidDataException ||
                    e is System.Xml.XmlException || e is System.Text.DecoderFallbackException || e is UriFormatException) { Skipped++; }
            }
            Pinned = album == null || previous != null || limited ? new Moment[0] :
                AccountClient.ReadPinned(reply, 19, album, owner).ToArray();
            Posts = posts.AsReadOnly();
            More = NextId != 0 && (code == 0 || code == 2002);
        }
    }

    public sealed partial class AccountClient
    {
        internal async Task<MomentsPage> AlbumAsync(string id, MomentsPage previous, CancellationToken token)
        {
            Proto.Require(id != null && !id.Contains("@") && id != "filehelper" &&
                !id.Any(char.IsWhiteSpace) && (id == Mail.Account || PeerClassifier.Classify(id, Mail.FindContact(id)) == PeerKind.Personal),
                "此账号没有个人朋友圈");
            Proto.Require(previous == null || previous.Owner == Mail.Account && previous.Album == id && previous.More,
                "朋友圈翻页位置无效");
            var request = MomentsPage.AlbumRequest(transport.CreateBaseRequest(), id, previous);
            return new MomentsPage(Mail.Account, await Call(212, "mmsnsuserpage", request, token).ConfigureAwait(false),
                previous, id);
        }
    }
}
