using System;
using JetBrains.Annotations;

namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// A set of runtime id counters kept as merged half-open ranges <c>[start, end)</c>, so a player's whole despawn
    /// history usually folds into a few ranges however many objects came and went.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The set is a <c>long[]</c>: element 0 is the number of ranges n, then n pairs of start and end, sorted,
    /// never overlapping or touching. Spare capacity after the last pair is allowed. Adding may return a larger
    /// array, so always keep the return value. Plain arrays and static methods, so it runs in Udon and in EditMode
    /// tests alike.
    /// </para>
    /// <para>
    /// For the late-join snapshot, a range travels as an entry of three varints: player id, start, and length.
    /// </para>
    /// </remarks>
    public static class DespawnRanges
    {
        private const int InitialCapacity = 4;

        /// <summary>Values of an entry read by <see cref="ReadEntry"/>.</summary>
        public const int EntryPlayerId = 0;
        public const int EntryStart = 1;
        public const int EntryEnd = 2;
        public const int EntrySize = 3;

        [PublicAPI]
        public static long[] Create()
        {
            return new long[1 + 2 * InitialCapacity];
        }

        /// <summary>Number of ranges in the set.</summary>
        [PublicAPI]
        public static int GetCount([CanBeNull] long[] ranges)
        {
            return ranges == null ? 0 : (int)ranges[0];
        }

        [PublicAPI]
        public static long GetStart(long[] ranges, int index)
        {
            return ranges[1 + 2 * index];
        }

        [PublicAPI]
        public static long GetEnd(long[] ranges, int index)
        {
            return ranges[2 + 2 * index];
        }

        /// <summary>Whether <paramref name="value"/> is in the set.</summary>
        [PublicAPI]
        public static bool Contains([CanBeNull] long[] ranges, long value)
        {
            if (ranges == null) return false;

            // Last range starting at or before value
            var low = 0;
            var high = (int)ranges[0] - 1;
            while (low <= high)
            {
                var mid = (low + high) / 2;
                if (ranges[1 + 2 * mid] <= value) low = mid + 1;
                else high = mid - 1;
            }

            return high >= 0 && value < ranges[2 + 2 * high];
        }

        /// <summary>Adds <paramref name="value"/>. Returns the set, which may be a new array.</summary>
        [PublicAPI]
        public static long[] Add([CanBeNull] long[] ranges, long value)
        {
            return AddRange(ranges, value, value + 1);
        }

        /// <summary>
        /// Adds every value in <c>[start, end)</c>, merging with ranges it overlaps or touches. An empty range
        /// changes nothing. Returns the set, which may be a new array.
        /// </summary>
        [PublicAPI]
        public static long[] AddRange([CanBeNull] long[] ranges, long start, long end)
        {
            if (ranges == null) ranges = Create();
            if (end <= start) return ranges;

            var count = (int)ranges[0];

            // First range that isn't entirely before the new one (it touches or overlaps, or comes after)
            var first = 0;
            while (first < count && ranges[2 + 2 * first] < start) first++;
            // Ranges [first, last) touch or overlap the new one
            var last = first;
            while (last < count && ranges[1 + 2 * last] <= end) last++;

            if (first < last)
            {
                if (ranges[1 + 2 * first] < start) start = ranges[1 + 2 * first];
                if (ranges[2 + 2 * (last - 1)] > end) end = ranges[2 + 2 * (last - 1)];
            }

            var newCount = count - (last - first) + 1;
            var target = ranges;
            if (1 + 2 * newCount > ranges.Length)
            {
                target = new long[1 + 2 * Math.Max(newCount, count * 2)];
                Array.Copy(ranges, 1, target, 1, 2 * first);
            }

            // Move the ranges after the merged ones into place (Array.Copy handles the overlap)
            var tail = count - last;
            if (tail > 0) Array.Copy(ranges, 1 + 2 * last, target, 1 + 2 * (first + 1), 2 * tail);

            target[1 + 2 * first] = start;
            target[2 + 2 * first] = end;
            target[0] = newCount;
            return target;
        }

        #region Snapshot entries

        /// <summary>Bytes an entry takes, see <see cref="WriteEntry"/>.</summary>
        [PublicAPI]
        public static int GetEntrySize(int playerId, long start, long end)
        {
            return ReplicaBatchCodec.GetVarIntSize(playerId) + ReplicaBatchCodec.GetVarIntSize(start) +
                   ReplicaBatchCodec.GetVarIntSize(end - start);
        }

        /// <summary>Writes one range of <paramref name="playerId"/>. Returns the offset after it.</summary>
        [PublicAPI]
        public static int WriteEntry(byte[] data, int offset, int playerId, long start, long end)
        {
            offset = ReplicaBatchCodec.WriteVarInt(data, offset, playerId);
            offset = ReplicaBatchCodec.WriteVarInt(data, offset, start);
            return ReplicaBatchCodec.WriteVarInt(data, offset, end - start);
        }

        /// <summary>
        /// Reads one entry into <paramref name="entry"/> (indexed by the Entry* constants).
        /// </summary>
        /// <returns>The offset after it, or -1 if it is malformed: past the end, a bad player id, or an empty or
        /// negative range.</returns>
        [PublicAPI]
        public static int ReadEntry(byte[] data, int offset, int end, long[] entry)
        {
            offset = ReplicaBatchCodec.ReadVarInt(data, offset, end, entry, EntryPlayerId);
            if (offset < 0 || entry[EntryPlayerId] <= 0 || entry[EntryPlayerId] > int.MaxValue) return -1;
            offset = ReplicaBatchCodec.ReadVarInt(data, offset, end, entry, EntryStart);
            if (offset < 0 || entry[EntryStart] < 0) return -1;
            offset = ReplicaBatchCodec.ReadVarInt(data, offset, end, entry, EntryEnd);
            if (offset < 0) return -1;

            var length = entry[EntryEnd];
            if (length <= 0 || length > long.MaxValue - entry[EntryStart]) return -1;
            entry[EntryEnd] = entry[EntryStart] + length;
            return offset;
        }

        #endregion
    }
}
