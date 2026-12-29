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
        private bool settingBusy;
        private readonly HashSet<string> pendingNames = new HashSet<string>();
        private readonly Dictionary<string, DateTime> profileAttempts = new Dictionary<string, DateTime>();
        private bool readingNames;

        // initcontact returns IDs. Resolve only visible incomplete entries, at
        // most two per request, without downloading group rosters in the list.
        private async void AddressBook_Changing(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            var row = args.Item as ChatRow;
            if (row == null || client == null || lifetime == null || row.Id == Helper) return;
            if (args.InRecycleQueue) { pendingNames.Remove(row.Id); return; }
            if (!contacts || peer != null || lifetime.IsCancellationRequested) return;
            var person = client.Mail.FindContact(row.Id);
            if (person != null && (person.HasFlags || PeerClassifier.Classify(row.Id, person) != PeerKind.Personal)
                && person.DisplayName != row.Id) return;
            DateTime retry;
            if (profileAttempts.TryGetValue(row.Id, out retry) && retry > DateTime.UtcNow) return;
            pendingNames.Add(row.Id);
            if (readingNames) return;
            readingNames = true;
            featureBusy++;
            var token = lifetime.Token;
            var account = client;
            try
            {
                while (pendingNames.Count > 0 && contacts && peer == null && !suspended)
                {
                    await Task.Delay(120, token);
                    if (!contacts || peer != null || suspended) break;
                    var batch = pendingNames.Take(2).ToArray();
                    if (batch.Length == 0) break;
                    foreach (var id in batch)
                    {
                        pendingNames.Remove(id);
                        profileAttempts[id] = DateTime.UtcNow.AddMinutes(5);
                    }
                    var found = await Task.Run(() => account.ContactsAsync(batch, token), token);
                    token.ThrowIfCancellationRequested();
                    if (found.Contacts.Count > 0 && contacts && peer == null) Render();
                }
                if (!token.IsCancellationRequested) await SaveLocal();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { TraceLog.Write("contact list lookup=" + CheckFailure(ex)); }
            finally
            {
                pendingNames.Clear();
                readingNames = false;
                featureBusy--;
            }
        }

        private Button ProfileRow(string text, Action execute, string value = null, bool arrow = true, bool danger = false)
        {
            var button = CommandButton(text, execute);
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.BorderThickness = new Thickness(0);
            button.Margin = new Thickness(0, 0, 0, 1);
            button.Padding = new Thickness(14, 4, 12, 4);
            var line = new Grid();
            line.ColumnDefinitions.Add(new ColumnDefinition());
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var label = LabelText(text, 16);
            if (danger) label.Foreground = Brush(182, 44, 43);
            label.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(label);
            if (!string.IsNullOrEmpty(value) || arrow)
            {
                var status = value == null ? (FrameworkElement)new FontIcon { Glyph = "\uE76C",
                    FontSize = 13, Foreground = Brush(113, 132, 124) } : LabelText(value, 14, true);
                status.Margin = new Thickness(8, 0, 0, 0);
                status.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(status, 1);
                line.Children.Add(status);
            }
            button.Content = line;
            button.Tag = text;
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(button, value == null ? text : text + " " + value);
            return button;
        }

        private static TextBlock ProfileSection(string label)
        {
            var text = LabelText(label, 14, true);
            text.Margin = new Thickness(2, 14, 0, 6);
            return text;
        }

        private static Grid ProfileInfo(string key, string value)
        {
            var line = new Grid { Background = Brush(255, 255, 255), Padding = new Thickness(14, 4, 14, 4) };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
            line.ColumnDefinitions.Add(new ColumnDefinition());
            line.Children.Add(LabelText(key, 14, true));
            var text = LabelText(value);
            text.IsTextSelectionEnabled = true;
            Grid.SetColumn(text, 1);
            line.Children.Add(text);
            return line;
        }

        private void ShowProfile(string id, string sourceRoom = null, Action back = null)
        {
            if (client == null || lifetime.IsCancellationRequested || settingBusy || sending) return;
            bool room = ChatMessage.Group(id), mine = id == client.Mail.Account;
            var panel = new StackPanel { Margin = new Thickness(14, 12, 14, 24), MaxWidth = 570 };
            var scroll = new ScrollViewer { Content = panel };
            Action refresh = () => ShowProfile(id, sourceRoom, back);
            var token = ShowDetail(room ? "群聊信息" : mine ? "个人资料" : "详细资料",
                scroll, back, id == Helper ? null : "刷新", id == Helper ? null : refresh);
            var status = LabelText("", 13, true);
            Action draw = () =>
            {
                if (token.IsCancellationRequested) return;
                panel.Children.Clear();
                var person = client.Mail.FindContact(id);
                var roster = room ? client.Mail.FindRoom(id) : null;
                var context = sourceRoom == null ? null : client.Mail.FindRoom(sourceRoom);
                var name = context == null ? Display(id) : client.Mail.MemberLabel(context, id) ?? "群成员";
                if (mine && name == id) name = "我";
                var count = roster?.FullIds?.Count ?? roster?.Members.Count ?? 0;
                var heading = new Grid { Background = Brush(255, 255, 255), Padding = new Thickness(14) };
                heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
                heading.ColumnDefinitions.Add(new ColumnDefinition());
                var photo = new Grid { Width = 64, Height = 64, Background = Brush(211, 237, 225),
                    HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
                var letter = LabelText(ChatRow.First(name), 27);
                letter.VerticalAlignment = VerticalAlignment.Center;
                letter.HorizontalAlignment = HorizontalAlignment.Center;
                photo.Children.Add(letter);
                var avatar = new Image { Stretch = Windows.UI.Xaml.Media.Stretch.UniformToFill };
                var url = person?.LargeAvatarUrl ?? person?.SmallAvatarUrl;
                if (!string.IsNullOrWhiteSpace(url)) SetAvatar(avatar, url);
                photo.Children.Add(avatar);
                heading.Children.Add(photo);
                var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                labels.Children.Add(LabelText(name, 20));
                if (room) labels.Children.Add(LabelText(count > 0 ? count + " 位成员" : "群聊", 14, true));
                if (id == Helper) labels.Children.Add(LabelText("在自己的设备间传送消息和文件", 14, true));
                if (!room && !string.IsNullOrWhiteSpace(person?.Nickname) && name != person.Nickname)
                    labels.Children.Add(LabelText("昵称   " + person.Nickname, 14, true));
                if (!room && !string.IsNullOrWhiteSpace(person?.Alias))
                    labels.Children.Add(LabelText("微信号   " + person.Alias, 14, true));
                Grid.SetColumn(labels, 1);
                heading.Children.Add(labels);
                panel.Children.Add(heading);
                if (person != null && !room)
                {
                    var region = string.Join("  ", new[] { person.Country == "CN" ? "中国" : person.Country,
                        person.Province, person.City }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
                    if (region != "") panel.Children.Add(ProfileInfo("地区", region));
                    if (person.Gender == 1 || person.Gender == 2)
                        panel.Children.Add(ProfileInfo("性别", person.Gender == 1 ? "男" : "女"));
                    if (!string.IsNullOrWhiteSpace(person.Signature))
                        panel.Children.Add(ProfileInfo("个性签名", person.Signature));
                }
                panel.Children.Add(new Border { Height = 10 });
                var kind = PeerClassifier.Classify(id, person);
                if (!mine && person?.OrdinaryFriend == true)
                {
                    if (person.Blocked == true) panel.Children.Add(LabelText("已加入黑名单", 14, true));
                    if (person.Starred == true) labels.Children.Add(LabelText("★ 星标朋友", 13, true));
                    panel.Children.Add(ProfileRow("设置备注", () => EditRemark(person, refresh)));
                }
                if (mine)
                {
                    panel.Children.Add(ProfileRow("编辑个人资料", () => PersonalEdit(person, refresh)));
                    panel.Children.Add(ProfileRow("我的二维码", () => ProfilePicture(id, true, refresh)));
                }
                if (kind == PeerKind.Official || kind == PeerKind.Service || id.StartsWith("gh_", StringComparison.Ordinal) && !id.Contains("@"))
                    panel.Children.Add(ProfileRow("公众号菜单与通知", () => OfficialPage(id, refresh)));
                if (AccountClient.IsRoom(id))
                {
                    panel.Children.Add(ProfileRow("群公告与置顶消息", () => GroupDetails(id, refresh)));
                    panel.Children.Add(ProfileRow("群二维码", () => ProfilePicture(id, true, refresh)));
                    panel.Children.Add(ProfileRow("群管理", () => ManageRoom(id, refresh)));
                }
                if (id != Helper) photo.Tapped += (s, e) => ProfilePicture(id, false, refresh);
                if (mine || kind == PeerKind.Personal && !id.Contains("@") && id != Helper)
                {
                    panel.Children.Add(ProfileRow("朋友圈", () => ShowAlbum(id, refresh)));
                    panel.Children.Add(ProfileRow("置顶朋友圈", () => PinnedAlbum(id, refresh)));
                }
                if (context != null && !mine && sourceRoom == peer && context.Members.ContainsKey(id))
                    panel.Children.Add(CommandButton("@ " + name, () => { CloseDetail(); AddMention(id, name); }, true));
                if (!mine)
                {
                    if (id != peer) panel.Children.Add(CommandButton("发消息", () => OpenThread(id), true));
                    panel.Children.Add(ProfileRow("查找聊天记录", () => SearchMessages(id, "", refresh)));
                }
                if (room && count > 0)
                {
                    panel.Children.Add(ProfileRow("查看群成员", () => ShowMembers(roster, refresh), count + " 人"));
                    if (roster.Owner != null)
                        panel.Children.Add(LabelText("群主    " + (client.Mail.MemberLabel(roster, roster.Owner) ??
                            (roster.Owner == client.Mail.Account ? "我" : "群成员")), 14, true));
                }
                if (!mine && id != Helper && sourceRoom == null && (kind == PeerKind.Group || kind == PeerKind.Personal))
                {
                    panel.Children.Add(ProfileSection("会话设置"));
                    foreach (var option in new[] { ChatSetting.Pin, ChatSetting.Mute, ChatSetting.Fold })
                    {
                        string caption = SettingName(option);
                        bool? value = person?.Setting(option);
                        panel.Children.Add(ProfileRow(caption, () => ChangeSetting(id, option, value != true, token, status, refresh),
                            value == null ? "待确认" : value.Value ? "已开启" : "已关闭"));
                    }
                }
                if (!mine && person?.OrdinaryFriend == true)
                {
                    panel.Children.Add(ProfileSection("朋友设置"));
                    panel.Children.Add(FriendButton(person, FriendOption.Star, status, token, refresh));
                    panel.Children.Add(ProfileRow("朋友权限", () => FriendPermissions(id, refresh)));
                    panel.Children.Add(FriendButton(person, FriendOption.Block, status, token, refresh));
                    panel.Children.Add(ProfileRow("删除好友", () => RemoveFriend(person, refresh), danger: true));
                }
                panel.Children.Add(status);
            };
            draw();
            if (id != Helper) ReadProfile(id, token, status, draw);
        }

        private static string SettingName(ChatSetting setting) =>
            setting == ChatSetting.Pin ? "置顶聊天" : setting == ChatSetting.Mute ? "消息免打扰" : "折叠聊天";

        private async void ReadProfile(string id, CancellationToken token, TextBlock hint, Action draw)
        {
            featureBusy++;
            hint.Text = "正在更新资料…";
            string result = "";
            try
            {
                var person = await Task.Run(() => client.ProfileAsync(id, token), token);
                if (person == null) result = "微信没有返回更多资料。";
                if (!token.IsCancellationRequested) draw();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { result = "资料暂时无法更新 · " + Error(ex); }
            try
            {
                if (id.EndsWith("@chatroom", StringComparison.Ordinal) && !token.IsCancellationRequested &&
                    !loading.Contains(id))
                    await Task.Run(() => client.RoomAsync(id, token: token), token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { result = "群成员无法更新 · " + Error(ex); }
            finally
            {
                featureBusy--;
                if (!token.IsCancellationRequested)
                {
                    hint.Text = result;
                    draw();
                    Render();
                }
            }
        }

        private async void ChangeSetting(string id, ChatSetting setting, bool on, CancellationToken token,
            TextBlock hint, Action refresh)
        {
            if (settingBusy || sending || token.IsCancellationRequested) return;
            settingBusy = true;
            featureBusy++;
            try
            {
                string text = (on ? "开启" : "关闭") + SettingName(setting);
                string note = on && setting == ChatSetting.Fold ? "折叠时会同时取消置顶。" :
                    on && setting == ChatSetting.Pin ? "置顶时会同时展开此会话。" :
                    !on && setting == ChatSetting.Mute ? "关闭免打扰可能同时展开此会话。" : "";
                if (!await Confirm(text, "在微信账号上为“" + Display(id) + "”" + text + "？" + note) ||
                    token.IsCancellationRequested) return;
                hint.Text = "正在更新并核对设置…";
                bool confirmed = await Task.Run(() => client.ChangeSettingAsync(id, setting, on, token), token);
                if (token.IsCancellationRequested) return;
                Render();
                await SaveLocal();
                if (!confirmed) { hint.Text = "微信暂未确认更改，请刷新核对。"; return; }
                settingBusy = false;
                if (!token.IsCancellationRequested) refresh();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { hint.Text = Error(ex) + "，请先刷新核对。"; }
            finally { settingBusy = false; featureBusy--; }
        }

        private void ShowMembers(RoomRoster roster, Action back)
        {
            var container = new Grid { Background = Brush(255,255,255) };
            container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            container.RowDefinitions.Add(new RowDefinition());
            var search = new TextBox { Style = (Style)Resources["CenteredField"], PlaceholderText = "搜索群昵称、备注或昵称", Margin = new Thickness(12) };
            container.Children.Add(search);
            var list = new ListView { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true,
                ItemTemplate = (DataTemplate)Resources["Thread"], ItemContainerStyle = (Style)Resources["ThreadItem"] };
            Grid.SetRow(list, 1);
            container.Children.Add(list);
            var token = ShowDetail("群成员", container, back);
            var box = client.Mail;
            var rows = new List<ChatRow>();
            foreach (var id in roster.FullIds ?? roster.Members.Keys.ToList())
            {
                var person = box.FindContact(id);
                var label = box.MemberLabel(roster, id) ?? (id == box.Account ? "我" : "群成员");
                RoomMember member;
                roster.Members.TryGetValue(id, out member);
                string role = id == roster.Owner ? "群主" : roster.Administrators?.Contains(id) == true ? "管理员" : "";
                var subtitle = string.Join(" · ", new[] { role, member?.RoomName, member?.Nickname, person?.Nickname }
                    .Where(v => !string.IsNullOrWhiteSpace(v) && v != label && !v.StartsWith("wxid_") && v != id).Distinct());
                rows.Add(new ChatRow(id, label, subtitle, 0) { Avatar = person?.SmallAvatarUrl });
            }
            list.ItemsSource = rows;
            search.TextChanged += (s, args) =>
            {
                var q = search.Text.Trim();
                list.ItemsSource = rows.Where(x => x.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    x.Summary.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            };
            list.ItemClick += (s, args) =>
            {
                if (!token.IsCancellationRequested)
                    ShowProfile(((ChatRow)args.ClickedItem).Id, roster.Id, () => ShowMembers(roster, back));
            };
        }
    }
}
