using System;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WeChat.Core;

internal static partial class Program
{
    private sealed class BigCdn : ICdnTransport
    {
        internal int Sent;
        public Task<byte[]> Post(string ip, string path, int sequence, byte[] body, CancellationToken token)
        {
            var f = CdnFields.Unpack(body);
            var reply = new CdnFields();
            reply.Set("retcode",0); reply.Set("seq",sequence); reply.Set("ver",10);
            Check(ip == "8.8.8.8" && CdnChannel.LargePath(path,sequence) && f.Number("frontid") == 23 &&
                f.Number("weixinnum") == 1234 && f.Number("filetype") == 7, "safe route");
            if (path.EndsWith("/apply"))
            {
                reply.Set("hit",0); reply.Set("type",7); reply.Set("type_0",7); reply.Set("num",1);
                reply.Set("fin_0",0); reply.Set("blocksize_0",1048576); reply.Set("upinfo_0","a");
            }
            else if (path.EndsWith("/uploadblock"))
            {
                Check(Sent == f.Number("offset") && f.Number("alreadyupsize") == Sent &&
                    Proto.Utf8.GetString(f["blockmd5"]) == CdnChannel.Digest(f["blockdata"]), "block offset");
                reply.Set("fin",0); reply.Set("offset", Sent); reply.Set("etag",sequence);
                Sent += f["blockdata"].Length;
            }
            else if (path.EndsWith("/fin"))
            {
                Check(f.Number("blocksum") == 26 && f.Number("etag_25") == 27, "finish receipt order");
                reply.Set("upinfo","b");
            }
            else { Check(path.EndsWith("/complete"),"complete"); reply.Set("fileid","demo"); }
            return Task.FromResult(reply.Pack());
        }
    }

    private sealed class TestSigner : Fake, ITransferSigner
    {
        public string SignTransfer(string form)
        {
            Check(form.Contains("trans_id=demo") && form.Contains("group_username=alice"), "transfer binding");
            return new string('F', 64);
        }
    }

    private static async Task ApiChecks()
    {
        Reject<InvalidDataException>(() => new ServiceJson("{\"id\":9007199254740993}").ExactId("id"));
        Check(new ServiceJson("{\"id\":\"9007199254740993\"}").ExactId("id") == "9007199254740993", "exact string id");
        await PaymentChecks();
        await ReceiptChecks();
        await SpecialMediaChecks();
        await RichChecks();
        await StreamChecks();
        await SocialChecks();
        await PeopleChecks();
        await FavoriteChecks();
        var ct = CancellationToken.None;
        var fake = new Fake();
        var a = new AccountClient(fake);
        var box = a.Mail;
        uint now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        box.Apply(Page(1, Cmd(2, new Writer().Child(1,Sk("alice")).UInt(7,1).UInt(8,1)),
            Msg("alice","me","test",11,now), Msg("me","alice","one",12,now),
            Msg("me","alice","two",13,now), Msg("me","alice","three",14,now)), box.Cursor);
        var rows = box.History("alice").OrderBy(m => m.ServerId).ToArray();
        var m1 = rows[0];
        fake.Respond = (op, path, data) =>
        {
            var p = new Proto(data);
            switch (op)
            {
                case 15957:
                    Check(path == "/cgi-bin/spr-bin/textlangdetect" && p.Text(2) == "test" && p.UInt(5) == 1, "detect path");
                    return Ok().Text(3,"en",16).Build();
                case 631:
                    Check(p.Child(3).Text(2) == m1.Body && p.Text(4) == "zh_CN", "translate original");
                    return Ok().Child(3, new Writer().UInt(1,p.Child(3).UInt(1)).Text(2,"测试",30)).Build();
                case 849:
                    Check(p.Text(2) == "me" && p.Text(3) == "alice" && p.Text(4) == "alice" &&
                        p.Text(5).StartsWith("alice_" + now + "_7_"), "pat identity");
                    return Ok().UInt(5,ulong.MaxValue).Build();
                case 525:
                    Check(p.UInt(4) == 2 && (p.UInt(2) == 1 ? p.Child(3).Child(5).UInt(4) == 11 :
                        p.UInt(2) == 2 && p.Child(3).Text(1) == "key"), "reminder request");
                    return Ok().Text(2,"key",12).Build();
                case 866:
                    return Ok().Child(2,new Writer().UInt(4,2)).Child(2,new Writer().Text(1,"key",12).UInt(3,now+60)
                        .UInt(4,1).Child(5,new Writer().Text(1,"test",20).Text(3,"alice",20).UInt(4,11))).Build();
                case 24609:
                    Check(p.Text(3) == "alice" && p.Children(6,3).Count() == 3, "batch recall");
                    return Ok().Child(3,Ok().UInt(2,12)).Child(3,Ok().UInt(2,14)).Child(3,Ok().UInt(2,14)).Build();
                default: throw new Exception("unexpected");
            }
        };
        Check(await a.DetectAsync(m1,ct) == "en" && await a.TranslateAsync(m1,"zh_CN",ct) == "测试", "translation");
        await a.PatAsync(m1,ct);
        Check(await a.RemindAsync(m1,now+60,ct) == "key", "create reminder");
        var reminder = (await a.RemindersAsync(ct)).Single();
        Check(reminder.Peer == "alice" && reminder.Message == 11 && reminder.At == now+60, "list reminder");
        await a.RemoveReminderAsync(reminder.Id,ct);
        Check(await a.RecallManyAsync(rows.Skip(1).ToArray(),ct) == 1 && !box.Available(rows[1]) &&
            box.Available(rows[2]) && box.Available(rows[3]), "match only positive unique replies");
        Reject<InvalidDataException>(() => a.RecallManyAsync(new[]{rows[2],rows[2]},ct).GetAwaiter().GetResult());
        fake.Respond = (op,path,data) => Ok().Child(3,new Writer().UInt(1,99).Text(2,"other",20)).Build();
        Reject<InvalidDataException>(() => a.TranslateAsync(m1,"en",ct).GetAwaiter().GetResult());
        fake.Respond = (op,path,data) => new Writer().Child(1,new Writer().UInt(1,1UL << 32)).Build();
        Reject<InvalidDataException>(() => a.RemoveReminderAsync("key",ct).GetAwaiter().GetResult());

        var audio = Proto.Utf8.GetBytes("\u0002#!SILK_V3sample");
        var voice = box.RecordMedia(new ChatMessage("me","alice",77,now,34,
            "<msg><voicemsg voiceformat='4' voicelength='500' length='16'/></msg>",audio));
        int written = 0;
        fake.Respond = (op,path,data) =>
        {
            var p = new Proto(data);
            Check(p.Text(2) == "wx_77", "transcript key");
            if (op == 546)
            {
                Check(p.Child(5).UInt(3) == 16000 && p.Text(8) == "me" && p.Text(9) == "alice", "voice metadata");
                return Ok().UInt(2,1).Child(4,new Writer().UInt(3,8)).Build();
            }
            if (op == 547)
            {
                var chunk = p.Unbuffer(5);
                Check(p.Child(4).UInt(2) == (uint)written && chunk.SequenceEqual(audio.Skip(written).Take(8)), "upload range");
                written += chunk.Length;
                return Ok().Child(2,new Writer().UInt(2,(uint)written)).Build();
            }
            Check(op == 548 && written == audio.Length, "poll after upload");
            return Ok().Child(2,new Writer().UInt(2,1).Text(3,"hi",20)).Build();
        };
        Check(await a.TranscribeAsync(voice,ct) == "hi", "transcript");
        fake.Respond = (op,path,data) => op == 546 ? Ok().UInt(2,1).Build() :
            Ok().Child(2,new Writer().UInt(2,0).UInt(3,1)).Build();
        Reject<InvalidDataException>(()=>a.TranscribeAsync(voice,ct).GetAwaiter().GetResult());
        fake.Respond = (op,path,data) => new Writer().Child(1,new Writer().UInt(1,unchecked((uint)-104))).Build();
        Check(await a.TranscribeAsync(voice,ct) == "", "no speech");
    }

    private static async Task FavoriteChecks()
    {
        var ct = CancellationToken.None;
        var fake = new Fake();
        var a = new AccountClient(fake);
        var item = new Writer().UInt(1,304).UInt(2,0).Text(3,
            "<favitem type='1'><desc>正文</desc><tagidlist><tagid>2</tagid></tagidlist></favitem>",512).UInt(6,8);
        fake.Respond = (op,path,bytes) =>
        {
            var p = new Proto(bytes);
            switch (op)
            {
                case 438: return Ok().UInt(2,1048576).UInt(3,10485760).Build();
                case 400:
                    bool tag = p.UInt(1) == 4;
                    bool tail = p.Unbuffer(3).Length > 0;
                    var command = Cmd(tag ? 229 : 200,tag ? new Writer().UInt(1,2).Text(2,"旅行",20) :
                        new Writer().UInt(1,tail ? 304u : 305u).UInt(4,12));
                    return new Writer().UInt(1,0).Child(2,new Writer().UInt(1,1).Child(2,command))
                        .Buffer(3,new byte[]{2}).UInt(4,tail || tag ? 0u : 1u).Build();
                case 402:
                    Check(p.Numbers(3).First() == 304, "packed ids");
                    return Ok().Child(3,item).Child(3,new Writer().UInt(1,31)).Build();
                case 401:
                    Check(p.Text(6).Contains("&lt;") && p.UInt(4) == 6, "favorite XML");
                    return Ok().UInt(2,777).Build();
                case 426:
                    if (p.Has(7)) Check(p.Text(7).Contains("改动") && p.Text(7).Contains("<tagid>2"),"preserve metadata");
                    else Check(p.Child(4).UInt(2) > 0, "touch time");
                    return Ok().UInt(3,7).UInt(5,12).Build();
                case 403: return Ok().Child(3,new Writer().UInt(1,0).UInt(2,p.Numbers(3).Single())).Build();
                case 6926: case 6919: return Ok().Packed(3,new uint[]{0}).Build();
                case 6983: Check(p.Child(3).UInt(1) == 304 && p.Child(3).UInt(2) == 2,"tag binding"); return Ok().Build();
                case 14387: Check(p.UInt(2) == 304 && (p.UInt(3) == 1 || p.UInt(3) == 2),"star"); return Ok().Build();
                default: throw new Exception("unknown");
            }
        };
        Check((await a.FavoriteSpaceAsync(ct)).Contains("10 MB"),"space");
        Check((await a.FavoriteIndexAsync(true,ct)).Tags[2] == "旅行","tags");
        Check((await a.FavoriteIndexAsync(false,ct)).Times.Count == 2,"items with cursor");
        var entry = (await a.FavoritesAsync(new uint[]{304,305},ct)).Single();
        Check(entry.Tagged(2) && entry.Editable && entry.Body == "正文","favorite projection");
        Check(await a.SaveFavoriteAsync(null,"x < y",null,ct) == 777,"add favorite");
        foreach (var action in new[]{FavoriteChange.Star,FavoriteChange.Unstar,FavoriteChange.Touch,FavoriteChange.Delete,
            FavoriteChange.Bind,FavoriteChange.Unbind,FavoriteChange.DeleteTag,FavoriteChange.RenameTag,FavoriteChange.Edit})
            await a.ChangeFavoriteAsync(action,entry,2,"改动",ct);
        fake.Respond = (op,path,bytes) => Ok().Child(3,item).Child(3,item).Build();
        Reject<InvalidDataException>(()=>a.ChangeFavoriteAsync(FavoriteChange.Edit,entry,0,"conflict",ct).GetAwaiter().GetResult());
        Reject<InvalidDataException>(()=>a.ChangeFavoriteAsync(FavoriteChange.Delete,entry,0,null,ct).GetAwaiter().GetResult());
        fake.Respond = (op,path,bytes) => new Writer().UInt(1,0).UInt(4,1).Buffer(3,new byte[]{1}).Build();
        Reject<InvalidDataException>(()=>a.FavoriteIndexAsync(false,ct).GetAwaiter().GetResult());
    }

    private static async Task PeopleChecks()
    {
        var ct = CancellationToken.None;
        var fake = new Fake();
        var a = new AccountClient(fake);
        var box = a.Mail;
        Writer person = new Writer().Child(1,Sk("alice")).UInt(7,1).UInt(8,1);
        box.Apply(Page(1, Cmd(2,person), Cmd(2,new Writer().Child(1,Sk("bob")).UInt(7,1).UInt(8,1)),
            Msg(DemoRoom,"me","alice:\nhi",100,123),
            Msg("fmessage","me","<msg opcode='2' fromusername='friend' scene='30' ticket='test' content='hello'/>",101,124,37)),box.Cursor);
        var users = new Writer().Child(2, new Writer().Text(1,"me",256).UInt(6,0))
            .Child(2, new Writer().Text(1,"alice",256).UInt(6,0));
        box.CacheRoom(new RoomRoster(DemoRoom,Ok().UInt(3,3).Child(4,users).Text(5,"me",32).Build()));
        int chunks = 0;
        fake.Respond = (op,path,bytes) =>
        {
            var p = new Proto(bytes);
            switch(op)
            {
                case 106:
                    Check(p.SkString(2) == "phone" && p.UInt(6) == 1,"search exact");
                    return Ok().Child(2,Sk("new@stranger")).Child(3,Sk("林")).Text(30,"test",20).Build();
                case 137:
                    bool incoming = p.UInt(2) == 3;
                    Check(p.Child(4).Text(incoming ? 2 : 3) == "test" && p.Numbers(7).Single() == (incoming ? 30u : 3u) &&
                        p.Text(5) == (incoming ? "" : "Hi"),"verify target");
                    return Ok().Build();
                case 182: return Ok().UInt(2,1).Child(3,person).Build();
                case 681:
                    var cmd = p.Child(1).Child(2);
                    Check(new ulong[]{4,64,222,27,48}.Contains(cmd.UInt(1)) && cmd.Unbuffer(2).Length > 0,"known oplog");
                    return new Writer().UInt(1,0).Child(2,new Writer().UInt(1,1).UInt(2,0)).Build();
                case 881:
                    Check(p.Text(1) == "1@openim", "openim identity");
                    return new Writer().UInt(1,0).Child(2,new Writer().Text(1,"1@openim",24).Text(2,"同事",24)).Build();
                case 123:
                    Check(p.UInt(2) == 2,"avatar count");
                    return Ok().UInt(2,1).Child(3,new Writer().Child(2,Sk("me")).Buffer(1,new byte[]{3})).Build();
                case 157:
                    Check(p.Text(6) == p.Text(10) && p.Text(7) == "me","avatar binding");
                    chunks++;
                    return Ok().UInt(2,p.UInt(2)).UInt(3,p.UInt(3)+(uint)p.Unbuffer(5).Length).Build();
                case 168:
                    Check(p.UInt(3) == 994 && p.UInt(4) == 0 && (p.SkString(2) == "me" || p.SkString(2) == DemoRoom),"qr no reset");
                    return Ok().Buffer(2,new byte[]{1,2}).Build();
                case 15595:
                    Check(p.Bytes(2).SequenceEqual(new byte[]{0}),"inventory cursor");
                    return Ok().Child(2,new Writer().Child(1,Sk(DemoRoom)).Child(2,Sk("示例"))).Build();
                case 223:
                    return Ok().Text(2,"announcement",24).Buffer(14,new Writer().Child(1,new Writer()
                        .UInt(3,100).Text(5,"hi",12)).Build()).Build();
                case 11965:
                    Check(p.UInt(4) == 100 && p.Text(2) == DemoRoom &&
                        (p.UInt(3) == 1 ? p.Text(7) == "alice" : p.Text(7) == ""),"pin boundary");
                    return Ok().Build();
                case 993:
                    Check(ChatMessage.Xml(p.Text(5),4096,100).Descendants("datadesc").Single().Value == "<&>","notice XML");
                    return Ok().Build();
                case 119: case 120: case 179:
                    bool create = op == 119;
                    var result = Ok().UInt(create ? 5 : 2,p.UInt(create ? 3 : 2));
                    if (create) result.Child(7,Sk(DemoRoom));
                    foreach (var row in p.Children(create ? 4 : 3,40))
                        result.Child(create ? 6 : 3,new Writer().Child(1,Sk(row.SkString(1))).UInt(2,0));
                    return result.Build();
                default: throw new Exception("unexpected");
            }
        };
        var target = await a.FindPersonAsync("phone",ct);
        Check(target.Name == "林","search name");
        await a.VerifyPersonAsync(target,"Hi",ct);
        var invite = a.Invitation(box.History("fmessage").Single());
        Check(invite != null && invite.Greeting == "hello","incoming request");
        await a.VerifyPersonAsync(invite,"",ct);
        Check(a.Invitation(invite.Invitation) == null,"hide accepted invite");
        await a.DeleteFriendAsync("alice",ct);
        Check((await a.ProfileAsync("1@openim",ct)).Nickname == "同事","openim projection");
        Check((await a.AvatarsAsync(new[]{"me","bob"},ct))["me"][0] == 3,"avatars");
        Check((await a.ProfileCodeAsync("me",ct)).Length == 2 && (await a.ProfileCodeAsync(DemoRoom,ct)).Length == 2,"QR");
        await a.SetPersonalFieldAsync(1,"Test",ct);
        await a.SetPersonalFieldAsync(2,"",ct);
        await a.SetPersonalFieldAsync(3,"test",ct);
        Reject<InvalidDataException>(()=>a.SetPersonalFieldAsync(2,new string('测',31),ct).GetAwaiter().GetResult());
        var jpeg = new byte[200000];
        jpeg[0] = jpeg[jpeg.Length-2] = 255;
        jpeg[1] = 216;
        jpeg[jpeg.Length-1] = 217;
        await a.UploadAvatarAsync(jpeg,ct);
        Check(chunks == 2,"chunked avatar");
        Check((await a.GroupsAsync(ct)).Single().Nickname == "示例","inventory");
        Check((await a.RoomInfoAsync(DemoRoom,ct)).Pins[100] == "hi","pins");
        await a.PinMessageAsync(DemoRoom,100,box.History(DemoRoom).Single(),ct);
        await a.PinMessageAsync(DemoRoom,100,null,ct);
        await a.UpdateRoomAsync(DemoRoom,993,"<&>",ct);
        await a.UpdateRoomAsync(DemoRoom,27,"新群",ct);
        await a.UpdateRoomAsync(DemoRoom,48,"新昵称",ct);
        Check(await a.ChangeMembersAsync(null,false,new[]{"alice","bob"},"",ct) == DemoRoom,"create");
        Check(await a.ChangeMembersAsync(DemoRoom,true,new[]{"alice"},"",ct) == DemoRoom,"remove");
        Check(await a.ChangeMembersAsync(DemoRoom,false,new[]{"bob"},"",ct) == DemoRoom,"add");
        fake.Respond = (op,path,data) => Ok().UInt(2,1).Child(3,new Writer().Child(1,Sk("alice")).UInt(2,0)).Build();
        Reject<InvalidDataException>(()=>a.ChangeMembersAsync(DemoRoom,false,new[]{"bob"},"",ct).GetAwaiter().GetResult());
        fake.Respond = (op,path,data) => Ok().Build();
        Reject<InvalidDataException>(()=>a.UploadAvatarAsync(jpeg,ct).GetAwaiter().GetResult());
        box.Revoke(invite.Invitation);
        Reject<InvalidDataException>(()=>a.VerifyPersonAsync(invite,"",ct).GetAwaiter().GetResult());
    }

    private static async Task SocialChecks()
    {
        var ct = CancellationToken.None;
        var fake = new Fake();
        var a = new AccountClient(fake);
        Writer post = null;
        string ext = null;
        fake.Respond = (op,path,bytes) =>
        {
            var p = new Proto(bytes);
            switch(op)
            {
                case 209:
                    var xml = ChatMessage.Xml(Proto.Utf8.GetString(p.Unbuffer(2)),4096,50);
                    Check(xml.Element("private").Value == "1" && p.UInt(5) == 1 && p.Text(7).Length == 32,"only me");
                    post = new Writer().UInt(1,314).Text(2,"me",16).UInt(4,1000).Buffer(5,p.Unbuffer(2));
                    return Ok().Child(2,post).Build();
                case 210: return Ok().Child(2,post).Build();
                case 212: return Ok().Child(19,post).Build();
                case 7678:
                    if (p.UInt(3) == 0) return Ok().Child(2,post).UInt(3,10).UInt(4,11).Build();
                    Check(p.UInt(3) == 10,"pinned continuation takes priority");
                    return Ok().Build();
                case 11969: Check(p.UInt(2) == 314 && p.UInt(3) == 1,"pin moment"); return Ok().Build();
                case 218: Check(p.Child(3).UInt(2) == 1 && p.Child(3).UInt(1) == 314,"delete own"); return Ok().Build();
                case 214:
                    Check(p.UInt(2) == 256 && p.Unbuffer(3).Single() == 0,"sns initial");
                    return Ok().Child(2,new Writer().UInt(1,1).Child(2,Cmd(46,new Writer().UInt(1,99).Child(3,
                        new Writer().Text(1,"friend",30).UInt(5,2).UInt(7,1000).Text(8,"test",30)))))
                        .Buffer(4,Cursor(1,2)).Build();
                case 251:
                    Check(p.UInt(2) == 7 && p.Text(4) == "me" && p.Child(8).Text(2) == "1000","sns read through");
                    return Ok().Build();
                case 4255:
                    var action = new Writer().Text(7,"1",8).Child(3,new Writer().Text(1,"zh_CN",12).Text(2,"愉快",16));
                    return Ok().Child(5,new Writer().Child(4,new Writer().Text(1,"happy",12).Child(3,action))).Build();
                case 5293:
                    ext = p.Text(2);
                    Check(new Proto(Convert.FromBase64String(ext)).UInt(9) == 1,"private status");
                    return Ok().Text(2,"status",20).Text(5,ext,4096).Build();
                case 4245: return Ok().Child(2,new Writer().Text(1,"status",20).Text(3,ext,4096)).Build();
                case 5967: Check(p.Text(2) == "status" && p.UInt(3) == 1,"end active"); return Ok().Build();
                default: throw new Exception("wrong social op");
            }
        };
        var row = await a.PublishMomentAsync("hi<&>",true,ct);
        Check(row.Body == "hi<&>" && row.Id == 314,"echoed content");
        Check((await a.AlbumAsync("me",null,ct)).Pinned.Single().Id == 314,"album pin");
        Check((await a.PinnedPostsAsync("me",ct)).Single().Id == 314,"top list");
        Check(!(await a.PinnedPostsAsync("other",ct)).Any(),"reject mismatched");
        await a.ChangeOwnPostAsync(row,true,ct);
        await a.ChangeOwnPostAsync(row,null,ct);
        var updates = await a.MomentChangesAsync(null,ct);
        Check(updates.Through == 1000 && updates.Lines.Single().Contains("test"),"notice");
        await a.ReadMomentNoticesAsync(updates,ct);
        var icon = (await a.StatusIconsAsync(ct)).Single();
        Check(icon.Label == "愉快","icon label");
        await a.PublishStatusAsync(icon,"hello",true,ct);
        var status = (await a.StatusHistoryAsync(ct)).Single();
        Check(status.Active && status.Text == "hello" && status.Expires-status.Created == 86400,"active status");
        await a.EndStatusAsync(status,ct);
        status.Expires = 1;
        Reject<InvalidDataException>(()=>a.EndStatusAsync(status,ct).GetAwaiter().GetResult());
    }

    private static async Task StreamChecks()
    {
        var ct = CancellationToken.None;
        var fake = new Fake();
        var a = new AccountClient(fake);
        fake.Device = new Writer().UInt(2,123).UInt(6,0).Build();
        const string app = "wx1234567890abcdef", bot = "bot@weclaw";
        int calls = 0;
        fake.Respond = (op,path,bytes) =>
        {
            var p = new Proto(bytes);
            Func<string,string,Writer> attribute = (key,value) => new Writer().Text(1,key,64).Text(2,value,2048);
            switch (op)
            {
                case 1075:
                    Check(p.Text(2) == "gh_demo","official id");
                    return Ok().Child(3,attribute("ExternalInfo","{\"MMBizMenu\":{\"button_list\":[{\"id\":\"10\",\"name\":\"服务\",\"type\":1,\"key\":\"a&b\"}]}}")).Build();
                case 359:
                    Check(p.Text(3).Contains("a&amp;b") && p.Text(4) == "gh_demo","menu escaping");
                    return Ok().Build();
                case 2920:
                    Check(p.UInt(3) == 3 && path.EndsWith("/bizattr/subscribemsg"),"notices");
                    return Ok().Child(2,new Writer().Text(4,"服务",64).UInt(8,1)).Build();
                case 1151:
                    Check(p.Text(4) == app && p.Child(7).UInt(1) == 1001,"mini info");
                    return Ok().Child(3,attribute("NickName","Demo")).Child(3,attribute("WxaAppInfo","{\"Appid\":\""+app+"\"}"))
                        .Child(3,attribute("WxaAppVersionInfo","{\"AppVersion\":7,\"VersionMD5\":\"0123456789abcdef0123456789abcdef\"}")).Build();
                case 1139:
                    Check(p.Text(3) == app && p.UInt(4) == 7,"package version");
                    return Ok().Text(3,"https://example.org/app?private=1",128).Build();
                case 238:
                    Check(p.UInt(20) == 123 && p.UInt(10) == 1, "web request");
                    return Ok().Text(2,"https://mp.weixin.qq.com/s/123",128).UInt(4,2).Build();
                case 17849:
                    Check(p.Child(1).UInt(6) == 1 && p.UInt(3) == 1,"typing scene");
                    return Ok().UInt(3,42).Child(4,new Writer().Text(1,"friend",32).Bytes(2,new byte[]{1})).Build();
                case 3673:
                    Check(p.UInt(2) == 24 && p.Bytes(3).Length == calls,"bot cursor");
                    calls++;
                    var message = new Proto(Msg(bot,"me","hello",18,19).Build()).Unbuffer(2);
                    return Ok().UInt(2,calls == 1 ? 24u : 0u).Bytes(3,new[]{(byte)calls})
                        .Child(4,new Writer().UInt(2,1).Child(3,new Writer().Bytes(1,message).Text(2,bot,32))).Build();
                case 3862:
                    var status = p.Child(3).Child(108);
                    Check(p.Child(3).UInt(1) == 51 && p.Child(3).Text(7) == bot &&
                        (status.Has(3) ? status.UInt(2) == 1 : status.UInt(2) == 14),"bot status");
                    return Ok().Build();
                default: throw new Exception("unexpected");
            }
        };
        var info = await a.ServiceInfoAsync("gh_demo",false,ct);
        await a.ClickServiceAsync(info.Menu.Single(),ct);
        Check((await a.ServiceNoticesAsync("gh_demo",ct)).Single().Contains("开启"),"notice state");
        var mini = await a.ServiceInfoAsync(app,true,ct);
        Check(await a.PackageHostAsync(mini,ct) == "example.org","host only");
        Check(await a.CheckArticleAsync(new Uri("https://mp.weixin.qq.com/s/1"),ct) == 2,"article");
        Reject<InvalidDataException>(() => a.CheckArticleAsync(new Uri("https://other.invalid/"),ct).GetAwaiter().GetResult());
        Check(await a.SyncTypingAsync(ct) == 1,"typing");
        Check(await a.SyncBotsAsync(ct) == 2 && a.Mail.Cursor.Length == 0 && a.Mail.History(bot).Count == 1,"bot dedup");
        await a.NotifyReadStateAsync(bot,"tag",false,a.Mail.History(bot).Single(),ct);
        await a.NotifyReadStateAsync(bot,"tag",false,null,ct);
    }

    private static async Task RichChecks()
    {
        var ct = CancellationToken.None;
        var fake = new Fake();
        var a = new AccountClient(fake);
        fake.Device = new Writer().UInt(2,71).UInt(4,42).Text(5,"test",80).Build();
        a.Mail.Apply(Page(1,Msg("peer","me","hi",10,100)),a.Mail.Cursor);
        var m = a.Mail.History("peer").Single();
        var group = new MediaBatch(3);
        var cdn = new LoopCdn();
        var bytes = Proto.Utf8.GetBytes("0000ftyp0000");
        var thumb = new PhotoUpload { ThumbWidth = 20, ThumbHeight = 20, Thumbnail = new byte[]{5,6}, Standard = bytes };
        fake.Respond = (op,path,data) =>
        {
            var p = new Proto(data);
            if (op == 379) return Ok().Child(2,new Writer().UInt(1,10).UInt(2,71).Child(6,Sk("8.8.8.8")).Buffer(8,Hex("abcdef"))).Build();
            if (op == 8756)
                return Ok().Child(2,new Writer().Text(1,p.Child(2).Text(1),64)
                    .Child(5,new Writer().Text(1,"saved",32).Text(2,"demo",16))).Build();
            if (op == 401)
            {
                Check(p.Text(6).Contains("cdn_dataurl") && p.UInt(3) == 2,"favorite fast path");
                return Ok().UInt(2,55).Build();
            }
            string xml = op == 175 ? p.Child(3).Text(16) : p.Text(op == 110 ? 56 : op == 149 ? 58 : 24);
            Check(xml.Contains("<svrid>10</svrid>") && xml.Contains("<createtime>100</createtime>"), "media reference");
            if (op == 110 || op == 149) Check(xml.Contains(group.Id) && xml.Contains("<count>3</count>"),"shared media group");
            if (op == 149)
            {
                Check(p.Text(16) == "fakecdn" && p.UInt(11) == 2 && p.UInt(22) == 20,"video posting");
                return Ok().Text(2,p.Text(2),64).UInt(3,0).UInt(4,0).UInt(5,0).UInt(6,20).Build();
            }
            if (op == 110) return Ok().UInt(2,0).Child(3,Sk(p.SkString(2))).Child(4,Sk("me")).Child(5,Sk("peer"))
                .UInt(6,0).UInt(7,0).UInt(8,0).UInt(9,0).UInt(10,21).Build();
            if (op == 127) return new Writer().Child(10,new Writer().UInt(1,0)).Text(6,p.Text(5),128).UInt(3,0)
                .UInt(4,0).UInt(5,0).UInt(7,52).UInt(8,0).UInt(9,p.UInt(9)).UInt(12,22).Build();
            var row = p.Child(3);
            return Ok().UInt(2,1).Child(3,new Writer().UInt(1,0).UInt(2,row.UInt(3)).UInt(3,row.UInt(3))
                .Text(4,row.Text(1),64).UInt(5,0).UInt(6,23)).Build();
        };
        var video = await a.SendVideoAsync("peer",bytes,thumb,2,cdn,ct,null,m,group);
        Check(video.Type == 43 && video.Card.Primary.Kind == 4 && cdn.Small.Length > 0,"native video");
        var image = await a.SendPictureAsync("peer",thumb,cdn,ct,null,m,group);
        Check(await a.SaveFavoriteAsync(image,null,cdn,ct) == 55,"fast upload");
        await a.SendVoiceAsync("peer",Proto.Utf8.GetBytes("\u0002#!SILK_V3aa"),500,ct,replyTo:m);
        await a.SendStickerAsync("peer",PartialGif(),new byte[]{1},ct,reply:m);
        Reject<InvalidDataException>(()=>new MediaBatch(2));
        a.Mail.Revoke(m);
        Reject<InvalidDataException>(()=>a.SendVideoAsync("peer",bytes,thumb,2,cdn,ct,null,m).GetAwaiter().GetResult());
    }

    private static async Task SpecialMediaChecks()
    {
        var ct = CancellationToken.None;
        var fake = new Fake();
        var a = new AccountClient(fake);
        fake.Device = new Writer().UInt(2,71).UInt(4,42).Text(5,"test",80).Build();
        Func<uint,Writer> group = user => new Writer().UInt(1,10).UInt(2,user).Child(6,Sk("8.8.8.8")).Buffer(8,Hex("abcdef"));
        var rule = new Writer().UInt(1,5).UInt(2,1).UInt(3,1).UInt(4,7).UInt(5,1).UInt(6,3);
        var cfg = new Writer().UInt(1,3).UInt(2,23).UInt(3,0x08080808).UInt(7,443).Bytes(8,Hex("abc123"));
        var table = new Writer().UInt(1,10).UInt(2,1234).Child(7,cfg).Child(8,rule);
        var dns = Ok().Child(2,group(71)).Child(3,group(71)).Child(7,group(1234)).Buffer(6,table.Build());
        fake.Respond = (op,path,bytes) =>
        {
            var p = new Proto(bytes);
            switch(op)
            {
                case 379: return dns.Build();
                case 6691:
                    Check(p.Text(2) == "peer" && p.Child(5).Text(2) == "bin","reservation");
                    return Ok().Text(2,"v1_YWJj",32).UInt(3,17).Build();
                case 222:
                    var item = p.Child(2);
                    Check(item.Text(6).Contains("<overwrite_newmsgid>17") && item.Text(6).Contains("v1_YWJj") &&
                        item.Text(8).EndsWith("_xwechat_1") && p.UInt(6) == 7,"slot bound to final send");
                    return Ok().UInt(5,1).UInt(7,0).UInt(9,17).Text(6,item.Text(8),256).Build();
                case 5805:
                    return Ok().Bytes(2,Hex("1111")).Child(5,new Writer().UInt(1,1).Child(2,new Writer().Text(1,"finderLive",32)
                        .UInt(2,6673).Text(3,"/cgi-bin/micromsg-bin/transfer/h5exttransfer",128))).Build();
                case 233:
                    Check(p.UInt(10) == 7 && p.SkString(7).StartsWith("https://channels.weixin.qq.com/"),"channel page");
                    return Ok().Bytes(2,Hex("2222")).Build();
                case 6673:
                    Check(p.Child(2).UInt(3) == 5259 && p.Bytes(3).SequenceEqual(Hex("1111")) &&
                        p.Bytes(5).SequenceEqual(Hex("2222")),"channel route");
                    var json = "{\"object\":{\"id\":\"100\",\"object_desc\":{\"media\":[{\"url\":" +
                        "\"https://wxapp.tc.qq.com/data\",\"decode_key\":\"123\"}]}}}";
                    return Ok().Child(2,new Writer().UInt(1,0).Text(3,json,512)).Build();
                default: throw new Exception("unexpected");
            }
        };
        Check(await a.MomentRoutesAsync(ct) == 1,"sns fallback");
        var transport = new BigCdn();
        var posted = await a.SendFileAsync("peer","item.bin",new byte[CdnChannel.Limit+1],transport,ct,null);
        Check(!posted.Body.Contains("v1_YWJj") && transport.Sent == CdnChannel.Limit + 16,"no saved reservation");
        Reject<InvalidDataException>(()=>CdnTicket.Resolve(Ok().Child(2,group(71)).Child(7,group(1234))
            .Buffer(6,table.Child(8,rule).Build()).Build(),fake.Device,true,1,7,1));
        const string card = "<msg><appmsg><type>51</type><finderFeed><objectId>100</objectId><feedType>4</feedType>" +
            "<mediaCount>1</mediaCount><objectNonceId>123_1</objectNonceId><mediaList><media><mediaType>4</mediaType>" +
            "</media></mediaList></finderFeed></appmsg></msg>";
        a.Mail.Apply(Page(1,Msg("friend","me",card,99,88,49)),a.Mail.Cursor);
        var channel = await a.ChannelVideoAsync(a.Mail.History("friend").Single(),ct);
        Check(channel.Full.Channel && channel.Full.Address.Host == "finder.video.qq.com","channel pinning");
        fake.Respond = (op,path,data) => Ok().Bytes(2,new byte[]{1}).Build();
        Reject<InvalidDataException>(()=>a.ChannelVideoAsync(a.Mail.History("friend").Single(),ct).GetAwaiter().GetResult());
    }

    private static async Task ReceiptChecks()
    {
        var ct = CancellationToken.None;
        var fake = new Fake();
        var a = new AccountClient(fake);
        var data = Ok().UInt(2, 1).Child(3, new Writer().Child(1, Sk("alice"))).Build();
        fake.Respond = (op, path, request) => data;
        var contact = await a.ContactsReceiptAsync(new[] { "alice" }, ct);
        Check(contact.Raw.SequenceEqual(data) && contact.Value.Contacts.Single().Id == "alice" &&
            a.Mail.FindContact("alice") == null, "contact evidence stays detached");
        data = Ok().UInt(3, 5).Child(4, new Writer().UInt(1, 0)).Build();
        var room = await a.RoomReceiptAsync(DemoRoom, null, ct);
        Check(room.Raw.SequenceEqual(data) && room.Value.Version == 5, "room evidence");
        data = Ok().UInt(2, 4).UInt(4, 1).Text(5, "alice", 256).Build();
        var page = await a.ContactPageReceiptAsync(0, 0, ct);
        Check(page.Raw.SequenceEqual(data) && page.Value.Ids.Single() == "alice", "init evidence");
        var link = OutgoingMessage.Text("alice", "https://example.org/x?a=b&c=d", 777, 88);
        fake.Respond = (op, path, request) =>
        {
            var entry = new Proto(request).Child(2);
            Check(op == 222 && entry.UInt(5) == 5 && entry.Text(6).Contains("&lt;新闻&gt;") &&
                entry.Text(6).Contains("&amp;c=d") && entry.Text(12) == null, "share escaped");
            return Ok().Text(6, entry.Text(8), 128).UInt(5, 1).UInt(7, 777).UInt(9, 122).Build();
        };
        var sent = await a.ShareAsync(link, "发布<新闻>", "A & B", ct);
        Check(sent.Card.Link.AbsoluteUri == link.Content && sent.Subtype == 5, "link forwarded as card");
        Reject<InvalidDataException>(() => a.ShareAsync(OutgoingMessage.Text("alice", "file:///x", 1, 2),
            "bad", "", ct).GetAwaiter().GetResult());
    }

    private static async Task PaymentChecks()
    {
        var ct = CancellationToken.None;
        var fake = new Fake();
        var a = new AccountClient(fake);
        var now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string packet = "<msg><appmsg><type>2001</type><wcpayinfo><nativeurl>" +
            "wxpay://c2cbizmessagehandler/hongbao/receivehongbao?msgtype=1&amp;channelid=2&amp;sendid=demo" +
            "</nativeurl></wcpayinfo></appmsg></msg>";
        string transfer = "<msg><appmsg><type>2000</type><wcpayinfo><paysubtype>1</paysubtype>" +
            "<transferid>demo</transferid><invalidtime>" + (now + 1000) + "</invalidtime></wcpayinfo></appmsg></msg>";
        a.Mail.Apply(Page(1, Msg("alice","me",packet,11,now,49), Msg("me","bob",packet,12,now,49),
            Msg("alice","me",transfer,13,now,49)),a.Mail.Cursor);
        var item = a.Mail.History("alice").Single(m => m.Subtype == 2001);
        var pay = a.Mail.History("alice").Single(m => m.Subtype == 2000);
        Reject<InvalidDataException>(() => a.TransferAsync(pay,ct).GetAwaiter().GetResult());
        Reject<InvalidDataException>(() => a.PacketAsync(a.Mail.History("bob").Single(),false,ct).GetAwaiter().GetResult());
        int opens = 0;
        string sender = "wrong";
        fake.Respond = (op, path, request) =>
        {
            var p = new Proto(request);
            string form = Proto.Utf8.GetString(p.Unbuffer(4));
            Check(form.Contains("sendId=demo") && form.Contains("nativeUrl=wxpay%3A%2F%2F") && p.UInt(3) == 1, "packet form");
            string header = "{\"retcode\":0,\"sendId\":\"demo\",\"sendUserName\":\"" + sender + "\",\"isSender\":0,";
            if (op == 1585)
            {
                Check(p.UInt(2) == 5 && form.Contains("limit=11"), "receipt totals");
                return Ok().Buffer(2,Proto.Utf8.GetBytes(header + "\"totalNum\":3,\"recNum\":1}")).Build();
            }
            if (op == 1581)
            {
                Check(p.UInt(2) == 3 && form.Contains("sessionUserName=alice") && !form.Contains("timingIdentifier"), "cover only");
                return Ok().Buffer(2,Proto.Utf8.GetBytes(header +
                    "\"receiveStatus\":0,\"hbStatus\":2,\"hbType\":0,\"timingIdentifier\":\"mock\"}")).Build();
            }
            opens++;
            Check(op == 1685 && p.UInt(2) == 4 && form.EndsWith("timingIdentifier=mock"), "one explicit claim");
            return Ok().Buffer(2,Proto.Utf8.GetBytes(header + "\"receiveStatus\":2,\"amount\":77}")).Build();
        };
        Reject<InvalidDataException>(() => a.PacketAsync(item,false,ct).GetAwaiter().GetResult());
        sender = "alice";
        var cover = await a.PacketAsync(item,false,ct);
        Check(cover.CanOpen && opens == 0 && (await a.PacketAsync(item,true,ct)).Summary.Contains("1 / 3"), "cover, detail");
        Check(await a.OpenPacketAsync(cover,ct) == 77, "claimed");
        Reject<InvalidDataException>(() => a.OpenPacketAsync(cover,ct).GetAwaiter().GetResult());
        Check(!(await a.PacketAsync(item,false,ct)).CanOpen && opens == 1,"no replay");
        var signer = new TestSigner();
        var signed = new AccountClient(signer,a.Mail);
        uint fee = 15;
        int actions = 0;
        signer.Respond = (op,path,request) =>
        {
            var p = new Proto(request);
            string form = Proto.Utf8.GetString(p.Unbuffer(4));
            Check(op == 385 && path.EndsWith("/tenpay") && form.EndsWith("WCPaySign=" + new string('F',64)), "mock signer");
            if (p.UInt(2) == 84) return Ok().Buffer(2,Proto.Utf8.GetBytes(
                "{\"retcode\":0,\"trans_status\":2000,\"fee_type\":\"CNY\",\"fee\":" + fee + "}")).Build();
            actions++;
            Check(p.UInt(2) == 85 && form.Contains("op=refuse") && form.Contains("username=me"), "return transfer");
            return Ok().Buffer(2,Proto.Utf8.GetBytes("{\"retcode\":0}")).Build();
        };
        var pending = await signed.TransferAsync(pay,ct);
        fee = 16;
        Reject<InvalidDataException>(() => signed.TransferActionAsync(pending,true,ct).GetAwaiter().GetResult());
        Check(actions == 0, "changed amount blocks action");
        fee = 15;
        await signed.TransferActionAsync(pending,false,ct);
        Check(actions == 1 && !pending.CanOpen,"mock return once");
    }
}
