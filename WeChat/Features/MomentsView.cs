using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WeChat.Core;
using WeChat.Protocol;
using Windows.UI.Xaml.Media;

namespace WeChat
{
    public sealed partial class MainPage
    {
        private sealed class PostList
        {
            internal string Album;
            internal Action Return;
            internal readonly HashSet<ulong> Top = new HashSet<ulong>();
            internal CancellationToken Token;
            internal ListView List;
            internal TextBlock Hint;
            internal Button Next;
            internal MomentsPage Page;
            internal bool Loading;
            internal readonly HashSet<ulong> Ids = new HashSet<ulong>();
        }

        private sealed class PostEntry
        {
            internal PostList View;
            internal Moment Post;
            internal bool Unavailable;
        }

        private void Moments_Click(object sender, RoutedEventArgs e)
        {
            if (client == null || Modal || lifetime.IsCancellationRequested || feed != null) return;
            feedSource = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            feed = new PostList { List = Posts, Hint = FeedHint, Next = Older, Token = feedSource.Token };
            View(Timeline);
            ReadFeed(false);
        }

        private void Older_Click(object sender, RoutedEventArgs e) => ReadFeed(true);
        private void ReadFeed(bool older) => ReadPosts(feed, older);

        private void ShowAlbum(string id, Action back)
        {
            if (client == null || lifetime.IsCancellationRequested || settingBusy || sending) return;
            var root = new Grid { MaxWidth = 680 };
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var album = new PostList
            {
                Album = id, Return = () => ShowAlbum(id, back),
                List = new ListView { ItemContainerStyle = (Style)Resources["ThreadItem"],
                    ItemTemplate = (DataTemplate)Resources["PostTemplate"], SelectionMode = ListViewSelectionMode.None },
                Hint = LabelText("", 13, true)
            };
            album.Next = CommandButton("更早的动态", () => ReadPosts(album, true), true);
            album.Next.Margin = new Thickness(12, 0, 12, 10);
            album.Hint.Margin = new Thickness(12, 8, 12, 8);
            Grid.SetRow(album.Hint, 1);
            Grid.SetRow(album.Next, 2);
            root.Children.Add(album.List);
            root.Children.Add(album.Hint);
            root.Children.Add(album.Next);
            string name = id == client.Mail.Account ? "我的朋友圈" : MomentName(id, null) + "的朋友圈";
            album.Token = ShowDetail(name, root, back, "刷新", () => ReadPosts(album, false));
            ReadPosts(album, false);
        }

        private async void ReadPosts(PostList view, bool older)
        {
            if (view == null || changingPost || view.Loading || view.Token.IsCancellationRequested ||
                older && (view.Page?.More != true || view.Ids.Count >= 300)) return;
            var ct = view.Token;
            var account = client;
            view.Loading = true;
            view.Next.IsEnabled = false;
            view.Hint.Text = "正在读取动态…";
            view.Hint.Visibility = Visibility.Visible;
            featureBusy++;
            try
            {
                var cursor = older ? view.Page : null;
                // Read through bounded ContinueId pages, without mixing an album
                // continuation with the timeline's opaque session.
                var buffered = new List<Moment>();
                int skipped = 0;
                for (int page = 0; page < 6; page++)
                {
                    var previous = cursor;
                    cursor = await Task.Run(() => view.Album == null ? account.MomentsAsync(previous, ct) :
                        account.AlbumAsync(view.Album, previous, ct), ct);
                    ct.ThrowIfCancellationRequested();
                    if (!older && page == 0)
                    {
                        view.Top.Clear();
                        foreach (var top in cursor.Pinned) view.Top.Add(top.Id);
                        buffered.AddRange(cursor.Pinned);
                    }
                    buffered.AddRange(cursor.Posts);
                    skipped += cursor.Skipped;
                    if (!cursor.More || cursor.ContinueId == 0 || buffered.Count >= 50) break;
                }
                if (!older)
                {
                    view.List.Items.Clear();
                    view.Ids.Clear();
                }
                view.Page = cursor;
                foreach (var post in buffered)
                {
                    if (view.Ids.Count >= 300) break;
                    if (view.Ids.Add(post.Id)) view.List.Items.Add(new PostEntry { View = view, Post = post });
                }
                TraceLog.Write("feed posts=" + buffered.Count + " skipped=" + skipped);
                view.Hint.Text = cursor.Notice ?? (view.Ids.Count >= 300 ? "本次已加载 300 条动态" :
                    cursor.More ? "" : view.Ids.Count > 0 ? "没有更早的动态" : "暂无可见动态");
                if (skipped != 0) view.Hint.Text += " 已跳过 " + skipped + " 条无法解析的动态";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { if (!ct.IsCancellationRequested) view.Hint.Text = Error(ex) + " · 点刷新重试"; }
            finally
            {
                featureBusy--;
                view.Loading = false;
                if (!ct.IsCancellationRequested)
                {
                    view.Next.IsEnabled = view.Page?.More == true && view.Ids.Count < 300;
                    view.Next.Visibility = Show(view.Next.IsEnabled);
                    view.Hint.Visibility = Show(view.Hint.Text.Length != 0);
                }
            }
        }

        // Materialize only the rows in the ListView viewport and release their
        // thumbnail requests whenever a container is recycled.
        private void Post_Loaded(object sender, RoutedEventArgs e) => BindPost((Border)sender);

        private void Post_Changed(FrameworkElement sender, DataContextChangedEventArgs e)
        {
            var host = (Border)sender;
            if (host.Tag != null) BindPost(host);
        }

        private void Post_Unloaded(object sender, RoutedEventArgs e)
        {
            var host = (Border)sender;
            var scope = host.Tag as CancellationTokenSource;
            host.Tag = null;
            scope?.Cancel();
            scope?.Dispose();
            host.Child = null;
        }

        private void BindPost(Border host)
        {
            Post_Unloaded(host, null);
            var entry = host.DataContext as PostEntry;
            if (entry == null || client == null || entry.View.Token.IsCancellationRequested) { host.Tag = false; return; }
            var scope = CancellationTokenSource.CreateLinkedTokenSource(entry.View.Token);
            host.Tag = scope;
            host.Child = MomentRow(entry, scope.Token);
        }

        private string MomentName(string id, string nickname)
        {
            var friend = string.IsNullOrEmpty(id) ? null : client.Mail.FindContact(id);
            return new[] { friend?.Remark, friend?.Nickname, nickname }.FirstOrDefault(
                x => !string.IsNullOrWhiteSpace(x) && x != id && !x.StartsWith("wxid_", StringComparison.OrdinalIgnoreCase))
                ?? (id == client.Mail.Account ? "我" : "朋友");
        }

        private Grid MomentRow(PostEntry entry, CancellationToken ct)
        {
            var post = entry.Post;
            bool timeline = entry.View.Album == null;
            var row = new Grid { Padding = new Thickness(12, 14, 12, 12) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            string name = MomentName(post.Author, post.Nickname);
            var person = client.Mail.FindContact(post.Author);
            var avatar = new Grid { Width = 42, Height = 42, Background = Brush(216, 239, 229),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            avatar.Children.Add(new TextBlock { Text = ChatRow.First(name), FontSize = 20,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brush(11, 115, 80) });
            var url = person?.SmallAvatarUrl ?? person?.LargeAvatarUrl;
            if (!string.IsNullOrWhiteSpace(url))
            {
                var image = new Image { Stretch = Stretch.UniformToFill };
                avatar.Children.Add(image);
                SetAvatar(image, url);
            }
            row.Children.Add(avatar);
            var stack = new StackPanel();
            Grid.SetColumn(stack, 1);
            row.Children.Add(stack);
            var author = LabelText(name, 17);
            author.Foreground = Brush(8, 112, 75);
            author.Margin = new Thickness(0, 0, 0, 3);
            if (timeline && client.CanInteract(post))
            {
                author.Tapped += (s,e) => { if (!ct.IsCancellationRequested) ShowProfile(post.Author); };
                avatar.Tapped += (s,e) => { if (!ct.IsCancellationRequested) ShowProfile(post.Author); };
            }
            stack.Children.Add(author);
            if (!string.IsNullOrWhiteSpace(post.Body))
            {
                var body = LabelText(post.Body, 16);
                body.IsTextSelectionEnabled = true;
                bool longPost = post.Body.Length > 60 || post.Body.Count(c => c == '\n') > 2;
                body.MaxLines = longPost ? 6 : 0;
                body.TextTrimming = TextTrimming.CharacterEllipsis;
                stack.Children.Add(body);
                if (longPost)
                {
                    var toggle = new Button { Content = "全文", Padding = new Thickness(0, 4, 16, 4),
                        Background = Brush(255, 255, 255), Foreground = author.Foreground };
                    toggle.Click += (s,e) => { body.MaxLines = body.MaxLines == 0 ? 6 : 0;
                        toggle.Content = body.MaxLines == 0 ? "收起" : "全文"; };
                    stack.Children.Add(toggle);
                }
            }
            if (post.Media.Count > 0) stack.Children.Add(MomentGallery(post.Media, ct));
            if (post.Link != null)
            {
                var info = LabelText("", 13, true);
                info.Margin = new Thickness(0);
                info.Visibility = Visibility.Collapsed;
                var link = CommandButton("打开分享    " + post.Link.Host, () => { info.Visibility = Visibility.Visible; OpenExternal(post.Link, info, ct); });
                link.HorizontalContentAlignment = HorizontalAlignment.Left;
                link.Background = Brush(238, 244, 241);
                stack.Children.Add(link);
                stack.Children.Add(info);
            }
            if (!string.IsNullOrEmpty(post.Location)) stack.Children.Add(LabelText(post.Location, 13, true));
            if (entry.View.Top.Contains(post.Id)) stack.Children.Add(LabelText("置顶动态", 13, true));
            stack.Children.Add(PostActions(entry, ct));
            if (post.Author == client.Mail.Account && !entry.Unavailable)
                stack.Children.Add(CommandButton("管理我的动态", () => { if (!ct.IsCancellationRequested) OwnPost(post, entry.View.Return); }));
            if (post.LikedBy.Count != 0 || post.Responses.Count != 0)
            {
                var replies = new StackPanel { Padding = new Thickness(9, 5, 9, 5),
                    Margin = new Thickness(0, 5, 0, 0), Background = Brush(240, 245, 243) };
                if (post.LikedBy.Count > 0)
                {
                    var likes = LabelText("♡  " + string.Join("、", post.LikedBy.Select(l => MomentName(l.Author, l.Nickname))));
                    likes.Foreground = Brush(12, 103, 76);
                    replies.Children.Add(likes);
                }
                var comments = post.Responses.Where(r => !string.IsNullOrWhiteSpace(r.Text)).ToList();
                int shownComments = 0;
                Button more = null;
                Action append = () =>
                {
                    if (more != null) replies.Children.Remove(more);
                    foreach (var comment in comments.Skip(shownComments).Take(shownComments == 0 ? 5 : 20))
                    {
                        string from = MomentName(comment.Author, comment.Nickname);
                        if (!string.IsNullOrEmpty(comment.ReplyTo))
                            from += " 回复 " + MomentName(comment.ReplyTo, comments.FirstOrDefault(
                                c => c.Author == comment.ReplyTo)?.Nickname);
                        var line = LabelText(from + "：" + comment.Text);
                        line.Tapped += (s,e) =>
                        {
                            if (ct.IsCancellationRequested || changingPost) return;
                            e.Handled = true;
                            CommentMenu(entry, comment, ct).ShowAt(line);
                        };
                        replies.Children.Add(line);
                        shownComments++;
                    }
                    if (shownComments < comments.Count) replies.Children.Add(more);
                };
                more = CommandButton("展开更多评论", append);
                append();
                stack.Children.Add(replies);
            }
            return row;
        }

        private Grid MomentGallery(IReadOnlyList<MomentMedia> items, CancellationToken ct)
        {
            int cols = items.Count == 1 ? 1 : items.Count == 2 || items.Count == 4 ? 2 : 3;
            var grid = new Grid { Margin = new Thickness(0, 5, 0, 5), MaxWidth = cols == 1 ? 310 : cols * 125,
                HorizontalAlignment = HorizontalAlignment.Left };
            for (int i = 0; i < cols; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (i % cols == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var tile = new Grid { Background = Brush(234, 240, 237), Height = cols == 1 ? 160 : 78 };
                var picture = new Image { Stretch = cols == 1 ? Stretch.Uniform : Stretch.UniformToFill };
                tile.Children.Add(picture);
                var hint = LabelText(item.Video ? "" : "…", 13, true);
                hint.HorizontalAlignment = HorizontalAlignment.Center;
                hint.VerticalAlignment = VerticalAlignment.Center;
                tile.Children.Add(hint);
                if (item.Video)
                {
                    var icon = new FontIcon { Glyph = "\uE768", Foreground = Brush(255,255,255), FontSize = 24 };
                    tile.Children.Add(new Border { Child = icon, Padding = new Thickness(8), CornerRadius = new CornerRadius(24),
                        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(145, 10, 23, 20)),
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
                }
                var button = new Button { Content = tile, Padding = new Thickness(0), Margin = new Thickness(0,0,3,3),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    BorderThickness = new Thickness(0) };
                Windows.UI.Xaml.Automation.AutomationProperties.SetName(button, (item.Video ? "视频 " : "图片 ") + (i+1));
                button.Click += (s,e) => { if (!ct.IsCancellationRequested) OpenPostMedia(item); };
                button.SizeChanged += (s,e) =>
                {
                    if (e.NewSize.Width > 0) tile.Height = cols > 1 ? e.NewSize.Width : Math.Min(245, e.NewSize.Width * 0.82);
                };
                Grid.SetColumn(button, i % cols);
                Grid.SetRow(button, i / cols);
                grid.Children.Add(button);
                if (item.Thumbnail != null) LoadPostThumbnail(item, picture, hint, ct);
            }
            // Use the available column width, even before the first download.
            var wrapper = new Grid();
            wrapper.Children.Add(grid);
            wrapper.SizeChanged += (s,e) =>
            {
                grid.Width = Math.Min(e.NewSize.Width, grid.MaxWidth);
            };
            return wrapper;
        }

        private async void LoadPostThumbnail(MomentMedia item, Image picture, TextBlock hint, CancellationToken ct)
        {
            try
            {
                var data = await media.Moment(item.Thumbnail, true, ct);
                ct.ThrowIfCancellationRequested();
                var bitmap = await PhotoTools.Preview(data, 384);
                ct.ThrowIfCancellationRequested();
                picture.Source = bitmap;
                hint.Visibility = Visibility.Collapsed;
            }
            catch (Exception) { if (!ct.IsCancellationRequested && !item.Video) hint.Text = "点按查看"; }
        }

        private CancellationTokenSource viewerSource;
        private Action viewerCleanup;

        private void ClosePostViewer()
        {
            if (viewerSource == null) return;
            viewerSource.Cancel();
            viewerSource.Dispose();
            viewerSource = null;
            viewerCleanup?.Invoke();
            viewerCleanup = null;
            ViewerBody.Children.Clear();
            PostViewer.Visibility = Visibility.Collapsed;
            Detail.IsHitTestVisible = true;
            HeaderBar.IsHitTestVisible = Timeline.IsHitTestVisible = !Modal;
        }

        private CancellationToken ShowViewer(CancellationToken parent)
        {
            viewerSource = CancellationTokenSource.CreateLinkedTokenSource(parent);
            PostViewer.Visibility = Visibility.Visible;
            Detail.IsHitTestVisible = Timeline.IsHitTestVisible = HeaderBar.IsHitTestVisible = false;
            return viewerSource.Token;
        }

        private async void OpenPostMedia(MomentMedia item)
        {
            if (lifetime == null || lifetime.IsCancellationRequested || viewerSource != null) return;
            var token = ShowViewer(lifetime.Token);
            bool video = item.Full?.Video == true;
            PostViewerTitle.Text = video ? "视频" : item.Full == null ? "缩略图" : "图片";
            var note = LabelText("加载中…", 15);
            note.Foreground = Brush(255, 255, 255);
            note.Margin = new Thickness(16);
            note.TextAlignment = TextAlignment.Center;
            note.VerticalAlignment = VerticalAlignment.Center;
            ViewerBody.Children.Add(note);
            try
            {
                var bytes = await media.Moment(item.Full ?? item.Thumbnail, false, token);
                token.ThrowIfCancellationRequested();
                if (!video)
                {
                    var bitmap = await PhotoTools.Preview(bytes);
                    token.ThrowIfCancellationRequested();
                    Image picture;
                    ViewerBody.Children.Add(ZoomImage(bitmap, out picture));
                    GifPlayback.Start(picture, bytes, 640, token);
                    note.Visibility = Visibility.Collapsed;
                    return;
                }
                var stream = await PhotoTools.StreamOf(bytes);
                if (token.IsCancellationRequested) { stream.Dispose(); return; }
                var player = new MediaElement { AreTransportControlsEnabled = true, AutoPlay = false };
                viewerCleanup = () => { player.Stop(); player.Source = null; stream.Dispose(); };
                ViewerBody.Children.Insert(0, player);
                note.Text = "";
                note.IsHitTestVisible = false;
                player.MediaFailed += (s,e) => note.Text = "本机无法播放此视频";
                player.SetSource(stream, "video/mp4");
                player.Play();
            }
            catch (Exception error)
            {
                if (token.IsCancellationRequested) return;
                note.Text = Error(error);
                var retry = CommandButton("重试", () => { ClosePostViewer(); OpenPostMedia(item); });
                retry.VerticalAlignment = VerticalAlignment.Bottom;
                retry.Margin = new Thickness(16);
                ViewerBody.Children.Add(retry);
            }
        }
    }
}
