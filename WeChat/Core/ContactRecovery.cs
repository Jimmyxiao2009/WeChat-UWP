using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace WeChat.Core
{
    public sealed partial class Mailbox
    {
        // A historical page is a fallback only. It must never resurrect contacts,
        // replace newer names or override flags learned while this pass was running.
        internal int FillContactFlags(Dictionary<string, Contact> fallback)
        {
            lock (gate)
            {
                int filled = 0;
                foreach (var pair in fallback)
                {
                    Contact current;
                    if (!contacts.TryGetValue(pair.Key, out current) || current.HasFlags || !pair.Value.HasFlags) continue;
                    contacts[pair.Key] = new Contact(current, pair.Value);
                    filled++;
                }
                if (filled != 0 || NeedsContactFlags) revision++;
                NeedsContactFlags = false;
                return filled;
            }
        }
    }

    public sealed partial class AccountClient
    {
        // Older archives contain names and a live sync key but no relationship
        // flags. A contactsync delta may be empty even with an empty contact key.
        // Read just the missing flags from a separate login window. Do not import
        // messages, read markers, names, profile snapshots, or either cursor.
        internal async Task<int> RecoverContactFlagsAsync(CancellationToken ct)
        {
            var missing = new HashSet<string>(Mail.Contacts().Where(c => !c.HasFlags && c.Id != Mail.Account &&
                c.Id != "filehelper").Select(c => c.Id));
            var found = new Dictionary<string, Contact>();
            if (missing.Count == 0) return Mail.FillContactFlags(found);
            byte[] previous = Proto.Empty;
            var seen = new HashSet<string>();
            for (int count = 0; count < 64; count++)
            {
                SyncPage page;
                await syncGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var request = SyncPage.Request(previous, transport.DeviceType, 7);
                    var raw = await Call(138, "newsync", request, ct).ConfigureAwait(false);
                    page = new SyncPage(raw, previous);
                }
                finally { syncGate.Release(); }
                ct.ThrowIfCancellationRequested();
                foreach (var entry in page.Commands)
                {
                    if (entry.Id == 4)
                    {
                        found.Remove(Contact.DeletedId(new Proto(entry.Payload)));
                        continue;
                    }
                    if (entry.Id != 2 && entry.Id != 17) continue;
                    var flags = new Contact(new Proto(entry.Payload), flagsOnly: true);
                    if (flags.HasFlags && missing.Contains(flags.Id)) found[flags.Id] = flags;
                }
                if (!page.More) return Mail.FillContactFlags(found);
                previous = page.Cursor;
                Proto.Require(seen.Add(Convert.ToBase64String(previous)), "联系人同步位置重复");
            }
            throw new System.IO.InvalidDataException("资料补同步超过分页上限");
        }
    }
}
