using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Utilities;
using Windows.Security.Cryptography.Core;
using WeChat.Core;
using static WeChat.Core.Proto;

namespace WeChat.Protocol
{
    internal sealed class Cursor
    {
        private readonly byte[] data;
        private int offset;
        public Cursor(byte[] data) { this.data = data; }
        public int Left => data.Length - offset;
        public byte[] Take(int length)
        {
            Require(length >= 0 && length <= Left, "Truncated packet");
            var result = Wire.Slice(data, offset, length);
            offset += length;
            return result;
        }
        public int Number(int size)
        {
            Require(size <= Left, "Missing number");
            int n = 0;
            while (size-- > 0) n = unchecked((n << 8) | data[offset++]);
            return n;
        }
        public byte[] Sized(int width = 4) => Take(Number(width));
        public Cursor Section() => new Cursor(Sized());
        public void End() => Require(Left == 0, "Unexpected packet extension");
    }

    internal sealed class ExchangeKey
    {
        private readonly ECDomainParameters domain;
        private readonly ECPrivateKeyParameters local;
        public readonly byte[] Point;
        public ExchangeKey(bool account = false)
        {
            var curve = SecNamedCurves.GetByName(account ? "secp224r1" : "secp256r1");
            domain = new ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H);
            var generator = new ECKeyPairGenerator();
            generator.Init(new ECKeyGenerationParameters(domain, new SecureRandom()));
            var pair = generator.GenerateKeyPair();
            local = (ECPrivateKeyParameters)pair.Private;
            Point = ((ECPublicKeyParameters)pair.Public).Q.GetEncoded(false);
        }
        public byte[] Derive(byte[] peer)
        {
            Require(peer.Length == Point.Length && peer[0] == 4, "Invalid peer key");
            var q = domain.Curve.DecodePoint(peer);
            Require(!q.IsInfinity && q.IsValid(), "Invalid point");
            var agreement = new ECDHBasicAgreement();
            agreement.Init(local);
            return BigIntegers.AsUnsignedByteArray(agreement.GetFieldSize(),
                agreement.CalculateAgreement(new ECPublicKeyParameters(q, domain)));
        }
    }

    internal static class Wire
    {
        internal static byte[] B(params byte[] value) => value;
        internal static byte[] Text(string s) => Utf8.GetBytes(s);
        internal static string Hex(byte[] b) => BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
        internal static byte[] RandomBytes(int count)
        {
            var b = new byte[count];
            using (var source = RandomNumberGenerator.Create()) source.GetBytes(b);
            return b;
        }
        internal static byte[] Slice(byte[] b, int start, int size)
        {
            var data = new byte[size];
            Buffer.BlockCopy(b, start, data, 0, size);
            return data;
        }
        internal static byte[] Join(params byte[][] parts)
        {
            var result = new byte[parts.Sum(x => x.Length)];
            int pos = 0;
            foreach (var part in parts)
            {
                Buffer.BlockCopy(part, 0, result, pos, part.Length);
                pos += part.Length;
            }
            return result;
        }
        internal static byte[] N(int value, int size = 4)
        {
            var result = new byte[size];
            for (int i = size - 1; i >= 0; i--) { result[i] = (byte)value; value >>= 8; }
            return result;
        }
        internal static byte[] Section(params byte[][] p)
        {
            var data = Join(p);
            return Join(N(data.Length), data);
        }
        internal static byte[] Sized(byte[] data)
        {
            Require(data.Length <= 65535, "Field too large");
            return Join(N(data.Length, 2), data);
        }
        internal static byte[] Hash(params byte[][] p)
        {
            using (var hash = SHA256.Create()) return hash.ComputeHash(Join(p));
        }
        internal static byte[] Md5(byte[] data)
        {
            using (var hash = MD5.Create()) return hash.ComputeHash(data);
        }
        internal static byte[] Mac(byte[] key, byte[] data)
        {
            using (var h = new HMACSHA256(key)) return h.ComputeHash(data);
        }
        internal static byte[] Expand(byte[] key, byte[] info, int length)
        {
            Require(length > 0 && length <= 64, "Invalid key length");
            var first = Mac(key, Join(info, B(1)));
            return Slice(length <= 32 ? first : Join(first, Mac(key, Join(first, info, B(2)))), 0, length);
        }
        internal static void Verify(int pin, byte[] digest, byte[] signature)
        {
            Require(signature.Length >= 8 && signature.Length <= 72, "Invalid signature length");
            var verifier = SignerUtilities.GetSigner("SHA-256withECDSA");
            verifier.Init(false, PublicKeyFactory.CreateKey(Pins.Verification(pin)));
            verifier.BlockUpdate(digest, 0, digest.Length);
            Require(verifier.VerifySignature(signature), "Server signature verification failed");
        }
        internal static void Match(byte[] actual, byte[] expected)
        {
            Require(Arrays.ConstantTimeAreEqual(actual, expected), "Server verification failed");
        }
        internal static byte[] Gcm(bool seal, byte[] key, byte[] iv, byte[] aad, byte[] input)
        {
            var provider = SymmetricKeyAlgorithmProvider.OpenAlgorithm(SymmetricAlgorithmNames.AesGcm);
            var k = provider.CreateSymmetricKey(key.AsBuffer());
            var extra = aad.Length == 0 ? null : aad.AsBuffer();
            if (seal)
            {
                var result = CryptographicEngine.EncryptAndAuthenticate(k, input.AsBuffer(), iv.AsBuffer(), extra);
                return Join(result.EncryptedData.ToArray(), result.AuthenticationTag.ToArray());
            }
            int n = input.Length - 16;
            Require(n >= 0, "Missing tag");
            return CryptographicEngine.DecryptAndAuthenticate(k, input.AsBuffer(0, n),
                iv.AsBuffer(), input.AsBuffer(n, 16), extra).ToArray();
        }
        internal static byte[] Cbc(bool encrypt, byte[] key, byte[] input)
        {
            using (var aes = Aes.Create())
            using (var transform = encrypt ? aes.CreateEncryptor(key, key) : aes.CreateDecryptor(key, key))
                return transform.TransformFinalBlock(input, 0, input.Length);
        }
        internal static uint Adler(byte[] bytes)
        {
            uint a = 1, b = 0;
            foreach (var x in bytes) { a = (a + x) % 65521; b = (b + a) % 65521; }
            return (b << 16) | a;
        }
        internal static byte[] Zip(byte[] bytes)
        {
            using (var output = new MemoryStream())
            {
                using (var stream = new DeflateStream(output, CompressionLevel.Optimal, true))
                    stream.Write(bytes, 0, bytes.Length);
                return Join(B(0x78, 0x9c), output.ToArray(), N((int)Adler(bytes)));
            }
        }
        internal static byte[] Unzip(byte[] bytes)
        {
            int n = bytes.Length;
            Require(n >= 8 && (bytes[0] & 15) == 8 && bytes[0] <= 120 && (bytes[1] & 32) == 0 &&
                (bytes[0] * 256 + bytes[1]) % 31 == 0, "Invalid zlib header");
            using (var src = new MemoryStream(bytes, 2, n - 6))
            using (var deflate = new DeflateStream(src, CompressionMode.Decompress))
            using (var dest = new MemoryStream())
            {
                var buf = new byte[8192];
                int size;
                while ((size = deflate.Read(buf, 0, buf.Length)) > 0)
                {
                    Require(dest.Length + size <= MaxBytes, "Oversized compressed reply");
                    dest.Write(buf, 0, size);
                }
                var result = dest.ToArray();
                Match(N((int)Adler(result)), Slice(bytes, n - 4, 4));
                return result;
            }
        }
        internal static byte[] Seal(byte[] key, byte[] aad, byte[] plain)
        {
            var iv = RandomBytes(12);
            var data = Gcm(true, key, iv, aad, Zip(plain));
            return Join(Slice(data, 0, data.Length - 16), iv, Slice(data, data.Length - 16, 16));
        }
        internal static byte[] Open(byte[] key, byte[] aad, byte[] input)
        {
            int n = input.Length - 28;
            Require(n > 0, "Invalid business envelope");
            return Unzip(Gcm(false, key, Slice(input, n, 12), aad,
                Join(Slice(input, 0, n), Slice(input, n + 12, 16))));
        }
    }
}
