using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChat.Core.Proto;

namespace WeChat.Core
{
    internal sealed class StatusIcon
    {
        internal string Id, Label;
        internal uint Until, Order;
    }

    internal sealed class PersonalStatus
    {
        internal string Id, Text, Label, Icon;
        internal uint Created, Expires, Visibility;
        internal bool Active => Expires > DateTimeOffset.UtcNow.ToUnixTimeSeconds() && Created > 0 && !string.IsNullOrEmpty(Id);
    }

    public sealed partial class AccountClient
    {
        internal async Task<StatusIcon[]> StatusIconsAsync(CancellationToken ct)
        {
            var p = await Exchange(4255, "textstatusgeticonconfig", Request().UInt(5, 1), ct).ConfigureAwait(false);
            var icons = new Dictionary<string, StatusIcon>();
            foreach (var group in p.Children(5, 128).Concat(p.Children(2, 1)))
            foreach (var icon in group.Children(4, 2048))
            {
                string id = icon.Limited(1, 64);
                if (string.IsNullOrWhiteSpace(id) || icons.ContainsKey(id)) continue;
                foreach (var action in icon.Children(3, 128))
                {
                    uint end = Narrow(action.Optional(6) ?? 0);
                    if (string.IsNullOrEmpty(action.Limited(7, 128)) || (action.Optional(5) ?? 0) > Now ||
                        (end != 0 && end <= Now)) continue;
                    var label = action.Children(3, 64).OrderBy(t => t.Text(1) == "zh_CN" ? 0 : t.Text(1) == "zh" ? 1 : 2)
                        .Select(t => t.Limited(2, 128)).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
                    if (label == null) continue;
                    Require(icons.Count < 1024, "状态图标数量过多");
                    icons.Add(id, new StatusIcon { Id = id, Label = label, Until = end, Order = Narrow(action.Optional(8) ?? uint.MaxValue) });
                    break;
                }
            }
            return icons.Values.OrderBy(i => i.Order).ToArray();
        }

        private static PersonalStatus ReadStatus(string id, string data, uint fallback, string icon)
        {
            var p = new Proto(Convert.FromBase64String(data));
            var topic = new Proto(p.MaybeBytes(4) ?? Empty);
            uint created = Narrow(p.Optional(23) ?? p.Optional(11) ?? fallback);
            string symbol = topic.Limited(10, 128) ?? topic.Limited(13, 128) ?? topic.Limited(1, 128) ?? icon;
            return new PersonalStatus {
                Id = Identity(id), Created = created, Icon = symbol, Label = topic.Limited(17, 256) ?? symbol,
                Expires = Narrow(p.Optional(12) ?? (created > 0 ? (ulong)created + 86400 : 0)),
                Visibility = Narrow(p.Optional(9) ?? 2), Text = p.Limited(31, 16384) ?? p.Limited(10, 16384) ?? ""
            };
        }

        internal async Task<PersonalStatus[]> StatusHistoryAsync(CancellationToken ct)
        {
            var p = await Exchange(4245, "textstatusgetselfhistories", Request().UInt(3, 0).UInt(5, 100), ct).ConfigureAwait(false);
            var results = new List<PersonalStatus>();
            foreach (var item in p.Children(2, 100))
            {
                if (!item.Has(3)) continue;
                try
                {
                    results.Add(ReadStatus(item.Limited(1, 512, true), item.Limited(3, 262144, true),
                        Narrow(item.Optional(5) ?? 0), item.Limited(2, 128)));
                }
                catch (FormatException) { }
                catch (System.IO.InvalidDataException) { }
            }
            return results.OrderByDescending(s => s.Created).ToArray();
        }

        internal async Task PublishStatusAsync(StatusIcon icon, string text, bool onlyMe, CancellationToken ct)
        {
            Require(icon != null && (icon.Until == 0 || icon.Until > Now), "状态图标已过期");
            text = text.Trim().Replace("\r\n", "\n").Replace('\r', '\n');
            Require(text.Length <= 1000 && !text.Any(c => char.IsControl(c) && c != '\n' && c != '\t'), "状态内容不符合要求");
            var topic = new Writer().Text(10, Identity(icon.Id, 64), 64).Text(13, icon.Id, 64)
                .Text(17, Identity(icon.Label, 128), 128).Text(28, "zh_CN", 16);
            uint time = Now, privacy = onlyMe ? 1u : 2u;
            var ext = new Writer().ZeroDouble(1).ZeroDouble(2).UInt(3, 0).Child(4, topic).UInt(9, privacy)
                .UInt(11, time).UInt(12, time + 86400).UInt(15, 0).Text(18, "text_state_default_image_2", 128)
                .UInt(26, 0).Bytes(31, Utf8.GetBytes(text)).Text(33, TaskId(), 128).UInt(37, 0);
            var p = await Exchange(5293, "modtextstatus", Request().Text(2, Convert.ToBase64String(ext.Build()), 65536)
                .UInt(5, 0), ct).ConfigureAwait(false);
            var posted = ReadStatus(p.Limited(2, 512, true), p.Limited(5, 262144, true), 0, null);
            Require(posted.Icon == icon.Id && posted.Visibility == privacy && posted.Text == text, "状态结果不匹配，请核实可见范围");
        }

        internal async Task EndStatusAsync(PersonalStatus row, CancellationToken ct)
        {
            Require(row.Active, "状态已过期");
            await Exchange(5967, "textstatusdeleteselfhistory", Request().Text(2, Identity(row.Id), 512).UInt(3, 1), ct)
                .ConfigureAwait(false);
        }
    }
}
