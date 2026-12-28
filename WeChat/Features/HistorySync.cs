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
        private CancellationTokenSource replay;

        private Task SaveLocal()
        {
            var store = archive;
            return store == null ? Task.CompletedTask : Task.Run(() => store.Save());
        }

        private async Task ClearDevice()
        {
            archive?.Close();
            try { await SessionVault.Clear(); }
            finally { await HistoryVault.Clear(); }
        }

        internal async Task BeforeSuspend()
        {
            suspended = true;
            timer.Stop();
            if (voiceMode && !sending) CloseDetail();
            await CancelRecording();
            StopPlayback();
            await SaveLocal();
        }

        internal void AfterResume()
        {
            suspended = false;
            if (client == null || lifetime == null || lifetime.IsCancellationRequested) return;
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
                int pages = 0, skipped = 0;
                var seen = new HashSet<string>();
                do
                {
                    ReplayStatus.Text = "正在读取第 " + (pages + 1) + " 批漫游消息…";
                    var page = await Task.Run(() => account.CatchUpAsync(cursor, token));
                    TraceLog.Page(page);
                    token.ThrowIfCancellationRequested();
                    pages++;
                    skipped += page.Invalid;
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
                    (skipped == 0 ? "" : "其中 " + skipped + " 条数据无法解析。");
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
