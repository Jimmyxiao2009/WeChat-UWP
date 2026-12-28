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
                client.Mail.FindRoom(id) == null || !Title.Text.Contains("(4)"))
                throw new Exception("room profile or in-place update failed");
            var line = (StackPanel)((ListViewItem)last).Content;
            var panel = ((Grid)line.Children.Last()).Children.OfType<StackPanel>().Single();
            if (((TextBlock)panel.Children.First()).Text != "林同学")
                throw new Exception("sender label not updated");
            await Snapshot(root, "room");
            GoBack();
            if (!((ChatRow)Rows.Items[0]).Summary.StartsWith("林同学：")) throw new Exception("room preview");
            await Snapshot(root, "inbox");
            await MoreChecks(root);
            Sections.SelectedIndex = 1;
            await Task.Delay(450);
            if (!contacts || AddressBook.Items.Count == 0) throw new Exception("contacts pivot");
            Sections.SelectedIndex = 3;
            await Task.Delay(450);
            if (SearchToggle.Visibility != Visibility.Collapsed) throw new Exception("profile pivot");
            await Snapshot(root, "me");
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
            GoBack();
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
