using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using WeChat.Core;
using WeChat.Protocol;

namespace WeChat
{
    public sealed partial class MainPage : Page
    {
        private CancellationTokenSource lifetime;
        private AccountClient client;
        private Session current;
        private MomentsPage feed;
        private bool readingFeed;
        private string peer;
        private bool contacts, sending, syncing, fetching, hasMore = true;
        private uint contactSeq, roomSeq;
        private readonly HashSet<string> ids = new HashSet<string>();
        private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        private readonly Dictionary<string, string> drafts = new Dictionary<string, string>();
        private readonly MediaPreview media = new MediaPreview();
        private IReadOnlyList<ChatMessage> shown;
        private const string Helper = "filehelper";

        public MainPage()
        {
            InitializeComponent();
            SystemNavigationManager.GetForCurrentView().BackRequested += (s, e) => { e.Handled = GoBack(); };
            timer.Tick += (s, e) => Refresh();
        }

        private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
        private void View(FrameworkElement panel)
        {
            foreach (var item in new FrameworkElement[] { LoginView, Diagnostics, Inbox, Chat, Timeline })
                item.Visibility = Show(item == panel);
            Back.Visibility = Show(panel == Diagnostics || panel == Chat || panel == Timeline);
            Action.Visibility = Show(panel != Diagnostics && (client != null || lifetime == null));
            Action.Content = client == null ? "网络检测" : "同步";
            Title.Text = panel == Diagnostics ? "网络检测" : panel == Chat ? Display(peer) + Markers(peer) : "微信";
            if (panel == Timeline) { Title.Text = "朋友圈"; Action.Content = "刷新"; }
            Status.Visibility = Show(client != null);
        }

        private bool GoBack()
        {
            if (Diagnostics.Visibility == Visibility.Visible) View(LoginView);
            else if (Timeline.Visibility == Visibility.Visible) View(Inbox);
            else if (peer != null)
            {
                if (sending) return true;
                drafts[peer] = Draft.Text;
                Draft.Text = SendStatus.Text = "";
                Messages.Items.Clear();
                shown = null;
                peer = null;
                View(Inbox);
                Render();
            }
            else if (client == null && lifetime != null) lifetime.Cancel();
            else return false;
            return true;
        }

        private void Back_Click(object sender, RoutedEventArgs args) => GoBack();
        private void Action_Click(object sender, RoutedEventArgs args)
        {
            if (client == null) CheckNetwork();
            else if (Timeline.Visibility == Visibility.Visible) ReadFeed(false);
            else Refresh();
        }
        private void Retry_Click(object sender, RoutedEventArgs args) => CheckNetwork();

        private static string Error(Exception e)
        {
            if (e is ServiceException service) return "微信服务返回 " + service.Code;
            if (e is NotSupportedException && e.Message.Contains("LAN"))
                return "微信要求同一局域网验证，此版本暂不支持。";
            if (e is OperationCanceledException || e is TimeoutException) return "连接已超时";
            if (e is System.IO.InvalidDataException) return "数据校验失败 · " + e.Message;
            return "连接或处理失败 · " + e.GetType().Name + " 0x" + e.HResult.ToString("X8");
        }

        internal async void CheckNetwork()
        {
            if (!Retry.IsEnabled || lifetime != null) return;
            View(Diagnostics);
            Retry.IsEnabled = false;
            LongResult.Text = ShortResult.Text = "正在连接…";
            try
            {
                var results = await Task.WhenAll(ServerConnection.CheckAsync(ServerConnection.LongHost),
                    ServerConnection.CheckAsync(ServerConnection.ShortHost));
                ShortResult.Text = results[1];
                LongResult.Text = results[0] + "\n正在验证服务器…";
                try
                {
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18)))
                        await Task.Run(() => new Mmtls().Connect(ServerConnection.LongHost, timeout.Token));
                    results[0] += " MMTLS verified";
                }
                catch (Exception e) { results[0] += " ERROR " + Error(e); }
                LongResult.Text = results[0];
                var file = await ApplicationData.Current.LocalFolder.CreateFileAsync(
                    "network-check.txt", CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteTextAsync(file, DateTimeOffset.UtcNow.ToString("o") + "\r\n" +
                    string.Join("\r\n", results));
            }
            catch (Exception error) { ShortResult.Text += "\n" + Error(error); }
            finally { Retry.IsEnabled = true; }
        }

        private async Task ShowQr(QrLogin qr, CancellationToken ct)
        {
            using (var stream = new InMemoryRandomAccessStream())
            {
                using (var writer = new DataWriter(stream))
                {
                    writer.WriteBytes(qr.Image);
                    await writer.StoreAsync();
                    writer.DetachStream();
                }
                stream.Seek(0);
                var image = new BitmapImage();
                await image.SetSourceAsync(stream);
                ct.ThrowIfCancellationRequested();
                Code.Source = image;
            }
            Logo.Visibility = BusyRing.Visibility = Visibility.Collapsed;
            QrBox.Visibility = Visibility.Visible;
            Prompt.Text = "请用微信扫一扫";
            Hint.Text = "二维码 4 分钟内有效，请勿转发。";
        }

        protected override void OnNavigatedTo(Windows.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            if ((e.Parameter as string) != "check-network" && SessionVault.Exists) Begin(true);
        }

        private async void Forget_Click(object sender, RoutedEventArgs args)
        {
            try
            {
                await SessionVault.Clear();
                Forget.Visibility = Visibility.Collapsed;
                Hint.Text = "本机登录状态已清除。";
            }
            catch (Exception) { Hint.Text = "清除失败，请重试。"; }
        }

        private void Login_Click(object sender, RoutedEventArgs args) => Begin(false);
        private async void Begin(bool restore)
        {
            if (lifetime != null) { lifetime.Cancel(); return; }
            lifetime = new CancellationTokenSource();
            var ct = lifetime.Token;
            View(LoginView);
            Prompt.Text = restore ? "正在恢复登录" : "正在获取二维码";
            RememberMe.Visibility = Forget.Visibility = Visibility.Collapsed;
            Hint.Text = "正在验证微信服务器…";
            LoginButton.Content = "取消";
            BusyRing.Visibility = Visibility.Visible;
            BusyRing.IsActive = true;
            string result = "已取消登录";
            try
            {
                using (var session = new Session())
                {
                    current = session;
                    if (restore)
                    {
                        client = await Task.Run(() => session.Restore(ct));
                        ct.ThrowIfCancellationRequested();
                    }
                    else
                    {
                        if (SessionVault.Exists) await SessionVault.Clear();
                        using (var login = await Task.Run(() => QrLogin.StartAsync(session, Session.Name, ct)))
                        {
                            await ShowQr(login, ct);
                            while (login.Status == LoginStatus.Pending || login.Status == LoginStatus.Scanned)
                            {
                                await Task.Delay(1800, ct);
                                var status = await Task.Run(() => login.PollAsync(ct));
                                TraceLog.Write("login=" + status);
                                if (status == LoginStatus.Scanned)
                                {
                                    QrBox.Visibility = Visibility.Collapsed;
                                    Prompt.Text = "已扫码";
                                    Hint.Text = "请在手机微信中确认登录。";
                                    BusyRing.Visibility = Visibility.Visible;
                                }
                            }
                            Code.Source = null;
                            QrBox.Visibility = Visibility.Collapsed;
                            if (login.Status != LoginStatus.Approved)
                            {
                                result = login.Status == LoginStatus.Expired ? "二维码已过期，请重新获取。" : "登录未获授权。";
                                return;
                            }
                            Prompt.Text = "正在登录";
                            Hint.Text = "正在建立会话…";
                            client = await Task.Run(() => login.CompleteAsync(ct));
                            ct.ThrowIfCancellationRequested();
                            if (RememberMe.IsChecked == true) await session.Remember();
                        }
                    }
                    View(Inbox);
                    Render();
                    Refresh();
                    timer.Start();
                    result = "本地会话已断开。";
                    try { await Task.Delay(Timeout.Infinite, ct); }
                    catch (OperationCanceledException) { }
                    timer.Stop();
                    while (sending || syncing || fetching || readingFeed) await Task.Delay(50);
                    await SessionVault.Clear();
                    result = "已退出本机并清除登录状态。";
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception e)
            {
                result = restore && client == null ? "自动登录失败，请重新扫码。" + Error(e) : Error(e);
                if (restore && e is ServiceException)
                {
                    try { await SessionVault.Clear(); }
                    catch (Exception) { result += " 请手动清除本机登录状态。"; }
                }
            }
            finally
            {
                timer.Stop();
                lifetime.Dispose();
                lifetime = null;
                client = null;
                current = null;
                peer = null;
                contactSeq = roomSeq = 0;
                hasMore = true;
                contacts = false;
                ids.Clear();
                drafts.Clear();
                shown = null;
                media.Clear();
                feed = null;
                Posts.Items.Clear();
                Category.SelectedIndex = 0;
                Messages.Items.Clear();
                Rows.ItemsSource = null;
                Draft.Text = SendStatus.Text = Status.Text = Filter.Text = "";
                Code.Source = null;
                BusyRing.IsActive = false;
                BusyRing.Visibility = QrBox.Visibility = Visibility.Collapsed;
                Logo.Visibility = Visibility.Visible;
                Prompt.Text = "扫码登录微信";
                Hint.Text = result;
                LoginButton.Content = "重新获取二维码";
                RememberMe.Visibility = Visibility.Visible;
                Forget.Visibility = Show(SessionVault.Exists);
                View(LoginView);
            }
        }

        private void Disconnect_Click(object sender, RoutedEventArgs e) => lifetime?.Cancel();

        private void Moments_Click(object sender, RoutedEventArgs e)
        {
            View(Timeline);
            if (feed == null) ReadFeed(false);
        }

        private void Older_Click(object sender, RoutedEventArgs e) => ReadFeed(true);

        private async void ReadFeed(bool older)
        {
            if (readingFeed || lifetime.IsCancellationRequested) return;
            readingFeed = true;
            Older.IsEnabled = false;
            FeedHint.Text = "正在读取动态…";
            var ct = lifetime.Token;
            try
            {
                var page = await Task.Run(() => client.MomentsAsync(older ? feed : null, ct));
                ct.ThrowIfCancellationRequested();
                TraceLog.Write("feed posts=" + page.Posts.Count + " skipped=" + page.Skipped);
                if (!older) Posts.Items.Clear();
                feed = page;
                foreach (var post in page.Posts)
                {
                    var stack = new StackPanel { Margin = new Thickness(12) };
                    var name = client.Mail.FindContact(post.Author)?.DisplayName;
                    stack.Children.Add(new TextBlock { Text = name ?? (string.IsNullOrEmpty(post.Nickname) ? post.Author : post.Nickname),
                        FontSize = 17, Foreground = new SolidColorBrush(Color.FromArgb(255, 8, 112, 75)) });
                    stack.Children.Add(new TextBlock { Text = post.Body, TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true, FontSize = 16, Margin = new Thickness(0, 8, 0, 8) });
                    var date = DateTimeOffset.FromUnixTimeSeconds(post.Time).ToLocalTime().ToString("MM-dd HH:mm");
                    stack.Children.Add(new TextBlock { Text = date + "    赞 " + post.Likes + "    评论 " + post.Comments, Opacity = 0.7 });
                    Posts.Items.Add(new Border { Background = new SolidColorBrush(Colors.White), Child = stack, Margin = new Thickness(0,4,0,4) });
                }
                FeedHint.Text = page.Oldest == 0 ? "没有更多动态" : "仅预览文字和分享标题";
                if (page.Skipped > 0) FeedHint.Text += " · 跳过 " + page.Skipped + " 条无法解析的动态";
            }
            catch (Exception ex) { FeedHint.Text = Error(ex) + " · 点刷新重试"; }
            finally { readingFeed = false; Older.IsEnabled = feed != null && feed.Oldest > 0 && Posts.Items.Count < 300; }
        }

        private async void Refresh()
        {
            if (syncing || client == null || lifetime.IsCancellationRequested) return;
            var ct = lifetime.Token;
            syncing = true;
            bool succeeded = false;
            try
            {
                if (Status.Text.Length == 0 || !timer.IsEnabled) Status.Text = "正在同步…";
                bool more;
                int pages = 0;
                do
                {
                    var page = await Task.Run(() => client.SyncAsync(token: ct));
                    TraceLog.Page(page);
                    more = page.More;
                    if (page.Commands.Count > 0) Render();
                } while (more && ++pages < 8 && !ct.IsCancellationRequested);
                Status.Text = more ? "正在分批同步" : "上次同步 " + DateTime.Now.ToString("HH:mm:ss");
                if (current.SaveFailed) Status.Text += " · 保存登录状态失败";
                succeeded = true;
            }
            catch (Exception ex)
            {
                timer.Stop();
                Status.Text = Error(ex) + " · 点同步重试";
            }
            finally
            {
                syncing = false;
                if (succeeded && !ct.IsCancellationRequested) timer.Start();
            }
        }

        private string Display(string id) => id == null ? "系统消息" :
            id == Helper ? "文件传输助手" : client.Mail.FindContact(id)?.DisplayName ?? id;
        private string Markers(string id)
        {
            var info = client.Mail.FindContact(id);
            return (info?.Pinned == true ? " · 置顶" : "") + (info?.Muted == true ? " · 免打扰" : "");
        }
        private void Recent_Click(object sender, RoutedEventArgs e) { contacts = false; Render(); }
        private void Category_Changed(object sender, SelectionChangedEventArgs e) { if (client != null) Render(); }
        private void Filter_Changed(object sender, TextChangedEventArgs e) { if (client != null) Render(); }
        private async void People_Click(object sender, RoutedEventArgs e)
        {
            contacts = true;
            Render();
            if (!hasMore || fetching || lifetime.IsCancellationRequested) return;
            fetching = true;
            var ct = lifetime.Token;
            try
            {
                var page = await Task.Run(() => client.ContactPageAsync(contactSeq, roomSeq, ct));
                contactSeq = page.ContactSequence;
                roomSeq = page.RoomSequence;
                hasMore = page.More;
                foreach (var id in page.Ids) ids.Add(id);
                Render();
            }
            catch (Exception ex) { Status.Text = Error(ex); }
            finally { fetching = false; }
        }

        private void Render()
        {
            if (peer != null) { RenderChat(); return; }
            var query = Filter.Text.Trim();
            var rows = new List<ChatRow>();
            if (contacts)
            {
                foreach (var id in client.Mail.Contacts().Select(x => x.Id).Concat(ids).Distinct())
                    rows.Add(new ChatRow(id, Display(id), id, 0));
            }
            else
            {
                foreach (var item in client.Mail.Conversations())
                    rows.Add(new ChatRow(item.Peer, Display(item.Peer) + Markers(item.Peer), item.Latest.Preview, item.Unread));
                if (rows.All(x => x.Id != Helper)) rows.Add(new ChatRow(Helper, Display(Helper), "向自己的其他设备发送文字", 0));
            }
            Recent.Content = contacts ? "会话" : "● 会话";
            People.Content = !contacts ? "通讯录" : hasMore && ids.Count > 0 ? "加载更多" : "● 通讯录";
            var visible = rows.Where(x =>
            {
                var kind = PeerClassifier.Classify(x.Id, client.Mail.FindContact(x.Id));
                int tab = Category.SelectedIndex;
                bool match = tab == 10 || (tab == 0 ? kind == PeerKind.Personal || kind == PeerKind.Group :
                    (int)kind == tab - 1);
                return match && (x.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    x.Id.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
            }).ToList();
            foreach (var row in visible)
            {
                var info = client.Mail.FindContact(row.Id);
                row.Avatar = info?.SmallAvatarUrl ?? info?.LargeAvatarUrl;
            }
            Rows.ItemsSource = visible;
            NoItems.Visibility = Show(visible.Count == 0);
        }

        private async void Row_Click(object sender, ItemClickEventArgs args)
        {
            var id = ((ChatRow)args.ClickedItem).Id;
            peer = id;
            string draft;
            Draft.Text = drafts.TryGetValue(id, out draft) ? draft : "";
            View(Chat);
            RenderChat();
            if (id == Helper || fetching || client.Mail.FindContact(id) != null) return;
            fetching = true;
            var ct = lifetime.Token;
            try
            {
                await Task.Run(() => client.ContactsAsync(new[] { id }, ct));
                if (peer == id) Title.Text = Display(id) + Markers(id);
                else Render();
            }
            catch (Exception e) { if (peer == id) Status.Text = Error(e); }
            finally { fetching = false; }
        }

        private async void Avatar_Changed(FrameworkElement sender, DataContextChangedEventArgs args)
        {
            var image = (Image)sender;
            image.Source = null;
            var row = args.NewValue as ChatRow;
            if (row == null || lifetime == null) return;
            var source = await media.Avatar(row.Avatar, lifetime.Token);
            if (image.DataContext == row) image.Source = source;
        }

        private void RenderChat()
        {
            Title.Text = Display(peer) + Markers(peer);
            var history = client.Mail.History(peer, 0, 100);
            if (shown != null && history.SequenceEqual(shown)) return;
            shown = history;
            if (history.Count > 0) client.Mail.MarkRead(peer, history[0].CreatedAt);
            Messages.Items.Clear();
            foreach (var item in history.Reverse())
            {
                var panel = new StackPanel { MaxWidth = 420, Margin = new Thickness(0, 5, 0, 5) };
                var time = DateTimeOffset.FromUnixTimeSeconds(item.CreatedAt).ToLocalTime().ToString("MM-dd HH:mm");
                panel.Children.Add(new TextBlock { Text = (item.Outgoing ? "我" : Display(item.Sender)) + "   " + time,
                    FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
                var card = new StackPanel();
                if ((item.Type == 3 || item.Type == 43 || item.Type == 47 || item.Type == 49) &&
                    item.InlineData != null && item.InlineData.Length > 0)
                {
                    var picture = new Image { MaxWidth = 190, MaxHeight = 180, Stretch = Stretch.Uniform };
                    card.Children.Add(picture);
                    MediaPreview.Thumbnail(picture, item.InlineData);
                }
                card.Children.Add(new TextBlock { Text = item.Preview, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 16 });
                if (item.Description != null)
                    card.Children.Add(new TextBlock { Text = item.Description, TextWrapping = TextWrapping.Wrap, FontSize = 13,
                        MaxLines = 5, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 6, 0, 0), Opacity = 0.75 });
                panel.Children.Add(new Border {
                    Padding = new Thickness(12, 9, 12, 9), CornerRadius = new CornerRadius(5), Margin = new Thickness(0, 4, 0, 0),
                    Background = new SolidColorBrush(item.Outgoing ? Color.FromArgb(255, 177, 242, 196) : Colors.White),
                    Child = card
                });
                Messages.Items.Add(new ListViewItem { Content = panel, HorizontalContentAlignment =
                    item.Outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left });
            }
            if (Messages.Items.Count > 0) Messages.ScrollIntoView(Messages.Items[Messages.Items.Count - 1]);
        }

        private async void Send_Click(object sender, RoutedEventArgs args)
        {
            if (sending || peer == null || string.IsNullOrWhiteSpace(Draft.Text) || lifetime.IsCancellationRequested) return;
            var ct = lifetime.Token;
            sending = true;
            Draft.IsEnabled = Send.IsEnabled = false;
            SendStatus.Text = "正在发送…";
            try
            {
                var task = Guid.NewGuid().ToByteArray();
                var message = OutgoingMessage.Text(peer, Draft.Text, (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    OutgoingMessage.ComputeClientId(task));
                var receipt = await Task.Run(() => client.SendAsync(message, ct));
                TraceLog.Write("send outer=" + receipt.OuterCode + " item=" + receipt.ItemCode + " matched=" + receipt.Matches + " accepted=" + receipt.Accepted);
                if (!receipt.Accepted) { SendStatus.Text = "未获得成功回执，请核实后再试。"; return; }
                Draft.Text = SendStatus.Text = "";
                drafts.Remove(peer);
                RenderChat();
            }
            catch (Exception ex) { SendStatus.Text = Error(ex) + "，发送结果未知，请先核实。"; }
            finally { sending = false; Draft.IsEnabled = Send.IsEnabled = true; }
        }
    }

    public sealed class ChatRow
    {
        public string Id { get; }
        public string Name { get; }
        public string Initial { get; }
        internal string Avatar { get; set; }
        public string Summary { get; }
        public string Count { get; }
        internal ChatRow(string id, string name, string preview, int unread)
        {
            Id = id;
            Name = name;
            Initial = name.Substring(0, char.IsSurrogatePair(name, 0) ? 2 : 1);
            Summary = (preview ?? "").Replace('\n', ' ').Replace('\r', ' ');
            Count = unread > 0 ? unread.ToString() : "";
        }
    }
}
