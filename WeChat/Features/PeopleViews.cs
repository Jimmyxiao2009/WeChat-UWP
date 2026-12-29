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
        private void NewPeople_Click(object sender, RoutedEventArgs e) => NewPeople();

        private void NewPeople()
        {
            var view = new OperationView(this, "新的朋友");
            var query = new TextBox { Style = (Style)Resources["CenteredField"], PlaceholderText = "输入微信号或手机号", MaxLength = 128 };
            view.Add(query);
            view.Button("在线查找", () =>
            {
                string term = query.Text.Trim();
                if (term.Length == 0) { view.Result("请先输入微信号或手机号"); return; }
                view.Load(ct => client.FindPersonAsync(term, ct), target => VerifyFriend(target, term));
            }, true);
            view.Note("最近收到的好友申请");
            var seen = new HashSet<string>();
            foreach (var message in client.Mail.History("fmessage", 0, 200))
            {
                var target = client.Invitation(message);
                if (target == null || client.Mail.FindContact(target.User)?.OrdinaryFriend == true || !seen.Add(target.User)) continue;
                view.Button(ShortLabel(target.Name ?? target.User, 16) + " · " + ShortLabel(target.Greeting, 12),
                    () => VerifyFriend(target, null));
            }
            if (seen.Count == 0) view.Note("本机暂无待处理的好友申请");
        }

        private void VerifyFriend(FriendRequest target, string query)
        {
            var view = new OperationView(this, query == null ? "好友申请" : "搜索结果", NewPeople, target.Invitation);
            if (query != null) view.Note("查找 · " + query);
            view.Text(target.Name ?? target.User);
            if (target.Name != null && !target.User.EndsWith("@stranger", StringComparison.Ordinal)) view.Note(target.User);
            if (client.Mail.FindContact(target.User)?.OrdinaryFriend == true)
            {
                view.Button("查看好友资料", () => ShowProfile(target.User, null, NewPeople));
                return;
            }
            var input = new TextBox { Style = (Style)Resources["CenteredField"], PlaceholderText = "填写验证信息", MaxLength = 256 };
            if (string.IsNullOrEmpty(target.Ticket)) { view.Note("未返回申请凭据，无法添加这位用户"); return; }
            if (query == null) view.Text(target.Greeting);
            else view.Add(input);
            string action = query == null ? "接受申请" : "发送好友申请";
            view.Button(action, () =>
            {
                string text = input.Text;
                view.Submit(action, action + " · " + (target.Name ?? target.User) + (text.Length > 0 ? "\n" + text : ""),
                    ct => client.VerifyPersonAsync(target, text, ct), () => view.Result("微信已接受请求，请留意后续通讯录同步。"));
            }, true);
        }

        private void RemoveFriend(Contact person, Action back)
        {
            var view = new OperationView(this, "删除好友", back);
            view.Text(person.DisplayName);
            view.Note("这会修改微信通讯录。不会主动清除本机聊天记录。");
            view.Button("删除好友", () => view.Submit("删除好友", "确认从微信通讯录删除「" +
                person.DisplayName + "」？恢复好友关系需要重新申请。", ct => client.DeleteFriendAsync(person.Id, ct),
                () => view.Result("微信已确认删除请求，通讯录将在同步后刷新。")));
        }

        private void PersonalEdit(Contact person, Action back)
        {
            var view = new OperationView(this, "编辑个人资料", back);
            view.Button("选择新头像", () => ChooseAvatar(view, back));
            Action<int, string, string> field = (code, title, old) =>
            {
                view.Note(title);
                var box = new TextBox { Text = old ?? "", AcceptsReturn = code == 2, TextWrapping = TextWrapping.Wrap,
                    MaxLength = code == 1 ? 64 : code == 2 ? 60 : 16 };
                view.Add(box);
                view.Button("更新" + title, () =>
                {
                    string text = box.Text.Trim().Replace("\r\n", "\n").Replace('\r', '\n');
                    view.Submit("更新" + title, text.Length == 0 ? "清空" + title + "？" : "改为「" + text + "」？",
                        ct => client.SetPersonalFieldAsync(code, text, ct), back);
                });
            };
            field(1, "昵称", person?.Nickname);
            field(2, "个性签名", person?.Signature);
            field(3, "拍一拍后缀", "");
        }

        private async void ChooseAvatar(OperationView view, Action back)
        {
            if (picking) return;
            picking = true;
            featureBusy++;
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                foreach (var extension in new[] { ".jpg", ".jpeg", ".png", ".bmp" }) picker.FileTypeFilter.Add(extension);
                var file = await picker.PickSingleFileAsync();
                if (file == null || view.Token.IsCancellationRequested) return;
                var bytes = await AttachmentBytes(file);
                var photo = await Task.Run(() => PhotoTools.Prepare(bytes), view.Token);
                var preview = await PhotoTools.Preview(photo.Standard, 512);
                if (view.Token.IsCancellationRequested) return;
                var review = new OperationView(this, "更换头像", back);
                review.Add(new Image { Source = preview, Height = 224, Stretch = Windows.UI.Xaml.Media.Stretch.Uniform });
                review.Note("将上传预览所示的 JPEG 图片。方形照片的显示效果更好。");
                review.Button("更换头像", () => review.Submit("更换头像", "将此照片设为微信头像？",
                    ct => client.UploadAvatarAsync(photo.Standard, ct), back), true);
            }
            catch (Exception ex) { if (!view.Token.IsCancellationRequested) view.Result(Error(ex)); }
            finally { picking = false; featureBusy--; }
        }

        private void ProfilePicture(string id, bool code, Action back)
        {
            var view = new OperationView(this, code ? "二维码" : "头像", back);
            view.Load(async ct =>
            {
                if (code) return await client.ProfileCodeAsync(id, ct);
                var result = await client.AvatarsAsync(new[] { id }, ct);
                Proto.Require(result.ContainsKey(id), "未取得头像");
                return result[id];
            }, bytes => DisplayProfileImage(view, bytes, code));
        }

        private async void DisplayProfileImage(OperationView view, byte[] data, bool code)
        {
            try
            {
                var image = await PhotoTools.Preview(data, 1024);
                if (view.Token.IsCancellationRequested) return;
                view.Add(new Image { Source = image, MaxHeight = 480, Stretch = Windows.UI.Xaml.Media.Stretch.Uniform });
                if (code) view.Note("请仅向信任的人展示此二维码。");
            }
            catch (Exception ex) { if (!view.Token.IsCancellationRequested) view.Result(Error(ex)); }
        }
    }
}
