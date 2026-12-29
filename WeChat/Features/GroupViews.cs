using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WeChat.Core;

namespace WeChat
{
    public sealed partial class MainPage
    {
        private void Groups_Click(object sender, RoutedEventArgs e) => GroupDirectory();

        private void GroupDirectory()
        {
            var view = new OperationView(this, "群聊");
            view.Button("发起群聊", () => MemberPicker(null, false, GroupDirectory), true);
            view.Button("同步微信上的群聊", () => view.Load(ct => client.GroupsAsync(ct), groups =>
            {
                view.Clear();
                view.Note("本次同步返回 " + groups.Length + " 个群聊");
                ShowDirectory(view, groups);
            }));
            view.Note("本机群聊");
            ShowDirectory(view, client.Mail.Contacts().Where(c => AccountClient.IsRoom(c.Id)).ToArray());
        }

        private void ShowDirectory(OperationView view, Contact[] groups)
        {
            var list = new ListView { Height = 340, SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true };
            var filter = new TextBox { Style = (Style)Resources["CenteredField"], PlaceholderText = "搜索群聊", MaxLength = 128 };
            Action update = () => list.ItemsSource = groups.Where(g => g.DisplayName.IndexOf(filter.Text.Trim(),
                StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
            list.DisplayMemberPath = "DisplayName";
            list.ItemClick += (s, e) => ShowProfile(((Contact)e.ClickedItem).Id, null, GroupDirectory);
            filter.TextChanged += (s, e) => update();
            update();
            view.Add(filter);
            view.Add(list);
        }

        private void PinGroupMessage(ChatMessage message)
        {
            var view = new OperationView(this, "置顶群消息", source: message);
            view.Text(ShortLabel(message.Preview, 128));
            view.Button("置顶群消息", () => view.Submit("置顶", "将这条消息置顶给「" + Display(message.Peer) +
                "」全体群成员？", ct => client.PinMessageAsync(message.Peer, message.ServerId, message, ct)));
        }

        private void GroupDetails(string id, Action back)
        {
            var view = new OperationView(this, "群公告与置顶消息", back);
            view.Load(ct => client.RoomInfoAsync(id, ct), info =>
            {
                view.Note("群公告" + (info.Published == 0 ? "" : " · " + LocalStamp(info.Published)));
                view.Text(string.IsNullOrWhiteSpace(info.Announcement) ? "暂无公告" : info.Announcement);
                view.Button("编辑公告", () => EditRoom(id, 993, "群公告", info.Announcement, back));
                view.Note("置顶消息 · " + info.Pins.Count);
                foreach (var pin in info.Pins)
                {
                    view.Text(string.IsNullOrEmpty(pin.Value) ? "群消息" : pin.Value);
                    if (client.Mail.Position(id, pin.Key) >= 0)
                        view.Button("定位原消息", () => OpenThread(id, pin.Key));
                    view.Button("取消置顶", () => view.Submit("取消置顶", "对所有群成员取消这条置顶消息？",
                        ct => client.PinMessageAsync(id, pin.Key, null, ct), () => GroupDetails(id, back)));
                }
            });
        }

        private void ManageRoom(string id, Action back)
        {
            var view = new OperationView(this, "群管理", back);
            var room = client.Mail.FindRoom(id);
            view.Button("邀请好友", () => MemberPicker(id, false, back));
            if (room?.Owner == client.Mail.Account)
                view.Button("移出群成员", () => MemberPicker(id, true, back));
            view.Button("修改群名", () => EditRoom(id, 27, "群名", client.Mail.FindContact(id)?.Nickname, back));
            view.Button("我在本群的昵称", () => EditRoom(id, 48, "群昵称", "", back));
            view.Note("操作是否允许由微信根据当前群权限决定。");
        }

        private void EditRoom(string id, int field, string label, string current, Action back)
        {
            var view = new OperationView(this, label, back);
            var box = new TextBox { MaxLength = field == 993 ? 2000 : 128, Text = current ?? "",
                AcceptsReturn = field == 993, TextWrapping = TextWrapping.Wrap, MinHeight = field == 993 ? 120 : 44 };
            view.Add(box);
            view.Button("保存", () =>
            {
                string text = box.Text.Trim().Replace("\r\n", "\n").Replace('\r', '\n');
                view.Submit("保存" + label, "在「" + Display(id) + "」更新" + label + "？群成员均可看到。\n" + ShortLabel(text, 80),
                    ct => client.UpdateRoomAsync(id, field, text, ct), back);
            }, true);
        }

        private void MemberPicker(string id, bool remove, Action back)
        {
            string action = id == null ? "发起群聊" : remove ? "移出群成员" : "邀请好友";
            var view = new OperationView(this, action, back);
            var room = id == null ? null : client.Mail.FindRoom(id);
            if (id != null && room == null) { view.Note("请先刷新群成员"); return; }
            var options = new Dictionary<string, string>();
            if (remove)
            {
                foreach (string key in room.Members.Keys)
                    if (key != client.Mail.Account && !key.Contains("@"))
                        options[key] = client.Mail.MemberLabel(room, key) ?? "群成员";
            }
            else
                foreach (var c in client.Mail.Contacts())
                    if (c.OrdinaryFriend && c.Id != client.Mail.Account && room?.Members.ContainsKey(c.Id) != true)
                        options[c.Id] = c.DisplayName;
            var title = new TextBox { Style = (Style)Resources["CenteredField"], PlaceholderText = "群名（选填）", MaxLength = 128 };
            if (id == null) view.Add(title);
            var filter = new TextBox { Style = (Style)Resources["CenteredField"], PlaceholderText = "搜索成员", MaxLength = 128 };
            view.Add(filter);
            var selection = new HashSet<string>();
            var submit = CommandButton(action, () =>
            {
                string name = title.Text.Trim(), destination = id, names = string.Join("、", selection.Select(k => options[k]));
                string[] chosen = selection.ToArray();
                view.Submit(action, (id == null ? name : Display(id)) + "\n" + action + " · " + names,
                    async ct => { destination = await client.ChangeMembersAsync(id, remove, chosen, name, ct); },
                    () => ShowProfile(destination, null, back));
            }, true);
            view.Add(submit);
            var rows = new StackPanel();
            Action update = () =>
            {
                submit.IsEnabled = selection.Count >= (id == null ? 2 : 1) && selection.Count <= 40;
                submit.Content = action + " (" + selection.Count + "/40)";
            };
            Action draw = () =>
            {
                rows.Children.Clear();
                foreach (var pair in options.Where(k => k.Value.IndexOf(filter.Text.Trim(), StringComparison.OrdinalIgnoreCase) >= 0).Take(100))
                {
                    var box = new CheckBox { Content = ShortLabel(pair.Value, 24), IsChecked = selection.Contains(pair.Key) };
                    box.Click += (s, e) =>
                    {
                        if (box.IsChecked == true) selection.Add(pair.Key);
                        else selection.Remove(pair.Key);
                        update();
                    };
                    rows.Children.Add(box);
                }
            };
            view.Note("显示前 100 个匹配结果，搜索时保留勾选。");
            view.Add(rows);
            filter.TextChanged += (s, e) => draw();
            update();
            draw();
        }
    }
}
