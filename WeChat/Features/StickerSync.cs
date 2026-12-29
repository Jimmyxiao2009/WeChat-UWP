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

        private StickerIndex stickerIndex = new StickerIndex();
        private int stickerRevision;
        private DateTime nextStickerSync;
        private Task stickerRead;
        private Action refreshStickerPane;
        private string savedError, addedError;
        private bool savingIndex;
        private int lastStickerTab;
        private readonly SemaphoreSlim stickerDownloads = new SemaphoreSlim(3, 3);

        private void ResetStickers()
        {
            stickerIndex = new StickerIndex();
            openArchive = null;
            stickerRevision = lastStickerTab = 0;
            savedError = addedError = null;
            stickerRead = null;
            nextStickerSync = DateTime.MinValue;
        }

        private async Task SaveStickerIndex()
        {
            var vault = archive;
            var index = stickerIndex;
            if (vault == null || savingIndex || index.Revision == stickerRevision) return;
            savingIndex = true;
            try
            {
                while (vault == archive && index == stickerIndex && !lifetime.IsCancellationRequested &&
                    index.Revision != stickerRevision)
                {
                    int version = index.Revision;
                    if (!await vault.SaveStickers(index.Snapshot(client.Mail.Account))) break;
                    if (index == stickerIndex) stickerRevision = version;
                }
            }
            catch (Exception) { TraceLog.Write("sticker index unavailable"); }
            finally { savingIndex = false; }
        }

        private async void StartStickerSync()
        {
            if (DateTime.UtcNow < nextStickerSync || stickerRead != null && !stickerRead.IsCompleted) return;
            var repaint = refreshStickerPane;
            await StickerSync(false);
            if (!suspended && !settingBusy && !sending && repaint == refreshStickerPane)
                repaint?.Invoke();
        }

        private Task StickerSync(bool manual)
        {
            if (stickerRead != null && !stickerRead.IsCompleted) return stickerRead;
            if (client == null || lifetime.IsCancellationRequested || !manual && DateTime.UtcNow < nextStickerSync)
                return Task.CompletedTask;
            nextStickerSync = DateTime.UtcNow.AddMinutes(15);
            return stickerRead = SyncStickerLists(client, lifetime.Token);
        }

        private async Task SyncStickerLists(AccountClient account, CancellationToken ct)
        {
            featureBusy++;
            var index = stickerIndex;
            try
            {
                try
                {
                    var before = index.Saved;
                    var list = await Task.Run(() => account.SavedStickersAsync(ct), ct);
                    if (ct.IsCancellationRequested || index != stickerIndex) return;
                    if (before == index.Saved) index.Replace(list);
                    savedError = null;
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { savedError = Error(ex); }
                try
                {
                    var before = index.Added;
                    var list = await Task.Run(() => account.StickerPacksAsync(true, ct), ct);
                    if (ct.IsCancellationRequested || index != stickerIndex) return;
                    if (before == index.Added) index.Replace(list);
                    addedError = null;
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { addedError = Error(ex); }
                if ((savedError ?? addedError) != null && nextStickerSync > DateTime.UtcNow)
                    nextStickerSync = DateTime.UtcNow.AddMinutes(3);
                await SaveStickerIndex();
            }
            finally { featureBusy--; }
        }
    }
}
