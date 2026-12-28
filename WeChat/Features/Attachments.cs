using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WeChat.Core;
using WeChat.Protocol;
using System.IO;
using Windows.Storage;
using Windows.Storage.Pickers;
namespace WeChat
{
    public sealed partial class MainPage
    {
        private readonly CdnHttp cdn = new CdnHttp();
        private bool picking;

        private async void PickAttachment(bool picture)
        {
            if (picking || sending || Modal || peer == null) return;
            picking = true;
            featureBusy++;
            var destination = peer;
            var token = lifetime.Token;
            try
            {
                var picker = new FileOpenPicker { SuggestedStartLocation = picture ?
                    PickerLocationId.PicturesLibrary : PickerLocationId.DocumentsLibrary };
                if (picture)
                {
                    picker.ViewMode = PickerViewMode.Thumbnail;
                    foreach (string ext in new[] { ".jpg", ".jpeg", ".png", ".bmp", ".gif" }) picker.FileTypeFilter.Add(ext);
                }
                else picker.FileTypeFilter.Add("*");
                var file = await picker.PickSingleFileAsync();
                if (file == null || token.IsCancellationRequested || destination != peer) return;
                SendStatus.Text = picture ? "正在处理图片…" : "正在读取文件…";
                byte[] payload;
                using (var stream = await file.OpenReadAsync())
                {
                    Proto.Require(stream.Size > 0 && stream.Size <= CdnChannel.Limit - 17, "请选择小于 25 MB 的非空文件");
                    payload = await PhotoTools.Bytes(stream, CdnChannel.Limit - 17);
                }
                var photo = picture ? await Task.Run(() => PhotoTools.Prepare(payload), token) : null;
                token.ThrowIfCancellationRequested();
                if (destination != peer || Modal) return;
                await ConfirmAttachment(PhotoTools.SafeName(file.Name), payload, photo);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (destination == peer) SendStatus.Text = "无法读取 · " + Error(ex); }
            finally { picking = false; featureBusy--; }
        }

        private async Task ConfirmAttachment(string name, byte[] payload, PhotoUpload photo)
        {
            var destination = peer;
            var panel = new StackPanel { Margin = new Thickness(16, 12, 16, 24), MaxWidth = 560 };
            var token = ShowDetail(photo == null ? "发送文件" : "发送图片", new ScrollViewer { Content = panel });
            SendStatus.Text = "";
            panel.Children.Add(LabelText("发给    " + Display(destination), 19));
            var original = new CheckBox { Content = "发送原图  " + MessageCard.FileSize(payload.Length) };
            if (photo != null)
            {
                var preview = new Image { MaxHeight = 230, Stretch = Windows.UI.Xaml.Media.Stretch.Uniform,
                    Margin = new Thickness(0, 10, 0, 10) };
                panel.Children.Add(preview);
                preview.Source = await PhotoTools.Preview(photo.Standard, 720);
                if (token.IsCancellationRequested) return;
                panel.Children.Add(LabelText("标准图片  " + MessageCard.FileSize(photo.Standard.Length), 14, true));
                panel.Children.Add(original);
                panel.Children.Add(LabelText("标准图片会转成 JPEG。原图可能包含拍摄位置等信息。", 13, true));
            }
            else panel.Children.Add(LabelText(name + "    " + MessageCard.FileSize(payload.Length), 16));
            var info = LabelText("", 14, true);
            panel.Children.Add(info);
            var bar = new ProgressBar { Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed };
            panel.Children.Add(bar);
            var submit = CommandButton("发送", () => { }, true);
            var cancel = CommandButton("取消", () => { });
            panel.Children.Add(submit);
            panel.Children.Add(cancel);
            CancellationTokenSource transfer = null;
            cancel.Click += (s, e) =>
            {
                if (transfer == null) CloseDetail();
                else transfer.Cancel();
            };
            submit.Click += async (s, e) =>
            {
                if (token.IsCancellationRequested || sending || peer != destination || transfer != null) return;
                SetSending(true);
                submit.IsEnabled = original.IsEnabled = false;
                cancel.Content = "停止上传";
                info.Text = "正在上传…";
                bar.Visibility = Visibility.Visible;
                transfer = CancellationTokenSource.CreateLinkedTokenSource(token);
                var ct = transfer.Token;
                var progress = new Progress<int>(n =>
                {
                    if (ct.IsCancellationRequested || transfer == null) return;
                    bar.Value = n;
                    info.Text = n >= 100 ? "正在确认发送结果…" : "上传中 " + n + "%";
                });
                try
                {
                    if (photo == null)
                        await Task.Run(() => client.SendFileAsync(destination, name, payload, cdn, ct, progress), ct);
                    else
                    {
                        photo.Original = original.IsChecked == true ? payload : null;
                        await Task.Run(() => client.SendPictureAsync(destination, photo, cdn, ct, progress), ct);
                    }
                    CloseDetail();
                    SendStatus.Text = "";
                    await Sent();
                }
                catch (OperationCanceledException) { info.Text = "已停止，请核实是否发出。"; }
                catch (Exception ex) { info.Text = Error(ex) + "，请先核实是否发出。"; }
                finally
                {
                    transfer.Dispose();
                    transfer = null;
                    bar.Visibility = Visibility.Collapsed;
                    cancel.Content = "返回聊天";
                    SetSending(false);
                }
            };
        }

        private async Task ForwardAttachment(string destination, ChatMessage message, CancellationToken token)
        {
            var data = await Task.Run(() => client.FetchAsync(message, message.Card.Primary, cdn, token, null), token);
            Proto.Require(client.Mail.Available(message), "原消息已撤回");
            if (message.Type == 3)
            {
                var photo = await Task.Run(() => PhotoTools.Prepare(data), token);
                await Task.Run(() => client.SendPictureAsync(destination, photo, cdn, token, null), token);
            }
            else
                await Task.Run(() => client.SendFileAsync(destination, PhotoTools.SafeName(message.Card.Title),
                    data, cdn, token, null), token);
        }

        private static string DownloadName(ChatMessage message, byte[] bytes)
        {
            if (message.Subtype == 6) return PhotoTools.SafeName(message.Card.Title);
            return "WeChat_" + ChatRow.Local(message.CreatedAt).ToString("yyyyMMdd_HHmmss") +
                (message.Type == 43 ? ".mp4" : PhotoTools.Extension(bytes));
        }

        private async void DownloadMedia(ChatMessage item, bool save, bool original)
        {
            if (sending || !client.Mail.Available(item)) return;
            StopPlayback();
            var panel = new StackPanel { Margin = new Thickness(16, 20, 16, 12) };
            var name = LabelText(original ? "正在下载原图…" : "正在下载" + item.Card.Kind + "…", 18);
            var bar = new ProgressBar { Minimum = 0, Maximum = 100, Margin = new Thickness(0, 10, 0, 10) };
            var hint = LabelText("", 14, true);
            panel.Children.Add(name);
            panel.Children.Add(bar);
            panel.Children.Add(hint);
            panel.Children.Add(CommandButton("返回聊天", () => CloseDetail()));
            var token = ShowDetail(item.Card.Kind, new ScrollViewer { Content = panel });
            featureBusy++;
            var progress = new Progress<int>(value =>
            {
                if (token.IsCancellationRequested) return;
                bar.Value = value;
                if (value < 100) hint.Text = value + "%";
            });
            try
            {
                var mediaRef = original ? item.Card.Original : item.Card.Primary;
                if (item.Type == 3 && mediaRef?.Valid != true && item.Card.Original?.Valid == true)
                {
                    mediaRef = item.Card.Original;
                    original = true;
                }
                byte[] data;
                if (item.Type == 47)
                {
                    if (item.InlineData?.Length > 0 && item.Card.Link == null)
                    {
                        ShowThumbnail(item);
                        return;
                    }
                    data = await media.Emoji(item.Card, token);
                }
                else if (item.Type == 3 && mediaRef?.Valid != true && item.InlineData?.Length > 0 && !save)
                {
                    ShowThumbnail(item);
                    return;
                }
                else data = await Task.Run(() => client.FetchAsync(item, mediaRef, cdn, token, progress), token);
                token.ThrowIfCancellationRequested();
                Proto.Require(client.Mail.Available(item), "原消息已撤回");
                if (item.Subtype == 40)
                {
                    var text = Proto.Utf8.GetString(data).TrimStart('\uFEFF').TrimEnd('\0');
                    if (text.StartsWith("<appmsg", StringComparison.Ordinal)) text = "<msg>" + text + "</msg>";
                    var expanded = new ChatMessage(client.Mail.Account, item.Peer, item.ServerId, item.CreatedAt, 49, text);
                    Proto.Require(expanded.Subtype != 40, "长消息未展开");
                    CardDetails(item, expanded.Card);
                }
                else if (save)
                {
                    bar.Visibility = Visibility.Collapsed;
                    name.Text = DownloadName(item, data);
                    hint.Text = "已下载  " + MessageCard.FileSize(data.Length);
                    await SaveMedia(item, data, hint, token);
                }
                else if (item.Type == 43) await PresentVideo(item, data, token);
                else await PresentImage(item, data, original, token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested) return;
                name.Text = "无法打开" + item.Card.Kind;
                bar.Visibility = Visibility.Collapsed;
                hint.Text = Error(ex);
                if ((item.Type == 3 || item.Type == 47) && item.InlineData?.Length > 0 && !save)
                    panel.Children.Add(CommandButton("查看消息内缩略图", () => ShowThumbnail(item)));
                if (item.Type == 3 && !original && item.Card.Original?.Valid == true)
                    panel.Children.Add(CommandButton("尝试下载原图", () => DownloadMedia(item, save, true)));
                if (item.Type == 3 && item.Card.Thumbnail?.Valid == true)
                    panel.Children.Add(CommandButton("下载缩略图", () => ShowThumbnail(item)));
            }
            finally { featureBusy--; }
        }

        private async void ShowThumbnail(ChatMessage item)
        {
            if (sending || !client.Mail.Available(item)) return;
            var note = LabelText("正在读取缩略图…");
            note.Margin = new Thickness(14);
            var token = ShowDetail("缩略图", note);
            featureBusy++;
            try
            {
                var data = item.InlineData?.Length > 0 ? item.InlineData :
                    await Task.Run(() => client.FetchAsync(item, item.Card.Thumbnail, cdn, token, null), token);
                token.ThrowIfCancellationRequested();
                await PresentImage(item, data, false, token, true);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { note.Text = Error(ex); }
            finally { featureBusy--; }
        }

        private async Task PresentImage(ChatMessage item, byte[] bytes, bool original, CancellationToken ct, bool thumb = false)
        {
            var bitmap = await PhotoTools.Preview(bytes);
            ct.ThrowIfCancellationRequested();
            var image = new Image { Source = bitmap, Stretch = Windows.UI.Xaml.Media.Stretch.Uniform };
            var canvas = new Grid { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            canvas.Children.Add(image);
            var zoom = new ScrollViewer { Content = canvas, ZoomMode = ZoomMode.Enabled,
                MinZoomFactor = 1, MaxZoomFactor = 5, HorizontalScrollMode = ScrollMode.Enabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                Background = Brush(18, 20, 20) };
            zoom.SizeChanged += (s, e) => { canvas.Width = e.NewSize.Width; canvas.Height = e.NewSize.Height; };
            image.DoubleTapped += (s, e) => { zoom.ChangeView(null, null, zoom.ZoomFactor > 1.1 ? 1f : 2f); e.Handled = true; };
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.Children.Add(zoom);
            var footer = new StackPanel { Margin = new Thickness(14, 4, 14, 8) };
            Grid.SetRow(footer, 1);
            root.Children.Add(footer);
            var info = LabelText(MessageCard.FileSize(bytes.Length) + "   ·   双击或双指缩放", 13, true);
            footer.Children.Add(info);
            if (!original && item.Card.Original?.Valid == true)
                footer.Children.Add(CommandButton("查看原图  " + MessageCard.FileSize(item.Card.Original.Length),
                    () => DownloadMedia(item, false, true)));
            ShowDetail(thumb ? "缩略图" : original ? "原图" : item.Card.Kind, root, null, "保存",
                async () => await SaveMedia(item, bytes, info, detailSource.Token));
        }

        private async Task PresentVideo(ChatMessage item, byte[] data, CancellationToken ct)
        {
            var stream = await PhotoTools.StreamOf(data);
            if (ct.IsCancellationRequested) { stream.Dispose(); return; }
            var root = new Grid { Background = Brush(12, 14, 14) };
            var video = new MediaElement { AreTransportControlsEnabled = true, AutoPlay = false };
            root.Children.Add(video);
            var info = LabelText("", 14);
            info.Foreground = Brush(255, 255, 255);
            info.Margin = new Thickness(12);
            info.VerticalAlignment = VerticalAlignment.Top;
            root.Children.Add(info);
            video.MediaFailed += (s, e) => info.Text = "设备无法播放此视频，可另存为。";
            ShowDetail("视频", root, null, "保存", async () => await SaveMedia(item, data, info, detailSource.Token));
            detailCleanup = () => { video.Stop(); video.Source = null; stream.Dispose(); };
            video.SetSource(stream, "video/mp4");
            video.Play();
        }

        private async Task SaveMedia(ChatMessage item, byte[] data, TextBlock hint, CancellationToken token)
        {
            if (picking || token.IsCancellationRequested) return;
            picking = true;
            try
            {
                string name = DownloadName(item, data);
                string extension = Path.GetExtension(name).ToLowerInvariant();
                if (extension.Length < 2 || extension.Length > 16 ||
                    !extension.Skip(1).All(c => char.IsLetterOrDigit(c))) extension = ".bin";
                var save = new FileSavePicker { SuggestedFileName = Path.GetFileNameWithoutExtension(name),
                    SuggestedStartLocation = item.Type == 3 ? PickerLocationId.PicturesLibrary : PickerLocationId.DocumentsLibrary };
                save.FileTypeChoices.Add(extension.Substring(1).ToUpperInvariant() + " 文件", new List<string> { extension });
                var file = await save.PickSaveFileAsync();
                if (file == null || token.IsCancellationRequested) { hint.Text = "已取消保存"; return; }
                await FileIO.WriteBytesAsync(file, data);
                hint.Text = "已保存 " + file.Name;
                if (new[] { ".pdf", ".txt", ".jpg", ".jpeg", ".png", ".gif", ".mp4", ".wav", ".mp3" }.Contains(file.FileType.ToLowerInvariant()) &&
                    !token.IsCancellationRequested && await Confirm("文件已保存", "使用系统应用打开“" + file.Name + "”？", "打开"))
                    await Windows.System.Launcher.LaunchFileAsync(file);
            }
            catch (Exception ex) { if (!token.IsCancellationRequested) hint.Text = "保存失败 · " + Error(ex); }
            finally { picking = false; }
        }
    }
}
