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
        private void OfficialPage(string id, Action back)
        {
            var view = new OperationView(this, "公众号服务", back);
            view.Button("服务通知设置", () =>
            {
                var notices = new OperationView(this, "服务通知", () => OfficialPage(id, back));
                notices.Load(ct => client.ServiceNoticesAsync(id, ct), lines =>
                {
                    if (lines.Count == 0) notices.Note("没有可显示的服务通知设置");
                    foreach (string line in lines) notices.Text(line);
                });
            });
            view.Load(ct => client.ServiceInfoAsync(id, false, ct), info =>
            {
                view.Text(info.Name ?? Display(id));
                view.Note(info.Signature);
                if (info.Menu.Count == 0) view.Note("暂无支持的菜单项");
                foreach (var item in info.Menu)
                    view.Button(ShortLabel(item.Caption), () =>
                    {
                        if (item.Link != null)
                        {
                            var state = LabelText("");
                            view.Add(state);
                            OpenExternal(item.Link, state, view.Token);
                        }
                        else view.Submit("发送菜单命令", "向「" + Display(id) + "」发送「" + item.Caption + "」？",
                            ct => client.ClickServiceAsync(item, ct), () => view.Result("命令已发送，回复请查看公众号会话。"));
                    });
            });
        }

        private void MiniDetails(ChatMessage message)
        {
            var view = new OperationView(this, "小程序资料", () => CardDetails(message, message.Card), message);
            view.Load(ct => client.ServiceInfoAsync(message.Card.MiniId, true, ct), app =>
            {
                view.Text(app.Name);
                view.Note(app.Signature);
                if (app.Version == 0 || !MediaRef.Hex32(app.Checksum)) return;
                view.Note("版本 " + app.Version + " · 此客户端不能运行小程序");
                view.Button("查询程序包来源", () => view.Load(ct => client.PackageHostAsync(app, ct),
                    host => view.Result("程序包服务器 · " + host)));
            });
        }

        private void ArticleDetails(ChatMessage message)
        {
            var view = new OperationView(this, "公众号链接检查", () => CardDetails(message, message.Card), message);
            view.Note("向微信查询文章链接，只显示返回的操作码。登录参数不会传给外部浏览器。");
            view.Button("检查文章链接", () => view.Load(ct => client.CheckArticleAsync(message.Card.Link, ct),
                code => view.Result("已解析公众平台链接 · 操作码 " + code)));
        }
    }
}
