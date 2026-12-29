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

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            var frame = Window.Current.Content as Frame;
            if (frame == null)
            {
                frame = new Frame();
                Window.Current.Content = frame;
            }

            if (frame.Content == null)
            {
                frame.Navigate(typeof(MainPage), args.Arguments);
            }

            Window.Current.Activate();
            if (args.Arguments == "check-network" && frame.Content is MainPage page)
                page.CheckNetwork();
            if ((args.Arguments == "check-chat" || args.Arguments == "check-chat-moments") && frame.Content is MainPage chat)
                chat.CheckChat(true, args.Arguments == "check-chat-moments");
        }
    }
}
