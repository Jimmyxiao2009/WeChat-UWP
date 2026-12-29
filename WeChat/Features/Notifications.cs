using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WeChat.Core;
using WeChat.Protocol;
using Windows.ApplicationModel.Background;
using Windows.UI.Core;
namespace WeChat
{
    public sealed partial class MainPage
    {
        private System.IO.FileStream foregroundLease;
        private bool focused, changingBackground, pendingInbox;
        private int lastTileCount = -1, lastTileChats = -1;
        private Action updateBackgroundStatus;

        private bool ActiveChat => focused && !suspended && Window.Current.Visible && peer != null &&
            client != null && !Modal && Chat.Visibility == Visibility.Visible && !inHistory;

        private void TrackWindow()
        {
            focused = Window.Current.Visible;
            Window.Current.Activated += (s, e) =>
            {
                focused = e.WindowActivationState != CoreWindowActivationState.Deactivated;
                if (focused) MarkVisibleRead();
            };
            Window.Current.VisibilityChanged += (s, e) => { if (e.Visible) MarkVisibleRead(); };
        }

        private void MarkVisibleRead()
        {
            if (!ActiveChat || !AtBottom() || shown == null || shown.Count == 0) return;
            var mail = client.Mail;
            long revision = mail.Revision;
            mail.MarkRead(peer, shown[0].CreatedAt);
            if (revision != mail.Revision)
            {
                UpdateAlerts();
                SaveReadPosition();
            }
        }

        private async void SaveReadPosition()
        {
            await SaveLocal();
        }

        private void UpdateAlerts(IEnumerable<ChatMessage> arrivals = null, bool force = false)
        {
            if (client == null || lifetime == null || lifetime.IsCancellationRequested || suspended) return;
            var summary = client.Mail.Alerts(arrivals, ActiveChat ? peer : null);
            bool changed = force || lastTileCount != summary.Messages || lastTileChats != summary.Chats;
            if (!changed && summary.Arrivals == 0) return;
            if (ShellAlerts.Publish(summary, changed, changed && summary.Messages < lastTileCount))
            {
                lastTileCount = summary.Messages;
                lastTileChats = summary.Chats;
            }
        }

        internal void OpenInbox()
        {
            if (client == null || LoginView.Visibility == Visibility.Visible)
            {
                pendingInbox = true;
                return;
            }
            if (sending || settingBusy || voiceMode || picking) return;
            pendingInbox = false;
            ClosePostViewer();
            if (Modal) CloseDetail();
            if (Timeline.Visibility == Visibility.Visible) GoBack();
            if (peer != null) ClearThread();
            View(Inbox);
            Sections.SelectedIndex = 0;
            Filter.Text = "";
            SearchPanel.Visibility = Visibility.Collapsed;
            Category.SelectedIndex = 10;
            Render();
        }

        private static ToggleSwitch AlertOption(StackPanel parent, string label, bool enabled)
        {
            var row = new Grid { Background = Brush(255, 255, 255), Padding = new Thickness(14, 6, 12, 6),
                Margin = new Thickness(0, 1, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var title = LabelText(label, 16);
            title.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(title);
            var toggle = new ToggleSwitch { IsOn = enabled, MinWidth = 0, OnContent = "", OffContent = "",
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(toggle, label);
            Grid.SetColumn(toggle, 1);
            row.Children.Add(toggle);
            parent.Children.Add(row);
            return toggle;
        }

        private static TextBlock Explanation(StackPanel content, string text)
        {
            var caption = LabelText(text, 13, true);
            caption.Margin = new Thickness(14, 8, 14, 14);
            content.Children.Add(caption);
            return caption;
        }

        private void Notifications_Click(object sender, RoutedEventArgs args)
        {
            if (client == null || lifetime.IsCancellationRequested) return;
            var panel = new StackPanel { Margin = new Thickness(0, 12, 0, 16) };
            ShowDetail("通知与后台同步", new ScrollViewer { Content = panel });
            var notifications = AlertOption(panel, "新消息通知", ShellAlerts.Toasts);
            var tiles = AlertOption(panel, "动态磁贴与角标", ShellAlerts.Tiles);
            var hint = Explanation(panel, "");
            var background = AlertOption(panel, "后台同步", BackgroundSync.Enabled);
            var status = Explanation(panel, "");
            status.Foreground = Brush(12, 112, 77);
            Explanation(panel, "后台任务需要在本机保存登录状态。系统通常每 15 分钟或在恢复联网时安排同步，省电模式下可能延后。");
            Explanation(panel, "将应用固定到开始屏幕后，磁贴会显示未读数。系统通知和磁贴都不显示姓名或消息正文。");
            bool updating = false;
            Action update = () =>
            {
                updating = true;
                try
                {
                    hint.Text = (notifications.IsOn && !ShellAlerts.ToastAvailable ? "系统通知已关闭。\n" : "") +
                        "免打扰、黑名单和折叠会话不提醒，也不计入磁贴。";
                    background.IsOn = BackgroundSync.Enabled;
                    background.IsEnabled = !changingBackground && (archive != null || background.IsOn);
                    bool allowed = BackgroundSync.Allowed(BackgroundExecutionManager.GetAccessStatus());
                    status.Text = archive == null ? "本次未保存登录，无法在后台同步。" :
                        !background.IsOn ? "后台同步已关闭。" :
                        !allowed ? "系统未允许后台运行，请检查系统设置。" :
                        !BackgroundSync.Registered ? "任务注册失效，请重新开启。" :
                        BackgroundSync.LastResult ?? (BackgroundStore.Exists ? "已开启，等待系统调度。" : "正在等待首次同步。");
                }
                catch (Exception) { status.Text = "暂时无法读取系统后台权限。"; }
                finally { updating = false; }
            };
            updateBackgroundStatus = update;
            detailCleanup = () => updateBackgroundStatus = null;
            notifications.Toggled += (s, e) =>
            {
                ShellAlerts.Toasts = notifications.IsOn;
                UpdateAlerts(force: true);
                update();
            };
            tiles.Toggled += (s, e) =>
            {
                ShellAlerts.Tiles = tiles.IsOn;
                UpdateAlerts(force: true);
            };
            background.Toggled += async (s, e) =>
            {
                if (updating || changingBackground) return;
                changingBackground = true;
                featureBusy++;
                background.IsEnabled = false;
                string error = null;
                try
                {
                    if (background.IsOn)
                    {
                        if (archive == null || !SessionVault.Exists) throw new InvalidOperationException();
                        status.Text = "正在请求系统后台权限…";
                        var access = await BackgroundExecutionManager.RequestAccessAsync();
                        if (!BackgroundSync.Allowed(access)) throw new UnauthorizedAccessException();
                        lifetime.Token.ThrowIfCancellationRequested();
                        BackgroundSync.Register();
                        await SaveLocal();
                    }
                    else
                    {
                        BackgroundSync.Disable();
                        await HistoryVault.ClearCheckpoint();
                    }
                }
                catch (UnauthorizedAccessException) { error = "系统未允许后台运行，请检查系统设置。"; }
                catch (Exception) { error = "后台设置未完成，请重试。"; }
                finally
                {
                    changingBackground = false;
                    featureBusy--;
                    update();
                    if (error != null) status.Text = error;
                }
            };
            update();
        }
    }
}
