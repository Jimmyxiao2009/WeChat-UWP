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
            bool photo = item.Type == 3 || item.Type == 47 || item.Type == 43;
            var card = item.Card;
            if (card == null)
            {
                var text = LabelText(item.Preview, 16);
                text.Margin = new Thickness(0);
                body.Children.Add(text);
            }
            else
            {
                if ((photo || item.Type == 49) && item.InlineData?.Length > 0)
                {
                    var pic = new Image { MaxWidth = 196, MaxHeight = 190, Stretch = Windows.UI.Xaml.Media.Stretch.Uniform,
                        HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 5) };
                    body.Children.Add(pic);
                    var wasFollowing = shown == null || AtBottom();
                    pic.SizeChanged += (sender, args) =>
                    {
                        if (wasFollowing && !inHistory && peer == item.Peer && shown?.FirstOrDefault() == item)
                            ToBottom();
                    };
                    pic.ImageOpened += (sender, args) =>
                    {
                        if (!wasFollowing || inHistory || peer != item.Peer || shown?.FirstOrDefault() != item) return;
                        // Wait for XAML to measure the decoded thumbnail before scrolling.
                        pic.UpdateLayout();
                        ToBottom();
                    };
                    MediaPreview.Thumbnail(pic, item.InlineData);
                }
                var heading = new Grid();
                heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                heading.ColumnDefinitions.Add(new ColumnDefinition());
                var icon = new FontIcon { Glyph = CardGlyph(item), FontSize = item.Type == 34 ? 20 : 17,
                    Foreground = Brush(9, 106, 72), Margin = new Thickness(0, 0, 7, 0) };
                heading.Children.Add(icon);
                string caption = item.Type == 34 ? (card.Title ?? "播放语音") :
                    photo ? (item.Type == 43 ? "播放视频" : item.Type == 3 ? "查看图片" : "查看表情") :
                    card.Kind;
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
                Padding = photo ? new Thickness(6) : new Thickness(12, 8, 12, 8), CornerRadius = new CornerRadius(3),
                Background = item.Outgoing ? Brush(160, 232, 109) : Brush(255, 255, 255),
                HorizontalAlignment = item.Outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left, Child = body
            };
            if (card != null) Windows.UI.Xaml.Automation.AutomationProperties.SetName(balloon, "打开" + item.Preview);
            return balloon;
        }

        private void OpenCard(ChatMessage item)
        {
            if (Modal || sending || !client.Mail.Available(item)) return;
            switch (item.Type)
            {
                case 34: PlayVoice(item); return;
                case 3: case 43: case 47: DownloadMedia(item, false, false); return;
            }
            if (item.Subtype == 40) { DownloadMedia(item, false, false); return; }
            CardDetails(item, item.Card);
        }

        private void CardDetails(ChatMessage item, MessageCard card)
        {
            var content = new StackPanel { Margin = new Thickness(16, 14, 16, 24), MaxWidth = 620 };
            var token = ShowDetail(card.Kind, new ScrollViewer { Content = content });
            var meta = LabelText(client.Mail.SenderName(item) + "   " + ChatRow.When(item.CreatedAt, true), 13, true);
            content.Children.Add(meta);
            if (card.Title != null)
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
            if (card.ContactId != null)
                content.Children.Add(CommandButton("查看名片资料", () => ShowProfile(card.ContactId, null,
                    () => CardDetails(item, card)), true));
            var info = LabelText("", 14, true);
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
