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
        private bool changingPost;

        private static TextBox CommentInput() => new TextBox { PlaceholderText = "写评论…", AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, MaxHeight = 140, MinHeight = 70, Margin = new Thickness(0, 8, 0, 4) };

        private Grid PostActions(PostEntry entry, CancellationToken ct)
        {
            var post = entry.Post;
            var line = new Grid { Margin = new Thickness(0, 3, 0, 1) };
            line.ColumnDefinitions.Add(new ColumnDefinition());
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var caption = LabelText(ChatRow.When(post.Time, true), 13, true);
            caption.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(caption);
            if (entry.Unavailable || !client.CanInteract(post))
            {
                if (entry.Unavailable) caption.Text = "详情暂不可用，请刷新";
                return line;
            }
            var action = post.Liked ? MomentAction.Unlike : MomentAction.Like;
            var like = CommandButton((post.Liked ? "已赞" : "赞") + (post.Likes > 0 ? " " + post.Likes : ""),
                () => EditPost(entry, action, null, ct));
            var comment = CommandButton("评论" + (post.Comments > 0 ? " " + post.Comments : ""),
                () => EditPost(entry, MomentAction.Comment, null, ct));
            foreach (var button in new Button[] { like, comment })
            {
                button.Background = Brush(239, 245, 242);
                button.Padding = new Thickness(8, 0, 8, 0);
                button.Margin = new Thickness(4, 0, 0, 0);
                button.FontSize = 14;
                button.MinWidth = 50;
                button.MinHeight = 38;
                Grid.SetColumn(button, button == like ? 1 : 2);
                line.Children.Add(button);
            }
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(like, post.Liked ? "取消赞" : "赞");
            return line;
        }

        private MenuFlyout CommentMenu(PostEntry entry, MomentReply target, CancellationToken ct)
        {
            var menu = new MenuFlyout();
            bool canInteract = !entry.Unavailable && client.CanInteract(entry.Post);
            if (canInteract && target.Identified && target.Time != 0 && !string.IsNullOrWhiteSpace(target.Author))
                MenuItem(menu, "回复", () => EditPost(entry, MomentAction.Reply, target, ct));
            MenuItem(menu, "复制评论", () => { if (!ct.IsCancellationRequested) CopyText(target.Text, entry.View.Hint); });
            if (canInteract && target.Author == client.Mail.Account && target.Id != 0)
                MenuItem(menu, "删除我的评论", () => EditPost(entry, MomentAction.RemoveComment, target, ct));
            return menu;
        }

        private static bool ValidComment(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Contains("\0") || text.Length > 65536) return false;
            try { return Proto.Utf8.GetByteCount(text) <= 65536; }
            catch (System.Text.EncoderFallbackException) { return false; }
        }

        private async Task OfferCommentCopy(PostList view, string text, bool unavailable = false)
        {
            if (view.Token.IsCancellationRequested || string.IsNullOrWhiteSpace(text)) return;
            var preview = LabelText(text);
            preview.IsTextSelectionEnabled = true;
            var content = new StackPanel();
            content.Children.Add(LabelText(unavailable ? "详情暂不可用，可先复制文字。" :
                "请刷新核对发送结果，避免重复评论。", 14, true));
            content.Children.Add(new ScrollViewer { Content = preview, MaxHeight = 140 });
            var dialog = new ContentDialog { Title = unavailable ? "评论未发送" : "评论结果未确认", Content = content,
                PrimaryButtonText = "复制文字", SecondaryButtonText = "关闭" };
            try
            {
                if (await dialog.ShowAsync() == ContentDialogResult.Primary && !view.Token.IsCancellationRequested)
                    CopyText(text, view.Hint);
            }
            catch (Exception) { } // Leaving the view can dismiss the dialog.
        }

        private ContentDialog PostConfirmation(Moment post, MomentAction action, MomentReply target, TextBox field)
        {
            bool remove = action == MomentAction.RemoveComment;
            string name = MomentName(post.Author, post.Nickname);
            string title = action == MomentAction.Like ? "赞这条朋友圈" : action == MomentAction.Unlike ? "取消赞" :
                action == MomentAction.Reply ? "回复 " + MomentName(target.Author, target.Nickname) :
                remove ? "删除我的评论" : "发表评论";
            var content = new StackPanel();
            var original = LabelText(name + "  ·  " + ChatRow.When(post.Time, true), 15);
            original.MaxLines = 2;
            content.Children.Add(original);
            var summary = LabelText(MessageCard.Clean(post.Body, 100) ?? "[媒体动态]", 14, true);
            summary.MaxLines = 3;
            summary.TextTrimming = TextTrimming.CharacterEllipsis;
            content.Children.Add(summary);
            if (target != null)
            {
                var prior = LabelText(MessageCard.Clean(target.Text, 160) ?? "[评论]", 14);
                prior.MaxLines = 3;
                prior.TextTrimming = TextTrimming.CharacterEllipsis;
                content.Children.Add(prior);
            }
            var dialog = new ContentDialog { Title = title, Content = content,
                PrimaryButtonText = field == null ? remove ? "删除" : "确定" : "发送", SecondaryButtonText = "取消" };
            if (field != null)
            {
                content.Children.Add(field);
                dialog.IsPrimaryButtonEnabled = false;
                field.TextChanged += (s,e) => dialog.IsPrimaryButtonEnabled = ValidComment(field.Text);
                dialog.Opened += (s,e) => field.Focus(FocusState.Programmatic);
            }
            content.Children.Add(LabelText(remove ? "删除后无法恢复。" : "确认后会同步到微信朋友圈。", 13, true));
            return dialog;
        }

        private static void ReplacePost(PostList view, Moment value, bool unavailable = false)
        {
            if (view == null || view.Token.IsCancellationRequested || value == null) return;
            for (int i = 0; i < view.List.Items.Count; i++)
            {
                var entry = view.List.Items[i] as PostEntry;
                if (entry?.Post.Id != value.Id || entry.Post.Author != value.Author || entry.Post.Reader != value.Reader) continue;
                view.List.Items[i] = new PostEntry { Post = unavailable ? entry.Post : value, View = view,
                    Unavailable = unavailable };
                return;
            }
        }

        private async void EditPost(PostEntry entry, MomentAction action, MomentReply target, CancellationToken visible)
        {
            var view = entry.View;
            var ct = view.Token;
            if (changingPost || view.Loading || ct.IsCancellationRequested || visible.IsCancellationRequested ||
                !view.List.Items.Contains(entry) || entry.Unavailable || !client.CanInteract(entry.Post)) return;
            changingPost = true;
            featureBusy++;
            var field = action == MomentAction.Reply || action == MomentAction.Comment ? CommentInput() : null;
            string text = null;
            try
            {
                var dialog = PostConfirmation(entry.Post, action, target, field);
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || ct.IsCancellationRequested ||
                    view.Loading || !view.List.Items.Contains(entry)) return;
                text = field?.Text.Trim();
                view.Hint.Text = "正在核对动态…";
                view.Hint.Visibility = Visibility.Visible;
                var account = client;
                var result = await Task.Run(() => account.ReactAsync(entry.Post, action, text, target, ct), ct);
                if (ct.IsCancellationRequested) return;
                ReplacePost(view, result.Post);
                if (view != feed) ReplacePost(feed, result.Post);
                view.Hint.Text = result.Verified ? action == MomentAction.Like ? "已赞" :
                    action == MomentAction.Unlike ? "已取消赞" : action == MomentAction.RemoveComment ?
                    "已删除评论" : "评论已发送" : "微信已接收，请刷新核对后再操作。";
                if (!result.Verified) await OfferCommentCopy(view, text);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (MomentUnavailableException)
            {
                if (ct.IsCancellationRequested) return;
                ReplacePost(view, entry.Post, true);
                if (view != feed) ReplacePost(feed, entry.Post, true);
                view.Hint.Text = "详情暂不可用，未提交操作。请刷新后查看。";
                view.Hint.Visibility = Visibility.Visible;
                if (field != null) await OfferCommentCopy(view, text, true);
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                view.Hint.Visibility = Visibility.Visible;
                view.Hint.Text = Error(ex) + "，请先刷新核对。";
                await OfferCommentCopy(view, text);
            }
            finally
            {
                changingPost = false;
                featureBusy--;
            }
        }
    }
}
