using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Security.Cryptography.DataProtection;
using Windows.Storage;
using WeChat.Core;

namespace WeChat.Protocol
{
    // One encrypted archive for the remembered account. A replacement is committed
    // only after both cursor and messages have been serialized and protected.
    internal sealed class HistoryVault
    {
        private const string Name = "history.bin";
        private const string StickerName = "stickers.bin";
        private static StorageFolder Folder => ApplicationData.Current.LocalCacheFolder;
        internal static bool Exists => File.Exists(Path.Combine(Folder.Path, Name));
        internal static bool HasStickers => File.Exists(Path.Combine(Folder.Path, StickerName));
        private static readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        private readonly Mailbox mail;
        private long saved = -1, checkpoint = -1;
        private volatile bool closed;
        internal bool SaveFailed { get; private set; }

        internal HistoryVault(Mailbox mailbox) { mail = mailbox; }
        internal void Close() { closed = true; }

        internal async Task<StickerIndex> LoadStickers()
        {
            await gate.WaitAsync().ConfigureAwait(false);
            byte[] raw = null;
            try
            {
                if (closed || !HasStickers) return new StickerIndex();
                var file = await Folder.GetFileAsync(StickerName);
                Proto.Require((await file.GetBasicPropertiesAsync()).Size <= 8 * 1024 * 1024, "表情索引过大");
                raw = (await new DataProtectionProvider().UnprotectAsync(await FileIO.ReadBufferAsync(file))).ToArray();
                return StickerIndex.Restore(mail.Account, raw);
            }
            catch (Exception) { return new StickerIndex(); }
            finally
            {
                if (raw != null) Array.Clear(raw, 0, raw.Length);
                gate.Release();
            }
        }

        internal async Task<bool> SaveStickers(byte[] raw)
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (closed) return false;
                var data = await new DataProtectionProvider("LOCAL=user").ProtectAsync(raw.AsBuffer());
                if (closed) return false;
                var temp = await Folder.CreateFileAsync(StickerName + ".new", CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteBufferAsync(temp, data);
                await temp.RenameAsync(StickerName, NameCollisionOption.ReplaceExisting);
                return true;
            }
            catch (Exception) { return false; }
            finally
            {
                Array.Clear(raw, 0, raw.Length);
                gate.Release();
            }
        }

        internal static async Task<Mailbox> Load(string account)
        {
            await gate.WaitAsync().ConfigureAwait(false);
            byte[] raw = null;
            try
            {
                if (!Exists) return null;
                var file = await Folder.GetFileAsync(Name);
                Proto.Require((await file.GetBasicPropertiesAsync()).Size <= Proto.MaxBytes + 65536, "历史文件过大");
                var data = await FileIO.ReadBufferAsync(file);
                raw = (await new DataProtectionProvider().UnprotectAsync(data)).ToArray();
                return Mailbox.RestoreHistory(account, raw);
            }
            catch (Exception)
            {
                // A damaged archive must not prevent a fresh authenticated sync.
                TraceLog.Write("history unavailable");
                return null;
            }
            finally
            {
                if (raw != null) Array.Clear(raw, 0, raw.Length);
                gate.Release();
            }
        }

        internal async Task Save(bool prepareBackground = false)
        {
            await gate.WaitAsync().ConfigureAwait(false);
            byte[] raw = null;
            try
            {
                long revision = mail.Revision;
                if (closed) return;
                if (revision == saved)
                {
                    if (prepareBackground) await Prepare(revision);
                    return;
                }
                raw = mail.SaveHistory();
                var data = await new DataProtectionProvider("LOCAL=user").ProtectAsync(raw.AsBuffer());
                if (closed) return;
                var temp = await Folder.CreateFileAsync(Name + ".new", CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteBufferAsync(temp, data);
                await temp.RenameAsync(Name, NameCollisionOption.ReplaceExisting);
                saved = revision;
                SaveFailed = false;
                if (prepareBackground) await Prepare(revision);
            }
            catch (Exception)
            {
                SaveFailed = true;
                TraceLog.Write("history save failed");
            }
            finally
            {
                if (raw != null) Array.Clear(raw, 0, raw.Length);
                gate.Release();
            }
        }

        // Save the worker checkpoint only after committing the main archive.
        // A foreground edit during protection will be included by the next save.
        private async Task Prepare(long revision)
        {
            if (closed || !BackgroundSync.Enabled || checkpoint == revision && BackgroundStore.Exists) return;
            try
            {
                if (mail.Revision != revision) return;
                if (mail.ImportingHistory || mail.Cursor.Length == 0)
                {
                    if (BackgroundStore.Exists) await BackgroundStore.Clear();
                    checkpoint = -1;
                    return;
                }
                var raw = mail.BackgroundCheckpoint();
                if (closed || mail.Revision != revision)
                {
                    Array.Clear(raw, 0, raw.Length);
                    return;
                }
                await BackgroundStore.Save(raw, CancellationToken.None);
                checkpoint = revision;
            }
            catch (Exception) { BackgroundSync.Record("无法保存后台同步位置"); }
        }

        internal static async Task ClearCheckpoint()
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try { await BackgroundStore.Clear(); }
            finally { gate.Release(); }
        }

        internal static async Task Clear()
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await BackgroundStore.Clear();
                foreach (var name in new[] { Name, Name + ".new", StickerName, StickerName + ".new" })
                {
                    var file = await Folder.TryGetItemAsync(name);
                    if (file != null) await file.DeleteAsync(StorageDeleteOption.PermanentDelete);
                }
            }
            finally { gate.Release(); }
        }
    }
}
