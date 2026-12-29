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
        private void Translation(ChatMessage m)
        {
            var view = new OperationView(this, "翻译", source: m);
            view.Note("将原文提交给微信翻译服务");
            var langs = new[] { "zh_CN", "en", "ja", "ko", "fr", "de", "es" };
            var target = new ComboBox { ItemsSource = new[] { "简体中文", "英语", "日语", "韩语", "法语", "德语", "西班牙语" },
                SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 8, 0, 4) };
            view.Add(target);
            var output = LabelText("", 18);
            output.IsTextSelectionEnabled = true;
            view.Button("翻译", () =>
            {
                if (target.SelectedIndex < 0) return;
                string lang = langs[target.SelectedIndex];
                output.Text = "";
                view.Load(ct => client.TranslateAsync(m, lang, ct), result => output.Text = result);
            }, true);
            view.Button("识别原文语种", () => view.Load(ct => client.DetectAsync(m, ct), lang => view.Result("原文语种 · " + lang)));
            view.Add(output);
            view.Note("原文");
            view.Text(m.Body);
        }

        private void Transcription(ChatMessage m)
        {
            var view = new OperationView(this, "语音转文字", source: m);
            view.Note("微信可能需要重新上传这条语音。返回即可停止等待。");
            view.Button("开始识别", () => view.Load(ct => client.TranscribeAsync(m, ct), result =>
            {
                view.Clear();
                if (result.Length == 0) view.Note("未识别到人声");
                else
                {
                    view.Text(result);
                    view.Button("复制文字", () => { CopyText(result); view.Result(SendStatus.Text); });
                }
            }), true);
        }

        private void Pat(ChatMessage m)
        {
            var view = new OperationView(this, "拍一拍", source: m);
            string who = client.Mail.SenderName(m);
            view.Text(Display(m.Peer));
            view.Button("拍一拍 " + ShortLabel(who, 12), () =>
                view.Submit("拍一拍", "在「" + Display(m.Peer) + "」拍一拍 " + who + "？", ct => client.PatAsync(m, ct),
                    () => view.Result("已拍一拍 " + who)), true);
        }

        private void RecallSelection(ChatMessage anchorMessage)
        {
            var view = new OperationView(this, "批量撤回");
            var selected = new List<ChatMessage> { anchorMessage };
            view.Note("选择两分钟内自己发出的消息，最多 100 条。");
            var submit = CommandButton("撤回所选 (1)", () =>
            {
                var items = selected.ToArray();
                int accepted = 0;
                view.Submit("批量撤回", "从「" + Display(anchorMessage.Peer) + "」撤回 " + items.Length + " 条消息？",
                    async ct => { accepted = await client.RecallManyAsync(items, ct); },
                    () => view.Result("已确认撤回 " + accepted + " 条，未确认 " + (items.Length - accepted) + " 条。"));
            }, true);
            view.Add(submit);
            foreach (var m in new[] { anchorMessage }.Concat(client.Mail.History(anchorMessage.Peer, 0, 500)
                .Where(m => m != anchorMessage && client.CanRecall(m)).Take(99)))
            {
                var box = new CheckBox { Content = LabelText(ShortLabel(m.Preview, 80), 15), IsChecked = m == anchorMessage,
                    HorizontalAlignment = HorizontalAlignment.Stretch };
                box.Click += (s, e) =>
                {
                    if (box.IsChecked == true) selected.Add(m);
                    else selected.Remove(m);
                    submit.Content = "撤回所选 (" + selected.Count + ")";
                    submit.IsEnabled = selected.Count > 0;
                };
                view.Add(box);
            }
        }

        private void ScheduleReminder(ChatMessage m)
        {
            var view = new OperationView(this, "提醒我", source: m);
            view.Text(ShortLabel(m.Type == 1 ? m.Body : m.Preview, 100));
            view.Note("由微信服务器保存，可在「我 → 消息提醒」中管理。");
            foreach (int minutes in new[] { 10, 30, 60, 180, 1440 })
                view.Button(minutes < 60 ? minutes + " 分钟后" : minutes / 60 + " 小时后", () =>
                {
                    uint at = (uint)DateTimeOffset.UtcNow.AddMinutes(minutes).ToUnixTimeSeconds();
                    view.Submit("设置提醒", "在 " + LocalStamp(at) + " 提醒我查看这条消息？",
                        ct => client.RemindAsync(m, at, ct), () => view.Result("已设置 · " + LocalStamp(at)));
                });
        }

        private void Reminders_Click(object sender, RoutedEventArgs e) => ShowReminders();
        private void ShowReminders()
        {
            var view = new OperationView(this, "消息提醒");
            view.Load(ct => client.RemindersAsync(ct), rows =>
            {
                if (rows.Length == 0) view.Note("暂无待办提醒。长按聊天消息，选择「提醒我」。");
                foreach (var row in rows)
                {
                    view.Note(LocalStamp(row.At) + "  ·  " + (row.Name ?? Display(row.Peer)));
                    view.Text(row.Text);
                    if (client.Mail.Position(row.Peer, row.Message) >= 0)
                        view.Button("查看原消息", () => OpenThread(row.Peer, row.Message));
                    view.Button("移除提醒", () => view.Submit("移除提醒", "移除 " + LocalStamp(row.At) + " 的提醒？",
                        ct => client.RemoveReminderAsync(row.Id, ct), ShowReminders));
                }
            });
        }

        private void OtherSync_Click(object sender, RoutedEventArgs e)
        {
            var view = new OperationView(this, "其他同步选项");
            view.Button("检查朋友圈媒体路由", () => view.Load(ct => client.MomentRoutesAsync(ct),
                count => view.Result("图片与视频共取得 " + count + " 个媒体节点")));
            view.Note("ClawBot 使用独立的消息流。同步后可在聊天列表查看支持的消息。");
            view.Button("同步 ClawBot 消息", () => view.Load(ct => client.SyncBotsAsync(ct), async count =>
            {
                view.Result("已读取 " + count + " 条消息，重复内容会合并。");
                await SaveLocal();
                Render();
            }));
            view.Note("只同步可用联系人，本版不会发送或显示实时输入状态。");
            view.Button("同步输入状态联系人", () => view.Load(ct => client.SyncTypingAsync(ct),
                count => view.Result("当前可用 " + count + " 位联系人")));
        }

        private void ReadOptions(string id)
        {
            var view = new OperationView(this, "同步已读状态");
            var last = client.Mail.History(id, 0, 1).FirstOrDefault();
            view.Text(Display(id));
            view.Note("选定的操作将同步到微信的其他设备。");
            Action<string, bool, ChatMessage> add = (label, unread, through) =>
                view.Button(label, () => view.Submit(label, "确认对「" + Display(id) + "」执行此操作？", async ct =>
                {
                    if (last != client.Mail.History(id, 0, 1).FirstOrDefault())
                        throw new System.IO.InvalidDataException("会话内容已更新，请重新打开");
                    int code = await client.NotifyReadStateAsync(id, Guid.NewGuid().ToString("N"), unread, through, ct);
                    if (code != 0) throw new ServiceException(code);
                    if (unread) client.Mail.MarkUnread(id);
                    else client.Mail.MarkRead(id, last?.CreatedAt ?? 0);
                }));
            if (last != null && last.CreatedAt > 0 && last.ServerId != 0) add("已读至最新消息", false, last);
            add("标为未读", true, null);
            add("标为已读", false, null);
        }
    }
}
