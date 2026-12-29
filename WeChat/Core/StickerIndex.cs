using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{

    // Personal lists are replaced independently. A failed public feed never
    // empties either list. Only small stills of visible Saved stickers persist.
    internal sealed class StickerIndex
    {
        internal SavedStickers Saved;
        internal StickerFeed Added;
        internal StickerFeed Store { get; set; }
        internal StickerPack LastDetail { get; set; }
        internal readonly Dictionary<string, byte[]> Stills = new Dictionary<string, byte[]>();
        private readonly Queue<string> order = new Queue<string>();
        private int bytes;
        internal int Revision { get; private set; }

        internal void Replace(SavedStickers saved)
        {
            Saved = saved;
            Revision++;
        }

        internal void Replace(StickerFeed added)
        {
            Require(added.Complete, "已添加表情包尚未同步完整");
            Added = added;
            Revision++;
        }

        internal void Keep(string key, byte[] image)
        {
            if (Stills.ContainsKey(key) || image == null || image.Length < 12 || image.Length > 128 * 1024) return;
            while (order.Count >= 160 || bytes + image.Length > 3 * 1024 * 1024)
            {
                var drop = order.Dequeue();
                bytes -= Stills[drop].Length;
                Stills.Remove(drop);
            }
            Stills.Add(key, image);
            bytes += image.Length;
            order.Enqueue(key);
            Revision++;
        }

        internal byte[] Snapshot(string account)
        {
            var index = new Writer().UInt(1, 1).Text(2, Identity(account), 512);
            if (Saved != null)
            {
                var saved = new Writer();
                foreach (var id in Saved.Ids)
                {
                    var row = new Writer().Text(1, id, 32);
                    byte[] data;
                    if (Stills.TryGetValue(id, out data)) row.Bytes(2, data);
                    saved.Child(1, row);
                }
                index.Child(3, saved);
            }
            if (Added != null)
            {
                var added = new Writer();
                foreach (var item in Added.Packs) added.Child(1, item.Index());
                index.Child(4, added);
            }
            return index.Build();
        }

        internal static StickerIndex Restore(string account, byte[] raw)
        {
            var index = new Proto(raw);
            Require(index.UInt(1) == 1 && index.Text(2) == Identity(account), "表情索引与账号不符");
            var restored = new StickerIndex();
            var seen = new HashSet<string>();
            if (index.Has(3))
            {
                var saved = new SavedStickers();
                foreach (var item in index.Child(3).Items(1))
                {
                    var row = new Proto(item);
                    string id = OnlineSticker.Canonical(row.Text(1));
                    Require(seen.Add(id) && seen.Count <= 10000, "表情索引异常");
                    saved.Ids.Add(id);
                    restored.Keep(id, row.MaybeBytes(2));
                }
                restored.Saved = saved;
            }
            if (index.Has(4))
            {
                var added = new StickerFeed { Complete = true };
                seen.Clear();
                foreach (var item in index.Child(4).Items(1))
                {
                    var pack = new StickerPack(new Proto(item));
                    Require(seen.Add(pack.Id) && seen.Count <= 1000, "表情包索引异常");
                    added.Packs.Add(pack);
                }
                restored.Added = added;
            }
            restored.Revision = 0;
            return restored;
        }
    }
}
