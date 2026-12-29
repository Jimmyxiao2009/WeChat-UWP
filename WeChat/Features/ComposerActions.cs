using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WeChat.Core;
using WeChat.Protocol;
using Windows.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
namespace WeChat
{
    public sealed partial class MainPage
    {
        private ChatMessage replyTo;
        private readonly Dictionary<string, string> mentions = new Dictionary<string, string>();
        private void ClearComposition()
        {
            mentions.Clear();
            replyTo = null;
            ReplyText.Text = "";
            ReplyBar.Visibility = Visibility.Collapsed;
        }

        private void CancelReply_Click(object sender, RoutedEventArgs e) => ClearComposition();

        private void ShowComposition()
        {
            var parts = new List<string>();
            if (mentions.Count != 0) parts.Add("提醒 " + string.Join("、", mentions.Values));
            if (replyTo != null) parts.Add("引用 " + client.Mail.SenderName(replyTo) + "  " + replyTo.Preview);
            ReplyText.Text = string.Join("  ·  ", parts).Replace('\r', ' ').Replace('\n', ' ');
            ReplyBar.Visibility = Show(parts.Count > 0);
            Draft.Focus(FocusState.Programmatic);
        }

        private void AddMention(string id, string label)
        {
            var room = client.Mail.FindRoom(peer);
            if (room == null || !room.Members.ContainsKey(id) || id == client.Mail.Account) return;
            mentions[id] = label;
            ShowComposition();
        }

        private void Tools_Click(object sender, RoutedEventArgs e)
        {
            if (peer == null || sending || Modal) return;
            ComposerMenu().ShowAt(MoreTools);
        }

        private MenuFlyout ComposerMenu()
        {
            var menu = new MenuFlyout();
            MenuItem(menu, "图片", () => PickAttachment(true));
            MenuItem(menu, "视频", PickVideos);
            MenuItem(menu, "文件", () => PickAttachment(false));
            MenuItem(menu, "表情", Emoji);
            if (client.CanShareCard(peer)) MenuItem(menu, "名片", ChooseCard);
            if (ChatMessage.Group(peer))
                MenuItem(menu, "@ 群成员", () =>
                {
                    var room = client.Mail.FindRoom(peer);
                    if (room != null) ShowMembers(room, null);
                    else ShowProfile(peer);
                });
            return menu;
        }

        private void Emoticons_Click(object sender, RoutedEventArgs args)
        {
            if (!Modal && !sending && peer != null) Emoji();
        }

        private GridView CharacterGrid(int pos, int len)
        {
            var panel = new GridView { IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None,
                Padding = new Thickness(10), Background = Brush(255, 255, 255) };
            foreach (var symbol in "😀 😃 😄 😁 😆 😅 😂 😊 😍 😘 😋 😜 😎 😏 😳 😌 😔 😢 😭 😱 😓 😡 😴 😷 🙏 👋 👍 👎 👏 💪 👌 ✌ 🎉 🎁 🎂 💐 🌹 🌻 ☕ 🍉 🍔 🌞 🌙 ⭐ ❤ 💕 💔 ✨ 💬 🚲 🚀 🐱 🐶 🐼".Split(' '))
                panel.Items.Add(new TextBlock { Text = symbol, FontSize = 27, Margin = new Thickness(9) });
            panel.ItemClick += (s, args) =>
            {
                var emoji = ((TextBlock)args.ClickedItem).Text;
                CloseDetail();
                if (pos + len > Draft.Text.Length || Draft.Text.Length - len + emoji.Length > Draft.MaxLength) return;
                Draft.Text = Draft.Text.Remove(pos, len).Insert(pos, emoji);
                Draft.SelectionStart = pos + emoji.Length;
                Draft.Focus(FocusState.Programmatic);
            };
            return panel;
        }

        private void Draft_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != Windows.System.VirtualKey.Enter || EnterSends.IsChecked != true ||
                (Window.Current.CoreWindow.GetKeyState(Windows.System.VirtualKey.Shift) &
                    Windows.UI.Core.CoreVirtualKeyStates.Down) != 0) return;
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) Send_Click(null, null);
        }

        private void SetSending(bool active)
        {
            sending = active;
            Draft.IsEnabled = Send.IsEnabled = MoreTools.IsEnabled = Emoticons.IsEnabled = Microphone.IsEnabled = !active && !Modal;
            Action.IsEnabled = DetailAction.IsEnabled = !active;
        }

        private static OutgoingMessage PlainText(string destination, string body)
        {
            return OutgoingMessage.Text(destination, body, (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                OutgoingMessage.ComputeClientId(Guid.NewGuid().ToByteArray()));
        }

        private async void Send_Click(object sender, RoutedEventArgs args)
        {
            if (sending || Modal || peer == null || string.IsNullOrWhiteSpace(Draft.Text) || lifetime.IsCancellationRequested) return;
            var ct = lifetime.Token;
            SetSending(true);
            SendStatus.Text = "正在发送…";
            try
            {
                var message = PlainText(peer, Draft.Text);
                if (mentions.Count > 0)
                {
                    var room = client.Mail.FindRoom(peer);
                    if (room == null || !room.Members.ContainsKey(client.Mail.Account) || mentions.Keys.Any(id => !room.Members.ContainsKey(id)))
                    {
                        SendStatus.Text = "请刷新群成员后重新选择提醒对象。";
                        return;
                    }
                    message = OutgoingMessage.Mention(room, client.Mail.Account, Draft.Text, message.CreatedAt, message.ClientId,
                        mentions.Keys.ToArray());
                }
                if (replyTo != null)
                {
                    if (!client.Mail.Available(replyTo)) { SendStatus.Text = "原消息已改变，请重新选择引用。"; return; }
                    await Task.Run(() => client.QuoteAsync(replyTo, message, ct));
                }
                else
                {
                    var receipt = await Task.Run(() => client.SendAsync(message, ct));
                    TraceLog.Write("send outer=" + receipt.OuterCode + " item=" + receipt.ItemCode +
                        " matched=" + receipt.Matches + " accepted=" + receipt.Accepted);
                    if (!receipt.Accepted) { SendStatus.Text = "未获得成功回执，请核实后再试。"; return; }
                }
                Draft.Text = SendStatus.Text = "";
                drafts.Remove(peer);
                ClearComposition();
                await Sent();
            }
            catch (Exception ex) { SendStatus.Text = Error(ex) + "，请先核实是否发出。"; }
            finally { SetSending(false); }
        }

        private async Task Sent()
        {
            if (inHistory) SetHistoryPage(0);
            else RenderChat();
            ToBottom();
            await SaveLocal();
        }

        private void MessageEvents(Border border, Grid avatar, ChatMessage message)
        {
            avatar.Tapped += (s, args) =>
            {
                if (sending || Modal) return;
                args.Handled = true;
                ShowProfile(message.Sender, !message.Outgoing && ChatMessage.Group(message.Peer) ? message.Peer : null);
            };
            avatar.Holding += (s, args) =>
            {
                if (args.HoldingState != Windows.UI.Input.HoldingState.Started || sending || Modal ||
                    message.Outgoing || !ChatMessage.Group(message.Peer)) return;
                args.Handled = true;
                AddMention(message.Sender, client.Mail.SenderName(message));
            };
            border.RightTapped += (s, args) =>
            {
                if (args.PointerDeviceType == Windows.Devices.Input.PointerDeviceType.Touch) return;
                args.Handled = true;
                MessageMenu(border, message);
            };
            border.Holding += (s, args) =>
            {
                if (args.HoldingState != Windows.UI.Input.HoldingState.Started) return;
                args.Handled = true;
                MessageMenu(border, message);
            };
            border.Tapped += (s, args) =>
            {
                if (Modal || sending || message.Card == null || !client.Mail.Available(message)) return;
                args.Handled = true;
                OpenCard(message);
            };
            border.DoubleTapped += (s, args) =>
            {
                if (message.Type == 1 && !Modal && !sending)
                {
                    var text = LabelText(message.Body, 24);
                    text.Margin = new Thickness(18, 28, 18, 18);
                    text.IsTextSelectionEnabled = true;
                    ShowDetail("消息", new ScrollViewer { Content = text }, null, "复制", () => CopyText(message.Body), message);
                }
            };
        }

        private void MessageMenu(FrameworkElement element, ChatMessage message)
        {
            if (sending || Modal || !client.Mail.Available(message)) return;
            var menu = new MenuFlyout();
            if (message.Type == 37 || message.Type == 65) MenuItem(menu, "新的朋友", NewPeople);
            if (message.Card != null) MenuItem(menu, "打开", () => OpenCard(message));
            if (message.IsSticker && MediaRef.Hex32(message.Card?.Primary?.Md5))
                MenuItem(menu, "添加到表情", () => SaveReceivedSticker(message));
            MenuItem(menu, "复制", () => CopyText(message.Type == 1 ? message.Body : message.Card?.Link?.AbsoluteUri ??
                message.Card?.Transcript ?? message.Preview));
            if (AccountClient.CanQuote(message))
                MenuItem(menu, "引用", () => { replyTo = message; ShowComposition(); });
            if (message.Type == 1 || message.Type == 3 || message.IsSticker || message.Subtype == 6 || message.Card?.Link != null)
                MenuItem(menu, "转发", () => ChooseRecipient(message));
            if (message.Type == 3 || message.Type == 43 || message.IsSticker || message.Subtype == 6)
                MenuItem(menu, "另存为", () => DownloadMedia(message, true, message.Card.Original?.Valid == true));
            if (!message.Outgoing && ChatMessage.Group(message.Peer))
                MenuItem(menu, "@ 这位群成员", () => AddMention(message.Sender, client.Mail.SenderName(message)));
            if (message.Type == 1 || message.Type == 3 && message.Card?.Primary?.Valid == true)
                MenuItem(menu, "收藏", () => FavoriteComposer(message));
            if (message.Type == 1) MenuItem(menu, "翻译", () => Translation(message));
            if (message.Type == 34) MenuItem(menu, "转文字", () => Transcription(message));
            if (message.Type != 10000) MenuItem(menu, "提醒我", () => ScheduleReminder(message));
            if (AccountClient.IsRoom(message.Peer) && message.Type > 0 && message.Type < 10000)
                MenuItem(menu, "置顶群消息", () => PinGroupMessage(message));
            if (client.CanPat(message)) MenuItem(menu, "拍一拍", () => Pat(message));
            if (client.CanRecall(message)) MenuItem(menu, "批量撤回", () => RecallSelection(message));
            if (client.CanRecall(message)) MenuItem(menu, "撤回", () => RecallMessage(message));
            menu.ShowAt(element);
        }

        private void CopyText(string value, TextBlock status = null)
        {
            status = status ?? SendStatus;
            try
            {
                var data = new DataPackage();
                data.SetText(value);
                Clipboard.SetContent(data);
                status.Text = "已复制";
            }
            catch (Exception) { status.Text = "无法访问剪贴板"; }
            status.Visibility = Visibility.Visible;
        }

        private async void RecallMessage(ChatMessage message)
        {
            if (sending || !client.CanRecall(message)) return;
            SetSending(true);
            try
            {
                if (!await Confirm("撤回消息", "撤回发给“" + Display(message.Peer) + "”的这条消息？", "撤回")) return;
                SendStatus.Text = "正在撤回…";
                var token = lifetime.Token;
                await Task.Run(() => client.RecallAsync(message, token), token);
                SendStatus.Text = "";
                RenderChat();
                await SaveLocal();
            }
            catch (Exception ex) { SendStatus.Text = "撤回未确认 · " + Error(ex); }
            finally { SetSending(false); }
        }

        private void ChooseRecipient(ChatMessage message)
        {
            var grid = new Grid { Background = Brush(255,255,255) };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition());
            var field = new TextBox { Style = (Style)Resources["CenteredField"], PlaceholderText = "按名称选择会话或联系人", Margin = new Thickness(12) };
            var list = new ListView { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true,
                ItemTemplate = (DataTemplate)Resources["Thread"], ItemContainerStyle = (Style)Resources["ThreadItem"] };
            grid.Children.Add(field);
            Grid.SetRow(list, 1);
            grid.Children.Add(list);
            var token = ShowDetail("转发给", grid, message: message);
            var box = client.Mail;
            var contacts = new[] { Helper }.Concat(box.Conversations().Select(c => c.Peer)).Concat(box.Contacts().Select(c => c.Id))
                .Distinct().Where(id => id != box.Account && ((int)PeerClassifier.Classify(id, box.FindContact(id)) <= 1))
                .Select(id => new ChatRow(id, Display(id), ChatMessage.Group(id) ? "群聊" : id == Helper ? "" : "联系人", 0)
                    { Avatar = box.FindContact(id)?.SmallAvatarUrl }).ToList();
            list.ItemsSource = contacts;
            field.TextChanged += (s, e) => list.ItemsSource = contacts.Where(x =>
                x.Name.IndexOf(field.Text.Trim(), StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            list.ItemClick += async (s, args) =>
            {
                if (sending || token.IsCancellationRequested || !box.Available(message)) return;
                var row = (ChatRow)args.ClickedItem;
                SetSending(true);
                try
                {
                    string text = message.Type == 1 ? message.Body : message.Card?.Link?.AbsoluteUri;
                    if (message.Type == 3 || message.IsSticker || message.Subtype == 6) text = null;
                    var summary = MessageCard.Clean(text ?? message.Preview, 180) ?? message.Preview;
                    if (text != null && message.Type != 1)
                        summary = (message.Card.Title ?? "链接") + "\n" + text;
                    if (!await Confirm("转发给“" + row.Name + "”", summary, "发送") || token.IsCancellationRequested) return;
                    if (!box.Available(message)) return;
                    CloseDetail();
                    var ct = lifetime.Token;
                    SendStatus.Text = "正在转发…";
                    if (text != null && message.Type != 1)
                        await Task.Run(() => client.ShareAsync(PlainText(row.Id, text), message.Card.Title, null, ct));
                    else if (text != null)
                    {
                        var response = await Task.Run(() => client.SendAsync(PlainText(row.Id, text), ct));
                        Proto.Require(response.Accepted, "未收到转发回执");
                    }
                    else if (message.IsSticker) await ForwardSticker(row.Id, message, ct);
                    else await ForwardAttachment(row.Id, message, ct);
                    SendStatus.Text = "已转发给 " + row.Name;
                    RenderChat();
                    await SaveLocal();
                }
                catch (Exception ex) { SendStatus.Text = Error(ex) + "，请先核实是否已转发。"; }
                finally { SetSending(false); }
            };
        }
    }
}
