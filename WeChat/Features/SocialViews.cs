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
        private static ComboBox AudiencePicker() => new ComboBox
        {
            ItemsSource = new[] { "仅自己可见", "所有朋友可见" }, SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 8, 0, 8)
        };

        private void WriteMoment_Click(object sender, RoutedEventArgs e)
        {
            var view = new OperationView(this, "发表文字朋友圈");
            var input = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 140,
                MaxLength = 16384, PlaceholderText = "这一刻的想法…" };
            view.Add(input);
            var audience = AudiencePicker();
            view.Add(audience);
            view.Button("发表", () =>
            {
                string body = input.Text.Trim().Replace("\r\n", "\n").Replace('\r', '\n');
                if (body.Length == 0) { view.Result("请先写点内容"); return; }
                bool onlyMe = audience.SelectedIndex != 1;
                view.Submit("发表", (onlyMe ? "仅自己可见" : "所有朋友可见") + "\n" + ShortLabel(body, 150),
                    ct => client.PublishMomentAsync(body, onlyMe, ct), () =>
                    {
                        view.Result("已发表");
                        view.Button("查看我的朋友圈", () => ShowAlbum(client.Mail.Account, null));
                    });
            }, true);
        }

        private void OwnPost(Moment post, Action back)
        {
            var view = new OperationView(this, "管理朋友圈", back);
            view.Note(LocalStamp(post.Time));
            view.Text(ShortLabel(post.Body, 200));
            Action<string, bool?> add = (caption, pin) => view.Button(caption, () =>
                view.Submit(caption, pin.HasValue ? caption + "这条动态？" : "删除后无法恢复，确认删除这条动态？",
                    ct => client.ChangeOwnPostAsync(post, pin, ct), () =>
                    {
                        if (feed != null) ReadFeed(false);
                        if (back == null) CloseDetail();
                        else back();
                    }));
            add("置顶", true);
            add("取消置顶", false);
            add("删除动态", null);
        }

        private void PinnedAlbum(string id, Action back)
        {
            var view = new OperationView(this, "置顶朋友圈", back);
            view.Load(ct => client.PinnedPostsAsync(id, ct), posts =>
            {
                if (posts.Length == 0) view.Note("暂无可见的置顶动态");
                foreach (var post in posts)
                {
                    view.Note(LocalStamp(post.Time));
                    view.Text(post.Body);
                    if (post.Author == client.Mail.Account)
                        view.Button("管理动态", () => OwnPost(post, () => PinnedAlbum(id, back)));
                }
            });
        }

        private void MomentUpdates_Click(object sender, RoutedEventArgs e)
        {
            var view = new OperationView(this, "朋友圈消息");
            var entries = new StackPanel();
            view.Add(entries);
            MomentNotices previous = null;
            uint through = 0;
            int skipped = 0, changed = 0;
            Action next = null;
            next = () => view.Load(ct => client.MomentChangesAsync(previous, ct), page =>
            {
                if (previous != null) entries.Children.RemoveAt(entries.Children.Count - 1);
                changed += page.Changed;
                skipped += page.Skipped;
                foreach (string line in page.Lines) entries.Children.Add(LabelText(line, 16));
                through = Math.Max(through, page.Through);
                previous = page;
                view.Result("动态更新 " + changed + " 条 · 互动 " + entries.Children.Count + " 条 · 跳过 " + skipped + " 条");
                if (page.More) entries.Children.Add(CommandButton("继续同步", next));
                else if (skipped == 0 && through != 0)
                {
                    page.Through = through;
                    view.Button("同步为已读", () => view.Submit("标为已读", "将截至 " + LocalStamp(through) +
                        " 的朋友圈通知同步为已读？", ct => client.ReadMomentNoticesAsync(page, ct)));
                }
            });
            next();
        }

        private void Status_Click(object sender, RoutedEventArgs e) => PersonalStatuses();

        private void PersonalStatuses()
        {
            var view = new OperationView(this, "我的状态");
            view.Button("设置状态", StatusComposer, true);
            view.Note("最近的状态");
            view.Load(ct => client.StatusHistoryAsync(ct), items =>
            {
                if (items.Length == 0) view.Note("暂无可显示的记录");
                foreach (var row in items)
                {
                    view.Note(LocalStamp(row.Created) + (row.Visibility == 1 ? " · 仅自己" : row.Visibility == 2 ? " · 所有朋友" : " · 部分可见"));
                    view.Text(row.Label + "  " + row.Text);
                    if (row.Active) view.Button("结束状态", () => view.Submit("结束状态", "现在结束「" + row.Label + "」？",
                        ct => client.EndStatusAsync(row, ct), PersonalStatuses));
                }
            });
        }

        private void StatusComposer()
        {
            var view = new OperationView(this, "设置状态", PersonalStatuses);
            view.Load(ct => client.StatusIconsAsync(ct), icons =>
            {
                if (icons.Length == 0) { view.Note("暂无可用的状态图标"); return; }
                var selector = new ComboBox { ItemsSource = icons.Select(i => i.Label).ToArray(), SelectedIndex = 0,
                    HorizontalAlignment = HorizontalAlignment.Stretch };
                var text = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                    MinHeight = 108, PlaceholderText = "有什么想说的…", MaxLength = 1000 };
                var audience = AudiencePicker();
                view.Add(selector);
                view.Add(text);
                view.Add(audience);
                view.Note("新状态有效期为 24 小时，可能替换当前状态。");
                view.Button("发布状态", () =>
                {
                    if (selector.SelectedIndex < 0) return;
                    var icon = icons[selector.SelectedIndex];
                    bool onlyMe = audience.SelectedIndex != 1;
                    string body = text.Text;
                    view.Submit("发布状态", icon.Label + " · " + (onlyMe ? "仅自己可见" : "所有朋友可见") +
                        "\n" + ShortLabel(body, 100), ct => client.PublishStatusAsync(icon, body, onlyMe, ct), PersonalStatuses);
                }, true);
            });
        }
    }
}
