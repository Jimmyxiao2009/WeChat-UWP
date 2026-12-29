using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    internal sealed partial class CdnTicket
    {
        internal readonly uint Front, Province, City, Isp;

        private static uint Wire32(ulong raw)
        {
            Require(raw <= uint.MaxValue || raw == unchecked((ulong)(long)(int)raw), "CDN 数值过大");
            return unchecked((uint)raw);
        }

        private CdnTicket(CdnTicket normal, uint user, Proto table, Proto config, bool large)
        {
            Version = normal.Version;
            User = user;
            ClientVersion = normal.ClientVersion;
            Os = normal.Os;
            Province = Wire32(table.Optional(3) ?? 0);
            City = Wire32(table.Optional(4) ?? 0);
            Isp = Wire32(table.Optional(5) ?? 0);
            Front = Wire32(config.UInt(2));
            var addresses = config.Numbers(3).Take(33).Select(raw =>
            {
                uint ip = Wire32(raw);
                return (ip & 255) + "." + ((ip >> 8) & 255) + "." + ((ip >> 16) & 255) + "." + (ip >> 24);
            }).ToArray();
            var ports = config.Numbers(7).Take(17).ToArray();
            Require(Front != 0 && addresses.Length > 0 && addresses.Length <= 32 && addresses.All(PublicAddress) &&
                addresses.Distinct().Count() == addresses.Length && ports.Length <= 16 && ports.All(n => n > 0 && n <= 65535)
                && (!large || ports.Contains(443UL)), "CDN 路由地址或端口无效");
            Addresses = addresses;
            Auth = config.Bytes(8);
            Require(Auth.Length > 0 && Auth.Length <= 65536, "CDN 授权无效");
        }

        internal static CdnTicket Resolve(byte[] raw, byte[] device, bool large, uint app, uint type, uint operation)
        {
            using (var normal = new CdnTicket(raw, device))
            {
                var response = new Proto(raw);
                uint user = normal.User;
                int field = large ? 6 : 5;
                if (large)
                {
                    var safe = response.Child(7);
                    user = Wire32(safe.UInt(2));
                    var auth = safe.Unbuffer(8);
                    Require(user != 0 && safe.UInt32(1) == normal.Version && auth.Length > 0 && auth.Length <= 65536,
                        "大文件路由身份无效");
                    Array.Clear(auth, 0, auth.Length);
                }
                if (response.Has(field))
                {
                    byte[] data = response.Unbuffer(field);
                    Require(data.Length <= 2097152, "CDN 路由表过大");
                    var table = new Proto(data);
                    Require(table.UInt32(1) == normal.Version && Wire32(table.UInt(2)) == user, "CDN 路由身份不一致");
                    int? best = null;
                    uint winner = 0;
                    bool tied = false;
                    uint[] actual = { large ? 1u : 3u, app, type, operation };
                    foreach (var rule in table.Children(8, 4096))
                    {
                        Require(rule.TagsWithin(6), "不支持的 CDN 路由规则");
                        var priority = rule.Int32(1);
                        bool matches = true;
                        for (int i = 0; i < actual.Length; i++)
                        {
                            uint expected = Wire32(rule.Optional(i + 2) ?? 0);
                            if (expected != 0 && actual[i] != expected) matches = false;
                        }
                        if (!matches || best.HasValue && priority > best.Value) continue;
                        tied = best == priority;
                        best = priority;
                        winner = Wire32(rule.Optional(6) ?? 0);
                    }
                    if (best.HasValue)
                    {
                        Require(!tied && winner != 0, "CDN 路由不唯一");
                        var ids = new HashSet<uint>();
                        Proto selected = null;
                        foreach (var config in table.Children(7, 1024))
                        {
                            uint id = Wire32(config.UInt(1));
                            Require(id != 0 && ids.Add(id), "CDN 配置重复");
                            if (id == winner) selected = config;
                        }
                        Require(selected != null, "CDN 目标缺失");
                        return new CdnTicket(normal, user, table, selected, large);
                    }
                }
                Require(!large, "没有可用的大文件路由");
                foreach (var group in new[] { 4, 3 })
                {
                    if (!response.Has(group)) continue;
                    try
                    {
                        var encoded = new Writer().Bytes(1, response.Bytes(1)).Bytes(2, response.Bytes(group)).Build();
                        var fallback = new CdnTicket(encoded, device);
                        if (fallback.Version == normal.Version) return fallback;
                        fallback.Dispose();
                    }
                    catch (System.IO.InvalidDataException) { }
                }
                throw new System.IO.InvalidDataException("没有可用的朋友圈媒体路由");
            }
        }
    }

    public sealed partial class AccountClient
    {
        internal async Task<int> MomentRoutesAsync(CancellationToken ct)
        {
            var basis = transport.CreateBaseRequest();
            var raw = await Call(379, "getcdndns", new Writer().Bytes(1, basis).Build(), ct).ConfigureAwait(false);
            using (var photo = CdnTicket.Resolve(raw, basis, false, 101, 20201, 1))
            using (var video = CdnTicket.Resolve(raw, basis, false, 102, 20202, 1))
                return photo.Addresses.Concat(video.Addresses).Distinct().Count();
        }
    }
}
