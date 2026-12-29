#if WINDOWS_UWP
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WeChat.Core;
using WeChat.Protocol;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media.Imaging;

namespace WeChat
{
    // Compiled only into the isolated test package. Never use a real transport here.
    public sealed partial class MainPage
    {
        private async Task Snapshot(FrameworkElement target, string name)
        {
            await Task.Delay(400);
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(target);
            var file = await ApplicationData.Current.LocalFolder.CreateFileAsync(name + ".png",
                CreationCollisionOption.ReplaceExisting);
            using (var stream = await file.OpenAsync(FileAccessMode.ReadWrite))
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, (await bitmap.GetPixelsAsync()).ToArray());
                await encoder.FlushAsync();
            }
        }

        private async Task CheckRoomUI()
        {
            var root = (Grid)Content;
            root.Width = 320;
            root.Height = 540;
            lifetime = new CancellationTokenSource();
            client = global::Program.Demo();
            hasMore = false;
            View(Inbox);
            Render();
            await Task.Delay(350);
            var id = global::Program.DemoRoom;
            peer = id;
            View(Chat);
            RenderChat();
            var last = Messages.Items.Last();
            LoadProfile(id);
            for (int i = 0; i < 100 && loading.Count > 0; i++) await Task.Delay(20);
            if (Messages.Items.Count != 4 || Messages.Items.Last() != last ||
                client.Mail.FindRoom(id) == null || MemberCount.Text != "(4)" || MemberCount.Visibility != Visibility.Visible)
                throw new Exception("room profile or in-place update failed");
            var line = (StackPanel)((ListViewItem)last).Content;
            var panel = ((Grid)line.Children.Last()).Children.OfType<StackPanel>().Single();
            if (((TextBlock)panel.Children.First()).Text != "林同学")
                throw new Exception("sender label not updated");
            await Snapshot(root, "room");
            await CheckVisibleRead();
            var testMessage = client.Mail.History(id).First(m => m.Type == 1);
            Translation(testMessage);
            await WaitDetail();
            Command("识别原文语种");
            if (ChildOf<ComboBox>(DetailBody).SelectedIndex != 0) throw new Exception("translation default");
            await Snapshot(root, "translation");
            GoBack();
            ScheduleReminder(testMessage);
            await WaitDetail();
            Command("10 分钟后");
            Command("24 小时后");
            GoBack();
            if (Modal || peer != id) throw new Exception("lost chat after tools");
            double empty = Draft.ActualHeight;
            Draft.Text = "你好，微信";
            await Snapshot(Composer, "input");
            if (Draft.ActualHeight != empty || empty < 44) throw new Exception("single line input height");
            Draft.Text = "第一行\r第二行";
            await Snapshot(Composer, "multiline");
            if (Draft.ActualHeight <= empty || Draft.ActualHeight > Draft.MaxHeight)
                throw new Exception("multiline input height");
            Draft.Text = new string('字', 256);
            Draft.SelectionStart = Draft.Text.Length;
            await Snapshot(Composer, "wrapped");
            if (Math.Abs(Draft.ActualHeight - Draft.MaxHeight) > 1 || Draft.SelectionStart != Draft.Text.Length)
                throw new Exception("wrapped input bounds");
            Draft.Text = "";
            GoBack();
            if (!((ChatRow)Rows.Items[0]).Summary.StartsWith("林同学：")) throw new Exception("room preview");
            await Snapshot(root, "inbox");
            Search_Click(null, null);
            await Snapshot(SearchPanel, "filter");
            Filter.Text = "骑行";
            await Snapshot(SearchPanel, "filtered");
            if (Filter.ActualHeight < 44 || Rows.Items.Count == 0) throw new Exception("search field");
            Search_Click(null, null);
            await MoreChecks(root);
            Sections.SelectedIndex = 1;
            await Task.Delay(450);
            if (!contacts || AddressBook.Items.Count == 0) throw new Exception("contacts pivot");
            Sections.SelectedIndex = 3;
            await Task.Delay(450);
            if (SearchToggle.Visibility != Visibility.Collapsed) throw new Exception("profile pivot");
            await Snapshot(root, "me");
            NewPeople();
            await WaitDetail();
            Command("在线查找");
            await Snapshot(root, "newpeople");
            GoBack();
            GroupDirectory();
            await WaitDetail();
            Command("发起群聊");
            Command("同步微信上的群聊");
            GoBack();
            WriteMoment_Click(null, null);
            await WaitDetail();
            Command("发表");
            if (ChildOf<ComboBox>(DetailBody)?.SelectedIndex != 0) throw new Exception("public by default");
            await Snapshot(root, "composepost");
            GoBack();
            FavoriteHome();
            await WaitDetail();
            Command("新建文字收藏").Press();
            await WaitDetail();
            if (DetailTitle.Text != "添加到收藏") throw new Exception("favorite navigation");
            Command("收藏");
            GoBack();
            await WaitDetail();
            if (DetailTitle.Text != "收藏") throw new Exception("favorites back");
            GoBack();
            ShellAlerts.Toasts = true;
            Notifications_Click(null, null);
            await Snapshot(root, "notifications");
            if (!Modal || DetailTitle.Text != "通知与后台同步") throw new Exception("missing notification settings");
            GoBack();
            OpenInbox();
            if (Sections.SelectedIndex != 0 || Category.SelectedIndex != 10 || Modal)
                throw new Exception("notification activation");
        }

        private static async Task<byte[]> TestPicture()
        {
            using (var memory = new InMemoryRandomAccessStream())
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, memory);
                var data = new byte[1920 * 1080 * 4];
                for (int i = 0; i < data.Length; i += 4)
                {
                    int x = (i / 4) % 1920, y = (i / 4) / 1920;
                    bool sun = ((x-1320)*(x-1320) + (y-360)*(y-360)) < 156*156;
                    bool hill = y > (650 + Math.Sin(x/270.0) * 90);
                    data[i] = (byte)(hill ? 91 : sun ? 60 : 229);
                    data[i+1] = (byte)(hill ? 143 : sun ? 190 : 143 + y/10);
                    data[i+2] = (byte)(hill ? 25 : sun ? 255 : 84 + y/6);
                    data[i+3] = 255;
                }
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    1920, 1080, 96, 96, data);
                await encoder.FlushAsync();
                return await PhotoTools.Bytes(memory, 4000000);
            }
        }

        private async Task WaitDetail()
        {
            for (int i = 0; i < 120 && featureBusy != 0; i++) await Task.Delay(25);
            if (featureBusy != 0) throw new Exception("detail request did not finish");
        }


        private async Task CheckStickerPanel(Grid root)
        {
            Emoji();
            await WaitDetail();
            Command("我的表情").Press();
            await WaitDetail();
            await Until(() => ChildrenOf<Image>(DetailBody).Count(x => x.Source != null) == 16, "saved previews");
            await Snapshot(root, "saved");
            Command("下一页").Press();
            await WaitDetail();
            Command("表情 17");
            Command("上一页").Press();
            await WaitDetail();
            Command("管理表情").Press();
            await WaitDetail();
            Command("表情 2").Press();
            Command("移到最前");
            Command("移动到所选位置");
            Command("从我的表情移除");
            await Snapshot(root, "managesticker");
            GoBack();
            await WaitDetail();
            Command("完成管理").Press();
            await WaitDetail();
            Command("表情 1").Press();
            await WaitDetail();
            if (DetailTitle.Text != "发送表情") throw new Exception("missing saved sticker preview");
            GoBack();
            await WaitDetail();
            Command("合集").Press();
            await WaitDetail();
            await Snapshot(root, "packs");
            var search = ChildrenOf<TextBox>(DetailBody).Single();
            search.Text = "晴";
            await Task.Delay(150);
            if (ChildrenOf<TestButton>(DetailBody).Any(b => b.Tag as string == "星空漫游"))
                throw new Exception("filter pack name");
            Command("晴天日记").Press();
            await WaitDetail();
            Command("下载整套");
            Command("移除合集");
            await Snapshot(root, "packdetail");
            Command("早上好").Press();
            await WaitDetail();
            if (DetailTitle.Text != "发送表情" || global::Program.DemoStickers != 2)
                throw new Exception("pack confirmation before send");
            Command("发送").Press();
            await Until(() => !sending && !Modal, "pack send");
            if (global::Program.DemoStickers != 3) throw new Exception("send sticker from pack");
            Emoji();
            await WaitDetail();
            Command("商店").Press();
            await WaitDetail();
            await Snapshot(root, "packstore");
            Command("加载更多").Press();
            await WaitDetail();
            Command("心情小镇 1");
            Command("下一页").Press();
            await WaitDetail();
            Command("心情小镇 13").Press();
            await WaitDetail();
            Command("添加到我的合集");
            Command("早上好").Press();
            if (DetailTitle.Text == "发送表情" || global::Program.DemoStickers != 3)
                throw new Exception("pack membership gate");
            GoBack();
            GoBack();
            await WaitDetail();
            if (Modal) throw new Exception("close sticker picker");
        }

        private sealed class TestButton : Button
        {
            internal new event RoutedEventHandler Click;
            internal TestButton() { base.Click += (s,e) => Click?.Invoke(s,e); }
            internal void Press()
            {
                if (!IsEnabled || Visibility != Visibility.Visible) throw new Exception("disabled button " + Content);
                Click?.Invoke(this, null);
            }
        }

        private sealed class OfflineMedia : System.Net.Http.HttpMessageHandler
        {
            internal static byte[] Image, Sticker;
            internal static int AvatarRequests;
            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
                System.Net.Http.HttpRequestMessage request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (request.RequestUri.Host != "sample.qpic.cn") throw new Exception("unexpected media address");
                if (request.RequestUri.AbsolutePath.StartsWith("/emoji/", StringComparison.Ordinal))
                    return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new System.Net.Http.ByteArrayContent(global::Program.DemoStickerFiles[int.Parse(request.RequestUri.Segments.Last())])
                    });
                if (request.RequestUri.AbsolutePath == "/retry" && AvatarRequests++ == 0)
                    return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.ByteArrayContent(
                        request.RequestUri.AbsolutePath == "/smile" ? Sticker : Image)
                });
            }
        }

        // A tiny, original 2-frame GIF. Clear the LZW table before every
        // sample so every index occupies three bits, regardless of the image.
        private static byte[] TestSticker(int variant = 0)
        {
            var gif = new System.Collections.Generic.List<byte>(Proto.Utf8.GetBytes("GIF89a"));
            gif.AddRange(new byte[] { 32,0,32,0,0x81,0,0, 0,0,0, 255,205,44, 70,44,20, 253,127,80 });
            if (variant > 0)
            {
                gif[16] = (byte)(115 + variant * 41 % 135);
                gif[17] = (byte)(150 + variant * 29 % 100);
                gif[18] = (byte)(70 + variant * 97 % 180);
            }
            gif.AddRange(new byte[]{33,255,11});
            gif.AddRange(Proto.Utf8.GetBytes("NETSCAPE2.0"));
            gif.AddRange(new byte[]{3,1,0,0,0});
            for (int frame = 0; frame < 2; frame++)
            {
                gif.AddRange(new byte[]{33,249,4,9, (byte)(frame == 0 ? 70 : 16),0,0,0,
                    44,0,0,0,0,32,0,32,0,0,2});
                var block = new System.Collections.Generic.List<byte>();
                int bits = 0, n = 0;
                Action<int> write = code =>
                {
                    bits |= code << n;
                    n += 3;
                    if (n >= 8) { block.Add((byte)bits); bits >>= 8; n -= 8; }
                };
                for (int y=0; y<32; y++) for (int x=0; x<32; x++)
                {
                    int dx = Math.Abs(x-16), dy = y-16;
                    int color = dx*dx+dy*dy <= 205 ? 1 : 0;
                    if (variant % 3 == 1 ? Math.Abs(dx-5) < 3 && y == 10 + Math.Abs(dx-5) :
                        Math.Abs(dx-5) <= 1 && (frame == 0 ? y >= 10 && y <= 13 : y == 12)) color = 2;
                    if (Math.Abs(dx-9) < 3 && Math.Abs(y-17) < 2) color = 3;
                    if (variant % 4 == 2 ? dx <= 5 && y == 22 - dx*dx/10 :
                        dx <= 6 && y >= 19 && y <= 23 - dx*dx/10) color = y <= 21 ? 2 : 3;
                    write(4);
                    write(color);
                }
                write(5);
                if (n != 0) block.Add((byte)bits);
                for (int i = 0; i < block.Count; i += 255)
                {
                    int count = Math.Min(255, block.Count - i);
                    gif.Add((byte)count);
                    gif.AddRange(block.GetRange(i,count));
                }
                gif.Add(0);
            }
            gif.Add(59);
            return gif.ToArray();
        }

        private static System.Collections.Generic.IEnumerable<T> ChildrenOf<T>(DependencyObject root)
            where T : DependencyObject
        {
            for (int i = 0; i < Windows.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var c = Windows.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
                if (c is T) yield return (T)c;
                foreach (var child in ChildrenOf<T>(c)) yield return child;
            }
        }

        private TestButton Command(string text)
        {
            UpdateLayout();
            var button = ChildrenOf<TestButton>(DetailBody).FirstOrDefault(b => (b.Content as string ?? b.Tag as string) == text);
            if (button == null) throw new Exception("command missing " + text);
            return button;
        }

        private static async Task Until(Func<bool> done, string name)
        {
            for (int i = 0; i < 240 && !done(); i++) await Task.Delay(25);
            if (!done()) throw new Exception("timeout " + name);
        }

        private async Task CheckMediaAndFriends(Grid root, byte[] picture, PhotoUpload prepared)
        {
            OfflineMedia.Image = prepared.Thumbnail;
            OfflineMedia.Sticker = TestSticker();
            global::Program.DemoStickerFiles = Enumerable.Range(0, 17).Select(TestSticker).ToArray();
            var layout = new GifLayout(OfflineMedia.Sticker);
            if (layout.Plays != 0 || layout.Frames.Count != 2) throw new Exception("looping GIF metadata");
            var loop = await Task.Run(() => GifPlayback.Decode(global::Program.PartialGif(), 200, lifetime.Token));
            if (loop.Pixels.Count != 4 ||
                BitConverter.ToString(loop.Pixels[1]) != "00-00-FF-FF-00-FF-00-FF-00-00-FF-FF" ||
                BitConverter.ToString(loop.Pixels[2]) != "00-00-FF-FF-00-00-FF-FF-FF-00-00-FF" ||
                BitConverter.ToString(loop.Pixels[3]) != "00-00-FF-FF-00-FF-00-FF-00-00-00-00")
                throw new Exception("partial GIF disposal " + string.Join(",", loop.Pixels.Select(x => BitConverter.ToString(x))));
            using (var cancel = new CancellationTokenSource())
            {
                var legacyImage = new Image();
                var player = GifPlayback.Play(legacyImage, OfflineMedia.Sticker, 240, cancel.Token);
                await Until(() => legacyImage.Source is WriteableBitmap, "legacy GIF display");
                var buffer = ((WriteableBitmap)legacyImage.Source).PixelBuffer;
                var firstFrame = buffer.ToArray();
                await Until(() => !firstFrame.SequenceEqual(buffer.ToArray()), "legacy GIF advances");
                cancel.Cancel();
                await player;
                var replacement = new BitmapImage();
                var other = GifPlayback.Play(legacyImage, OfflineMedia.Sticker, 240, lifetime.Token);
                legacyImage.Source = replacement;
                await other;
                if (legacyImage.Source != replacement) throw new Exception("recycled GIF target overwritten");
            }
            var oversized = global::Program.PartialGif();
            oversized[7] = oversized[9] = 12;
            var still = await PhotoTools.Preview(oversized,380);
            if (still.PixelWidth > 3 || still.PixelHeight > 1 || GifPlayback.Native && still.IsAnimatedBitmap)
                throw new Exception("large logical screen needs a static preview");
            using (var stream = await PhotoTools.StreamOf(OfflineMedia.Sticker))
                if ((await BitmapDecoder.CreateAsync(stream)).FrameCount != 2) throw new Exception("GIF fixture");
            if (!CdnChannel.CompleteJpeg(prepared.Standard) || !CdnChannel.CompleteJpeg(prepared.Thumbnail))
                throw new Exception("system JPEG recognition");
            if (SyncThread.Visibility != Visibility.Visible || Action.Content.ToString() != "详情")
                throw new Exception("toolbar layout");
            var smile = OfflineMedia.Sticker;
            OfflineMedia.AvatarRequests = 0;
            const string avatar = "https://sample.qpic.cn/retry";
            if (await media.Avatar(avatar, lifetime.Token) != null ||
                await media.Avatar(avatar, lifetime.Token) == null || OfflineMedia.AvatarRequests != 2)
                throw new Exception("failed avatar was cached");
            var message = client.Mail.RecordMedia(new ChatMessage("me","alice",4251,
                (uint)DateTimeOffset.Now.ToUnixTimeSeconds(),47,"<msg><emoji md5='" + CdnChannel.Digest(smile) +
                "' len='" + smile.Length + "' width='32' height='32' cdnurl='http://sample.qpic.cn/smile'/></msg>",
                prepared.Thumbnail));
            RenderChat();
            ToBottom();
            await Until(() => previews.Any(p => p.Item == message && p.Picture.Source != null), "automatic GIF preview");
            await Until(() => CachedPreview(message)?.FullSticker == true, "replace static poster with original GIF");
            await Snapshot(root,"stickers");
            var slot = previews.Single(p => p.Item == message);
            if (Windows.Foundation.Metadata.ApiInformation.IsPropertyPresent("Windows.UI.Xaml.Media.Imaging.BitmapImage", "IsAnimatedBitmap")
                && !((Windows.UI.Xaml.Media.Imaging.BitmapImage)slot.Picture.Source).IsAnimatedBitmap)
                throw new Exception("GIF animation lost");
            if (slot.Host.ActualWidth > 116 || slot.Host.ActualWidth < 24 || slot.Hint.Visibility != Visibility.Collapsed ||
                !previews.Any(p => p.Item.Type == 3 && p.Picture.Source != null) ||
                CachedPreview(message)?.FullSticker != true) throw new Exception("inline media layout");
            OpenCard(message);
            await WaitDetail();
            if (!Modal || DetailTitle.Text != "表情") throw new Exception("sticker enlargement");
            GoBack();
            messageScroll.ChangeView(null,0,null,true);
            await Until(() => slot.Picture.Source == null,"release offscreen");
            ToBottom();
            await Until(() => slot.Picture.Source != null,"restore thumbnail");
            ShowProfile("alice");
            await WaitDetail();
            await Snapshot(root,"friend");
            Command("查找聊天记录");
            Command("加入黑名单");
            Command("设为星标朋友");
            Command("设置备注").Press();
            await Snapshot(root,"remark");
            var box = ChildOf<TextBox>(DetailBody);
            if (box.Text != "备注" || Command("保存").IsEnabled) throw new Exception("current remark");
            box.Text = "";
            await Until(() => Command("保存").IsEnabled, "clear remark");
            GoBack();
            await WaitDetail();
            Command("朋友权限").Press();
            await Snapshot(root,"permissions");
            if (ChildrenOf<TestButton>(DetailBody).Count() != 3) throw new Exception("friend permissions");
            GoBack();
            await WaitDetail();
            Command("朋友圈").Press();
            await WaitDetail();
            await Snapshot(root, "album");
            var list = ChildOf<ListView>(DetailBody);
            if (list == null || list.Items.Count != 2 || !DetailTitle.Text.EndsWith("的朋友圈") ||
                !ChildrenOf<TextBlock>(list).Any(b => b.Text.Contains("下次一起")) ||
                ChildrenOf<Image>(list).Count(im => im.Source != null) < 3) throw new Exception("album images and responses");
            var entry = (PostEntry)list.Items[0];
            var replies = entry.Post.Responses;
            if (!CommentMenu(entry,replies[0],lifetime.Token).Items.OfType<MenuFlyoutItem>().Select(m => m.Text)
                .SequenceEqual(new[]{"回复","复制评论"}) ||
                CommentMenu(entry,replies[1],lifetime.Token).Items.Count != 1)
                throw new Exception("reply requires an ID, removal requires an own comment");
            if (ValidComment(" \r\n") || ValidComment("\ud800") || ValidComment(new string('友',22000)))
                throw new Exception("invalid comment accepted");
            if ((string)Command("赞 1").Content != "赞 1" || !Command("评论 2").IsEnabled)
                throw new Exception("album reaction controls");
            var unavailable = new PostEntry { View = entry.View, Post = entry.Post, Unavailable = true };
            if (PostActions(unavailable, lifetime.Token).Children.OfType<Button>().Any() ||
                !CommentMenu(unavailable, replies[0], lifetime.Token).Items.OfType<MenuFlyoutItem>()
                    .Select(m => m.Text).SequenceEqual(new[] { "复制评论" }))
                throw new Exception("unavailable post has active reactions");
            var reactionText = CommentInput();
            var confirmation = PostConfirmation(entry.Post, MomentAction.Comment, null, reactionText);
            if (confirmation.IsPrimaryButtonEnabled || confirmation.PrimaryButtonText != "发送")
                throw new Exception("blank comment allowed");
            bool opened = false;
            confirmation.Opened += (s,e) => opened = true;
            var pending = confirmation.ShowAsync();
            try
            {
                await Until(() => opened, "comment dialog on screen");
                // Wait for focus and template initialization to finish. Assigning
                // Text in the Opened turn can be lost when the dialog gets focus.
                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () => confirmation.UpdateLayout());
                await Task.Delay(150);
                reactionText.Text = "想去看看";
                await Until(() => confirmation.IsPrimaryButtonEnabled, "comment can be confirmed");
                await Snapshot((FrameworkElement)confirmation.Content, "comment");
                reactionText.Text = "   ";
                await Until(() => !confirmation.IsPrimaryButtonEnabled, "empty comment disabled");
            }
            finally { confirmation.Hide(); }
            if (await pending == ContentDialogResult.Primary) throw new Exception("closing must cancel comment");
            var prompt = PostConfirmation(entry.Post, MomentAction.Like, null, null);
            if (prompt.SecondaryButtonText != "取消" || prompt.PrimaryButtonText != "确定")
                throw new Exception("like confirmation");
            ReplacePost(entry.View, entry.Post);
            await Task.Delay(250);
            if (entry == list.Items[0] || list.Items.Count != 2) throw new Exception("replace only one moment");
            entry = (PostEntry)list.Items[0];
            OpenPostMedia(entry.Post.Media[0]);
            await Until(() => ChildOf<ScrollViewer>(ViewerBody) != null, "album zoom");
            GoBack();
            if (!Modal || viewerSource != null || ChildOf<ListView>(DetailBody) != list)
                throw new Exception("preserve album on back");
            Command("更早的动态").Press();
            await WaitDetail();
            if (entry.View.Page.More || entry.View.Next.Visibility != Visibility.Collapsed)
                throw new Exception("album stop");
            GoBack();
            await WaitDetail();
            if (DetailTitle.Text != "详细资料") throw new Exception("album back");
            GoBack();
            Emoji();
            if ((string)DetailAction.Content != "本地表情") throw new Exception("sticker picker entry");
            await ConfirmAttachment("微笑.gif", smile, null, await PhotoTools.StickerPoster(smile));
            await Snapshot(root, "sendsticker");
            if ((string)DetailTitle.Text != "发送表情" || global::Program.DemoStickers != 0)
                throw new Exception("sticker confirmation required");
            GoBack();
            await ConfirmAttachment("微笑.gif", smile, await PhotoTools.Prepare(smile));
            Command("改为发送表情").Press();
            await Until(() => DetailTitle.Text == "发送表情", "switch from photo to sticker");
            if (global::Program.DemoStickers != 0) throw new Exception("unexpected sticker submission");
            Command("发送").Press();
            await Until(() => !sending && !Modal, "sticker commit");
            if (global::Program.DemoStickers != 1 || !client.Mail.History("alice").Any(m => m.ServerId == 9801 && m.IsSticker))
                throw new Exception("native sticker receipt");
            await ForwardSticker("alice", message, lifetime.Token);
            if (global::Program.DemoStickers != 2) throw new Exception("forward native sticker");
            await CheckStickerPanel(root);
            await CheckBatch(root,picture,prepared);
            await CheckContactCardUi(root);
            var record = client.Mail.RecordMedia(new ChatMessage("me", "alice", 9923,
                (uint)DateTimeOffset.Now.ToUnixTimeSeconds(), 49, "<appmsg><type>40</type><realinnertype>19</realinnertype>" +
                "<recorditem><recordinfo><datalist><dataitem datatype='1'><datadesc>集合</datadesc>" +
                "</dataitem></datalist></recordinfo></recorditem></appmsg>"));
            RenderChat();
            Draft.Text = "测试草稿";
            replyTo = record;
            ShowComposition();
            OpenCard(record);
            await Snapshot(root, "historydetail");
            if (DetailTitle.Text != "聊天记录" || !ChildrenOf<TextBlock>(DetailBody).Any(b => b.Text.Contains("集合")))
                throw new Exception("inline history details " + DetailTitle.Text + " / " + record.Card.Transcript);
            client.Mail.Revoke(record);
            RenderChat();
            if (Modal || replyTo != null || Draft.Text != "测试草稿") throw new Exception("recall while detail open");
            Draft.Text = "";
        }

        private async Task CheckContactCardUi(Grid root)
        {
            if (!ComposerMenu().Items.OfType<MenuFlyoutItem>().Select(x=>x.Text)
                .SequenceEqual(new[]{"图片","视频","文件","表情","名片"})) throw new Exception("unexpected composer tools");
            await client.ProfileAsync("sun", lifetime.Token);
            ChooseCard();
            await Snapshot(root,"cardpicker");
            var list = ChildOf<ListView>(DetailBody);
            var search = ChildOf<TextBox>(DetailBody);
            search.Text = "sunflow";
            await Until(() => list.Items.Count == 1, "card contact filter");
            var selection = (ChatRow)list.Items[0];
            if (selection.Name != "私有备注" || selection.Id != "sun") throw new Exception("private selection label");
            PreviewCard(selection.Id);
            await WaitDetail();
            await Snapshot(root,"sendcard");
            if (global::Program.DemoCards != 0 ||
                ChildrenOf<TextBlock>(DetailBody).Any(t => t.Text.Contains("私有")) ||
                !ChildrenOf<TextBlock>(DetailBody).Any(t => t.Text == "向日葵") ||
                !ChildrenOf<Image>(DetailBody).Any(i => i.Source != null))
                throw new Exception("only public data on the card preview");
            Command("取消").Press();
            if (Modal || global::Program.DemoCards != 0) throw new Exception("cancelled card sent");
            ChooseCard();
            PreviewCard(selection.Id);
            await WaitDetail();
            Command("发送名片").Press();
            await Until(() => !sending && !Modal,"send confirmed card");
            await Snapshot(root,"contactbubble");
            if (global::Program.DemoCards != 1 || shown.Single(m => m.ServerId == 9901).Card.Title != "向日葵" ||
                !ChildrenOf<TextBlock>(Messages).Any(t => t.Text == "微信名片"))
                throw new Exception("missing card bubble");
        }

        private async Task CheckBatch(Grid root, byte[] picture, PhotoUpload prepared)
        {
            var temp = ApplicationData.Current.TemporaryFolder;
            var files = new StorageFile[3];
            var data = new[]{picture, prepared.Standard, prepared.Thumbnail};
            string[] names = { "日落.png", "湖岸.jpg", "周末骑行.jpg" };
            for (int i = 0; i < 3; i++)
            {
                files[i] = await temp.CreateFileAsync(names[i], CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteBytesAsync(files[i], data[i]);
            }
            global::Program.DemoHashes.Clear();
            global::Program.DemoSubmissions = global::Program.RejectPhoto = 0;
            await ConfirmPhotos(files);
            await Snapshot(root, "selectphotos");
            if (!Command("发送 (3)").IsEnabled || ChildrenOf<Image>(DetailBody).Count(b => b.Source != null) < 3)
                throw new Exception("batch review");
            ChildrenOf<TestButton>(DetailBody).Where(b => b.Content as string == "移除").ElementAt(1).Press();
            var thumbnails = ChildrenOf<TestButton>(DetailBody).Where(b => b.Content is Image).ToList();
            if (thumbnails.Count != 2) throw new Exception("removed thumbnail");
            thumbnails[0].Press();
            await Until(() => ChildOf<ScrollViewer>(ViewerBody) != null,"open selected photo");
            Func<string,TestButton> review = title => ChildrenOf<TestButton>(ViewerBody)
                .Single(b => b.Content as string == title);
            if (review("前移").IsEnabled || review("上一张").IsEnabled) throw new Exception("first photo bounds");
            review("后移").Press();
            await Snapshot(root,"sortphotos");
            if (PostViewerTitle.Text != "图片 2 / 2" || review("下一张").IsEnabled || review("后移").IsEnabled)
                throw new Exception("move selected photo");
            review("上一张").Press();
            await Until(() => ChildOf<ScrollViewer>(ViewerBody) != null,"previous selected photo");
            if (PostViewerTitle.Text != "图片 1 / 2") throw new Exception("previous photo");
            review("下一张").Press();
            GoBack();
            await Task.Delay(120);
            if (!Modal || viewerSource != null || ViewerBody.Children.Count != 0 ||
                ChildrenOf<TestButton>(DetailBody).First(b => b.Content is Image) != thumbnails[1])
                throw new Exception("return from preview must keep the new order");
            ChildOf<CheckBox>(DetailBody).IsChecked = true;
            Command("发送 (2)").Press();
            await Until(() => !sending, "batch commit");
            if (Modal || !global::Program.DemoHashes.SequenceEqual(new[] { CdnChannel.Digest(data[2]), CdnChannel.Digest(data[0]) }))
                throw new Exception("batch order");
            global::Program.RejectPhoto = 4;
            await ConfirmPhotos(files);
            Command("发送 (3)").Press();
            await Until(() => !sending, "batch failure");
            await Snapshot(root,"batcherror");
            if (global::Program.DemoSubmissions != 4 || !Modal ||
                !ChildrenOf<TextBlock>(DetailBody).Any(b => b.Text.Contains("已确认 1 / 3")))
                throw new Exception("unconfirmed upload must stop submission");
            GoBack();
            await ConfirmPhotos(files);
            await FileIO.WriteBytesAsync(files[0], data[2]);
            Command("发送 (3)").Press();
            await Until(() => !sending, "batch file change");
            if (global::Program.DemoSubmissions != 4 || !Modal) throw new Exception("changed photo submitted");
            GoBack();
        }

        private async Task MoreChecks(Grid root)
        {
            var id = global::Program.DemoRoom;
            PinGroup_Click(null, null);
            if (conversationRows.Any(x => x.Id == id) || PinGroup.Visibility != Visibility.Visible)
                throw new Exception("collapse");
            PinGroup_Click(null, null);
            if (conversationRows[0].Id != id) throw new Exception("expand");
            ShowProfile(id);
            await WaitDetail();
            if (!Modal || DetailTitle.Text != "群聊信息") throw new Exception("group profile");
            await Snapshot(root, "profile");
            ShowMembers(client.Mail.FindRoom(id), () => ShowProfile(id));
            await Snapshot(root, "members");
            var roster = ChildOf<ListView>(DetailBody);
            var memberSearch = ChildOf<TextBox>(DetailBody);
            memberSearch.Text = "小林";
            await Task.Delay(120);
            if (roster.Items.Count != 1 || ((ChatRow)roster.Items[0]).Name != "林同学") throw new Exception("roster filter");
            GoBack();
            await WaitDetail();
            if (DetailTitle.Text != "群聊信息") throw new Exception("return to profile");
            GoBack();
            if (Modal || peer != null) throw new Exception("profile close");
            global::Program.PopulateHistory(client);
            SearchMessages(null, "向日葵");
            await Snapshot(root, "search");
            var results = ChildOf<ListView>(DetailBody);
            if (results.Items.Count != 2 || !results.Items.Cast<ChatRow>().Any(x => x.Summary.Contains("向日葵")) ||
                !results.Items.Cast<ChatRow>().Any(x => x.Name == "向日葵"))
                throw new Exception("global search result");
            OpenThread("alice", 1012);
            if (Modal || !inHistory || shown.All(m => m.ServerId != 1012)) throw new Exception("jump to history");
            await Snapshot(root, "jump");
            var target = (ListViewItem)Messages.Items[shown.Count - 1 - shown.ToList().FindIndex(m => m.ServerId == 1012)];
            var top = target.TransformToVisual(Messages).TransformPoint(new Windows.Foundation.Point()).Y;
            if (top < -1 || top + target.ActualHeight > Messages.ActualHeight + 1)
                throw new Exception("search hit not visible " + top + " vs " + Messages.ActualHeight);
            Later_Click(null, null);
            if (skipMessages < 1 || Earlier.Visibility != Visibility.Visible) throw new Exception("page to more recent");
            Earlier_Click(null, null);
            Jump_Click(null, null);
            if (inHistory || skipMessages != 0 || shown.Count != 100) throw new Exception("back to latest");
            GoBack();
            var picture = await TestPicture();
            var prepared = await Task.Run(() => PhotoTools.Prepare(picture));
            if (prepared.Width != 1600 || prepared.Height != 900 || prepared.ThumbWidth != 240 || prepared.ThumbHeight != 135 ||
                PhotoTools.Extension(prepared.Standard) != ".jpg" || PhotoTools.Extension(picture) != ".png" ||
                PhotoTools.SafeName(@"..\..\CON:") != "_CON" || PhotoTools.SafeName("x\u202e.txt") != "x.txt")
                throw new Exception("prepare photo or safe name");
            var audio = VoiceCodec.Encode(Enumerable.Range(0,16000).Select(i => (short)(Math.Sin(i / 11.0) * 14500)).ToArray());
            global::Program.PopulateCards(client, audio, prepared.Thumbnail);
            OpenThread("alice");
            await Snapshot(root, "cards");
            var last = (ListViewItem)Messages.Items.Last();
            var end = last.TransformToVisual(Messages).TransformPoint(new Windows.Foundation.Point(0, last.ActualHeight));
            if (end.Y > Messages.ActualHeight + 1 || end.Y <= 0)
                throw new Exception("last thumbnail clipped " + end.Y + " vs " + Messages.ActualHeight +
                    " scroll " + messageScroll?.VerticalOffset + " / " + messageScroll?.ScrollableHeight);
            var sample = shown.Single(m => m.ServerId == 3001);
            OpenCard(sample);
            if (DetailTitle.Text != "文件") throw new Exception("file info");
            await Snapshot(root, "file");
            GoBack();
            OpenCard(shown.Single(m => m.ServerId == 3004));
            await WaitDetail();
            if (DetailTitle.Text != "缩略图") throw new Exception("embedded thumbnail");
            GoBack();
            await ConfirmAttachment("photo.png", picture, prepared);
            if (!Modal || DetailTitle.Text != "发送图片") throw new Exception("confirm photo");
            await Snapshot(root, "photo");
            GoBack();
            await PresentImage(shown.First(), picture, true, lifetime.Token);
            await Snapshot(root, "picture");
            GoBack();
            Voice_Click(null, null);
            if (!voiceMode || recording || microphone != null) throw new Exception("microphone must start explicitly");
            await Snapshot(root, "voice");
            GoBack();
            if (recording || microphone != null) throw new Exception("microphone still running");
            AudioPlayer.IsMuted = true;
            PlayVoice(shown.Single(m => m.ServerId == 3003));
            await WaitDetail();
            await Task.Delay(130);
            if (playingMessage == null || playing == null) throw new Exception("voice playback " + SendStatus.Text);
            StopPlayback();
            await CheckMediaAndFriends(root, picture, prepared);
            GoBack();
            await Until(() => previews.Count == 0, "clear thread previews");
            Moments_Click(null,null);
            await WaitDetail();
            await Snapshot(root,"timeline");
            if (feed?.Ids.Count != 2 || Posts.Items.Count != 2) throw new Exception("timeline rows");
            GoBack();
            if (feed != null || Posts.Items.Count != 0 || Timeline.Visibility == Visibility.Visible)
                throw new Exception("release timeline");
            client.Mail.Apply(global::Program.FoldPage(), client.Mail.Cursor);
            Render();
            if (FoldGroup.Visibility != Visibility.Visible || conversationRows.Any(x => x.Id == "sun"))
                throw new Exception("server fold");
            FoldGroup_Click(null, null);
            if (conversationRows[0].Id != "sun") throw new Exception("expand folded");
            await Snapshot(root, "fold");
            FoldGroup_Click(null, null);
        }
    }
}
#endif
