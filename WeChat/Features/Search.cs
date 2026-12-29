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
        private void GlobalSearch_Click(object sender, RoutedEventArgs e) => SearchMessages(null, Filter.Text.Trim());

        private void SearchMessages(string scope, string query = "", Action back = null)
        {
            var root = new Grid { Background = Brush(255, 255, 255) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var header = new Grid { Margin = new Thickness(12, 12, 12, 8) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
            header.ColumnDefinitions.Add(new ColumnDefinition());
            var filter = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 44, VerticalContentAlignment = VerticalAlignment.Center };
            foreach (var type in new[] { "全部消息", "图片视频", "文件", "链接", "语音", "卡片" }) filter.Items.Add(type);
            filter.SelectedIndex = 0;
            header.Children.Add(filter);
            var input = new TextBox { Style = (Style)Resources["CenteredField"], Text = query, PlaceholderText = "内容、文件名或昵称",
                MaxLength = 200, Margin = new Thickness(8, 0, 0, 0) };
            Grid.SetColumn(input, 1);
            header.Children.Add(input);
            root.Children.Add(header);
            var info = LabelText("", 13, true);
            info.Margin = new Thickness(14, 8, 8, 8);
            Grid.SetRow(info, 2);
            root.Children.Add(info);
            var list = new ListView { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true,
                ItemTemplate = (DataTemplate)Resources["Thread"], ItemContainerStyle = (Style)Resources["ThreadItem"] };
            Grid.SetRow(list, 1);
            root.Children.Add(list);
            int revision = 0, skip = 0;
            var hits = new Dictionary<ChatRow, ChatMessage>();
            var token = ShowDetail(scope == null ? "搜索聊天记录" : "查找 · " + Display(scope), root, back);
            var box = client.Mail;
            Func<bool, Task> update = null;
            var more = CommandButton("更多结果", async () => await update(false));
            more.Visibility = Visibility.Collapsed;
            list.Footer = more;
            update = async reset =>
            {
                if (token.IsCancellationRequested || filter.SelectedIndex < 0) return;
                var word = input.Text.Trim();
                var kind = (HistoryFilter)filter.SelectedIndex;
                int version = ++revision;
                if (reset)
                {
                    skip = 0;
                    hits.Clear();
                    list.Items.Clear();
                }
                more.Visibility = Visibility.Collapsed;
                info.Text = "正在查找…";
                try
                {
                    if (reset && word != "") await Task.Delay(180, token);
                    if (version != revision) return;
                    int offset = skip;
                    var results = await Task.Run(() => box.Search(word, scope, kind, 61, offset), token);
                    if (token.IsCancellationRequested || version != revision) return;
                    foreach (var item in results.Take(60))
                    {
                        string name = scope == null ? Display(item.Peer) : box.SenderName(item);
                        string summary = (scope == null ? box.Summary(item) : item.Preview) ?? "";
                        if (!string.IsNullOrWhiteSpace(item.Description)) summary += " " + item.Description;
                        if (word.Length > 0)
                        {
                            int found = summary.IndexOf(word, StringComparison.OrdinalIgnoreCase);
                            if (found > 8) summary = "…" + summary.Substring(found - 6);
                        }
                        if (summary.Length > 180) summary = summary.Substring(0, 180) + "…";
                        var contact = box.FindContact(scope == null || item.Sender == null ? item.Peer : item.Sender);
                        var row = new ChatRow(item.Peer, name, summary, 0, item.CreatedAt) { Avatar = contact?.SmallAvatarUrl };
                        hits.Add(row, item);
                        list.Items.Add(row);
                    }
                    skip += Math.Min(60, results.Count);
                    more.Visibility = Show(results.Count > 60);
                    info.Text = skip == 0 ? "本机记录中没有匹配的消息" :
                        "本机记录 · " + skip + (results.Count > 60 ? "+" : "") + " 条，点击定位到原消息";
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!token.IsCancellationRequested) info.Text = Error(ex); }
            };
            list.ItemClick += (s, args) =>
            {
                ChatMessage match;
                if (!token.IsCancellationRequested && hits.TryGetValue((ChatRow)args.ClickedItem, out match))
                    OpenThread(match.Peer, match.ServerId);
            };
            input.TextChanged += async (s, args) => await update(true);
            filter.SelectionChanged += async (s, args) => await update(true);
            input.Loaded += (s, args) => { if (!token.IsCancellationRequested) { input.Focus(FocusState.Programmatic); input.SelectAll(); } };
            RunSearch(update);
        }

        private static async void RunSearch(Func<bool, Task> update) => await update(true);
    }
}
