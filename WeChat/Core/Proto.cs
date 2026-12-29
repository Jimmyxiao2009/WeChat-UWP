using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace WeChat.Core
{
    // Numbered protobuf fields used by agent-wechat. Retain the wire type even
    // for unknown fixed-width fields so a malformed known field cannot disappear.
    internal sealed class Proto
    {
        internal const int MaxBytes = 16 * 1024 * 1024;
        internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        internal static readonly byte[] Empty = new byte[0];

        internal static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException(message);
        }

        internal static string Identity(string value, int limit = 512)
        {
            Require(!string.IsNullOrEmpty(value) && Utf8.GetByteCount(value) <= limit &&
                    !value.Any(char.IsControl), "Invalid identity");
            return value;
        }

        internal static uint Narrow(ulong n)
        {
            Require(n <= uint.MaxValue, "Value exceeds UInt32");
            return (uint)n;
        }

        internal static ulong ReadVarint(byte[] raw, ref int offset)
        {
            ulong result = 0;
            for (int shift = 0; shift <= 63; shift += 7)
            {
                Require(offset < raw.Length, "Truncated varint");
                byte b = raw[offset++];
                Require(shift != 63 || b <= 1, "Varint overflow");
                result |= (ulong)(b & 127) << shift;
                if (b < 128) return result;
            }
            throw new InvalidDataException("Unterminated varint");
        }

        private struct Field
        {
            internal int Tag, Wire, Offset, Size, Start, End;
            internal ulong Value;
        }

        private readonly byte[] raw;
        private readonly List<Field> fields = new List<Field>();

        internal Proto(byte[] data)
        {
            Require(data != null && data.Length <= MaxBytes, "Invalid message size");
            raw = data;
            int pos = 0;
            while (pos < data.Length)
            {
                int start = pos;
                uint key = Narrow(ReadVarint(data, ref pos));
                Require(key >= 8 && fields.Count < 65536, "Invalid field tag or count");
                var f = new Field { Tag = (int)(key >> 3), Wire = (int)(key & 7) };
                if (f.Wire == 0) f.Value = ReadVarint(data, ref pos);
                else
                {
                    Require(f.Wire == 1 || f.Wire == 2 || f.Wire == 5, "Unsupported wire type");
                    ulong length = f.Wire == 2 ? ReadVarint(data, ref pos) : (f.Wire == 1 ? 8UL : 4UL);
                    Require(length <= (ulong)(data.Length - pos), "Truncated field");
                    f.Offset = pos;
                    f.Size = (int)length;
                    pos += f.Size;
                }
                f.Start = start;
                f.End = pos;
                fields.Add(f);
            }
        }

        private Field? Find(int tag, int wire)
        {
            Field? result = null;
            foreach (var f in fields)
            {
                if (f.Tag != tag) continue;
                Require(!result.HasValue && f.Wire == wire, "Duplicate or mistyped field " + tag);
                result = f;
            }
            return result;
        }

        private byte[] Copy(Field f)
        {
            Require(f.Wire == 2, "Expected bytes");
            if (f.Size == 0) return Empty;
            var bytes = new byte[f.Size];
            Buffer.BlockCopy(raw, f.Offset, bytes, 0, f.Size);
            return bytes;
        }

        internal IEnumerable<byte[]> Items(int tag)
        {
            foreach (var f in fields) if (f.Tag == tag) yield return Copy(f);
        }

        internal IEnumerable<ulong> Numbers(int tag)
        {
            foreach (var f in fields)
            {
                if (f.Tag != tag) continue;
                if (f.Wire == 0) yield return f.Value;
                else
                {
                    int offset = 0;
                    byte[] packed = Copy(f);
                    while (offset < packed.Length) yield return ReadVarint(packed, ref offset);
                }
            }
        }

        internal ulong? Optional(int tag) => Find(tag, 0)?.Value;
        internal bool TagsWithin(int max) => fields.All(f => f.Tag <= max);
        internal bool HasBytes(int tag) => fields.Any(x => x.Tag == tag && x.Wire == 2);
        internal bool Has(int tag) => fields.Any(x => x.Tag == tag);
        // An oplog contact write must preserve every unrelated field byte for byte.
        internal byte[] ChangeNumbers(Dictionary<int, ulong> changes)
        {
            foreach (var tag in changes.Keys) UInt(tag);
            using (var output = new MemoryStream())
            {
                foreach (var f in fields)
                {
                    ulong value;
                    if (changes.TryGetValue(f.Tag, out value))
                    {
                        var encoded = new Writer().UInt(f.Tag, value).Build();
                        output.Write(encoded, 0, encoded.Length);
                    }
                    else output.Write(raw, f.Start, f.End - f.Start);
                }
                return output.ToArray();
            }
        }
        internal byte[] ChangeStrings(Dictionary<int, string> changes)
        {
            foreach (int tag in changes.Keys) SkString(tag);
            using (var output = new MemoryStream())
            {
                foreach (var f in fields)
                {
                    string value;
                    if (changes.TryGetValue(f.Tag, out value))
                    {
                        var encoded = new Writer().Child(f.Tag, new Writer().Bytes(1, Utf8.GetBytes(value))).Build();
                        output.Write(encoded, 0, encoded.Length);
                    }
                    else output.Write(raw, f.Start, f.End - f.Start);
                }
                return output.ToArray();
            }
        }

        internal ulong UInt(int tag) => Optional(tag) ?? throw new InvalidDataException("Missing integer " + tag);
        internal uint UInt32(int tag) => Narrow(UInt(tag));
        internal int Int32(int tag)
        {
            ulong rawValue = UInt(tag);
            int result = unchecked((int)rawValue);
            Require(rawValue <= uint.MaxValue || rawValue == unchecked((ulong)(long)result), "Invalid Int32");
            return result;
        }

        internal string Limited(int tag, int limit, bool required = false)
        {
            var value = MaybeBytes(tag);
            Require((!required || value?.Length > 0) && (value == null || value.Length <= limit), "字段为空或过长");
            if (value == null) return null;
            var decoded = Utf8.GetString(value);
            Require(!decoded.Contains("\0"), "字段包含空字符");
            return decoded;
        }

        internal IEnumerable<Proto> Children(int tag, int limit)
        {
            foreach (var bytes in Items(tag))
            {
                Require(--limit >= 0, "条目过多");
                yield return new Proto(bytes);
            }
        }
        internal byte[] MaybeBytes(int tag)
        {
            var f = Find(tag, 2);
            return f.HasValue ? Copy(f.Value) : null;
        }

        internal byte[] Bytes(int tag) => MaybeBytes(tag) ?? throw new InvalidDataException("Missing bytes " + tag);
        internal Proto Child(int tag) => new Proto(Bytes(tag));
        internal string Text(int tag)
        {
            var bytes = MaybeBytes(tag);
            return bytes == null ? null : Utf8.GetString(bytes);
        }

        internal string SkString(int tag)
        {
            var bytes = MaybeBytes(tag);
            return bytes == null ? null : new Proto(bytes).Text(1) ?? "";
        }

        internal byte[] Unbuffer(int tag)
        {
            var nested = Child(tag);
            var value = nested.MaybeBytes(2) ?? Empty;
            Require(nested.UInt(1) == (ulong)value.Length, "Buffer length mismatch");
            return value;
        }

        internal void CheckStatus()
        {
            int code = Child(1).Int32(1);
            if (code != 0) throw new ServiceException(code);
        }
    }

    public sealed class ServiceException : Exception
    {
        public int Code { get; }
        internal ServiceException(int code) : base("WeChat service status " + code) { Code = code; }
    }

    internal sealed class Writer
    {
        private readonly MemoryStream stream = new MemoryStream();
        private void Varint(ulong value)
        {
            do
            {
                byte b = (byte)(value & 127);
                value >>= 7;
                stream.WriteByte(value == 0 ? b : (byte)(b | 128));
            } while (value != 0);
        }

        internal Writer ZeroDouble(int tag)
        {
            Varint(((ulong)tag << 3) | 1);
            for (int i = 0; i < 8; i++) stream.WriteByte(0);
            return this;
        }

        internal Writer Packed(int tag, IEnumerable<uint> values)
        {
            var packed = new Writer();
            foreach (var value in values) packed.Varint(value);
            return Bytes(tag, packed.Build());
        }

        internal Writer UInt(int tag, ulong value)
        {
            Varint((ulong)tag << 3);
            Varint(value);
            return this;
        }

        internal Writer Bytes(int tag, byte[] data)
        {
            Varint(((ulong)tag << 3) | 2);
            Varint((ulong)data.Length);
            Proto.Require(stream.Length + data.Length <= Proto.MaxBytes, "Message too large");
            stream.Write(data, 0, data.Length);
            return this;
        }

        internal Writer Text(int tag, string text, int max)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('\0') >= 0 ||
                text.Length > max || Proto.Utf8.GetByteCount(text) > max)
                throw new ArgumentException("Invalid UTF-8 text length or embedded NUL");
            return Bytes(tag, Proto.Utf8.GetBytes(text));
        }

        internal Writer Child(int tag, Writer item) => Bytes(tag, item.Build());
        internal Writer Buffer(int tag, byte[] data) =>
            Child(tag, new Writer().UInt(1, (ulong)data.Length).Bytes(2, data));
        internal byte[] Build() => stream.ToArray();
    }
}
