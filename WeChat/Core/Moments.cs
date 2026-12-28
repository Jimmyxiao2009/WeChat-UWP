using System;
using System.Collections.Generic;
using System.Linq;

namespace WeChat.Core
{
    public sealed class Moment
    {
        public ulong Id { get; }
        public string Author { get; }
        public string Nickname { get; }
        public uint Time { get; }
        public string Body { get; }
        public uint Likes { get; }
        public uint Comments { get; }

        internal Moment(Proto item)
        {
            Id = item.UInt(1);
            Proto.Require(Id != 0, "Missing post ID");
            Author = Proto.Identity(item.Text(2));
            Nickname = item.Text(3);
            Time = item.UInt32(4);
            Likes = Proto.Narrow(item.Optional(7) ?? 0);
            Comments = Proto.Narrow(item.Optional(10) ?? 0);
            var raw = item.Unbuffer(5);
            Proto.Require(raw.Length <= 1024 * 1024, "Oversized post");
            var xml = ChatMessage.Xml(Proto.Utf8.GetString(raw).TrimEnd('\0'), 1024 * 1024, 20000);
            Proto.Require(xml.Name == "TimelineObject", "Unknown post type");
            var content = xml.Element("ContentObject");
            var title = content?.Element("title")?.Value;
            var text = xml.Element("contentDesc")?.Value;
            int count = content?.Element("mediaList")?.Elements("media").Count() ?? 0;
            Body = string.Join("\n", new[] { text, title, count == 0 ? null : "[媒体 " + count + " 项]" }
                .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
            if (Body.Length == 0) Body = "[暂不支持的动态]";
        }
    }

    public sealed class MomentsPage
    {
        public IReadOnlyList<Moment> Posts { get; }
        public ulong Oldest { get; }
        public int Skipped { get; }
        internal byte[] Session { get; }
        internal string Owner { get; }
        internal static byte[] Request(byte[] basis, MomentsPage previous)
        {
            var request = new Writer().Bytes(1, basis);
            if (previous == null) request.Bytes(2, Proto.Empty);
            return request.UInt(3, previous?.Oldest ?? 0).UInt(4, 0).UInt(5, 0).UInt(6, 0)
                .Buffer(7, previous?.Session ?? Proto.Empty).UInt(8, 0).UInt(11, 0).UInt(13, 0)
                .UInt(14, previous == null ? 1u : 0u).UInt(15, 0).UInt(16, 0).Buffer(29, Proto.Empty).Build();
        }
        internal MomentsPage(string owner, byte[] raw, MomentsPage previous)
        {
            Owner = owner;
            var reply = new Proto(raw);
            reply.CheckStatus();
            Session = reply.MaybeBytes(11) == null ? previous?.Session ?? Proto.Empty : reply.Unbuffer(11);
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
                    if (id == 0 || previous != null && id >= previous.Oldest || !seen.Add(id)) continue;
                    if (Oldest == 0 || id < Oldest) Oldest = id;
                    if ((item.Optional(17) ?? 0) != 0 || (item.Optional(25) ?? 0) != 0) continue;
                    posts.Add(new Moment(item));
                }
                catch (Exception e) when (e is System.IO.InvalidDataException ||
                    e is System.Xml.XmlException || e is System.Text.DecoderFallbackException) { Skipped++; }
            }
            Posts = posts.AsReadOnly();
        }
    }
}
