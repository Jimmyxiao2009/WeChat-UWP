using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    internal sealed class FavoriteIndex
    {
        internal Dictionary<uint, uint> Times = new Dictionary<uint, uint>();
        internal Dictionary<uint, string> Tags = new Dictionary<uint, string>();
        internal int Skipped;
    }

    internal sealed class FavoriteEntry
    {
        internal uint Id, Updated, Sequence;
        internal string Title, Body;
        internal System.Xml.Linq.XElement Root;
        internal bool Editable => (string)Root.Attribute("type") == "1" && Root.Elements("desc").Count() == 1 &&
            !Root.Element("desc").HasElements && Root.Element("datalist") == null;
        internal bool Tagged(uint id) => Root.Element("tagidlist")?.Elements("tagid").Any(t => t.Value == id.ToString()) == true;
    }

    internal enum FavoriteChange { Star, Unstar, Delete, Touch, Bind, Unbind, DeleteTag, RenameTag, Edit }

    public sealed partial class AccountClient
    {
        internal async Task<string> FavoriteSpaceAsync(CancellationToken ct)
        {
            var info = await Exchange(438, "getfavinfo", Request(), ct).ConfigureAwait(false);
            if (!info.Has(3)) return "未返回收藏空间";
            return string.Format("已用 {0:0.##} MB  /  共 {1:0.##} MB", (info.Optional(2) ?? 0) / 1048576d, info.UInt(3) / 1048576d);
        }

        internal async Task<FavoriteIndex> FavoriteIndexAsync(bool tags, CancellationToken ct)
        {
            var index = new FavoriteIndex();
            var key = Empty;
            var seen = new HashSet<string>();
            for (int page = 0; page < 100; page++)
            {
                var request = new Writer().UInt(1, tags ? 4u : 1u).Buffer(3, key).UInt(4, 1);
                var p = new Proto(await Call(400, "favsync", request.Build(), ct).ConfigureAwait(false));
                if (p.Int32(1) != 0) throw new ServiceException(p.Int32(1));
                if (p.Has(2))
                {
                    var list = p.Child(2);
                    var rows = list.Children(2, 4096).ToArray();
                    Require((list.Optional(1) ?? (uint)rows.Length) == (uint)rows.Length, "收藏列表不完整");
                    foreach (var row in rows)
                    {
                        if (row.UInt(1) != (tags ? 229u : 200u)) { index.Skipped++; continue; }
                        var data = new Proto(row.Unbuffer(2));
                        uint id = unchecked((uint)data.Int32(1));
                        Require(id != 0, "收藏编号无效");
                        var flags = Narrow(data.Optional(3) ?? 0);
                        if (tags)
                        {
                            if (flags != 0) index.Tags.Remove(id);
                            else index.Tags[id] = data.Limited(2, 4096, true);
                        }
                        else if ((flags & 1) != 0) index.Times.Remove(id);
                        else index.Times[id] = Narrow(data.Optional(4) ?? 0);
                        Require(index.Times.Count <= 100000 && index.Tags.Count <= 4096, "收藏数量过多");
                    }
                }
                if ((p.Optional(4) ?? 0) == 0) return index;
                key = p.Unbuffer(3);
                Require(key.Length > 0 && key.Length <= 65536 && seen.Add(Convert.ToBase64String(key)), "收藏同步游标无效");
            }
            throw new System.IO.InvalidDataException("收藏页数过多");
        }

        internal async Task<FavoriteEntry[]> FavoritesAsync(uint[] ids, CancellationToken ct)
        {
            var wanted = ids.ToArray();
            Require(wanted.Length > 0 && wanted.Length <= 50 && !wanted.Contains(0u) &&
                wanted.Distinct().Count() == wanted.Length, "收藏编号无效");
            var p = await Exchange(402, "batchgetfavitem", Request().UInt(2, (uint)wanted.Length).Packed(3, wanted), ct)
                .ConfigureAwait(false);
            var found = p.Children(3, 1024).ToLookup(row => row.UInt32(1));
            var entries = new List<FavoriteEntry>();
            foreach (var id in wanted)
            {
                if (found[id].Count() != 1) continue;
                var row = found[id].Single();
                if ((row.Optional(2) ?? 0) != 0 || ((row.Optional(4) ?? 0) & 1) != 0) continue;
                try
                {
                    var root = ChatMessage.Xml(row.Limited(3, 4 * 1024 * 1024, true), 4194304, 8192);
                    if (root.Name != "favitem") continue;
                    string type = (string)root.Attribute("type");
                    string title = (string)root.Element("title") ?? (string)root.Element("weburlitem")?.Element("title");
                    string text = (string)root.Element("desc") ?? (string)root.Element("weburlitem")?.Element("desc");
                    entries.Add(new FavoriteEntry {
                        Root = root, Id = id, Updated = Narrow(row.Optional(5) ?? 0), Sequence = Narrow(row.Optional(6) ?? 0),
                        Title = !string.IsNullOrWhiteSpace(title) ? title : type == "1" ? "文字" : type == "2" ? "图片" :
                            type == "4" ? "视频" : type == "5" ? "链接" : type == "18" ? "笔记" : "收藏项目",
                        Body = text ?? ""
                    });
                }
                catch (System.Xml.XmlException) { }
                catch (System.IO.InvalidDataException) { }
            }
            return entries.ToArray();
        }

        internal async Task ChangeFavoriteAsync(FavoriteChange action, FavoriteEntry entry, uint tag, string value, CancellationToken ct)
        {
            bool tagOnly = action == FavoriteChange.DeleteTag || action == FavoriteChange.RenameTag;
            uint id = tagOnly ? tag : entry?.Id ?? 0;
            Require(id != 0, "请选择收藏或标签");
            var request = Request();
            Proto p;
            switch (action)
            {
                case FavoriteChange.Star:
                case FavoriteChange.Unstar:
                    await Exchange(14387, "starfav", request.UInt(2, id).UInt(3, action == FavoriteChange.Star ? 1u : 2u), ct)
                        .ConfigureAwait(false);
                    return;
                case FavoriteChange.Touch:
                    p = await Exchange(426, "modfavitem", request.UInt(2, id).UInt(3, 1)
                        .Child(4, new Writer().UInt(1, 1).UInt(2, Now)).UInt(5, 0), ct).ConfigureAwait(false);
                    Require(p.UInt32(5) > 0, "收藏更新时间未确认");
                    return;
                case FavoriteChange.Delete:
                    p = await Exchange(403, "batchdelfavitem", request.UInt(2, 1).Packed(3, new[] { id }), ct).ConfigureAwait(false);
                    var result = p.Child(3);
                    Require(unchecked((uint)result.Int32(2)) == id && result.Int32(1) == 0, "未确认删除这条收藏");
                    return;
                case FavoriteChange.Bind:
                case FavoriteChange.Unbind:
                    Require(tag != 0 || action == FavoriteChange.Bind, "请选择标签");
                    Require(!string.IsNullOrWhiteSpace(value) && (tag != 0 || value.Length <= 28), "标签应为 1 到 28 个字");
                    var binding = new Writer().UInt(1, id).UInt(2, tag).Text(3, value, 4096)
                        .UInt(4, action == FavoriteChange.Bind ? 1u : 2u);
                    p = await Exchange(6983, "batchbindtags", request.UInt(2, 1).Child(3, binding), ct).ConfigureAwait(false);
                    foreach (var changed in p.Children(3, 256)) { changed.UInt32(1); changed.Limited(2, 4096); }
                    return;
                case FavoriteChange.DeleteTag:
                case FavoriteChange.RenameTag:
                    bool remove = action == FavoriteChange.DeleteTag;
                    request.UInt(2, 1);
                    if (remove) request.Packed(3, new[] { tag });
                    else
                    {
                        Require(!string.IsNullOrWhiteSpace(value) && value.Length <= 28, "标签应为 1 到 28 个字");
                        request.Child(3, new Writer().UInt(1, tag).Text(2, value, 112));
                    }
                    p = await Exchange(remove ? 6919 : 6926, remove ? "batchdeltags" : "batchrenametags", request, ct)
                        .ConfigureAwait(false);
                    Require(p.Numbers(3).SequenceEqual(new[] { 0UL }), "标签操作未确认");
                    return;
                case FavoriteChange.Edit:
                    Require(entry.Editable && !string.IsNullOrWhiteSpace(value) && value.Length <= 16384, "仅能编辑纯文字收藏");
                    var fresh = (await FavoritesAsync(new[] { id }, ct).ConfigureAwait(false)).SingleOrDefault();
                    Require(fresh != null && fresh.Sequence == entry.Sequence && System.Xml.Linq.XNode.DeepEquals(fresh.Root, entry.Root),
                        "收藏已更新，请刷新后重试");
                    fresh.Root.Element("desc").Value = value;
                    p = await Exchange(426, "modfavitem", request.UInt(2, id).UInt(3, 1)
                        .Child(4, new Writer().UInt(1, 1).UInt(2, 0)).UInt(5, 0)
                        .Text(7, fresh.Root.ToString(System.Xml.Linq.SaveOptions.DisableFormatting), 4194304), ct).ConfigureAwait(false);
                    Require(!p.Has(7) && p.Has(3), "编辑结果未确认");
                    p.UInt32(3);
                    return;
                default: throw new ArgumentOutOfRangeException(nameof(action));
            }
        }
    }
}
