using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;
using System.IO.Compression;
namespace WeChat.Core
{

    // Keep at most one compressed pack in memory. Archive names are never
    // mapped to local paths. Validate each original against the detail order.
    internal sealed class StickerArchive
    {
        internal readonly string Product;
        private readonly byte[] zip;
        private readonly Dictionary<string, string> originals = new Dictionary<string, string>();
        private readonly Dictionary<string, string> thumbnails = new Dictionary<string, string>();

        private static byte[] Read(ZipArchiveEntry member)
        {
            Require(member != null && member.Length > 0 && member.Length <= 4 * 1024 * 1024,
                "表情包内文件大小无效");
            using (var stream = member.Open())
            {
                var data = new byte[(int)member.Length];
                int position = 0;
                while (position < data.Length)
                {
                    int n = stream.Read(data, position, data.Length - position);
                    Require(n > 0, "表情包文件不完整");
                    position += n;
                }
                Require(stream.ReadByte() < 0, "表情包文件过大");
                return data;
            }
        }

        internal StickerArchive(StickerPack pack, byte[] data, CancellationToken ct)
        {
            Product = pack.Id;
            Require(Product.IndexOfAny(new[] { '/', '\\', ':' }) < 0 && Product != "." && Product != ".." &&
                pack.Items.Count > 0 && pack.Items.Count <= 500 && data?.Length > 0 &&
                data.Length <= MessageCard.StickerLimit, "不支持此表情包格式");
            zip = data;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var archive = new ZipArchive(new MemoryStream(data, false), ZipArchiveMode.Read))
            {
                Require(archive.Entries.Count <= pack.Items.Count * 2 + 8, "表情包内文件过多");
                long total = 0;
                bool icon = false;
                foreach (var entry in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var path = entry.FullName;
                    Require(path.StartsWith(Product + "/", StringComparison.Ordinal) && !path.Contains("\\") &&
                        !path.Any(char.IsControl) && path.Split('/').All(p => p != ".." && p != ".") &&
                        seen.Add(path), "表情包路径无效");
                    if (path.EndsWith("/", StringComparison.Ordinal)) { Require(entry.Length == 0, "目录无效"); continue; }
                    byte[] bytes = Read(entry);
                    total += bytes.Length;
                    Require(total <= 64 * 1024 * 1024, "表情包解压后过大");
                    var name = path.Substring(Product.Length + 1).ToLowerInvariant();
                    if (name == "icon.png")
                    {
                        Require(AccountClient.StickerFormat(bytes) == 1, "表情包图标无效");
                        icon = true;
                        continue;
                    }
                    var parts = name.Split('/', '.');
                    int position = 0;
                    Require(parts.Length == 3 && (parts[0] == "large" || parts[0] == "thumb") &&
                        parts[1].All(c => c >= '0' && c <= '9') && int.TryParse(parts[1], out position) &&
                        position > 0 && position <= pack.Items.Count, "表情编号超出范围");
                    bool original = parts[0] == "large";
                    if (parts[2] == "wxgf" && original) Require(IsWxgf(bytes), "表情容器无效");
                    else
                    {
                        Require(new[] { "gif", "png", "jpg", "jpeg" }.Contains(parts[2]), "表情包内文件格式无效");
                        AccountClient.StickerFormat(bytes);
                    }
                    string id = pack.Items[position - 1].Id;
                    var map = original ? originals : thumbnails;
                    Require(!map.ContainsKey(id) && (!original || CdnChannel.Digest(bytes) == id),
                        "表情包内文件与详情不匹配");
                    map.Add(id, path);
                }
                Require(icon && originals.Count == pack.Items.Count && thumbnails.Count == pack.Items.Count,
                    "表情包缺少内容");
            }
        }

        internal static bool IsWxgf(byte[] data)
        {
            if (data == null || data.Length <= 15 || data.Length > MessageCard.StickerLimit ||
                data[0] != 'w' || data[1] != 'x' || data[2] != 'g' || data[3] != 'f' ||
                data[4] < 15 || data[4] >= data.Length || data[5] != 0 || data[6] > 5) return false;
            int w = (data[7] << 8) | data[8], h = (data[9] << 8) | data[10];
            return w > 0 && h > 0 && w <= 16384 && h <= 16384 && (long)w * h <= 50000000;
        }

        internal byte[] Get(string id, bool original)
        {
            string name;
            Require((original ? originals : thumbnails).TryGetValue(id, out name), "当前表情不在此合集");
            using (var archive = new ZipArchive(new MemoryStream(zip, false), ZipArchiveMode.Read))
            {
                var data = Read(archive.GetEntry(name));
                if (original) Require(CdnChannel.Digest(data) == id, "表情原文件校验失败");
                return data;
            }
        }
    }

    public sealed partial class AccountClient
    {
        internal async Task<StickerArchive> DownloadPackAsync(StickerPack pack, ICdnTransport http,
            CancellationToken ct, IProgress<int> progress)
        {
            Require(pack.Free && pack.Items.Count != 0, "当前表情包暂不支持下载");
            var membership = await StickerPacksAsync(true, ct).ConfigureAwait(false);
            Require(membership.Contains(pack.Id), "请先添加这套表情");
            var detail = await StickerPackAsync(pack.Id, ct).ConfigureAwait(false);
            Require(pack.Items.Select(s => s.Id).SequenceEqual(detail.Items.Select(s => s.Id)),
                "表情包已有更新，请重新打开");
            var file = await PackLocatorAsync(detail, ct).ConfigureAwait(false);
            using (var ticket = await GetCdnAsync(ct).ConfigureAwait(false))
            {
                var data = await new CdnChannel(ticket, http).Download(file, ct, progress,
                    MessageCard.StickerLimit, "2_" + detail.Id).ConfigureAwait(false);
                return new StickerArchive(detail, data, ct);
            }
        }
    }
}
