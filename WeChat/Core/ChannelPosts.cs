using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    using System.Globalization;
    using System.Xml.Linq;

    public sealed partial class AccountClient
    {
        private static string ChannelId(ulong n)
        {
            var bytes = BitConverter.GetBytes(n);
            if (BitConverter.IsLittleEndian) Array.Reverse(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private const string ChannelRoute = "/cgi-bin/micromsg-bin/transfer/h5exttransfer";

        private static bool ChannelRouteMatches(Proto row)
        {
            if (row.Text(1) != "finderLive") return false;
            Require(row.UInt(2) == 6673 && row.Text(3) == ChannelRoute, "不支持此视频号路由");
            return true;
        }

        private static byte[] Credential(Proto p)
        {
            var data = p.Bytes(2);
            Require(data.Length > 0 && data.Length <= 8192, "服务未返回可用的凭据");
            return data;
        }

        private async Task<byte[]> ChannelTicketAsync(CancellationToken ct)
        {
            var p = await Exchange(5805, "h5auth", Request().UInt(2, 0xe1001000), ct).ConfigureAwait(false);
            bool routed = false;
            foreach (var container in p.Children(5, 64))
            {
                if (container.HasBytes(1)) routed |= ChannelRouteMatches(container);
                else foreach (var entry in container.Children(2, 128)) routed |= ChannelRouteMatches(entry);
            }
            Require(routed, "微信未提供视频号路由");
            return Credential(p);
        }

        private async Task<byte[]> ChannelPageAsync(ulong post, ulong nonce, CancellationToken ct)
        {
            string url = "https://channels.weixin.qq.com/web/pages/feed?oid=" + ChannelId(post) +
                "&nid=" + ChannelId(nonce) + "&entrance_id=1002";
            var basis = transport.CreateBaseRequest();
            var request = new Writer().Bytes(1, basis).UInt(2, 2).Child(7, new Writer().Text(1, url, 512))
                .UInt(10, 7).UInt(14, 0).UInt(16, 0).UInt(18, 0).UInt(19, 0).UInt(20, new Proto(basis).UInt32(2))
                .UInt(33, 0).UInt(34, 0).Text(39, "en_US", 16);
            return Credential(await Exchange(233, "geta8key", request, ct).ConfigureAwait(false));
        }

        internal async Task<MomentMedia> ChannelVideoAsync(ChatMessage message, CancellationToken ct)
        {
            Require(Mail.Available(message) && message.Type == 49 && message.Subtype == 51, "视频号卡片不可用");
            var root = ChatMessage.Xml(message.Body, 1048576, 8192);
            var app = root.Name == "appmsg" ? root : root.Elements("appmsg").Single();
            var finder = app.Elements("finderFeed").Single();
            var media = finder.Elements("mediaList").Single().Elements("media").Single();
            Require((string)finder.Element("feedType") == "4" && (string)finder.Element("mediaCount") == "1" &&
                (string)media.Element("mediaType") == "4", "仅支持单视频卡片");
            var post = ulong.Parse(finder.Elements("objectId").Single().Value, NumberStyles.None, CultureInfo.InvariantCulture);
            var nonce = ulong.Parse(finder.Elements("objectNonceId").Single().Value.Split('_')[0], NumberStyles.None, CultureInfo.InvariantCulture);
            Require(post > 0, "视频号编号无效");
            var ticket = await ChannelTicketAsync(ct).ConfigureAwait(false);
            try
            {
                var page = await ChannelPageAsync(post, nonce, ct).ConfigureAwait(false);
                try
                {
                    Require(Mail.Available(message), "视频号卡片已失效");
                    var requestId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) +
                        (BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(), 0) % 1000000).ToString("D6", CultureInfo.InvariantCulture);
                    string payload = "{\"direction\":2,\"finder_basereq\":{\"ctx_info\":{\"client_report_buff\":\"{\\\"entranceId\\\":\\\"1002\\\"}\"}," +
                        "\"expt_flag\":1,\"request_id\":\"" + requestId + "\",\"scene\":140},\"identity_scene\":2,\"last_buffer\":\"\"," +
                        "\"need_object\":1,\"object_nonce_id\":\"" + nonce + "\",\"objectid\":\"" + post +
                        "\",\"platform_scene\":2,\"pull_scene\":6,\"scene\":146,\"tolang\":\"en\"}";
                    var inner = new Writer().Text(1, "/cgi-bin/micromsg-bin/pc_findergetcommentdetail", 128)
                        .Text(2, payload, 4096).UInt(3, 5259);
                    var request = Request().Child(2, inner).Bytes(3, ticket).Bytes(5, page).UInt(6, 400)
                        .Text(7, "finderLive", 64).UInt(10, 0);
                    var reply = (await Exchange(6673, ChannelRoute, request, ct).ConfigureAwait(false)).Child(2);
                    if (reply.Has(1)) CheckWrite(reply.UInt(1));
                    var json = new ServiceJson(reply.Limited(3, 4194304, true));
                    var status = json.Get("BaseResponse") ?? json.Get("base_response");
                    if (status != null)
                    {
                        var result = new ServiceJson(status);
                        Require((result.Get("Ret") ?? result.Get("ret") ?? "0") == "0", "此视频暂不可用");
                    }
                    var obj = new ServiceJson(json.Get("object"));
                    Require(obj.ExactId("id") == post.ToString(CultureInfo.InvariantCulture), "视频号内容不匹配");
                    var video = new ServiceJson(obj.Get("object_desc")).Items("media").Single();
                    var address = MessageCard.WebLink(video.Get("url") + video.Get("url_token"));
                    Require(address != null && address.IsDefaultPort && address.Fragment.Length == 0 &&
                        (address.Host == "finder.video.qq.com" || address.Host == "wxapp.tc.qq.com"), "不支持此视频地址");
                    var url = new UriBuilder(address) { Scheme = "https", Host = "finder.video.qq.com", Port = -1 };
                    var key = ulong.Parse(video.ExactId("decode_key"), NumberStyles.None, CultureInfo.InvariantCulture);
                    Require(key > 0, "视频信息无效");
                    return new MomentMedia(new XElement("media", new XElement("type", 6),
                        new XElement("url", new XAttribute("key", key), url.Uri.AbsoluteUri)), true);
                }
                finally { Array.Clear(page, 0, page.Length); }
            }
            finally { Array.Clear(ticket, 0, ticket.Length); }
        }
    }
}
