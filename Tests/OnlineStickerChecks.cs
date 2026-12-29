using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WeChat.Core;

internal static partial class Program
{
    private const string StickerHost = "https://sample.qpic.cn/";
    private static Writer Metadata(string id, string path = "smile") =>
        new Writer().Text(1, id, 32).Text(2, StickerHost + path, 256).Text(3, StickerHost + path, 256);
    private static Writer PackSummary(string id, string name = "晴天日记", uint type = 4, uint flags = 0) =>
        new Writer().Text(1, id, 256).Text(2, StickerHost + "smile", 256).Text(3, name, 256)
            .Text(4, "带上好心情，出发啦", 256).UInt(7, type).UInt(8, flags);
    private static Writer CaptionPair(string language, string text) =>
        new Writer().Text(1, language, 64).Text(2, text, 128);
    private static Writer PackPage(uint ret) => new Writer().Child(1, new Writer().UInt(1, ret));
    private static byte[] SavedPage(params string[] ids)
    {
        var page = Ok().UInt(4, 1).Text(8, "v1", 32);
        foreach (var id in ids) page.Text(3, id, 32);
        return page.Build();
    }

    private static async Task OnlineStickerChecks()
    {
        var fake = new Fake();
        var client = new AccountClient(fake);
        var ct = CancellationToken.None;
        string a = new string('a', 32), b = new string('b', 32);
        int requests = 0;
        fake.Respond = (op, path, raw) =>
        {
            var req = new Proto(raw);
            Check(op == 697 && path.EndsWith("/mmbatchemojidownload") && req.UInt(1) == 0 &&
                req.UInt(2) == 2 && req.UInt(4) == 0, "saved page request");
            if (++requests == 1)
            {
                Check(req.Bytes(5).Length == 0, "initial sticker cursor");
                return Ok().Text(3, a.ToUpperInvariant(), 32).Bytes(6, new byte[] { 7, 2 }).Build();
            }
            Check(req.Bytes(5).SequenceEqual(new byte[] { 7, 2 }), "opaque continuation without index");
            return Ok().Text(3, b, 32).UInt(4, 1).Child(5, Metadata(b)).Child(5, Metadata(a))
                .Text(8, "list-version", 128).Build();
        };
        var saved = await client.SavedStickersAsync(ct);
        Check(requests == 2 && saved.Ids.SequenceEqual(new[] { a, b }) && saved.Version == "list-version" &&
            saved.Metadata[a].HasOriginal, "metadata joined by canonical ID");
        foreach (var malformed in new[] { Ok().Text(3, a, 32), Ok().UInt(2, 0).Text(3, a, 32),
            Ok().Text(3, a, 32).Text(3, a, 32).UInt(4, 1), Ok().Text(3, "invalid", 32).UInt(4, 1),
            Ok().Text(3, a, 32).UInt(4, 1).Child(5, Metadata(b)), Ok().Bytes(6, new byte[65537]) })
        {
            fake.Respond = (op, path, raw) => malformed.Build();
            Reject<InvalidDataException>(() => client.SavedStickersAsync(ct).GetAwaiter().GetResult());
        }
        requests = 0;
        fake.Respond = (op, path, raw) => Ok().Text(3, ++requests == 1 ? a : b, 32).Bytes(6, Hex("02")).Build();
        Reject<InvalidDataException>(() => client.SavedStickersAsync(ct).GetAwaiter().GetResult());
        Check(requests == 2, "cycle stopped without third read");
        fake.Respond = (op, path, raw) =>
        {
            var p = new Proto(raw);
            Check(p.UInt(2) == 1 && p.Items(3).Count() == 2 && !p.Has(5), "metadata-only request");
            return Ok().Child(5, Metadata(b)).Child(5, new Writer().Text(1, a, 32)
                .Text(2, "https://example.invalid/s", 128).Text(3, "http://127.0.0.1/", 128)).Build();
        };
        var lookup = await client.StickerMetadataAsync(new[] { a, b }, ct);
        Check(lookup[b].HasOriginal && !lookup[a].HasOriginal && lookup[a].Thumbnail == null, "filter sticker domains");
        Reject<InvalidDataException>(() => client.StickerMetadataAsync(new[] { b, b }, ct).GetAwaiter().GetResult());
        fake.Respond = (op, path, raw) => Ok().Child(5, Metadata(b)).Build();
        Reject<InvalidDataException>(() => client.StickerMetadataAsync(new[] { a }, ct).GetAwaiter().GetResult());
        fake.Respond = (op, path, raw) => Ok().Child(5, Metadata(a)).Child(5, Metadata(a)).Build();
        Reject<InvalidDataException>(() => client.StickerMetadataAsync(new[] { a }, ct).GetAwaiter().GetResult());
        requests = 0;
        fake.Respond = (op, path, raw) =>
        {
            var p = new Proto(raw);
            Check(op == 411 && path.EndsWith("/getemotionlist") && p.UInt(3) == 8 && p.UInt(4) == 13, "added request");
            switch (++requests)
            {
                case 1: return PackPage(2).Buffer(2, Hex("11")).Child(4, PackSummary("stale")).Build();
                case 2: return PackPage(3).Build();
                case 3:
                    Check(p.Unbuffer(2).Length == 0, "restart clears cursor");
                    return PackPage(2).Buffer(2, Hex("11")).Child(4, PackSummary("current")).Build();
                default: return Ok().Child(4, PackSummary("second")).Build();
            }
        };
        var added = await client.StickerPacksAsync(true, ct);
        Check(added.Complete && added.Pages == 2 && added.Contains("current") && !added.Contains("stale") &&
            added.Packs.Count == 2, "retry from first page once");
        fake.Respond = (op, path, raw) => PackPage(3).Build();
        Reject<ServiceException>(() => client.StickerPacksAsync(true, ct).GetAwaiter().GetResult());
        fake.Respond = (op, path, raw) => Ok().Child(4, PackSummary("p")).Child(4, PackSummary("p")).Build();
        Reject<InvalidDataException>(() => client.StickerPacksAsync(true, ct).GetAwaiter().GetResult());
        fake.Respond = (op, path, raw) =>
        {
            var req = new Proto(raw);
            Check(req.UInt(3) == 5 && req.UInt(4) == 5, "store request");
            return req.Unbuffer(2).Length == 0 ? PackPage(2).Buffer(2, Hex("aa")).Child(4, PackSummary("p")).Build() :
                Ok().Child(4, PackSummary("p")).Child(4, PackSummary("q")).Build();
        };
        var first = await client.StickerPacksAsync(false, ct);
        var store = await client.StickerPacksAsync(false, ct, first);
        Check(!first.Complete && first.Packs.Count == 1 && store.Complete && store.Packs.Count == 2, "store continuation and overlap");
        Reject<InvalidDataException>(() => client.StickerPacksAsync(false, ct, store).GetAwaiter().GetResult());
        fake.Respond = (op, path, raw) =>
        {
            var p = new Proto(raw);
            Check(p.Text(2) == "current", "detail identity");
            if (op == 521) return Ok().Child(3, new Writer().Text(1, b, 32).Child(3, CaptionPair("en", "hi")))
                .Child(3, new Writer().Text(1, a, 32).Child(3, CaptionPair("en", "hello"))
                    .Child(3, CaptionPair("zh_CN", "你好"))).Build();
            Check(op == 412 && p.UInt(3) == 3 && p.UInt(4) == ulong.MaxValue, "detail version -1");
            return Ok().Child(2, PackSummary("current")).Child(3, Metadata(a)).Child(3, Metadata(b)).Build();
        };
        var pack = await client.StickerPackAsync("current", ct);
        await client.StickerCaptionsAsync(pack, ct);
        Check(pack.Free && pack.Items[0].Caption == "你好" && pack.Items[1].Caption == "hi", "captions by digest and locale");
        Reject<InvalidDataException>(() => pack.ApplyCaptions(new Proto(Ok().Child(3, new Writer().Text(1, a, 32)
            .Child(3, CaptionPair("en", "hello")).Child(3, CaptionPair("EN", "hi"))).Build())));
        Check(pack.Items[0].Caption == "你好", "invalid captions do not partially apply");
        Reject<InvalidDataException>(() => StickerPack.Detail(new Proto(Ok().Child(2, PackSummary("another")).Build()), "p"));
        Reject<InvalidDataException>(() => StickerPack.Detail(new Proto(Ok().Child(2, PackSummary("p"))
            .Child(3, Metadata(a)).Child(3, Metadata(a)).Build()), "p"));
        foreach (var unavailable in new[] { PackSummary("p", type: 0), PackSummary("p", flags: 8),
            PackSummary("p").UInt(10, 1), PackSummary("com.tencent.xin.emoticon.tusiji") })
            Check(!new StickerPack(new Proto(unavailable.Build())).Free, "restricted pack");
        var index = new StickerIndex();
        index.Replace(saved);
        index.Replace(added);
        index.Keep(a, new byte[144]);
        index.Keep(b, new byte[128 * 1024 + 1]);
        var bytes = index.Snapshot("me");
        Check(!System.Text.Encoding.UTF8.GetString(bytes).Contains("qpic") &&
            !System.Text.Encoding.UTF8.GetString(bytes).Contains("list-version"), "local index excludes transport");
        var restored = StickerIndex.Restore("me", bytes);
        Check(restored.Stills.Count == 1 && restored.Saved.Ids.SequenceEqual(saved.Ids) &&
            restored.Added.Contains("second") && restored.Saved.Metadata.Count == 0, "restore only bounded stills and identity");
        Reject<InvalidDataException>(() => StickerIndex.Restore("different", bytes));
        Reject<InvalidDataException>(() => index.Replace(first));
#if WINDOWS_UWP
        var vault = new WeChat.Protocol.HistoryVault(client.Mail);
        Check(await vault.SaveStickers(bytes) && bytes.All(x => x == 0), "protect sticker index and clear temporary buffer");
        Check((await vault.LoadStickers()).Saved.Ids.Count == 2, "reload protected sticker index");
        var other = new WeChat.Protocol.HistoryVault(new Mailbox("another"));
        Check((await other.LoadStickers()).Saved == null, "no other account's stickers");
        vault.Close();
        await WeChat.Protocol.HistoryVault.Clear();
        Check(!WeChat.Protocol.HistoryVault.HasStickers, "clear sticker index");
#endif
        await StickerMutations();
        await PackArchiveChecks();
        StickerNotices();
    }

    private static async Task StickerMutations()
    {
        var ct = CancellationToken.None;
        var fake = new Fake();
        var client = new AccountClient(fake);
        var original = new byte[99000];
        Buffer.BlockCopy(Proto.Utf8.GetBytes("GIF89a"), 0, original, 0, 6);
        string id = CdnChannel.Digest(original), a = new string('a', 32), b = new string('b', 32);
        var state = new List<string> { a, b };
        int uploads = 0, writes = 0, received = 0;
        bool drop = false;
        fake.Respond = (op, path, raw) =>
        {
            var p = new Proto(raw);
            if (op == 697) return SavedPage(state.ToArray());
            if (op == 703)
            {
                var item = p.Child(1);
                Check(path.EndsWith("/mmemojiupload") && item.Text(1) == id && item.UInt(2) == (uint)received &&
                    item.UInt(3) == (uint)original.Length && p.UInt(3) == 1, "uploaded block identity");
                var data = item.Bytes(4);
                Check(data.SequenceEqual(original.Skip(received).Take(98304)), "uploaded block payload");
                uploads++;
                received += data.Length;
                return Ok().Child(2, new Writer().UInt(1, 0).UInt(2, (uint)received).UInt(3, (uint)original.Length)
                    .Text(4, id, 32)).Build();
            }
            Check(path.EndsWith("/mmbackupemojioperate") && op == 698 && p.Text(1) == id && p.UInt(3) == 0, "saved sticker mutation");
            writes++;
            if (!drop)
            {
                state.Remove(id);
                switch ((SavedAction)p.Int32(2))
                {
                    case SavedAction.Add: state.Add(id); break;
                    case SavedAction.First: state.Insert(0, id); break;
                    case SavedAction.After:
                        Check(p.Text(4) == a && p.Text(5) == "v1" && p.Text(6).Length > 16, "fresh move identity");
                        state.Insert(state.IndexOf(a) + 1, id); break;
                    case SavedAction.Remove: break;
                    default: throw new Exception("unknown saved action");
                }
            }
            return Ok().Build();
        };
        var saved = await client.ChangeSavedAsync(SavedAction.Add, id, ct, local: original);
        Check(uploads == 2 && writes == 1 && saved.Ids.Last() == id, "upload in ordered chunks before adding");
        await client.ChangeSavedAsync(SavedAction.Add, id, ct, local: original);
        Check(uploads == 2 && writes == 1, "skip duplicate add");
        var front = await client.ChangeSavedAsync(SavedAction.First, id, ct, saved);
        Check(front.Ids.First() == id, "move to first");
        Reject<InvalidDataException>(() => client.ChangeSavedAsync(SavedAction.Remove, id, ct, saved).GetAwaiter().GetResult());
        Reject<InvalidDataException>(() => client.ChangeSavedAsync(SavedAction.After, id, ct, front, anchor: id).GetAwaiter().GetResult());
        Check(writes == 2, "no stale or self-anchor write");
        var middle = await client.ChangeSavedAsync(SavedAction.After, id, ct, front, anchor: a);
        Check(middle.Ids[1] == id && writes == 3, "move after anchor and verify");
        drop = true;
        Reject<InvalidDataException>(() => client.ChangeSavedAsync(SavedAction.Remove, id, ct, middle).GetAwaiter().GetResult());
        Check(writes == 4 && state.Contains(id), "unconfirmed mutation never retries");
        drop = false;
        var last = await client.ChangeSavedAsync(SavedAction.Remove, id, ct, middle);
        Check(!last.Ids.Contains(id) && writes == 5, "delete readback");
        int calls = 0;
        fake.Respond = (op, path, raw) =>
        {
            calls++;
            return op == 697 ? SavedPage() : Ok().Child(2, new Writer().UInt(1, 0).UInt(2, 0)
                .UInt(3, (uint)original.Length).Text(4, b, 32)).Build();
        };
        Reject<InvalidDataException>(() => client.ChangeSavedAsync(SavedAction.Add, id, ct, local: original).GetAwaiter().GetResult());
        Check(calls == 2, "inconsistent upload stopped before save");
        Reject<InvalidDataException>(() => client.ChangeSavedAsync(SavedAction.Add, a, ct, local: original).GetAwaiter().GetResult());
        Check(calls == 2, "invalid local digest makes no request");
    }

    private static byte[] ArchiveSample(string path, byte[] data, byte[] png)
    {
        using (var memory = new MemoryStream())
        {
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
            {
                using (var s = zip.CreateEntry("sample/icon.png").Open()) s.Write(png, 0, png.Length);
                using (var s = zip.CreateEntry("sample/thumb/1.png").Open()) s.Write(png, 0, png.Length);
                using (var s = zip.CreateEntry(path).Open()) s.Write(data, 0, data.Length);
            }
            return memory.ToArray();
        }
    }

    private static async Task PackArchiveChecks()
    {
        var ct = CancellationToken.None;
        var image = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
        var id = CdnChannel.Digest(image);
        var detail = Ok().Child(2, PackSummary("sample")).Child(3, Metadata(id)).Build();
        var pack = StickerPack.Detail(new Proto(detail), "sample");
        string path = "sample/large/1.gif";
        var data = ArchiveSample(path, image, png);
        var file = new StickerArchive(pack, data, ct);
        Check(file.Get(id, true).SequenceEqual(image) && file.Get(id, false).SequenceEqual(png), "ZIP original and preview");
        Reject<InvalidDataException>(() => file.Get("missing", true));
        foreach (var name in new[] { "sample/large/../1.gif", "other/large/1.gif", "sample/large/2.gif",
            "sample/large/1.exe", "sample/large/1.wxgf", "sample/thumb/1.png" })
            Reject<InvalidDataException>(() => new StickerArchive(pack, ArchiveSample(name, image, png), ct));
        Reject<InvalidDataException>(() => new StickerArchive(pack, ArchiveSample(path, png, png), ct));
        Reject<OperationCanceledException>(() => new StickerArchive(pack, data, new CancellationToken(true)));
        var wxgf = Hex("777867660f0000001000100000000000");
        Check(StickerArchive.IsWxgf(wxgf) && !StickerArchive.IsWxgf(image), "recognize bounded WXGF header");
        wxgf[7] = 255;
        Check(!StickerArchive.IsWxgf(wxgf), "reject oversized WXGF");
        var fake = new Fake { Device = new Writer().UInt(2, 71).UInt(4, 42).Text(5, "test", 80).Build() };
        var client = new AccountClient(fake);
        string key = new string('4', 32);
        var cdn = new LoopCdn { Data = CdnChannel.Transform(data, CdnChannel.Key(key), true), Storage = "2_sample" };
        int acquisitions = 0, mutations = 0;
        bool member = false, paid = false, apply = true;
        fake.Respond = (op, endpoint, raw) =>
        {
            var p = new Proto(raw);
            switch (op)
            {
                case 411: return member ? Ok().Child(4, PackSummary("sample")).Build() : Ok().Build();
                case 412: return paid ? Ok().Child(2, PackSummary("sample", type: 0)).Child(3, Metadata(id)).Build() : detail;
                case 423:
                    acquisitions++;
                    Check(p.Text(2) == "sample" && p.UInt(4) == 0 && p.UInt(5) == 0, "free activation identity");
                    return Ok().Child(2, new Writer().Text(1, "fakecdn", 64).Text(2, key, 32).UInt(3, (uint)data.Length)).Build();
                case 413:
                    mutations++;
                    Check(p.Text(2) == "sample" && (p.UInt(3) == 1 || p.UInt(3) == 2), "pack membership body");
                    if (apply) member = p.UInt(3) == 1;
                    return Ok().Build();
                case 379: return Ok().Child(2, new Writer().UInt(1, 10).UInt(2, 71)
                    .Child(6, Sk("8.8.8.8")).Buffer(8, Hex("abcdef"))).Build();
                default: throw new Exception("unexpected pack operation");
            }
        };
        Reject<InvalidDataException>(() => client.DownloadPackAsync(pack, cdn, ct, null).GetAwaiter().GetResult());
        paid = true;
        Reject<InvalidDataException>(() => client.ChangePackAsync("sample", true, ct).GetAwaiter().GetResult());
        Check(mutations == 0 && acquisitions == 0 && cdn.Posts == 0, "no paid or unowned acquisition");
        paid = false;
        var added = await client.ChangePackAsync("sample", true, ct);
        Check(added.Contains("sample") && acquisitions == 1 && mutations == 1, "verify added membership");
        var archive = await client.DownloadPackAsync(pack, cdn, ct, null);
        Check(archive.Get(id, true).SequenceEqual(image) && acquisitions == 2, "authenticated storage package");
        apply = false;
        Reject<InvalidDataException>(() => client.ChangePackAsync("sample", false, ct).GetAwaiter().GetResult());
        Check(mutations == 2 && acquisitions == 2, "uncertain removal no retry");
        apply = true;
        Check(!(await client.ChangePackAsync("sample", false, ct)).Contains("sample"), "remove pack");
    }

    internal static byte[][] DemoStickerFiles = new byte[0][];
    private static byte[] DemoStickerRead(int op, Proto request)
    {
        var ids = DemoStickerFiles.Select(CdnChannel.Digest).ToArray();
        switch (op)
        {
            case 697:
                if (request.UInt(2) == 2) return SavedPage(ids);
                var list = Ok();
                foreach (var bytes in request.Items(3).Reverse())
                {
                    string id = Proto.Utf8.GetString(bytes);
                    int pos = Array.IndexOf(ids, id);
                    var entry = new Writer().Text(1, id, 32).Text(2, StickerHost + "emoji/" + pos, 256);
                    if (pos > 0) entry.Text(3, StickerHost + "emoji/" + pos, 256);
                    list.Child(5, entry);
                }
                return list.Build();
            case 411:
                var main = PackSummary("day");
                var second = PackSummary("night", "星空漫游");
                if (request.UInt(3) == 8) return Ok().Child(4, main).Child(4, second).Build();
                if (request.Unbuffer(2).Length == 0)
                    return PackPage(2).Buffer(2, Hex("aa")).Child(4, main).Child(4, second)
                        .Child(4, PackSummary("tea", "下午茶")).Build();
                var more = Ok();
                for (int i = 0; i < 13; i++)
                    more.Child(4, PackSummary("set" + i, "心情小镇 " + (i + 1)));
                return more.Build();
            case 412:
                var detail = Ok().Child(2, PackSummary(request.Text(2)));
                for (int i = 0; i < ids.Length; i++) detail.Child(3, Metadata(ids[i], "emoji/" + i));
                return detail.Build();
            case 521:
                var desc = Ok();
                string[] labels = { "早上好", "收到", "出发", "加油", "有点困", "没问题", "在路上", "好呀",
                    "太棒了", "期待", "嘿嘿", "放松", "稍等", "开心", "再见", "晚安", "想你" };
                for (int i = 0; i < ids.Length; i++) desc.Child(3, new Writer().Text(1, ids[i], 32).Child(3, CaptionPair("zh_CN", labels[i])));
                return desc.Build();
            default: throw new Exception("unexpected sticker mutation");
        }
    }

    private static void StickerNotices()
    {
        var box = new Mailbox("me");
        var root = "<sysmsg type='EmojiBackup'><EmojiBackup><DeviceID>" + new string('a', 32) +
            "</DeviceID><OpCode>2</OpCode><EmojiMd5>" + new string('b', 32) + "</EmojiMd5></EmojiBackup></sysmsg>";
        var pack = "<sysmsg type='EmotionBackup'><EmotionBackup><DeviceID>" + new string('a', 32) +
            "</DeviceID><OpCode>1</OpCode><ProductID>new</ProductID></EmotionBackup></sysmsg>";
        foreach (var body in new[] { root, pack })
        {
            var response = Page(4, Msg("weixin", "me", body, 1, 101, 10002));
            Check(box.Apply(response, box.Cursor).StickersChanged && box.MessageCount == 0, "read-only sticker invalidation");
            Check(!box.ApplyPage(response, Proto.Empty, false, true, true).StickersChanged, "old sticker notices ignored");
            Check(!box.Apply(Page(5, Msg("stranger", "me", body, 2, 102, 10002)), box.Cursor).StickersChanged,
                "non-system sticker notice ignored");
            Check(!box.Apply(Page(6, Msg("weixin", "me", body.Replace("<DeviceID>", "<Extra/><DeviceID>"), 3, 103, 10002)),
                box.Cursor).StickersChanged, "unknown sticker notice fields ignored");
        }
    }
}
