using System;
using System.Collections.Generic;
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

    private static Writer PublicCardRecord(string nickname, uint flags, string url = "https://sample.qpic.cn/avatar")
    {
        return new Writer().Child(1,Sk("sun")).Child(2,Sk(nickname)).UInt(7,uint.MaxValue).UInt(8,flags)
            .Child(10,Sk("私有备注")).Text(21,"私有签名",80).Text(19,"私有地区",80).Text(30,"sunflower",40)
            .Text(40,url,256).Text(125,"私有其他信息",80);
    }

    private static async Task ContactCardChecks()
    {
        var fake = new Fake();
        var account = new AccountClient(fake);
        var ct = CancellationToken.None;
        int sends = 0;
        string name = "林林 & \"星星\" <一>";
        string current = name;
        uint flags = 1;
        fake.Respond = (op,path,raw) =>
        {
            var p = new Proto(raw);
            if(op == 182)
            {
                Check(p.Child(3).Text(1) == "sun", "lookup selected contact only");
                return Ok().UInt(2,1).Child(3,PublicCardRecord(current,flags)).Build();
            }
            var item = p.Child(2);
            var xml = item.Text(2);
            var msg = System.Xml.Linq.XElement.Parse(xml);
            Check(op == 522 && item.UInt(3) == 42 && item.SkString(1) == "filehelper" &&
                msg.Name == "msg" && (string)msg.Attribute("username") == "sun" && !msg.HasElements &&
                (string)msg.Attribute("nickname") == name && (string)msg.Attribute("alias") == "sunflower" &&
                (string)msg.Attribute("scene") == "17" && (string)msg.Attribute("antispamticket") == "" &&
                !xml.Contains("私有"), "escaped public fields only");
            return Ok().UInt(2,1).Child(3,new Writer().UInt(1,0).Child(2,Sk(++sends == 1 ? "filehelper" : "other"))
                .UInt(3,0).UInt(4,item.UInt(5)).UInt(5,0).UInt(6,0).UInt(7,0).UInt(8,(uint)(4310+sends))).Build();
        };
        var preview = await account.PrepareCardAsync("filehelper","sun",ct);
        Check(preview.Nickname == name && sends == 0, "preview before sending");
        foreach (var id in new[]{"me","r@chatroom","u@stranger","filehelper","gh_guest"})
            Reject<InvalidDataException>(() => account.PrepareCardAsync("alice",id,ct).GetAwaiter().GetResult());
        foreach (var dest in new[]{"gh_service","u@openim","u@stranger","weixin","me"})
            Check(!account.CanShareCard(dest), "unsupported card destination");
        Reject<InvalidDataException>(() => account.SendCardAsync(preview,"alice",ct).GetAwaiter().GetResult());
        current = "新昵称";
        Reject<InvalidDataException>(() => account.SendCardAsync(preview,"filehelper",ct).GetAwaiter().GetResult());
        current = name;
        foreach (var f in new uint[]{0,9})
        {
            flags = f;
            Reject<InvalidDataException>(() => account.SendCardAsync(preview,"filehelper",ct).GetAwaiter().GetResult());
        }
        flags = 1;
        Check(sends == 0 && account.CanShareCard("r@chatroom"), "no card for a stale or blocked selection");
        await account.SendCardAsync(preview,"filehelper",ct);
        var sent = account.Mail.History("filehelper").Single();
        Check(sent.Type == 42 && sent.Card.ContactId == "sun" && sent.Card.Title == name &&
            sent.Card.ContactAvatar == preview.Avatar && sent.Outgoing, "card round trip");
        Reject<InvalidDataException>(() => account.SendCardAsync(preview,"filehelper",ct).GetAwaiter().GetResult());
        Check(sends == 2 && account.Mail.MessageCount == 1, "unmatched card receipt never retried");
        foreach (var url in new[]{"https://sample.qpic.cn/head?ticket=private", "http://test.qlogo.cn.example/",
            "http://user@sample.qpic.cn/", "file:///avatar", "https://127.0.0.1/p"})
        {
            var p = new Contact(new Proto(PublicCardRecord(name,1,url).Build()),true);
            Check(new ContactCard("me","alice",p).Avatar == "", "omit private or unrelated avatar address");
        }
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

    private static async Task FriendChecks()
    {
        var ct = CancellationToken.None;
        var fake = new Fake();
        var user = SettingsRecord("alice", 0xa01, 2).Build();
        int writes = 0;
        bool wrong = false, skipUpdate = false;
        fake.Respond = (op, path, raw) =>
        {
            var p = new Proto(raw);
            if (op == 182)
                return Ok().UInt(2, 1).Bytes(3, user).UInt(4, 0).Build();
            writes++;
            if (op == 3990)
            {
                var item = p.Child(3);
                var flag = item.UInt32(2);
                Check(path.EndsWith("/batchmodcontacttype") && p.UInt(2) == 1 && item.Text(1) == "alice" &&
                    (flag == 0x100 || flag == 0x10000 || flag == 0x800000), "one explicit privacy setting");
                var old = new Proto(user).UInt32(8);
                if (!wrong) user = new Proto(user).ChangeNumbers(new System.Collections.Generic.Dictionary<int,ulong>
                    { [8] = item.UInt(3) == 1 ? old | flag : old & ~flag });
                var echo = wrong ? new Writer().Text(1, "bob", 10).UInt(2, flag).UInt(3, 1).Build() : p.Bytes(3);
                return Ok().UInt(2, 1).Child(3, new Writer().UInt(1, 0).Bytes(2, echo)).Build();
            }
            var inner = p.Child(1).Child(2);
            Check(op == 681 && inner.UInt(1) == 2, "friend edit operation");
            var update = inner.Unbuffer(2);
            var data = new Proto(update);
            Check(data.Text(125) == "preserved" && data.SkString(1) == "alice" && data.UInt(83) == 2 &&
                data.Bytes(14).SequenceEqual(new byte[]{1,2}), "friend edit retains unrelated data");
            if (!skipUpdate) user = update;
            return new Writer().UInt(1, 0).Child(2, new Writer().UInt(1, 1).UInt(2, 0)).Build();
        };
        var a = new AccountClient(fake);
        Check(await a.ChangeFriendAsync("alice", FriendOption.Star, true, ct) &&
            new Proto(user).UInt(8) == 0xa41, "star and preserve flags");
        Check(await a.ChangeFriendAsync("alice", FriendOption.Block, true, ct) &&
            new Proto(user).UInt(8) == 0xa49 && a.Mail.FindContact("alice").Blocked == true, "block readback");
        Check(await a.ChangeFriendAsync("alice", FriendOption.Block, true, ct) && writes == 2, "block noop");
        var saved = Mailbox.RestoreHistory("me", a.Mail.SaveHistory()).FindContact("alice");
        Check(saved.Blocked == true && saved.Starred == true && saved.OrdinaryFriend, "remember friend state");
        Reject<InvalidDataException>(()=>saved.FriendChange(FriendOption.Block, false));
        Check(await a.ChangeFriendAsync("alice", FriendOption.Block, false, ct) &&
            new Proto(user).UInt(8) == 0xa41, "unblock readback");
        Check(await a.ChangeRemarkAsync("alice", "备注", "小方", ct) && new Proto(user).SkString(11) == "" &&
            new Proto(user).SkString(12) == "" && a.Mail.PeerName("alice") == "小方", "set remark");
        Reject<InvalidDataException>(()=>a.ChangeRemarkAsync("alice", "备注", "过期", ct).GetAwaiter().GetResult());
        Reject<InvalidDataException>(()=>a.ChangeRemarkAsync("alice", "小方", "a\nb", ct).GetAwaiter().GetResult());
        Reject<InvalidDataException>(()=>a.ChangeRemarkAsync("alice", "小方", new string('张',90), ct).GetAwaiter().GetResult());
        Reject<InvalidDataException>(()=>a.ChangeFriendAsync("r@chatroom", FriendOption.Block, true, ct).GetAwaiter().GetResult());
        Check(writes == 4 && await a.ChangeRemarkAsync("alice", "小方", "", ct) &&
            a.Mail.PeerName("alice") == "测试用户", "clear remark");
        foreach (var option in new[] {FriendOption.HideMyPosts, FriendOption.HideTheirPosts, FriendOption.ChatsOnly})
        {
            Check(await a.ChangeFriendAsync("alice", option, true, ct), "set individual privacy bit");
            Check(await a.ChangeFriendAsync("alice", option, false, ct), "clear individual privacy bit");
        }
        wrong = true;
        Reject<InvalidDataException>(() => a.ChangeFriendAsync("alice", FriendOption.HideMyPosts, true, ct).GetAwaiter().GetResult());
        skipUpdate = true;
        Check(!await a.ChangeFriendAsync("alice", FriendOption.Star, false, ct) && writes == 13, "no false success, no retry");
        var guarded = SettingsRecord("alice",1).Child(89, new Writer().Child(2, new Writer().Child(4,new Writer().UInt(1,10))));
        var named = new Contact(new Proto(guarded.Build()), true).Rename("备注", "x");
        var decoded = new Proto(new Proto(named).Child(1).Child(2).Unbuffer(2));
        Check(decoded.SkString(10) == "x" && decoded.Bytes(89).SequenceEqual(new Proto(guarded.Build()).Bytes(89)),
            "remark version metadata preserved");
        var full = new Contact(new Proto(SettingsRecord("alice", 0xa01, 128).Build()), true);
        var starOnly = new Contact(new Proto(new Writer().Child(1,Sk("alice")).UInt(7,64).UInt(8,64)
            .UInt(82,2).UInt(83,2).Build()));
        var merged = new Contact(starOnly,full);
        Check(merged.Starred == true && merged.Saved == false && merged.Pinned == false && merged.Folded == false,
            "mask with a new value replaces previous flags");
        var mutedOnly = new Contact(new Proto(new Writer().Child(1,Sk("alice")).UInt(7,512).UInt(8,0).Build()));
        var changed = new Contact(mutedOnly,merged);
        Check(changed.Pinned == false && !changed.OrdinaryFriend && changed.Starred == false, "no stale saved friend");
        var renameOnly = new Contact(new Proto(new Writer().Child(1,Sk("alice")).Child(10,Sk("新备注")).Build()));
        var renamed = new Contact(renameOnly, full);
        Check(renamed.Muted == true && renamed.Pinned == true && renamed.OrdinaryFriend && renamed.Remark == "新备注",
            "name update without a flag record");
        var reset = new Contact(new Proto(new Writer().Child(1, Sk("alice")).UInt(7, 0).UInt(8, uint.MaxValue).Build()));
        var cleared = new Contact(reset, full);
        Check(cleared.Saved == false && cleared.Pinned == false && cleared.Muted == null &&
            !cleared.OrdinaryFriend, "zero mask explicitly clears old flags");
        var storedReset = new Contact(cleared.Archive());
        Check(storedReset.HasFlags && storedReset.FlagMask == 0 && storedReset.Blocked == false &&
            new Contact(renameOnly.Archive()).Saved == null, "zero and absent flags remain distinct on disk");
        var unknownGender = new Contact(new Proto(new Writer().Child(1,Sk("alice")).UInt(5,ulong.MaxValue).Build()));
        Check(unknownGender.Gender == null, "unknown signed gender does not lose profile");
        var protectedFlags = SettingsRecord("alice",1).Child(89, new Writer().Child(2,
            new Writer().Child(4, new Writer().UInt(1,8))));
        Reject<InvalidDataException>(()=>new Contact(new Proto(protectedFlags.Build()),true).Rename("备注","x"));
    }

    private static async Task ReplyChecks()
    {
        const string nested = "<recordinfo><datalist><dataitem datatype='1'><displayname>小林</displayname>" +
            "<datadesc>二楼等</datadesc></dataitem></datalist></recordinfo>";
        var record = "<recorditem><recordinfo><datalist><dataitem datatype='2'><datadesc>private-url</datadesc>" +
            "<cdndatakey>private-key</cdndatakey></dataitem><dataitem datatype='17'><datatitle>见面</datatitle>" +
            "<recordxml><![CDATA[" + nested + "]]></recordxml></dataitem>" +
            "<dataitem datatype='17'><recordxml>invalid</recordxml></dataitem></datalist></recordinfo></recorditem>";
        foreach (string inner in new[] { "", "<realinnertype>19</realinnertype>", "<realinnertype>6</realinnertype>" })
        {
            var text = new ChatMessage("me", "alice", 90, 500, 49, "<appmsg><type>40</type>" + inner + record + "</appmsg>");
            if (inner.Contains(">6<")) Check(text.Card.Transcript == null, "conflicting large app payload");
            else Check(text.Card.Kind == "聊天记录" && text.Card.Transcript.Contains("小林：二楼等") &&
                text.Card.Transcript.Contains("无法展开") && !text.Card.Transcript.Contains("private-") &&
                text.Matches("二楼等"), "inline long record with bounded nesting");
        }
        var quote = "<appmsg><type>57</type><refermsg><type>3</type><displayname>小林</displayname>" +
            "<content>https://sample.qpic.cn/private-url</content></refermsg></appmsg>";
        Check(new ChatMessage("me","alice",91,500,49,quote).Description == "小林：[图片]", "quoted media stays private");
        var fileQuote = quote.Replace("<type>3", "<type>49").Replace("https://sample.qpic.cn/private-url",
            "<![CDATA[<appmsg><title>会议纪要.pdf</title><type>6</type><appattach><aeskey>private-key</aeskey></appattach></appmsg>]]>");
        Check(new ChatMessage("me","alice",92,500,49,fileQuote).Description == "小林：[文件] 会议纪要.pdf", "quoted attachment title only");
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

    private static async Task ContactRecoveryChecks()
    {
        var archive = new Writer().UInt(1, 1).Text(2, "me", 256).Bytes(3, Cursor(1,42));
        foreach (var id in new[] { "old", "updated", "removed", "deleted" })
            archive.Child(6, new Writer().Text(1, id, 256).Text(2, "现有昵称", 256).UInt(13, 1).UInt(14, 0));
        var mailbox = Mailbox.RestoreHistory("me", archive.Build());
        Check(mailbox.NeedsContactFlags && Mailbox.RestoreHistory("me", mailbox.SaveHistory()).NeedsContactFlags,
            "incomplete upgrade survives restart");
        var fake = new Fake();
        var a = new AccountClient(fake, mailbox);
        int pass = 0;
        fake.Respond = (op, path, data) =>
        {
            var p = new Proto(data);
            Check(op == 138 && p.UInt(4) == 7, "flag recovery login scene");
            if (pass++ == 0)
            {
                Check(p.Unbuffer(3).SequenceEqual(new byte[]{0}), "separate recovery key");
                return Page(1, Cmd(2, SettingsRecord("old", 0x249)), Cmd(2, SettingsRecord("deleted",1)),
                    Cmd(2, SettingsRecord("updated", 0x49)), Cmd(2, SettingsRecord("removed", 1)),
                    Cmd(2, SettingsRecord("stranger", 1)), Msg("old", "me", "unrelated", 1, 42));
            }
            Check(p.Unbuffer(3).SequenceEqual(Cursor(1, 1)), "recovery continuation");
            mailbox.Apply(Page(43, Cmd(2, SettingsRecord("updated", 1)),
                Cmd(4, new Writer().Child(1, Sk("removed")))), mailbox.Cursor);
            return Page(1, Cmd(4, new Writer().Child(1, Sk("deleted"))));
        };
        Check(await a.RecoverContactFlagsAsync(CancellationToken.None) == 1 && pass == 2 &&
            mailbox.Cursor.SequenceEqual(Cursor(1, 43)) && mailbox.MessageCount == 0 && mailbox.ContactCount == 3,
            "only missing flags restored");
        var old = mailbox.FindContact("old");
        Check(old.OrdinaryFriend && old.Blocked == true && old.Starred == true && old.Nickname == "现有昵称" &&
            old.Pinned == true && old.Muted == false && old.Remark == null, "flags do not replace newer fields");
        Check(mailbox.FindContact("updated").Blocked == false && mailbox.FindContact("deleted").Saved == null &&
            mailbox.FindContact("removed") == null, "newer updates and deletions win");
        var restored = Mailbox.RestoreHistory("me", mailbox.SaveHistory());
        Check(!restored.NeedsContactFlags && restored.FindContact("old").Starred == true, "upgrade complete on disk");
        fake.Respond = (op, path, data) => Ok().UInt(2, 2)
            .Child(3, SettingsRecord("old", 1)).Child(3, SettingsRecord("updated", 65)).UInt(4,1).UInt(4,0).Build();
        var result = await a.ContactsAsync(new[] { "old", "updated" });
        Check(result.Results[0] != 0 && mailbox.FindContact("old").Blocked == true &&
            mailbox.FindContact("updated").Starred == true, "only accepted profiles enter address book");
    }

    private static async Task MetadataChecks()
    {
        await ContactRecoveryChecks();
        var box = new Mailbox("me");
        box.Apply(Page(1, Msg("alice", "me", "hello", 1, 500)), box.Cursor);
        var fake = new Fake();
        var ct = CancellationToken.None;
        byte[] position = new Writer().Child(1, new Writer().UInt(1, 9).UInt(2, ulong.MaxValue)).Build();
        int calls = 0;
        fake.Respond = (op, path, payload) =>
        {
            var req = new Proto(payload);
            bool next = calls++ == 1;
            Check(op == 8674 && path.EndsWith("/contactsync") && req.UInt(2) == (next ? 4u : 7u) &&
                req.UInt(3) == 0 && req.Bytes(5).SequenceEqual(Cursor(1, 1)), "contactsync context");
            Check(req.Bytes(4).SequenceEqual(next ? position : Proto.Empty), "independent contact cursor");
            var record = SettingsRecord(next ? "a@chatroom" : "bob", next ? 0x10000002u : 0x801u);
            return Ok().UInt(2, next ? 0u : 1u).Bytes(3, position)
                .Child(4, new Writer().UInt(1, 2).Child(2, record)).Build();
        };
        var account = new AccountClient(fake, box);
        Check((await account.SyncContactsAsync(false, ct)).More, "continue contact page");
        Check(!(await account.SyncContactsAsync(true, ct)).More, "last contact page");
        Check(box.FindContact("bob").Pinned == true && box.FindContact("a@chatroom").Folded == true &&
            box.EmptyPinnedOrFolded().Count == 2, "discover pinned threads without messages");
        var restored = Mailbox.RestoreHistory("me", box.SaveHistory());
        Check(restored.ContactCursor.SequenceEqual(position) && restored.ContactCount == 2 &&
            restored.Cursor.SequenceEqual(Cursor(1, 1)), "contact position recovery");
        var legacy = new Proto(box.SaveHistory()).ChangeNumbers(new Dictionary<int,ulong> { [10] = 1 });
        var migrated = Mailbox.RestoreHistory("me", legacy);
        Check(migrated.ContactCursor.Length == 0 && migrated.ContactCount == 2 && migrated.MessageCount == 1 &&
            migrated.Cursor.SequenceEqual(box.Cursor), "upgrade refreshes only contact cursor");
        fake.Respond = (op, path, payload) =>
        {
            Check(new Proto(payload).Bytes(4).Length == 0, "manual contact refresh starts from empty");
            return Ok().UInt(2, 1).Bytes(3, Proto.Empty).Build();
        };
        Reject<InvalidDataException>(() => account.SyncContactsAsync(false, ct, true).GetAwaiter().GetResult());
        Check(box.ContactCursor.SequenceEqual(position), "failed restart preserved cursor");
        fake.Respond = (op, path, payload) =>
        {
            var req = new Proto(payload);
            Check(req.Bytes(4).Length == 0 && req.UInt(2) == 7, "restart asks for first page");
            return Ok().UInt(2, 1).Bytes(3, position).Child(4,
                new Writer().UInt(1, 2).Child(2, SettingsRecord("bob", 0x841))).Build();
        };
        Check((await account.SyncContactsAsync(false, ct, true)).More && box.FindContact("bob").Starred == true &&
            box.Cursor.SequenceEqual(restored.Cursor), "full refresh can safely reach old position");
        Reject<InvalidDataException>(() => SyncPage.CheckContactCursor(position.Concat(position).ToArray()));
        Reject<InvalidDataException>(() => box.ApplyPage(Ok().UInt(2, 1).Bytes(3, position).Build(),
            position, false, true, false, true));
        Reject<InvalidDataException>(() => box.ApplyPage(Ok().UInt(2, 0).Bytes(3, Proto.Empty)
            .Child(4, new Writer().UInt(1, 5).Bytes(2, Proto.Empty)).Build(), position, false, true, false, true));
        Check(box.ContactCursor.SequenceEqual(position) && box.MessageCount == 1, "contact rollback");
        const string system = "<sysmsg type='sysmsgtemplate'><sysmsgtemplate><content_template type='tmpl_type_profile'>" +
            "<template>$name$修改群名为“$label$”</template><link_list><link type='link_profile' name='name'>" +
            "<memberlist><member><username>wxid_somebody</username><nickname>小方</nickname></member></memberlist></link>" +
            "<link type='link_plain' name='label'><plain>骑行群</plain></link></link_list></content_template></sysmsgtemplate></sysmsg>";
        const string pin = "<sysmsg type='mmchatroomtopmsg'><mmchatroomtopmsg><op>1</op><username>me</username>" +
            "</mmchatroomtopmsg></sysmsg>";
        const string pat = "<sysmsg type='pat'><pat><fromusername>bob</fromusername><pattedusername>me</pattedusername>" +
            "<template>$" + "{bob}拍了拍$" + "{me}</template></pat></sysmsg>";
        string auxiliary = "<sysmsg type='dynacfg'>" + string.Concat(Enumerable.Repeat("<param/>", 500)) + "</sysmsg>";
        var result = box.Apply(Page(2,
            Msg("a@chatroom", "me", "a@chatroom:\n" + system, 21, 501, 10002),
            Msg("a@chatroom", "me", pin, 22, 502, 10002), Msg("bob", "me", pat, 23, 503, 10002),
            Msg("bob", "me", auxiliary, 24, 504, 10002), Msg("bob", "me", "<broken", 25, 505, 49)),
            box.Cursor, deferInvalid: true);
        Check(result.Notices == 3 && result.OtherControls == 1 && result.Invalid == 1 && result.Issues == "m49-xml×1",
            "notice classification and bounded error metadata");
        Check(box.History("a@chatroom").First().Preview == "你置顶了一条群消息" &&
            box.History("a@chatroom").Last().Preview == "小方修改群名为“骑行群”", "notice placeholders");
        Check(box.History("bob").First().Preview == "备注拍了拍你" && box.Conversations().First(c => c.Peer == "bob").Unread == 0,
            "pat uses local display names");
        Check(Mailbox.RestoreHistory("me", box.SaveHistory()).Search("修改群名").Count == 1 &&
            box.EmptyPinnedOrFolded().Count == 0, "stored notices do not duplicate empty threads");
    }

    private sealed class LoopCdn : ICdnTransport
    {
        internal byte[] Data, Small, Mid;
        internal string Storage;
        internal bool WrongOffset, Fail, MixedFormats;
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
                Check(path == (Storage == null ? "/download" : "/downloadstorage") &&
                    Proto.Utf8.GetString(f["fileid"]) == "fakecdn", "object identity");
                if (Storage != null) Check(Proto.Utf8.GetString(f["filekey"]) == Storage && f.Number("apptype") == 10 &&
                    f.Number("nocheckaeskey") == 1 && f.Number("filetype") == 5, "storage identity");
                long kind = f.Number("filetype");
                byte[] payload = kind == 3 ? Small : kind == 2 && Mid != null ? Mid : Data;
                end = Math.Min(end, payload.Length - 1);
                if (MixedFormats)
                {
                    reply.Set("rsppicformat", from == 0 ? 1 : 2);
                    reply.Set("substituteftype", 1);
                }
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
        int blanks = 0, voiceCalls = 0;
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
                ++voiceCalls;
                bool empty = blanks > 0 && (pos == 32768 || blanks > 10);
                if (empty) --blanks;
                var part = empty ? Proto.Empty : audio.Skip(pos).Take((int)p.UInt(3)).ToArray();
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
        cdn.MixedFormats = true;
        Reject<InvalidDataException>(() => client.FetchAsync(image, image.Card.Original, cdn, ct, null).GetAwaiter().GetResult());
        cdn.MixedFormats = false;
        var voice = await client.SendVoiceAsync("peer", audio, 24500, ct);
        Check(voice.Card.DurationMs == 24500 && voice.ServerId == 301 && bytes.ToArray().SequenceEqual(audio), "sent voice");
        var box = client.Mail;
        box.Apply(Page(1, Msg("bob", "me", voice.Body, 18, 90, 34),
            Msg("bob", "me", "<appmsg><type>40</type></appmsg>", 19, 91, 49)), box.Cursor);
        var incoming = box.History("bob")[1];
        Check((await client.DownloadVoiceAsync(incoming, ct)).SequenceEqual(audio), "voice download ranges");
        voiceCalls = 0;
        blanks = 2;
        Check((await client.DownloadVoiceAsync(incoming, ct)).SequenceEqual(audio) && voiceCalls == 5,
            "temporary empty voice responses retried at same position");
        voiceCalls = 0;
        blanks = 3;
        Check((await client.DownloadVoiceAsync(incoming, ct)).SequenceEqual(audio.Take(32768)) && voiceCalls == 4,
            "three trailing empty chunks signal shorter transcoded stream");
        blanks = 20;
        Reject<InvalidDataException>(() => client.DownloadVoiceAsync(incoming, ct).GetAwaiter().GetResult());
        blanks = 0;
        badReceipt = true;
        Reject<InvalidDataException>(() => client.DownloadVoiceAsync(incoming, ct).GetAwaiter().GetResult());
        Check((await client.DownloadAttachmentAsync(box.History("bob")[0], ct)).SequenceEqual(Hex("abcd9876")), "oversize attachment chunks");
        Check(MessageCard.WebLink("javascript:xxx") == null && MessageCard.WebLink("http://localhost/") == null &&
            MessageCard.WebLink("https://abc@example.test/") == null && MessageCard.WebLink("https://example.test/") != null,
            "external URL allowlist");
    }
    private static async Task StickerSendChecks()
    {
        var ct = CancellationToken.None;
        var bytes = Proto.Utf8.GetBytes("GIF89a").Concat(Enumerable.Range(0, 9011).Select(n => (byte)n)).ToArray();
        string digest = CdnChannel.Digest(bytes);
        Check(AccountClient.StickerFormat(bytes) == 2 &&
            AccountClient.StickerFormat(Hex("89504e470d0a1a0a00000000")) == 1 &&
            AccountClient.StickerFormat(Hex("ffd8ff000000000000000000")) == 5, "sendemoji formats");
        Reject<InvalidDataException>(() => AccountClient.StickerFormat(new byte[48]));
        string tag = null;
        uint offset = 0;
        int calls = 0;
        var fake = new Fake();
        var a = new AccountClient(fake);
        fake.Respond = (op, path, body) =>
        {
            var p = new Proto(body);
            var item = p.Child(3);
            var part = item.Unbuffer(4);
            if (tag == null) tag = item.Text(9);
            Check(op == 175 && path.EndsWith("/sendemoji") && p.UInt(2) == 1 && item.Text(1) == digest &&
                item.UInt(2) == offset && item.UInt(3) == (uint)bytes.Length && item.UInt(5) == 2 &&
                item.Text(6) == "alice" && item.Text(9) == tag && tag.Length == 32, "single sticker identity");
            Check(part.SequenceEqual(bytes.Skip((int)offset).Take(calls == 0 ? 0 : 8192)), "exact sticker chunk");
            offset += calls++ == 0 ? 17u : (uint)part.Length;
            var ack = new Writer().UInt(1, 0).UInt(2, offset).UInt(3, (uint)bytes.Length)
                .Text(4, digest.ToUpperInvariant(), 32).UInt(5, 0);
            if (offset == bytes.Length) ack.UInt(6, ulong.MaxValue);
            return Ok().UInt(2, 1).Child(3, ack).Build();
        };
        var sent = await a.SendStickerAsync("alice", bytes, bytes, ct);
        Check(calls == 3 && sent.ServerId == ulong.MaxValue && sent.IsSticker && sent.Outgoing &&
            StickerData.IsComplete(sent.Card, sent.InlineData) && !StickerData.IsComplete(sent.Card, new byte[bytes.Length]),
            "confirmed sticker preview only after full acknowledgement");
        calls = 0;
        foreach (var failure in new[]{"id", "wrong", "repeated", "position", "total"})
        {
            fake.Respond = (op, path, body) =>
            {
                calls++;
                var result = new Writer().UInt(1, 0).UInt(2, (uint)bytes.Length + (failure == "position" ? 1u : 0u))
                    .UInt(3, failure == "total" ? 0 : (uint)bytes.Length)
                    .Text(4, failure == "wrong" ? new string('0', 32) : digest, 32).UInt(5,0);
                if (failure != "id") result.UInt(6,123);
                var reply = Ok().UInt(2,1).Child(3,result);
                if (failure == "repeated") reply.Child(3,result);
                return reply.Build();
            };
            Reject<InvalidDataException>(() => a.SendStickerAsync("alice",bytes,bytes,ct).GetAwaiter().GetResult());
        }
        fake.Respond = (op, path, body) =>
        {
            calls++;
            return Ok().UInt(2,1).Child(3,new Writer().UInt(1, 0).UInt(2, 0).UInt(3, (uint)bytes.Length)
                .Text(4, digest, 32).UInt(5,0)).Build();
        };
        Reject<InvalidDataException>(() => a.SendStickerAsync("alice",bytes,bytes,ct).GetAwaiter().GetResult());
        Reject<OperationCanceledException>(() => a.SendStickerAsync("alice",bytes,bytes,new CancellationToken(true))
            .GetAwaiter().GetResult());
        Check(calls == 7 && a.Mail.MessageCount == 1, "no retries or false acknowledgement");
    }

    // Three pixels. Two partial updates restore the previous frame and clear
    // to transparency respectively, then a transparent delta leaves red intact.
    internal static byte[] PartialGif() => Hex("47494638396103000100810000000000ff000000ff000000ff21f90405070000002c00000000030001000002030cc3140021f9040d0700" +
        "00002c010000000100010000020254010021f90409070000002c02000000010001000002025c010021f90405070000002c00000000020001000002020455003b");

    private static void GifChecks()
    {
        var bytes = PartialGif();
        var gif = new GifLayout(bytes);
        Check(gif.Width == 3 && gif.Height == 1 && gif.Plays == 1 && gif.Frames.Count == 4 &&
            gif.Frames[0].Delay == 70 && gif.Frames[1].Disposal == 3 && gif.Frames[2].Disposal == 2 &&
            gif.Frames[1].Left == 1 && gif.Frames[3].Width == 2, "GIF timing and partial frames");
        var canvas = Hex("0000ffff0000ffffff0000ff");
        gif.Clear(canvas, gif.Frames[2]);
        gif.Draw(canvas, gif.Frames[3], Hex("0000000000ff00ff"));
        Check(canvas.SequenceEqual(Hex("0000ffff00ff00ff00000000")), "GIF alpha and disposal");
        var wide = PartialGif();
        wide[6] = 11; wide[8] = 5; wide[11] = 2;
        var opaque = new GifLayout(wide);
        var screen = new byte[11 * 5 * 4];
        var inset = new GifLayout.Frame { Top = 1, Left = 2, Height = 3, Width = 7 };
        opaque.Clear(screen, inset);
        Check(GifLayout.CanvasPixels(wide) == 55 && Enumerable.Range(0,55).All(i =>
            BitConverter.ToUInt32(screen,i*4) == (i/11 > 0 && i/11 < 4 && i%11 >= 2 && i%11 < 9 ?
            0xff00ff00u : 0)), "GIF background is confined to a partial rectangle");
        inset.Transparent = true;
        opaque.Clear(screen, inset, true);
        Check(screen.All(b => b == 0), "full canvas cleared");
        for (int i = 6; i <= 9; i++) wide[i] = 255;
        Check(GifLayout.CanvasPixels(wide) == 65535L*65535, "logical screen area uses 64 bits");
        Reject<InvalidDataException>(() => new GifLayout(wide));
        Reject<InvalidDataException>(() => GifLayout.CanvasPixels(new byte[10]));
        for (int n = 0; n < bytes.Length; n++)
        {
            var part = bytes.Take(n).ToArray();
            Reject<InvalidDataException>(() => new GifLayout(part));
        }
        bytes[6] = 2;
        Reject<InvalidDataException>(() => new GifLayout(bytes));
        bytes[7] = 80;
        Reject<InvalidDataException>(() => new GifLayout(bytes));
    }

    private static async Task StickerChecks()
    {
        GifChecks();
        await StickerSendChecks();
        var ct = CancellationToken.None;
        var plain = Proto.Utf8.GetBytes("synthetic-sticker");
        string digest = CdnChannel.Digest(plain), key = new string('3', 32);
        string address = "http://emoji.qpic.cn/image";
        var data = CdnChannel.Transform(plain, CdnChannel.Key(key), true, true);
        string sticker = "<msg><emoji width='240' height='120' len='" + plain.Length + "' md5='" + digest +
            "' aeskey='" + key + "' cdnurl='" + address + "' encrypturl='http://cdn.wechat.com/media'/></msg>";
        var item = new ChatMessage("me", "alice", 12, 113, 47, sticker);
        var card = item.Card;
        Check(item.IsSticker && card.HasSticker && card.Link == null && card.PreviewWidth == 240 && card.PreviewHeight == 120,
            "sticker dimensions and private source");
        int requests = 0;
        var first = await StickerData.Fetch(card, plain.Length, ct, (uri, limit, token) =>
        {
            requests++;
            Check(uri == card.EncryptedSticker && limit == plain.Length + 16, "bounded encrypted sticker preferred");
            return Task.FromResult(data);
        });
        Check(requests == 1 && first.SequenceEqual(plain), "decrypt validated sticker");
        requests = 0;
        var next = await StickerData.Fetch(card, plain.Length, ct, (uri, limit, token) =>
        {
            if (++requests == 1) return Task.FromResult(new byte[4]);
            Check(uri.AbsoluteUri == address && limit == plain.Length, "fallback with supplied scheme");
            return Task.FromResult(plain);
        });
        Check(requests == 2 && next.SequenceEqual(plain), "verified alternate");
        Reject<InvalidDataException>(() => StickerData.Fetch(card, plain.Length - 1, ct, (uri,n,t) =>
            { throw new Exception("too large"); }).GetAwaiter().GetResult());
        Reject<InvalidDataException>(() => StickerData.Fetch(card, plain.Length, ct, (uri,n,t) =>
            Task.FromResult(new byte[n+1])).GetAwaiter().GetResult());
        Reject<InvalidDataException>(() => StickerData.Fetch(card, plain.Length, ct, (uri,n,t) =>
            Task.FromResult(new byte[plain.Length])).GetAwaiter().GetResult());
        Reject<OperationCanceledException>(() => StickerData.Fetch(card, plain.Length, new CancellationToken(true),
            (uri,n,t) => { throw new Exception("cancelled"); }).GetAwaiter().GetResult());
        string alt = "<emoji len='800' aeskey='" + key + "' externmd5='" + digest +
            "' externurl='https://cdn.qpic.cn/external'/>";
        var alternate = new ChatMessage("me","alice",13,115,47,alt).Card;
        Check((await StickerData.Fetch(alternate, plain.Length, ct, (uri,n,t) => Task.FromResult(data))).SequenceEqual(plain),
            "external rendition uses its own digest and length");
        foreach (var unsafeUrl in new[]{"file:///c:/file", "http://127.0.0.1", "http://example.qpic.cn:9191/a",
            "http://qpic.cn.attacker.example", "http://evil.com@cdn.qpic.cn/", "https://qpic.cn/",
            "https://x.qq.com/image", "https://broken..qpic.cn/", "https://x.qpic.cn/#test", "https://x.qpic.cn/\rx"})
            Check(MessageCard.StickerUri(unsafeUrl) == null, "invalid sticker URL");
        var metadata = new Writer().Text(1, digest, 32).Text(2, address, 256).Build();
        string shared = "<appmsg><type>8</type><url>https://example.com/</url><appattach><totallen>" +
            plain.Length + "</totallen><emoticonmd5>" + digest + "</emoticonmd5><emojiinfo>" +
            Convert.ToBase64String(metadata) + "</emojiinfo></appattach></appmsg>";
        var message = new ChatMessage("me", "alice", 91, 120, 49, shared);
        Check(message.IsSticker && message.Card.HasSticker && message.Card.Link == null &&
            message.Card.StickerSource.AbsoluteUri == address, "shared emoji carrier");
        Check(!new ChatMessage("me","alice",92,121,49,shared.Replace(digest, key)).Card.HasSticker,
            "shared emoji mismatched metadata");
        var image = new ChatMessage("me","alice",93,125,3,"<img aeskey='" + key + "' md5='" + digest +
            "' cdnthumbwidth='230' cdnthumbheight='140' cdnmidimgurl='mid' cdnbigimgurl='full'/>");
        Check(image.Card.Primary.Md5 == null && image.Card.Original.Md5 == digest && image.Card.PreviewWidth == 230,
            "original digest not applied to standard picture");
        var jpeg = Hex("ffd8ffe00006ffd90102ffc0000b080001000101011100ffda0008010100003f0012ff0034ffd056ffd9abcd");
        Check(CdnChannel.CompleteJpeg(jpeg) && !CdnChannel.CompleteJpeg(jpeg.Take(jpeg.Length - 4).ToArray()) &&
            !CdnChannel.CompleteJpeg(Hex("ffd8ffe00006ffd90102ffd9")), "JPEG marker walk and trailing bytes");
        foreach (int kind in new[]{1,2,3})
        {
            var file = new MediaRef(kind, "id", key, jpeg.Length - 2, kind == 1 ? digest : null);
            CdnChannel.VerifyDownload(jpeg, file, 1, kind);
            Reject<InvalidDataException>(() => CdnChannel.VerifyDownload(jpeg, file, 0, kind));
            Reject<InvalidDataException>(() => CdnChannel.VerifyDownload(jpeg, file, 1, 0));
            Reject<InvalidDataException>(() => CdnChannel.VerifyDownload(jpeg.Take(12).ToArray(), file, 1, kind));
        }
        Reject<InvalidDataException>(() => CdnChannel.VerifyDownload(jpeg, new MediaRef(3, "id", key, 1, digest), 1, 3));
        Reject<InvalidDataException>(() => CdnChannel.VerifyDownload(jpeg, new MediaRef(1, "id", key, jpeg.Length, digest), 1, 1));
        Reject<InvalidDataException>(() => CdnChannel.VerifyDownload(jpeg, new MediaRef(1, "id", key, 0, digest), 1, 1));
        Reject<InvalidDataException>(() => CdnChannel.VerifyDownload(jpeg, new MediaRef(5, "id", key, 1), 1, 5));
    }

    private static Writer DemoPost(string owner, ulong id, int images = 0)
    {
        var items = string.Concat(Enumerable.Range(0, images).Select(i =>
            "<media><type>2</type><thumb enc_idx='2' key='1' token='a+b'>http://sample.qpic.cn/t" +
            i + "?other=yes&amp;idx=0</thumb><url>https://sample.qpic.cn/p" + i + "</url></media>"));
        var xml = "<SnsDataItem><TimelineObject><contentDesc>骑行到湖边，刚好赶上日落。</contentDesc>" +
            "<location poiName='湖滨公园'/><ContentObject><type>3</type><title>周末骑行记</title>" +
            "<contentUrl>https://example.com/trail</contentUrl><mediaList>" + items +
            "</mediaList></ContentObject></TimelineObject></SnsDataItem>";
        return new Writer().UInt(1, id).Text(2, owner, 64).Text(3, "小林", 30)
            .UInt(4, (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Buffer(5, Proto.Utf8.GetBytes(xml))
            .UInt(7, 1).UInt(10, 2).Child(9, new Writer().Text(1,"bo",64).Text(2,"阿波",30))
            .Child(12, new Writer().Text(1,"bo",64).Text(2,"阿波",30).Text(5,"下次一起！",80)
                .UInt(4,2).UInt(6,1700000001).UInt(7,36))
            .Child(12, new Writer().Text(1,owner,64).Text(2,"小林",30).Text(9,"bo",64).Text(5,"好呀",60))
            .Child(12, new Writer().Text(5,"removed",30).UInt(13,1));
    }

    private static Writer ActionPost(bool liked, bool own, bool answer, uint time = 1700000000)
    {
        var body = Proto.Utf8.GetBytes("<TimelineObject><contentDesc>上周天气不错</contentDesc></TimelineObject>");
        var p = new Writer().UInt(1, 73).Text(2, "alice", 20).UInt(4, time).Buffer(5, body)
            .UInt(6,1).UInt(7, liked ? 1u : 0u).UInt(10, own ? 2u : 1u)
            .Child(12,new Writer().Text(1,"bob",50).Text(2,"小明",32).UInt(3,1).UInt(4,2)
                .Text(5,"有空再去",60).UInt(6,1700000008).UInt(7,8).UInt(12,ulong.MaxValue));
        if (liked) p.Child(9,new Writer().Text(1,"me",30));
        if (own)
        {
            var mine = new Writer().Text(1,"me",50).Text(2,"测试者",50).UInt(3,0).UInt(4,2)
                .Text(5,"好呀",32).UInt(6,1700000009).UInt(7,9).UInt(12,3579);
            if (answer) mine.UInt(8,8).Text(9,"bob",32).UInt(11,ulong.MaxValue);
            p.Child(12,mine);
        }
        return p;
    }

    private static async Task CheckReactionTargets()
    {
        var initial = new Moment(new Proto(ActionPost(false,true,false).Build()),"me");
        var mine = initial.Responses.Last();
        var standard = initial.Responses.First();
        foreach (var n in new[] { (ulong)uint.MaxValue, ulong.MaxValue })
            Check(new MomentReply(new Proto(new Writer().UInt(7,n).Build())).Id == -1, "signed comment ID");
        foreach (var n in new[] { (ulong)uint.MaxValue + 1, 0xffffffff7fffffffUL })
            Reject<InvalidDataException>(() => new MomentReply(new Proto(new Writer().UInt(7,n).Build())));
        foreach (var n in new[] { 0u, 8u, 9u })
        {
            var mixed = new MomentReply(new Proto(new Writer().UInt(8,n).UInt(11,standard.LongId).Build()));
            Check(mixed.Answers(standard) == (n != 9), "all supplied parent IDs must agree");
        }
        var orphan = new MomentReply(new Proto(new Writer().Text(9,"bob",30).Build()));
        Check(!orphan.Answers(null) && !orphan.Answers(standard), "missing reply IDs do not verify a comment");
        var extra = new Writer().UInt(7,9).Text(1,"alice",32);
        var large = ActionPost(false,true,false);
        for(int i=0;i<254;i++) large.Child(12,new Writer().UInt(7,(ulong)(100+i)));
        var ct = CancellationToken.None;
        foreach (var changed in new[] { ActionPost(false,true,false).Child(12,extra), large.Child(12,extra),
            ActionPost(false,true,false).Child(12,new Writer().UInt(7,0x100000009UL)) })
        {
            var fake = new Fake();
            int requests = 0;
            fake.Respond = (op,path,raw) =>
            {
                Check(op == 210 && ++requests == 1,"ambiguous comment ID must stop at preflight");
                return Ok().Child(2,changed).Build();
            };
            var account = new AccountClient(fake);
            Reject<InvalidDataException>(() => account.ReactAsync(initial,MomentAction.RemoveComment,null,mine,ct)
                .GetAwaiter().GetResult());
            Check(requests==1,"ambiguous delete blocked");
        }
        var media = new MomentMedia(System.Xml.Linq.XElement.Parse(
            "<media><type>2</type><url>https://m.qpic.cn/one?t=a</url></media>"));
        foreach (var path in new[] {"one?t=b","two?t=a"})
            Check(media.SameContent(new MomentMedia(System.Xml.Linq.XElement.Parse(
                "<media><type>2</type><url>https://m.qpic.cn/"+path+"</url></media>"))) == path.StartsWith("one"),
                "allow renewed media credentials but reject a different photo");
        var busy = new Fake();
        var start = new TaskCompletionSource<bool>();
        var finish = new TaskCompletionSource<bool>();
        busy.Respond = (op,path,raw) =>
        {
            Check(op == 210, "only the original preflight runs");
            start.TrySetResult(true);
            finish.Task.GetAwaiter().GetResult();
            return Ok().Child(2,ActionPost(true,true,false)).Build();
        };
        var same = new AccountClient(busy);
        var pending = Task.Run(() => same.ReactAsync(initial,MomentAction.Like,null,null,ct));
        try
        {
            Check(await Task.WhenAny(start.Task,Task.Delay(5000)) == start.Task, "first reaction acquired the gate");
            Reject<InvalidDataException>(() => same.ReactAsync(initial,MomentAction.Like,null,null,ct).GetAwaiter().GetResult());
        }
        finally { finish.TrySetResult(true); }
        Check((await pending).Verified, "second tap cannot duplicate a pending like");
    }

    private static async Task ReactionChecks()
    {
        await CheckReactionTargets();
        var ct = CancellationToken.None;
        var fake = new Fake();
        var account = new AccountClient(fake);
        bool liked=false, own=false, reply=false, corrupt=false, denied=false, blocked=false, lose=false;
        int writes=0;
        var tags = new HashSet<string>();
        fake.Respond = (op,path,raw) =>
        {
            var p = new Proto(raw);
            if (op == 210)
            {
                Check(path.EndsWith("/mmsnsobjectdetail") && p.UInt(2)==73 && p.UInt(3)==0, "preflight and readback");
                if (lose && liked) throw new IOException("readback");
                return Ok().Child(2,ActionPost(liked,own,reply,corrupt ? 2u : 1700000000u)).Build();
            }
            if (op==302)
                return Ok().Child(2,new Writer().Child(2,Sk("me")).Child(3,Sk("测试者"))).Build();
            if (op==182)
                return Ok().UInt(2,1).Child(3,SettingsRecord("bob",blocked ? 9u : 1u)).Build();
            writes++;
            if (denied) return new Writer().Child(1,new Writer().UInt(1,21)).Build();
            if (op == 218)
            {
                var item=p.Child(3);
                Check(p.UInt(2)==1 && item.UInt(1)==73 && path.EndsWith("/mmsnsobjectop"), "targeted undo");
                if (item.UInt(2)==5) { Check(!item.Has(3),"unlike without comment ID"); liked=false; }
                else
                {
                    Check(item.UInt(2)==4 && new Proto(item.Unbuffer(3)).UInt(1)==9, "remove own comment only");
                    own=false;
                }
                return Ok().Build();
            }
            var group=p.Child(2);
            var action=group.Child(3);
            Check(op == 213 && path.EndsWith("/mmsnscomment") && group.UInt(1)==73 &&
                p.Text(3).StartsWith("sns_comment:73_") && tags.Add(p.Text(3)), "one reaction ID per press");
            Check(action.Text(1)=="me" && action.Text(2)=="alice" && action.Text(3)=="测试者" &&
                action.Text(4)=="alice" && action.UInt(23)==0 && action.UInt(6)==0, "public nickname and target");
            if(action.UInt(5)==1)
            {
                Check(action.Text(8)=="" && !group.Has(4),"like without comment");
                liked=true;
            }
            else
            {
                Check(action.UInt(5)==2 && action.Text(8)=="好呀","comment payload");
                reply=group.Has(4);
                if (reply)
                    Check(group.Child(4).Text(1)=="bob" && group.Child(4).Text(3)=="小明" &&
                        group.Child(4).UInt(5)==2 && group.Child(4).UInt(6)==1 &&
                        action.UInt(7)==1700000008 && action.UInt(9)==8 && action.UInt(12)==ulong.MaxValue,
                        "reply preserves both IDs and original public name");
                else Check(!action.Has(9) && !action.Has(12),"root comment");
                own=true;
            }
            return Ok().Build();
        };
        var initial = new Moment(new Proto(ActionPost(false,false,false).Build()),"me");
        var wrong = new Moment(new Proto(ActionPost(false,false,false).Build()),"another");
        Reject<InvalidDataException>(() => account.ReactAsync(wrong,MomentAction.Like,null,null,ct).GetAwaiter().GetResult());
        Reject<InvalidDataException>(() => account.ReactAsync(initial,MomentAction.Comment," ",null,ct).GetAwaiter().GetResult());
        Reject<InvalidDataException>(() => account.ReactAsync(initial,MomentAction.RemoveComment,null,
            initial.Responses[0],ct).GetAwaiter().GetResult());
        corrupt=true;
        Reject<InvalidDataException>(() => account.ReactAsync(initial,MomentAction.Like,null,null,ct).GetAwaiter().GetResult());
        corrupt=false;
        blocked=true;
        Reject<InvalidDataException>(() => account.ReactAsync(initial,MomentAction.Reply,"好呀",
            initial.Responses[0],ct).GetAwaiter().GetResult());
        blocked=false;
        Check(writes==0,"validation before submission");
        var star=await account.ReactAsync(initial,MomentAction.Like,null,null,ct);
        Check(star.Verified && star.Post.Liked && writes==1,"like readback");
        Check((await account.ReactAsync(initial,MomentAction.Like,null,null,ct)).Verified && writes==1,"noop for stale like");
        Check((await account.ReactAsync(star.Post,MomentAction.Unlike,null,null,ct)).Verified && writes==2,"unlike");
        foreach (var answering in new[]{false,true})
        {
            var result=await account.ReactAsync(initial,answering ? MomentAction.Reply : MomentAction.Comment,"好呀",
                answering ? initial.Responses[0] : null,ct);
            Check(result.Verified && result.Post.Responses.Count==2 && reply==answering,"confirmed new comment");
            var echo=await account.ReactAsync(result.Post,MomentAction.RemoveComment,null,result.Post.Responses.Last(),ct);
            Check(echo.Verified && echo.Post.Responses.Count==1,"remove own comment");
            Reject<InvalidDataException>(() => account.ReactAsync(result.Post,MomentAction.RemoveComment,null,
                result.Post.Responses.Last(),ct).GetAwaiter().GetResult());
        }
        denied=true;
        Reject<ServiceException>(()=>account.ReactAsync(initial,MomentAction.Like,null,null,ct).GetAwaiter().GetResult());
        denied=false;
        lose=true;
        var pending=await account.ReactAsync(initial,MomentAction.Like,null,null,ct);
        Check(!pending.Verified && pending.Post==null && writes==8, "ambiguous readback never resubmitted");
    }

    private static async Task CheckMomentEligibility()
    {
        var ct = CancellationToken.None;
        var fake = new Fake();
        var account = new AccountClient(fake);
        int reads = 0;
        var valid = ActionPost(false, false, false);
        byte[] reply = Ok().Child(2, valid).Build();
        fake.Respond = (op, path, raw) =>
        {
            Check(op == 210 && new Proto(raw).UInt(2) == 73, "only read eligible detail");
            reads++;
            return reply;
        };
        var page = new MomentsPage("me", Ok().Child(4, DemoPost("group@chatroom", 81))
            .Child(4, DemoPost("filehelper", 80)).Child(4, DemoPost("gh_feed", 79))
            .Child(4, DemoPost("name with spaces", 78)).Child(4, valid).Build(), null);
        var first = page.Posts.FirstOrDefault(account.CanInteract);
        Check(page.Posts.Count == 5 && first == page.Posts.Last(), "skip non-personal timeline entries for details");
        foreach (var item in page.Posts.Take(4).Concat(new[] {
            new Moment(new Proto(ActionPost(false, false, false, 0).Build()), "me"),
            new Moment(new Proto(valid.Build()), "other") }))
        {
            Check(!account.CanInteract(item), "read-only timeline entry");
            Reject<InvalidDataException>(() => account.PostAsync(item, ct).GetAwaiter().GetResult());
            Reject<InvalidDataException>(() => account.ReactAsync(item, MomentAction.Like, null, null, ct)
                .GetAwaiter().GetResult());
        }
        Check(reads == 0 && first.SameContent(await account.PostAsync(first, ct)), "only eligible post requested");
        foreach (var missing in new[] { Ok(), Ok().Bytes(2, Proto.Empty), Ok().Child(2, new Writer().UInt(1,0)),
            Ok().Child(2, new Writer().Text(2,"alice",32)), Ok().Child(2, new Writer().UInt(1,73).UInt(17,1)),
            Ok().Child(2, new Writer().UInt(1,73).UInt(25,1)) })
        {
            reply = missing.Build();
            Reject<MomentUnavailableException>(() => account.ReactAsync(first, MomentAction.Like, null, null, ct)
                .GetAwaiter().GetResult());
        }
        foreach (var invalid in new[] { Ok().UInt(2,1), Ok().Child(2, valid).Child(2,valid),
            Ok().Child(2, new Writer().UInt(1,74).UInt(25,1)), Ok().Child(2, new Writer().UInt(1,73)),
            Ok().Child(2, new Writer().UInt(1,73).Text(2,"bob",32).UInt(4,first.Time)) })
        {
            reply = invalid.Build();
            Reject<InvalidDataException>(() => account.ReactAsync(first, MomentAction.Like, null, null, ct)
                .GetAwaiter().GetResult());
        }
        Check(reads == 12, "unavailable or mismatched post cannot authorize a write");
    }

    private static async Task MomentChecks()
    {
        await CheckMomentEligibility();
        await ReactionChecks();
        var ct = CancellationToken.None;
        var fake = new Fake();
        int requests = 0;
        fake.Respond = (op, path, data) =>
        {
            var req = new Proto(data);
            Check(op == 212 && path.EndsWith("/mmsnsuserpage") && req.Text(3) == "alice" &&
                req.Bytes(2).Length == 0 && req.UInt(9) == 0, "album request");
            if (++requests == 1)
            {
                Check(req.UInt(4) == 0, "first album page");
                return Ok().Child(4, DemoPost("alice", 81, 3)).Child(4, DemoPost("other", 79))
                    .Child(4, DemoPost("alice", 81)).UInt(11, 77).Build();
            }
            Check(req.UInt(4) == 77, "album continuation");
            return new Writer().Child(1, new Writer().UInt(1, 2001)).Child(4,DemoPost("alice",76))
                .Text(12, "仅展示最近三天", 120).Build();
        };
        var account = new AccountClient(fake);
        var album = await account.AlbumAsync("alice", null, ct);
        Check(album.Skipped == 1 && album.Posts.Count == 1 && album.More && album.NextId == 77, "album isolation and dedup");
        var post = album.Posts[0];
        Check(post.Responses.Count == 2 && post.Responses[1].ReplyTo == "bo" && post.LikedBy.Single().Nickname == "阿波",
            "visible comments, replies and likes");
        Check(post.Location == "湖滨公园" && post.Body.Contains("周末骑行记") &&
            post.Link.Host == "example.com" && post.Media.Count == 3, "post projection");
        var source = post.Media[0].Thumbnail;
        Check(source.Address.AbsoluteUri == "https://sample.qpic.cn/t0?other=yes&idx=2&token=a%2Bb", "media arguments");
        // Upstream wechat-media/tests/fixtures/channels-prefix-vectors.json, synthetic seed 1.
        var input = new byte[131072];
        source.Decode(input, true, 0);
        using (var sha = System.Security.Cryptography.SHA256.Create())
            Check(CdnChannel.Hex(sha.ComputeHash(input)) == "39d98f5b25cc52f0996f7ef9e1022156cb029901be6a11ebbdd7469c6ffd5839",
                "authorized media stream matches upstream fixture");
        source.Decode(input, true, 0);
        Check(input.All(n => n == 0), "media stream round trip");
        var clip = new MomentMedia(System.Xml.Linq.XElement.Parse("<media><type>6</type><url key='1'>https://m.qpic.cn/v</url></media>"));
        clip.Full.Decode(input, false, 5);
        Check(input.Take(5).SequenceEqual(Hex("e19ed5d2ca")) && input.Skip(5).All(n => n == 0), "video prefix only");
        Reject<InvalidDataException>(() => post.Media[0].Full.Decode(input, true, 0));
        foreach (var bad in new[]{"file:///x", "https://qpic.cn.attacker.example/", "https://10.0.0.1/", "http://cdn.qpic.cn:89/a"})
            Check(MomentSource.Read(new System.Xml.Linq.XElement("thumb",bad),false,null) == null, "unsafe feed media");
        var second = await account.AlbumAsync("alice", album, ct);
        Check(!second.More && second.Notice == "仅展示最近三天" && second.Posts.Single().Id == 76, "limited album footer");
        Reject<InvalidDataException>(() => account.AlbumAsync("alice", second, ct).GetAwaiter().GetResult());
        Reject<InvalidDataException>(() => account.AlbumAsync("bob", album, ct).GetAwaiter().GetResult());
        Reject<InvalidDataException>(() => account.AlbumAsync("r@chatroom", null, ct).GetAwaiter().GetResult());
        Reject<ArgumentException>(() => account.MomentsAsync(album, ct).GetAwaiter().GetResult());
        Reject<InvalidDataException>(() => new MomentsPage("me", Ok().UInt(11,77).Build(), album, "alice"));
        Check(requests == 2, "rejected continuations did not issue requests");
    }
}
