using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace WeChat.Core
{
    // The transport owns the authenticated session and framing. The byte arrays
    // passed here are business payloads, never complete network packets.
    public interface IAccountTransport
    {
        string Account { get; }
        string DeviceType { get; }
        byte[] CreateBaseRequest();
        Task<byte[]> ExchangeAsync(int operation, string path, byte[] request, CancellationToken cancellation);
    }

    // Short-lived wire evidence for the exact decode. Never persisted in Mailbox.
    internal sealed class MetadataReply<T>
    {
        internal readonly byte[] Raw;
        internal readonly T Value;
        internal MetadataReply(byte[] raw, T value) { Raw = raw; Value = value; }
    }

    public sealed class Heartbeat
    {
        public uint NextInterval { get; }
        public uint Selector { get; }
        internal Heartbeat(byte[] raw)
        {
            var p = new Proto(raw);
            p.CheckStatus();
            NextInterval = p.UInt32(2);
            Selector = p.UInt32(3);
        }
    }

    public sealed partial class AccountClient
    {
        private readonly IAccountTransport transport;
        private readonly SemaphoreSlim syncGate = new SemaphoreSlim(1, 1);
        public Mailbox Mail { get; }

        public AccountClient(IAccountTransport transport, Mailbox history = null)
        {
            this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
            if (history != null && history.Account != transport.Account) throw new ArgumentException("Wrong account");
            Mail = history ?? new Mailbox(transport.Account);
        }

        private async Task<byte[]> Call(int operation, string name, byte[] payload, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (transport.Account != Mail.Account) throw new InvalidOperationException("Account changed");
            var path = name.StartsWith("/cgi-bin/", StringComparison.Ordinal) ? name : "/cgi-bin/micromsg-bin/" + name;
            var reply = await transport.ExchangeAsync(operation, path, payload, token)
                .ConfigureAwait(false);
            if (transport.Account != Mail.Account) throw new InvalidOperationException("Account changed during exchange");
            return reply;
        }

        private Writer Request() => new Writer().Bytes(1, transport.CreateBaseRequest());

        private async Task<Proto> Exchange(int operation, string name, Writer request, CancellationToken ct)
        {
            var response = new Proto(await Call(operation, name, request.Build(), ct).ConfigureAwait(false));
            response.CheckStatus();
            return response;
        }

        public async Task<SyncPage> SyncAsync(uint scene = 6, bool live = true,
            CancellationToken token = default(CancellationToken))
        {
            await syncGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var previous = Mail.Cursor;
                var request = SyncPage.Request(previous, transport.DeviceType, scene);
                var raw = await Call(138, "newsync", request, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return Mail.Apply(raw, previous, live && previous.Length != 0, deferInvalid: true);
            }
            finally { syncGate.Release(); }
        }

        // Read the server's available window independently. Receiving an old page
        // cannot rewind live cursors, undo newer settings, or count old messages as new.
        internal async Task<SyncPage> CatchUpAsync(byte[] previous, CancellationToken token)
        {
            await syncGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var request = SyncPage.Request(previous, transport.DeviceType, 7);
                var raw = await Call(138, "newsync", request, token).ConfigureAwait(false);
                return Mail.ApplyPage(raw, previous, false, true, true);
            }
            finally { syncGate.Release(); }
        }

        public async Task<MomentsPage> MomentsAsync(MomentsPage previous, CancellationToken token)
        {
            if (previous != null && (previous.Owner != Mail.Account || previous.Album != null || previous.Oldest == 0))
                throw new ArgumentException("Invalid feed continuation");
            var request = MomentsPage.Request(transport.CreateBaseRequest(), previous);
            var raw = await Call(211, "mmsnstimeline", request, token).ConfigureAwait(false);
            return new MomentsPage(Mail.Account, raw, previous);
        }

        public async Task<Heartbeat> HeartbeatAsync(uint time, CancellationToken token = default(CancellationToken))
        {
            var request = new Writer().Bytes(1, transport.CreateBaseRequest()).UInt(2, time).Buffer(3, Mail.Cursor);
            return new Heartbeat(await Call(518, "heartbeat", request.Build(), token).ConfigureAwait(false));
        }

        public async Task<SendReceipt> SendAsync(OutgoingMessage message,
            CancellationToken token = default(CancellationToken))
        {
            // Never retry an ambiguous submission automatically.
            var raw = await Call(522, "newsendmsg", message.Encode(Mail.Account), token).ConfigureAwait(false);
            var result = new SendReceipt(raw, message);
            Mail.RecordSend(message, result);
            return result;
        }

        // Explicit one-shot notification. Local read state is independent of whether this succeeds.
        public async Task<int> NotifyReadStateAsync(string peer, string clientId, bool unread,
            ChatMessage through = null, CancellationToken token = default(CancellationToken))
        {
            var request = ReadControl.Encode(transport.CreateBaseRequest(), Mail.Account, peer, clientId, unread, through);
            if (peer.EndsWith("@weclaw", StringComparison.Ordinal))
                return await BotReadAsync(peer, clientId, unread, request, token).ConfigureAwait(false);
            var reply = await Call(251, "statusnotify", request, token).ConfigureAwait(false);
            var status = new Proto(reply).Child(1).UInt(1);
            int code = unchecked((int)status);
            Proto.Require(status <= uint.MaxValue || unchecked((ulong)(long)code) == status, "Invalid read status");
            return code;
        }

        // Contact metadata has its own cursor. The message cursor below is context
        // for the request and must never be replaced with the contact position.
        internal async Task<SyncPage> SyncContactsAsync(bool nextPage, CancellationToken ct, bool restart = false)
        {
            await syncGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                byte[] previous = Mail.ContactCursor, messages = Mail.Cursor;
                Proto.Require(!restart || !nextPage, "只能从第一页刷新联系人");
                byte[] position = restart ? Proto.Empty : previous;
                Proto.Require(position.Length != 0 || messages.Length != 0, "正在等待消息同步");
                var request = new Writer().Bytes(1, transport.CreateBaseRequest()).UInt(2, nextPage ? 4u : 7u)
                    .UInt(3, 0).Bytes(4, position).Bytes(5, messages).Build();
                var raw = await Call(8674, "contactsync", request, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return Mail.ApplyPage(raw, previous, false, true, false, true, position);
            }
            finally { syncGate.Release(); }
        }

        public async Task<ContactPage> ContactPageAsync(uint contactSequence = 0, uint roomSequence = 0,
            CancellationToken token = default(CancellationToken))
        {
            return (await ContactPageReceiptAsync(contactSequence, roomSequence, token).ConfigureAwait(false)).Value;
        }

        internal async Task<MetadataReply<ContactPage>> ContactPageReceiptAsync(uint contactSequence, uint roomSequence,
            CancellationToken token)
        {
            var request = new Writer().Text(1, Mail.Account, 256).UInt(2, contactSequence).UInt(3, roomSequence);
            var raw = await Call(851, "initcontact", request.Build(), token).ConfigureAwait(false);
            return new MetadataReply<ContactPage>(raw, new ContactPage(raw, contactSequence, roomSequence));
        }

        public async Task<ContactLookup> ContactsAsync(string[] ids, CancellationToken token = default(CancellationToken))
        {
            var requested = ids == null ? null : (string[])ids.Clone();
            var result = (await ContactsReceiptAsync(requested, token).ConfigureAwait(false)).Value;
            token.ThrowIfCancellationRequested();
            foreach (var contact in result.Contacts)
                if (result.Results.Count == 0 || result.Results[Array.IndexOf(requested, contact.Id)] == 0)
                    Mail.UpdateContact(contact);
            return result;
        }

        internal async Task<MetadataReply<ContactLookup>> ContactsReceiptAsync(string[] ids, CancellationToken token)
        {
            var requested = ids == null ? null : (string[])ids.Clone();
            var raw = await ContactsRawAsync(requested, token).ConfigureAwait(false);
            return new MetadataReply<ContactLookup>(raw, new ContactLookup(raw, requested));
        }

        internal Task<byte[]> ContactsRawAsync(string[] ids, CancellationToken token)
        {
            if (ids == null || ids.Length < 1 || ids.Length > 2 || ids.Distinct().Count() != ids.Length)
                throw new ArgumentException("Expected one or two distinct IDs");
            var requested = (string[])ids.Clone();
            var request = new Writer().Bytes(1, transport.CreateBaseRequest()).UInt(2, (ulong)requested.Length);
            foreach (var id in requested) request.Child(3, new Writer().Text(1, Proto.Identity(id, 256), 256));
            var data = request.UInt(4, 0).UInt(6, 0).Build();
            return Call(182, "getcontact", data, token);
        }

        public async Task<RoomRoster> RoomAsync(string id, RoomRoster previous = null,
            CancellationToken token = default(CancellationToken))
        {
            var room = (await RoomReceiptAsync(id, previous, token).ConfigureAwait(false)).Value;
            token.ThrowIfCancellationRequested();
            if (previous == null) Mail.CacheRoom(room);
            return room;
        }

        internal async Task<MetadataReply<RoomRoster>> RoomReceiptAsync(string id, RoomRoster previous,
            CancellationToken token)
        {
            if (previous != null && previous.Id != id) throw new ArgumentException("Invalid room");
            var raw = await RoomRawAsync(id, previous?.Version ?? 0, token).ConfigureAwait(false);
            return new MetadataReply<RoomRoster>(raw, new RoomRoster(id, raw, previous));
        }

        internal Task<byte[]> RoomRawAsync(string id, uint version, CancellationToken token)
        {
            if (!Proto.Identity(id, 256).EndsWith("@chatroom", StringComparison.Ordinal)) throw new ArgumentException("Invalid room");
            var request = new Writer().Bytes(1, transport.CreateBaseRequest())
                .Text(2, id, 256).UInt(3, version);
            return Call(551, "getchatroommemberdetail", request.Build(), token);
        }
    }
}
