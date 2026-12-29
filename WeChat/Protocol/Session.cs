using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using WeChat.Core;
using static WeChat.Core.Proto;
using static WeChat.Protocol.Wire;

namespace WeChat.Protocol
{
    internal sealed partial class Session : ILoginTransport, IAccountTransport, IDisposable
    {
        internal const int Version = -227271398;
        internal const string Name = "WeChat for UWP";
        public string DeviceType => "UnifiedPCLinux x86_64";
        public string Account { get; private set; }
        private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        private readonly byte[] device;
        private byte[] cookie = Empty, requestKey = Empty, responseKey = Empty, origin = Empty;
        private string longHost = ServerConnection.LongHost, shortHost = ServerConnection.ShortHost;
        private int certificate;
        private uint uin;
        private bool disposed;

        internal Session()
        {
            var settings = ApplicationData.Current.LocalSettings.Values;
            var id = settings["device"] as string;
            if (id == null || id.Length != 16)
            {
                id = "l" + Hex(RandomBytes(8)).Substring(0, 15);
                settings["device"] = id;
            }
            device = Text(id);
        }
        private byte[] Base(uint user, uint task) => new Writer().Bytes(1, B(0)).UInt(2, user)
            .Bytes(3, device).UInt(4, unchecked((ulong)(long)Version)).Text(5, DeviceType, 1024).UInt(6, task).Build();
        public byte[] CreateLoginBaseRequest() => Base(0, 0);
        public byte[] CreateBaseRequest() => Base(uin, 0);

        public async Task<byte[]> ExchangeAsync(int operation, string path, byte[] request, CancellationToken token)
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (disposed) throw new ObjectDisposedException(nameof(Session));
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(50));
                    try
                    {
                        if (operation == 763 && Account != null)
                            return await Login(operation, path, request, timeout.Token).ConfigureAwait(false);
                        if (Account == null)
                        {
                            Require(operation == 502 || operation == 503 || operation == 252, "Login required");
                            return await Login(operation, path, request, timeout.Token).ConfigureAwait(false);
                        }
                        return await Authenticated(operation, path, request, timeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    { throw new TimeoutException("服务器响应超时"); }
                    catch (Exception error)
                    {
                        TraceLog.Write("cgi=" + operation + " error=" + error.GetType().Name);
                        throw;
                    }
                }
            }
            finally { gate.Release(); }
        }

        private async Task<byte[]> Login(int op, string path, byte[] plain, CancellationToken ct)
        {
            bool redirected = false, switched = false;
            while (true)
            {
                var tls = new Mmtls();
                await tls.Connect(longHost, ct);
                if (certificate == 0 || (op == 252 || op == 763) && !switched)
                {
                    Require(tls.Region == 1 || tls.Region == 2, "Unknown certificate region");
                    certificate = tls.Region == 2 ? 50005 : certificate == 10001 ? 10001 : 10014;
                }
                var hybrid = new Hybrid(certificate, plain, op == 763 ? autoKey : null);
                var packet = Business.Pack(op, cookie, plain, hybrid.Request, 12, certificate, 0, plain.Length);
                var reply = new Business(await tls.Exchange(shortHost, path, packet, ct));
                int status = reply.Status;
                byte[] data = null;
                if (status == 0)
                {
                    reply.Check(op, 12);
                    data = hybrid.Decode(reply.Payload);
                    status = new Proto(data).Child(1).Int32(1);
                }
                TraceLog.Write("cgi=" + op + " envelope=" + reply.Status + " status=" + status + " bytes=" + (data?.Length ?? 0));
                if (reply.Cookie.Length > 0) Replace(ref cookie, reply.Cookie);
                if (status == -305 && !switched && certificate != 50005)
                {
                    switched = true;
                    certificate = certificate == 10014 ? 10001 : 10014;
                    continue;
                }
                if (status == -301 && data != null && (op == 252 || op == 763) && !redirected)
                {
                    var map = new Proto(data).Child(5).Child(1).Items(2).Select(x => new Proto(x)).ToList();
                    longHost = map.Single(x => x.Text(1) == ServerConnection.LongHost).Text(2);
                    shortHost = map.Single(x => x.Text(1) == ServerConnection.ShortHost).Text(2);
                    if (reply.Cookie.Length == 0) Replace(ref cookie, Empty);
                    redirected = true;
                    switched = false;
                    certificate = 0;
                    continue;
                }
                if (status != 0) throw new ServiceException(status);
                return data;
            }
        }

        public async Task<IAccountTransport> AuthenticateAsync(byte[] a, byte[] b, CancellationToken token)
        {
            Require(Account == null, "Already logged in");
            var inner = new ExchangeKey(true);
            var rsa = new Writer().Buffer(1, RandomBytes(16))
                .Child(2, new Writer().UInt(1, 713).Buffer(2, inner.Point)).Bytes(3, a).Bytes(4, b).Bytes(5, Empty);
            var wt = new Writer().Bytes(1, Empty).Buffer(4, B(0));
            var aes = new Writer().Bytes(1, Base(0, 1)).Child(2, new Writer().Child(2, wt))
                .UInt(5, 0).Text(8, Name, 255).Text(9, DeviceType, 1024).Bytes(11, Empty)
                .UInt(13, 1000).Text(19, "0", 1).UInt(22, 2);
            var request = new Writer().Child(1, rsa).Child(2, aes).Build();
            byte[] raw = null;
            try
            {
                raw = await ExchangeAsync(252, "/cgi-bin/micromsg-bin/secmanualauth", request, token).ConfigureAwait(false);
                ReadAccount(inner, raw);
                return this;
            }
            finally
            {
                Array.Clear(request, 0, request.Length);
                if (raw != null) Array.Clear(raw, 0, raw.Length);
            }
        }

        private void ReadAccount(ExchangeKey inner, byte[] raw)
        {
            var reply = new Proto(raw);
            reply.CheckStatus();
            var mask = reply.UInt32(2);
            if ((mask & 2) != 0) reply.Bytes(4);
            if ((mask & 4) != 0) reply.Bytes(5);
            string name = reply.MaybeBytes(4) == null ? null : reply.Child(4).Text(1);
            Require(Account == null || name == null || name == Account, "Account changed during renewal");
            if ((mask & 1) != 0)
            {
                var auth = reply.Child(3);
                Require(uin == 0 || uin == auth.UInt32(1), "User changed during renewal");
                uin = auth.UInt32(1);
                Require(uin != 0, "Invalid user");
                var session = auth.Unbuffer(3);
                if (((auth.Optional(19) ?? 0) & 4) != 0)
                {
                    var curve = auth.Child(2);
                    Require(curve.UInt(1) == 713, "Invalid account curve");
                    session = Cbc(false, Md5(inner.Derive(curve.Unbuffer(2))), session);
                }
                Replace(ref origin, session);
                Replace(ref requestKey, auth.MaybeBytes(23) == null ? Empty : auth.Unbuffer(23));
                Replace(ref responseKey, auth.MaybeBytes(24) == null ? Empty : auth.Unbuffer(24));
                Replace(ref autoKey, auth.MaybeBytes(4) == null ? Empty : auth.Unbuffer(4));
                Replace(ref keyInfo, auth.MaybeBytes(10) == null ? Empty : auth.Unbuffer(10));
            }
            Account = Identity(name ?? Account);
            Validate();
        }

        private async Task<byte[]> Authenticated(int op, string path, byte[] plain, CancellationToken ct)
        {
            var tls = new Mmtls();
            await tls.Connect(longHost, ct);
            int mode = requestKey.Length == 24 ? 13 : 5;
            var body = mode == 5 ? Zip(plain) : plain;
            if (body.Length >= plain.Length) body = plain;
            var encrypted = mode == 13 ? Seal(requestKey, Empty, body) : Cbc(true, origin, body);
            var packet = Business.Pack(op, cookie, plain, encrypted, mode, 0, uin, body.Length);
            var reply = new Business(await tls.Exchange(shortHost, path, packet, ct));
            TraceLog.Write("cgi=" + op + " envelope=" + reply.Status + " mode=" + reply.Mode + " bytes=" + reply.Original);
            reply.Check(op, mode);
            var result = mode == 13 ? Open(responseKey, Empty, reply.Payload) : Cbc(false, origin, reply.Payload);
            Require((ulong)result.Length == reply.Body && (reply.Compression == 1 || reply.Compression == 2),
                "Invalid reply body");
            if (reply.Compression == 1) result = Unzip(result);
            Require((ulong)result.Length == reply.Original, "Invalid reply length");
#if DEBUG
            var fields = new Proto(result);
            TraceLog.Write("cgi=" + op + " status=" + (op == 138 || op == 400 || op == 681 ? fields.Int32(1) :
                fields.Child(op == 127 ? 10 : op == 128 ? 9 : 1).Int32(1)));
#endif
            if (reply.Cookie.Length > 0 && !cookie.SequenceEqual(reply.Cookie))
            {
                Replace(ref cookie, reply.Cookie);
                if (remember) await Remember();
            }
            return result;
        }
        private static void Replace(ref byte[] previous, byte[] value)
        {
            Array.Clear(previous, 0, previous.Length);
            previous = value;
        }
        public void Dispose()
        {
            disposed = true;
            Replace(ref cookie, Empty);
            Replace(ref requestKey, Empty);
            Replace(ref responseKey, Empty);
            Replace(ref origin, Empty);
            Replace(ref autoKey, Empty);
            Replace(ref keyInfo, Empty);
        }
    }
}
