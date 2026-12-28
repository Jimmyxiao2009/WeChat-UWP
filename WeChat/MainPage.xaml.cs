using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
        private readonly Dictionary<string, DateTime> nextLookup = new Dictionary<string, DateTime>();
        private readonly HashSet<string> loading = new HashSet<string>();
        private readonly ObservableCollection<ChatRow> conversationRows = new ObservableCollection<ChatRow>();
        private readonly Dictionary<ChatMessage, Action> refreshLabels = new Dictionary<ChatMessage, Action>();
        private ScrollViewer messageScroll;
        private IReadOnlyList<ChatMessage> shown;
        private const string Helper = "filehelper";

        public MainPage()
        {
            InitializeComponent();
            InitFeatures();
            SystemNavigationManager.GetForCurrentView().BackRequested += (s, e) => { e.Handled = GoBack(); };
            timer.Tick += (s, e) => Refresh();
        }

        private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
        private void View(FrameworkElement panel)
        {
            foreach (var item in new FrameworkElement[] { LoginView, Diagnostics, Inbox, Chat, Timeline })
                item.Visibility = Show(item == panel);
            Back.Visibility = Show(panel == Diagnostics || panel == Chat || panel == Timeline);
            HeaderBar.Visibility = Show(panel != Inbox);
            Action.Visibility = Show(panel != Diagnostics && (client != null || lifetime == null));
            Action.Content = client == null ? "网络检测" : "同步";
            PinIcon.Visibility = MuteIcon.Visibility = Visibility.Collapsed;
            Title.Text = panel == Diagnostics ? "网络检测" : panel == Chat ? ChatTitle() : "微信";
            if (panel == Chat) Action.Content = "详情";
            if (panel == Timeline) { Title.Text = "朋友圈"; Action.Content = "刷新"; }
            UpdateStatus();
        }

        private void UpdateStatus()
        {
            Status.Visibility = Show(client != null && Status.Text.Length > 0 &&
                (!Status.Text.StartsWith("上次同步 ", StringComparison.Ordinal) || current?.SaveFailed == true || archive?.SaveFailed == true));
            if (client != null && Sections.SelectedIndex >= 2) SectionInfo.Text = Status.Text;
        }

        private bool GoBack()
        {
            if (Modal) { if (!sending && !settingBusy) CloseDetail(true); return true; }
            if (Diagnostics.Visibility == Visibility.Visible) View(LoginView);
            else if (Timeline.Visibility == Visibility.Visible) View(Inbox);
            else if (peer != null)
            {
                if (sending) return true;
                ClearThread();
                View(Inbox);
                Render();
            }
            else if (client != null && SearchPanel.Visibility == Visibility.Visible) Search_Click(null, null);
            else if (client != null && Sections.SelectedIndex > 0) Sections.SelectedIndex = 0;
            else if (client == null && lifetime != null) lifetime.Cancel();
            else return false;
            return true;
        }

        private void Back_Click(object sender, RoutedEventArgs args) => GoBack();
        private void Action_Click(object sender, RoutedEventArgs args)
        {
            if (client == null) CheckNetwork();
            else if (Timeline.Visibility == Visibility.Visible) ReadFeed(false);
            else
            {
                if (peer != null) { if (!sending) ShowProfile(peer); return; }
                Refresh();
            }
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
            else Forget.Visibility = Show(HistoryVault.Exists || SessionVault.Exists);
        }

        private async void Forget_Click(object sender, RoutedEventArgs args)
        {
            try
            {
                await ClearDevice();
                Forget.Visibility = Visibility.Collapsed;
                Hint.Text = "本机登录状态和聊天记录已清除。";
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
                            if (RememberMe.IsChecked == true)
                            {
                                var cached = await Task.Run(() => HistoryVault.Load(session.Account));
                                if (cached != null) client = new AccountClient(session, cached);
                                else if (HistoryVault.Exists) await HistoryVault.Clear();
                                await session.Remember();
                            }
                            else await HistoryVault.Clear();
                        }
                    }
                    if (SessionVault.Exists && !session.SaveFailed) archive = new HistoryVault(client.Mail);
                    View(Inbox);
                    Render();
                    Refresh();
                    timer.Start();
                    result = "本地会话已断开。";
                    try { await Task.Delay(Timeout.Infinite, ct); }
                    catch (OperationCanceledException) { }
                    timer.Stop();
                    while (sending || syncing || fetching || readingFeed || replaying || loading.Count != 0 || featureBusy > 0) await Task.Delay(50);
                    await ClearDevice();
                    result = "已退出本机并清除登录状态和聊天记录。";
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
                archive?.Close();
                archive = null;
                ResetFeatures();
                syncSuccesses = syncCommands = syncDeferred = syncInvalid = 0;
                ChatCheck.Text = "";
                lifetime.Dispose();
                lifetime = null;
                client = null;
                current = null;
                peer = null;
                contactSeq = roomSeq = 0;
                hasMore = true;
                contacts = false;
                Sections.SelectedIndex = 0;
                SearchPanel.Visibility = Visibility.Collapsed;
                SelfName.Text = VaultStatus.Text = SectionInfo.Text = "";
                SelfAvatar.Source = null;
                SelfAvatar.Tag = null;
                AddressBook.ItemsSource = null;
                conversationRows.Clear();
                ids.Clear();
                nextLookup.Clear();
                refreshLabels.Clear();
                Jump.Visibility = Visibility.Collapsed;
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
                Forget.Visibility = Show(SessionVault.Exists || HistoryVault.Exists);
                View(LoginView);
            }
        }

        private void Disconnect_Click(object sender, RoutedEventArgs e) { archive?.Close(); lifetime?.Cancel(); }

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
                    CountPage(page);
                    more = page.More;
                    if (page.Commands.Count > 0) Render();
                } while (more && ++pages < 8 && !ct.IsCancellationRequested);
                Status.Text = more ? "正在分批同步" : "上次同步 " + DateTime.Now.ToString("HH:mm:ss");
                await SaveLocal();
                if (archive?.SaveFailed == true) Status.Text += " · 记录保存失败";
                if (current?.SaveFailed == true) Status.Text += " · 保存登录状态失败";
                succeeded = true;
                if (!more && !ct.IsCancellationRequested && loading.Count == 0)
                {
                    if (peer != null) LoadProfile(peer);
                    else if (Sections.SelectedIndex == 0 && Inbox.Visibility == Visibility.Visible)
                    {
                        // Warm at most one recent room per sync. Opening a chat takes priority.
                        var room = Rows.Items.OfType<ChatRow>().Take(12).FirstOrDefault(r =>
                            r.Id.EndsWith("@chatroom", StringComparison.Ordinal) &&
                            client.Mail.FindRoom(r.Id) == null && Due(r.Id));
                        if (room != null) LoadProfile(room.Id);
                    }
                }
            }
            catch (Exception ex)
            {
                if (ex is ServiceException) timer.Stop();
                else
                {
                    retrySeconds = Math.Min(120, retrySeconds * 2);
                    timer.Interval = TimeSpan.FromSeconds(retrySeconds);
                    if (!ct.IsCancellationRequested) timer.Start();
                }
                Status.Text = Error(ex) + (timer.IsEnabled ? " · " + retrySeconds + " 秒后重试" : " · 点同步重试");
            }
            finally
            {
                syncing = false;
                UpdateStatus();
                if (succeeded && !ct.IsCancellationRequested)
                {
                    retrySeconds = 6;
                    timer.Interval = TimeSpan.FromSeconds(retrySeconds);
                    if (!suspended) timer.Start();
                }
            }
        }

        private string Display(string id) => client.Mail.PeerName(id);
        private string ChatTitle()
        {
            var room = client.Mail.FindRoom(peer);
            var count = room?.FullIds?.Count ?? room?.Members.Count ?? 0;
            var info = client.Mail.FindContact(peer);
            PinIcon.Visibility = Show(info?.Pinned == true);
            MuteIcon.Visibility = Show(info?.Muted == true);
            return Display(peer) + (count > 0 ? " (" + count + ")" : "");
        }
        private void Search_Click(object sender, RoutedEventArgs e)
        {
            bool open = SearchPanel.Visibility != Visibility.Visible;
            SearchPanel.Visibility = Show(open);
            if (open) Filter.Focus(FocusState.Programmatic);
            else { Filter.Text = ""; Category.SelectedIndex = 0; }
        }

        private void Section_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (client == null || Sections == null || Sections.SelectedIndex < 0) return;
            contacts = Sections.SelectedIndex == 1;
            if (Sections.SelectedIndex > 1 && SearchPanel.Visibility == Visibility.Visible)
                Search_Click(null, null);
            if (contacts && ids.Count == 0) People_Click(null, null);
            else Render();
        }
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
            catch (Exception ex) { Status.Text = Error(ex); UpdateStatus(); }
            finally { fetching = false; }
        }

        private void Render()
        {
            if (peer != null) { RenderChat(); return; }
            SearchToggle.Visibility = Show(Sections.SelectedIndex < 2);
            People.Visibility = Show(contacts && hasMore);
            if (Sections.SelectedIndex >= 2)
            {
                UpdateStatus();
                if (Sections.SelectedIndex == 3)
                {
                    var self = client.Mail.FindContact(client.Mail.Account);
                    SelfName.Text = string.IsNullOrWhiteSpace(self?.Nickname) ? "我的微信" : self.Nickname;
                    VaultStatus.Text = archive == null ? "仅本次登录" : archive.SaveFailed ? "聊天记录保存失败" : "已在本机加密保存";
                    UpdateArchiveStatus();
                    var url = self?.SmallAvatarUrl ?? self?.LargeAvatarUrl;
                    if ((string)SelfAvatar.Tag != url) SetAvatar(SelfAvatar, url);
                }
                return;
            }
            var query = Filter.Text.Trim();
            var rows = new List<ChatRow>();
            if (contacts)
            {
                foreach (var id in client.Mail.Contacts().Select(x => x.Id).Concat(ids).Distinct())
                    rows.Add(new ChatRow(id, Display(id), ChatMessage.Group(id) ? "群聊" : id, 0));
            }
            else
            {
                foreach (var item in client.Mail.Conversations())
                {
                    string draft;
                    string preview = drafts.TryGetValue(item.Peer, out draft) && !string.IsNullOrWhiteSpace(draft)
                        ? "[草稿] " + draft : client.Mail.Summary(item.Latest);
                    var room = client.Mail.FindRoom(item.Peer);
                    rows.Add(new ChatRow(item.Peer, Display(item.Peer), preview, item.Unread,
                        item.Latest.CreatedAt, client.Mail.FindContact(item.Peer), room?.Members.Count ?? 0, item.MarkedUnread));
                }
                if (rows.All(x => x.Id != Helper)) rows.Add(new ChatRow(Helper, Display(Helper), "在自己的设备间传送文件和消息", 0));
            }
            var visible = rows.Where(x =>
            {
                var kind = PeerClassifier.Classify(x.Id, client.Mail.FindContact(x.Id));
                int tab = Category.SelectedIndex;
                bool match = tab == 10 || (tab == 0 ? kind == PeerKind.Personal || kind == PeerKind.Group :
                    (int)kind == tab - 1);
                return match && (x.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    x.Id.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (client.Mail.FindContact(x.Id)?.Alias?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
                    (client.Mail.FindContact(x.Id)?.Nickname?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0);
            }).ToList();
            foreach (var row in visible)
            {
                var info = client.Mail.FindContact(row.Id);
                row.Avatar = info?.SmallAvatarUrl ?? info?.LargeAvatarUrl;
            }
            if (contacts) AddressBook.ItemsSource = visible;
            else
            {
                ArrangeThreads(visible, query.Length != 0);
                // Late profiles shouldn't bring a scrolled list back to the top.
                if (Rows.ItemsSource == null) Rows.ItemsSource = conversationRows;
                if (visible.Count != conversationRows.Count)
                {
                    conversationRows.Clear();
                    foreach (var row in visible) conversationRows.Add(row);
                }
                else for (int i = 0; i < visible.Count; i++)
                    if (!conversationRows[i].Matches(visible[i])) conversationRows[i] = visible[i];
            }
            (contacts ? NoPeople : NoItems).Visibility = Show(visible.Count == 0 && (contacts || PinGroup.Visibility != Visibility.Visible && FoldGroup.Visibility != Visibility.Visible));
            SectionInfo.Text = ((ComboBoxItem)Category.SelectedItem)?.Content + " · " + visible.Count +
                (contacts ? " 位" : " 个会话");
        }

        private void Row_Click(object sender, ItemClickEventArgs args)
        {
            var id = ((ChatRow)args.ClickedItem).Id;
            if (sender == AddressBook) ShowProfile(id);
            else OpenThread(id);
        }

        private bool Due(string id) => !nextLookup.ContainsKey(id) || nextLookup[id] <= DateTime.UtcNow;

        private async void LoadProfile(string id, bool force = false)
        {
            if (id == Helper || lifetime.IsCancellationRequested || (!force && !Due(id))) return;
            var room = id.EndsWith("@chatroom", StringComparison.Ordinal);
            var info = client.Mail.FindContact(id);
            bool needContact = info == null || (string.IsNullOrWhiteSpace(info.Nickname) &&
                string.IsNullOrWhiteSpace(info.Remark)) || info.DisplayName == id;
            if ((!room && !needContact && !force) || !loading.Add(id)) return;
            var ct = lifetime.Token;
            bool failed = false;
            try
            {
                // A group contact describes the group, never its speakers. Even a
                // fully populated contact still needs its own member snapshot.
                if (room)
                {
                    try
                    {
                        var roster = await Task.Run(() => client.RoomAsync(id, token: ct));
                        TraceLog.Write("room members=" + roster.Members.Count);
                        if (!ct.IsCancellationRequested && peer == id) RenderChat();
                    }
                    catch (Exception ex)
                    {
                        failed = true;
                        TraceLog.Write("room lookup=" + ex.GetType().Name);
                        if (!ct.IsCancellationRequested && peer == id)
                            Status.Text = "群昵称加载失败 · 点同步重试";
                    }
                }
                if ((needContact || force) && !ct.IsCancellationRequested)
                    await Task.Run(() => client.ContactsAsync(new[] { id }, ct));
            }
            catch (Exception ex)
            {
                failed = true;
                if (!ct.IsCancellationRequested && peer == id) Status.Text = "资料加载失败 · " + Error(ex);
            }
            finally
            {
                loading.Remove(id);
                if (!ct.IsCancellationRequested)
                {
                    nextLookup[id] = DateTime.UtcNow.AddSeconds(failed ? 45 : 300);
                    UpdateStatus();
                    if (peer == id || peer == null) Render();
                }
            }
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

        private static T ChildOf<T>(DependencyObject root) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                var found = child as T ?? ChildOf<T>(child);
                if (found != null) return found;
            }
            return null;
        }

        private void Messages_Loaded(object sender, RoutedEventArgs args)
        {
            var scroll = ChildOf<ScrollViewer>(Messages);
            if (scroll == null || scroll == messageScroll) return;
            messageScroll = scroll;
            scroll.ViewChanged += (s, e) =>
            {
                if (!inHistory && AtBottom()) Jump.Visibility = Visibility.Collapsed;
            };
        }

        private bool AtBottom() => messageScroll == null ||
            messageScroll.ScrollableHeight - messageScroll.VerticalOffset < 48;

        private void Jump_Click(object sender, RoutedEventArgs args)
        {
            if (inHistory) SetHistoryPage(0);
            ToBottom();
        }
        private void ToBottom()
        {
            Jump.Visibility = Visibility.Collapsed;
            if (Messages.Items.Count == 0) return;
            var last = Messages.Items[Messages.Items.Count - 1];
            Messages.ScrollIntoView(last);
            FollowLast(last);
        }

        private async void FollowLast(object last)
        {
            await Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
            {
                if (inHistory || peer == null || Messages.Items.LastOrDefault() != last) return;
                Messages.UpdateLayout();
                if (messageScroll != null && messageScroll.ScrollableHeight > 0)
                    messageScroll.ChangeView(null, messageScroll.ScrollableHeight, null, true);
            });
        }

        private static SolidColorBrush Brush(byte r, byte g, byte b) =>
            new SolidColorBrush(Color.FromArgb(255, r, g, b));

        private static TextBlock Caption(string text) => new TextBlock {
            Text = text, FontSize = 12, Foreground = Brush(98, 110, 106), TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(8, 9, 8, 5)
        };

        private ListViewItem Bubble(ChatMessage item, ChatMessage previous)
        {
            var line = new StackPanel { Margin = new Thickness(0, 5, 0, 5) };
            if (previous == null || item.CreatedAt - previous.CreatedAt >= 300 ||
                ChatRow.Local(item.CreatedAt).Date != ChatRow.Local(previous.CreatedAt).Date)
                line.Children.Add(Caption(ChatRow.When(item.CreatedAt, true)));
            if (item.Type == 10000)
                line.Children.Add(Caption(item.Preview));
            else
            {
                var row = new Grid { MaxWidth = 510, HorizontalAlignment =
                    item.Outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var panel = new StackPanel { MaxWidth = 420, Margin = new Thickness(9, 0, 9, 0),
                    HorizontalAlignment = item.Outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left };
                Grid.SetColumn(panel, 1);
                var avatar = new Grid { Width = 38, Height = 38, VerticalAlignment = VerticalAlignment.Top,
                    Background = item.Outgoing ? Brush(4, 144, 83) : Brush(209, 230, 224) };
                var initial = new TextBlock { FontSize = 17, HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center, Foreground = item.Outgoing ?
                    new SolidColorBrush(Colors.White) : Brush(19, 83, 64) };
                var image = new Image { Stretch = Stretch.UniformToFill };
                avatar.Children.Add(initial);
                avatar.Children.Add(image);
                Grid.SetColumn(avatar, item.Outgoing ? 2 : 0);
                row.Children.Add(avatar);
                var name = new TextBlock { FontSize = 13, Foreground = Brush(69, 91, 84),
                    MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 4) };
                if (!item.Outgoing && ChatMessage.Group(item.Peer)) panel.Children.Add(name);
                refreshLabels[item] = () =>
                {
                    var label = client.Mail.SenderName(item);
                    name.Text = label;
                    initial.Text = ChatRow.First(label);
                    var person = client.Mail.FindContact(item.Sender);
                    var url = person?.SmallAvatarUrl ?? person?.LargeAvatarUrl;
                    if ((string)image.Tag != url) SetAvatar(image, url);
                };
                refreshLabels[item]();
                var bubble = CardBubble(item);
                MessageEvents(bubble, avatar, item);
                panel.Children.Add(bubble);
                row.Children.Add(panel);
                line.Children.Add(row);
            }
            return new ListViewItem { Content = line, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(12, 0, 12, 0), MinHeight = 0 };
        }

        private async void SetAvatar(Image image, string url)
        {
            image.Tag = url;
            image.Source = null;
            var source = await media.Avatar(url, lifetime.Token);
            if ((string)image.Tag == url) image.Source = source;
        }

        private void RenderChat()
        {
            Title.Text = ChatTitle();
            if (anchor.HasValue)
                skipMessages = Math.Max(0, client.Mail.Position(peer, anchor.Value));
            var slice = client.Mail.History(peer, skipMessages, PageSize + 1);
            var history = slice.Take(PageSize).ToList();
            Earlier.Visibility = Show(slice.Count > PageSize);
            Later.Visibility = Show(skipMessages > 0);
            if (inHistory)
            {
                anchor = history.FirstOrDefault()?.ServerId;
                Jump.Content = "↓ 回到最新";
                Jump.Visibility = Visibility.Visible;
            }
            else Jump.Content = "↓ 新消息";
            // Names may arrive after the messages. Update existing labels in place
            // so fetching a roster doesn't reset selection or scroll position.
            foreach (var update in refreshLabels.Values) update();
            if (shown != null && history.SequenceEqual(shown)) return;
            bool follow = shown == null || shown.Count == 0 || AtBottom() || (history.Count > 0 && history[0].Outgoing &&
                history[0] != shown.FirstOrDefault());
            var ordered = history.AsEnumerable().Reverse().ToArray();
            var old = shown == null ? new ChatMessage[0] : shown.Reverse().ToArray();
            int start = 0;
            if (old.Length > 0 && ordered.Length > 0)
            {
                int drop = Array.IndexOf(old, ordered[0]);
                if (drop < 0) drop = old.Length;
                for (int i = 0; i < drop; i++)
                {
                    refreshLabels.Remove(old[i]);
                    Messages.Items.RemoveAt(0);
                }
                while (start < ordered.Length && start + drop < old.Length &&
                    ordered[start] == old[start + drop]) start++;
                for (int i = old.Length - 1; i >= start + drop; i--)
                {
                    refreshLabels.Remove(old[i]);
                    Messages.Items.RemoveAt(i - drop);
                }
            }
            for (int i = start; i < ordered.Length; i++)
                {
                    var bubble = Bubble(ordered[i], i == 0 ? null : ordered[i - 1]);
                    if (ordered[i].ServerId == highlight) bubble.Background = Brush(255, 237, 170);
                    Messages.Items.Add(bubble);
                }
            if (history.Count > 0 && !inHistory)
            {
                client.Mail.MarkRead(peer, history[0].CreatedAt);
                if (follow) ToBottom();
                else if (history[0] != shown[0]) Jump.Visibility = Visibility.Visible;
            }
            shown = history;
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
        internal int Unread { get; }
        internal bool Folded { get; }
        public string Time { get; }
        public string RoomInfo { get; }
        internal bool Matches(ChatRow row) => Id == row.Id && Name == row.Name && Time == row.Time &&
            Summary == row.Summary && Count == row.Count && Folded == row.Folded && Unread == row.Unread && Muted == row.Muted && Pinned == row.Pinned &&
            Avatar == row.Avatar && RoomInfo == row.RoomInfo;
        public Visibility Badge { get; }
        public Visibility Muted { get; }
        public Visibility Pinned { get; }
        public SolidColorBrush BadgeColor { get; }
        internal static DateTime Local(uint seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime;
        internal static string When(uint seconds, bool detail)
        {
            var date = Local(seconds);
            var days = (DateTime.Today - date.Date).Days;
            if (days == 0) return date.ToString("HH:mm");
            var day = days == 1 ? "昨天" : date.ToString(date.Year == DateTime.Today.Year ? "MM-dd" : "yyyy-MM-dd");
            return detail ? day + " " + date.ToString("HH:mm") : day;
        }
        internal static string First(string name) => name.Substring(0, char.IsSurrogatePair(name, 0) ? 2 : 1);
        internal ChatRow(string id, string name, string preview, int unread, uint? time = null,
            Contact contact = null, int members = 0, bool marked = false)
        {
            Id = id;
            Name = name;
            Initial = First(name);
            Summary = (contact?.Folded == true ? "[折叠] " : "") + (preview ?? "").Replace('\n', ' ').Replace('\r', ' ');
            Folded = contact?.Folded == true;
            Unread = marked && unread == 0 ? 1 : unread;
            Count = unread > 99 ? "99+" : unread > 0 ? unread.ToString() : marked ? "•" : "";
            Time = time.HasValue ? When(time.Value, false) : "";
            RoomInfo = members > 0 ? "群聊，已加载 " + members + " 位成员" : ChatMessage.Group(id) ? "群聊" : "";
            Pinned = contact?.Pinned == true ? Visibility.Visible : Visibility.Collapsed;
            Muted = contact?.Muted == true ? Visibility.Visible : Visibility.Collapsed;
            Badge = Unread > 0 ? Visibility.Visible : Visibility.Collapsed;
            BadgeColor = new SolidColorBrush(contact?.Muted == true ?
                Color.FromArgb(255, 113, 133, 127) : Color.FromArgb(255, 220, 62, 58));
        }
    }
}
