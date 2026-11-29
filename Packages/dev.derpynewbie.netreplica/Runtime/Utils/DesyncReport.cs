using JetBrains.Annotations;

namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// Wire format and comparison for the desync checker: each client reports, per replica, its owner, ownership
    /// version, the sum of its behaviours' state versions and a checksum of their states, and the client that asked
    /// compares every report with its own.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A report payload is a header (requester player id, varint) followed by entries. An entry is five varints:
    /// network id (zigzag), owner id, ownership version, state version sum, checksum.
    /// </para>
    /// <para>
    /// A replica's values are read into a <c>long[]</c> indexed by the Entry* constants.
    /// </para>
    /// </remarks>
    public static class DesyncReport
    {
        public const int EntryNetworkId = 0;
        public const int EntryOwnerId = 1;
        public const int EntryOwnershipVersion = 2;
        public const int EntryStateVersionSum = 3;
        public const int EntryChecksum = 4;
        public const int EntrySize = 5;

        /// <summary>No check ran, or the replica wasn't part of it.</summary>
        public const int StatusUnknown = 0;
        /// <summary>Same owner, versions and checksum.</summary>
        public const int StatusSame = 1;
        /// <summary>A version differs: a change is probably still on its way. Check again.</summary>
        public const int StatusBehind = 2;
        /// <summary>Same versions but a different owner or state: the clients disagree.</summary>
        public const int StatusDesync = 3;
        /// <summary>One side doesn't have the replica.</summary>
        public const int StatusMissing = 4;

        [PublicAPI]
        public static int GetEntrySize(long[] entry)
        {
            return ReplicaBatchCodec.GetVarIntSize(ReplicaBatchCodec.ZigZagEncode(entry[EntryNetworkId])) +
                   ReplicaBatchCodec.GetVarIntSize(entry[EntryOwnerId]) +
                   ReplicaBatchCodec.GetVarIntSize(entry[EntryOwnershipVersion]) +
                   ReplicaBatchCodec.GetVarIntSize(entry[EntryStateVersionSum]) +
                   ReplicaBatchCodec.GetVarIntSize(entry[EntryChecksum]);
        }

        /// <summary>Writes <paramref name="entry"/>. Returns the offset after it.</summary>
        [PublicAPI]
        public static int WriteEntry(byte[] data, int offset, long[] entry)
        {
            offset = ReplicaBatchCodec.WriteVarInt(data, offset, ReplicaBatchCodec.ZigZagEncode(entry[EntryNetworkId]));
            offset = ReplicaBatchCodec.WriteVarInt(data, offset, entry[EntryOwnerId]);
            offset = ReplicaBatchCodec.WriteVarInt(data, offset, entry[EntryOwnershipVersion]);
            offset = ReplicaBatchCodec.WriteVarInt(data, offset, entry[EntryStateVersionSum]);
            return ReplicaBatchCodec.WriteVarInt(data, offset, entry[EntryChecksum]);
        }

        /// <summary>Reads an entry into <paramref name="entry"/>. Returns the offset after it, or -1 if malformed.</summary>
        [PublicAPI]
        public static int ReadEntry(byte[] data, int offset, int end, long[] entry)
        {
            offset = ReplicaBatchCodec.ReadVarInt(data, offset, end, entry, EntryNetworkId);
            if (offset < 0) return -1;
            entry[EntryNetworkId] = ReplicaBatchCodec.ZigZagDecode(entry[EntryNetworkId]);
            for (var i = EntryOwnerId; i < EntrySize; i++)
            {
                offset = ReplicaBatchCodec.ReadVarInt(data, offset, end, entry, i);
                if (offset < 0 || entry[i] < 0 || entry[i] > 0xFFFFFFFFL) return -1;
            }

            return offset;
        }

        /// <summary>
        /// Status of a replica between the local entry and a remote one; either is null when that side doesn't
        /// have it. See the Status* constants.
        /// </summary>
        [PublicAPI]
        public static int Classify([CanBeNull] long[] local, [CanBeNull] long[] remote)
        {
            if (local == null && remote == null) return StatusUnknown;
            if (local == null || remote == null) return StatusMissing;

            if (local[EntryOwnershipVersion] != remote[EntryOwnershipVersion] ||
                local[EntryStateVersionSum] != remote[EntryStateVersionSum])
                return StatusBehind;

            if (local[EntryOwnerId] != remote[EntryOwnerId] || local[EntryChecksum] != remote[EntryChecksum])
                return StatusDesync;

            return StatusSame;
        }

        /// <summary>The more serious of two statuses: Desync, then Missing, then Behind, then Same.</summary>
        [PublicAPI]
        public static int Worst(int a, int b)
        {
            return GetSeverity(a) >= GetSeverity(b) ? a : b;
        }

        private static int GetSeverity(int status)
        {
            switch (status)
            {
                case StatusDesync: return 4;
                case StatusMissing: return 3;
                case StatusBehind: return 2;
                case StatusSame: return 1;
                default: return 0;
            }
        }

        [PublicAPI]
        public static string GetStatusName(int status)
        {
            switch (status)
            {
                case StatusSame: return "same";
                case StatusBehind: return "behind";
                case StatusDesync: return "DESYNC";
                case StatusMissing: return "missing";
                default: return "-";
            }
        }
    }
}
