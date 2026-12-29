using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WeChat.Core;
using WeChat.Protocol;
using Windows.Storage;
namespace WeChat
{
    public sealed partial class MainPage
    {
        private sealed class SelectedPhoto
        {
            internal StorageFile File;
            internal byte[] Fingerprint;
            internal long Length;
            internal bool Gif;
            internal TextBlock Caption;
            internal Button Remove, Inspect;
            internal Image Picture;
            internal Grid Row;
        }

        private static async Task<byte[]> AttachmentBytes(StorageFile file, bool allowLarge = false)
        {
            using (var stream = await file.OpenReadAsync())
            {
                if (allowLarge) return await PhotoTools.Bytes(stream, CdnChannel.FileLimit);
                Proto.Require(stream.Size > 0 && stream.Size <= CdnChannel.Limit - 17,
                    "请选择小于 25 MB 的非空文件");
                return await PhotoTools.Bytes(stream, CdnChannel.Limit - 17);
            }
        }

        private static byte[] Fingerprint(byte[] data)
        {
            using (var hash = System.Security.Cryptography.SHA256.Create()) return hash.ComputeHash(data);
        }

        private static async Task PrepareRow(SelectedPhoto row, CancellationToken token)
        {
            var bytes = await AttachmentBytes(row.File);
            token.ThrowIfCancellationRequested();
            var preview = await PhotoTools.Preview(bytes, 144);
            var digest = await Task.Run(() => Fingerprint(bytes), token);
            token.ThrowIfCancellationRequested();
            row.Picture.Source = preview;
            row.Length = bytes.Length;
            row.Gif = PhotoTools.Extension(bytes) == ".gif";
            row.Fingerprint = digest;
        }

        private static async Task<byte[]> CheckedSelection(SelectedPhoto row, CancellationToken token)
        {
            var bytes = await AttachmentBytes(row.File);
            token.ThrowIfCancellationRequested();
            Proto.Require(row.Fingerprint != null && Fingerprint(bytes).SequenceEqual(row.Fingerprint),
                "这张图片在预览后发生了变化，请重新选取");
            return bytes;
        }

        private static async Task<PhotoUpload> PrepareSelected(SelectedPhoto row, bool original, CancellationToken token)
        {
            var bytes = await CheckedSelection(row, token);
            var photo = await PhotoTools.Prepare(bytes);
            token.ThrowIfCancellationRequested();
            if (original) photo.Original = bytes;
            return photo;
        }

        private async void ReviewSelected(List<SelectedPhoto> rows, SelectedPhoto current, StackPanel panel,
            Action update, CancellationToken parent)
        {
            if (parent.IsCancellationRequested || viewerSource != null || sending || !rows.Contains(current)) return;
            var ct = ShowViewer(parent);
            var root = new Grid { MaxWidth = 760 };
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            ViewerBody.Children.Add(root);
            var status = LabelText("加载中…", 15);
            status.Foreground = Brush(255,255,255);
            status.Margin = new Thickness(14);
            status.VerticalAlignment = VerticalAlignment.Center;
            status.TextAlignment = TextAlignment.Center;
            root.Children.Add(status);
            var name = LabelText(PhotoTools.SafeName(current.File.Name), 14);
            name.Margin = new Thickness(12, 6, 12, 6);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.MaxLines = 2;
            name.Foreground = Brush(235,240,238);
            Grid.SetRow(name,1);
            root.Children.Add(name);
            var bar = new Grid { Margin = new Thickness(6,0,6,6), RequestedTheme = ElementTheme.Dark };
            Grid.SetRow(bar,2);
            root.Children.Add(bar);
            Action position = () =>
            {
                int index = rows.IndexOf(current);
                PostViewerTitle.Text = "图片 " + (index + 1) + " / " + rows.Count;
                for (int i = 0; i < bar.Children.Count; i++)
                    ((Button)bar.Children[i]).IsEnabled = i < 2 ? index > 0 : index + 1 < rows.Count;
            };
            Action<int> move = delta =>
            {
                int next = rows.IndexOf(current) + delta;
                if (ct.IsCancellationRequested || next < 0 || next >= rows.Count) return;
                rows.Remove(current);
                rows.Insert(next,current);
                panel.Children.Remove(current.Row);
                panel.Children.Insert(next,current.Row);
                update();
                position();
            };
            Action<int> go = delta =>
            {
                int next = rows.IndexOf(current) + delta;
                if (ct.IsCancellationRequested || next < 0 || next >= rows.Count) return;
                ClosePostViewer();
                ReviewSelected(rows, rows[next], panel, update, parent);
            };
            foreach (var button in new[] { CommandButton("上一张", () => go(-1)), CommandButton("前移", () => move(-1)),
                CommandButton("后移", () => move(1)), CommandButton("下一张", () => go(1)) })
            {
                button.Margin = new Thickness(2);
                button.Padding = new Thickness(0);
                button.FontSize = 14;
                button.Foreground = Brush(255,255,255);
                button.Background = Brush(43,58,51);
                Grid.SetColumn(button,bar.ColumnDefinitions.Count);
                bar.ColumnDefinitions.Add(new ColumnDefinition());
                bar.Children.Add(button);
            }
            position();
            try
            {
                var bytes = await Task.Run(() => CheckedSelection(current, ct),ct);
                ct.ThrowIfCancellationRequested();
                var bitmap = await PhotoTools.Preview(bytes,1440);
                ct.ThrowIfCancellationRequested();
                Image picture;
                root.Children.Add(ZoomImage(bitmap, out picture));
                GifPlayback.Start(picture, bytes, 640, ct);
                status.Visibility = Visibility.Collapsed;
            }
            catch (Exception e) { if (!ct.IsCancellationRequested) status.Text = Error(e); }
        }

        private async Task ConfirmPhotos(IReadOnlyList<StorageFile> files)
        {
            var destination = peer;
            var root = new Grid { MaxWidth = 590, Margin = new Thickness(12, 6, 12, 8) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var reference = replyTo;
            var heading = LabelText("发给    " + Display(destination) +
                (reference == null ? "" : "\n引用 · " + ShortLabel(reference.Preview, 20)), 18);
            heading.MaxLines = 2;
            heading.TextTrimming = TextTrimming.CharacterEllipsis;
            root.Children.Add(heading);
            var panel = new StackPanel();
            var list = new ScrollViewer { Content = panel };
            Grid.SetRow(list, 1);
            root.Children.Add(list);
            var footer = new StackPanel();
            Grid.SetRow(footer, 2);
            root.Children.Add(footer);
            var token = ShowDetail("发送图片", root);
            SendStatus.Text = "";
            var rows = new List<SelectedPhoto>();
            var original = new CheckBox { Content = "发送原图" };
            var info = LabelText("正在准备预览…", 13, true);
            var bar = new ProgressBar { Visibility = Visibility.Collapsed, Maximum = 100, Margin = new Thickness(0, 4, 0, 2) };
            var controls = new Grid();
            controls.ColumnDefinitions.Add(new ColumnDefinition());
            controls.ColumnDefinitions.Add(new ColumnDefinition());
            var cancel = CommandButton("取消", () => { });
            var submit = CommandButton("发送", () => { }, true);
            submit.Margin = new Thickness(6,4,0,4);
            submit.IsEnabled = false;
            Grid.SetColumn(submit, 1);
            controls.Children.Add(cancel);
            controls.Children.Add(submit);
            footer.Children.Add(original);
            footer.Children.Add(info);
            footer.Children.Add(bar);
            footer.Children.Add(controls);
            bool preparing = true;
            Action update = () =>
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    var r = rows[i];
                    r.Inspect.IsEnabled = !preparing && r.Fingerprint != null;
                    Windows.UI.Xaml.Automation.AutomationProperties.SetName(r.Inspect, "预览并排序第 " + (i + 1) + " 张图片");
                    r.Caption.Text = (i + 1) + "   " + PhotoTools.SafeName(r.File.Name) + "\n" +
                        (r.Fingerprint == null ? preparing ? "等待读取" : "无法读取，请移除" : MessageCard.FileSize(r.Length));
                }
                original.Content = "发送原图  " + MessageCard.FileSize(rows.Sum(r => r.Length));
                submit.Content = "发送 (" + rows.Count + ")";
                submit.IsEnabled = !preparing && rows.Count > 0 && rows.All(r => r.Fingerprint != null);
                info.Text = preparing ? "正在准备预览…" : rows.Count == 0 ? "没有选中的图片。" :
                    !submit.IsEnabled ? "请先移除无法读取的图片。" :
                    original.IsChecked == true ? "原图可能包含拍摄位置等信息。" :
                    rows.Any(r => r.Gif) ? "标准图片只保留 GIF 首帧。要保留动画可单独发表情。" : "标准图片将转为 JPEG。";
                if (submit.IsEnabled) info.Text += (rows.Count >= 3 ? "将成组发送。" : "") + "点缩略图放大或排序。";
            };
            foreach (var file in files)
            {
                var row = new SelectedPhoto { File = file, Row = new Grid { Background = Brush(255,255,255),
                    Margin = new Thickness(0,3,0,3), Padding = new Thickness(6) } };
                row.Row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Row.ColumnDefinitions.Add(new ColumnDefinition());
                row.Row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Picture = new Image { Width = 68, Height = 68, Stretch = Windows.UI.Xaml.Media.Stretch.Uniform };
                row.Inspect = CommandButton("", () => ReviewSelected(rows, row, panel, update, token));
                row.Inspect.Content = row.Picture;
                row.Inspect.Padding = row.Inspect.Margin = row.Inspect.BorderThickness = new Thickness(0);
                row.Row.Children.Add(row.Inspect);
                row.Caption = LabelText("", 13);
                row.Caption.MaxLines = 3;
                row.Caption.TextTrimming = TextTrimming.CharacterEllipsis;
                row.Caption.VerticalAlignment = VerticalAlignment.Center;
                row.Caption.Margin = new Thickness(8,0,6,0);
                Grid.SetColumn(row.Caption, 1);
                row.Row.Children.Add(row.Caption);
                row.Remove = CommandButton("移除", () =>
                {
                    if (sending || token.IsCancellationRequested || viewerSource != null) return;
                    panel.Children.Remove(row.Row);
                    rows.Remove(row);
                    row.Picture.Source = null;
                    update();
                });
                row.Remove.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(row.Remove, 2);
                row.Row.Children.Add(row.Remove);
                rows.Add(row);
                panel.Children.Add(row.Row);
            }
            CancellationTokenSource transfer = null;
            original.Click += (s,e) => update();
            cancel.Click += (s,e) =>
            {
                if (viewerSource != null) return;
                if (transfer == null) CloseDetail();
                else transfer.Cancel();
            };
            submit.Click += async (s,e) =>
            {
                if (token.IsCancellationRequested || viewerSource != null || sending || transfer != null || peer != destination ||
                    preparing || rows.Count == 0 || rows.Any(r => r.Fingerprint == null)) return;
                SetSending(true);
                submit.IsEnabled = original.IsEnabled = false;
                foreach (var row in rows)
                {
                    row.Remove.Visibility = Visibility.Collapsed;
                    row.Inspect.IsHitTestVisible = row.Inspect.IsTabStop = false;
                }
                bool hd = original.IsChecked == true;
                bar.Visibility = Visibility.Visible;
                cancel.Content = "停止发送";
                transfer = CancellationTokenSource.CreateLinkedTokenSource(token);
                var ct = transfer.Token;
                int done = 0, total = rows.Count;
                var batch = total >= 3 ? new MediaBatch(total) : null;
                bool submitted = false;
                try
                {
                    foreach (var row in rows)
                    {
                        ct.ThrowIfCancellationRequested();
                        int index = done;
                        string prefix = "第 " + (index + 1) + " / " + total + " 张";
                        info.Text = prefix + " · 正在处理…";
                        var photo = await Task.Run(() => PrepareSelected(row, hd, ct), ct);
                        var progress = new Progress<int>(n =>
                        {
                            if (transfer == null || ct.IsCancellationRequested || done != index) return;
                            bar.Value = (index * 100.0 + n) / total;
                            info.Text = prefix + (n >= 100 ? " · 确认中…" : " · " + n + "%");
                        });
                        ct.ThrowIfCancellationRequested();
                        submitted = true;
                        await Task.Run(() => client.SendPictureAsync(destination, photo, cdn, ct, progress, reference, batch), ct);
                        submitted = false;
                        done++;
                        row.Caption.Text = done + "   " + PhotoTools.SafeName(row.File.Name) + "\n已发送";
                        await Sent();
                    }
                    MediaSent(reference);
                    CloseDetail();
                    SendStatus.Text = "已发送 " + done + " 张图片";
                }
                catch (Exception ex)
                {
                    string state = ex is OperationCanceledException ? "已停止" : Error(ex);
                    info.Text = state + "。已确认 " + done + " / " + total + " 张。" +
                        (submitted ? "请先核实第 " + (done + 1) + " 张是否发出。" : "") +
                        "其余图片未继续发送。";
                }
                finally
                {
                    transfer.Dispose();
                    transfer = null;
                    bar.Visibility = submit.Visibility = Visibility.Collapsed;
                    Grid.SetColumnSpan(cancel, 2);
                    cancel.Content = "返回聊天";
                    SetSending(false);
                }
            };
            update();
            foreach (var row in rows.ToArray())
            {
                if (token.IsCancellationRequested) return;
                if (!rows.Contains(row)) continue;
                try { await PrepareRow(row, token); }
                catch (Exception) { if (token.IsCancellationRequested) return; }
                if (rows.Contains(row)) row.Caption.Text = row.Fingerprint == null ? "无法读取，请移除" :
                    (rows.IndexOf(row) + 1) + "   " + PhotoTools.SafeName(row.File.Name) + "\n" + MessageCard.FileSize(row.Length);
            }
            preparing = false;
            if (!token.IsCancellationRequested) update();
        }
    }
}
