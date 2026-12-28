using System;
using System.IO;
using System.Text;
using System.Globalization;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage.Streams;
using static WeChat.Core.Proto;
using static WeChat.Protocol.Wire;

namespace WeChat.Protocol
{
    // Short requests use a ticket from a fully verified, fresh long connection.
    internal sealed class Mmtls
    {
        private byte[] ticket, psk;
        internal int Region { get; private set; }
        private static byte[] Now() => N((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        private static byte[] Hello(int suite, byte[] time, byte[] extension) =>
            Section(B(1, 4, 0xf1, 1), N(suite, 2), RandomBytes(32), time, Section(B(1), extension));
        private static byte[] Header(byte type, int size)
        {
            Require(size >= 0 && size <= 65535, "Record too large");
            return Join(B(type, 0xf1, 4), N(size, 2));
        }
        private static byte[] Frame(byte type, byte[] body) => Join(Header(type, body.Length), body);
        private static byte[] Traffic(byte[] secret, string label, byte[] hash, int length = 56) =>
            Expand(secret, Join(Text(label), hash), length);
        private static byte[] Protect(bool send, byte type, int seq, byte[] keys, byte[] data)
        {
            var header = Header(type, data.Length + (send ? 16 : 0));
            bool server = !send && keys.Length == 56;
            var key = Slice(keys, server ? 16 : 0, 16);
            var iv = Slice(keys, keys.Length == 28 ? 16 : server ? 44 : 32, 12);
            var sequence = N(seq, 8);
            for (int i = 0; i < 8; i++) iv[i + 4] ^= sequence[i];
            var body = Gcm(send, key, iv, Join(sequence, header), data);
            return send ? Join(header, body) : body;
        }
        private static byte[] Signed(int type, byte[] data)
        {
            var top = new Cursor(data);
            var c = top.Section();
            top.End();
            Require(c.Number(1) == type, "Unexpected signed message");
            var bytes = c.Sized(2);
            c.End();
            return bytes;
        }
        private static Cursor ParseHello(byte[] data, int suite)
        {
            var top = new Cursor(data);
            var c = top.Section();
            top.End();
            Require(c.Number(3) == 0x0204f1 && c.Number(2) == suite, "Unsupported server hello");
            c.Take(32);
            var extensions = c.Section();
            c.End();
            return extensions;
        }
        private byte[] Shared(byte[] data, ExchangeKey[] keys, out int pin)
        {
            var ext = ParseHello(data, 0xc02b);
            int count = ext.Number(1), id = 0;
            pin = 0;
            var point = Empty;
            var seen = new HashSet<int>();
            while (count-- > 0)
            {
                var e = ext.Section();
                int kind = e.Number(2);
                Require(seen.Add(kind), "Duplicate hello extension");
                if (kind == 17)
                {
                    id = e.Number(4);
                    point = e.Sized(2);
                    e.End();
                }
                if (kind == 19)
                {
                    Region = e.Number(4);
                    pin = e.Number(4);
                    e.End();
                }
            }
            ext.End();
            Require((id == 5 || id == 6) && (pin == 5 || pin == 1000), "Unknown server profile");
            return Hash(keys[id - 5].Derive(point));
        }
        private static byte[] Ticket(byte[] body)
        {
            var top = new Cursor(body);
            var list = top.Section();
            top.End();
            Require(list.Number(1) == 4, "Missing tickets");
            int count = list.Number(1);
            Require(count >= 1 && count <= 4, "Invalid ticket count");
            byte[] result = null;
            while (count-- > 0)
            {
                var item = list.Section();
                var start = item.Take(5);
                item.Sized(2);
                var reserved = item.Take(4);
                var nonce = item.Sized(2);
                var opaque = item.Sized(2);
                item.End();
                Require(nonce.Length == 12 && opaque.Length > 0, "Invalid ticket");
                if (result == null) result = Section(start, B(0, 0), reserved, Sized(nonce), Sized(opaque));
            }
            list.End();
            return result;
        }
        private static async Task Send(DataWriter writer, byte[] data, CancellationToken ct)
        {
            writer.WriteBytes(data);
            Require(await writer.StoreAsync().AsTask(ct) == data.Length, "Incomplete write");
        }
        private static async Task<byte[]> Read(DataReader reader, int n, CancellationToken ct)
        {
            var b = new byte[n];
            if (n > 0)
            {
                if (await reader.LoadAsync((uint)n).AsTask(ct) != n)
                    throw new EndOfStreamException("Server closed connection");
                reader.ReadBytes(b);
            }
            return b;
        }
        private static async Task<byte[]> Record(DataReader reader, byte type, CancellationToken ct)
        {
            var h = await Read(reader, 5, ct);
            Require(h[0] == type && h[1] == 0xf1 && h[2] == 4, "Unexpected MMTLS record");
            return await Read(reader, h[3] * 256 + h[4], ct);
        }
        internal async Task Connect(string host, CancellationToken ct)
        {
            var keys = new[] { new ExchangeKey(), new ExchangeKey() };
            var hello = Hello(0xc02b, Now(), Section(B(0, 16, 2),
                Section(N(5), Sized(keys[0].Point)), Section(N(6), Sized(keys[1].Point)),
                N(0), B(2), N(5), N(1000)));
            using (var link = await ServerConnection.ConnectAsync(host, ct))
            using (var writer = new DataWriter(link.Socket.OutputStream))
            using (var reader = new DataReader(link.Socket.InputStream))
            {
                await Send(writer, Frame(22, hello), ct);
                var server = await Record(reader, 22, ct);
                int pin;
                var secret = Shared(server, keys, out pin);
                var transcript = Hash(hello, server);
                var handshake = Traffic(secret, "handshake key expansion", transcript);
                var signature = Protect(false, 22, 1, handshake, await Record(reader, 22, ct));
                Verify(pin, transcript, Signed(15, signature));
                var tickets = Protect(false, 22, 2, handshake, await Record(reader, 22, ct));
                ticket = Ticket(tickets);
                psk = Traffic(secret, "PSK_ACCESS", Hash(hello, server, signature), 32);
                transcript = Hash(hello, server, signature, tickets);
                var finish = Protect(false, 22, 3, handshake, await Record(reader, 22, ct));
                Match(Signed(20, finish), Mac(Expand(secret, Text("server finished"), 32), transcript));
                var answer = Section(B(20), Sized(Mac(Expand(secret, Text("client finished"), 32), transcript)));
                var expanded = Traffic(secret, "expanded secret", transcript, 32);
                var app = Traffic(expanded, "application data key expansion", transcript);
                var noop = Join(N(16), N(0x100001), N(6), N(-1));
                await Send(writer, Join(Protect(true, 22, 1, handshake, answer), Protect(true, 23, 2, app, noop)), ct);
                var ack = Protect(false, 23, 4, app, await Record(reader, 23, ct));
                Match(ack, Join(N(16), N(0x100001), N(0x3b9aca06), N(-1)));
            }
        }

        internal async Task<byte[]> Exchange(string host, string path, byte[] payload, CancellationToken ct)
        {
            var time = Now();
            var hello = Hello(0xa8, time, Section(B(0, 15, 1), ticket));
            var ext = Section(B(8), Section(B(1), Section(B(0, 18), time)));
            var early = Traffic(psk, "early data key expansion", Hash(hello), 28);
            var route = Section(Sized(Text(path)), Sized(Text(host)), Section(payload));
            var records = new List<byte[]> { Frame(25, hello), Protect(true, 25, 1, early, ext) };
            var close = Section(B(0, 1, 1));
            for (int i = 0; i < route.Length; i += 65519)
                records.Add(Protect(true, 23, records.Count, early, Slice(route, i, Math.Min(65519, route.Length - i))));
            records.Add(Protect(true, 21, records.Count, early, close));
            var response = new Cursor(await Post(host, Join(records.ToArray()), ct));
            var server = Next(response, 22);
            var extensions = ParseHello(server, 0xa8);
            Require(extensions.Number(1) == 0, "Unexpected shortlink extension");
            extensions.End();
            var hash = Hash(hello, ext, server);
            var keys = Traffic(psk, "handshake key expansion", hash, 28);
            Match(Signed(20, Protect(false, 22, 1, keys, Next(response, 22))),
                Mac(Expand(psk, Text("server finished"), 32), hash));
            using (var output = new MemoryStream())
            {
                int seq = 2;
                do
                {
                    var part = Protect(false, 23, seq++, keys, Next(response, 23));
                    Require(output.Length + part.Length <= MaxBytes && seq <= 4096, "Too much data");
                    output.Write(part, 0, part.Length);
                } while (response.Left > 5 + 16 + close.Length);
                Match(Protect(false, 21, seq, keys, Next(response, 21)), close);
                response.End();
                return output.ToArray();
            }
        }

        private static byte[] Next(Cursor c, int type)
        {
            Require(c.Number(1) == type && c.Number(2) == 0xf104, "Invalid shortlink record");
            return c.Sized(2);
        }

        private static async Task<byte[]> Post(string host, byte[] body, CancellationToken ct)
        {
            using (var link = await ServerConnection.ConnectAsync(host, ct))
            using (var writer = new DataWriter(link.Socket.OutputStream))
            using (var reader = new DataReader(link.Socket.InputStream))
            {
                string request = "POST /mmtls/" + Hex(RandomBytes(4)) + " HTTP/1.1\r\nHost: " + host +
                    "\r\nContent-Type: application/octet-stream\r\nUser-Agent: MicroMessenger Client\r\n" +
                    "Upgrade: mmtls\r\nAccept: */*\r\nCache-Control: no-cache\r\nConnection: close\r\nContent-Length: " +
                    body.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n";
                await Send(writer, Join(Text(request), body), ct);
                reader.InputStreamOptions = InputStreamOptions.Partial;
                using (var output = new MemoryStream())
                {
                    int offset = -1, length = -1;
                    while (true)
                    {
                        var count = await reader.LoadAsync(8192).AsTask(ct);
                        if (count == 0) break;
                        var bytes = new byte[count];
                        reader.ReadBytes(bytes);
                        output.Write(bytes, 0, bytes.Length);
                        Require(output.Length <= MaxBytes + 16384, "HTTP response too large");
                        if (offset < 0)
                        {
                            string head = Encoding.ASCII.GetString(output.ToArray());
                            int end = head.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                            if (end < 0) { Require(output.Length < 16384, "HTTP header too long"); continue; }
                            offset = end + 4;
                            var lines = head.Substring(0, end).Split('\n');
                            var first = lines[0].Split(' ');
                            Require(first.Length >= 2 && first[1] == "200", "Shortlink HTTP request rejected");
                            foreach (string line in lines)
                            {
                                Require(!line.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase),
                                    "Unsupported HTTP transfer encoding");
                                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                    Require(length == -1 && int.TryParse(line.Substring(15).Trim(), NumberStyles.None,
                                        CultureInfo.InvariantCulture, out length) && length > 0 && length <= MaxBytes,
                                        "Invalid HTTP length");
                            }
                        }
                        if (length >= 0 && output.Length >= offset + length) break;
                    }
                    Require(offset > 0 && (length < 0 || output.Length == offset + length), "Incomplete HTTP reply");
                    return Slice(output.ToArray(), offset, (int)output.Length - offset);
                }
            }
        }
    }
}
