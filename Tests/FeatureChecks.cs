using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WeChat.Core;
#if WINDOWS_UWP
using System.Runtime.InteropServices.WindowsRuntime;
#endif

internal static partial class Program
{
    internal static void PopulateHistory(AccountClient client)
    {
        var batch = Enumerable.Range(1, 210).Select(i => Msg("alice", "me",
            i == 12 ? "今天去看向日葵 sunflower" : "路书第 " + i + " 条", 1000u + (uint)i, (uint)i + 1000)).ToArray();
        client.Mail.Apply(Page(15, batch), client.Mail.Cursor);
        client.Mail.Apply(Page(16, Msg("alice", "me", "<msg><appmsg><type>6</type><title>地图.pdf</title>" +
            "<appattach><totallen>4096</totallen></appattach></appmsg></msg>", 1300, 1300, 49),
            Msg("alice", "me", "<msg><appmsg><type>5</type><title>出发时间</title><des>周六上午九点</des>" +
            "<url>https://example.com/</url></appmsg></msg>", 1301, 1301, 49),
            Msg("alice", "me", "<msg><voicemsg voicelength='2875'/></msg>", 1302, 1302, 34),
            Msg("alice", "me", "<msg><img length='1234'/></msg>", 1303, 1303, 3)), client.Mail.Cursor);
    }

    private static async Task HistoryChecks()
    {
        var demo = Demo();
        await demo.RoomAsync(DemoRoom);
        PopulateHistory(demo);
        var box = demo.Mail;
        box.MarkRead("alice", 1190);
        box.MarkUnread(DemoRoom);
        var snapshot = box.SaveHistory();
        Reject<InvalidDataException>(() => Mailbox.RestoreHistory("other", snapshot));
        Reject<InvalidDataException>(() => Mailbox.RestoreHistory("me", snapshot.Take(snapshot.Length - 1).ToArray()));
        var restored = Mailbox.RestoreHistory("me", snapshot);
        Check(restored.MessageCount == box.MessageCount && restored.Cursor.SequenceEqual(Cursor(1, 16)), "archive cursor");
        Check(restored.Conversations().Single(c => c.Peer == "alice").Unread ==
              box.Conversations().Single(c => c.Peer == "alice").Unread &&
              restored.Conversations().Single(c => c.Peer == DemoRoom).MarkedUnread, "archive read state");
        Check(restored.FindContact(DemoRoom).Pinned == true && restored.FindContact(DemoRoom).Muted == true, "archive flags");
        Check(restored.Search("林同学", DemoRoom).Count == 1 && restored.FindRoom(DemoRoom) == null, "cached room alias");
        Check(restored.Search("sUnFlower").Single().ServerId == 1012 && restored.Search("sunFlower", DemoRoom).Count == 0,
            "unicode and scoped search");
        Check(restored.Search("地图", filter: HistoryFilter.Files).Single().Subtype == 6, "find files");
        Check(restored.Search("周六", filter: HistoryFilter.Links).Single().ServerId == 1301, "find link description");
        Check(restored.Search("", filter: HistoryFilter.Voice).Single().ServerId == 1302, "find voice");
        Check(restored.Search("", filter: HistoryFilter.Pictures).Single().ServerId == 1303, "find picture");
        int pos = restored.Position("alice", 1012);
        Check(pos > 100 && restored.History("alice", pos, 1).Single().ServerId == 1012, "open beyond first page");
        Check(restored.Search("路书", limit: 10, skip: 200).Count == 9, "search continuation");
        var fake = new Fake();
        fake.Respond = (op, path, req) =>
        {
            var p = new Proto(req);
            Check(op == 138 && p.UInt(4) == 7 && p.Unbuffer(3).SequenceEqual(new byte[1]), "catch up fresh cursor");
            return Page(2, Cmd(2, new Writer().Child(1, Sk(DemoRoom)).Child(2, Sk("旧名称"))),
                Msg("alice", "me", "older", 2000, 25), Msg("alice", "me", "duplicate", 1012, 1012),
                Msg("alice", "me", "<sysmsg type='revokemsg'><revokemsg><session>alice</session>" +
                    "<newmsgid>1015</newmsgid><replacemsg>撤回</replacemsg></revokemsg></sysmsg>", 1500, 2020, 10002));
        };
        int count = restored.MessageCount;
        var client = new AccountClient(fake, restored);
        var result = await client.CatchUpAsync(Proto.Empty, CancellationToken.None);
        Check(result.More && restored.MessageCount == count + 1 && restored.Cursor.SequenceEqual(box.Cursor), "separate live cursor");
        Check(restored.PeerName(DemoRoom) == "周末骑行小组", "historical settings do not override current");
        var again = Mailbox.RestoreHistory("me", restored.SaveHistory());
        Check(again.Search("撤回", "alice").Single().Recalled && again.Search("duplicate").Count == 0,
            "historical recall and deduplication");
        Check(again.Search("sunflower").Count == 1, "old echo preserves original");
        Reject<ArgumentException>(() => new AccountClient(fake, new Mailbox("other")));
#if WINDOWS_UWP
        var vault = new WeChat.Protocol.HistoryVault(again);
        await vault.Save();
        Check(WeChat.Protocol.HistoryVault.Exists && !vault.SaveFailed, "encrypted history stored");
        var local = Windows.Storage.ApplicationData.Current.LocalCacheFolder;
        var protectedFile = await local.GetFileAsync("history.bin");
        var bytes = (await Windows.Storage.FileIO.ReadBufferAsync(protectedFile)).ToArray();
        Check(!System.Text.Encoding.UTF8.GetString(bytes).Contains("sunflower"), "not plaintext");
        Check((await WeChat.Protocol.HistoryVault.Load("me")).MessageCount == again.MessageCount &&
            await WeChat.Protocol.HistoryVault.Load("else") == null, "encrypted isolated roundtrip");
        vault.Close();
        await WeChat.Protocol.HistoryVault.Clear();
        again.MarkUnread("alice");
        await vault.Save();
        Check(!WeChat.Protocol.HistoryVault.Exists, "closed vault cannot recreate cleared data");
#endif
    }

    private static Writer SettingsRecord(string id, uint flags, uint extra = 0)
    {
        var p = new Writer().Child(1, Sk(id)).Child(2, Sk("测试用户")).Child(3, Sk("A")).Child(4, Sk("A"))
            .UInt(5, 1).UInt(6, 9).UInt(7, uint.MaxValue).UInt(8, flags).UInt(9, 1).Child(10, Sk("备注"))
            .Child(11, Sk("b")).Child(12, Sk("B")).UInt(13, 0).Bytes(14, new byte[] { 1, 2 }).UInt(17, 1)
            .Text(19, "江苏", 60).Text(20, "南京", 60).Text(21, "签名", 200).Text(30, "alias", 60)
            .Text(38, "CN", 10).UInt(82, ulong.MaxValue).UInt(83, extra).Text(125, "preserved", 60);
        return p;
    }

    private static async Task SettingsChecks()
    {
        var fake = new Fake();
        int reads = 0, writes = 0;
        uint flag = 0x401;
        fake.Respond = (op, path, bytes) =>
        {
            var payload = new Proto(bytes);
            if (op == 302)
            {
                Check(path.EndsWith("/getprofile") && payload.Text(2) == "me", "profile request");
                return Ok().Child(2, new Writer().Child(2, Sk("me")).Child(3, Sk("我自己")).Text(13, "签名", 64)
                    .Text(27, "alias", 60)).Child(3, new Writer().Text(10, "https://example.com/a", 80)).Build();
            }
            if (op == 182)
            {
                reads++;
                Check(payload.Child(3).Text(1) == "alice", "refresh exact contact");
                return Ok().UInt(2, 1).Child(3, SettingsRecord("alice", flag)).UInt(4, 0).Build();
            }
            Check(op == 681 && path.EndsWith("/oplog") && payload.Child(1).UInt(1) == 1, "single oplog");
            var item = payload.Child(1).Child(2);
            var record = new Proto(item.Unbuffer(2));
            Check(item.UInt(1) == 2 && record.SkString(1) == "alice" && record.Text(125) == "preserved" &&
                record.UInt(82) == ulong.MaxValue && record.Bytes(14).SequenceEqual(new byte[]{1,2}), "unrelated fields retained");
            flag = record.UInt32(8);
            writes++;
            return new Writer().UInt(1, 0).Child(2, new Writer().UInt(1, 1).UInt(2, 0)).Build();
        };
        var client = new AccountClient(fake);
        var ct = CancellationToken.None;
        var me = await client.ProfileAsync("me", ct);
        Check(me.Nickname == "我自己" && me.Alias == "alias" && me.Signature == "签名" && me.SmallAvatarUrl != null,
            "self projection");
        Check(await client.ChangeSettingAsync("alice", ChatSetting.Pin, true, ct) && flag == 0xc01 &&
            reads == 2 && writes == 1, "pin confirmation read");
        Check(await client.ChangeSettingAsync("alice", ChatSetting.Pin, true, ct) && reads == 3 && writes == 1, "no redundant write");
        Check(await client.ChangeSettingAsync("alice", ChatSetting.Mute, true, ct) && flag == 0xe01, "mute retains pin");
        var saved = Mailbox.RestoreHistory("me", client.Mail.SaveHistory()).FindContact("alice");
        Check(saved.Pinned == true && saved.Muted == true && saved.City == "南京" && saved.Country == "CN" &&
            saved.Gender == 1 && saved.Signature == "签名" && saved.Alias == "alias", "profile in archive");
        Reject<InvalidDataException>(() => saved.Changes(ChatSetting.Pin, false));
        var fold = new Contact(new Proto(SettingsRecord("alice", 0xe01, 5).Build()), true).Changes(ChatSetting.Fold, true);
        var change = new Proto(new Proto(fold.Single()).Child(1).Child(2).Unbuffer(2));
        Check(change.UInt(83) == 133 && change.UInt(8) == 0x601, "fold clears direct pin");
        var room = new Contact(new Proto(SettingsRecord("r@chatroom", 0x802).Build()), true);
        var groupFold = room.Changes(ChatSetting.Fold, true);
        Check(groupFold.Count == 2 && new Proto(groupFold.First()).Child(1).Child(2).UInt(1) == 74 &&
            new Proto(groupFold.Last()).Child(1).Child(2).UInt(1) == 2, "fold pinned group");
        var mute = new Proto(room.Changes(ChatSetting.Mute, true).Single()).Child(1).Child(2);
        Check(mute.UInt(1) == 20 && new Proto(mute.Unbuffer(2)).UInt(2) == 0, "mute group notifications");
        var partial = new Contact(new Proto(new Writer().Child(1, Sk("alice")).UInt(7, 1).UInt(8, 1).Build()), true);
        Reject<InvalidDataException>(() => partial.Changes(ChatSetting.Pin, true));
        var guarded = SettingsRecord("alice", 1).Child(89, new Writer().Child(2, new Writer().Child(4, new Writer().UInt(1, 8))));
        Reject<InvalidDataException>(() => new Contact(new Proto(guarded.Build()), true).Changes(ChatSetting.Pin, true));
        Reject<InvalidDataException>(() => new Contact("me", Ok().Child(2, new Writer().Child(2, Sk("them"))).Build()));
    }

    private static async Task ReplyChecks()
    {
        var fake = new Fake();
        var client = new AccountClient(fake);
        var box = client.Mail;
        uint t = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        box.Apply(Page(1, Cmd(2, new Writer().Child(1, Sk("alice")).Child(2, Sk("公开昵称")).Child(10, Sk("私人备注"))),
            Msg(DemoRoom, "me", "alice:\n<正文> & 李", ulong.MaxValue, t - 5),
            Msg("me", "alice", "old", 12, t - 180), Msg("alice", "me", "not mine", 13, t - 1)), box.Cursor);
        var original = box.History(DemoRoom).First();
        var ct = CancellationToken.None;
        int calls = 0;
        fake.Respond = (op, path, data) =>
        {
            calls++;
            var p = new Proto(data);
            if (op == 222)
            {
                var app = p.Child(2);
                Check(app.Text(1) == "me" && app.Text(4) == DemoRoom && app.UInt(5) == 57, "reply carrier");
                var xml = ChatMessage.Xml("<msg>" + app.Text(6) + "</msg>", 65536, 128);
                var reference = xml.Element("appmsg").Element("refermsg");
                Check(reference.Element("fromusr").Value == DemoRoom && reference.Element("chatusr").Value == "alice" &&
                    reference.Element("displayname").Value == "公开昵称" && !app.Text(6).Contains("私人备注"), "public nickname only");
                Check(reference.Element("content").Value == "<正文> & 李" &&
                    reference.Element("svrid").Value == ulong.MaxValue.ToString(), "escaped quote preserves id");
                return Ok().Text(6, app.Text(8), 128).UInt(5, 1).UInt(7, t).UInt(9, 91).Build();
            }
            Check(op == 594 && path.EndsWith("/revokemsg") && p.Text(2) == DemoRoom + "_" + t + "_555" &&
                p.UInt(3) == 555 && p.UInt(4) == t && p.Text(6) == "me" && p.Text(7) == DemoRoom &&
                p.UInt(9) == 91, "recall source binding");
            return Ok().Build();
        };
        var reply = await client.QuoteAsync(original, OutgoingMessage.Text(DemoRoom, "回复内容", t, 555), ct);
        Check(reply.Card.QuotedId == ulong.MaxValue && reply.Subtype == 57 && reply.Card.Title == "回复内容", "project reply");
        Check(!client.CanRecall(original) && !client.CanRecall(box.History("alice").First()) &&
            !client.CanRecall(box.History("alice").Last()) && client.CanRecall(reply), "own recent only");
        Reject<InvalidDataException>(() => client.QuoteAsync(original, OutgoingMessage.Text("alice", "no", t, 1), ct)
            .GetAwaiter().GetResult());
        await client.RecallAsync(reply, ct);
        Check(box.History(DemoRoom)[0].Recalled && !box.Available(reply) && calls == 2, "recall effect");
        Reject<InvalidDataException>(() => client.RecallAsync(reply, ct).GetAwaiter().GetResult());
        Check(calls == 2, "no duplicate recall");
    }

    internal static void PopulateCards(AccountClient account, byte[] audio, byte[] image)
    {
        uint t = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var box = account.Mail;
        box.Apply(Page(30,
            Msg("alice", "me", "<msg><appmsg><title>周末路线</title><type>5</type><des>骑行路线和集合地点</des>" +
                "<url>https://example.com/route</url></appmsg></msg>", 3000, t-30, 49),
            Msg("alice", "me", "<msg><appmsg><title>周末路线.pdf</title><type>6</type>" +
                "<appattach><totallen>154872</totallen><fileext>pdf</fileext></appattach></appmsg></msg>", 3001, t-26, 49),
            Msg("alice", "me", "<msg><location x='31.1' y='121.2' poiname='河滨公园' label='南门'/></msg>", 3002, t-20, 48)),
            box.Cursor);
        box.RecordMedia(new ChatMessage("me", "alice", 3003, t-12, 34,
            "<msg><voicemsg voicelength='1000' length='" + audio.Length + "'/></msg>", audio));
        box.RecordMedia(new ChatMessage("me", "alice", 3004, t-3, 3, "<msg><img/></msg>", image));
    }

    internal static byte[] FoldPage() => Page(31, Cmd(2, new Writer().Child(1, Sk("sun"))
        .UInt(7, uint.MaxValue).UInt(8, 0x201).UInt(82, ulong.MaxValue).UInt(83, 128)));

    private sealed class LoopCdn : ICdnTransport
    {
        internal byte[] Data, Small, Mid;
        internal bool WrongOffset, Fail;
        internal int Posts;

        public Task<byte[]> Post(string ip, string path, int sequence, byte[] body, CancellationToken token)
        {
            var f = CdnFields.Unpack(body);
            Posts++;
            if (Fail) throw new IOException("synthetic disconnect");
            int from = (int)f.Number("rangestart"), end = (int)f.Number("rangeend");
            var reply = new CdnFields();
            reply.Set("seq", sequence);
            reply.Set("retcode", 0);
            reply.Set("rangestart", WrongOffset ? from + 1 : from);
            Check(ip == "8.8.8.8" && f.Number("seq") == sequence && !f.ContainsKey("aeskey") &&
                f.Number("weixinnum") == 71, "ticket binding");
            if (path == "/uploadv3")
            {
                if (from == 0)
                {
                    Data = new byte[(int)f.Number("totalsize")];
                    f.TryGetValue("thumbdata", out Small);
                    f.TryGetValue("midimgdata", out Mid);
                }
                var block = f["filedata"];
                Check(block.Length == end + 1 - from && CdnChannel.Digest(block) == Proto.Utf8.GetString(f["blockmd5"]),
                    "integrity of uploaded range");
                Buffer.BlockCopy(block, 0, Data, from, block.Length);
                if (end == Data.Length - 1) reply.Set("fileid", "fakecdn");
            }
            else
            {
                Check(path == "/download" && Proto.Utf8.GetString(f["fileid"]) == "fakecdn", "object identity");
                long kind = f.Number("filetype");
                byte[] payload = kind == 3 ? Small : kind == 2 && Mid != null ? Mid : Data;
                end = Math.Min(end, payload.Length - 1);
                reply.Set("totalsize", payload.Length);
                var chunk = new byte[end - from + 1];
                Buffer.BlockCopy(payload, from, chunk, 0, chunk.Length);
                reply.Set("filedata", chunk);
            }
            reply.Set("rangeend", end);
            return Task.FromResult(reply.Pack());
        }
    }

    private static async Task Transfers()
    {
        var fake = new Fake { Device = new Writer().UInt(2, 71).UInt(4, 42).Text(5, "test", 80).Build() };
        var client = new AccountClient(fake);
        var cdn = new LoopCdn();
        var ct = CancellationToken.None;
        var source = Enumerable.Range(0, 131111).Select(i => (byte)(i * 71 + 9)).ToArray();
        var audio = source.Take(65544).ToArray();
        Buffer.BlockCopy(Proto.Utf8.GetBytes("\u0002#!SILK_V3"), 0, audio, 0, 10);
        var mediaId = 200UL;
        var dns = Ok().Child(2, new Writer().UInt(1, 10).UInt(2, 71).Child(6, Sk("8.8.8.8")).Buffer(8, Hex("abcdef"))).Build();
        var bytes = new MemoryStream();
        string voiceId = null;
        bool badReceipt = false;
        fake.Respond = (op, path, raw) =>
        {
            var p = new Proto(raw);
            if (op == 379) return dns;
            if (op == 222)
            {
                var m = p.Child(2);
                Check(m.UInt(5) == 6 && m.Text(4) == "peer" && m.Text(6).Contains("a&amp;b"), "file XML and destination");
                return Ok().UInt(5, 1).UInt(7, 0).UInt(9, ++mediaId).Text(6, badReceipt ? "wrong" : m.Text(8), 256).Build();
            }
            if (op == 110)
            {
                Check(p.SkString(4) == "peer" && p.UInt(11) == 1 && p.UInt(19) == (uint)source.Length, "HD image request");
                return Ok().UInt(2, 0).Child(3, Sk(p.SkString(2))).Child(4, Sk("me")).Child(5, Sk("peer"))
                    .UInt(6, 0).UInt(7, 0).UInt(8, 0).UInt(9, 0).UInt(10, ++mediaId).Build();
            }
            if (op == 127)
            {
                var b = p.Unbuffer(8);
                Check(p.UInt(3) == (ulong)bytes.Length && b.Length <= 32768 && (voiceId == null || voiceId == p.Text(5)) &&
                    (bytes.Length == 0 ? p.Unbuffer(18).Length > 0 : p.UInt(6) == 52), "voice continuity");
                voiceId = p.Text(5);
                bytes.Write(b, 0, b.Length);
                return new Writer().Child(10, new Writer().UInt(1, 0)).Text(6, voiceId, 128).UInt(3, 0)
                    .UInt(4, 0).UInt(5, 0).UInt(7, 52).UInt(8, 0).UInt(9, p.UInt(9)).UInt(12, 301).Build();
            }
            if (op == 128)
            {
                int pos = (int)p.UInt(2);
                var part = audio.Skip(pos).Take((int)p.UInt(3)).ToArray();
                return new Writer().Child(9, new Writer().UInt(1, 0)).UInt(2, (uint)pos)
                    .Buffer(7, part).UInt(11, badReceipt ? 99u : p.UInt(6)).Build();
            }
            if (op == 221)
            {
                var pos = p.UInt(7);
                return Ok().UInt(5, 4).UInt(6, pos).UInt(7, 2).Buffer(8, pos == 0 ? Hex("abcd") : Hex("9876")).Build();
            }
            throw new Exception("unexpected operation");
        };
        Check(!CdnTicket.PublicAddress("127.0.0.1") && !CdnTicket.PublicAddress("192.168.1.1") &&
            !CdnTicket.PublicAddress("012.5.8.9") && !CdnTicket.PublicAddress("169.254.1.1") &&
            !CdnTicket.PublicAddress("203.0.113.9") && !CdnTicket.PublicAddress("a.b.c.d"), "reject non-public CDN");
        Reject<InvalidDataException>(() => new CdnTicket(dns, new Writer().UInt(2, 72).UInt(4, 42).Text(5, "test", 80).Build()));
        Reject<InvalidDataException>(() => CdnFields.Unpack(Hex("000000016100000000000000016100000000")));
        Reject<InvalidDataException>(() => CdnFields.Unpack(Hex("ffffffff")));
        var file = await client.SendFileAsync("peer", "a&b.zip", source, cdn, ct, null);
        Check(file.Card.Title == "a&b.zip" && file.Card.Size == source.Length && file.Card.Primary.Valid &&
            client.Mail.History("peer").Single() == file, "accepted file projection");
        var downloaded = await client.FetchAsync(file, file.Card.Primary, cdn, ct, null);
        Check(downloaded.SequenceEqual(source), "three range upload and download");
        cdn.Data[6] ^= 1;
        Reject<InvalidDataException>(() => client.FetchAsync(file, file.Card.Primary, cdn, ct, null).GetAwaiter().GetResult());
        cdn.WrongOffset = true;
        Reject<InvalidDataException>(() => client.FetchAsync(file, file.Card.Primary, cdn, ct, null).GetAwaiter().GetResult());
        cdn.WrongOffset = false;
        cdn.Fail = true;
        int before = cdn.Posts;
        Reject<IOException>(() => client.SendFileAsync("peer", "x.txt", source, cdn, ct, null).GetAwaiter().GetResult());
        Check(cdn.Posts == before + 1, "ambiguous upload not retried");
        cdn.Fail = false;
        badReceipt = true;
        Reject<InvalidDataException>(() => client.SendFileAsync("peer", "a&b.zip", source, cdn, ct, null).GetAwaiter().GetResult());
        Check(client.Mail.History("peer").Count == 1, "unconfirmed file not published to the thread");
        badReceipt = false;
        var photo = new PhotoUpload { Original = source, Standard = source.Take(1312).ToArray(), Thumbnail = Hex("01234567"),
            Width = 320, Height = 160, ThumbWidth = 160, ThumbHeight = 80 };
        var image = await client.SendPictureAsync("peer", photo, cdn, ct, null);
        Check((await client.FetchAsync(image, image.Card.Original, cdn, ct, null)).SequenceEqual(source), "original photo");
        Check((await client.FetchAsync(image, image.Card.Primary, cdn, ct, null)).SequenceEqual(photo.Standard), "standard photo");
        Check((await client.FetchAsync(image, image.Card.Thumbnail, cdn, ct, null)).SequenceEqual(photo.Thumbnail), "thumbnail");
        var voice = await client.SendVoiceAsync("peer", audio, 24500, ct);
        Check(voice.Card.DurationMs == 24500 && voice.ServerId == 301 && bytes.ToArray().SequenceEqual(audio), "sent voice");
        var box = client.Mail;
        box.Apply(Page(1, Msg("bob", "me", voice.Body, 18, 90, 34),
            Msg("bob", "me", "<appmsg><type>40</type></appmsg>", 19, 91, 49)), box.Cursor);
        var incoming = box.History("bob")[1];
        Check((await client.DownloadVoiceAsync(incoming, ct)).SequenceEqual(audio), "voice download ranges");
        badReceipt = true;
        Reject<InvalidDataException>(() => client.DownloadVoiceAsync(incoming, ct).GetAwaiter().GetResult());
        Check((await client.DownloadAttachmentAsync(box.History("bob")[0], ct)).SequenceEqual(Hex("abcd9876")), "oversize attachment chunks");
        Check(MessageCard.WebLink("javascript:xxx") == null && MessageCard.WebLink("http://localhost/") == null &&
            MessageCard.WebLink("https://abc@example.test/") == null && MessageCard.WebLink("https://example.test/") != null,
            "external URL allowlist");
    }
}
