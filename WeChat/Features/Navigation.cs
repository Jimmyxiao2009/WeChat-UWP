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
using Windows.UI.Xaml.Input;
namespace WeChat
{
    public sealed partial class MainPage
    {
        private CancellationTokenSource detailSource;
        private ChatMessage detailMessage;
        private Action detailAction, detailBack, detailCleanup;
        private bool Modal => Detail.Visibility == Visibility.Visible;
        private bool pinsClosed, foldedOpen;
        private const int PageSize = 100;
        private int skipMessages;
        private ulong? highlight, anchor;
        private bool inHistory => skipMessages != 0 || highlight.HasValue;
        private IDictionary<string, object> Preferences => ApplicationData.Current.LocalSettings.Values;

        private void InitFeatures()
        {
            var version = Windows.ApplicationModel.Package.Current.Id.Version;
            string product = "WeChat for UWP   " + version.Major + "." + version.Minor + "." + version.Build + "." + version.Revision;
            AboutVersion.Text = product;
            LoginVersion.Text = product + "\n非官方测试版，仅限本人设备使用。退出本机将清除保存的记录。";
            object flag;
            pinsClosed = Preferences.TryGetValue("pinsClosed", out flag) && true.Equals(flag);
            EnterSends.IsChecked = Preferences.TryGetValue("sendEnter", out flag) && true.Equals(flag);
        }

        private void ResetFeatures()
        {
            ClosePostViewer();
            CloseDetail();
            ClearComposition();
            StopPlayback();
            recentPreviews.Clear();
            ResetStickers();
            foldedOpen = false;
            skipMessages = 0;
            highlight = anchor = null;
            ArchiveInfo.Text = ReplayStatus.Text = "";
        }

        private void EnterSends_Click(object sender, RoutedEventArgs e) =>
            Preferences["sendEnter"] = EnterSends.IsChecked == true;

        private CancellationToken ShowDetail(string title, UIElement content, Action back = null,
            string actionLabel = null, Action action = null, ChatMessage message = null)
        {
            CloseDetail();
            detailMessage = message;
            detailSource = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            detailBack = back;
            detailAction = action;
            DetailTitle.Text = title;
            DetailAction.Content = actionLabel;
            DetailAction.Visibility = Show(action != null);
            DetailBody.Children.Add(content);
            Detail.Visibility = Visibility.Visible;
            // Keep the underlying page in place but remove its keyboard/touch targets.
            HeaderBar.IsHitTestVisible = Inbox.IsHitTestVisible = Timeline.IsHitTestVisible = Chat.IsHitTestVisible = false;
            Draft.IsEnabled = Send.IsEnabled = MoreTools.IsEnabled = Emoticons.IsEnabled = Microphone.IsEnabled = false;
            return detailSource.Token;
        }

        private void CloseDetail(bool goBack = false)
        {
            detailMessage = null;
            var navigation = detailBack;
            var cleanup = detailCleanup;
            detailAction = detailBack = detailCleanup = null;
            detailSource?.Cancel();
            detailSource?.Dispose();
            detailSource = null;
            cleanup?.Invoke();
            DetailBody.Children.Clear();
            Detail.Visibility = Visibility.Collapsed;
            DetailTitle.Text = "";
            HeaderBar.IsHitTestVisible = Inbox.IsHitTestVisible = Timeline.IsHitTestVisible = Chat.IsHitTestVisible = true;
            Draft.IsEnabled = Send.IsEnabled = MoreTools.IsEnabled = Emoticons.IsEnabled = Microphone.IsEnabled = !sending;
            if (goBack)
            {
                navigation?.Invoke();
                MarkVisibleRead();
            }
        }

        private void CheckOpenMessage()
        {
            var box = client.Mail;
            if (playingMessage != null && !box.Available(playingMessage)) StopPlayback();
            if (detailMessage != null && !box.Available(detailMessage))
            {
                CloseDetail();
                SendStatus.Text = "原消息已撤回或更新。";
            }
            if (replyTo != null && !box.Available(replyTo))
            {
                replyTo = null;
                ShowComposition();
                SendStatus.Text = "原消息已撤回或更新，引用已取消。";
            }
            recentPreviews.RemoveAll(p => !box.Available(p.Item));
        }

        private void DetailAction_Click(object sender, RoutedEventArgs e) { if (!sending && !settingBusy) detailAction?.Invoke(); }

        private static TextBlock LabelText(string text, double size = 14, bool muted = false)
        {
            return new TextBlock { Text = text ?? "", FontSize = size, TextWrapping = TextWrapping.Wrap,
                Foreground = muted ? Brush(86, 108, 99) : Brush(23, 38, 31), Margin = new Thickness(0, 3, 0, 3) };
        }

        private Button CommandButton(string text, Action execute, bool primary = false)
        {
            var button = new Button { Content = text, MinHeight = 44, Margin = new Thickness(0, 4, 0, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch };
            if (primary) button.Style = (Style)Resources["Primary"];
            else { button.Background = Brush(255, 255, 255); button.Foreground = Brush(16, 101, 71); }
            button.Click += (s, args) => execute();
            return button;
        }

        private static void MenuItem(MenuFlyout menu, string text, Action action)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (s, e) => action();
            menu.Items.Add(item);
        }

        private static async Task<bool> Confirm(string title, string message, string affirmative = "确定")
        {
            var dialog = new ContentDialog { Title = title, Content = LabelText(message, 16),
                PrimaryButtonText = affirmative, SecondaryButtonText = "取消" };
            try { return await dialog.ShowAsync() == ContentDialogResult.Primary; }
            catch (Exception) { return false; }
        }

        private void SaveDraft()
        {
            if (peer == null) return;
            if (string.IsNullOrWhiteSpace(Draft.Text)) drafts.Remove(peer);
            else drafts[peer] = Draft.Text;
        }

        private void ClearThread()
        {
            SaveDraft();
            ClearComposition();
            StopPlayback();
            Draft.Text = SendStatus.Text = "";
            foreach (var slot in previews.ToArray()) ReleasePreview(slot);
            previews.Clear();
            Messages.Items.Clear();
            refreshLabels.Clear();
            Jump.Visibility = Earlier.Visibility = Later.Visibility = Visibility.Collapsed;
            shown = null;
            peer = null;
            skipMessages = 0;
            highlight = anchor = null;
        }

        private void OpenThread(string id, ulong? idToShow = null)
        {
            if (sending || lifetime == null || lifetime.IsCancellationRequested) return;
            if (Modal) CloseDetail();
            if (peer != id)
            {
                ClearThread();
                peer = id;
                string draft;
                Draft.Text = drafts.TryGetValue(id, out draft) ? draft : "";
                Draft.SelectionStart = Draft.Text.Length;
            }
            View(Chat);
            int index = idToShow.HasValue ? client.Mail.Position(peer, idToShow.Value) : -1;
            if (index < 0 && idToShow.HasValue) SendStatus.Text = "未找到这条原消息。";
            SetHistoryPage(Math.Max(0, index - PageSize / 2), index < 0 ? null : idToShow);
            LoadProfile(id);
        }

        private void SetHistoryPage(int skip, ulong? target = null, bool alignTop = false)
        {
            skipMessages = Math.Max(0, skip);
            highlight = target;
            anchor = null;
            shown = null;
            refreshLabels.Clear();
            foreach (var slot in previews.ToArray()) ReleasePreview(slot);
            previews.Clear();
            Messages.Items.Clear();
            Jump.Visibility = Visibility.Collapsed;
            RenderChat();
            if (shown.Count == 0) return;
            int index = target.HasValue ? client.Mail.Position(peer, target.Value) - skipMessages : -1;
            if (index >= 0 && index < shown.Count)
                ScrollToItem((ListViewItem)Messages.Items[shown.Count - index - 1], true);
            else if (alignTop) ScrollToItem((ListViewItem)Messages.Items[0], false);
            else if (skipMessages > 0) ScrollToItem((ListViewItem)Messages.Items[shown.Count - 1], false);
        }

        private async void ScrollToItem(ListViewItem target, bool center)
        {
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () =>
            {
                if (peer == null || !Messages.Items.Contains(target)) return;
                Messages.UpdateLayout();
                Messages_Loaded(null, null);
                if (messageScroll == null) return;
                double y = target.TransformToVisual(messageScroll).TransformPoint(new Windows.Foundation.Point()).Y;
                double gap = Math.Max(0, messageScroll.ViewportHeight - target.ActualHeight);
                double position = messageScroll.VerticalOffset + y - (center ? gap / 2 : target == Messages.Items[0] ? 0 : gap);
                messageScroll.ChangeView(null, Math.Min(messageScroll.ScrollableHeight, Math.Max(0, position)), null, true);
            });
        }

        private void Earlier_Click(object sender, RoutedEventArgs e) => SetHistoryPage(skipMessages + PageSize);
        private void Later_Click(object sender, RoutedEventArgs e) => SetHistoryPage(skipMessages - PageSize, null, true);

        private void Title_Tapped(object sender, TappedRoutedEventArgs args)
        {
            if (peer != null && !Modal && !sending) ShowProfile(peer);
        }
        private void Self_Click(object sender, RoutedEventArgs e) => ShowProfile(client.Mail.Account);
        private void Self_Tapped(object sender, TappedRoutedEventArgs e) => ShowProfile(client.Mail.Account);

        private void PinGroup_Click(object sender, RoutedEventArgs e)
        {
            pinsClosed = !pinsClosed;
            Preferences["pinsClosed"] = pinsClosed;
            Render();
        }

        private void FoldGroup_Click(object sender, RoutedEventArgs e)
        {
            foldedOpen = !foldedOpen;
            Render();
        }

        private void ArrangeThreads(List<ChatRow> visible, bool filtering)
        {
            var folded = visible.Where(r => r.Folded).ToArray();
            var pinned = visible.Where(r => !r.Folded && r.Pinned == Visibility.Visible).ToArray();
            PinGroup.Visibility = Show(!filtering && pinned.Length > 0);
            FoldGroup.Visibility = Show(!filtering && folded.Length > 0);
            if (filtering) return;
            PinGroup.Content = (pinsClosed ? "＋  展开置顶" : "−  收起置顶") + CountSummary(pinned);
            FoldGroup.Content = (foldedOpen ? "−  收起已折叠聊天" : "＋  已折叠聊天") + CountSummary(folded);
            visible.RemoveAll(r => r.Folded || (pinsClosed && r.Pinned == Visibility.Visible));
            if (foldedOpen) visible.InsertRange(0, folded);
        }

        private static string CountSummary(ChatRow[] rows)
        {
            int unread = rows.Sum(r => r.Unread);
            return " (" + rows.Length + ")" + (unread == 0 ? "" : "   ·   " + unread + " 条未读");
        }

        private void Rows_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            if (e.PointerDeviceType == Windows.Devices.Input.PointerDeviceType.Touch) return;
            e.Handled = RowMenu(e.OriginalSource as FrameworkElement);
        }

        private void Rows_Holding(object sender, HoldingRoutedEventArgs e)
        {
            if (e.HoldingState == Windows.UI.Input.HoldingState.Started)
                e.Handled = RowMenu(e.OriginalSource as FrameworkElement);
        }

        private bool RowMenu(FrameworkElement element)
        {
            var row = element?.DataContext as ChatRow;
            if (row == null || client == null || Modal) return false;
            var menu = new MenuFlyout();
            MenuItem(menu, "聊天信息", () => ShowProfile(row.Id));
            MenuItem(menu, "查找聊天记录", () => SearchMessages(row.Id));
            if (row.Id != client.Mail.Account) MenuItem(menu, "同步已读状态", () => ReadOptions(row.Id));
            MenuItem(menu, row.Unread > 0 ? "本机标为已读" : "本机标为未读", async () =>
            {
                if (row.Unread == 0) client.Mail.MarkUnread(row.Id);
                else client.Mail.MarkRead(row.Id, client.Mail.History(row.Id, 0, 1).FirstOrDefault()?.CreatedAt ?? 0);
                Render();
                await SaveLocal();
            });
            menu.ShowAt(element);
            return true;
        }
    }
}
