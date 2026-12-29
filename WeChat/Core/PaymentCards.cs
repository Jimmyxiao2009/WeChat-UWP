using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    // Only an account transport with an authorized signer can enable transfers.
    internal interface ITransferSigner
    {
        string SignTransfer(string encodedForm);
    }

    internal sealed class PaymentPreview
    {
        internal ChatMessage Message;
        internal string Id, Timing, Summary;
        internal uint Time, Fee;
        internal bool CanOpen;
    }

    public sealed partial class AccountClient
    {
        private const string OfficialPayment = "无法确认此笔交易，请在官方微信核实。";
        private readonly HashSet<string> paymentAttempts = new HashSet<string>();
        internal bool SupportsTransfers => transport is ITransferSigner;

        private static bool TokenText(string value, int limit) => !string.IsNullOrEmpty(value) &&
            Utf8.GetByteCount(value) <= limit && !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));

        private static string EncodePayment(string value)
        {
            var result = new System.Text.StringBuilder();
            foreach (byte b in Utf8.GetBytes(value))
                if (b >= 'a' && b <= 'z' || b >= 'A' && b <= 'Z' || b >= '0' && b <= '9') result.Append((char)b);
                else result.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            return result.ToString();
        }

        private System.Xml.Linq.XElement PaymentData(ChatMessage item, int type)
        {
            Require(Mail.Available(item) && item.Type == 49 && item.Subtype == type && !item.Outgoing &&
                item.Sender != Mail.Account && TokenText(item.Sender, 256) && !item.Sender.Contains("@") &&
                !item.Sender.StartsWith("gh_", StringComparison.Ordinal) &&
                (item.Sender == item.Peer || item.Peer.EndsWith("@chatroom", StringComparison.Ordinal) &&
                    !item.Peer.EndsWith("@im.chatroom", StringComparison.Ordinal)) &&
                TokenText(item.Peer, 256) && item.CreatedAt > 0 && item.CreatedAt <= Now, OfficialPayment);
            var root = ChatMessage.Xml(item.Body, 131072, 2048);
            var app = root.Name == "appmsg" ? root : root.Elements("appmsg").Single();
            return app.Elements("wcpayinfo").Single();
        }

        private async Task<ServiceJson> PayRequest(int operation, string name, uint command,
            Dictionary<string, string> parameters, CancellationToken ct)
        {
            var form = string.Join("&", parameters.Where(k => !string.IsNullOrEmpty(k.Value))
                .OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => k.Key + "=" + EncodePayment(k.Value)));
            if (operation == 385)
            {
                Require(SupportsTransfers, OfficialPayment);
                var signature = ((ITransferSigner)transport).SignTransfer(form);
                Require(signature?.Length == 64 && signature.All(c => c >= 'A' && c <= 'F' || c >= '0' && c <= '9'),
                    OfficialPayment);
                form += "&WCPaySign=" + signature;
            }
            Require(form.Length <= 32768, OfficialPayment);
            var request = Request().UInt(2, command).UInt(3, 1).Buffer(4, Utf8.GetBytes(form));
            var raw = await Call(operation, name, request.Build(), ct).ConfigureAwait(false);
            Require(raw.Length <= 512 * 1024, OfficialPayment);
            var response = new Proto(raw);
            response.CheckStatus();
            var json = new ServiceJson(Utf8.GetString(response.Unbuffer(2)));
            Require(json.Get("retcode") == "0" && json.Get("realNameInfo") == null &&
                json.Get("interceptWin") == null && json.Get("jumpRemind") == null, OfficialPayment);
            return json;
        }

        private void BeginPayment(PaymentPreview preview)
        {
            Require(preview.CanOpen && preview.Time <= Now && Now - preview.Time < 60, OfficialPayment);
            lock (paymentAttempts) Require(paymentAttempts.Add(preview.Id), "已经提交过，请在官方微信核实。");
            preview.CanOpen = false;
        }

        private Dictionary<string, string> PacketForm(ChatMessage item)
        {
            var url = PaymentData(item, 2001).Elements("nativeurl").Single().Value;
            const string prefix = "wxpay://c2cbizmessagehandler/hongbao/receivehongbao?";
            Require(TokenText(url, 4096) && url.StartsWith(prefix, StringComparison.Ordinal) &&
                url.IndexOfAny(new[] { '#', '\\', '\r', '\n' }) == -1, OfficialPayment);
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in url.Substring(prefix.Length).Split('&'))
            {
                int split = pair.IndexOf('=');
                Require(split > 0, OfficialPayment);
                fields.Add(pair.Substring(0, split), pair.Substring(split + 1));
            }
            string id, channel, type;
            Require(fields.TryGetValue("sendid", out id) && TokenText(id, 512) &&
                id.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '-'), OfficialPayment);
            Require(fields.TryGetValue("channelid", out channel) && TokenText(channel, 128) &&
                channel.All(c => c >= '0' && c <= '9'), OfficialPayment);
            Require(fields.TryGetValue("msgtype", out type) && type == "1", OfficialPayment);
            return new Dictionary<string, string> { { "msgType", "1" }, { "channelId", channel },
                { "nativeUrl", url }, { "sendId", id } };
        }

        private static void CheckPacket(ServiceJson json, ChatMessage item, string id)
        {
            Require(json.Get("sendId") == id && json.Get("sendUserName") == item.Sender &&
                (json.Get("sessionUserName") ?? item.Peer) == item.Peer && json.Get("isSender") != "1", OfficialPayment);
        }

        internal async Task<PaymentPreview> PacketAsync(ChatMessage item, bool details, CancellationToken ct)
        {
            var fields = PacketForm(item);
            bool group = ChatMessage.Group(item.Peer);
            if (details) fields.Add("limit", "11");
            else
            {
                fields.Add("agreeDuty", "0");
                fields.Add("inWay", group ? "0" : "1");
                fields.Add("sessionUserName", item.Peer);
                if (group) fields.Add("group_name", item.Peer);
            }
            var info = await PayRequest(details ? 1585 : 1581,
                "/cgi-bin/mmpay-bin/" + (details ? "qrydetailwxhb" : "receivewxhb"), details ? 5u : 3u,
                fields, ct).ConfigureAwait(false);
            CheckPacket(info, item, fields["sendId"]);
            var preview = new PaymentPreview { Id = fields["sendId"], Message = item, Time = Now };
            if (details)
            {
                uint total = info.Number("totalNum"), claimed = info.Number("recNum");
                Require(total > 0 && claimed <= total && info.Get("recNum") != null, OfficialPayment);
                preview.Summary = "已领取 " + claimed + " / " + total + " 个";
                return preview;
            }
            preview.Timing = info.Get("timingIdentifier");
            lock (paymentAttempts)
                preview.CanOpen = !paymentAttempts.Contains(preview.Id) && Now - item.CreatedAt < 86400 &&
                    info.Get("receiveStatus") == "0" && (info.Get("hbStatus") == "2" || info.Get("hbStatus") == "3") &&
                    info.Get("isSender") == "0" && (info.Get("hbType") == "0" || info.Get("hbType") == "1") &&
                    TokenText(preview.Timing, 1024);
            preview.Summary = preview.CanOpen ? "可以拆开此红包" : info.Get("receiveStatus") == "2" ?
                "已领取" : "无法在此处领取，请在官方微信核实。";
            return preview;
        }

        internal async Task<uint> OpenPacketAsync(PaymentPreview preview, CancellationToken ct)
        {
            var item = preview.Message;
            var fields = PacketForm(item);
            Require(fields["sendId"] == preview.Id && TokenText(preview.Timing, 1024) &&
                Now - item.CreatedAt < 86400, OfficialPayment);
            fields.Add("timingIdentifier", preview.Timing);
            fields.Add("sessionUserName", item.Peer);
            BeginPayment(preview);
            var info = await PayRequest(1685, "/cgi-bin/mmpay-bin/openwxhb", 4, fields, ct).ConfigureAwait(false);
            CheckPacket(info, item, preview.Id);
            Require(info.Get("receiveStatus") == "2" && info.Number("amount") > 0, OfficialPayment);
            return info.Number("amount");
        }

        private Dictionary<string, string> TransferForm(ChatMessage item)
        {
            Require(SupportsTransfers, OfficialPayment);
            var data = PaymentData(item, 2000);
            Func<string, string> field = name => data.Elements(name).SingleOrDefault()?.Value;
            string id = field("transferid"), attach = field("attach"), deadline = field("invalidtime");
            uint expiry;
            Require(TokenText(id, 512) && field("paysubtype") == "1" &&
                (field("payer_username") ?? item.Sender) == item.Sender &&
                (field("receiver_username") ?? (ChatMessage.Group(item.Peer) ? null : Mail.Account)) == Mail.Account &&
                uint.TryParse(deadline, out expiry) && expiry > Now &&
                (attach == null || Utf8.GetByteCount(attach) <= 4096 && !attach.Any(char.IsControl)), OfficialPayment);
            return new Dictionary<string, string> { { "trans_id", id }, { "invalid_time", deadline },
                { "group_username", item.Peer }, { "transfer_attach", attach } };
        }

        internal async Task<PaymentPreview> TransferAsync(ChatMessage item, CancellationToken ct)
        {
            var fields = TransferForm(item);
            var info = await PayRequest(385, "tenpay", 84, fields, ct).ConfigureAwait(false);
            var preview = new PaymentPreview { Id = fields["trans_id"], Message = item, Time = Now };
            lock (paymentAttempts)
                preview.CanOpen = !paymentAttempts.Contains(preview.Id) && info.Get("trans_status") == "2000" &&
                    info.Get("fee_type") == "CNY" && info.Number("fee") > 0 && (info.Get("delay_confirm_flag") ?? "0") == "0";
            preview.Fee = info.Number("fee");
            preview.Summary = preview.CanOpen ? "待收款" : "无法处理此笔转账，请在官方微信核实。";
            return preview;
        }

        internal async Task TransferActionAsync(PaymentPreview preview, bool accept, CancellationToken ct)
        {
            var current = await TransferAsync(preview.Message, ct).ConfigureAwait(false);
            Require(current.CanOpen && current.Fee == preview.Fee && current.Id == preview.Id, OfficialPayment);
            var fields = TransferForm(preview.Message);
            fields.Add("op", accept ? "confirm" : "refuse");
            fields.Add("username", Mail.Account);
            if (!accept) fields.Remove("transfer_attach");
            BeginPayment(preview);
            await PayRequest(385, "tenpay", 85, fields, ct).ConfigureAwait(false);
        }
    }
}
