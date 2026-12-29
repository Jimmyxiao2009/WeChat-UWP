using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{

    public sealed partial class AccountClient
    {
        private async Task<Proto> StickerRequest(Writer request, CancellationToken ct)
        {
            byte[] body = request.Build();
            Require(body.Length <= 65536, "表情请求过大");
            var response = new Proto(await Call(697, "mmbatchemojidownload", body, ct).ConfigureAwait(false));
            ct.ThrowIfCancellationRequested();
            response.CheckStatus();
            return response;
        }

        // A page can carry an opaque continuation without an index. Only a
        // complete, duplicate-free server order may replace an earlier snapshot.
        internal async Task<SavedStickers> SavedStickersAsync(CancellationToken ct)
        {
            var result = new SavedStickers();
            var ids = new HashSet<string>();
            uint index = 0;
            byte[] cursor = Empty;
            var seen = new HashSet<string>();
            int metadataBytes = 0;
            for (int i = 0; i < 100; i++)
            {
                Require(seen.Add(index + "/" + Convert.ToBase64String(cursor)), "表情列表翻页位置重复");
                var request = new Writer().UInt(1, index).UInt(2, 2).UInt(4, 0).Bytes(5, cursor);
                var page = await StickerRequest(request, ct).ConfigureAwait(false);
                int previous = ids.Count;
                foreach (var bytes in page.Items(3))
                {
                    Require(bytes.Length == 32, "表情标识长度异常");
                    var id = OnlineSticker.Canonical(Utf8.GetString(bytes));
                    Require(ids.Add(id) && ids.Count <= 10000, "表情列表重复或数量超限");
                    result.Ids.Add(id);
                }
                // Optional transport data can be fetched again for visible rows.
                // Keep the order even on accounts with thousands of Saved items.
                foreach (var item in page.Items(5)) metadataBytes += item.Length;
                if (metadataBytes <= 2 * 1024 * 1024) SavedStickers.ReadMetadata(page, result.Metadata);
                var nextIndex = page.Optional(2);
                index = Narrow(nextIndex ?? 0);
                cursor = page.MaybeBytes(6) ?? Empty;
                Require(cursor.Length <= 65536, "表情列表翻页数据过长");
                if ((page.Optional(4) ?? 0) != 0 || previous == ids.Count)
                {
                    result.Version = OnlineSticker.Field(page, 8);
                    Require(result.Metadata.Keys.All(ids.Contains), "表情信息与列表不符");
                    return result;
                }
                Require(nextIndex.HasValue || cursor.Length != 0, "缺少表情列表翻页位置");
            }
            throw new InvalidDataException("表情列表超过分页上限");
        }

        internal async Task<Dictionary<string, OnlineSticker>> StickerMetadataAsync(IEnumerable<string> ids,
            CancellationToken ct)
        {
            var request = new Writer().UInt(1, 0).UInt(2, 1);
            var wanted = new HashSet<string>();
            foreach (string value in ids)
            {
                var id = OnlineSticker.Canonical(value);
                Require(wanted.Add(id) && wanted.Count <= 100, "请求的表情重复或过多");
                request.Text(3, id, 32);
            }
            Require(wanted.Count > 0, "没有可查询的表情");
            var page = await StickerRequest(request, ct).ConfigureAwait(false);
            var result = new Dictionary<string, OnlineSticker>();
            SavedStickers.ReadMetadata(page, result, wanted);
            return result;
        }

        private Writer PackRequest(string product) =>
            new Writer().Bytes(1, transport.CreateBaseRequest()).Text(2, Identity(product, 1024), 1024);

        // Added must finish all pages. The public store is loaded one page at
        // a time. A restart invalidates every prior page of that sequence.
        internal async Task<StickerFeed> StickerPacksAsync(bool added, CancellationToken ct, StickerFeed more = null)
        {
            Require(more == null || !added && !more.Complete && more.Cursor.Length != 0, "无效的表情包翻页");
            var result = new StickerFeed();
            if (more != null)
            {
                result.Packs.AddRange(more.Packs);
                result.Seen.UnionWith(more.Seen);
                result.Pages = more.Pages;
                result.Cursor = more.Cursor;
            }
            var products = new HashSet<string>(result.Packs.Select(p => p.Id));
            bool restarted = false;
            while (result.Pages < 100)
            {
                var request = new Writer().Bytes(1, transport.CreateBaseRequest()).Buffer(2, result.Cursor)
                    .UInt(3, added ? 8u : 5u).UInt(4, added ? 13u : 5u);
                var page = new Proto(await Call(411, "getemotionlist", request.Build(), ct).ConfigureAwait(false));
                ct.ThrowIfCancellationRequested();
                int ret = page.Child(1).Int32(1);
                if (ret == 3 && !restarted)
                {
                    restarted = true;
                    result = new StickerFeed();
                    products.Clear();
                    continue;
                }
                if (ret != 0 && ret != 2) throw new ServiceException(ret);
                result.Pages++;
                foreach (var data in page.Items(4))
                {
                    var pack = new StickerPack(new Proto(data));
                    if (!products.Add(pack.Id))
                    {
                        Require(!added, "已添加表情包列表重复");
                        continue;
                    }
                    Require(result.Packs.Count < (added ? 1000 : 5000), "表情包数量超过上限");
                    result.Packs.Add(pack);
                }
                result.Complete = ret == 0;
                result.Cursor = page.Has(2) ? page.Unbuffer(2) : Empty;
                Require(result.Cursor.Length <= 65536, "表情包翻页数据过长");
                if (result.Complete) return result;
                Require(result.Cursor.Length > 0 && result.Seen.Add(Convert.ToBase64String(result.Cursor)),
                    "表情包翻页位置无效");
                if (!added) return result;
            }
            throw new InvalidDataException("表情包列表超过分页上限");
        }

        internal async Task<StickerPack> StickerPackAsync(string product, CancellationToken ct)
        {
            var request = PackRequest(product).UInt(3, 3).UInt(4, ulong.MaxValue);
            var data = await Call(412, "getemotiondetail", request.Build(), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return StickerPack.Detail(new Proto(data), product);
        }

        internal async Task StickerCaptionsAsync(StickerPack pack, CancellationToken ct)
        {
            var data = await Call(521, "getemotiondesc", PackRequest(pack.Id).Build(), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            pack.ApplyCaptions(new Proto(data));
        }
    }
}
