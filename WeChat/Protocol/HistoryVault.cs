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
        private static StorageFolder Folder => ApplicationData.Current.LocalCacheFolder;
        internal static bool Exists => File.Exists(Path.Combine(Folder.Path, Name));
        private static readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        private readonly Mailbox mail;
        private long saved = -1;
        private volatile bool closed;
        internal bool SaveFailed { get; private set; }

        internal HistoryVault(Mailbox mailbox) { mail = mailbox; }
        internal void Close() { closed = true; }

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

        internal async Task Save()
        {
            await gate.WaitAsync().ConfigureAwait(false);
            byte[] raw = null;
            try
            {
                long revision = mail.Revision;
                if (closed || revision == saved) return;
                raw = mail.SaveHistory();
                var data = await new DataProtectionProvider("LOCAL=user").ProtectAsync(raw.AsBuffer());
                if (closed) return;
                var temp = await Folder.CreateFileAsync(Name + ".new", CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteBufferAsync(temp, data);
                await temp.RenameAsync(Name, NameCollisionOption.ReplaceExisting);
                saved = revision;
                SaveFailed = false;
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

        internal static async Task Clear()
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                foreach (var name in new[] { Name, Name + ".new" })
                {
                    var file = await Folder.TryGetItemAsync(name);
                    if (file != null) await file.DeleteAsync(StorageDeleteOption.PermanentDelete);
                }
            }
            finally { gate.Release(); }
        }
    }
}
