using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace WeChat.Core
{
    // One instance per attempt. The transport owns the cookie, certificate
    // selection and authenticated handshake, not the page showing the QR.
    public interface ILoginTransport
    {
        byte[] CreateLoginBaseRequest();
        Task<byte[]> ExchangeAsync(int operation, string path, byte[] request, CancellationToken token);
        Task<IAccountTransport> AuthenticateAsync(byte[] section3, byte[] section4, CancellationToken token);
    }

    public enum LoginStatus { Pending, Scanned, Approved, Expired, Cancelled, Rejected, Completed }

    public sealed class QrLogin : IDisposable
    {
        private readonly ILoginTransport transport;
        private readonly Func<long> clock;
        private readonly long created;
        private readonly byte[] identifier, key = new byte[16];
        private byte[] section3, section4;
        private int busy;
        private bool disposed;
        public LoginStatus Status { get; private set; }
        public byte[] Image { get; }
        public int Width { get; }
        public int Height { get; }

        private static byte[] Nonce()
        {
            var data = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(data);
            return data;
        }

        public static async Task<QrLogin> StartAsync(ILoginTransport transport, string name,
            CancellationToken token = default(CancellationToken))
        {
            token.ThrowIfCancellationRequested();
            var request = new Writer().Bytes(1, transport.CreateLoginBaseRequest())
                .Buffer(2, Nonce()).UInt(3, 0).Text(4, name, 255);
            var raw = await transport.ExchangeAsync(502, "/cgi-bin/micromsg-bin/getloginqrcode",
                request.Build(), token).ConfigureAwait(false);
            try { return new QrLogin(transport, raw, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); }
            finally { Clear(raw); }
        }

        internal QrLogin(ILoginTransport session, byte[] raw, Func<long> now)
        {
            transport = session;
            clock = now;
            created = now() / 1000;
            var p = new Proto(raw);
            p.CheckStatus();
            Image = p.Unbuffer(2);
            identifier = p.Bytes(3);
            p.UInt(4);
            var notifyKey = p.Unbuffer(5);
            try
            {
                Proto.Require(identifier.Length > 0 && identifier.Length <= 4096 &&
                    notifyKey.Length > 0 && notifyKey.Length <= 1024, "Invalid QR state");
                Proto.Require(Image.Length >= 33 && Image.Take(8).SequenceEqual(
                    new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
                    Image.Skip(12).Take(4).SequenceEqual(new byte[] { 73, 72, 68, 82 }), "Invalid QR PNG");
                Width = Dimension(16);
                Height = Dimension(20);
                Array.Copy(notifyKey, key, Math.Min(key.Length, notifyKey.Length));
            }
            finally { Clear(notifyKey); }
        }

        private int Dimension(int pos)
        {
            int value = 0;
            for (int i = pos; i < pos + 4; i++) value = (value << 8) | Image[i];
            Proto.Require(value >= 21 && value <= 4096, "Invalid QR dimensions");
            return value;
        }

        private void Enter()
        {
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
                throw new InvalidOperationException("Login operation in progress");
            if (!disposed) return;
            Interlocked.Exchange(ref busy, 0);
            throw new ObjectDisposedException(nameof(QrLogin));
        }

        private bool Expired(long now)
        {
            long age = now / 1000 - created;
            if (age >= 0 && age < (Status == LoginStatus.Pending ? 240 : 900)) return false;
            Finish(LoginStatus.Expired);
            return true;
        }

        public async Task<LoginStatus> PollAsync(CancellationToken token = default(CancellationToken))
        {
            Enter();
            try
            {
                if (Status != LoginStatus.Pending && Status != LoginStatus.Scanned)
                    throw new InvalidOperationException("Login is not awaiting a scan or approval");
                token.ThrowIfCancellationRequested();
                long now = clock();
                if (Expired(now)) return Status;
                var request = new Writer().Bytes(1, transport.CreateLoginBaseRequest()).Buffer(2, Nonce())
                    .Bytes(3, identifier).UInt(4, unchecked((uint)now) / 1000).UInt(5, 0);
                var raw = await transport.ExchangeAsync(503, "/cgi-bin/micromsg-bin/checkloginqrcode",
                    request.Build(), token).ConfigureAwait(false);
                if (Expired(clock())) return Status;
                var reply = new Proto(raw);
                reply.CheckStatus();
                var data = reply.MaybeBytes(3);
                if (data == null) return Status;
                var package = new Proto(data);
                var ciphertext = package.Unbuffer(1);
                package.UInt(2);
                Proto.Require(ciphertext.Length > 0 && ciphertext.Length % 16 == 0, "Invalid notification");
                byte[] plain;
                using (var aes = Aes.Create())
                {
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    // The upstream QR notification format uses this value for both parameters.
                    using (var decrypt = aes.CreateDecryptor(key, key))
                        plain = decrypt.TransformFinalBlock(ciphertext, 0, ciphertext.Length);
                }
                try { ApplyNotification(new Proto(plain)); }
                finally { Clear(plain); }
                return Status;
            }
            finally { Interlocked.Exchange(ref busy, 0); }
        }

        private void ApplyNotification(Proto notification)
        {
            var code = notification.UInt32(2);
            var extension = notification.MaybeBytes(17);
            if (extension != null)
            {
                Proto.Require(extension.Length <= 4096, "Invalid login extension");
                if (new Proto(notification.Unbuffer(17)).Optional(1) == 11 && code <= 2)
                {
                    Status = LoginStatus.Scanned;
                    throw new NotSupportedException("Additional LAN verification required");
                }
            }
            switch (code)
            {
                case 0: return; // A delayed pending response must not undo a scan.
                case 1: Status = LoginStatus.Scanned; return;
                case 2:
                    var a = notification.Bytes(3);
                    var b = notification.Bytes(4);
                    if (a.Length == 0 || a.Length > 65536 || b.Length == 0 || b.Length > 65536)
                    {
                        Clear(a);
                        Clear(b);
                        throw new InvalidDataException("Incomplete login approval");
                    }
                    section3 = a;
                    section4 = b;
                    Status = LoginStatus.Approved;
                    return;
                default: Finish(LoginStatus.Rejected); return;
            }
        }

        public async Task<AccountClient> CompleteAsync(CancellationToken token = default(CancellationToken))
        {
            Enter();
            try
            {
                if (Status != LoginStatus.Approved || Expired(clock()))
                    throw new InvalidOperationException("Login has not been approved or has expired");
                token.ThrowIfCancellationRequested();
                try
                {
                    var account = await transport.AuthenticateAsync(section3, section4, token).ConfigureAwait(false);
                    var client = new AccountClient(account);
                    Finish(LoginStatus.Completed);
                    return client;
                }
                catch
                {
                    // The request might have reached the server. Do not reuse this approval.
                    Finish(LoginStatus.Cancelled);
                    throw;
                }
            }
            finally { Interlocked.Exchange(ref busy, 0); }
        }

        private static void Clear(byte[] bytes)
        {
            if (bytes != null) Array.Clear(bytes, 0, bytes.Length);
        }

        private void Finish(LoginStatus status)
        {
            Clear(section3);
            Clear(section4);
            Clear(key);
            Clear(identifier);
            Clear(Image);
            Status = status;
        }

        public void Dispose()
        {
            if (disposed) return;
            Enter();
            try
            {
                if (Status == LoginStatus.Pending || Status == LoginStatus.Scanned || Status == LoginStatus.Approved)
                    Finish(LoginStatus.Cancelled);
                disposed = true;
            }
            finally { Interlocked.Exchange(ref busy, 0); }
        }
    }
}
