using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using WeChat.Core;
#if WINDOWS_UWP
using WeChat.Protocol;
using static WeChat.Protocol.Wire;
#endif

internal static partial class Program
{
    private static int checks;
#if WINDOWS_UWP
    private static void ProtocolChecks()
    {
        var pcm = new short[16000];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)((i * 71 % 3500) - 1750);
        Check(VoiceCodec.ReadRecording(VoiceCodec.Wav(pcm, pcm.Length)).SequenceEqual(pcm), "recording PCM format");
        var voice = VoiceCodec.Encode(pcm);
        Check(VoiceCodec.Validate(voice) == 50, "one second of SILK");
        Check(VoiceCodec.ReadRecording(VoiceCodec.Decode(voice)).Length == pcm.Length, "SILK round trip");
        Reject<InvalidDataException>(() => VoiceCodec.Decode(voice.Take(voice.Length - 1).ToArray()));
        var state = RandomBytes(64);
        Check(!SessionVault.Exists, "new app vault");
        SessionVault.Save(state).GetAwaiter().GetResult();
        Check(SessionVault.Exists && SessionVault.Load().GetAwaiter().GetResult().SequenceEqual(state), "protected round trip");
        var replacement = RandomBytes(64);
        SessionVault.Save(replacement).GetAwaiter().GetResult();
        Check(SessionVault.Load().GetAwaiter().GetResult().SequenceEqual(replacement), "replace protected state");
        SessionVault.Clear().GetAwaiter().GetResult();
        Check(!SessionVault.Exists, "forget protected state");
        Check(Business.Checksum(0x12345678, Text("abc")) == 0x69430a30, "business checksum");
        Check(Notice.Compute(Wire.Hex(Md5(Text("abc")))) == 1668286726, "notice over MD5");
        foreach (bool account in new[] { true, false })
        {
            var a = new ExchangeKey(account);
            var b = new ExchangeKey(account);
            var shared = a.Derive(b.Point);
            Check(shared.Length == (account ? 28 : 32) && shared.SequenceEqual(b.Derive(a.Point)), "ECDH agreement");
            Reject<InvalidDataException>(() => a.Derive(new byte[1]));
        }
        var key = RandomBytes(24);
        var plain = Text("测试消息");
        var sealedData = Seal(key, Proto.Empty, plain);
        Check(Open(key, Proto.Empty, sealedData).SequenceEqual(plain), "business GCM");
        sealedData[0] ^= 1;
        Reject<Exception>(() => Open(key, Proto.Empty, sealedData));
        var compressed = Zip(plain);
        compressed[compressed.Length - 1] ^= 1;
        Reject<InvalidDataException>(() => Unzip(compressed));
        Reject<InvalidDataException>(() => new Business(new byte[8]));
        Reject<InvalidDataException>(() => Pins.Verification(10));
        Reject<InvalidDataException>(() => new Cursor(new byte[3]).Section());
        foreach (int version in new[] { 10014, 50005, 10001 })
        {
            var hybrid = new Hybrid(version, plain);
            var packet = Business.Pack(502, Proto.Empty, plain, hybrid.Request, 12, version, 0, plain.Length);
            var decoded = new Business(packet);
            decoded.Check(502, 12);
            Check(decoded.Payload.SequenceEqual(hybrid.Request), "prelogin envelope");
            Reject<InvalidDataException>(() => decoded.Check(503, 12));
        }
    }
#endif
    private static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception("Failed: " + name);
        checks++;
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { checks++; return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    // Keep the same vectors runnable under the Windows 10 Mobile-era UWP APIs.
    private static byte[] Hex(string s)
    {
        if (s.Length % 2 != 0) throw new FormatException("Odd hex length");
        var result = new byte[s.Length / 2];
        for (int i = 0; i < result.Length; i++)
            result[i] = Convert.ToByte(s.Substring(2 * i, 2), 16);
        return result;
    }
    private static Writer Sk(string text) => new Writer().Text(1, text, 512);
    private static Writer Ok() => new Writer().Child(1, new Writer().UInt(1, 0));
    private static byte[] Cursor(uint id, uint value) =>
        new Writer().UInt(1, 1).Child(2, new Writer().UInt(1, id).UInt(2, value)).Build();

    private static Writer Cmd(int id, Writer item) =>
        new Writer().UInt(1, (uint)id).Buffer(2, item.Build());

    private static Writer Msg(string from, string to, string text, ulong id, uint time,
        uint type = 1, uint sequence = 1) =>
        Cmd(5, new Writer().UInt(1, 7).Child(2, Sk(from)).Child(3, Sk(to)).UInt(4, type)
            .Child(5, new Writer().Text(1, text, 65536)).UInt(6, 123).UInt(7, 456)
            .Buffer(8, Proto.Empty).UInt(9, time).Text(10, "<msgsource/>", 256)
            .Bytes(11, new byte[] { 255, 0 }).UInt(12, id).UInt(13, sequence));

    private static byte[] Page(uint cursor, params Writer[] commands)
    {
        var list = new Writer().UInt(1, (ulong)commands.Length);
        foreach (var cmd in commands) list.Child(2, cmd);
        return new Writer().UInt(1, 0).Child(2, list).UInt(3, 1).Buffer(4, Cursor(1, cursor)).Build();
    }

    private static void Vectors()
    {
        // Fixed vectors from wechat-protocol/src/wire.rs and protobuf.rs.
        byte[][] inputs = { Proto.Empty, Hex("61"), Hex("616263"), Encoding.ASCII.GetBytes("native_test_0123456789"),
            Hex("ff"), Hex("0102ff"), Enumerable.Range(0, 256).Select(n => (byte)n).ToArray() };
        uint[] expected = { 0, 291415938, 3535673738, 483784200, 0, 2571803832, 3840866583 };
        for (int i = 0; i < inputs.Length; i++)
            Check(OutgoingMessage.ComputeClientId(inputs[i]) == expected[i], "client ID vector " + i);
        var send = new OutgoingMessage("r", "x", 1, 2, "<msgsource/>");
        Check(send.Encode("me").SequenceEqual(Hex("0801121c0a030a0172120178180120012802320c3c6d7367736f757263652f3e")),
            "Rust text send with source");
        Check(OutgoingMessage.Text("r", "x", 1, 2).Encode("me")
            .SequenceEqual(Hex("0801120e0a030a0172120178180120012802")), "plain send");
        Reject<ArgumentException>(() => OutgoingMessage.Text("r", new string('你', 21846), 1, 1).Encode("me"));
        Reject<ArgumentException>(() => OutgoingMessage.Text("r", "x\0", 1, 1).Encode("me"));
        Reject<ArgumentException>(() => OutgoingMessage.Card("r", 1, "x", 1, 1));
        foreach (string s in new[] { "00", "08ff", "0a0300", "08ffffffffffffffffff02", "0b", "09", "0affffffffffffffffff01" })
            Reject<InvalidDataException>(() => new Proto(Hex(s)));
        Reject<InvalidDataException>(() => new Proto(Hex("08010802")).UInt(1));
        Reject<InvalidDataException>(() => new Proto(Hex("0a020801")).Unbuffer(1));
        Check(SyncPage.Merge(Cursor(1, 9), Cursor(1, 2), false).SequenceEqual(Cursor(1, 9)), "no cursor regression");
        Check(SyncPage.Merge(Cursor(1, 9), Cursor(1, 2), true).SequenceEqual(Cursor(1, 2)), "cursor reset");
        Check(SyncPage.Merge(Cursor(3, 9), Cursor(1, 2), false)
            .SequenceEqual(Hex("0802120408011002120408031009")), "ordered merge");
        var reset = new Writer().UInt(1, unchecked((ulong)-2006L)).Child(2, new Writer().UInt(1, 0))
            .UInt(3, 0).Buffer(4, Cursor(1, 2)).Build();
        Check(new SyncPage(reset, Cursor(1, 9)).Cursor.SequenceEqual(Cursor(1, 2)), "sync reset reply");
        Reject<ServiceException>(() => new SyncPage(Hex("08f3ffffffffffffffff01"), Proto.Empty));
    }

    private static void Conversations()
    {
        var category = new Mailbox("me");
        var official = new Writer().Child(1, Sk("gh_one")).UInt(24, 8);
        var service = new Writer().Child(1, Sk("gh_two")).UInt(24, 8)
            .Child(42, new Writer().Text(2, "{\"ServiceType\":1}", 256));
        category.Apply(Page(1, Cmd(2, official), Cmd(2, service)), category.Cursor);
        Check(PeerClassifier.Classify("gh_one", category.FindContact("gh_one")) == PeerKind.Official, "official");
        Check(PeerClassifier.Classify("gh_two", category.FindContact("gh_two")) == PeerKind.Service, "service");
        Check(PeerClassifier.Classify("gh_other", null) == PeerKind.Unclassified, "missing business metadata");
        Check(PeerClassifier.Classify("gh_test@app", null) == PeerKind.MiniProgram, "mini program");
        Check(PeerClassifier.Classify("a@openim", null) == PeerKind.Enterprise, "enterprise");
        Check(PeerClassifier.Classify("a@chatroom", null) == PeerKind.Group, "group");
        Check(PeerClassifier.Classify("filehelper", null) == PeerKind.Personal, "helper");
        Check(PeerClassifier.Classify("notifymessage", null) == PeerKind.System, "system");
        category.Apply(Page(2, Cmd(2, new Writer().Child(1, Sk("gh_two")).Child(2, Sk("new"))),
            Msg("gh_two", "me", "<appmsg><title>Example</title><type>5</type><des>Summary</des></appmsg>", 23, 48, 49)),
            category.Cursor);
        Check(category.FindContact("gh_two").BusinessType == 1, "retain classification");
        var rich = category.History("gh_two").Single();
        Check(rich.Description == "Summary" && rich.Preview == "[链接] Example", "link preview");
        var post = new Writer().UInt(1, ulong.MaxValue).Text(2, "a", 4).UInt(4, 4)
            .Buffer(5, Encoding.UTF8.GetBytes("<TimelineObject><contentDesc>动态</contentDesc></TimelineObject>")).UInt(7, 2);
        var timeline = new MomentsPage("me", Ok().Child(4, post).Child(4, post)
            .Child(4, new Writer().UInt(1, 11).UInt(25, 1)).Buffer(11, new byte[] { 9 }).Build(), null);
        Check(timeline.Posts.Single().Body == "动态" && timeline.Posts[0].Likes == 2, "feed content and deduplication");
        Check(timeline.Oldest == 11 && timeline.Posts.Count == 1, "skip removed post");
        var feedNext = new Proto(MomentsPage.Request(Proto.Empty, timeline));
        Check(feedNext.UInt(3) == 11 && feedNext.Unbuffer(7).Single() == 9 && feedNext.MaybeBytes(2) == null, "feed continuation");
        var settings = new Mailbox("me");
        settings.Apply(Page(1, Msg("a", "me", "older", 1, 4), Msg("b", "me", "newer", 2, 10),
            Cmd(2, new Writer().Child(1, Sk("a")).UInt(7, uint.MaxValue).UInt(8, 0xa01)),
            Cmd(2, new Writer().Child(1, Sk("r@chatroom")).UInt(7, uint.MaxValue).UInt(8, 2).UInt(17, 0))),
            settings.Cursor);
        Check(settings.Conversations().First().Peer == "a" && settings.FindContact("a").Muted == true, "pin order and mute");
        Check(settings.FindContact("r@chatroom").Muted == true, "room notifications off");
        settings.Apply(Page(2, Cmd(2, new Writer().Child(1, Sk("r@chatroom")).UInt(17, 1)),
            Cmd(2, new Writer().Child(1, Sk("a")).UInt(7, 1).UInt(8, 0xa01))), settings.Cursor);
        Check(settings.FindContact("r@chatroom").Muted == false, "room notifications on");
        Check(settings.Conversations().First().Peer == "b" && settings.FindContact("a").Muted == false, "mask and unpin");
        var box = new Mailbox("me");
        var newer = Msg("alice", "me", "第二条", ulong.MaxValue, 20);
        var older = Msg("alice", "me", "第一条", 1, 10);
        var group = Msg("room@chatroom", "me", "alice:\nhi 😀", 1, 30);
        var page = Page(1, newer, older, group, newer, Msg("me", "bob", "sent", 2, 12));
        Check(box.Apply(page, box.Cursor).More, "continuation");
        var first = box.Conversations();
        Check(first.Count == 3 && first[0].Latest.Sender == "alice" &&
            first[0].Latest.Body == "hi 😀" && first[0].Unread == 1, "group sender and body");
        Check(first[1].Latest.ServerId == ulong.MaxValue && first[1].Unread == 2, "full ID, duplicate, out of order");
        Check(first[2].Unread == 0 && first[2].Peer == "bob", "outgoing");
        Check(box.History("alice", 1, 1).Single().Body == "第一条", "history page");
        Check(box.History("alice", search: "第二").Count == 1, "history search");
        Check(!box.Apply(page, box.Cursor).More && box.Conversations()[1].Unread == 2, "replay");
        box.MarkRead("alice", 15);
        Check(box.Conversations()[1].Unread == 1, "partial local read");
        box.Apply(Page(2, Msg("alice", "me", "late", 9, 14)), box.Cursor);
        Check(box.Conversations()[1].Unread == 1, "late arrival under read cutoff");
        box.Apply(LastPage(3, Msg("alice", "me", "old", 4, 19)), box.Cursor, false);
        Check(box.Conversations()[1].Unread == 1, "import is not live");
        var before = box.Cursor;
        Reject<InvalidDataException>(() => box.Apply(Page(4, Msg("alice", "me", "rollback", 5, 50),
            Msg("mallory", "alice", "foreign", 6, 60)), before));
        Check(box.Cursor.SequenceEqual(before) && box.History("alice").Count == 4, "atomic failure");
        Reject<InvalidOperationException>(() => box.Apply(Page(4, older), Proto.Empty));
        Reject<InvalidDataException>(() => box.Apply(Page(4, Msg("g@chatroom", "me", "missing", 6, 60)), before));
        Reject<InvalidDataException>(() => box.Apply(Page(4, Msg("alice", "me", "no id", 0, 60)), before));
        string xml = "<sysmsg type=\"revokemsg\"><revokemsg><session>alice</session>" +
            "<newmsgid>18446744073709551615</newmsgid><replacemsg>撤回</replacemsg></revokemsg></sysmsg>";
        Reject<InvalidDataException>(() => box.Apply(Page(4, Msg("bob", "me", xml, 8, 66, 10002)), before));
        box.Apply(Page(4, Msg("alice", "me", xml, 8, 66, 10002), newer), before);
        Check(box.History("alice")[0].Recalled && box.History("alice")[0].Body == "撤回" &&
            box.Conversations()[1].Unread == 0, "recall survives replay");
        var early = new Mailbox("me");
        early.Apply(Page(1, Msg("alice", "me", xml, 8, 30, 10002), newer), early.Cursor);
        Check(early.History("alice").Single().Recalled && early.Conversations()[0].Unread == 0, "recall before original");
        var pat = Msg("alice", "me", "<msg><appmsg><type>62</type><title>拍拍</title></appmsg></msg>", 17, 60, 49);
        box.Apply(Page(5, pat, Cmd(99, Sk("opaque"))), box.Cursor);
        Check(box.Conversations()[0].Unread == 0 && box.Pending.Single().Id == 99, "pat and unknown control");
        Reject<XmlException>(() => box.Apply(Page(6, Msg("alice", "me", "<!DOCTYPE a><a/>", 7, 8, 49)), box.Cursor));
        var complex = "<sysmsg>" + string.Concat(Enumerable.Repeat("<extra/>", 300)) + "</sysmsg>";
        var mixed = Page(6, Msg("alice", "me", complex, 9, 72, 10002),
            Msg("alice", "me", "<!DOCTYPE a><a/>", 10, 73, 49), Msg("alice", "me", "ok", 11, 74));
        box.Apply(mixed, box.Cursor, deferInvalid: true);
        Check(box.Pending.Count == 3 && box.History("alice").First().Body == "ok", "isolate complex notifications");
        Check(box.Cursor.SequenceEqual(Cursor(1, 6)), "cursor after isolated notifications");
    }

    private static void ReadState()
    {
        var box = new Mailbox("me");
        box.Apply(Page(1, Msg("peer", "me", "first", 999, 88), Msg("peer", "me", "second", 2, 88),
            Msg("peer", "me", "last", 3, 105)), box.Cursor);
        Check(box.History("peer")[1].Body == "second", "opaque IDs do not order messages");
        string read = "<msg><op id='1'><username>peer</username><name>lastMessage</name>" +
            "<arg><![CDATA[{\"messageSvrId\":\"18446744073709551615\",\"MsgCreateTime\":\"1700000000123\"}]]></arg></op></msg>";
        var notice = Msg("me", "peer", read, 5, 100, 51);
        box.Apply(Page(2, notice), box.Cursor);
        Check(box.Conversations().Single().Unread == 1 && box.Pending.Count == 0, "remote cutoff is envelope time");
        box.Apply(Page(3, Msg("me", "peer", read.Replace(">peer<", ">other<"), 6, 110, 51),
            Msg("peer", "me", read, 7, 110, 51)), box.Cursor);
        Check(box.Conversations().Single().Unread == 1 && box.Pending.Count == 2, "ignore foreign read notices");
        box.Apply(Page(4, Msg("me", "peer", read.Replace("id='1'", "id='2'").Replace("18446744073709551615", "0"),
            8, 110, 51)), box.Cursor);
        Check(box.Conversations().Single().Unread == 0, "entry with no server ID");
        var mark = Msg("me", "peer", "<msg><op id='13'/></msg>", 9, 120, 51);
        box.Apply(Page(5, mark), box.Cursor);
        Check(box.Conversations().Single().MarkedUnread, "manual unread");
        box.MarkRead("peer", 130);
        box.Apply(Page(6, mark), box.Cursor);
        Check(!box.Conversations().Single().MarkedUnread, "replayed mark cannot undo later read");
        var boundary = box.History("peer")[0];
        var request = new Proto(ReadControl.Encode(Proto.Empty, "me", "peer", "id", false, boundary));
        Check(request.UInt(2) == 1 && request.Child(8).Text(2) == "{\"MsgCreateTime\":\"105\",\"messageSvrId\":\"3\"}",
            "lastMessage serialization");
        Reject<ArgumentException>(() => ReadControl.Encode(Proto.Empty, "me", "other", "id", false, boundary));
    }

    private static void People()
    {
        var box = new Mailbox("me");
        var user = new Writer().Child(1, Sk("alice")).Child(2, Sk("Alice")).Child(10, Sk("私密备注"));
        box.Apply(Page(1, Cmd(2, user), Cmd(17, new Writer().Child(1, Sk("alice")).Text(30, "alias", 256))), box.Cursor);
        Check(box.Contacts("ALIAS").Single().DisplayName == "私密备注", "contact fields");
        box.Apply(Page(2, Cmd(4, new Writer().Child(1, Sk("alice")))), box.Cursor);
        Check(box.FindContact("alice") == null, "contact deletion");
        var lookup = Ok().UInt(2, 2).Child(3, user).Child(3, new Writer().Bytes(1, Proto.Empty))
            .Bytes(4, Hex("0001")).Build();
        var contacts = new ContactLookup(lookup, new[] { "alice", "bob" });
        Check(contacts.Contacts.Single().Id == "alice" && contacts.Results[1] == 1, "packed rejection");
        Reject<InvalidDataException>(() => new ContactLookup(lookup, new[] { "bob", "alice" }));
        Reject<InvalidDataException>(() => new ContactPage(Ok().UInt(4, 1).Build(), 0, 0));

        var members = new Writer().UInt(1, 2)
            .Child(2, new Writer().Text(1, "me", 256).UInt(6, 0))
            .Child(2, new Writer().Text(1, "alice", 256).Text(2, "Alice", 256).UInt(6, 0));
        var reply = Ok().Text(2, "room@chatroom", 256).UInt(3, 3).Child(4, members).Text(5, "bob", 256);
        var room = new RoomRoster("room@chatroom", reply.Build());
        Reject<InvalidDataException>(() => new RoomRoster("other@chatroom", reply.Build()));
        var ids = new[] { "alice" };
        var spans = new[] { new MentionSpan(3, 8, 0), new MentionSpan(11, 18, 0) };
        var mention = OutgoingMessage.Mention(room, "me", "😀 @old\u2005 + @again\u2005!", 1, 2, ids, false, spans);
        Check(mention.Content == "😀 @Alice\u2005 + @Alice\u2005!" &&
            mention.Source == "<msgsource><atuserlist>alice</atuserlist><alnode><fr>1</fr></alnode></msgsource>",
            "Rust inline UTF-16 mention vector");
        Reject<InvalidOperationException>(() => mention.Encode("bob"));
        Reject<InvalidOperationException>(() => OutgoingMessage.Mention(room, "me", "hi", 1, 2, new string[0], true));
        Reject<ArgumentException>(() => OutgoingMessage.Mention(room, "me", "hi", 1, 2, new[] { "alice", "alice" }));
        Reject<ArgumentException>(() => OutgoingMessage.Mention(room, "me", "😀", 1, 2, ids, false,
            new[] { new MentionSpan(1, 2, 0) }));
        var admin = new RoomRoster(room.Id, reply.UInt(8, 2).Child(9, Sk("me")).Build());
        var all = OutgoingMessage.Mention(admin, "me", "hi", 1, 2, new string[0], true);
        Check(all.Content == "@all\u2005hi" && all.Source.Contains("notify@all"), "administrator");
    }

    private class Fake : IAccountTransport
    {
        public string Account => "me";
        public string DeviceType => "test";
        internal byte[] Device = Proto.Empty;
        public byte[] CreateBaseRequest() => Device;
        internal Func<int, string, byte[], byte[]> Respond;
        public Task<byte[]> ExchangeAsync(int operation, string path, byte[] request, CancellationToken token)
            => Task.FromResult(Respond(operation, path, request));
    }

    internal const string DemoRoom = "demo@chatroom";
    internal static ICdnTransport DemoCdn() => new LoopCdn();
    internal static int DemoSubmissions, DemoStickers, DemoCards, RejectPhoto = 0;
    internal static readonly System.Collections.Generic.List<string> DemoHashes =
        new System.Collections.Generic.List<string>();

    internal static AccountClient Demo()
    {
        var fake = new Fake { Device = new Writer().UInt(2,71).UInt(4,42).Text(5,"test",80).Build() };
        fake.Respond = (op, path, request) =>
        {
            var p = new Proto(request);
            if (op == 400) return new Writer().UInt(1, 0).Build();
            if (op == 411 || op == 412 || op == 521 || op == 697) return DemoStickerRead(op, p);
            if (op == 182)
            {
                var id = p.Child(3).Text(1);
                if (id == "sun")
                    return Ok().UInt(2,1).Child(3,PublicCardRecord("向日葵",1)).Build();
                if (id == DemoRoom)
                    return Ok().UInt(2, 1).Child(3, new Writer().Child(1, Sk(id)).Child(2, Sk("周末骑行小组"))
                        .UInt(7, uint.MaxValue).UInt(8, 0x802).UInt(17, 0)).Build();
                return Ok().UInt(2, 1).Child(3, SettingsRecord(id, 1)).Build();
            }
            if (op == 302) return Ok().Child(2, new Writer().Child(2, Sk("me")).Child(3, Sk("测试用户"))).Build();
            if (op == 211 || op == 212)
            {
                bool album = op == 212;
                var author = album ? p.Text(3) : "alice";
                if (p.UInt(album ? 4 : 3) > 0) return Ok().Build();
                return Ok().Child(4, DemoPost(author, 49, 3)).Child(4, DemoPost(author, 37, 1)).Build();
            }
            if (op == 379)
                return Ok().Child(2, new Writer().UInt(1,10).UInt(2,71).Child(6,Sk("8.8.8.8")).Buffer(8,Hex("abcdef"))).Build();
            if (op == 522)
            {
                var item = p.Child(2);
                if (item.UInt(3) != 42 || item.SkString(1) != "alice" ||
                    item.Text(2).Contains("私有") || !item.Text(2).Contains("向日葵"))
                    throw new Exception("unexpected type-42 card");
                return Ok().UInt(2, 1).Child(3, new Writer().UInt(1,0).Child(2,Sk("alice")).UInt(3,0)
                    .UInt(4,item.UInt(5)).UInt(5,0).UInt(6,0).UInt(7,0).UInt(8,(uint)(9900 + ++DemoCards))).Build();
            }
            if (op == 175)
            {
                var item = p.Child(3);
                if (item.Text(6) != "alice" || item.UInt(5) != 2 || item.Unbuffer(4).Length != 0)
                    throw new Exception("unexpected sticker attempt");
                var receipt = new Writer().UInt(1, 0).UInt(2, item.UInt(3)).UInt(3, item.UInt(3)).Text(4, item.Text(1),32)
                    .UInt(5, 0).UInt(6, (uint)(9800 + ++DemoStickers));
                return Ok().UInt(2,1).Child(3, receipt).Build();
            }
            if (op == 110)
            {
                if (p.SkString(4) != "alice") throw new Exception("Unexpected destination");
                int num = ++DemoSubmissions;
                DemoHashes.Add(p.Text(27));
                return Ok().UInt(2,0).Child(3,Sk(p.SkString(2))).Child(4,Sk("me"))
                    .Child(5,Sk(num == RejectPhoto ? "different" : "alice")).UInt(6,0).UInt(7,0)
                    .UInt(8,0).UInt(9,0).UInt(10,(uint)(9300 + num)).Build();
            }
            if (op != 551 || !path.EndsWith("/getchatroommemberdetail") ||
                p.Text(2) != DemoRoom || p.UInt(3) != 0) throw new Exception("unexpected room request");
            var members = new Writer().UInt(1, 4)
                .Child(2, new Writer().Text(1, "me", 256).UInt(6, 0))
                .Child(2, new Writer().Text(1, "wxid_guest", 256).Text(2, "小林", 256).Text(3, "林同学", 256).UInt(6, 0))
                .Child(2, new Writer().Text(1, "alice", 256).Text(2, "Alice", 256).Text(3, "群里小艾", 256).UInt(6, 0))
                .Child(2, new Writer().Text(1, "bo", 256).Text(2, "阿波", 256).Text(3, "  ", 256).UInt(6, 0));
            return Ok().Text(2, DemoRoom, 256).UInt(3, 1).Child(4, members).Build();
        };
        var client = new AccountClient(fake);
        uint t = (uint)DateTimeOffset.Now.ToUnixTimeSeconds();
        client.Mail.Apply(Page(1,
            Cmd(2, new Writer().Child(1, Sk(DemoRoom)).Child(2, Sk("周末骑行小组")).UInt(7, 0x800).UInt(8, 0x800).UInt(17, 0)),
            Cmd(2, new Writer().Child(1, Sk("alice")).Child(2, Sk("Alice")).Child(10, Sk("小艾"))),
            Cmd(2, new Writer().Child(1, Sk("sun")).Child(2, Sk("向日葵"))),
            Msg("sun", "me", "下次再聊！", 1, t - 84000),
            Msg("alice", "me", "照片整理好啦", 2, t - 3500),
            Msg(DemoRoom, "me", "alice:\n明天几点出发？", 3, t - 690),
            Msg("me", DemoRoom, "九点在公园南门见吧", 4, t - 660),
            Msg(DemoRoom, "me", "bo:\n好呀！", 5, t - 620),
            Msg(DemoRoom, "me", "wxid_guest:\n天气不错，我们沿河骑一圈，记得带水和头盔。", 6, t - 2)),
            client.Mail.Cursor);
        return client;
    }

    private static async Task RoomNames()
    {
        var client = Demo();
        var box = client.Mail;
        var history = box.History(DemoRoom);
        Check(box.SenderName(history[0]) == "群成员" && !box.Summary(history[0]).Contains("wxid_"), "no ID flash");
        Check(box.PeerName(DemoRoom) == "周末骑行小组", "group title independent of members");
        var room = await client.RoomAsync(DemoRoom);
        Check(box.SenderName(history[0]) == "林同学", "non-friend room alias arrives late");
        Check(box.Summary(history[0]) == "林同学：" + history[0].Preview, "same name in thread");
        Check(box.SenderName(history[1]) == "阿波", "blank room alias falls back to nickname");
        Check(box.SenderName(history[2]) == "我" && box.Summary(history[2]) == history[2].Body, "own messages");
        Check(box.SenderName(history[3]) == "小艾", "remark precedes room alias");
        Check(box.FindContact("wxid_guest") == null && box.FindRoom(DemoRoom) == room, "no global alias leak");
        var other = "other@chatroom";
        box.Apply(Page(2, Msg(other, "me", "wxid_guest:\nhi", 7, 300),
            Msg(other, "me", "系统提示", 8, 301, 10000)), box.Cursor);
        var second = box.History(other);
        Check(box.Summary(second[0]) == "系统提示" && box.SenderName(second[1]) == "群成员", "system and separate room");
        box.CacheRoom(new RoomRoster(other, Ok().UInt(3, 2).Child(4, new Writer().Child(2,
            new Writer().Text(1, "wxid_guest", 256).Text(2, "小林", 256).Text(3, "林老师", 256).UInt(6, 0))).Build()));
        Check(box.SenderName(second[1]) == "林老师" && box.SenderName(history[0]) == "林同学", "distinct aliases");
        Check(box.PeerName(other) == "林老师", "unnamed group title");
        box.Apply(Page(3, Cmd(2, new Writer().Child(1, Sk("wxid_guest")).Child(10, Sk("邻居")))), box.Cursor);
        Check(box.SenderName(history[0]) == "邻居", "late contact remark");
        box.Apply(Page(4, Cmd(4, new Writer().Child(1, Sk("wxid_guest"))), Cmd(4, new Writer().Child(1, Sk(other)))), box.Cursor);
        Check(box.SenderName(second[1]) == "群成员" && box.SenderName(history[0]) == "林同学", "deleted room invalidation");
        Check(new Mailbox("else").FindRoom(DemoRoom) == null, "account isolation");
    }

    private static async Task Client()
    {
        var fake = new Fake();
        var client = new AccountClient(fake);
        var sent = OutgoingMessage.Text("alice", "hi", 10, 20);
        var item = new Writer().UInt(1, 0).Child(2, Sk("alice")).UInt(3, 0).UInt(4, 20)
            .UInt(5, 0).UInt(6, 0).UInt(7, 0).UInt(8, 42);
        fake.Respond = (op, path, request) =>
        {
            Check(op == 522 && path.EndsWith("/newsendmsg") && new Proto(request).Child(2).UInt(5) == 20, "send RPC");
            return Ok().UInt(2, 1).Child(3, item).Build();
        };
        Check((await client.SendAsync(sent)).Accepted, "accepted receipt");
        var wrong = OutgoingMessage.Text("bob", "hi", 10, 20);
        Check(!(await client.SendAsync(wrong)).Accepted && client.Mail.History("bob").Count == 0, "wrong destination");
        var mismatch = new SendReceipt(Ok().UInt(2, 1).Child(3, item).Build(), OutgoingMessage.Text("alice", "hi", 10, 21));
        Check(!mismatch.Accepted, "wrong client ID");
        fake.Respond = (op, path, request) =>
        {
            Check(op == 138 && new Proto(request).Unbuffer(3).SequenceEqual(new byte[] { 0 }), "initial sync cursor");
            return Page(2, Msg("me", "alice", "hi", 42, 11));
        };
        await client.SyncAsync();
        Check(client.Mail.History("alice").Single().CreatedAt == 11, "server echo reconciled");
        fake.Respond = (op, path, request) => Ok().UInt(2, 30).UInt(3, 7).Build();
        Check((await client.HeartbeatAsync(100)).NextInterval == 30, "heartbeat");
        fake.Respond = (op, path, request) => Ok().UInt(2, 4).UInt(4, 1).Text(5, "alice", 256).Build();
        Check((await client.ContactPageAsync()).Ids.Single() == "alice", "contact bootstrap");
        fake.Respond = (op, path, request) => Ok().UInt(2, 1).Child(3, new Writer().Child(1, Sk("alice"))).Build();
        await client.ContactsAsync(new[] { "alice" });
        Check(client.Mail.FindContact("alice").Id == "alice", "contact lookup");
        fake.Respond = (op, path, request) => Ok().UInt(3, 5).Child(4, new Writer().UInt(1, 0)).Build();
        Check((await client.RoomAsync("r@chatroom")).Version == 5, "room roster");
        fake.Respond = (op, path, request) =>
        {
            Check(op == 251 && path.EndsWith("/statusnotify") && new Proto(request).UInt(2) == 13, "status RPC");
            return Ok().Build();
        };
        Check(await client.NotifyReadStateAsync("alice", "mark1", true) == 0, "manual mark receipt");
    }

    private sealed class LoginFake : ILoginTransport
    {
        internal byte[] Key = Enumerable.Range(0, 16).Select(n => (byte)n).ToArray();
        internal Writer Next;
        internal int Polls;
        internal byte[] Approved;
        public byte[] CreateLoginBaseRequest() => Proto.Empty;

        internal byte[] Qr()
        {
            var png = new byte[33];
            Hex("89504e470d0a1a0a0000000d494844520000004000000040").CopyTo(png, 0);
            return Ok().Buffer(2, png).Bytes(3, Hex("010203")).UInt(4, 0).Buffer(5, Key).Build();
        }

        public Task<byte[]> ExchangeAsync(int op, string path, byte[] request, CancellationToken token)
        {
            var p = new Proto(request);
            Check(p.Unbuffer(2).Length == 16, "QR nonce");
            if (op == 502)
            {
                Check(p.Text(4) == "test" && path.EndsWith("/getloginqrcode"), "QR request");
                return Task.FromResult(Qr());
            }
            Polls++;
            Check(op == 503 && path.EndsWith("/checkloginqrcode") &&
                p.Bytes(3).SequenceEqual(Hex("010203")), "QR poll");
            if (Next == null) return Task.FromResult(Ok().Build());
            using (var aes = Aes.Create())
            using (var enc = aes.CreateEncryptor(Key, Key))
            {
                var bytes = Next.Build();
                var cipher = enc.TransformFinalBlock(bytes, 0, bytes.Length);
                return Task.FromResult(Ok().Child(3, new Writer().Buffer(1, cipher).UInt(2, 0)).Build());
            }
        }

        public Task<IAccountTransport> AuthenticateAsync(byte[] a, byte[] b, CancellationToken token)
        {
            Check(a.SequenceEqual(Hex("0102")) && b.SequenceEqual(Hex("0304")), "approval sections");
            Approved = a;
            return Task.FromResult<IAccountTransport>(new Fake());
        }
    }

    private static void Login()
    {
        long now = 1000000;
        var transport = new LoginFake();
        using (var login = QrLogin.StartAsync(transport, "test").GetAwaiter().GetResult())
        {
            Check(login.Width == 64 && login.Height == 64 && login.Status == LoginStatus.Pending, "QR header");
            Reject<InvalidOperationException>(() => login.CompleteAsync().GetAwaiter().GetResult());
            Check(login.PollAsync().GetAwaiter().GetResult() == LoginStatus.Pending, "no notification");
        }
        using (var login = new QrLogin(transport, transport.Qr(), () => now))
        {
            int calls = transport.Polls;
            now += 240000;
            Check(login.PollAsync().GetAwaiter().GetResult() == LoginStatus.Expired && calls == transport.Polls,
                "unscanned 240-second timeout");
        }
        using (var login = new QrLogin(transport, transport.Qr(), () => now))
        {
            transport.Next = new Writer().UInt(2, 1);
            Check(login.PollAsync().GetAwaiter().GetResult() == LoginStatus.Scanned, "scanned");
            now += 240000;
            transport.Next = new Writer().UInt(2, 0);
            Check(login.PollAsync().GetAwaiter().GetResult() == LoginStatus.Scanned, "scanned does not regress");
            transport.Next = new Writer().UInt(2, 2).Buffer(17, new Writer().UInt(1, 11).Build());
            Reject<NotSupportedException>(() => login.PollAsync().GetAwaiter().GetResult());
            Check(login.Status == LoginStatus.Scanned, "challenge is not approval");
            transport.Next = new Writer().UInt(2, 2);
            Reject<InvalidDataException>(() => login.PollAsync().GetAwaiter().GetResult());
            transport.Next.Bytes(3, Hex("0102")).Bytes(4, Hex("0304"));
            Check(login.PollAsync().GetAwaiter().GetResult() == LoginStatus.Approved, "approved");
            var account = login.CompleteAsync().GetAwaiter().GetResult();
            Check(login.Status == LoginStatus.Completed && account.Mail.Account == "me" &&
                transport.Approved.All(b => b == 0), "completion clears sensitive state");
            Reject<InvalidOperationException>(() => login.CompleteAsync().GetAwaiter().GetResult());
        }
        using (var login = new QrLogin(transport, transport.Qr(), () => now))
        {
            transport.Next = new Writer().UInt(2, 1);
            login.PollAsync().GetAwaiter().GetResult();
            now += 900000;
            Check(login.PollAsync().GetAwaiter().GetResult() == LoginStatus.Expired, "hard login deadline");
        }
        using (var login = new QrLogin(transport, transport.Qr(), () => now))
        {
            transport.Next = new Writer().UInt(2, 99);
            Check(login.PollAsync().GetAwaiter().GetResult() == LoginStatus.Rejected, "unknown status rejected");
        }
    }

#if !WINDOWS_UWP
    public static void Main() => Console.WriteLine(Run());
#endif

    internal static string Run()
    {
        Check(WeChat.Protocol.Notice.Compute("00000000000000000000000000000000") == 1661168143, "notice zero");
        Check(WeChat.Protocol.Notice.Compute("ffffffffffffffffffffffffffffffff") == 1667433512, "notice f");
        Check(WeChat.Protocol.Notice.Compute("0123456789abcdef0123456789abcdef") == 1663058469, "notice mixed");
#if WINDOWS_UWP
        ProtocolChecks();
#endif
        Vectors();
        Conversations();
        BackgroundChecks();
        People();
        RoomNames().GetAwaiter().GetResult();
        Transfers().GetAwaiter().GetResult();
        HistoryChecks().GetAwaiter().GetResult();
        SettingsChecks().GetAwaiter().GetResult();
        FriendChecks().GetAwaiter().GetResult();
        ContactCardChecks().GetAwaiter().GetResult();
        StickerChecks().GetAwaiter().GetResult();
        OnlineStickerChecks().GetAwaiter().GetResult();
        MomentChecks().GetAwaiter().GetResult();
        ApiChecks().GetAwaiter().GetResult();
        ReplyChecks().GetAwaiter().GetResult();
        MetadataChecks().GetAwaiter().GetResult();
        ReadState();
        Login();
        Client().GetAwaiter().GetResult();
        return "PASS: " + checks + " checks";
    }
}
