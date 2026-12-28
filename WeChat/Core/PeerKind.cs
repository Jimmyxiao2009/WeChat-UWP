using System;
using System.Collections.Generic;

namespace WeChat.Core
{
    public enum PeerKind { Personal, Group, Official, Service, Enterprise, MiniProgram, System, Unclassified, Photo }

    public static class PeerClassifier
    {
        private static readonly HashSet<string> BuiltIn = new HashSet<string>(StringComparer.Ordinal)
        {
            "weixin", "newsapp", "notifymessage", "notification_messages", "brandprivatemsg@hardcode",
            "mphelper", "readerapp", "qqsafe", "fmessage", "medianote", "floatbottle", "qqmail",
            "tmessage", "qmessage", "feedsapp", "voip", "voipapp", "weixinreminder", "weixinout",
            "weixinguanhaozhushou", "weixinsrc", "masssendapp", "message_fold", "weixinsports",
            "officialaccounts", "brandsessionholder", "brandservicesessionholder"
        };

        public static PeerKind Classify(string id, Contact contact)
        {
            if (id == "filehelper") return PeerKind.Personal;
            if (id.EndsWith("@app", StringComparison.Ordinal)) return PeerKind.MiniProgram;
            if (id.EndsWith("@openim", StringComparison.Ordinal) || id.EndsWith("@im.chatroom", StringComparison.Ordinal) ||
                id.EndsWith("@kefu.openim", StringComparison.Ordinal) || id.EndsWith("@qy_u", StringComparison.Ordinal) ||
                id.EndsWith("@qy_g", StringComparison.Ordinal)) return PeerKind.Enterprise;
            if (ChatMessage.Group(id)) return PeerKind.Group;
            if (BuiltIn.Contains(id)) return PeerKind.System;
            if (contact?.BusinessType == 1) return PeerKind.Service;
            if (contact?.BusinessType == 0) return PeerKind.Official;
            if (contact?.BusinessType == 5) return PeerKind.Photo;
            if (contact?.BusinessType == 2 || contact?.BusinessType == 3)
                return PeerKind.Enterprise;
            if (contact?.BusinessType != null || id.StartsWith("gh_", StringComparison.Ordinal) ||
                id.StartsWith("phacct_", StringComparison.Ordinal)) return PeerKind.Unclassified;
            return PeerKind.Personal;
        }

        internal static int? Business(Proto record)
        {
            var flag = record.Optional(24);
            if (flag == null || (flag.Value & 8) == 0) return null;
            var extra = record.MaybeBytes(42);
            if (extra == null) return 0;
            var raw = new Proto(extra).MaybeBytes(2);
            if (raw == null || raw.Length == 0) return 0;
            if (raw.Length > 256 * 1024) return -1;
            var text = Proto.Utf8.GetString(raw);
#if WINDOWS_UWP
            Windows.Data.Json.JsonObject json;
            if (!Windows.Data.Json.JsonObject.TryParse(text, out json)) return -1;
            if (!json.ContainsKey("ServiceType")) return 0;
            var field = json.GetNamedValue("ServiceType");
            if (field.ValueType != Windows.Data.Json.JsonValueType.Number) return -1;
            double value = field.GetNumber();
            return value >= 0 && value <= int.MaxValue && value == Math.Truncate(value) ? (int)value : -1;
#else
            try
            {
                using (var doc = System.Text.Json.JsonDocument.Parse(text))
                {
                    if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return -1;
                    System.Text.Json.JsonElement field;
                    if (!doc.RootElement.TryGetProperty("ServiceType", out field)) return 0;
                    int value;
                    return field.ValueKind == System.Text.Json.JsonValueKind.Number && field.TryGetInt32(out value)
                        && value >= 0 ? value : -1;
                }
            }
            catch (System.Text.Json.JsonException) { return -1; }
#endif
        }
    }
}
