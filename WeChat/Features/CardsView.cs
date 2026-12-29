using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using WeChat.Core;
using WeChat.Protocol;

namespace WeChat
{
    public sealed partial class MainPage
    {
        private static string CardGlyph(ChatMessage m)
        {
            if (m.Type == 3 || m.Type == 47) return "\uEB9F";
            if (m.Type == 34) return "\uE767";
            if (m.Type == 43) return "\uE768";
            if (m.Type == 48) return "\uE707";
            if (m.Card.ContactId != null) return "\uE77B";
            if (m.Card.Link != null) return "\uE71B";
            if (m.Subtype == 6) return "\uE8A5";
            if (m.Subtype == 57) return "\uE97A";
            return "\uE8BD";
        }

        private Border CardBubble(ChatMessage item)
        {
            var body = new StackPanel();
            bool photo = item.Type == 3 || item.IsSticker || item.Type == 43;
            bool imageOnly = item.Type == 3 || item.IsSticker;
            var card = item.Card;
            if (imageOnly)
            {
                body.Children.Add(PreviewBubble(item));
            }
            else if (card == null)
            {
                var text = LabelText(item.Preview, 16);
                text.Margin = new Thickness(0);
                body.Children.Add(text);
            }
            else if (item.Type == 42)
            {
                body.Children.Add(CardHeading(card.Title, card.ContactAvatar));
                var foot = LabelText("微信名片", 12, true);
                foot.Margin = new Thickness(0, 5, 0, 0);
                body.Children.Add(new Border { BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 7, 0, 0),
                    BorderBrush = new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(35, 10, 30, 20)), Child = foot });
            }
            else
            {
                if (photo || item.Type == 49 && (item.InlineData?.Length > 0 || card.Thumbnail?.Valid == true))
                    body.Children.Add(PreviewBubble(item));
                var heading = new Grid();
                heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                heading.ColumnDefinitions.Add(new ColumnDefinition());
                var icon = new FontIcon { Glyph = CardGlyph(item), FontSize = item.Type == 34 ? 20 : 17,
                    Foreground = Brush(9, 106, 72), Margin = new Thickness(0, 0, 7, 0) };
                heading.Children.Add(icon);
                string caption = item.Type == 34 ? (card.Title ?? "播放语音") :
                    item.Type == 43 ? "播放视频" : card.Kind;
                var kind = LabelText(caption, item.Type == 34 ? 16 : 13, item.Type != 34);
                Grid.SetColumn(kind, 1);
                heading.Children.Add(kind);
                if (item.Type == 34) heading.MinWidth = Math.Min(184, 72 + card.DurationMs / 390.0);
                body.Children.Add(heading);
                if (!string.IsNullOrWhiteSpace(card.Title) && item.Type != 34)
                {
                    var title = LabelText(card.Title, 16);
                    title.MaxLines = 6;
                    title.TextTrimming = TextTrimming.CharacterEllipsis;
                    body.Children.Add(title);
                }
                if (item.Description != null)
                {
                    var sub = LabelText(item.Description, 13, true);
                    sub.MaxLines = 4;
                    sub.TextTrimming = TextTrimming.CharacterEllipsis;
                    body.Children.Add(sub);
                }
                if (card.Link != null && item.Type != 47)
                {
                    var domain = LabelText(card.Link.Host, 12, true);
                    domain.MaxLines = 1;
                    domain.TextTrimming = TextTrimming.CharacterEllipsis;
                    body.Children.Add(domain);
                }
            }
            var balloon = new Border
            {
                Padding = imageOnly ? new Thickness(0) : photo ? new Thickness(6) : new Thickness(12, 8, 12, 8), CornerRadius = new CornerRadius(3),
                Background = imageOnly ? new Windows.UI.Xaml.Media.SolidColorBrush(Windows.UI.Colors.Transparent) :
                    item.Outgoing ? Brush(160, 232, 109) : Brush(255, 255, 255),
                HorizontalAlignment = item.Outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left, Child = body
            };
            if (card != null) Windows.UI.Xaml.Automation.AutomationProperties.SetName(balloon, "打开" + item.Preview);
            return balloon;
        }

        private void OpenCard(ChatMessage item)
        {
            if (Modal || sending || !client.Mail.Available(item)) return;
            if (item.IsSticker) { DownloadMedia(item, false, false); return; }
            switch (item.Type)
            {
                case 34: PlayVoice(item); return;
                case 3: case 43: DownloadMedia(item, false, false); return;
            }
            if (item.Subtype == 40 && item.Card.Transcript == null) { DownloadMedia(item, false, false); return; }
            CardDetails(item, item.Card);
        }

        private void CardDetails(ChatMessage item, MessageCard card)
        {
            if (!client.Mail.Available(item)) { SendStatus.Text = "原消息已撤回或更新。"; return; }
            var content = new StackPanel { Margin = new Thickness(16, 14, 16, 24), MaxWidth = 620 };
            var token = ShowDetail(card.Kind, new ScrollViewer { Content = content }, message: item);
            var meta = LabelText(client.Mail.SenderName(item) + "   " + ChatRow.When(item.CreatedAt, true), 13, true);
            content.Children.Add(meta);
            if (item.Type == 42)
                content.Children.Add(CardHeading(card.Title, card.ContactAvatar));
            else if (card.Title != null)
            {
                var title = LabelText(card.Title, 20);
                title.IsTextSelectionEnabled = true;
                content.Children.Add(title);
            }
            if (item.InlineData?.Length > 0)
            {
                var photo = new Image { MaxHeight = 260, Stretch = Windows.UI.Xaml.Media.Stretch.Uniform };
                content.Children.Add(photo);
                MediaPreview.Thumbnail(photo, item.InlineData);
            }
            if (card.Transcript != null || card.Detail != null)
            {
                var detail = LabelText(card.Transcript ?? card.Detail, 16);
                detail.IsTextSelectionEnabled = true;
                detail.Margin = new Thickness(0, 12, 0, 16);
                content.Children.Add(detail);
            }
            if (card.QuotedId > 0)
            {
                if (client.Mail.Position(item.Peer, card.QuotedId) >= 0)
                    content.Children.Add(CommandButton("定位到原消息", () => OpenThread(item.Peer, card.QuotedId), true));
                else content.Children.Add(LabelText("本机暂时没有原消息，可以尝试补同步。", 14, true));
            }
            if (card.ContactId != null && !card.ContactId.EndsWith("@stranger", StringComparison.Ordinal))
                content.Children.Add(CommandButton("查看名片资料", () => ShowProfile(card.ContactId, null,
                    () => CardDetails(item, card)), true));
            var info = LabelText("", 14, true);
            if (!item.Outgoing && item.Peer == peer && (item.Subtype == 2001 || item.Subtype == 2000 && client.SupportsTransfers))
                content.Children.Add(CommandButton(item.Subtype == 2001 ? "查询红包状态" : "查询转账状态",
                    () => PaymentInfo(item, false)));
            if (item.Subtype == 51) content.Children.Add(CommandButton("播放视频号", () =>
            {
                var view = new OperationView(this, "视频号", () => CardDetails(item, card), item);
                view.Load(ct => client.ChannelVideoAsync(item, ct), video =>
                {
                    view.Note("支持 25 MB 以内的单条视频");
                    view.Button("播放", () => OpenPostMedia(video), true);
                    OpenPostMedia(video);
                });
            }));
            if (AccountClient.IsMiniId(card.MiniId))
                content.Children.Add(CommandButton("查询小程序资料", () => MiniDetails(item)));
            if (AccountClient.ArticleLink(card.Link))
                content.Children.Add(CommandButton("检查公众号文章链接", () => ArticleDetails(item)));
            if (card.Link != null && item.Type != 47)
            {
                var address = LabelText(card.Link.AbsoluteUri, 13, true);
                address.IsTextSelectionEnabled = true;
                content.Children.Add(address);
                content.Children.Add(CommandButton("在浏览器中打开", () => OpenExternal(card.Link, info, token), true));
                content.Children.Add(CommandButton("复制链接", () => { CopyText(card.Link.AbsoluteUri); info.Text = SendStatus.Text; }));
            }
            if (card.MapPoint != null)
            {
                content.Children.Add(LabelText(card.MapPoint));
                var map = new Uri("bingmaps:?cp=" + card.MapPoint.Replace(',', '~') + "&lvl=16");
                content.Children.Add(CommandButton("在地图中查看", () => OpenExternal(map, info, token), true));
            }
            if (item.Subtype == 6)
            {
                content.Children.Add(CommandButton("下载并另存为", () => DownloadMedia(item, true, false), true));
                content.Children.Add(LabelText("仅保存到你选择的位置，请核对文件来源后再打开。", 13, true));
            }
            if (card.Kind == "小程序" || card.Kind == "视频号")
                content.Children.Add(LabelText("请在官方微信中打开完整内容。", 14, true));
            content.Children.Add(info);
        }

        private static async void OpenExternal(Uri target, TextBlock status, CancellationToken ct)
        {
            try
            {
                if (!ct.IsCancellationRequested && !await Windows.System.Launcher.LaunchUriAsync(target))
                    status.Text = "未找到能打开此内容的应用。";
            }
            catch (Exception ex) { if (!ct.IsCancellationRequested) status.Text = Error(ex); }
        }
    }
}
