using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using WeChat.Core;
using Windows.ApplicationModel.Background;
namespace WeChat.Protocol
{
    internal static class BackgroundSync
    {
        internal const string Entry = "WeChat.Tasks.SyncTask";
        internal const string Timer = "WeChat.Sync.Timer", Network = "WeChat.Sync.Internet";
        private static IDictionary<string, object> Settings => ApplicationData.Current.LocalSettings.Values;
        private static object Read(string key)
        {
            object value;
            Settings.TryGetValue(key, out value);
            return value;
        }

        internal static bool Enabled => true.Equals(Read("background"));
        internal static bool Allowed(BackgroundAccessStatus status)
        {
            // The original 10240 access values are 1 and 2. Later builds
            // also return AlwaysAllowed (4) or AllowedSubjectToSystemPolicy (5).
            int n = (int)status;
            return n == 1 || n == 2 || n == 4 || n == 5;
        }

        internal static bool Registered
        {
            get
            {
                var names = BackgroundTaskRegistration.AllTasks.Values.Select(t => t.Name).ToArray();
                return names.Contains(Timer) && names.Contains(Network);
            }
        }

        private static void Register(string name, IBackgroundTrigger trigger)
        {
            var builder = new BackgroundTaskBuilder { Name = name, TaskEntryPoint = Entry };
            builder.SetTrigger(trigger);
            builder.AddCondition(new SystemCondition(SystemConditionType.InternetAvailable));
            builder.Register();
        }

        internal static void Disable()
        {
            Settings["background"] = false;
            foreach (var task in BackgroundTaskRegistration.AllTasks.Values.ToArray())
                if (task.Name == Timer || task.Name == Network) task.Unregister(true);
            Settings.Remove("backgroundResult");
        }

        internal static void Register()
        {
            if (!Allowed(BackgroundExecutionManager.GetAccessStatus()))
                throw new UnauthorizedAccessException("系统未允许后台运行");
            if (Enabled && Registered) return;
            Disable();
            try
            {
                Register(Timer, new TimeTrigger(15, false));
                Register(Network, new SystemTrigger(SystemTriggerType.InternetAvailable, false));
                Settings["background"] = true;
            }
            catch { Disable(); throw; }
        }

        internal static string LastResult => Read("backgroundResult") as string;
        internal static void Record(string label)
        {
            Settings["backgroundResult"] = DateTime.Now.ToString("MM-dd HH:mm") + " · " + label;
        }

        internal static async Task Run(CancellationToken token)
        {
            if (!Enabled) return;
            using (var lease = BackgroundStore.TryEnter())
            {
                // An active foreground window already polls and publishes.
                if (lease == null || !Enabled) return;
                try
                {
                    if (!SessionVault.Exists || !BackgroundStore.Exists)
                    {
                        Record("请打开应用完成同步");
                        return;
                    }
                    using (var session = new Session())
                    {
                        // Never renew, forget or persist credentials in the worker.
                        await session.LoadState();
                        await Pull(session, token);
                    }
                }
                catch (OperationCanceledException) { Record("本次运行已中止"); }
                catch (ServiceException) { Record("请回到应用检查登录状态"); }
                catch (InvalidDataException) { Record("请回到应用补同步"); }
                catch (Exception) { Record("同步未完成，稍后再试"); }
            }
        }

        // A development check can run this same read against a throwaway
        // checkpoint without registering tasks, publishing or saving changes.
        internal static async Task<AlertSummary> Read(IAccountTransport transport, Mailbox mail, CancellationToken token)
        {
            var client = new AccountClient(transport, mail);
            var arrivals = new List<ChatMessage>();
            bool more = false;
            for (int i = 0; i < 3; i++)
            {
                var before = mail.Cursor;
                var page = await client.SyncAsync(7, true, token);
                token.ThrowIfCancellationRequested();
                // Let the foreground handle a reset or an unparseable page.
                Proto.Require(page.Code == 0 && page.Invalid == 0 && page.Cursor.Length != 0,
                    "后台同步需要前台确认");
                // Do not acknowledge or announce a page that cannot be
                // committed relative to the last saved foreground position.
                Proto.Require(page.Commands.Count == 0 || !before.SequenceEqual(page.Cursor),
                    "后台同步位置未推进");
                arrivals.AddRange(page.Arrivals);
                more = page.More;
                if (!more) break;
            }
            token.ThrowIfCancellationRequested();
            var result = mail.Alerts(arrivals);
            result.More = more;
            return result;
        }

        internal static async Task Pull(IAccountTransport transport, CancellationToken token)
        {
            var mail = await BackgroundStore.Open(transport.Account);
            var summary = await Read(transport, mail, token);
            if (!Enabled) return;
            await BackgroundStore.Save(mail.SaveBackground(), token);
            token.ThrowIfCancellationRequested();
            if (!Enabled) return;
            bool ok = ShellAlerts.Publish(summary);
            Record(!ok ? "已同步，请检查系统通知" : summary.More ? "已同步一部分" : "同步成功");
        }
    }
}
