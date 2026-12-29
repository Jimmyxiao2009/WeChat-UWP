using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    using System.Xml.Linq;
#if WINDOWS_UWP
    using Windows.Data.Json;
#else
    using System.Text.Json;
#endif

    internal sealed class ServiceJson
    {
#if WINDOWS_UWP
        private JsonObject data;
        internal ServiceJson(string json) { data = JsonObject.Parse(json); }
        internal string Get(string key)
        {
            if (!data.ContainsKey(key)) return null;
            var value = data.GetNamedValue(key);
            return value.ValueType == JsonValueType.String ? value.GetString() : value.Stringify();
        }
        internal IEnumerable<ServiceJson> Items(string key)
        {
            if (!data.ContainsKey(key)) yield break;
            foreach (var row in data.GetNamedArray(key)) yield return new ServiceJson(row.Stringify());
        }
#else
        private JsonElement data;
        internal ServiceJson(string json)
        {
            using (var doc = JsonDocument.Parse(json)) data = doc.RootElement.Clone();
        }
        internal string Get(string key)
        {
            JsonElement element;
            return data.TryGetProperty(key, out element) ? element.ToString() : null;
        }
        internal IEnumerable<ServiceJson> Items(string key)
        {
            JsonElement array;
            if (!data.TryGetProperty(key, out array)) yield break;
            foreach (var row in array.EnumerateArray()) yield return new ServiceJson(row.GetRawText());
        }
#endif
        // Windows.Data.Json represents numeric literals as doubles. Larger IDs must be strings.
        internal string ExactId(string key)
        {
            var text = Get(key);
#if WINDOWS_UWP
            bool numeric = data.ContainsKey(key) && data.GetNamedValue(key).ValueType == JsonValueType.Number;
#else
            JsonElement value;
            bool numeric = data.TryGetProperty(key, out value) && value.ValueKind == JsonValueKind.Number;
#endif
            ulong id;
            Require(ulong.TryParse(text, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out id) && (!numeric || id < 9007199254740992UL),
                "服务端返回的编号无法精确读取");
            return text;
        }

        internal uint Number(string key)
        {
            uint n;
            return uint.TryParse(Get(key), out n) ? n : 0;
        }
    }

    internal sealed class ServiceButton
    {
        internal string Owner, Caption, Key;
        internal uint Id;
        internal Uri Link;
    }

    internal sealed class ServiceInfo
    {
        internal string Name, Signature, AppId, Checksum;
        internal uint Version;
        internal List<ServiceButton> Menu = new List<ServiceButton>();

        internal void Buttons(string owner, IEnumerable<ServiceJson> rows, string prefix)
        {
            foreach (var row in rows.Take(32))
            {
                string name = MessageCard.Clean(row.Get("name"), 64);
                if (string.IsNullOrEmpty(name)) continue;
                string caption = prefix + name;
                var button = new ServiceButton { Owner = owner, Caption = caption, Id = row.Number("id") };
                if (row.Get("type") == "1" && button.Id != 0)
                {
                    button.Key = row.Get("key")?.Trim();
                    if (!string.IsNullOrEmpty(button.Key) && Utf8.GetByteCount(button.Key) <= 1024 && !button.Key.Any(char.IsControl))
                        Menu.Add(button);
                }
                else if (row.Get("type") == "2")
                {
                    button.Link = MessageCard.WebLink(row.Get("value"));
                    if (button.Link != null) Menu.Add(button);
                }
                else if (prefix == "") Buttons(owner, row.Items("sub_button_list"), name + " · ");
                Require(Menu.Count <= 128, "公众号菜单过多");
            }
        }
    }

    public sealed partial class AccountClient
    {
        private static string ServiceName(string id)
        {
            Require(!Identity(id, 256).Contains("@") && !id.Any(char.IsWhiteSpace), "公众号标识无效");
            return id;
        }

        internal static bool IsMiniId(string id) => id != null && id.Length == 18 &&
            id.StartsWith("wx", StringComparison.Ordinal) && id.Skip(2).All(c => "0123456789abcdefABCDEF".Contains(c));

        internal async Task<ServiceInfo> ServiceInfoAsync(string id, bool mini, CancellationToken ct)
        {
            Proto p;
            if (mini)
            {
                Require(IsMiniId(id), "小程序标识无效");
                var req = Request().Text(4, id, 32).Bytes(3, Empty).Child(7, new Writer().UInt(1, 1001).UInt(2, 0));
                p = await Exchange(1151, "/cgi-bin/mmbiz-bin/wxaattr/wxaattrsync", req, ct).ConfigureAwait(false);
            }
            else p = await Exchange(1075, "/cgi-bin/mmbiz-bin/bizattr/bizattrsync",
                Request().Text(2, ServiceName(id), 256).Bytes(3, Empty), ct).ConfigureAwait(false);
            var attrs = new Dictionary<string, string>();
            foreach (var item in p.Children(3, 1024))
            {
                string key = item.Limited(1, 256);
                if (key == null || !new[] { "UserName", "NickName", "Signature", "ExternalInfo", "MMBizMenu", "WxaAppInfo",
                    "WxaAppVersionInfo" }.Contains(key)) continue;
                Require(!attrs.ContainsKey(key), "服务资料重复");
                attrs[key] = item.Limited(2, 524288);
            }
            Func<string, string> get = key => attrs.ContainsKey(key) ? attrs[key] : null;
            var service = new ServiceInfo { Name = get("NickName"), Signature = get("Signature") };
            if (mini)
            {
                Require(!string.IsNullOrWhiteSpace(service.Name), "未返回小程序名称");
                string app = get("WxaAppInfo"), version = get("WxaAppVersionInfo");
                if (!string.IsNullOrEmpty(app))
                {
                    service.AppId = new ServiceJson(app).Get("Appid");
                    Require(service.AppId == id, "小程序编号不匹配");
                }
                if (service.AppId == id && !string.IsNullOrEmpty(version))
                {
                    var release = new ServiceJson(version);
                    service.Version = release.Number("AppVersion");
                    service.Checksum = release.Get("VersionMD5");
                }
            }
            else
            {
                Require(string.IsNullOrEmpty(get("UserName")) || get("UserName") == id, "公众号不匹配");
                string menu = get("MMBizMenu");
                if (string.IsNullOrEmpty(menu) && !string.IsNullOrEmpty(get("ExternalInfo")))
                    menu = new ServiceJson(get("ExternalInfo")).Get("MMBizMenu");
                if (!string.IsNullOrEmpty(menu)) service.Buttons(id, new ServiceJson(menu).Items("button_list"), "");
            }
            return service;
        }

        internal async Task<string> PackageHostAsync(ServiceInfo app, CancellationToken ct)
        {
            Require(IsMiniId(app.AppId) && app.Version != 0 && MediaRef.Hex32(app.Checksum), "没有可用的版本信息");
            var req = Request().UInt(2, 0).Text(3, app.AppId, 32).UInt(4, app.Version).Text(5, app.Checksum, 32)
                .UInt(6, 0).UInt(7, 0).UInt(9, 0).UInt(18, 1001)
                .Child(19, new Writer().UInt(1, 1001).UInt(2, 0).UInt(3, 1).UInt(4, 0));
            var p = await Exchange(1139, "/cgi-bin/mmbiz-bin/wxaapp/getwxacdndownloadurl", req, ct).ConfigureAwait(false);
            if (p.Has(2)) CheckWrite(p.UInt(2));
            var link = MessageCard.WebLink(p.Limited(3, 4096, true));
            Require(link != null, "小程序包地址无效");
            return link.Host;
        }

        internal async Task ClickServiceAsync(ServiceButton button, CancellationToken ct)
        {
            Require(button.Id != 0 && !string.IsNullOrWhiteSpace(button.Key) && !button.Key.Any(char.IsControl)
                && Utf8.GetByteCount(button.Key) <= 1024, "菜单命令无效");
            var body = new XElement("info", new XElement("id", button.Id), new XElement("key", button.Key),
                new XElement("status", 0), new XElement("content", ""));
            var req = Request().UInt(2, 1).Text(3, "#bizmenu#" + body.ToString(SaveOptions.DisableFormatting), 8192)
                .Text(4, ServiceName(button.Owner), 256).UInt(7, 1);
            await Exchange(359, "clickcommand", req, ct).ConfigureAwait(false);
        }

        internal async Task<List<string>> ServiceNoticesAsync(string user, CancellationToken ct)
        {
            var p = await Exchange(2920, "/cgi-bin/mmbiz-bin/bizattr/subscribemsg",
                Request().Text(2, ServiceName(user), 256).UInt(3, 3), ct).ConfigureAwait(false);
            var lines = new List<string>();
            if (p.Has(3)) lines.Add(p.Limited(3, 2048));
            foreach (var row in p.Children(2, 128))
            {
                string title = row.Limited(4, 512);
                if (string.IsNullOrEmpty(title)) continue;
                lines.Add(title + " · " + ((row.Optional(9) ?? 0) != 0 ? "已禁用" :
                    (row.Optional(8) ?? 0) != 0 ? "已开启" : "未开启"));
            }
            return lines;
        }

        internal static bool ArticleLink(Uri link) => link != null && link.IsAbsoluteUri && link.IsDefaultPort &&
            string.IsNullOrEmpty(link.UserInfo) && link.Scheme == "https" && link.Host == "mp.weixin.qq.com";

        internal async Task<uint> CheckArticleAsync(Uri link, CancellationToken ct)
        {
            Require(ArticleLink(link), "仅支持微信公众平台的安全链接");
            var basis = transport.CreateBaseRequest();
            var req = new Writer().Bytes(1, basis).UInt(2, 2).Child(7, new Writer().Text(1, link.AbsoluteUri, 4096))
                .UInt(10, 1).UInt(14, 0).UInt(16, 0).UInt(18, 0).UInt(19, 0)
                .UInt(20, new Proto(basis).UInt32(2)).UInt(33, 0).UInt(34, 0).Text(39, "zh_CN", 16);
            var response = await Exchange(238, "mp-geta8key", req, ct).ConfigureAwait(false);
            var resolved = MessageCard.WebLink(response.Limited(2, 4096, true));
            Require(ArticleLink(resolved), "需要跳转，请在官方微信中打开");
            return Narrow(response.Optional(4) ?? 0);
        }
    }
}
