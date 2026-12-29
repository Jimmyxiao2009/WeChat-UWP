using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WeChat.Core;
using WeChat.Protocol;
using Windows.Storage;
namespace WeChat
{
    public sealed partial class MainPage
    {
        private bool checking;
        private int syncSuccesses, syncCommands, syncDeferred, syncInvalid;
        private void CountPage(SyncPage page)
        {
            if (page.StickersChanged) nextStickerSync = DateTime.MinValue;
            syncSuccesses++;
            syncCommands += page.Commands.Count;
            syncDeferred += page.Deferred;
            syncInvalid += page.Invalid;
        }

        private static string CheckFailure(Exception ex) => ex is ServiceException ?
            "service-" + ((ServiceException)ex).Code : ex.GetType().Name;

        private static string MomentFailure(Exception error)
        {
            if (error is MomentUnavailableException) return "unavailable";
            if (!(error is System.IO.InvalidDataException)) return CheckFailure(error);
            switch (error.Message)
            {
                case "动态与账号不匹配": return "ineligible";
                case "动态已改变或不可见": return "changed";
                case "动态编号不匹配": return "wrong-target";
                case "Unknown post type": return "unknown-format";
                case "Buffer length mismatch": return "length-mismatch";
                case "Oversized post": return "limit";
                case "Oversized feed cursor": return "cursor-limit";
                case "Invalid identity": return "identity";
                case "Invalid reply length": return "envelope-length";
            }
            // Map only local parser labels and small field numbers. Never export
            // a raw exception message or the contents of the response.
            for (int n = 1; n <= 32; n++)
            {
                if (error.Message == "Missing integer " + n) return "integer-" + n;
                if (error.Message == "Missing bytes " + n) return "bytes-" + n;
                if (error.Message == "Duplicate or mistyped field " + n) return "shape-" + n;
            }
            return "structure";
        }

        private static async Task CheckRead(List<string> results, string name, Func<Task> read, CancellationToken ct)
        {
            try
            {
                await Task.Run(read, ct);
                results.Add(name + "=ok");
            }
            catch (Exception ex) { results.Add(name + "=" + MomentFailure(ex)); }
        }

        private static async Task CheckBackgroundRead(Mailbox mail, CancellationToken token)
        {
            using (var snapshot = new Session())
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(18));
                await snapshot.LoadState();
                var bytes = mail.BackgroundCheckpoint();
                try
                {
                    var worker = Mailbox.OpenBackground(snapshot.Account, bytes);
                    await BackgroundSync.Read(snapshot, worker, timeout.Token);
                    var data = worker.SaveBackground();
                    try { Mailbox.OpenBackground(snapshot.Account, data); }
                    finally { Array.Clear(data, 0, data.Length); }
                }
                finally { Array.Clear(bytes, 0, bytes.Length); }
            }
        }

        private void TestChat_Click(object sender, RoutedEventArgs e) => CheckChat(false);
        // The CLI is intended only for the registered development package. It
        // never initiates a login, sends messages, fetches chat media, or writes
        // contact settings. Only a fixed set of aggregate counters is exported.
        internal async void CheckChat(bool report, bool includeMoments = false, bool includeStickers = false,
            bool includeBackground = false)
        {
            if (checking || (report && !Windows.ApplicationModel.Package.Current.IsDevelopmentMode)) return;
            checking = true;
            var results = new List<string>();
            try
            {
                for (int i = 0; report && i < 200 && lifetime != null && client == null; i++)
                    await Task.Delay(200);
                if (client == null || lifetime == null || lifetime.IsCancellationRequested)
                {
                    results.Add("session=unavailable");
                    return;
                }
                featureBusy++;
                try
                {
                    ChatCheck.Text = "正在检查登录和聊天连接…";
                    var ct = lifetime.Token;
                    var account = client;
                    var box = account.Mail;
                    // An in-flight refresh may have counted its last page and still
                    // be saving it. Start this check at a fresh request boundary.
                    for (int i = 0; i < 250 && syncing; i++) await Task.Delay(200, ct);
                    try
                    {
                        var heartbeat = await Task.Run(() => account.HeartbeatAsync((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct), ct);
                        results.Add("heartbeat=" + (heartbeat.NextInterval > 0 ? "ok" : "unconfirmed"));
                    }
                    catch (Exception ex) { results.Add("heartbeat=" + CheckFailure(ex)); }
                    int previous = syncSuccesses;
                    if (!syncing) Refresh();
                    for (int i = 0; i < 250 && syncing && previous == syncSuccesses; i++) await Task.Delay(200, ct);
                    results.Add("sync=" + (previous != syncSuccesses ? "ok" : "unconfirmed"));
                    results.Add("pages=" + syncSuccesses + " commands=" + syncCommands + " deferred=" + syncDeferred +
                        " invalid=" + syncInvalid);
                    results.Add("threads=" + box.Conversations().Count + " messages=" + box.MessageCount);
                    try
                    {
                        var profile = await Task.Run(() => account.ProfileAsync(box.Account, ct), ct);
                        results.Add("profile=" + (profile?.Id == box.Account ? "ok" : "unconfirmed"));
                    }
                    catch (Exception ex) { results.Add("profile=" + CheckFailure(ex)); }
                    try
                    {
                        using (var ticket = await Task.Run(() => account.GetCdnAsync(ct), ct))
                            results.Add("media-ticket=ok endpoints=" + ticket.Addresses.Length);
                    }
                    catch (Exception ex) { results.Add("media-ticket=" + CheckFailure(ex)); }
                    try
                    {
                        var test = await Task.Run(() => VoiceCodec.Decode(VoiceCodec.Encode(new short[16000])), ct);
                        results.Add("silk=" + (test.Length > 44 ? "ok" : "unavailable"));
                    }
                    catch (Exception ex) { results.Add("silk=" + CheckFailure(ex)); }
                    // Only an explicit developer check reads the timeline. Do
                    // not export text, names, media URLs, IDs or timestamps.
                    if (report)
                    {
                        await CheckRead(results, "favorite-space", () => account.FavoriteSpaceAsync(ct), ct);
                        await CheckRead(results, "reminders", () => account.RemindersAsync(ct), ct);
                        await CheckRead(results, "status-icons", () => account.StatusIconsAsync(ct), ct);
                        await CheckRead(results, "status-history", () => account.StatusHistoryAsync(ct), ct);
                        if (includeMoments)
                            await CheckRead(results, "moment-pins", () => account.PinnedPostsAsync(box.Account, ct), ct);
                    }
                    if (report && includeMoments)
                    {
                        string stage = "timeline";
                        try
                        {
                            var page = await Task.Run(() => account.MomentsAsync(null, ct), ct);
                            results.Add("moment-timeline=ok");
                            stage = "detail";
                            var first = page.Posts.FirstOrDefault(account.CanInteract);
                            if (first == null) results.Add(page.Posts.Count == 0 ?
                                "moment-detail=empty" : "moment-detail=ineligible");
                            else
                            {
                                if (first != page.Posts[0]) results.Add("moment-first=ineligible");
                                var post = await Task.Run(() => account.PostAsync(first, ct), ct);
                                results.Add("moment-detail=" + (first.SameContent(post) ? "ok" : "changed"));
                            }
                        }
                        catch (Exception ex) { results.Add("moment-" + stage + "=" + MomentFailure(ex)); }
                    }
                    if (report && includeBackground)
                    {
                        try
                        {
                            await Task.Run(() => CheckBackgroundRead(box, ct), ct);
                            results.Add("background-read=ok");
                        }
                        catch (Exception ex) { results.Add("background-read=" + CheckFailure(ex)); }
                        results.Add("background-mode=" + (!BackgroundSync.Enabled ? "off" :
                            BackgroundSync.Registered ? "enabled" : "missing"));
                    }
                    if (report && includeStickers) await CheckStickerReads(account, results, ct);
                    await SaveLocal();
                    results.Add("contact-sync=" + peopleStatus + " commands=" + peopleReceived + " invalid=" + peopleErrors +
                        " contacts=" + box.ContactCount + " empty-pinned-or-folded=" + box.EmptyPinnedOrFolded().Count);
                    results.Add("archive=" + (archive == null ? "off" :
                        HistoryVault.Exists && !archive.SaveFailed ? "ok" : "failed"));
                    ct.ThrowIfCancellationRequested();
                    ChatCheck.Text = "心跳 " + (results.Contains("heartbeat=ok") ? "正常" : "待确认") + "  ·  消息同步 " + (previous != syncSuccesses ? "正常" : "待确认") + "  ·  个人资料 " +
                        (results.Contains("profile=ok") ? "正常" : "待确认") + "\n媒体授权 " +
                        (results.Any(x => x.StartsWith("media-ticket=ok")) ? "正常" : "待确认") + "  ·  语音编解码 " +
                        (results.Contains("silk=ok") ? "正常" : "待确认") + "\n已同步 " + syncSuccesses + " 批，" +
                        syncInvalid + " 条解析失败，" + (syncDeferred - syncInvalid) + " 条指令暂未处理。";
                    Render();
                }
                finally { featureBusy--; }
            }
            catch (OperationCanceledException) { results.Add("check=cancelled"); }
            catch (Exception ex) { results.Add("check=" + CheckFailure(ex)); }
            finally
            {
                if (report)
                {
                    try
                    {
                        var file = await ApplicationData.Current.TemporaryFolder.CreateFileAsync(
                            "chat-check.txt", CreationCollisionOption.ReplaceExisting);
                        await FileIO.WriteTextAsync(file, string.Join("\r\n", results) + "\r\ncomplete");
                    }
                    catch (Exception) { }
                }
                checking = false;
            }
        }
    }
}
