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
        private Grid CardHeading(string name, string address, string alias = null)
        {
            if (string.IsNullOrWhiteSpace(name)) name = "微信用户";
            var row = new Grid { MinWidth = 146 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var avatar = new Grid { Width = 42, Height = 42, HorizontalAlignment = HorizontalAlignment.Left,
                Background = Brush(218, 239, 229) };
            var letter = LabelText(ChatRow.First(name), 20);
            letter.HorizontalAlignment = HorizontalAlignment.Center;
            letter.VerticalAlignment = VerticalAlignment.Center;
            avatar.Children.Add(letter);
            if (!string.IsNullOrEmpty(address))
            {
                var image = new Image { Stretch = Windows.UI.Xaml.Media.Stretch.UniformToFill };
                avatar.Children.Add(image);
                SetAvatar(image, address);
            }
            row.Children.Add(avatar);
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var nickname = LabelText(name, 16);
            nickname.MaxLines = 2;
            nickname.TextTrimming = TextTrimming.CharacterEllipsis;
            info.Children.Add(nickname);
            if (!string.IsNullOrWhiteSpace(alias)) info.Children.Add(LabelText("微信号   " + alias, 13, true));
            Grid.SetColumn(info, 1);
            row.Children.Add(info);
            return row;
        }

        private void ChooseCard()
        {
            if (sending || peer == null || !client.CanShareCard(peer) || lifetime.IsCancellationRequested) return;
            var root = new Grid { Background = Brush(255, 255, 255) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var search = new TextBox { Style = (Style)Resources["CenteredField"], PlaceholderText = "搜索好友昵称、备注或微信号", Margin = new Thickness(12) };
            var contacts = new ListView { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true,
                ItemTemplate = (DataTemplate)Resources["Thread"], ItemContainerStyle = (Style)Resources["ThreadItem"] };
            var hint = LabelText("", 13, true);
            hint.Margin = new Thickness(14, 6, 14, 12);
            root.Children.Add(search);
            Grid.SetRow(contacts,1);
            root.Children.Add(contacts);
            Grid.SetRow(hint,2);
            root.Children.Add(hint);
            var token = ShowDetail("选择名片", root);
            var box = client.Mail;
            var choices = box.Contacts().Where(c => c.OrdinaryFriend && c.Id != box.Account &&
                c.Blocked == false && !string.IsNullOrWhiteSpace(c.Nickname)).ToList();
            Action filter = () =>
            {
                var query = search.Text.Trim();
                contacts.ItemsSource = choices.Where(c => new[] { c.Nickname, c.Remark, c.Alias }.Any(t =>
                    t != null && t.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0))
                    .Select(c => new ChatRow(c.Id, c.DisplayName, c.Nickname != c.DisplayName ? c.Nickname :
                        c.Alias ?? "", 0) { Avatar = c.SmallAvatarUrl ?? c.LargeAvatarUrl }).ToList();
                hint.Text = contacts.Items.Count == 0 ? "未找到好友。可在“我”中同步联系人。" :
                    "选中后预览名片，好友备注仅自己可见。";
            };
            filter();
            search.TextChanged += (s,e) => filter();
            contacts.ItemClick += (s,e) =>
            {
                if (!token.IsCancellationRequested) PreviewCard(((ChatRow)e.ClickedItem).Id);
            };
        }

        private async void PreviewCard(string id)
        {
            if (sending || peer == null || lifetime.IsCancellationRequested) return;
            var account = client;
            var destination = peer;
            var panel = new StackPanel { Margin = new Thickness(14, 14, 14, 24), MaxWidth = 560 };
            var ct = ShowDetail("发送名片", new ScrollViewer { Content = panel }, ChooseCard);
            panel.Children.Add(LabelText("发给    " + Display(destination), 18));
            var hint = LabelText("正在读取好友资料…", 14, true);
            panel.Children.Add(hint);
            featureBusy++;
            try
            {
                var card = await Task.Run(() => account.PrepareCardAsync(destination, id, ct), ct);
                if (ct.IsCancellationRequested || peer != destination) return;
                var preview = new Border { Background = Brush(255,255,255), Padding = new Thickness(14),
                    Margin = new Thickness(0, 12, 0, 6), Child = CardHeading(card.Nickname, card.Avatar, card.Alias) };
                panel.Children.Insert(1,preview);
                hint.Text = "接收方可通过名片查看这个微信账号。你的备注不会发送。";
                var send = CommandButton("发送名片", () => CommitCard(card,ct), true);
                send.Margin = new Thickness(0, 16, 0, 4);
                panel.Children.Add(send);
                panel.Children.Add(CommandButton("重新选择", ChooseCard));
                panel.Children.Add(CommandButton("取消", () => CloseDetail()));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested) hint.Text = Error(ex) + "，请返回重新选择。";
            }
            finally { featureBusy--; }
        }

        private async void CommitCard(ContactCard card, CancellationToken visible)
        {
            if (sending || visible.IsCancellationRequested || peer != card.Destination || lifetime.IsCancellationRequested) return;
            var account = client;
            var ct = lifetime.Token;
            var recipient = peer;
            SetSending(true);
            CloseDetail();
            SendStatus.Text = "正在核对并发送名片…";
            try
            {
                await Task.Run(() => account.SendCardAsync(card, recipient, ct), ct);
                if (ct.IsCancellationRequested) return;
                SendStatus.Text = "";
                await Sent();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested) SendStatus.Text = Error(ex) + "，请先核实是否发出。";
            }
            finally { SetSending(false); }
        }
    }
}
