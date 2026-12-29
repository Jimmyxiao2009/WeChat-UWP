using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{

    // Only display text and stable identities go into the local index. Never
    // display, persist in history, or log a transport URI, key or cursor.
    internal sealed class OnlineSticker
    {
        internal readonly string Id;
        internal readonly string Product;
        internal readonly Uri Thumbnail;
        internal readonly MessageCard Source;
        internal string Caption;

        internal static string Canonical(string value)
        {
            Require(MediaRef.Hex32(value), "表情标识无效");
            return value.ToLowerInvariant();
        }

        internal static string Field(Proto item, int tag)
        {
            var data = item.MaybeBytes(tag);
            if (data == null) return null;
            Require(data.Length <= 16384, "表情信息过长");
            return Utf8.GetString(data);
        }

        internal OnlineSticker(string id) { Id = Canonical(id); }

        internal OnlineSticker(Proto item, string pack = null) : this(Field(item, 1))
        {
            Thumbnail = MessageCard.StickerUri(Field(item, 3));
            Product = pack ?? Field(item, 7);
            Source = new MessageCard
            {
                Primary = new MediaRef(0, null, null, 0, Id),
                StickerSource = MessageCard.StickerUri(Field(item, 2))
            };
            // Only Saved records use the alternate representation fields.
            if (pack != null) return;
            var key = Field(item, 6);
            if (!MediaRef.Hex32(key)) return;
            Source.StickerKey = key;
            Source.EncryptedSticker = MessageCard.StickerUri(Field(item, 5));
            Source.ExternalMd5 = Field(item, 9);
            if (MediaRef.Hex32(Source.ExternalMd5))
                Source.ExternalSticker = MessageCard.StickerUri(Field(item, 8));
        }

        internal bool HasOriginal => Source != null &&
            (Source.StickerSource != null || Source.EncryptedSticker != null);
    }

    internal sealed class SavedStickers
    {
        internal readonly List<string> Ids = new List<string>();
        internal string Version;
        internal readonly Dictionary<string, OnlineSticker> Metadata = new Dictionary<string, OnlineSticker>();

        internal static void ReadMetadata(Proto page, Dictionary<string, OnlineSticker> data,
            HashSet<string> requested = null)
        {
            foreach (var bytes in page.Items(5))
            {
                var item = new OnlineSticker(new Proto(bytes));
                Require(data.Count < 10000 && !data.ContainsKey(item.Id) &&
                    (requested == null || requested.Contains(item.Id)), "收到重复或不匹配的表情信息");
                data.Add(item.Id, item);
            }
        }
    }

    internal sealed class StickerPack
    {
        internal readonly string Id, Name, Description;
        internal readonly Uri Icon, Cover;
        private readonly uint type, flags, expires;
        internal bool Free => Id != "com.tencent.xin.emoticon.tusiji" && (type & 4) != 0 &&
            (flags & 8) == 0 && (expires == 0 || expires > DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        internal readonly List<OnlineSticker> Items = new List<OnlineSticker>();

        internal StickerPack(Proto p, bool detail = false)
        {
            Id = Identity(OnlineSticker.Field(p, 1), 1024);
            Name = MessageCard.Clean(OnlineSticker.Field(p, 3), 100) ?? "未命名表情包";
            Description = MessageCard.Clean(OnlineSticker.Field(p, 4), 300);
            Icon = MessageCard.StickerUri(OnlineSticker.Field(p, 2));
            Cover = MessageCard.StickerUri(OnlineSticker.Field(p, detail ? 11 : 9));
            type = Narrow(p.Optional(7) ?? 0);
            flags = Narrow(p.Optional(8) ?? 0);
            expires = Narrow(p.Optional(detail ? 12 : 10) ?? 0);
        }

        internal Writer Index()
        {
            var item = new Writer().Text(1, Id, 1024).Text(3, Name, 512)
                .UInt(7, type).UInt(8, flags).UInt(10, expires);
            if (Description != null) item.Text(4, Description, 1500);
            return item;
        }

        internal static StickerPack Detail(Proto response, string expected)
        {
            response.CheckStatus();
            var pack = new StickerPack(response.Child(2), true);
            Require(pack.Id == expected, "表情包信息不符");
            var seen = new HashSet<string>();
            foreach (var data in response.Items(3))
            {
                var row = new OnlineSticker(new Proto(data), expected);
                Require(seen.Add(row.Id) && seen.Count <= 1000, "表情包内容重复或超限");
                pack.Items.Add(row);
            }
            return pack;
        }

        internal void ApplyCaptions(Proto response)
        {
            response.CheckStatus();
            var titles = new Dictionary<string, string>();
            foreach (var row in response.Items(3))
            {
                var item = new Proto(row);
                string id = OnlineSticker.Canonical(OnlineSticker.Field(item, 1));
                Require(titles.Count < 1000 && !titles.ContainsKey(id), "表情说明重复或过多");
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var data in item.Items(3))
                {
                    var pair = new Proto(data);
                    var language = OnlineSticker.Field(pair, 1);
                    var caption = MessageCard.Clean(OnlineSticker.Field(pair, 2), 80);
                    if (string.IsNullOrWhiteSpace(language) || caption == null) continue;
                    Require(language.Length <= 64 && map.Count < 128 && !map.ContainsKey(language), "表情说明的语言无效");
                    map.Add(language, caption);
                }
                string text = null;
                foreach (var lang in new[] { "zh_CN", "zh-CN", "zh-Hans", "zh", "default", "zh_TW", "en" })
                    if (map.TryGetValue(lang, out text)) break;
                titles.Add(id, text);
            }
            foreach (var row in Items) titles.TryGetValue(row.Id, out row.Caption);
        }
    }

    internal sealed class StickerFeed
    {
        internal readonly List<StickerPack> Packs = new List<StickerPack>();
        internal readonly HashSet<string> Seen = new HashSet<string>();
        internal byte[] Cursor = Empty;
        internal bool Complete;
        internal int Pages;
        internal bool Contains(string id) => Packs.Any(p => p.Id == id);
    }
}
