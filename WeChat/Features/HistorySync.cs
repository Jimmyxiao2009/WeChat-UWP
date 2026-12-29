using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WeChat.Core;
using WeChat.Protocol;

namespace WeChat
{
    public sealed partial class MainPage
    {
        private HistoryVault archive;
        private int retrySeconds = 6, featureBusy;
        private bool suspended, replaying;
        private int suspendVersion;
        private CancellationTokenSource replay, refreshSource;
        private bool updatingContacts;
        private DateTime refreshContactsAt;
        private int peopleReceived, peopleErrors;
        private string peopleStatus = "pending";

        private void SyncPeople_Click(object sender, RoutedEventArgs args) => SyncPeople(true);
        private async void SyncPeople(bool manual)
        {
            if (updatingContacts || client == null || lifetime.IsCancellationRequested ||
                !manual && DateTime.UtcNow < refreshContactsAt) return;
            if (client.Mail.Cursor.Length == 0 && client.Mail.ContactCursor.Length == 0)
            {
                if (manual) ContactInfo.Text = "先同步一次聊天消息，再刷新资料。";
                return;
            }
            var token = lifetime.Token;
            var account = client;
            featureBusy++;
            updatingContacts = true;
            SyncPeopleButton.IsEnabled = false;
            peopleStatus = "reading";
            peopleReceived = peopleErrors = 0;
            ContactInfo.Text = "正在同步联系人和会话设置…";
            try
            {
                for (int i = 0; i < 32; i++)
                {
                    bool nextPage = i > 0;
                    var page = await Task.Run(() => account.SyncContactsAsync(nextPage, token, manual && !nextPage), token);
                    token.ThrowIfCancellationRequested();
                    peopleReceived += page.Commands.Count;
                    peopleErrors += page.Invalid;
                    TraceLog.Page(page);
                    if (!page.More)
                    {
                        int recovered = 0;
                        if (manual || account.Mail.NeedsContactFlags)
                        {
                            ContactInfo.Text = "正在补齐好友资料和权限…";
                            recovered = await Task.Run(() => account.RecoverContactFlagsAsync(token), token);
                            token.ThrowIfCancellationRequested();
                        }
                        peopleStatus = "ok";
                        ContactInfo.Text = "本机有 " + account.Mail.ContactCount + " 份资料，本次收到 " + peopleReceived + " 条变动" +
                            (recovered == 0 ? "" : "，补齐 " + recovered + " 份状态") +
                            (peopleErrors == 0 ? "" : "，" + peopleErrors + " 条暂时无法解析");
                        break;
                    }
                    ContactInfo.Text = "已取回 " + peopleReceived + " 条资料变动…";
                    if (i == 31) throw new System.IO.InvalidDataException("联系人同步达到单次分页上限");
                }
                await SaveLocal();
            }
            catch (OperationCanceledException) { peopleStatus = "cancelled"; }
            catch (Exception ex)
            {
                peopleStatus = CheckFailure(ex);
                ContactInfo.Text = "联系人同步暂未完成 · " + Error(ex);
            }
            finally
            {
                refreshContactsAt = DateTime.UtcNow.AddMinutes(peopleStatus == "ok" ? 5 : 15);
                updatingContacts = false;
                SyncPeopleButton.IsEnabled = true;
                featureBusy--;
                if (!token.IsCancellationRequested) Render();
            }
        }

        private Task SaveLocal()
        {
            var store = archive;
            UpdateAlerts();
            if (store == null || suspended) return Task.CompletedTask;
            bool prepare = foregroundLease != null;
            return Task.Run(() => store.Save(prepare));
        }

        private static async Task StopBackground()
        {
            ShellAlerts.Clear();
            try { BackgroundSync.Disable(); }
            catch (Exception) { TraceLog.Write("background task removal failed"); }
            await HistoryVault.ClearCheckpoint();
        }

        private async Task ClearDevice()
        {
            archive?.Close();
            try
            {
                try { await StopBackground(); }
                finally { await SessionVault.Clear(); }
            }
            finally { await HistoryVault.Clear(); }
        }

        internal async Task BeforeSuspend()
        {
            suspendVersion++;
            suspended = true;
            refreshSource?.Cancel();
            ClosePostViewer();
            foreach (var slot in previews.ToArray()) ReleasePreview(slot);
            timer.Stop();
            if (voiceMode && !sending) CloseDetail();
            await CancelRecording();
            StopPlayback();
            await SaveStickerIndex();
            for (int i = 0; i < 10 && syncing && suspended; i++) await Task.Delay(30);
            var store = archive;
            if (store != null && foregroundLease != null && !lifetime.IsCancellationRequested)
            {
                await Task.Run(() => store.Save(true));
                if (suspended && BackgroundSync.Enabled && store == archive && foregroundLease != null &&
                    !store.SaveFailed && !lifetime.IsCancellationRequested && !sending && !recording &&
                    !syncing && !settingBusy && !replaying && !updatingContacts && loading.Count == 0 && !fetching)
                {
                    foregroundLease.Dispose();
                    foregroundLease = null;
                }
            }
        }

        internal async void AfterResume()
        {
            var account = client;
            int version = suspendVersion;
            if (account == null || lifetime == null || lifetime.IsCancellationRequested)
            {
                suspended = false;
                return;
            }
            var token = lifetime.Token;
            featureBusy++;
            try
            {
                if (foregroundLease == null)
                {
                    IsHitTestVisible = false;
                    Status.Text = "正在接收后台消息…";
                    UpdateStatus();
                    while (foregroundLease == null && version == suspendVersion)
                    {
                        token.ThrowIfCancellationRequested();
                        foregroundLease = BackgroundStore.TryEnter();
                        if (foregroundLease == null) await Task.Delay(100, token);
                    }
                    if (version != suspendVersion) return;
                    var store = archive;
                    if (await Task.Run(() => BackgroundStore.Merge(account.Mail), token))
                        await Task.Run(() => store.Save(true), token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception)
            {
                Status.Text = "后台消息将在下次同步时补齐。";
                if (foregroundLease == null)
                {
                    try { BackgroundSync.Disable(); }
                    catch (Exception) { TraceLog.Write("background task removal failed"); }
                }
            }
            finally
            {
                featureBusy--;
                IsHitTestVisible = true;
                if (version == suspendVersion) suspended = false;
            }
            if (version != suspendVersion || token.IsCancellationRequested) return;
            SchedulePreviews();
            nextStickerSync = DateTime.MinValue;
            Render();
            MarkVisibleRead();
            UpdateAlerts(force: true);
            updateBackgroundStatus?.Invoke();
            timer.Start();
            Refresh();
        }

        private void UpdateArchiveStatus()
        {
            var box = client.Mail;
            ArchiveInfo.Text = "已载入 " + box.Conversations().Count + " 个会话，" + box.MessageCount + " 条消息。" +
                (archive == null ? "关闭应用后不保存。" :
                "本机加密保留近期记录，最多 12,000 条，容量有限。" + (box.HistoryLimited ? "部分较早消息已超出缓存上限。" : ""));
        }

        private async void CatchUp_Click(object sender, RoutedEventArgs args)
        {
            if (replaying) { replay?.Cancel(); return; }
            if (client == null || lifetime.IsCancellationRequested) return;
            replaying = true;
            replay = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var token = replay.Token;
            var account = client;
            var before = account.Mail.MessageCount;
            CatchUp.Content = "停止补同步";
            try
            {
                var cursor = Proto.Empty;
                int pages = 0, skipped = 0, messages = 0, notices = 0, controls = 0;
                var issues = new List<string>();
                var seen = new HashSet<string>();
                do
                {
                    ReplayStatus.Text = "正在读取第 " + (pages + 1) + " 批漫游消息…";
                    var page = await Task.Run(() => account.CatchUpAsync(cursor, token));
                    TraceLog.Page(page);
                    token.ThrowIfCancellationRequested();
                    pages++;
                    skipped += page.Invalid;
                    messages += page.Messages;
                    notices += page.Notices;
                    controls += page.OtherControls;
                    if (page.Invalid > 0 && issues.Count < 6) issues.Add(page.Issues);
                    cursor = page.Cursor;
                    UpdateArchiveStatus();
                    Render();
                    if (pages % 5 == 0) await SaveLocal();
                    if (!page.More) break;
                    if (!seen.Add(Convert.ToBase64String(cursor)) || pages >= 256)
                        throw new InvalidOperationException("同步位置重复或超过上限");
                } while (true);
                ReplayStatus.Text = "服务器返回 " + pages + " 批，新增 " +
                    (account.Mail.MessageCount - before) + " 条。" +
                    "\n普通消息 " + messages + " 条，通知 " + notices + " 条，其他系统指令 " + controls + " 条。" +
                    (skipped == 0 ? "" : "\n其中 " + skipped + " 条数据无法解析。" + string.Join(", ", issues));
            }
            catch (OperationCanceledException) { ReplayStatus.Text = "已停止，保留已收到的消息。"; }
            catch (Exception ex) { ReplayStatus.Text = Error(ex) + " · 已保留收到的消息"; }
            finally
            {
                await SaveLocal();
                replay.Dispose();
                replay = null;
                replaying = false;
                CatchUp.Content = "补同步漫游消息";
                if (!lifetime.IsCancellationRequested) Render();
            }
        }
    }
}
