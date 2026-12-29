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
            syncSuccesses++;
            syncCommands += page.Commands.Count;
            syncDeferred += page.Deferred;
            syncInvalid += page.Invalid;
        }

        private static string CheckFailure(Exception ex) => ex is ServiceException ?
            "service-" + ((ServiceException)ex).Code : ex.GetType().Name;

        private void TestChat_Click(object sender, RoutedEventArgs e) => CheckChat(false);
        // The CLI is intended only for the registered development package. It
        // never initiates a login, sends messages, fetches chat media, or writes
        // contact settings. Only a fixed set of aggregate counters is exported.
        internal async void CheckChat(bool report, bool includeMoments = false)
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
                    if (report && includeMoments)
                    {
                        try
                        {
                            var page = await Task.Run(() => account.MomentsAsync(null, ct), ct);
                            var first = page.Posts.FirstOrDefault();
                            if (first == null) results.Add("moment-detail=empty");
                            else
                            {
                                var post = await Task.Run(() => account.PostAsync(first, ct), ct);
                                results.Add("moment-detail=" + (first.SameContent(post) ? "ok" : "changed"));
                            }
                        }
                        catch (Exception ex) { results.Add("moment-detail=" + CheckFailure(ex)); }
                    }
                    await SaveLocal();
                    results.Add("contact-sync=" + peopleStatus + " commands=" + peopleReceived + " invalid=" + peopleErrors +
                        " contacts=" + box.ContactCount + " empty-pinned-or-folded=" + box.EmptyPinnedOrFolded().Count);
                    results.Add("archive=" + (archive == null ? "off" :
                        HistoryVault.Exists && !archive.SaveFailed ? "ok" : "failed"));
                    ct.ThrowIfCancellationRequested();
                    ChatCheck.Text = "消息同步 " + (previous != syncSuccesses ? "正常" : "待确认") + "  ·  个人资料 " +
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
