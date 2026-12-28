using System;
using System.Collections.Generic;
using System.Linq;

namespace WeChat.Core
{
    public sealed partial class Contact
    {
        public string Id { get; }
        public string Nickname { get; }
        public string Remark { get; }
        public string Alias { get; }
        public int? BusinessType { get; }
        private readonly bool hasVerification;
        internal uint Flags { get; }
        internal uint FlagMask { get; }
        internal bool HasFlags { get; }
        internal bool? Flag(uint bit) => HasFlags ? (Flags & bit) != 0 : (bool?)null;
        public bool? Blocked => Flag((uint)FriendOption.Block);
        public bool? Starred => Flag((uint)FriendOption.Star);
        public bool? Saved => Flag(1);
        public bool? Pinned { get; }
        public bool? Muted { get; }
        public bool? Folded { get; }
        public string Province { get; }
        public string City { get; }
        public string Country { get; }
        public string Signature { get; }
        public uint? Gender { get; }
        internal Proto Snapshot { get; }
        private readonly bool hasRoomSetting;
        public string LargeAvatarUrl { get; }
        public string SmallAvatarUrl { get; }
        public string DisplayName => !string.IsNullOrEmpty(Remark) ? Remark :
            !string.IsNullOrEmpty(Nickname) ? Nickname : Id;

        internal Contact(Proto record, bool lookup = false, bool flagsOnly = false)
        {
            Id = Proto.Identity(record.SkString(1));
            var mask = record.Optional(7);
            var bits = record.Optional(8);
            uint? flags = mask.HasValue && bits.HasValue ? (uint?)(uint)(mask.Value & bits.Value) : null;
            HasFlags = flags.HasValue;
            Flags = flags ?? 0;
            FlagMask = flags.HasValue ? (uint)mask.Value : 0;
            Pinned = Flag(0x800);
            if (Id.EndsWith("@chatroom", StringComparison.Ordinal))
            {
                Folded = Flag(0x10000000);
                var notification = record.Optional(17);
                hasRoomSetting = notification.HasValue;
                if (notification == 0 || notification == 1) Muted = notification == 0;
            }
            else
            {
                if (Saved == true || Id.EndsWith("@openim", StringComparison.Ordinal)) Muted = Flag(0x200);
                if (record.Optional(83).HasValue) Folded = (record.UInt(83) & (record.Optional(82) ?? ulong.MaxValue) & 128) != 0;
            }
            if (flagsOnly) return;
            if (lookup) Snapshot = record;
            Province = record.Text(19);
            City = record.Text(20);
            Country = record.Text(38);
            Signature = record.Text(21);
            if (record.Optional(5).HasValue && record.UInt(5) <= uint.MaxValue) Gender = record.UInt32(5);
            Nickname = record.SkString(2);
            Remark = record.SkString(10);
            Alias = record.Text(30);
            hasVerification = record.Optional(24).HasValue;
            BusinessType = PeerClassifier.Business(record);
            LargeAvatarUrl = record.Text(39);
            SmallAvatarUrl = record.Text(40);
        }

        // Partial updates distinguish an absent field from a cleared field.
        internal Contact(Contact patch, Contact old)
        {
            Id = patch.Id;
            // A supplied mask projects a replacement flag value. It is not a
            // list of bits to merge into an older relationship or privacy state.
            HasFlags = patch.HasFlags || old?.HasFlags == true;
            Flags = patch.HasFlags ? patch.Flags : old?.Flags ?? 0;
            FlagMask = patch.HasFlags ? patch.FlagMask : old?.FlagMask ?? 0;
            Pinned = patch.Pinned ?? old?.Pinned;
            Folded = patch.Folded ?? old?.Folded;
            Province = patch.Province ?? old?.Province;
            City = patch.City ?? old?.City;
            Country = patch.Country ?? old?.Country;
            Signature = patch.Signature ?? old?.Signature;
            Gender = patch.Gender ?? old?.Gender;
            hasRoomSetting = patch.hasRoomSetting || old?.hasRoomSetting == true;
            Muted = patch.hasRoomSetting || (patch.Pinned.HasValue && !Id.EndsWith("@chatroom", StringComparison.Ordinal))
                ? patch.Muted : old?.Muted;
            Nickname = patch.Nickname ?? old?.Nickname;
            Remark = patch.Remark ?? old?.Remark;
            Alias = patch.Alias ?? old?.Alias;
            hasVerification = patch.hasVerification || old?.hasVerification == true;
            BusinessType = patch.hasVerification ? patch.BusinessType : old?.BusinessType;
            LargeAvatarUrl = patch.LargeAvatarUrl ?? old?.LargeAvatarUrl;
            SmallAvatarUrl = patch.SmallAvatarUrl ?? old?.SmallAvatarUrl;
        }

        internal static string DeletedId(Proto record)
        {
            Proto.Narrow(record.Optional(2) ?? 0);
            Proto.Narrow(record.Optional(3) ?? 0);
            return Proto.Identity(record.SkString(1));
        }
    }

    public sealed class ContactPage
    {
        public uint ContactSequence { get; }
        public uint RoomSequence { get; }
        public bool More { get; }
        public IReadOnlyList<string> Ids { get; }

        internal ContactPage(byte[] data, uint priorContacts, uint priorRooms)
        {
            var p = new Proto(data);
            p.CheckStatus();
            ContactSequence = Proto.Narrow(p.Optional(2) ?? 0);
            RoomSequence = Proto.Narrow(p.Optional(3) ?? 0);
            More = Proto.Narrow(p.Optional(4) ?? 0) != 0;
            Proto.Require(!More || ContactSequence != priorContacts || RoomSequence != priorRooms,
                "Contact bootstrap made no progress");
            var ids = new List<string>();
            var seen = new HashSet<string>();
            foreach (var bytes in p.Items(5))
            {
                var id = Proto.Identity(Proto.Utf8.GetString(bytes));
                Proto.Require(ids.Count < 10000 && !id.Any(char.IsWhiteSpace) && seen.Add(id),
                    "Invalid contact page");
                ids.Add(id);
            }
            Ids = ids.AsReadOnly();
        }
    }

    public sealed class ContactLookup
    {
        public IReadOnlyList<Contact> Contacts { get; }
        public IReadOnlyList<int> Results { get; }

        internal ContactLookup(byte[] raw, string[] requested)
        {
            var p = new Proto(raw);
            p.CheckStatus();
            var results = new List<int>();
            foreach (var n in p.Numbers(4))
            {
                int code = unchecked((int)n);
                Proto.Require(results.Count < requested.Length &&
                    (n <= uint.MaxValue || unchecked((ulong)(long)code) == n), "Invalid contact status");
                results.Add(code);
            }
            var slots = p.Items(3).Take(requested.Length + 1).ToList();
            Proto.Require(p.UInt(2) == (ulong)slots.Count && slots.Count <= requested.Length &&
                (results.Count == 0 || results.Count == requested.Length), "Contact count mismatch");
            var contacts = new List<Contact>();
            var seen = new HashSet<string>();
            bool omitted = false, aligned = true;
            for (int i = 0; i < slots.Count; i++)
            {
                var entry = new Proto(slots[i]);
                if (entry.MaybeBytes(1)?.Length == 0 && slots.Count == requested.Length &&
                    results.Count == requested.Length && results[i] == 1)
                {
                    omitted = true;
                    continue;
                }
                var contact = new Contact(entry, true);
                Proto.Require(requested.Contains(contact.Id) && seen.Add(contact.Id), "Foreign or duplicate contact");
                aligned &= requested[i] == contact.Id;
                contacts.Add(contact);
            }
            Proto.Require(!omitted || aligned, "Unavailable slot misaligned");
            Contacts = contacts.AsReadOnly();
            Results = results.AsReadOnly();
        }
    }

    public sealed class RoomMember
    {
        public string Id { get; }
        public string Nickname { get; }
        public string RoomName { get; }
        public uint Flags { get; }

        internal RoomMember(byte[] raw)
        {
            var p = new Proto(raw);
            Id = Proto.Identity(p.Text(1));
            Nickname = p.Text(2);
            RoomName = p.Text(3);
            Flags = p.UInt32(6);
            p.MaybeBytes(7);
        }
    }

    public sealed class RoomRoster
    {
        public string Id { get; }
        public uint Version { get; }
        public string Owner { get; }
        public IReadOnlyDictionary<string, RoomMember> Members { get; }
        public IReadOnlyList<string> Administrators { get; }
        public IReadOnlyList<string> FullIds { get; }

        private static List<string> ReadIds(Proto p, int tag, bool skipSentinels)
        {
            var seen = new HashSet<string>();
            var ids = new List<string>();
            int count = 0;
            foreach (var raw in p.Items(tag))
            {
                Proto.Require(++count <= 10000, "Excessive room identities");
                var name = new Proto(raw).Text(1);
                if (skipSentinels && string.IsNullOrEmpty(name)) continue;
                Proto.Identity(name, 256);
                Proto.Require(!name.Any(char.IsWhiteSpace) && seen.Add(name), "Invalid room identity");
                ids.Add(name);
            }
            return ids;
        }

        internal RoomRoster(string id, byte[] raw, RoomRoster previous = null)
        {
            var p = new Proto(raw);
            p.CheckStatus();
            var echo = p.Text(2);
            Proto.Require((echo == null || echo == id) && (previous == null || previous.Id == id),
                "Foreign room reply");
            Id = id;
            Version = p.UInt32(3);
            var list = p.Child(4);
            var members = new Dictionary<string, RoomMember>();
            foreach (var data in list.Items(2))
            {
                var member = new RoomMember(data);
                Proto.Require(members.Count < 10000 && !members.ContainsKey(member.Id), "Invalid room roster");
                members.Add(member.Id, member);
            }
            var count = list.Optional(1);
            Proto.Require(count == null || count == (ulong)members.Count, "Member count mismatch");
            var ids = ReadIds(p, 7, false);
            var fullCount = p.Optional(6);
            Proto.Require((fullCount ?? 0) == (ulong)ids.Count, "Full member count mismatch");
            FullIds = fullCount.HasValue ? ids.AsReadOnly() : previous?.FullIds;
            var owner = p.Text(5);
            Owner = string.IsNullOrEmpty(owner) ? previous?.Owner : owner;
            var admins = ReadIds(p, 9, true);
            Administrators = Proto.Narrow(p.Optional(8) ?? 0) != 0 ? admins.AsReadOnly() : previous?.Administrators;

            // A complete ID list is authoritative even if only some details changed.
            if (FullIds != null)
            {
                var allowed = new HashSet<string>(FullIds);
                if (previous != null)
                    foreach (var pair in previous.Members)
                        if (allowed.Contains(pair.Key) && !members.ContainsKey(pair.Key))
                            members.Add(pair.Key, pair.Value);
                foreach (var key in members.Keys.Where(k => !allowed.Contains(k)).ToList())
                    members.Remove(key);
            }
            Members = new System.Collections.ObjectModel.ReadOnlyDictionary<string, RoomMember>(members);
        }
    }
}
