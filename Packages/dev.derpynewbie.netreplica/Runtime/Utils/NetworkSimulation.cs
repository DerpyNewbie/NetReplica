using System;
using JetBrains.Annotations;

namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// Pure parts of the debug-only network simulation: when a delayed event is released, where it goes in the
    /// release queue, and shuffling the records of a batch. See NetReplicaManager.SetNetworkSimulation.
    /// </summary>
    public static class NetworkSimulation
    {
        /// <summary>Time to release an event received at <paramref name="now"/>.</summary>
        /// <param name="random01">A random value from 0 to 1 that picks the jitter.</param>
        [PublicAPI]
        public static float GetReleaseTime(float now, int latencyMs, int jitterMs, float random01)
        {
            if (latencyMs < 0) latencyMs = 0;
            if (jitterMs < 0) jitterMs = 0;
            if (random01 < 0) random01 = 0;
            if (random01 > 1) random01 = 1;
            return now + (latencyMs + jitterMs * random01) / 1000f;
        }

        /// <summary>
        /// Index to insert <paramref name="releaseTime"/> at so the first <paramref name="count"/> times stay in
        /// order, after any equal time, so events due together keep their arrival order.
        /// </summary>
        [PublicAPI]
        public static int FindInsertIndex(float[] releaseTimes, int count, float releaseTime)
        {
            var low = 0;
            var high = count;
            while (low < high)
            {
                var mid = (low + high) / 2;
                if (releaseTimes[mid] <= releaseTime) low = mid + 1;
                else high = mid;
            }

            return low;
        }

        /// <summary>Next value of a 31-bit linear congruential generator, so a seed always gives the same order.</summary>
        [PublicAPI]
        public static int NextRandom(int state)
        {
            return (int)((state * 1103515245L + 12345L) & 0x7FFFFFFFL);
        }

        /// <summary>
        /// The records of <paramref name="batch"/> in an order picked by <paramref name="seed"/>, each record
        /// unchanged. Returns the batch itself if it has fewer than two records or is malformed.
        /// </summary>
        [PublicAPI]
        public static byte[] ShuffleRecords([CanBeNull] byte[] batch, int seed)
        {
            var count = ReplicaBatchCodec.CountRecords(batch);
            if (count < 2) return batch;

            var starts = new int[count];
            var ends = new int[count];
            var header = new long[ReplicaBatchCodec.HeaderSize];
            var offset = 0;
            for (var i = 0; i < count; i++)
            {
                starts[i] = offset;
                offset = ReplicaBatchCodec.ReadRecordHeader(batch, offset, header);
                ends[i] = offset;
            }

            // Fisher-Yates over the record indices
            var order = new int[count];
            for (var i = 0; i < count; i++) order[i] = i;
            var state = seed & 0x7FFFFFFF;
            for (var i = count - 1; i > 0; i--)
            {
                state = NextRandom(state);
                var j = state % (i + 1);
                var swap = order[i];
                order[i] = order[j];
                order[j] = swap;
            }

            var result = new byte[batch.Length];
            var write = 0;
            for (var i = 0; i < count; i++)
            {
                var r = order[i];
                var length = ends[r] - starts[r];
                Array.Copy(batch, starts[r], result, write, length);
                write += length;
            }

            return result;
        }
    }
}
