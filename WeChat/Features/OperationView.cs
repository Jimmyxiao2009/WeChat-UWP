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
        private sealed class OperationView
        {
            private readonly MainPage page;
            private readonly StackPanel content;
            private readonly TextBlock status;
            private readonly ScrollViewer scroll;
            private bool busy;
            internal readonly CancellationToken Token;

            internal OperationView(MainPage page, string title, Action back = null, ChatMessage source = null)
            {
                this.page = page;
                content = new StackPanel();
                status = LabelText("", 14, true);
                var root = new StackPanel { Margin = new Thickness(16, 10, 16, 24) };
                root.Children.Add(status);
                root.Children.Add(content);
                scroll = new ScrollViewer { Content = root };
                Token = page.ShowDetail(title, scroll, back, message: source);
            }

            internal void Add(UIElement item) => content.Children.Add(item);
            internal void Note(string text) => Add(LabelText(text, 14, true));
            internal void Text(string text)
            {
                var label = LabelText(text, 17);
                label.IsTextSelectionEnabled = true;
                Add(label);
            }

            internal void Button(string caption, Action run, bool primary = false)
            {
                Add(page.CommandButton(caption, () =>
                {
                    if (!busy && !Token.IsCancellationRequested && !page.settingBusy && !page.sending) run();
                }, primary));
            }

            internal void Result(string text)
            {
                status.Text = text;
                scroll.ChangeView(null, 0, null, true);
            }

            internal void Clear() => content.Children.Clear();

            internal async void Load<T>(Func<CancellationToken, Task<T>> read, Action<T> display)
            {
                if (Token.IsCancellationRequested || busy) return;
                busy = true;
                page.featureBusy++;
                Result("正在加载…");
                try
                {
                    var data = await Task.Run(() => read(Token), Token);
                    if (Token.IsCancellationRequested) return;
                    status.Text = "";
                    busy = false;
                    display(data);
                }
                catch (Exception ex) { busy = false; if (!Token.IsCancellationRequested) Result(Error(ex)); }
                finally { page.featureBusy--; }
            }

            internal async void Submit(string action, string prompt, Func<CancellationToken, Task> write,
                Action complete = null, bool once = false)
            {
                if (busy || page.settingBusy || page.sending || Token.IsCancellationRequested) return;
                busy = page.settingBusy = true;
                page.featureBusy++;
                content.IsHitTestVisible = false;
                try
                {
                    if (!await Confirm(action, prompt, action) || Token.IsCancellationRequested) return;
                    if (once) Clear();
                    Result("正在提交…");
                    await Task.Run(() => write(Token), Token);
                    if (Token.IsCancellationRequested) return;
                    page.settingBusy = false;
                    Clear();
                    Result("已完成");
                    complete?.Invoke();
                    page.Render();
                    await page.SaveLocal();
                }
                catch (Exception ex)
                {
                    if (!Token.IsCancellationRequested) Result(once ? "结果未确认，请在官方微信核实，切勿重复操作。" : Error(ex) + "。请核实结果后再操作。");
                }
                finally
                {
                    content.IsHitTestVisible = true;
                    busy = page.settingBusy = false;
                    page.featureBusy--;
                }
            }
        }

        private static string ShortLabel(string text, int length = 28)
        {
            var value = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (value.Length <= length) return value;
            return value.Substring(0, char.IsHighSurrogate(value[length - 1]) ? length - 1 : length) + "…";
        }

        private static string LocalStamp(uint seconds) =>
            DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    }
}
