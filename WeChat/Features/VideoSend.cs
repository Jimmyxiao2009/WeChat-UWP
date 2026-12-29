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
        private void MediaSent(ChatMessage reference)
        {
            if (reference == null || reference != replyTo) return;
            replyTo = null;
            if (mentions.Count == 0) ClearComposition();
            else ShowComposition();
        }

        private async void PickVideos()
        {
            if (picking || sending || peer == null || Modal) return;
            var token = lifetime.Token;
            string destination = peer;
            OperationView view = null;
            picking = true;
            featureBusy++;
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker { ViewMode = Windows.Storage.Pickers.PickerViewMode.Thumbnail };
                picker.FileTypeFilter.Add(".mp4");
                var files = await picker.PickMultipleFilesAsync();
                if (files == null || files.Count == 0 || token.IsCancellationRequested || peer != destination || Modal) return;
                Proto.Require(files.Count <= 9, "一次最多选择 9 个视频");
                view = new OperationView(this, "发送视频");
                var reference = replyTo;
                view.Text("发给  " + Display(destination));
                view.Note("按顺序发送原始 MP4，每个小于 25 MB。可能包含拍摄信息，建议使用 H.264。");
                if (reference != null) view.Note("引用 · " + ShortLabel(reference.Preview));
                var prepared = new List<SelectedVideo>();
                foreach (var file in files)
                {
                    view.Result("正在读取视频 " + (prepared.Count + 1) + " / " + files.Count);
                    var video = await PrepareVideo(file, view.Token);
                    var preview = await PhotoTools.Preview(video.Poster.Thumbnail, 240);
                    if (view.Token.IsCancellationRequested) return;
                    prepared.Add(video);
                    view.Add(new Image { Source = preview, Height = 120 });
                    view.Note(ShortLabel(file.Name) + " · " + video.Seconds + " 秒");
                }
                view.Result("");
                if (files.Count >= 3) view.Note("将作为一个媒体组发送");
                view.Button("发送 (" + files.Count + ")", () => SendVideos(destination, prepared, reference, view), true);
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested && peer == destination && view?.Token.IsCancellationRequested != true)
                {
                    SendStatus.Text = Error(ex);
                    if (view != null) CloseDetail();
                }
            }
            finally { picking = false; featureBusy--; }
        }

        private sealed class SelectedVideo
        {
            internal Windows.Storage.StorageFile File;
            internal byte[] Hash;
            internal PhotoUpload Poster;
            internal uint Seconds;
        }

        private static async Task<SelectedVideo> PrepareVideo(Windows.Storage.StorageFile file, CancellationToken ct)
        {
            var bytes = await AttachmentBytes(file);
            Proto.Require(bytes.Length >= 12 && bytes[4] == 102 && bytes[5] == 116 && bytes[6] == 121 && bytes[7] == 112,
                "视频不是有效的 MP4 文件");
            var hash = await Task.Run(() => Fingerprint(bytes), ct);
            var properties = await file.Properties.GetVideoPropertiesAsync();
            Proto.Require(properties.Duration.TotalSeconds > 0 && properties.Duration.TotalSeconds <= 86400 &&
                properties.Width > 0 && properties.Height > 0, "无法读取视频时长和尺寸");
            using (var thumb = await file.GetThumbnailAsync(Windows.Storage.FileProperties.ThumbnailMode.VideosView, 240))
            {
                Proto.Require(thumb != null && thumb.Type == Windows.Storage.FileProperties.ThumbnailType.Image, "系统无法生成视频封面");
                var data = await PhotoTools.Bytes(thumb, 2097152);
                return new SelectedVideo { File = file, Hash = hash, Seconds = (uint)Math.Ceiling(properties.Duration.TotalSeconds),
                    Poster = await Task.Run(() => PhotoTools.Prepare(data), ct) };
            }
        }

        private async void SendVideos(string destination, List<SelectedVideo> files, ChatMessage reference, OperationView view)
        {
            if (sending || view.Token.IsCancellationRequested || peer != destination) return;
            SetSending(true);
            var batch = files.Count >= 3 ? new MediaBatch(files.Count) : null;
            int done = 0;
            using (var transfer = CancellationTokenSource.CreateLinkedTokenSource(view.Token))
            {
                var ct = transfer.Token;
                view.Clear();
                var stop = CommandButton("停止发送", () => transfer.Cancel());
                view.Add(stop);
                try
                {
                    foreach (var item in files)
                    {
                        view.Result("正在发送 " + (done + 1) + " / " + files.Count);
                        var data = await AttachmentBytes(item.File);
                        await Task.Run(async () =>
                        {
                            Proto.Require(Fingerprint(data).SequenceEqual(item.Hash), "视频文件已改变");
                            await client.SendVideoAsync(destination, data, item.Poster, item.Seconds, cdn, ct, null, reference, batch);
                        }, ct);
                        done++;
                        await Sent();
                    }
                    MediaSent(reference);
                    CloseDetail();
                    SendStatus.Text = "已发送 " + done + " 个视频";
                }
                catch (Exception ex)
                {
                    if (!view.Token.IsCancellationRequested)
                        view.Result((ct.IsCancellationRequested ? "已停止" : Error(ex)) + "。已确认 " + done + " 个，请先核实其余视频是否发出。");
                }
                finally { SetSending(false); stop.IsEnabled = false; }
            }
        }
    }
}
