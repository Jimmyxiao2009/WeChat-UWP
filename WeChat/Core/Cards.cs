using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace WeChat.Core
{
    internal sealed class MediaRef
    {
        internal readonly int Kind;
        internal readonly string FileId, AesKey, Md5;
        internal readonly long Length;
        internal MediaRef(int kind, string fileId, string key, long length, string md5 = null)
        {
            Kind = kind; FileId = fileId; AesKey = key; Length = length; Md5 = md5;
        }

        internal bool Valid => !string.IsNullOrWhiteSpace(FileId) && FileId.Length <= 2048 &&
            !FileId.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) &&
            Hex32(AesKey) && (string.IsNullOrEmpty(Md5) || Hex32(Md5));
        internal static bool Hex32(string s) => s?.Length == 32 &&
            s.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'));
    }

    public sealed class MessageCard
    {
        public string Kind { get; private set; }
        public string Title { get; private set; }
        public string Detail { get; private set; }
        public Uri Link { get; private set; }
        public string ContactId { get; private set; }
        public long Size { get; private set; }
        public int DurationMs { get; private set; }
        public string Transcript { get; private set; }
        public ulong QuotedId { get; private set; }
        public string MapPoint { get; private set; }
        internal MediaRef Primary, Original, Thumbnail;
        internal string AppId, AttachId;
        internal uint SdkVersion;
        internal string Caption => "[" + Kind + "]" + (string.IsNullOrEmpty(Title) ? "" : " " + Title);

        public static string FileSize(long bytes)
        {
            if (bytes <= 0) return "";
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1048576) return (bytes / 1024.0).ToString("0.#") + " KB";
            return (bytes / 1048576.0).ToString("0.##") + " MB";
        }

        internal static string Clean(string s, int limit = 240)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim();
            if (s.StartsWith("<", StringComparison.Ordinal)) return null;
            if (s.Length <= limit) return s;
            return s.Substring(0, char.IsHighSurrogate(s[limit - 2]) ? limit - 2 : limit - 1) + "…";
        }

        private static long Number(string value)
        {
            long n;
            return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out n) && n >= 0 ? n : 0;
        }

        private static string Value(XElement root, string name) => root?.Element(name)?.Value?.Trim();
        private static string Attr(XElement root, string name) => ((string)root?.Attribute(name))?.Trim();
        private static string First(params string[] fields) => fields.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        private static string Join(params string[] fields) =>
            string.Join(" · ", fields.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());

        internal static Uri WebLink(string value)
        {
            Uri uri;
            if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 || value.Any(char.IsControl) ||
                !Uri.TryCreate(value.Trim(), UriKind.Absolute, out uri) || uri.IsLoopback ||
                !string.IsNullOrEmpty(uri.UserInfo) || string.IsNullOrWhiteSpace(uri.Host) ||
                (uri.Scheme != "https" && uri.Scheme != "http")) return null;
            return uri;
        }

        internal static MessageCard Read(int type, int subtype, XElement node)
        {
            var c = new MessageCard();
            switch (type)
            {
                case 3:
                    var img = node.Name == "img" ? node : node.Element("img");
                    c.Kind = "图片";
                    c.Size = Number(Attr(img, "length"));
                    var key = Attr(img, "aeskey");
                    c.Original = new MediaRef(1, Attr(img, "cdnbigimgurl"), key,
                        Number(Attr(img, "hdlength")), Attr(img, "md5"));
                    c.Primary = new MediaRef(2, Attr(img, "cdnmidimgurl"), key, c.Size,
                        !c.Original.Valid ? Attr(img, "md5") : null);
                    c.Thumbnail = Thumb(img);
                    break;
                case 34:
                    var voice = node.Name == "voicemsg" ? node : node.Element("voicemsg");
                    c.Kind = "语音";
                    c.Size = Number(Attr(voice, "length"));
                    c.DurationMs = (int)Math.Min(300000, Number(Attr(voice, "voicelength")));
                    if (c.DurationMs > 0) c.Title = ((c.DurationMs + 999) / 1000) + "″";
                    c.Primary = new MediaRef(15, First(Attr(voice, "voiceurl"), Attr(voice, "cdnvoiceurl")),
                        Attr(voice, "aeskey"), c.Size, Attr(voice, "md5"));
                    break;
                case 43:
                    var video = node.Name == "videomsg" ? node : node.Element("videomsg");
                    c.Kind = "视频";
                    c.Size = Number(Attr(video, "length"));
                    c.Title = Join(Attr(video, "playlength") == null ? null : Number(Attr(video, "playlength")) + " 秒", FileSize(c.Size));
                    c.Primary = new MediaRef(4, Attr(video, "cdnvideourl"), Attr(video, "aeskey"), c.Size, Attr(video, "md5"));
                    c.Thumbnail = Thumb(video);
                    break;
                case 47:
                    c.Kind = "表情";
                    var emoji = node.Name == "emoji" ? node : node.Element("emoji");
                    c.Title = Clean(Attr(emoji, "desc"));
                    c.Size = Number(Attr(emoji, "len"));
                    c.Link = WebLink(Attr(emoji, "cdnurl"));
                    c.Primary = new MediaRef(0, null, null, c.Size, Attr(emoji, "md5"));
                    break;
                case 48:
                    var place = node.Name == "location" ? node : node.Element("location");
                    c.Kind = "位置";
                    c.Title = Clean(First(Attr(place, "poiname"), Attr(place, "label")));
                    c.Detail = Clean(Attr(place, "label"));
                    if (c.Detail == c.Title) c.Detail = null;
                    double lat, lon;
                    if (double.TryParse(Attr(place, "x"), NumberStyles.Float, CultureInfo.InvariantCulture, out lat)
                        && double.TryParse(Attr(place, "y"), NumberStyles.Float, CultureInfo.InvariantCulture, out lon)
                        && Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180)
                        c.MapPoint = lat.ToString(CultureInfo.InvariantCulture) + "," + lon.ToString(CultureInfo.InvariantCulture);
                    break;
                case 42: case 66: case 67:
                    c.Kind = "名片";
                    c.ContactId = Attr(node, "username");
                    if (c.ContactId != null && (c.ContactId.Length > 256 || c.ContactId.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch)) ||
                        ChatMessage.Group(c.ContactId))) c.ContactId = null;
                    c.Title = Clean(First(Attr(node, "nickname"), Attr(node, "alias")));
                    c.Detail = Clean(Join(Attr(node, "province"), Attr(node, "city"), Attr(node, "sign")));
                    break;
                case 49: c.ReadApp(subtype, node); break;
                default: c.Kind = "消息"; break;
            }
            return c;
        }

        private static MediaRef Thumb(XElement e) => new MediaRef(3, Attr(e, "cdnthumburl"),
            First(Attr(e, "cdnthumbaeskey"), Attr(e, "aeskey")), Number(Attr(e, "cdnthumblength")));

        private void ReadApp(int type, XElement app)
        {
            var attach = app.Element("appattach");
            AppId = Attr(app, "appid") ?? "";
            SdkVersion = (uint)Math.Min(uint.MaxValue, Number(Attr(app, "sdkver")));
            AttachId = Value(attach, "attachid") ?? "";
            Size = Number(Value(attach, "totallen"));
            var firstItem = app.Descendants("item").FirstOrDefault();
            Title = Clean(First(Value(app, "title"), Value(firstItem, "title")), 512);
            Detail = Clean(First(Value(app, "des"), Value(firstItem, "digest")));
            switch (type)
            {
                case 3: case 76: Kind = "音乐"; break;
                case 4: Kind = "视频分享"; break;
                case 5: Kind = "链接"; break;
                case 6:
                    Kind = "文件";
                    Title = Title ?? "附件";
                    Detail = Join(FileSize(Size), Clean(Value(attach, "fileext"), 18));
                    Primary = new MediaRef(5, Value(attach, "cdnattachurl"), Value(attach, "aeskey"), Size,
                        First(Value(app, "md5"), Value(attach, "md5")));
                    break;
                case 8: Kind = "表情"; break;
                case 17: Kind = "实时位置"; break;
                case 19:
                    Kind = "聊天记录";
                    Transcript = History(app.Element("recorditem"));
                    Detail = Detail ?? Clean(Transcript);
                    break;
                case 24: Kind = "笔记"; Transcript = History(app.Element("recorditem")); break;
                case 33: case 36: case 44: case 46:
                    Kind = "小程序";
                    Detail = Clean(First(Value(app.Element("weappinfo"), "nickname"), Value(app, "sourcedisplayname"), Detail));
                    break;
                case 40: Kind = "长消息"; break;
                case 50: case 51: case 63: Kind = "视频号"; break;
                case 53: case 87: Kind = "群公告"; break;
                case 57:
                    Kind = "引用";
                    var refer = app.Element("refermsg");
                    ulong id;
                    if (ulong.TryParse(Value(refer, "svrid"), NumberStyles.None, CultureInfo.InvariantCulture, out id)) QuotedId = id;
                    var name = Clean(Value(refer, "displayname"), 80);
                    var text = Clean(Value(refer, "content")) ?? Detail ?? "[引用消息]";
                    Detail = name == null ? text : name + "：" + text;
                    break;
                case 62: Kind = "拍一拍"; break;
                case 2000: case 2001: case 2002:
                    Kind = type == 2000 ? "转账" : "红包";
                    Detail = "请在官方微信中查看";
                    break;
                default: Kind = firstItem != null ? "图文" : "应用消息"; break;
            }
            if (type == 5 || type == 3 || type == 4 || type == 76 || Kind == "图文")
                Link = WebLink(First(Value(app, "url"), Value(firstItem, "url")));
            if (type != 6 && attach != null)
                Thumbnail = new MediaRef(3, Value(attach, "cdnthumburl"), Value(attach, "cdnthumbaeskey"),
                    Number(Value(attach, "cdnthumblength")));
        }

        private static string History(XElement record)
        {
            if (record == null) return null;
            try
            {
                var root = record.HasElements ? record.Elements().First() : ChatMessage.Xml(record.Value, 1048576, 20000);
                var list = new List<string>();
                int written = 0;
                foreach (var row in root.Descendants("dataitem").Take(500))
                {
                    var sender = Clean(First(Value(row, "sourcename"), Value(row.Element("dataitemsource"), "sourcename")), 64);
                    var body = Clean(First(Value(row, "datadesc"), Value(row, "datatitle")), 2000);
                    if (body == null)
                    {
                        switch (Attr(row, "datatype"))
                        {
                            case "2": body = "[图片]"; break;
                            case "3": body = "[语音]"; break;
                            case "4": body = "[视频]"; break;
                            case "8": body = "[文件]"; break;
                            default: body = "[消息]"; break;
                        }
                    }
                    var line = (sender == null ? "" : sender + "：") + body;
                    if ((written += line.Length) > 65536) { list.Add("…"); break; }
                    list.Add(line);
                }
                return list.Count == 0 ? null : string.Join("\n", list);
            }
            catch (Exception e) when (e is System.IO.InvalidDataException || e is System.Xml.XmlException) { return null; }
        }
    }
}
