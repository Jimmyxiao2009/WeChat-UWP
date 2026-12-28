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
        private static string FriendLabel(FriendOption option)
        {
            switch (option)
            {
                case FriendOption.Block: return "加入黑名单";
                case FriendOption.Star: return "设为星标朋友";
                case FriendOption.ChatsOnly: return "仅聊天";
                case FriendOption.HideMyPosts: return "不让对方看我的朋友圈";
                case FriendOption.HideTheirPosts: return "不看对方的朋友圈";
                default: throw new ArgumentOutOfRangeException(nameof(option));
            }
        }

        private Button FriendButton(Contact person, FriendOption option, TextBlock hint,
            CancellationToken token, Action refresh)
        {
            bool? currentValue = person.Flag((uint)option);
            bool on = currentValue != true;
            bool block = option == FriendOption.Block;
            string text = on ? FriendLabel(option) :
                block ? "移出黑名单" : option == FriendOption.Star ? "取消星标" : FriendLabel(option);
            string label = block || option == FriendOption.Star ? text : text + "   " + (on ? "已关闭" : "已开启");
            var button = CommandButton(currentValue.HasValue ? label : text + "   待刷新", () =>
            {
                string action = block || option == FriendOption.Star ? text : (on ? "开启" : "关闭") + text;
                string note = block && on ? "加入后将无法正常接收对方的消息。" :
                    block ? "移出后对方可再次与你联系。" :
                    option == FriendOption.ChatsOnly && on ? "双方将仅保留聊天权限。" : "更改会同步到微信账号。";
                ApplyFriendEdit("确认" + action, "为“" + person.DisplayName + "”" + action + "？\n" + note,
                    ct => client.ChangeFriendAsync(person.Id, option, on, ct), token, hint, refresh);
            });
            button.IsEnabled = currentValue.HasValue;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            if (block && on) button.Foreground = Brush(182, 44, 43);
            return button;
        }

        private void FriendPermissions(string id, Action back)
        {
            var person = client.Mail.FindContact(id);
            if (settingBusy || person?.OrdinaryFriend != true) return;
            var panel = new StackPanel { Margin = new Thickness(14, 14, 14, 20), MaxWidth = 560 };
            var token = ShowDetail("朋友权限", new ScrollViewer { Content = panel }, back);
            var hint = LabelText("", 14, true);
            Action reload = () => FriendPermissions(id, back);
            panel.Children.Add(LabelText(person.DisplayName, 21));
            panel.Children.Add(LabelText("权限范围", 14, true));
            panel.Children.Add(FriendButton(person, FriendOption.ChatsOnly, hint, token, reload));
            if (person.Flag((uint)FriendOption.ChatsOnly) == true)
                panel.Children.Add(LabelText("仅聊天已开启。关闭后可以分别设置朋友圈权限。", 13, true));
            else
            {
                panel.Children.Add(LabelText("朋友圈", 14, true));
                panel.Children.Add(FriendButton(person, FriendOption.HideMyPosts, hint, token, reload));
                panel.Children.Add(FriendButton(person, FriendOption.HideTheirPosts, hint, token, reload));
            }
            panel.Children.Add(hint);
        }

        private void EditRemark(Contact person, Action back)
        {
            if (settingBusy || !person.OrdinaryFriend) return;
            var panel = new StackPanel { Margin = new Thickness(16, 18, 16, 24), MaxWidth = 560 };
            var token = ShowDetail("设置备注", new ScrollViewer { Content = panel }, back);
            panel.Children.Add(LabelText(person.Nickname ?? person.DisplayName, 20));
            var field = new TextBox { Text = person.Remark ?? "", MaxLength = 256, PlaceholderText = "输入备注名",
                Margin = new Thickness(0, 16, 0, 6), IsSpellCheckEnabled = false };
            panel.Children.Add(field);
            panel.Children.Add(LabelText("备注名仅自己可见，留空保存可清除。", 13, true));
            var hint = LabelText("", 14, true);
            var save = CommandButton("保存", () =>
            {
                string value = field.Text.Trim();
                if (Proto.Utf8.GetByteCount(value) > 256 || value.Any(char.IsControl))
                { hint.Text = "请缩短备注名或去掉控制字符。"; return; }
                ApplyFriendEdit(value == "" ? "清除备注" : "保存备注",
                    value == "" ? "清除“" + person.DisplayName + "”的备注名？" :
                    "将“" + person.DisplayName + "”的备注名改为“" + value + "”？",
                    ct => client.ChangeRemarkAsync(person.Id, person.Remark, value, ct), token, hint, back);
            }, true);
            save.IsEnabled = false;
            field.TextChanged += (s,e) => save.IsEnabled = field.Text.Trim() != (person.Remark ?? "");
            panel.Children.Add(save);
            panel.Children.Add(hint);
            field.SelectionStart = field.Text.Length;
        }

        private async void ApplyFriendEdit(string title, string note, Func<CancellationToken, Task<bool>> change,
            CancellationToken token, TextBlock hint, Action refresh)
        {
            if (settingBusy || sending || token.IsCancellationRequested) return;
            settingBusy = true;
            featureBusy++;
            try
            {
                if (!await Confirm(title, note) || token.IsCancellationRequested) return;
                DetailBody.IsHitTestVisible = false;
                hint.Text = "正在更新并核对…";
                var success = await Task.Run(() => change(token), token);
                if (token.IsCancellationRequested) return;
                await SaveLocal();
                token.ThrowIfCancellationRequested();
                Render();
                if (!success) { hint.Text = "微信暂未确认更改，请返回资料页刷新核对。"; return; }
                settingBusy = false;
                refresh();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { hint.Text = Error(ex) + "，请刷新核对。"; }
            finally { DetailBody.IsHitTestVisible = true; settingBusy = false; featureBusy--; }
        }

        private void Starred_Click(object sender, RoutedEventArgs args) => FriendList(false);
        private void Blocked_Click(object sender, RoutedEventArgs args) => FriendList(true);

        private void FriendList(bool blocked)
        {
            var users = client.Mail.Contacts().Where(p => p.Id != client.Mail.Account && p.OrdinaryFriend &&
                (blocked ? p.Blocked == true : p.Starred == true)).ToList();
            var list = new ListView { IsItemClickEnabled = true, SelectionMode = ListViewSelectionMode.None,
                ItemTemplate = (DataTemplate)Resources["Thread"], ItemContainerStyle = (Style)Resources["ThreadItem"] };
            foreach (var p in users)
                list.Items.Add(new ChatRow(p.Id, p.DisplayName, p.Nickname == p.DisplayName ? "" : p.Nickname ?? "", 0)
                    { Avatar = p.SmallAvatarUrl ?? p.LargeAvatarUrl });
            var info = LabelText(users.Count == 0 ? "已同步的联系人中暂无匹配项。请在“我”中同步联系人后再看。" :
                "仅列出本机已同步的联系人。", 13, true);
            info.Margin = new Thickness(14, 12, 14, 12);
            list.Footer = info;
            var token = ShowDetail(blocked ? "通讯录黑名单" : "星标朋友", list);
            list.ItemClick += (s,e) =>
            {
                if (!token.IsCancellationRequested) ShowProfile(((ChatRow)e.ClickedItem).Id, null, () => FriendList(blocked));
            };
        }
    }
}
