using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Security.Cryptography.DataProtection;
using Windows.Storage;
using WeChat.Core;
using static WeChat.Core.Proto;

namespace WeChat.Protocol
{
    // One device-bound session per app user. Never put credentials in roaming
    // settings, diagnostic files, the repository or a plaintext fallback.
    internal static class SessionVault
    {
        private const string FileName = "session.bin";
        private static StorageFolder Folder => ApplicationData.Current.LocalCacheFolder;
        internal static bool Exists => File.Exists(Path.Combine(Folder.Path, FileName));
        internal static async Task Save(byte[] plain)
        {
            var protectedData = await new DataProtectionProvider("LOCAL=user").ProtectAsync(plain.AsBuffer());
            var temp = await Folder.CreateFileAsync(FileName + ".new", CreationCollisionOption.ReplaceExisting);
            await FileIO.WriteBufferAsync(temp, protectedData);
            await temp.RenameAsync(FileName, NameCollisionOption.ReplaceExisting);
        }
        internal static async Task<byte[]> Load()
        {
            var file = await Folder.GetFileAsync(FileName);
            Require((await file.GetBasicPropertiesAsync()).Size < 4 * 1024 * 1024, "Invalid session size");
            var protectedData = await FileIO.ReadBufferAsync(file);
            return (await new DataProtectionProvider().UnprotectAsync(protectedData)).ToArray();
        }
        internal static async Task Clear()
        {
            foreach (string name in new[] { FileName, FileName + ".new" })
            {
                var file = await Folder.TryGetItemAsync(name);
                if (file != null) await file.DeleteAsync(StorageDeleteOption.PermanentDelete);
            }
        }
    }

    internal sealed partial class Session
    {
        private byte[] autoKey = Empty, keyInfo = Empty;
        private bool remember;
        internal bool SaveFailed { get; private set; }

        private void Validate()
        {
            Require(uin != 0 && cookie.Length <= 15 && origin.Length > 0 && origin.Length <= 65536 &&
                (requestKey.Length == 24 && responseKey.Length == 24 ||
                 requestKey.Length == 0 && responseKey.Length == 0 && origin.Length == 16) &&
                autoKey.Length <= 1024 * 1024 && keyInfo.Length <= 1024 * 1024, "Invalid login keys");
        }

        internal async Task Remember()
        {
            Validate();
            var raw = new Writer().UInt(1, 1).Bytes(2, device).Text(3, Account, 512).UInt(4, uin)
                .Text(5, longHost, 253).Text(6, shortHost, 253).Bytes(7, cookie).Bytes(8, origin)
                .Bytes(9, requestKey).Bytes(10, responseKey).Bytes(11, autoKey).Bytes(12, keyInfo).Build();
            try
            {
                await SessionVault.Save(raw);
                remember = true;
                SaveFailed = false;
            }
            catch (Exception)
            {
                SaveFailed = true;
                TraceLog.Write("session save failed");
            }
            finally { Array.Clear(raw, 0, raw.Length); }
        }

        internal async Task LoadState()
        {
            var raw = await SessionVault.Load();
            try
            {
                var state = new Proto(raw);
                Require(state.UInt(1) == 1 && device.SequenceEqual(state.Bytes(2)), "Device changed");
                Account = Identity(state.Text(3));
                uin = state.UInt32(4);
                longHost = state.Text(5);
                shortHost = state.Text(6);
                cookie = state.Bytes(7);
                origin = state.Bytes(8);
                requestKey = state.Bytes(9);
                responseKey = state.Bytes(10);
                autoKey = state.Bytes(11);
                keyInfo = state.Bytes(12);
                Validate();
            }
            finally { Array.Clear(raw, 0, raw.Length); }
        }

        internal async Task<AccountClient> Restore(CancellationToken token)
        {
            await LoadState();
            token.ThrowIfCancellationRequested();
            // No account is shown before a verified reply. Renew only on an
            // explicit session rejection, never after an ambiguous timeout.
            var history = await HistoryVault.Load(Account);
            if (history != null) await BackgroundStore.Merge(history);
            var account = new AccountClient(this, history);
            try { TraceLogSync(await account.SyncAsync(live: history != null, scene: history == null ? 6u : 7u, token: token)); }
            catch (ServiceException e) when (e.Code == -13 && autoKey.Length >= 24)
            {
                token.ThrowIfCancellationRequested();
                await SessionVault.Clear();
                await Renew(token);
                TraceLogSync(await account.SyncAsync(live: history != null, scene: history == null ? 6u : 7u, token: token));
            }
            await Remember();
            return account;
        }

        private static void TraceLogSync(SyncPage page) => TraceLog.Page(page);

        private async Task Renew(CancellationToken token)
        {
            var inner = new ExchangeKey(true);
            var auth = new Proto(autoKey);
            var first = auth.Unbuffer(1);
            Require(first.Length == 32 && auth.Unbuffer(2).Length > 0, "Invalid automatic login token");
            var extra = new Writer().Child(2, new Writer().Buffer(4, new byte[] { 0 }));
            if (keyInfo.Length != 0) extra.Buffer(5, keyInfo);
            var aes = new Writer().Bytes(1, Base(uin, 12)).Child(2, extra).Buffer(3, autoKey)
                .UInt(6, 0).Text(9, Name, 255).Text(10, DeviceType, 1024).Text(11, "en", 2)
                .Bytes(12, Empty).Text(19, DeviceType, 1024);
            var rsa = new Writer().Buffer(2, first).Child(3, new Writer().UInt(1, 713).Buffer(2, inner.Point));
            var request = new Writer().Child(1, rsa).Child(2, aes).Build();
            byte[] reply = null;
            try
            {
                reply = await ExchangeAsync(763, "/cgi-bin/micromsg-bin/secautoauth", request, token);
                ReadAccount(inner, reply);
            }
            finally
            {
                Array.Clear(first, 0, first.Length);
                Array.Clear(request, 0, request.Length);
                if (reply != null) Array.Clear(reply, 0, reply.Length);
            }
        }
    }
}
