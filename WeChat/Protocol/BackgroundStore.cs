using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using WeChat.Core;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Security.Cryptography.DataProtection;
namespace WeChat.Protocol
{
    // The foreground owns a lease until it suspends or exits. Windows closes
    // handles on termination. An old lock file by itself never blocks a launch.
    internal static class BackgroundStore
    {
        internal const string Name = "updates.bin";
        private static StorageFolder Folder => ApplicationData.Current.LocalCacheFolder;
        internal static bool Exists => File.Exists(Path.Combine(Folder.Path, Name));

        internal static FileStream TryEnter()
        {
            try
            {
                return File.Open(Path.Combine(Folder.Path, "sync.lock"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 65535) == 32 || (ex.HResult & 65535) == 33)
            {
                return null; // Sharing or lock violation only.
            }
        }

        internal static async Task<FileStream> Enter(CancellationToken token)
        {
            for (int i = 0; i < 220; i++)
            {
                token.ThrowIfCancellationRequested();
                var handle = TryEnter();
                if (handle != null) return handle;
                await Task.Delay(100, token).ConfigureAwait(false);
            }
            throw new TimeoutException("后台同步仍在运行");
        }

        internal static async Task Save(byte[] raw, CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var data = await new DataProtectionProvider("LOCAL=user").ProtectAsync(raw.AsBuffer());
                var file = await Folder.CreateFileAsync(Name + ".new", CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteBufferAsync(file, data);
                token.ThrowIfCancellationRequested();
                await file.RenameAsync(Name, NameCollisionOption.ReplaceExisting);
            }
            finally { Array.Clear(raw, 0, raw.Length); }
        }

        private static async Task<byte[]> Load()
        {
            var file = await Folder.GetFileAsync(Name);
            Proto.Require((await file.GetBasicPropertiesAsync()).Size <= BackgroundBatch.MaxSize + 65536,
                "后台增量过大");
            var data = await FileIO.ReadBufferAsync(file);
            return (await new DataProtectionProvider().UnprotectAsync(data)).ToArray();
        }

        internal static async Task<Mailbox> Open(string account)
        {
            var bytes = await Load();
            try { return Mailbox.OpenBackground(account, bytes); }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }

        internal static async Task<bool> Merge(Mailbox mail)
        {
            if (!Exists) return false;
            try
            {
                var bytes = await Load();
                try { return mail.MergeBackground(bytes); }
                finally { Array.Clear(bytes, 0, bytes.Length); }
            }
            catch (Exception)
            {
                // Continue from the last committed foreground cursor instead.
                TraceLog.Write("background checkpoint unavailable");
                return false;
            }
        }

        internal static async Task Clear()
        {
            foreach (var name in new[] { Name, Name + ".new" })
            {
                var file = await Folder.TryGetItemAsync(name);
                if (file != null) await file.DeleteAsync(StorageDeleteOption.PermanentDelete);
            }
        }
    }
}
