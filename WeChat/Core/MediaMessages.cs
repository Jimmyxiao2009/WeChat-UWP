using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    internal sealed class PhotoUpload
    {
        internal byte[] Standard, Thumbnail, Original;
        internal int Width, Height, ThumbWidth, ThumbHeight;
    }

    public sealed partial class AccountClient
    {
        internal async Task<CdnTicket> GetCdnAsync(CancellationToken token)
        {
            var device = transport.CreateBaseRequest();
            var raw = await Call(379, "getcdndns", new Writer().Bytes(1, device).Build(), token).ConfigureAwait(false);
            return new CdnTicket(raw, device);
        }

        internal async Task<byte[]> FetchAsync(ChatMessage item, MediaRef media, ICdnTransport http,
            CancellationToken ct, IProgress<int> progress, int maxBytes = CdnChannel.Limit)
        {
            Require(item != null && !item.Recalled && item.ServerId != 0 && item.Card != null, "消息不可用");
            if (item.Type == 34)
            {
                try { return await DownloadVoiceAsync(item, ct, progress).ConfigureAwait(false); }
                catch (Exception ex) when ((ex is ServiceException || ex is InvalidDataException) && media?.Valid == true) { }
            }
            if (item.Subtype == 40 || (item.Subtype == 6 && media?.Valid != true && item.Card.Size <= 1048576))
            {
                var bytes = await DownloadAttachmentAsync(item, ct, progress).ConfigureAwait(false);
                if (item.Subtype == 6) CdnChannel.Verify(bytes, item.Card.Primary);
                return bytes;
            }
            Require(media != null && media.Valid && (media == item.Card.Primary || media == item.Card.Thumbnail ||
                media == item.Card.Original), "消息缺少可用的媒体地址");
            using (var config = await GetCdnAsync(ct).ConfigureAwait(false))
                return await new CdnChannel(config, http).Download(media, ct, progress, maxBytes).ConfigureAwait(false);
        }

        private static Writer StringField(string value) => new Writer().Text(1, value, 512);

        internal async Task<ChatMessage> SendPictureAsync(string peer, PhotoUpload image, ICdnTransport http,
            CancellationToken ct, IProgress<int> progress, ChatMessage reply = null, MediaBatch batch = null)
        {
            Identity(peer, 256);
            Require(image?.Standard?.Length > 0 && image.Thumbnail?.Length > 0 &&
                image.ThumbWidth > 0 && image.ThumbHeight > 0 && image.ThumbWidth <= 320 && image.ThumbHeight <= 320,
                "图片或缩略图无效");
            string id = TaskId();
            MediaOptions(new Writer(), 56, peer, reply, batch);
            bool original = image.Original != null;
            MediaRef uploaded;
            using (var config = await GetCdnAsync(ct).ConfigureAwait(false))
                uploaded = await new CdnChannel(config, http).Upload(peer, "image.jpg", image.Original ?? image.Standard,
                    image.Thumbnail, ct, progress, original ? image.Standard : null, image.Width, image.Height).ConfigureAwait(false);
            uint time = Now;
            uint small = (uint)image.Thumbnail.Length;
            uint full = original ? (uint)image.Original.Length : 0u;
            uint medium = (uint)image.Standard.Length;
            var file = uploaded.FileId;
            var key = uploaded.AesKey;
            var req = new Writer().Bytes(1, transport.CreateBaseRequest()).Child(2, StringField(id))
                .Child(3, StringField(Mail.Account)).Child(4, StringField(peer)).UInt(5, small).UInt(6, 0)
                .UInt(7, small).Buffer(8, Empty).UInt(9, 3).UInt(11, original ? 1u : 0u).UInt(12, 2).UInt(13, 0)
                .Bytes(15, original ? Utf8.GetBytes(file) : Empty).Text(16, file, 2048).Text(17, key, 32)
                .UInt(18, 1).UInt(19, full).UInt(20, medium).Text(21, file, 2048).UInt(22, small)
                .UInt(23, (uint)image.ThumbHeight).UInt(24, (uint)image.ThumbWidth).Text(25, key, 32)
                .Text(27, uploaded.Md5, 32).UInt(28, 0).UInt(30, 0).UInt(36, 0).UInt(41, 0);
            MediaOptions(req, 56, peer, reply, batch);
            var p = new Proto(await Call(110, "uploadmsgimg", req.Build(), ct).ConfigureAwait(false));
            p.CheckStatus();
            foreach (int tag in new[] { 2, 6, 7, 8, 9 }) p.UInt32(tag);
            Require(p.SkString(3) == id && p.SkString(4) == Mail.Account && p.SkString(5) == peer &&
                p.UInt(10) != 0, "图片回执无法确认");
            var body = new XElement("msg", new XElement("img", new XAttribute("aeskey", key),
                new XAttribute("encryver", 1), new XAttribute("cdnmidimgurl", file), new XAttribute("cdnthumburl", file),
                new XAttribute("cdnthumbaeskey", key), new XAttribute("cdnbigimgurl", original ? file : ""),
                new XAttribute("md5", uploaded.Md5), new XAttribute("length", medium), new XAttribute("hdlength", full),
                new XAttribute("cdnthumblength", small), new XAttribute("cdnthumbwidth", image.ThumbWidth),
                new XAttribute("cdnthumbheight", image.ThumbHeight))).ToString(SaveOptions.DisableFormatting);
            progress?.Report(100);
            return Mail.RecordMedia(new ChatMessage(Mail.Account, peer, p.UInt(10), time, 3, body, image.Thumbnail));
        }

        internal async Task<ChatMessage> SendFileAsync(string peer, string name, byte[] file, ICdnTransport http,
            CancellationToken ct, IProgress<int> progress)
        {
            Identity(peer, 256);
            var extension = Path.GetExtension(name).TrimStart('.');
            var id = TaskId();
            uint time = Now;
            FileSlot slot = null;
            MediaRef upload;
            if (file.Length > CdnChannel.Limit - 17)
            {
                slot = await UploadLargeAsync(peer, name, file, time, http, ct, progress).ConfigureAwait(false);
                upload = slot.Media;
                id = slot.Client;
            }
            else using (var config = await GetCdnAsync(ct).ConfigureAwait(false))
                upload = await new CdnChannel(config, http).Upload(peer, name, file, null, ct, progress).ConfigureAwait(false);
            var app = new XElement("appmsg", new XAttribute("appid", ""), new XAttribute("sdkver", 0),
                new XElement("title", name), new XElement("des", ""), new XElement("action", ""),
                new XElement("type", 6), new XElement("showtype", 0), new XElement("soundtype", 0),
                new XElement("mediatagname", ""), new XElement("messageext", ""), new XElement("messageaction", ""),
                new XElement("content", ""), new XElement("contentattr", 0), new XElement("url", ""),
                new XElement("lowurl", ""), new XElement("dataurl", ""), new XElement("lowdataurl", ""),
                new XElement("appattach", new XElement("totallen", file.Length), new XElement("attachid", ""),
                    new XElement("emoticonmd5", ""), new XElement("fileext", extension),
                    new XElement("cdnattachurl", upload.FileId), new XElement("aeskey", upload.AesKey), new XElement("encryver", 1)),
                new XElement("extinfo", ""), new XElement("sourceusername", ""), new XElement("sourcedisplayname", ""),
                new XElement("thumburl", ""), new XElement("md5", upload.Md5), new XElement("statextstr", ""));
            if (slot != null)
            {
                var attach = app.Element("appattach");
                attach.Element("attachid").Value = "@cdn_" + upload.FileId + "_" + upload.AesKey + "_1";
                attach.Element("encryver").Value = "0";
                attach.Add(new XElement("overwrite_newmsgid", slot.Message), new XElement("fileuploadtoken", slot.Token));
            }
            var sender = new XElement("fromusername", Mail.Account);
            string xml = app.ToString(SaveOptions.DisableFormatting) + sender.ToString(SaveOptions.DisableFormatting);
            var entry = new Writer().Text(1, Mail.Account, 512).Bytes(2, Empty).UInt(3, 0).Text(4, peer, 256)
                .UInt(5, 6).Text(6, xml, 65536).UInt(7, time).Text(8, id, 1024).UInt(10, 1)
                .Bytes(13, Empty).Bytes(14, Empty).Bytes(15, Empty);
            var request = new Writer().Bytes(1, transport.CreateBaseRequest()).Child(2, entry)
                .Text(5, upload.Md5, 32).UInt(9, 0).UInt(10, 0).UInt(11, 2);
            if (slot != null && file.Length > CdnChannel.Limit) request.UInt(6, 7);
            var p = new Proto(await Call(222, "sendappmsg", request.Build(), ct).ConfigureAwait(false));
            p.CheckStatus();
            p.UInt32(5); p.UInt32(7);
            Require(p.UInt(9) != 0 && p.Text(6) == id && (p.Text(3) ?? Mail.Account) == Mail.Account &&
                (p.Text(4) ?? peer) == peer && (p.Text(10) ?? upload.AesKey) == upload.AesKey, "文件回执无法确认");
            if (slot != null)
            {
                app.Element("appattach").Element("fileuploadtoken").Remove();
                xml = app.ToString(SaveOptions.DisableFormatting) + sender.ToString(SaveOptions.DisableFormatting);
            }
            progress?.Report(100);
            return Mail.RecordMedia(new ChatMessage(Mail.Account, peer, p.UInt(9), time, 49, "<msg>" + xml + "</msg>"));
        }
    }
}
