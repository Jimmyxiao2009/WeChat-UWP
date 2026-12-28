using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    // A representation has its own digest and, for encrypted copies, a
    // message-provided key. Never reuse the original's length for an alternate.
    internal sealed class StickerData
    {
        internal readonly Uri Url;
        private readonly MediaRef expected;
        private readonly string key;
        internal static bool IsComplete(MessageCard card, byte[] data)
        {
            if (data == null || data.Length == 0 || data.Length > MessageCard.StickerLimit ||
                !MediaRef.Hex32(card.Primary?.Md5) || card.Size > 0 && card.Size != data.Length) return false;
            return string.Equals(CdnChannel.Digest(data), card.Primary.Md5, StringComparison.OrdinalIgnoreCase);
        }

        private StickerData(Uri uri, MediaRef reference, string aes)
        {
            Url = uri;
            expected = reference;
            key = aes;
        }

        private static IEnumerable<StickerData> Sources(MessageCard card)
        {
            bool original = card.Size <= MessageCard.StickerLimit && MediaRef.Hex32(card.Primary?.Md5);
            if (original && card.EncryptedSticker != null)
                yield return new StickerData(card.EncryptedSticker, card.Primary, card.StickerKey);
            if (original && card.StickerSource != null)
                yield return new StickerData(card.StickerSource, card.Primary, null);
            if (card.ExternalSticker != null)
                yield return new StickerData(card.ExternalSticker, new MediaRef(0, null, null, 0, card.ExternalMd5), card.StickerKey);
        }

        internal static async Task<byte[]> Fetch(MessageCard card, int limit, CancellationToken token,
            Func<Uri, int, CancellationToken, Task<byte[]>> get)
        {
            Require(limit > 0 && limit <= MessageCard.StickerLimit && card.HasSticker, "此表情没有可校验的下载地址");
            Exception last = null;
            foreach (var source in Sources(card))
            {
                token.ThrowIfCancellationRequested();
                if (source.expected.Length > limit) continue;
                try
                {
                    var maximum = limit + (source.key == null ? 0 : 16);
                    byte[] bytes = await get(source.Url, maximum, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    Require(bytes?.Length > 0 && bytes.Length <= maximum, "表情文件大小异常");
                    if (source.key != null)
                    {
                        Require(bytes.Length % 16 == 0, "表情数据不完整");
                        bytes = CdnChannel.Transform(bytes, CdnChannel.Key(source.key), false, true);
                    }
                    Require(bytes.Length <= limit, "表情太大");
                    CdnChannel.Verify(bytes, source.expected);
                    return bytes;
                }
                catch (Exception e) when (e is IOException || e is InvalidDataException ||
                    e is CryptographicException || e is TimeoutException) { last = e; }
            }
            throw last ?? new InvalidDataException("请点开下载完整表情");
        }
    }
}
