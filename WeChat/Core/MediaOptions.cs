using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    using System.Xml.Linq;

    internal sealed class MediaBatch
    {
        internal readonly string Id = Guid.NewGuid().ToString("D");
        internal readonly uint Count;
        internal MediaBatch(int count)
        {
            Require(count >= 3 && count <= 100, "媒体组须为 3 到 100 个项目");
            Count = (uint)count;
        }
    }

    public sealed partial class AccountClient
    {
        private void MediaOptions(Writer request, int field, string peer, ChatMessage reply, MediaBatch batch = null)
        {
            if (reply == null && batch == null) return;
            var info = new XElement("extcommoninfo");
            if (reply != null)
            {
                Require(Mail.Available(reply) && CanQuote(reply) && reply.Peer == peer, "引用的消息已改变");
                info.Add(new XElement("refermsg", new XElement("svrid", reply.ServerId), new XElement("createtime", reply.CreatedAt)));
            }
            if (batch != null)
                info.Add(new XElement("groupinfo", new XElement("type", 1), new XElement("id", batch.Id), new XElement("count", batch.Count)));
            request.Text(field, info.ToString(SaveOptions.DisableFormatting), 1024);
        }

        internal async Task<ChatMessage> SendVideoAsync(string peer, byte[] data, PhotoUpload poster, uint seconds,
            ICdnTransport http, CancellationToken ct, IProgress<int> progress, ChatMessage reply = null, MediaBatch batch = null)
        {
            Identity(peer, 256);
            Require(data?.Length >= 12 && data.Length < CdnChannel.Limit && Utf8.GetString(data, 4, 4) == "ftyp" && seconds > 0,
                "请选择小于 25 MB 的 MP4 视频");
            Require(poster?.Thumbnail?.Length > 0 && poster.ThumbWidth > 0 && poster.ThumbHeight > 0 &&
                poster.ThumbWidth <= 320 && poster.ThumbHeight <= 320, "视频封面无效");
            MediaOptions(new Writer(), 58, peer, reply, batch);
            string id = TaskId();
            MediaRef uploaded;
            using (var ticket = await GetCdnAsync(ct).ConfigureAwait(false))
                uploaded = await new CdnChannel(ticket, http).Upload(peer, "video.mp4", data, poster.Thumbnail,
                    ct, progress, video: true).ConfigureAwait(false);
            uint small = (uint)poster.Thumbnail.Length, time = Now;
            string file = uploaded.FileId, key = uploaded.AesKey;
            var req = Request().Text(2, id, 64).Text(3, Mail.Account, 256).Text(4, peer, 256)
                .UInt(5, small).UInt(6, 0).Buffer(7, Empty).UInt(8, (uint)data.Length).UInt(9, 0).Buffer(10, Empty)
                .UInt(11, seconds).UInt(12, 1).UInt(13, 0).UInt(14, 0).Bytes(15, Empty).Text(16, file, 2048)
                .Text(17, key, 32).UInt(18, 1).Text(19, file, 2048).UInt(20, small).UInt(21, (uint)poster.ThumbHeight)
                .UInt(22, (uint)poster.ThumbWidth).Text(23, key, 32).Text(26, uploaded.Md5, 32).Bytes(37, Empty).UInt(38, 0);
            MediaOptions(req, 58, peer, reply, batch);
            var p = await Exchange(149, "uploadvideo", req, ct).ConfigureAwait(false);
            p.UInt32(3); p.UInt32(4); p.UInt32(5);
            Require(p.UInt(6) != 0 && new[] { 2, 7, 8 }.Count(n => p.Text(n) == id) == 1, "视频回执无法确认");
            var body = new XElement("msg", new XElement("videomsg", new XAttribute("aeskey", key),
                new XAttribute("cdnvideourl", file), new XAttribute("length", data.Length), new XAttribute("md5", uploaded.Md5),
                new XAttribute("playlength", seconds), new XAttribute("cdnthumburl", file), new XAttribute("cdnthumbaeskey", key),
                new XAttribute("cdnthumblength", small), new XAttribute("cdnthumbwidth", poster.ThumbWidth),
                new XAttribute("cdnthumbheight", poster.ThumbHeight))).ToString(SaveOptions.DisableFormatting);
            progress?.Report(100);
            return Mail.RecordMedia(new ChatMessage(Mail.Account, peer, p.UInt(6), time, 43, body, poster.Thumbnail));
        }
    }
}
