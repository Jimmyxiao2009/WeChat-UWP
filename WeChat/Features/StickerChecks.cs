using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WeChat.Core;
using WeChat.Protocol;

namespace WeChat
{
    public sealed partial class MainPage
    {

        // Development activation only. No upload, membership change or send.
        // Report fixed categories, never IDs, titles, content or transport data.
        private async Task CheckStickerReads(AccountClient account, List<string> results, CancellationToken ct)
        {
            SavedStickers saved = null;
            try
            {
                saved = await Task.Run(() => account.SavedStickersAsync(ct), ct);
                results.Add("saved-list=ok");
            }
            catch (Exception ex) { results.Add("saved-list=" + CheckFailure(ex)); }
            if (saved != null && saved.Ids.Count > 0)
            {
                try
                {
                    var items = await Task.Run(() => account.StickerMetadataAsync(saved.Ids.Take(4), ct), ct);
                    results.Add("saved-metadata=" + (items.Count == 0 ? "empty" : "ok"));
                    await CheckStickerMedia("saved", items.Values.FirstOrDefault(s => s.HasOriginal) ??
                        items.Values.FirstOrDefault(), results, ct);
                }
                catch (Exception ex) { results.Add("saved-metadata=" + CheckFailure(ex)); }
            }
            StickerFeed added = null, store = null;
            try
            {
                added = await Task.Run(() => account.StickerPacksAsync(true, ct), ct);
                results.Add("pack-list=ok");
            }
            catch (Exception ex) { results.Add("pack-list=" + CheckFailure(ex)); }
            try
            {
                store = await Task.Run(() => account.StickerPacksAsync(false, ct), ct);
                results.Add("pack-store=ok");
            }
            catch (Exception ex) { results.Add("pack-store=" + CheckFailure(ex)); }
            var pack = added?.Packs.FirstOrDefault(p => p.Free) ?? store?.Packs.FirstOrDefault(p => p.Free);
            if (pack == null) { results.Add("pack-detail=empty"); return; }
            try
            {
                var detail = await Task.Run(() => account.StickerPackAsync(pack.Id, ct), ct);
                results.Add("pack-detail=" + (detail.Items.Count == 0 ? "empty" : "ok"));
                try
                {
                    await Task.Run(() => account.StickerCaptionsAsync(detail, ct), ct);
                    results.Add("pack-captions=" + (detail.Items.Any(s => s.Caption != null) ? "ok" : "empty"));
                }
                catch (Exception ex) { results.Add("pack-captions=" + CheckFailure(ex)); }
                await CheckStickerMedia("pack", detail.Items.FirstOrDefault(), results, ct, detail.Free);
            }
            catch (Exception ex) { results.Add("pack-detail=" + CheckFailure(ex)); }
        }

        private async Task CheckStickerMedia(string kind, OnlineSticker row, List<string> results,
            CancellationToken ct, bool readOriginal = true)
        {
            if (row == null) return;
            if (row.Thumbnail == null) results.Add(kind + "-thumbnail=absent");
            else
            {
                try
                {
                    await PhotoTools.Preview(await media.StickerThumbnail(row.Thumbnail, ct), 120);
                    results.Add(kind + "-thumbnail=ok");
                }
                catch (Exception ex) { results.Add(kind + "-thumbnail=" + CheckFailure(ex)); }
            }
            if (!readOriginal || !row.HasOriginal) { results.Add(kind + "-original=absent"); return; }
            try
            {
                var data = await media.Emoji(row.Source, ct);
                Proto.Require(StickerData.IsComplete(row.Source, data), "表情内容与原图不符");
                await PhotoTools.StickerPoster(data);
                results.Add(kind + "-original=ok");
            }
            catch (Exception ex) { results.Add(kind + "-original=" + CheckFailure(ex)); }
        }
    }
}
