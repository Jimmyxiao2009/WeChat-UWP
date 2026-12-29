using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{

    internal enum SavedAction { Remove = 2, First = 3, Add = 4, After = 5 }

    public sealed partial class AccountClient
    {
        private readonly SemaphoreSlim stickerChanges = new SemaphoreSlim(1, 1);

        // The direct upload has a different wire format and a different
        // receipt from a chat send. A failed or ambiguous write is never replayed.
        private async Task UploadSavedStickerAsync(string id, byte[] source, CancellationToken ct)
        {
            const int block = 98304;
            int offset = 0;
            for (int i = 0; i < 8 + (source.Length / block + 1) * 2; i++)
            {
                ct.ThrowIfCancellationRequested();
                var data = new byte[Math.Min(source.Length - offset, block)];
                Buffer.BlockCopy(source, offset, data, 0, data.Length);
                var item = new Writer().Text(1, id, 32).UInt(2, (uint)offset).UInt(3, (uint)source.Length).Bytes(4, data);
                var request = new Writer().Child(1, item).UInt(3, 1);
                var reply = new Proto(await Call(703, "mmemojiupload", request.Build(), ct).ConfigureAwait(false));
                reply.CheckStatus();
                var receipt = reply.Child(2);
                var code = receipt.Int32(1);
                if (code != 0) throw new ServiceException(code);
                var digest = receipt.Text(4);
                uint next = receipt.UInt32(2);
                Require((digest == null || string.Equals(digest, id, StringComparison.OrdinalIgnoreCase)) &&
                    receipt.UInt32(3) == source.Length && next > offset && next <= source.Length &&
                    (next <= offset + data.Length || next == source.Length && digest != null),
                    "表情上传回执不匹配");
                offset = (int)next;
                if (offset == source.Length) return;
            }
            throw new InvalidDataException("表情分片没有正常推进");
        }

        internal async Task<SavedStickers> ChangeSavedAsync(SavedAction action, string id, CancellationToken ct,
            SavedStickers shown = null, byte[] local = null, string anchor = null)
        {
            id = OnlineSticker.Canonical(id);
            Require(action == SavedAction.Add || shown != null && shown.Ids.Contains(id) &&
                (action == SavedAction.Remove || action == SavedAction.First || action == SavedAction.After),
                "请重新选择要管理的表情");
            Require((local == null || action == SavedAction.Add) && (action == SavedAction.After) == (anchor != null),
                "无效的表情操作");
            if (local != null)
            {
                StickerFormat(local);
                Require(CdnChannel.Digest(local) == id, "文件与选择的表情不符");
            }
            await stickerChanges.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var before = await SavedStickersAsync(ct).ConfigureAwait(false);
                if (action == SavedAction.Add && before.Ids.Contains(id)) return before;
                if (action != SavedAction.Add)
                {
                    Require(before.Ids.SequenceEqual(shown.Ids), "其他设备已更新表情，请同步后重新选择");
                    if (action == SavedAction.First && before.Ids[0] == id) return before;
                }
                var body = new Writer().Text(1, id, 32).UInt(2, (uint)action).UInt(3, 0);
                if (action == SavedAction.After)
                {
                    anchor = OnlineSticker.Canonical(anchor);
                    Require(id != anchor && before.Ids.Contains(anchor) && !string.IsNullOrWhiteSpace(before.Version),
                        "无法确认排序位置，请同步后再试");
                    if (before.Ids.IndexOf(anchor) + 1 == before.Ids.IndexOf(id)) return before;
                    body.Text(4, anchor, 32).Text(5, before.Version, 16384)
                        .Text(6, Guid.NewGuid() + "_" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 256);
                }
                if (local != null) await UploadSavedStickerAsync(id, local, ct).ConfigureAwait(false);
                var reply = new Proto(await Call(698, "mmbackupemojioperate", body.Build(), ct).ConfigureAwait(false));
                reply.CheckStatus();
                var fresh = await SavedStickersAsync(ct).ConfigureAwait(false);
                int pos = fresh.Ids.IndexOf(id);
                Require(action == SavedAction.Remove ? pos < 0 : action == SavedAction.First ? pos == 0 :
                    action == SavedAction.After ? pos > 0 && fresh.Ids[pos - 1] == anchor : pos >= 0,
                    "服务器尚未确认更新，请稍后同步");
                return fresh;
            }
            finally { stickerChanges.Release(); }
        }

        private async Task<MediaRef> PackLocatorAsync(StickerPack detail, CancellationToken ct)
        {
            Require(detail != null && detail.Free && detail.Items.Count > 0, "仅支持可用的免费表情包");
            var request = PackRequest(detail.Id).UInt(4, 0).UInt(5, 0);
            var response = new Proto(await Call(423, "exchangeemotionpack", request.Build(), ct).ConfigureAwait(false));
            response.CheckStatus();
            var locator = response.Child(2);
            var media = new MediaRef(5, locator.Text(1), locator.Text(2), locator.UInt32(3));
            Require(media.Valid && media.Length > 0 && media.Length <= MessageCard.StickerLimit,
                "表情包下载信息不完整");
            return media;
        }

        internal async Task<StickerFeed> ChangePackAsync(string id, bool add, CancellationToken ct)
        {
            await stickerChanges.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var before = await StickerPacksAsync(true, ct).ConfigureAwait(false);
                if (before.Contains(id) == add) return before;
                var detail = await StickerPackAsync(id, ct).ConfigureAwait(false);
                Require(detail.Free, "仅支持管理可用的免费表情包");
                if (add) await PackLocatorAsync(detail, ct).ConfigureAwait(false);
                var body = PackRequest(id).UInt(3, add ? 1u : 2u);
                var reply = new Proto(await Call(413, "modemotionpack", body.Build(), ct).ConfigureAwait(false));
                reply.CheckStatus();
                var after = await StickerPacksAsync(true, ct).ConfigureAwait(false);
                Require(after.Contains(id) == add, "服务器尚未确认更新，请稍后同步");
                return after;
            }
            finally { stickerChanges.Release(); }
        }
    }
}
