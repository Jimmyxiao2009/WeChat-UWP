using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Windows.Storage;
using WeChat.Core;

namespace WeChat.Protocol
{
    // Development diagnostics only. Never pass message bodies, account IDs,
    // approval material, exception messages or keys to the trace.
    internal static class TraceLog
    {
        private static readonly Queue<string> recent = new Queue<string>();

        [System.Diagnostics.Conditional("DEBUG")]
        internal static void Write(string line)
        {
            lock (recent)
            {
                try
                {
                    recent.Enqueue(DateTime.UtcNow.ToString("HH:mm:ss") + " " + line);
                    if (recent.Count > 180) recent.Dequeue();
                    File.WriteAllLines(Path.Combine(ApplicationData.Current.TemporaryFolder.Path,
                        "protocol-status.txt"), recent);
                }
                catch (Exception) { /* A diagnostic write must never cause a retry. */ }
            }
        }

        [System.Diagnostics.Conditional("DEBUG")]
        internal static void Page(SyncPage page)
        {
            Write("sync status=" + page.Code + " more=" + page.More + " commands=" + page.Commands.Count +
                " kinds=" + string.Join(",", page.Commands.GroupBy(c => c.Id).Take(24).Select(g => g.Key + "x" + g.Count())) +
                " deferred=" + page.Deferred + " malformed=" + page.Invalid + " complexXml=" + page.ComplexXml);
        }
    }
}
