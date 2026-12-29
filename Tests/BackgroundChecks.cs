using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using WeChat.Core;
#if WINDOWS_UWP
using WeChat.Protocol;
using Windows.ApplicationModel.Background;
#endif

internal static partial class Program
{
    private static byte[] LastPage(uint position, params Writer[] commands)
    {
        var list = new Writer().UInt(1, (ulong)commands.Length);
        foreach (var command in commands) list.Child(2, command);
        return new Writer().UInt(1, 0).Child(2, list).UInt(3, 0).Buffer(4, Cursor(1, position)).Build();
    }

    private static async Task ImportChecks()
    {
        var fake = new Fake();
        var client = new AccountClient(fake);
        var first = Page(1, Msg("alice", "me", "older", 1, 10));
        fake.Respond = (op, path, raw) => first;
        Check((await client.SyncAsync()).Arrivals.Count == 0 && client.Mail.ImportingHistory,
            "first page is a silent import");
        Reject<InvalidDataException>(() => client.Mail.BackgroundCheckpoint());
        client = new AccountClient(fake, Mailbox.RestoreHistory("me", client.Mail.SaveHistory()));
        Check(client.Mail.ImportingHistory, "interrupted import restored");
        await client.CatchUpAsync(Proto.Empty, CancellationToken.None);
        Check(client.Mail.ImportingHistory, "manual history does not end the live import");
        fake.Respond = (op, path, raw) => LastPage(2, Msg("alice", "me", "also old", 2, 20));
        Check((await client.SyncAsync()).Arrivals.Count == 0 && !client.Mail.ImportingHistory &&
            client.Mail.Alerts().Messages == 0 && client.Mail.MessageCount == 2, "silent last page after restart");
        var saved = client.Mail.BackgroundCheckpoint();
        var worker = Mailbox.OpenBackground("me", saved);
        worker.Apply(LastPage(3, Msg("alice", "me", "stale", 5, 50)), worker.Cursor);
        client = new AccountClient(fake, Mailbox.RestoreHistory("me", client.Mail.SaveHistory()));
        fake.Respond = (op, path, raw) => LastPage(4, Msg("alice", "me", "new", 3, 30));
        Check((await client.SyncAsync()).Arrivals.Count == 1 && client.Mail.Alerts().Messages == 1,
            "normal notification after import");
        var reset = new Writer().UInt(1, unchecked((ulong)-2006L)).Child(2, new Writer().UInt(1, 1)
            .Child(2, Msg("alice", "me", "reset", 4, 40))).UInt(3, 1).Buffer(4, Cursor(1, 2)).Build();
        fake.Respond = (op, path, raw) => reset;
        Check((await client.SyncAsync()).Arrivals.Count == 0 && client.Mail.ImportingHistory &&
            client.Mail.Alerts().Messages == 1, "reset does not create notifications");
        Check(!client.Mail.MergeBackground(worker.SaveBackground()), "reject old matching cursor during reset");
        var version = client.Mail.Revision;
        fake.Respond = (op, path, raw) => LastPage(2);
        await client.SyncAsync();
        Check(!client.Mail.ImportingHistory && client.Mail.Revision > version,
            "commit end of history even with unchanged cursor");
    }

    private static void BackgroundChecks()
    {
        ImportChecks().GetAwaiter().GetResult();
        var box = new Mailbox("me");
        Reject<InvalidDataException>(() => box.BackgroundCheckpoint());
        var a = Msg("alice", "me", "hidden text <>&", 101, 120);
        var baseline = box.Apply(LastPage(1, Msg("alice", "me", "history", 100, 100)), box.Cursor, false);
        Check(baseline.Arrivals.Count == 0 && box.Alerts().Messages == 0, "no alert for initial sync");
        var page = box.Apply(Page(2, a, a, Msg("me", "alice", "echo", 102, 121),
            Msg("room@chatroom", "me", "me:\nfrom my other device", 700, 123),
            Msg("silent", "me", "muted", 105, 122), Msg("r@chatroom", "me", "lin:\nroom", 106, 123),
            Msg("blocked", "me", "unwanted", 107, 124), Msg("folded", "me", "later", 108, 125),
            Cmd(2, new Writer().Child(1, Sk("silent")).UInt(7, uint.MaxValue).UInt(8, 0x201)),
            Cmd(2, new Writer().Child(1, Sk("r@chatroom")).UInt(17, 0)),
            Cmd(2, new Writer().Child(1, Sk("blocked")).UInt(7, uint.MaxValue).UInt(8, 9)),
            Cmd(2, new Writer().Child(1, Sk("folded")).UInt(83, 128))), box.Cursor);
        var alert = box.Alerts(page.Arrivals);
        Check(alert.Messages == 1 && alert.Arrivals == 1 && alert.Chats == 1, "aggregate only eligible messages");
        Check(box.Alerts(page.Arrivals, "alice").Arrivals == 0, "suppress focused conversation");
        Check(box.Apply(Page(3, a), box.Cursor).Arrivals.Count == 0, "deduplicate across sync");
        Check(box.ApplyPage(Page(0, Msg("old", "me", "old", 30, 22)), Proto.Empty, false, true, true)
            .Arrivals.Count == 0, "no notification on replay");
        foreach (var xml in new[] { alert.ToastXml, alert.TileXml, alert.BadgeXml })
        {
            Check(!xml.Contains("alice") && !xml.Contains("hidden text") && !xml.Contains("101") &&
                XElement.Parse(xml).Name != null, "no shell data leaks");
        }
        Check(XElement.Parse(alert.TileXml).Descendants("binding").Count() == 3 &&
            XElement.Parse(alert.ToastXml).Attribute("launch").Value == "inbox", "bounded shell bindings");
        Check(new AlertSummary { Messages = 500 }.BadgeXml == "<badge value=\"99\"/>", "badge cap");
        var snapshot = box.BackgroundCheckpoint();
        Check(!Encoding.UTF8.GetString(snapshot).Contains("hidden text"), "worker snapshot excludes message bodies");
        Reject<InvalidDataException>(() => Mailbox.OpenBackground("other", snapshot));
        Reject<InvalidDataException>(() => box.MergeBackground(snapshot.Take(3).ToArray()));
        var worker = Mailbox.OpenBackground("me", snapshot);
        Check(worker.Alerts().Messages == 1, "restore silent flags and unread count");
        Check(!box.MergeBackground(snapshot), "empty checkpoint");
        var revoke = "<sysmsg type=\"revokemsg\"><revokemsg><session>alice</session><newmsgid>101</newmsgid></revokemsg></sysmsg>";
        var b = Msg("alice", "me", "from background", 120, 140);
        var batch = worker.Apply(Page(4, Msg("alice", "me", revoke, 109, 135, 10002), b, a,
            Msg("silent", "me", "still silent", 122, 150),
            Cmd(2, new Writer().Child(1, Sk("alice")).Child(2, Sk("new name"))),
            Cmd(4, new Writer().Child(1, Sk("blocked")))), worker.Cursor);
        Check(worker.Alerts(batch.Arrivals).Arrivals == 1, "background dedup and mute");
        var firstPass = worker.SaveBackground();
        var second = Mailbox.OpenBackground("me", firstPass);
        Check(second.Apply(Page(5, b), second.Cursor).Arrivals.Count == 0, "persistent background dedup");
        var final = second.SaveBackground();
        Check(box.MergeBackground(final) && box.Cursor.SequenceEqual(Cursor(1, 5)) &&
            box.FindContact("alice").Nickname == "new name" && box.FindContact("blocked") == null &&
            box.History("alice").Single(m => m.ServerId == 101).Recalled &&
            box.History("alice").Single(m => m.ServerId == 120).Body == "from background", "ordered background commit");
        Check(!box.MergeBackground(firstPass) && !box.MergeBackground(final), "no rewind or double replay");
        var recall = box.Apply(Page(6, Msg("alice", "me", "recalled", 1010, 160),
            Msg("alice", "me", revoke.Replace("101", "1010"), 1011, 162, 10002)), box.Cursor);
        Check(box.Alerts(recall.Arrivals).Arrivals == 0, "recall suppresses pending toast");
        box.MarkRead("alice", 200);
        Check(box.Alerts(batch.Arrivals).Arrivals == 0, "read suppresses pending toast");
        var restored = Mailbox.RestoreHistory("me", box.SaveHistory());
        Check(restored.Cursor.SequenceEqual(box.Cursor) && restored.History("alice").Count == box.History("alice").Count,
            "background commit compatible with history");
    }
}

#if WINDOWS_UWP
namespace WeChat
{
    public sealed partial class MainPage
    {
        private async Task CheckAlerts()
        {
            var file = await Windows.Storage.ApplicationData.Current.LocalFolder.CreateFileAsync(
                "toast.txt", Windows.Storage.CreationCollisionOption.ReplaceExisting);
            string outcome = "SKIP: Windows notification history unavailable";
            try
            {
                if (ShellAlerts.ToastAvailable && Windows.Foundation.Metadata.ApiInformation.IsMethodPresent(
                    "Windows.UI.Notifications.ToastNotificationHistory", "GetHistory"))
                {
                    ShellAlerts.Toasts = true;
                    var history = Windows.UI.Notifications.ToastNotificationManager.History;
                    var summary = new AlertSummary { Messages = 3, Chats = 2, Arrivals = 2 };
                    if (!ShellAlerts.Publish(summary)) throw new Exception("shell update failed");
                    await Until(() => history.GetHistory().Any(t => t.Tag == "messages" && t.Group == "inbox"),
                        "test notification posted");
                    var toast = history.GetHistory().Single(t => t.Tag == "messages" && t.Group == "inbox");
                    if (toast.Content.DocumentElement.GetAttribute("launch") != "inbox" ||
                        !toast.Content.GetXml().Contains("3 条未读")) throw new Exception("unexpected toast binding");
                    if (!ShellAlerts.Publish(new AlertSummary())) throw new Exception("shell clear failed");
                    await Until(() => !history.GetHistory().Any(t => t.Tag == "messages" && t.Group == "inbox"),
                        "test notification cleared");
                    outcome = "PASS: silent Windows toast, activation argument and cleanup";
                }
            }
            finally
            {
                ShellAlerts.Clear();
                ShellAlerts.Toasts = false;
                await Windows.Storage.FileIO.WriteTextAsync(file, outcome);
            }
        }

        private static Mailbox ProbeMailbox()
        {
            var box = new Mailbox("probe");
            var cursor = new Writer().UInt(1, 1).Child(2, new Writer().UInt(1, 1).UInt(2, 7));
            box.Apply(new Writer().UInt(1, 0).Child(2, new Writer().UInt(1, 0)).UInt(3, 0)
                .Buffer(4, cursor.Build()).Build(), box.Cursor);
            return box;
        }

        private async Task PrepareTimer()
        {
            var access = await BackgroundExecutionManager.RequestAccessAsync();
            if (!BackgroundSync.Allowed(access)) throw new Exception("timer permission " + access);
            BackgroundSync.Register();
            ShellAlerts.Toasts = false;
            await SessionVault.Save(new byte[] { 1, 2, 3 });
            await new HistoryVault(ProbeMailbox()).Save(true);
        }

        private async Task CheckVisibleRead()
        {
            var box = client.Mail;
            var row = box.Conversations().Single(x => x.Peer == peer);
            bool active = focused;
            focused = false;
            box.MarkUnread(peer);
            RenderChat();
            if (!box.Conversations().Single(x => x.Peer == peer).MarkedUnread)
                throw new Exception("inactive chat auto-read");
            var pane = new Windows.UI.Xaml.Controls.StackPanel();
            ShowDetail("测试", pane);
            focused = true;
            MarkVisibleRead();
            if (!box.Conversations().Single(x => x.Peer == row.Peer).MarkedUnread)
                throw new Exception("modal chat auto-read");
            GoBack();
            ToBottom();
            await Until(() => AtBottom(), "scroll to latest");
            MarkVisibleRead();
            if (box.Conversations().Single(x => x.Peer == row.Peer).MarkedUnread)
                throw new Exception("visible latest remains unread");
            focused = active;
        }

        private async Task CheckWorker()
        {
            if (!Windows.ApplicationModel.Package.Current.Id.Name.StartsWith("WeChat.LocalTests.", StringComparison.Ordinal))
                throw new Exception("not an isolated package");
            var access = await BackgroundExecutionManager.RequestAccessAsync();
            if (!BackgroundSync.Allowed(access)) throw new Exception("background permission " + access);
            var box = ProbeMailbox();
            var vault = new HistoryVault(box);
            var trigger = new ApplicationTrigger();
            var builder = new BackgroundTaskBuilder { TaskEntryPoint = BackgroundSync.Entry, Name = "WeChat.LocalTests.Probe" };
            builder.SetTrigger(trigger);
            var probe = builder.Register();
            try
            {
                BackgroundSync.Register();
                if (!BackgroundSync.Registered) throw new Exception("missing timer or internet trigger");
                ShellAlerts.Toasts = false;
                await SessionVault.Save(new byte[] { 1, 2, 3 });
                await vault.Save(true);
                using (var held = BackgroundStore.TryEnter())
                {
                    using (var next = BackgroundStore.TryEnter())
                        if (held == null || next != null) throw new Exception("missing exclusive foreground lease");
                }
                var finished = new TaskCompletionSource<string>();
                probe.Completed += (task, args) =>
                {
                    try { args.CheckResult(); finished.TrySetResult("ok"); }
                    catch (Exception ex) { finished.TrySetResult(ex.GetType().Name + " " + ex.HResult.ToString("X8")); }
                };
                var result = await trigger.RequestAsync();
                if (result != ApplicationTriggerResult.Allowed) throw new Exception("background trigger " + result);
                await Task.WhenAny(finished.Task, Task.Delay(20000));
                if (!finished.Task.IsCompleted || await finished.Task != "ok") throw new Exception("worker " +
                    (finished.Task.IsCompleted ? finished.Task.Result : "timeout"));
                if (!await BackgroundStore.Merge(box) || box.History("sample").Single().Body != "background sample" ||
                    box.Alerts().Messages != 1 || await BackgroundStore.Merge(box))
                    throw new Exception("background handoff " + BackgroundSync.LastResult);
                if ((await HistoryVault.Load("probe")).MessageCount != 0) throw new Exception("worker modified history");
                await vault.Save(true);
                if ((await HistoryVault.Load("probe")).MessageCount != 1) throw new Exception("foreground save after resume");
                var cancelled = new CancellationToken(true);
                try
                {
                    await BackgroundStore.Save(new byte[] { 1 }, cancelled);
                    throw new Exception("accepted cancelled background replace");
                }
                catch (OperationCanceledException) { }
                var reopened = await BackgroundStore.Open("probe");
                if (!box.Cursor.SequenceEqual(reopened.Cursor)) throw new Exception("cancelled background cursor changed");
                if (!ShellAlerts.Publish(box.Alerts(), true)) throw new Exception("badge or tile error");
                if (!BackgroundSync.LastResult.EndsWith("同步成功")) throw new Exception("missing worker status");
            }
            finally
            {
                vault.Close();
                probe.Unregister(true);
                BackgroundSync.Disable();
                ShellAlerts.Clear();
                await SessionVault.Clear();
                await HistoryVault.Clear();
            }
            if (BackgroundSync.Registered || BackgroundStore.Exists) throw new Exception("background removal");
        }
    }
}
#endif
