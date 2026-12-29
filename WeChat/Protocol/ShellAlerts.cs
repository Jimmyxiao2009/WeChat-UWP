using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using WeChat.Core;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;
namespace WeChat.Protocol
{
    internal static class ShellAlerts
    {
        private static IDictionary<string, object> Settings => ApplicationData.Current.LocalSettings.Values;
        private static bool Enabled(string name)
        {
            object value;
            return !Settings.TryGetValue(name, out value) || !false.Equals(value);
        }
        internal static bool Toasts { get => Enabled("toasts"); set => Settings["toasts"] = value; }
        internal static bool Tiles { get => Enabled("tiles"); set => Settings["tiles"] = value; }

        internal static bool ToastAvailable
        {
            get
            {
                try { return ToastNotificationManager.CreateToastNotifier().Setting == NotificationSetting.Enabled; }
                catch (Exception) { return false; }
            }
        }

        private static XmlDocument Xml(string xml)
        {
            var document = new XmlDocument();
            document.LoadXml(xml);
            return document;
        }

        // Failures in one Windows shell service must not break the other two,
        // interrupt message sync or trigger an automatic delivery retry.
        internal static bool Publish(AlertSummary summary, bool refreshTile = true, bool dismiss = false)
        {
            bool ok = true;
            if (refreshTile)
            {
                bool clear = !Tiles || summary.Messages == 0;
                try
                {
                    var badge = BadgeUpdateManager.CreateBadgeUpdaterForApplication();
                    if (clear) badge.Clear();
                    else badge.Update(new BadgeNotification(Xml(summary.BadgeXml)) {
                        ExpirationTime = DateTimeOffset.UtcNow.AddHours(24)
                    });
                }
                catch (Exception) { ok = false; }
                try
                {
                    var tile = TileUpdateManager.CreateTileUpdaterForApplication();
                    if (clear) tile.Clear();
                    else tile.Update(new TileNotification(Xml(summary.TileXml)) {
                        ExpirationTime = DateTimeOffset.UtcNow.AddHours(24)
                    });
                }
                catch (Exception) { ok = false; }
            }
            try
            {
                if (!Toasts || summary.Messages == 0 || dismiss)
                    ToastNotificationManager.History.Remove("messages", "inbox");
                if (Toasts && summary.Arrivals > 0 && summary.Messages > 0 && ToastAvailable)
                {
                    var toast = new ToastNotification(Xml(summary.ToastXml)) {
                        Tag = "messages", Group = "inbox", ExpirationTime = DateTimeOffset.Now.AddHours(4)
                    };
                    ToastNotificationManager.CreateToastNotifier().Show(toast);
                }
            }
            catch (Exception) { ok = false; }
            return ok;
        }

        internal static void Clear() => Publish(new AlertSummary());
    }
}
