using System;
using System.IO;
using WeChat.Core;
using static WeChat.Core.Proto;
using static WeChat.Protocol.Wire;

namespace WeChat.Protocol
{
    internal sealed class Hybrid
    {
        private readonly ExchangeKey local = new ExchangeKey();
        private readonly int version;
        private readonly byte[] derived, plain, payload;
        private readonly bool renewing;
        internal readonly byte[] Request;

        internal Hybrid(int version, byte[] plain, byte[] authorization = null)
        {
            this.version = version;
            this.plain = plain;
            var prefix = Join(Text("1415"), local.Point);
            var aad = Hash(prefix);
            var shared = Hash(local.Derive(Pins.Point(version)));
            var seed = RandomBytes(32);
            var encrypted = Seal(Slice(shared, 0, 24), aad, seed);
            renewing = authorization != null;
            var proof = renewing ? Seal(Slice(authorization, 0, 24), aad, seed) : Empty;
            derived = Expand(Mac(Text("security hdkf expand"), seed), aad, 56);
            Array.Clear(seed, 0, seed.Length);
            Array.Clear(shared, 0, shared.Length);
            payload = Seal(Slice(derived, 0, 24), Hash(prefix, encrypted, proof), plain);
            Request = new Writer().UInt(1, 1).Child(2, new Writer().UInt(1, 415).Bytes(2, local.Point))
                .Bytes(3, encrypted).Bytes(4, proof).Bytes(5, payload).Build();
        }

        internal byte[] Decode(byte[] data)
        {
            var response = new Proto(data);
            var key = response.Child(1);
            var credential = response.UInt(2);
            Require(key.UInt(1) == 415 && (credential == 1 || (credential == 2 && renewing)), "Unknown business credential");
            var point = key.Bytes(2);
            var cipher = response.Bytes(3);
            if (credential == 1) Verify(version, Hash(payload, cipher), response.Bytes(4));
            var shared = Hash(local.Derive(point));
            var aad = Hash(Slice(derived, 24, 32), plain, Text("415"), point, Text(credential == 1 ? "1" : "2"));
            try { return Open(Slice(shared, 0, 24), aad, cipher); }
            finally { Array.Clear(shared, 0, shared.Length); Array.Clear(derived, 0, derived.Length); }
        }
    }

    internal sealed class Business
    {
        internal readonly int Status, Mode, Compression;
        internal readonly byte[] Cookie, Payload;
        internal readonly ulong Operation, Original, Body;

        internal Business(byte[] data)
        {
            Require(data.Length >= 10, "Truncated business response");
            int start = data[0] == 0xbf ? 1 : 0;
            int flags = data[start] | data[start + 1] << 8;
            Compression = flags & 3;
            Mode = flags >> 12;
            int header = flags >> 2 & 63, size = flags >> 8 & 15;
            int pos = start + 10 + size;
            Require(header >= pos && header <= data.Length, "Invalid business header");
            Status = new Cursor(Slice(data, start + 2, 4)).Number(4);
            Cookie = Slice(data, start + 10, size);
            var head = Slice(data, 0, header);
            Operation = ReadVarint(head, ref pos);
            Original = ReadVarint(head, ref pos);
            Body = ReadVarint(head, ref pos);
            ReadVarint(head, ref pos);
            ReadVarint(head, ref pos);
            Require((start == 1 || pos == header) && Original <= MaxBytes && Body <= MaxBytes, "Unsupported envelope");
            Payload = Slice(data, header, data.Length - header);
        }

        internal void Check(int operation, int mode)
        {
            if (Status != 0) throw new ServiceException(Status);
            Require(Operation == (ulong)operation && Mode == mode, "Unexpected response policy");
        }

        private static byte[] Var(uint value)
        {
            using (var output = new MemoryStream())
            {
                while (value >= 128)
                {
                    output.WriteByte((byte)(value | 128));
                    value >>= 7;
                }
                output.WriteByte((byte)value);
                return output.ToArray();
            }
        }

        internal static uint Checksum(uint uin, byte[] data) =>
            Adler(Join(Md5(Join(N(data.Length), Md5(N((int)uin)))), data));

        internal static byte[] Pack(int operation, byte[] cookie, byte[] plain, byte[] encrypted,
            int mode, int version, uint uin, int bodyLength)
        {
            bool login = mode == 12;
            Require(cookie.Length <= 15 && plain.Length <= MaxBytes, "Invalid request size");
            var tail = Join(N(login ? 0 : Session.Version), N((int)uin), cookie, Var((uint)operation),
                Var((uint)plain.Length), Var((uint)bodyLength), Var((uint)version), Var(login ? 0u : 39u),
                Var(login ? 0 : Checksum(uin, plain)), B(255), Var(Notice.Compute(Hex(Md5(encrypted)))),
                B(0, 0, 0), RandomBytes(2));
            int size = tail.Length + 3;
            Require(size <= 63, "Header too large");
            return Join(B(191, (byte)(size * 4 + (bodyLength < plain.Length ? 1 : 2)),
                (byte)(cookie.Length | mode << 4)), tail, encrypted);
        }
    }
}
