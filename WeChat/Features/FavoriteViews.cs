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
        private void Favorites_Click(object sender, RoutedEventArgs e) => FavoriteHome();

        private void FavoriteHome()
        {
            var view = new OperationView(this, "收藏");
            view.Button("新建文字收藏", () => FavoriteComposer(null));
            view.Button("管理标签", () => FavoriteTags(null));
            view.Button("查看收藏空间", () => view.Load(ct => client.FavoriteSpaceAsync(ct), view.Result));
            view.Load(ct => client.FavoriteIndexAsync(false, ct), index =>
            {
                uint[] ids = index.Times.OrderByDescending(k => k.Value).ThenByDescending(k => k.Key).Select(k => k.Key).ToArray();
                view.Note(ids.Length + " 条收藏" + (index.Skipped > 0 ? " · 跳过 " + index.Skipped + " 项" : ""));
                if (ids.Length > 0) FavoritePage(view, ids, 0);
            });
        }

        private void FavoritePage(OperationView view, uint[] ids, int offset)
        {
            var slice = ids.Skip(offset).Take(20).ToArray();
            var list = new StackPanel();
            view.Add(list);
            Action load = null;
            load = () => view.Load(ct => client.FavoritesAsync(slice, ct), items =>
            {
                list.Children.Clear();
                if (items.Length < slice.Length) list.Children.Add(LabelText((slice.Length - items.Length) + " 条详情不可用", 14, true));
                foreach (var item in items)
                {
                    var button = CommandButton("", () => FavoriteDetails(item));
                    var body = new StackPanel();
                    body.Children.Add(LabelText(ShortLabel(item.Title, 40), 17));
                    if (!string.IsNullOrWhiteSpace(item.Body)) body.Children.Add(LabelText(ShortLabel(item.Body, 72), 15));
                    if (item.Updated != 0) body.Children.Add(LabelText(LocalStamp(item.Updated), 13, true));
                    button.Content = body;
                    button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    list.Children.Add(button);
                }
                if (offset + slice.Length < ids.Length)
                    list.Children.Add(CommandButton("加载更多", () =>
                    {
                        list.Children.RemoveAt(list.Children.Count - 1);
                        FavoritePage(view, ids, offset + slice.Length);
                    }));
            });
            list.Children.Add(CommandButton("重新加载本页", load));
            load();
        }

        private void FavoriteComposer(ChatMessage m)
        {
            var view = new OperationView(this, "添加到收藏", m == null ? (Action)FavoriteHome : null, m);
            var input = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, PlaceholderText = "输入文字",
                MaxLength = 16384, MinHeight = 108 };
            if (m == null) view.Add(input);
            else if (m.Type == 3) view.Note("仅支持微信已有副本的图片。将下载图片并提交文件摘要检查秒传。");
            else view.Text(m.Body);
            view.Button("收藏", () =>
            {
                string body = input.Text;
                if (m == null && string.IsNullOrWhiteSpace(body)) { view.Result("请先输入文字"); return; }
                view.Submit("收藏", "保存到微信收藏？", ct => client.SaveFavoriteAsync(m, body, cdn, ct),
                    () => { view.Result("已收藏"); view.Button("查看收藏", FavoriteHome); });
            }, true);
        }

        private void FavoriteDetails(FavoriteEntry item)
        {
            var view = new OperationView(this, "收藏详情", FavoriteHome);
            view.Text(item.Title);
            if (item.Updated > 0) view.Note(LocalStamp(item.Updated));
            if (item.Body.Length > 0) view.Text(item.Body);
            else view.Note("此类收藏仅显示摘要");
            view.Button("管理这条收藏的标签", () => FavoriteTags(item));
            Action<string, FavoriteChange> add = (label, action) => view.Button(label, () =>
                view.Submit(label, label + "「" + ShortLabel(item.Body.Length == 0 ? item.Title : item.Body) + "」？",
                    ct => client.ChangeFavoriteAsync(action, item, 0, null, ct), FavoriteHome));
            add("设为星标", FavoriteChange.Star);
            add("取消星标", FavoriteChange.Unstar);
            add("更新到收藏顶部", FavoriteChange.Touch);
            if (item.Editable && item.Body.Length <= 16384)
                view.Button("编辑文字", () =>
                {
                    var editor = new OperationView(this, "编辑收藏", () => FavoriteDetails(item));
                    var input = new TextBox { Text = item.Body, MaxLength = 16384, AcceptsReturn = true,
                        TextWrapping = TextWrapping.Wrap, MinHeight = 120 };
                    editor.Add(input);
                    editor.Button("保存", () =>
                    {
                        string value = input.Text;
                        editor.Submit("保存", "更新这条文字收藏？", ct =>
                            client.ChangeFavoriteAsync(FavoriteChange.Edit, item, 0, value, ct), FavoriteHome);
                    }, true);
                });
            add("删除收藏", FavoriteChange.Delete);
        }

        private void FavoriteTags(FavoriteEntry entry)
        {
            var view = new OperationView(this, "收藏标签", entry == null ? (Action)FavoriteHome : () => FavoriteDetails(entry));
            if (entry != null)
            {
                var input = new TextBox { Style = (Style)Resources["CenteredField"], PlaceholderText = "新标签", MaxLength = 28 };
                view.Add(input);
                view.Button("新建并添加", () =>
                {
                    string name = input.Text.Trim();
                    view.Submit("新建并添加", "添加标签「" + name + "」？", ct =>
                        client.ChangeFavoriteAsync(FavoriteChange.Bind, entry, 0, name, ct), FavoriteHome);
                });
            }
            view.Load(ct => client.FavoriteIndexAsync(true, ct), index =>
            {
                if (index.Tags.Count == 0) view.Note("暂无标签");
                foreach (var pair in index.Tags.OrderBy(k => k.Value))
                {
                    string name = pair.Value;
                    uint id = pair.Key;
                    if (entry == null)
                        view.Button(ShortLabel(name), () =>
                        {
                            var editor = new OperationView(this, "管理标签", () => FavoriteTags(null));
                            var box = new TextBox { Style = (Style)Resources["CenteredField"], Text = name, MaxLength = 28 };
                            editor.Add(box);
                            editor.Button("重命名", () =>
                            {
                                string value = box.Text.Trim();
                                editor.Submit("重命名", "将所有收藏中的「" + name + "」改为「" + value + "」？",
                                    ct => client.ChangeFavoriteAsync(FavoriteChange.RenameTag, null, id, value, ct), () => FavoriteTags(null));
                            });
                            editor.Button("删除标签", () => editor.Submit("删除标签", "从所有收藏中删除「" + name + "」？",
                                ct => client.ChangeFavoriteAsync(FavoriteChange.DeleteTag, null, id, null, ct), () => FavoriteTags(null)));
                        });
                    else
                    {
                        bool bound = entry.Tagged(id);
                        string action = bound ? "移除标签" : "添加标签";
                        view.Button(action + " · " + ShortLabel(name, 16), () => view.Submit(action, action + "「" + name + "」？",
                            ct => client.ChangeFavoriteAsync(bound ? FavoriteChange.Unbind : FavoriteChange.Bind,
                                entry, id, name, ct), FavoriteHome));
                    }
                }
            });
        }
    }
}
