#if WINDOWS_UWP
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WeChat.Core;

namespace WeChat.Protocol
{
    // Linked only in the temporary, uniquely named test package. Return one
    // ordinary, synthetic text message using the real worker and mailbox.
    internal sealed class TaskProbe : IAccountTransport
    {
        internal static async Task ReportTimer()
        {
            var box = await HistoryVault.Load("probe");
            bool changed = await BackgroundStore.Merge(box);
            var file = await Windows.Storage.ApplicationData.Current.LocalFolder.CreateFileAsync(
                "timer.txt", Windows.Storage.CreationCollisionOption.ReplaceExisting);
            await Windows.Storage.FileIO.WriteTextAsync(file, box.Alerts().Messages == 1 && changed
                ? "PASS" : "FAIL " + BackgroundSync.LastResult);
        }

        public string Account => "probe";
        public string DeviceType => "test";
        public byte[] CreateBaseRequest() => Proto.Empty;
        private static Writer Sk(string text) => new Writer().Text(1, text, 128);

        public Task<byte[]> ExchangeAsync(int operation, string path, byte[] request, CancellationToken cancellation)
        {
            var p = new Proto(request);
            var key = new Proto(p.Unbuffer(3));
            if (operation != 138 || path != "/cgi-bin/micromsg-bin/newsync" || p.UInt(4) != 7 ||
                key.Child(2).UInt(2) != 7) throw new InvalidDataException("Unexpected background sync");
            var message = new Writer().UInt(1, 1).Child(2, Sk("sample")).Child(3, Sk(Account))
                .UInt(4, 1).Child(5, Sk("background sample")).UInt(6, 1).UInt(7, 0)
                .Buffer(8, Proto.Empty).UInt(9, 900).UInt(12, 900);
            var list = new Writer().UInt(1, 1).Child(2, new Writer().UInt(1, 5).Buffer(2, message.Build()));
            var cursor = new Writer().UInt(1, 1).Child(2, new Writer().UInt(1, 1).UInt(2, 8));
            return Task.FromResult(new Writer().UInt(1, 0).Child(2, list).UInt(3, 0).Buffer(4, cursor.Build()).Build());
        }
    }
}
#endif
