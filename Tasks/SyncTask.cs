using System;
using System.Threading;
using Windows.ApplicationModel.Background;
using WeChat.Protocol;

namespace WeChat.Tasks
{
    // A separate WinRT entry point also works on Windows 10 Mobile build 10240.
    public sealed class SyncTask : IBackgroundTask
    {
        public async void Run(IBackgroundTaskInstance taskInstance)
        {
            var deferral = taskInstance.GetDeferral();
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18)))
            {
                BackgroundTaskCanceledEventHandler cancel = (task, reason) =>
                {
                    try { timeout.Cancel(); }
                    catch (ObjectDisposedException) { }
                };
                try
                {
                    taskInstance.Canceled += cancel;
                    await BackgroundSync.Run(timeout.Token);
                }
                catch (OperationCanceledException) { }
                catch (Exception) { TraceLog.Write("background unavailable"); }
                finally
                {
                    taskInstance.Canceled -= cancel;
                    deferral.Complete();
                }
            }
        }
    }
}
