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

        private const int SavedPageSize = 16, PackPageSize = 12;

        private sealed class StickerView
        {
            internal int Tab, Page, Start, Length;
            internal string Query = "";
            internal bool Manage;
        }

        private sealed class StickerPane
        {
            internal Grid Root = new Grid { Background = Brush(255,255,255) };
            internal StackPanel Header = new StackPanel();
            internal StackPanel List = new StackPanel { Margin = new Thickness(8,2,8,10) };
            internal StackPanel Footer = new StackPanel();
            internal TextBlock Status = LabelText("", 13, true);
            internal CancellationToken Token;
            internal readonly ScrollViewer Scroll = new ScrollViewer();
            private CancellationTokenSource images;

            internal void StopImages()
            {
                images?.Cancel();
                images?.Dispose();
                images = null;
            }

            internal CancellationToken BeginImages()
            {
                StopImages();
                images = CancellationTokenSource.CreateLinkedTokenSource(Token);
                List.Children.Clear();
                Scroll.ChangeView(null, 0, null, true);
                return images.Token;
            }

            internal StickerPane()
            {
                Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Root.RowDefinitions.Add(new RowDefinition());
                Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Root.Children.Add(Header);
                Scroll.Content = List;
                Grid.SetRow(Scroll, 1);
                Root.Children.Add(Scroll);
                Status.Margin = new Thickness(12,4,12,4);
                Status.MaxLines = 3;
                Status.TextTrimming = TextTrimming.CharacterEllipsis;
                Grid.SetRow(Footer, 2);
                Footer.Children.Add(Status);
                Root.Children.Add(Footer);
            }
        }

        private void Emoji()
        {
            if (peer == null || client == null || sending || settingBusy || lifetime.IsCancellationRequested) return;
            ShowStickerTab(new StickerView { Start = Draft.SelectionStart, Length = Draft.SelectionLength,
                Tab = lastStickerTab });
        }

        private static Grid Columns(int count)
        {
            var grid = new Grid();
            for (int i = 0; i < count; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
            return grid;
        }

        private Button StickerButton(string title, Action run, bool active = false)
        {
            var button = CommandButton(title, () => { if (!settingBusy && !sending) run(); });
            button.FontSize = 15;
            button.Padding = new Thickness(3,0,3,0);
            button.Margin = new Thickness(0);
            if (active)
            {
                button.FontWeight = Windows.UI.Text.FontWeights.SemiBold;
                button.Background = Brush(232, 246, 238);
                button.BorderBrush = Brush(8, 124, 80);
                button.BorderThickness = new Thickness(0, 0, 0, 3);
            }
            return button;
        }

        private void ShowStickerTab(StickerView view, bool refresh = false, bool more = false)
        {
            if (peer == null || sending || lifetime.IsCancellationRequested) return;
            lastStickerTab = view.Tab;
            var pane = new StickerPane();
            var tabs = Columns(4);
            var labels = new[] { "笑脸", "我的表情", "合集", "商店" };
            for (int i = 0; i < labels.Length; i++)
            {
                int index = i;
                var tab = StickerButton(labels[i], () =>
                {
                    if (pane.Token.IsCancellationRequested || view.Tab == index) return;
                    view.Tab = index;
                    view.Manage = false;
                    view.Page = 0;
                    view.Query = "";
                    ShowStickerTab(view);
                }, view.Tab == i);
                Grid.SetColumn(tab, i);
                tabs.Children.Add(tab);
            }
            pane.Header.Children.Add(tabs);
            pane.Token = ShowDetail("表情", pane.Root, null, "本地表情", PickSticker);
            detailCleanup = () => { pane.StopImages(); refreshStickerPane = null; };
            if (view.Tab == 0)
            {
                pane.Root.Children.Remove(pane.Scroll);
                var characters = CharacterGrid(view.Start, view.Length);
                Grid.SetRow(characters, 1);
                pane.Root.Children.Add(characters);
                pane.Status.Text = "轻触笑脸插入到输入框";
                StartStickerSync();
                return;
            }
            var commands = Columns(2);
            var sync = StickerButton(view.Tab == 3 ? "刷新商店" : "同步表情", () =>
            {
                if (pane.Token.IsCancellationRequested) return;
                view.Page = 0;
                ShowStickerTab(view, true);
            });
            commands.Background = Brush(245, 249, 246);
            sync.Background = commands.Background;
            commands.Children.Add(sync);
            if (view.Tab == 1)
            {
                var manage = StickerButton(view.Manage ? "完成管理" : "管理表情", () =>
                {
                    if (pane.Token.IsCancellationRequested) return;
                    view.Manage = !view.Manage;
                    ShowStickerTab(view);
                });
                manage.Background = commands.Background;
                Grid.SetColumn(manage, 1);
                commands.Children.Add(manage);
                pane.Header.Children.Add(commands);
            }
            else
            {
                var search = new TextBox { PlaceholderText = "搜索表情包", MaxLength = 80, Text = view.Query,
                    Style = (Style)Resources["CenteredField"], Margin = new Thickness(10, 7, 0, 7) };
                commands.ColumnDefinitions[1].Width = new GridLength(94);
                Grid.SetColumn(sync, 1);
                commands.Children.Add(search);
                pane.Header.Children.Add(commands);
                search.TextChanged += (s, e) =>
                {
                    if (pane.Token.IsCancellationRequested || search.Text == view.Query) return;
                    view.Query = search.Text;
                    view.Page = 0;
                    PaintPackList(view, pane);
                };
            }
            if (view.Tab == 1 || view.Tab == 2)
                refreshStickerPane = () =>
                {
                    if (!pane.Token.IsCancellationRequested && !view.Manage && pane.Root.IsHitTestVisible)
                        ShowStickerTab(view);
                };
            LoadStickerTab(view, pane, refresh, more);
        }

        private async void LoadStickerTab(StickerView view, StickerPane pane, bool refresh, bool more)
        {
            var ct = pane.Token;
            featureBusy++;
            try
            {
                var index = stickerIndex;
                if (view.Tab == 3)
                {
                    if (refresh || more || index.Store == null)
                    {
                        pane.Status.Text = "正在读取表情商店…";
                        var previous = more ? index.Store : null;
                        string filter = view.Query;
                        var store = await Task.Run(() => client.StickerPacksAsync(false, ct, previous), ct);
                        ct.ThrowIfCancellationRequested();
                        index.Store = store;
                        // A server page can end in the middle of a UI page.
                        // Show the first new match, even for a filtered list.
                        if (previous != null && store.Pages > previous.Pages && view.Query == filter)
                            view.Page = MatchesPack(previous, filter).Count() / PackPageSize;
                        else view.Page = 0;
                    }
                    PaintPackList(view, pane);
                    return;
                }
                var read = StickerSync(refresh);
                if (!read.IsCompleted)
                {
                    pane.Status.Text = "正在同步表情…";
                    if (view.Tab == 2 && index.Added != null) PaintPackList(view, pane);
                    if (view.Tab == 1 && index.Saved != null)
                        SavedPage(view, pane, index.Saved, true);
                }
                await read;
                ct.ThrowIfCancellationRequested();
                if (view.Tab == 2) { PaintPackList(view, pane); return; }
                var saved = index.Saved;
                if (saved == null || saved.Ids.Count == 0)
                {
                    pane.List.Children.Clear();
                    pane.Status.Text = savedError ?? "可从聊天或本地文件添加表情";
                    pane.List.Children.Add(LabelText(saved == null ? "表情还没有同步完成" : "还没有添加表情", 18));
                    pane.List.Children.Add(LabelText("长按聊天里的表情，选择“添加到表情”，或从右上角选择本地表情。", 15, true));
                    return;
                }
                var page = SavedPage(view, pane, saved, false);
                string[] missing = page.Where(id => !saved.Metadata.ContainsKey(id)).ToArray();
                if (missing.Length != 0)
                {
                    try
                    {
                        var items = await Task.Run(() => client.StickerMetadataAsync(missing, ct), ct);
                        ct.ThrowIfCancellationRequested();
                        foreach (var pair in items) saved.Metadata[pair.Key] = pair.Value;
                        FillStickerGrid(view, pane, page.Select(id => SavedItem(saved, id)).ToList(), null);
                        if (items.Count < missing.Length) pane.Status.Text = "部分表情暂时不可用，轻触可重试";
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        FillStickerGrid(view, pane, page.Select(id => SavedItem(saved, id)).ToList(), null);
                        pane.Status.Text = "表情预览未更新 · " + Error(ex);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                if (view.Tab == 3 && stickerIndex.Store != null) PaintPackList(view, pane);
                pane.Status.Text = Error(ex);
                pane.List.Children.Add(CommandButton("重试", () => ShowStickerTab(view, refresh, more)));
            }
            finally { featureBusy--; }
        }

        private static OnlineSticker SavedItem(SavedStickers saved, string id)
        {
            OnlineSticker item;
            return saved.Metadata.TryGetValue(id, out item) ? item : new OnlineSticker(id);
        }

        private string[] SavedPage(StickerView view, StickerPane pane, SavedStickers saved, bool cached)
        {
            if (saved.Ids.Count == 0) return new string[0];
            view.Page = Math.Min(view.Page, (saved.Ids.Count - 1) / SavedPageSize);
            var page = saved.Ids.Skip(view.Page * SavedPageSize).Take(SavedPageSize).ToArray();
            if (!cached)
            {
                pane.Status.Text = savedError != null ? "上次同步的表情 · " + savedError :
                    view.Manage ? "轻触表情调整顺序或移除" : "已添加 " + saved.Ids.Count + " 个表情 · 轻触预览并发送";
                StickerPager(pane, view.Page, saved.Ids.Count, SavedPageSize, false,
                    n => { view.Page = n; ShowStickerTab(view); });
            }
            FillStickerGrid(view, pane, page.Select(id => SavedItem(saved, id)).ToList(), null,
                cached || page.Any(id => !saved.Metadata.ContainsKey(id)));
            return page;
        }

        private void StickerPager(StickerPane pane, int current, int count, int size, bool canFetch,
            Action<int> turn, Action more = null)
        {
            while (pane.Footer.Children.Count > 1) pane.Footer.Children.RemoveAt(1);
            int pages = Math.Max(1, (count + size - 1) / size);
            if (pages < 2 && !canFetch) return;
            var pager = Columns(3);
            var prev = StickerButton("上一页", () => turn(current - 1));
            prev.IsEnabled = current > 0;
            pager.Children.Add(prev);
            var jump = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center, MinHeight = 44,
                ItemsSource = Enumerable.Range(1, pages).Select(i => i + " / " + pages).ToArray(),
                SelectedIndex = current };
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(jump, "跳转页数");
            jump.SelectionChanged += (s, e) =>
            {
                if (!pane.Token.IsCancellationRequested && jump.SelectedIndex >= 0 && jump.SelectedIndex != current &&
                    !settingBusy && !sending) turn(jump.SelectedIndex);
            };
            Grid.SetColumn(jump, 1);
            pager.Children.Add(jump);
            var next = StickerButton(current + 1 >= pages && canFetch ? "加载更多" : "下一页", () =>
            {
                if (current + 1 < pages) turn(current + 1);
                else if (canFetch) more();
            });
            next.IsEnabled = current + 1 < pages || canFetch;
            Grid.SetColumn(next, 2);
            pager.Children.Add(next);
            pane.Footer.Children.Add(pager);
        }

        private static IEnumerable<StickerPack> MatchesPack(StickerFeed feed, string text)
        {
            string query = text.Trim();
            return feed.Packs.Where(p => query.Length == 0 ||
                p.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                (p.Description ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private void PaintPackList(StickerView view, StickerPane pane)
        {
            var ct = pane.Token;
            if (ct.IsCancellationRequested) return;
            var store = view.Tab == 3;
            var feed = store ? stickerIndex.Store : stickerIndex.Added;
            if (feed == null)
            {
                if (!store) pane.Status.Text = addedError ?? "正在同步合集…";
                return;
            }
            string query = view.Query.Trim();
            var items = MatchesPack(feed, query).ToList();
            view.Page = Math.Min(view.Page, Math.Max(0, (items.Count - 1) / PackPageSize));
            var images = pane.BeginImages();
            if (items.Count == 0)
            {
                pane.List.Children.Add(LabelText(query.Length != 0 ? "已加载的表情包中没有匹配项" :
                    store ? "暂时没有推荐表情包" : "还没有添加表情包", 17));
                if (!store) pane.List.Children.Add(CommandButton("去表情商店", () =>
                {
                    view.Tab = 3;
                    view.Page = 0;
                    view.Query = "";
                    ShowStickerTab(view);
                }));
            }
            foreach (var pack in items.Skip(view.Page * PackPageSize).Take(PackPageSize))
            {
                bool added = stickerIndex.Added?.Contains(pack.Id) == true;
                var row = CommandButton(pack.Name, () =>
                {
                    if (!ct.IsCancellationRequested && !settingBusy && !sending) OpenPack(view, pack);
                });
                row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                row.Padding = new Thickness(6, 4, 6, 4);
                row.Margin = new Thickness(0);
                row.BorderBrush = Brush(234, 240, 237);
                row.BorderThickness = new Thickness(0, 0, 0, 1);
                var content = Columns(3);
                content.ColumnDefinitions[0].Width = new GridLength(58);
                content.ColumnDefinitions[2].Width = GridLength.Auto;
                var frame = new Grid { Background = Brush(236,246,240), Width = 48, Height = 48,
                    HorizontalAlignment = HorizontalAlignment.Left };
                var letter = LabelText(ChatRow.First(pack.Name), 22);
                letter.HorizontalAlignment = HorizontalAlignment.Center;
                letter.VerticalAlignment = VerticalAlignment.Center;
                frame.Children.Add(letter);
                content.Children.Add(frame);
                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                var label = LabelText(pack.Name, 16);
                label.MaxLines = 1;
                label.TextTrimming = TextTrimming.CharacterEllipsis;
                text.Children.Add(label);
                var sub = LabelText(pack.Description ?? "查看整套表情", 13, true);
                sub.MaxLines = 1;
                sub.TextTrimming = TextTrimming.CharacterEllipsis;
                text.Children.Add(sub);
                Grid.SetColumn(text, 1);
                content.Children.Add(text);
                var side = LabelText(added ? "已添加" : pack.Free ? "免费" : "查看", 13, true);
                side.Margin = new Thickness(6,0,2,0);
                side.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(side, 2);
                content.Children.Add(side);
                row.Tag = pack.Name;
                row.Content = content;
                Windows.UI.Xaml.Automation.AutomationProperties.SetName(row, pack.Name);
                pane.List.Children.Add(row);
                PaintStickerImage(frame, letter, new[] { pack.Icon, pack.Cover }, null, "pack:" + pack.Id, images);
            }
            pane.Status.Text = !store && addedError != null ? "同步未完成 · " + addedError :
                (store ? "商店" : "我的合集") + "  ·  " + items.Count + " 套" + (!feed.Complete ? "，可加载更多" : "");
            StickerPager(pane, view.Page, items.Count, PackPageSize, !feed.Complete,
                n => { view.Page = n; PaintPackList(view, pane); }, () => ShowStickerTab(view, false, true));
        }

        private void FillStickerGrid(StickerView view, StickerPane pane, List<OnlineSticker> items,
            StickerPack pack, bool cached = false, int packPage = 0)
        {
            var images = pane.BeginImages();
            var grid = Columns(4);
            pane.List.Children.Add(grid);
            int pos = 0;
            foreach (var item in items)
            {
                if (pos % 4 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                int number = (pack == null ? view.Page : packPage) * SavedPageSize + pos + 1;
                string name = item.Caption ?? "表情 " + number;
                var button = StickerButton(name, () =>
                {
                    if (pane.Token.IsCancellationRequested) return;
                    if (pack == null && view.Manage) ManageSticker(view, item);
                    else SelectSticker(view, pane, item, pack, packPage);
                });
                button.VerticalAlignment = VerticalAlignment.Stretch;
                button.Padding = pack == null ? new Thickness(2, 4, 2, 4) : new Thickness(2, 2, 2, 2);
                var cell = new StackPanel();
                var frame = new Grid { Height = pack == null ? 60 : 52, Width = 60 };
                var hint = LabelText(cached || item.Source != null ? "…" : "重试", 14, true);
                hint.VerticalAlignment = VerticalAlignment.Center;
                hint.HorizontalAlignment = HorizontalAlignment.Center;
                frame.Children.Add(hint);
                cell.Children.Add(frame);
                if (item.Caption != null || view.Manage)
                {
                    var caption = LabelText(view.Manage ? "管理 " + number : item.Caption, 12, true);
                    caption.Margin = new Thickness(0, 1, 0, 1);
                    caption.MaxWidth = 62;
                    caption.MaxLines = 1;
                    caption.TextAlignment = TextAlignment.Center;
                    caption.TextTrimming = TextTrimming.CharacterEllipsis;
                    cell.Children.Add(caption);
                }
                button.Tag = name;
                button.Content = cell;
                Windows.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
                Grid.SetRow(button, pos / 4);
                Grid.SetColumn(button, pos % 4);
                grid.Children.Add(button);
                pos++;
                if (!cached || stickerIndex.Stills.ContainsKey(item.Id))
                    PaintStickerImage(frame, hint, new[] { item.Thumbnail },
                        pack == null || pack.Free && stickerIndex.Added?.Contains(pack.Id) == true ? item : null,
                        item.Id, images);
            }
        }

        private async void PaintStickerImage(Grid frame, TextBlock hint, Uri[] candidates, OnlineSticker item,
            string key, CancellationToken token)
        {
            var index = stickerIndex;
            try
            {
                byte[] still;
                if (!index.Stills.TryGetValue(key, out still))
                {
                    await stickerDownloads.WaitAsync(token);
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (!index.Stills.TryGetValue(key, out still))
                        {
                            var file = openArchive;
                            if (item?.Product != null && file?.Product == item.Product)
                            {
                                var thumb = await Task.Run(() => file.Get(key, false), token);
                                still = await Task.Run(() => PhotoTools.StickerStill(thumb), token);
                            }
                            foreach (var uri in candidates.Where(u => u != null && still == null).Distinct())
                            {
                                try
                                {
                                    var raw = await media.StickerThumbnail(uri, token);
                                    still = await Task.Run(() => PhotoTools.StickerStill(raw), token);
                                    break;
                                }
                                catch (Exception) { token.ThrowIfCancellationRequested(); }
                            }
                            if (still == null && item?.Source?.HasSticker == true)
                            {
                                var data = await media.Emoji(item.Source, token, 2 * 1024 * 1024);
                                still = await Task.Run(() => PhotoTools.StickerStill(data), token);
                            }
                            if (still == null)
                            {
                                if (item != null) hint.Text = "重试";
                                else if (hint.Text == "…") hint.Text = "暂无";
                                return;
                            }
                            token.ThrowIfCancellationRequested();
                            index.Keep(key, still);
                        }
                    }
                    finally { stickerDownloads.Release(); }
                }
                token.ThrowIfCancellationRequested();
                var bitmap = await PhotoTools.Preview(still, 144);
                token.ThrowIfCancellationRequested();
                hint.Visibility = Visibility.Collapsed;
                frame.Children.Add(new Image { Source = bitmap, Stretch = Windows.UI.Xaml.Media.Stretch.Uniform });
            }
            catch (OperationCanceledException) { }
            catch (Exception) { if (item != null && !token.IsCancellationRequested) hint.Text = "重试"; }
        }
    }
}
