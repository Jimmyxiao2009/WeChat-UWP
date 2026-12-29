using Windows.ApplicationModel.Activation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace WeChat
{
    sealed partial class App : Application
    {
        public App()
        {
            InitializeComponent();
            Suspending += async (sender, args) =>
            {
                var deferral = args.SuspendingOperation.GetDeferral();
                try
                {
                    var page = (Window.Current.Content as Frame)?.Content as MainPage;
                    if (page != null) await page.BeforeSuspend();
                }
                finally { deferral.Complete(); }
            };
            Resuming += (sender, args) => ((Window.Current.Content as Frame)?.Content as MainPage)?.AfterResume();
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args) => Launch(args.Arguments);

        protected override void OnActivated(IActivatedEventArgs args)
        {
            if (args is ToastNotificationActivatedEventArgs toast && toast.Argument == "inbox")
                Launch("inbox");
            else base.OnActivated(args);
        }

        private void Launch(string arguments)
        {
            var frame = Window.Current.Content as Frame;
            if (frame == null)
            {
                frame = new Frame();
                Window.Current.Content = frame;
            }

            if (frame.Content == null)
            {
                frame.Navigate(typeof(MainPage), arguments);
            }

            if (arguments == "inbox" && frame.Content is MainPage inbox) inbox.OpenInbox();
            Window.Current.Activate();
            if (arguments == "check-network" && frame.Content is MainPage page)
                page.CheckNetwork();
            var command = arguments ?? "";
            bool background = command.EndsWith("-background", System.StringComparison.Ordinal);
            if (background) command = command.Substring(0, command.Length - "-background".Length);
            if ((command == "check-chat" || command == "check-chat-moments" ||
                command == "check-chat-stickers" || command == "check-chat-moments-stickers") &&
                frame.Content is MainPage chat)
                chat.CheckChat(true, command.Contains("-moments"), command.Contains("-stickers"), background);
        }
    }
}
