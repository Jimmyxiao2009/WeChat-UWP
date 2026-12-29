using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WeChat.Core;

namespace WeChat
{
    public sealed partial class MainPage
    {
        private void PaymentInfo(ChatMessage item, bool details)
        {
            var account = client;
            if (peer != item.Peer || !account.Mail.Available(item) || item.Outgoing) return;
            bool packet = item.Subtype == 2001;
            var view = new OperationView(this, item.Card.Kind, () => CardDetails(item, item.Card), item);
            string sender = ShortLabel(account.Mail.SenderName(item));
            string source = sender + " · " + ChatRow.When(item.CreatedAt, true);
            view.Note(source);
            view.Load(ct => packet ? account.PacketAsync(item, details, ct) : account.TransferAsync(item, ct), data =>
            {
                view.Text(data.Summary);
                if (packet && !details) view.Button("查看领取详情", () => PaymentInfo(item, true));
                if (!data.CanOpen || client != account || peer != item.Peer) return;
                view.Note("请核对发送人和会话。若结果不明确，请在官方微信查看，切勿重复操作。");
                if (packet)
                {
                    uint amount = 0;
                    view.Button("拆红包", () => view.Submit("拆红包", "确认领取来自 " + source + " 的红包？将实际入账。",
                        async ct => { amount = await account.OpenPacketAsync(data, ct); },
                        () => view.Text("已领取 " + (amount / 100m).ToString("0.00") + " 元"), true), true);
                }
                else
                {
                    string amount = (data.Fee / 100m).ToString("0.00") + " 元";
                    view.Text(amount);
                    foreach (bool accept in new[] { true, false })
                    {
                        string action = accept ? "收款" : "退还";
                        view.Button(action, () => view.Submit(action, source + "\n确认" + action + " " + amount +
                            "？提交后无法撤销。", ct => account.TransferActionAsync(data, accept, ct),
                            () => view.Text("已提交，请在官方微信核实账单。"), true));
                    }
                }
            });
        }
    }
}
