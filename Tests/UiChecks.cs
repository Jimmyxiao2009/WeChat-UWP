#if WINDOWS_UWP
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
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
            Sections.SelectedIndex = 1;
            await Task.Delay(450);
            if (!contacts || AddressBook.Items.Count == 0) throw new Exception("contacts pivot");
            Sections.SelectedIndex = 3;
            await Task.Delay(450);
            if (SearchToggle.Visibility != Visibility.Collapsed) throw new Exception("profile pivot");
        }
    }
}
#endif
