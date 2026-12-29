using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WeChat.Core;
using WeChat.Protocol;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
namespace WeChat
{
    public sealed partial class MainPage
    {
        // The message list uses a non-virtualized StackPanel for history jumps.
        // Only materialize images around the viewport, even on a 100-message page.
        private sealed class PreviewSlot
        {
            internal Grid Host;
            internal Image Picture;
            internal TextBlock Hint;
            internal ChatMessage Item;
            internal CancellationTokenSource Loading;
            internal CancellationTokenSource Animation;
            internal bool Failed;
        }

        private sealed class PreviewData
        {
            internal ChatMessage Item;
            internal byte[] Bytes;
            internal bool FullSticker;
        }

        private readonly List<PreviewSlot> previews = new List<PreviewSlot>();
        private readonly List<PreviewData> recentPreviews = new List<PreviewData>();
        private readonly SemaphoreSlim previewSlots = new SemaphoreSlim(2);
        private bool previewUpdatePending;

        private void CachePreview(ChatMessage item, byte[] bytes, bool fullSticker)
        {
            if (bytes.Length > 2 * 1024 * 1024 || client == null || !client.Mail.Available(item)) return;
            recentPreviews.RemoveAll(entry => entry.Item == item || !client.Mail.Available(entry.Item));
            recentPreviews.Add(new PreviewData { Item = item, Bytes = bytes, FullSticker = fullSticker });
            int size = recentPreviews.Sum(p => p.Bytes.Length);
            while (size > 5 * 1024 * 1024 || recentPreviews.Count > 24)
            {
                size -= recentPreviews[0].Bytes.Length;
                recentPreviews.RemoveAt(0);
            }
        }

        private PreviewData CachedPreview(ChatMessage item) =>
            recentPreviews.FirstOrDefault(data => data.Item == item && client.Mail.Available(item));

        private static void FitPreview(Grid host, bool sticker, int width, int height)
        {
            if (width <= 0 || height <= 0) { width = sticker ? 112 : 174; height = sticker ? 112 : 124; }
            double scale = Math.Min((sticker ? 116.0 : 190.0) / width, (sticker ? 116.0 : 200.0) / height);
            host.Width = Math.Max(48, Math.Round(width * scale));
            host.Height = Math.Max(48, Math.Round(height * scale));
        }

        private Grid PreviewBubble(ChatMessage item)
        {
            var host = new Grid { HorizontalAlignment = item.Outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left };
            FitPreview(host, item.IsSticker, item.Card.PreviewWidth, item.Card.PreviewHeight);
            var image = new Image { Stretch = Stretch.Uniform };
            var hint = LabelText(item.IsSticker ? "表情…" : "图片…", 13, true);
            hint.HorizontalAlignment = HorizontalAlignment.Center;
            hint.VerticalAlignment = VerticalAlignment.Center;
            hint.TextAlignment = TextAlignment.Center;
            hint.Margin = new Thickness(4, 0, 4, 0);
            host.Children.Add(image);
            host.Children.Add(hint);
            if (item.Type == 43)
            {
                var play = new Border { Padding = new Thickness(9, 4, 9, 4), HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(150, 15, 24, 20)),
                    CornerRadius = new CornerRadius(16), Child = new FontIcon { Glyph = "\uE768", FontSize = 20, Foreground = Brush(255,255,255) } };
                host.Children.Add(play);
                hint.VerticalAlignment = VerticalAlignment.Bottom;
            }
            var slot = new PreviewSlot { Host = host, Picture = image, Hint = hint, Item = item };
            host.Loaded += (s, e) =>
            {
                if (!previews.Contains(slot)) previews.Add(slot);
                SchedulePreviews();
            };
            host.Unloaded += (s, e) =>
            {
                previews.Remove(slot);
                ReleasePreview(slot);
            };
            return host;
        }

        private static void ReleasePreview(PreviewSlot slot)
        {
            slot.Animation?.Cancel();
            slot.Animation?.Dispose();
            slot.Animation = null;
            slot.Loading?.Cancel();
            slot.Loading = null;
            slot.Picture.Source = null;
            slot.Hint.Visibility = Visibility.Visible;
        }

        private async void SchedulePreviews()
        {
            if (previewUpdatePending || lifetime == null || lifetime.IsCancellationRequested) return;
            previewUpdatePending = true;
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () =>
            {
                previewUpdatePending = false;
                if (client == null || lifetime == null || lifetime.IsCancellationRequested) return;
                foreach (var slot in previews.ToArray())
                {
                    if (suspended || slot.Item.Peer != peer || !client.Mail.Available(slot.Item))
                    {
                        ReleasePreview(slot);
                        continue;
                    }
                    double y = slot.Host.TransformToVisual(Messages).TransformPoint(new Windows.Foundation.Point()).Y;
                    bool near = y + slot.Host.ActualHeight >= -48 && y < Messages.ActualHeight + 48;
                    if (!near) ReleasePreview(slot);
                    else if (!slot.Failed && slot.Loading == null && slot.Picture.Source == null) LoadPreview(slot);
                }
            });
        }

        private async void LoadPreview(PreviewSlot slot)
        {
            var source = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            slot.Loading = source;
            var token = source.Token;
            var item = slot.Item;
            try
            {
                await previewSlots.WaitAsync(token);
                try
                {
                    Action<BitmapImage, byte[]> show = (image, bytes) =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (slot.Loading != source || item.Peer != peer || !client.Mail.Available(item)) return;
                        bool follow = !inHistory && AtBottom();
                        slot.Animation?.Cancel();
                        slot.Animation?.Dispose();
                        slot.Animation = null;
                        slot.Picture.Source = image;
                        if (GifPlayback.Needed(bytes))
                        {
                            slot.Animation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                            GifPlayback.Start(slot.Picture, bytes, 240, slot.Animation.Token);
                        }
                        slot.Hint.Visibility = Visibility.Collapsed;
                        if (item.Card.PreviewWidth == 0 || item.Card.PreviewHeight == 0)
                        {
                            FitPreview(slot.Host, item.IsSticker, image.PixelWidth, image.PixelHeight);
                            if (follow && Messages.Items.Count > 0) FollowLast(Messages.Items.Last());
                        }
                    };
                    await ReadPreview(item, token, show);
                }
                finally { previewSlots.Release(); }
            }
            catch (Exception)
            {
                if (source != slot.Loading || token.IsCancellationRequested) return;
                slot.Failed = true;
                slot.Hint.Text = item.Type == 43 ? "播放视频" : item.IsSticker ? "表情加载失败，点按重试" : "图片加载失败，点按重试";
            }
            finally
            {
                if (slot.Loading == source) slot.Loading = null;
                source.Dispose();
            }
        }

        private async Task ReadPreview(ChatMessage item, CancellationToken token, Action<BitmapImage, byte[]> show)
        {
            var saved = CachedPreview(item);
            if (saved != null)
            {
                show(await PhotoTools.Preview(saved.Bytes, 380), saved.Bytes);
                return;
            }
            var account = client;
            bool sticker = item.IsSticker && item.Card.HasSticker;
            bool poster = false;
            if (item.InlineData?.Length > 0 && item.InlineData.Length <= 2 * 1024 * 1024)
            {
                try
                {
                    show(await PhotoTools.Preview(item.InlineData, 380), item.InlineData);
                    if (!sticker || StickerData.IsComplete(item.Card, item.InlineData)) return;
                    // The inline bytes may only be a still from a larger GIF.
                    // Keep them visible even if the full sticker can't be fetched.
                    poster = true;
                }
                catch (Exception) { token.ThrowIfCancellationRequested(); }
            }
            var thumbnail = item.Card.Thumbnail;
            var standard = item.Type == 3 ? item.Card.Primary : null;
            bool smallPicture = standard?.Valid == true && standard.Length <= 1048576;
            if (sticker)
            {
                try
                {
                    var data = await media.Emoji(item.Card, token);
                    token.ThrowIfCancellationRequested();
                    show(await PhotoTools.Preview(data, 380), data);
                    CachePreview(item, data, true);
                    return;
                }
                catch (Exception) when (poster || thumbnail?.Valid == true)
                {
                    token.ThrowIfCancellationRequested();
                    if (poster) return;
                }
            }
            if (thumbnail?.Valid == true)
            {
                try
                {
                    var bytes = await Task.Run(() => account.FetchAsync(item, thumbnail, cdn, token, null), token);
                    token.ThrowIfCancellationRequested();
                    show(await PhotoTools.Preview(bytes, 380), bytes);
                    CachePreview(item, bytes, false);
                    return;
                }
                catch (Exception) when (smallPicture) { token.ThrowIfCancellationRequested(); }
            }
            if (!smallPicture) throw new InvalidOperationException("没有缩略图");
            var copy = await Task.Run(() => account.FetchAsync(item, standard, cdn, token, null, 1048576), token);
            token.ThrowIfCancellationRequested();
            show(await PhotoTools.Preview(copy, 380), copy);
            CachePreview(item, copy, false);
        }
    }
}
