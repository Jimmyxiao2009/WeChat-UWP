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

        private async Task ChangeStickers(TextBlock hint, CancellationToken ct, Func<Task> change,
            Action done = null)
        {
            if (ct.IsCancellationRequested || settingBusy || sending) return;
            settingBusy = true;
            featureBusy++;
            DetailBody.IsHitTestVisible = false;
            hint.Text = "正在同步微信账号…";
            try
            {
                if (stickerRead != null) await stickerRead;
                ct.ThrowIfCancellationRequested();
                await change();
                await SaveStickerIndex();
                ct.ThrowIfCancellationRequested();
                hint.Text = "已同步到我的表情";
                settingBusy = false;
                done?.Invoke();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                nextStickerSync = DateTime.MinValue;
                if (!ct.IsCancellationRequested) hint.Text = Error(ex) + "，请先同步核实结果。";
            }
            finally { DetailBody.IsHitTestVisible = true; settingBusy = false; featureBusy--; }
        }

        private async Task SaveOne(string id, byte[] local, CancellationToken ct)
        {
            var list = await Task.Run(() => client.ChangeSavedAsync(SavedAction.Add, id, ct, local: local), ct);
            ct.ThrowIfCancellationRequested();
            stickerIndex.Replace(list);
            savedError = null;
            lastStickerTab = 1;
        }

        private async void SaveReceivedSticker(ChatMessage message)
        {
            if (peer != message.Peer || sending || Modal || settingBusy || !client.Mail.Available(message)) return;
            var ct = lifetime.Token;
            if (!await Confirm("添加到表情", "把这条表情添加到微信账号？其他设备也会同步。", "添加") ||
                ct.IsCancellationRequested || peer != message.Peer || Modal || sending || settingBusy) return;
            SetSending(true);
            try
            {
                SendStatus.Text = "正在核对原表情…";
                var cached = CachedPreview(message);
                var bytes = cached?.FullSticker == true ? cached.Bytes :
                    StickerData.IsComplete(message.Card, message.InlineData) ? message.InlineData :
                    await media.Emoji(message.Card, ct);
                ct.ThrowIfCancellationRequested();
                Proto.Require(StickerData.IsComplete(message.Card, bytes), "无法核对原表情");
                await Task.Run(() => PhotoTools.StickerPoster(bytes), ct);
                Proto.Require(client.Mail.Available(message), "原消息不可用");
                if (stickerRead != null) await stickerRead;
                ct.ThrowIfCancellationRequested();
                Proto.Require(client.Mail.Available(message), "原消息不可用");
                await SaveOne(message.Card.Primary.Md5, null, ct);
                await SaveStickerIndex();
                SendStatus.Text = "已添加到我的表情";
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                nextStickerSync = DateTime.MinValue;
                if (!ct.IsCancellationRequested) SendStatus.Text = "未确认添加 · " + Error(ex);
            }
            finally { SetSending(false); }
        }

        private async void AddLocalSticker(byte[] data, TextBlock hint, CancellationToken ct)
        {
            if (ct.IsCancellationRequested || settingBusy || sending || !await Confirm("添加到表情",
                "将原文件上传到微信账号的“我的表情”，包括文件内可能保留的附加信息。不会发给聊天对象。", "上传并添加")) return;
            await ChangeStickers(hint, ct, () => SaveOne(CdnChannel.Digest(data), data, ct));
        }

        private void ManageSticker(StickerView view, OnlineSticker item)
        {
            var list = stickerIndex.Saved;
            int index = list?.Ids.IndexOf(item.Id) ?? -1;
            if (index < 0) { ShowStickerTab(view, true); return; }
            var panel = new StackPanel { Margin = new Thickness(16,12,16,24), MaxWidth = 480 };
            var ct = ShowDetail("管理表情", new ScrollViewer { Content = panel }, () => ShowStickerTab(view));
            var frame = new Grid { Width = 104, Height = 104 };
            var fallback = LabelText("第 " + (index + 1) + " 个", 15, true);
            fallback.HorizontalAlignment = HorizontalAlignment.Center;
            fallback.VerticalAlignment = VerticalAlignment.Center;
            frame.Children.Add(fallback);
            panel.Children.Add(frame);
            PaintStickerImage(frame, fallback, new[] { item.Thumbnail }, item, item.Id, ct);
            var hint = LabelText("当前第 " + (index + 1) + " 个，共 " + list.Ids.Count + " 个。修改会同步到其他设备。", 14, true);
            panel.Children.Add(hint);
            var position = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center, MinHeight = 44,
                ItemsSource = Enumerable.Range(1, list.Ids.Count).Select(i => "第 " + i + " 个").ToArray(),
                SelectedIndex = index };
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(position, "移动到第几个");
            Action<int> edit = async target =>
            {
                if (ct.IsCancellationRequested || target == index || settingBusy || sending) return;
                string verb = target < 0 ? "移除" : "移动";
                if (!await Confirm(verb + "表情", target < 0 ? "从微信账号的“我的表情”中移除这个表情？" :
                    "在微信账号的“我的表情”中移动到第 " + (target + 1) + " 个位置？", verb)) return;
                await ChangeStickers(hint, ct, async () =>
                {
                    var action = target < 0 ? SavedAction.Remove : target == 0 ? SavedAction.First : SavedAction.After;
                    string anchor = target <= 0 ? null : list.Ids[target > index ? target : target - 1];
                    var result = await Task.Run(() => client.ChangeSavedAsync(action, item.Id, ct, list, anchor: anchor), ct);
                    ct.ThrowIfCancellationRequested();
                    stickerIndex.Replace(result);
                    savedError = null;
                    if (target >= 0) view.Page = target / SavedPageSize;
                }, () => ShowStickerTab(view));
            };
            if (index != 0) panel.Children.Add(CommandButton("移到最前", () => edit(0)));
            if (list.Ids.Count > 1 && !string.IsNullOrWhiteSpace(list.Version))
            {
                panel.Children.Add(position);
                var move = CommandButton("移动到所选位置", () => edit(position.SelectedIndex));
                move.IsEnabled = false;
                position.SelectionChanged += (s, e) => move.IsEnabled = position.SelectedIndex >= 0 &&
                    position.SelectedIndex != index;
                panel.Children.Add(move);
            }
            var remove = CommandButton("从我的表情移除", () => edit(-1));
            remove.Foreground = Brush(165, 48, 36);
            panel.Children.Add(remove);
        }
    }
}
