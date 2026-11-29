using System.Collections.Generic;
using NUnit.Framework;
using Ranges = DerpyNewbie.NetReplica.DespawnRanges;

namespace DerpyNewbie.NetReplica.Tests.Editor
{
    public class DespawnRangesTest
    {
        private static string Describe(long[] ranges)
        {
            var parts = new List<string>();
            for (var i = 0; i < Ranges.GetCount(ranges); i++)
                parts.Add($"[{Ranges.GetStart(ranges, i)},{Ranges.GetEnd(ranges, i)})");
            return string.Join(" ", parts);
        }

        [Test]
        public void InOrderDespawnsFoldIntoOneRange()
        {
            var ranges = Ranges.Create();
            for (long i = 1; i <= 1000; i++) ranges = Ranges.Add(ranges, i);
            Assert.AreEqual("[1,1001)", Describe(ranges));
            Assert.IsTrue(Ranges.Contains(ranges, 1));
            Assert.IsTrue(Ranges.Contains(ranges, 1000));
            Assert.IsFalse(Ranges.Contains(ranges, 0));
            Assert.IsFalse(Ranges.Contains(ranges, 1001));
        }

        [Test]
        public void GapsStaySeparateAndFillingMerges()
        {
            var ranges = Ranges.Create();
            foreach (var v in new long[] { 10, 1, 5, 3, 7 }) ranges = Ranges.Add(ranges, v);
            Assert.AreEqual("[1,2) [3,4) [5,6) [7,8) [10,11)", Describe(ranges));

            ranges = Ranges.Add(ranges, 2);
            Assert.AreEqual("[1,4) [5,6) [7,8) [10,11)", Describe(ranges));
            ranges = Ranges.Add(ranges, 4);
            ranges = Ranges.Add(ranges, 6);
            Assert.AreEqual("[1,8) [10,11)", Describe(ranges));
            Assert.IsFalse(Ranges.Contains(ranges, 8));
            Assert.IsFalse(Ranges.Contains(ranges, 9));
            Assert.IsTrue(Ranges.Contains(ranges, 10));
        }

        [Test]
        public void AddingTwiceChangesNothing()
        {
            var ranges = Ranges.Add(Ranges.Add(null, 5), 5);
            Assert.AreEqual("[5,6)", Describe(ranges));
            ranges = Ranges.AddRange(ranges, 3, 7);
            ranges = Ranges.AddRange(ranges, 4, 6);
            Assert.AreEqual("[3,7)", Describe(ranges));
        }

        [Test]
        public void RangeSpanningSeveralMergesThem()
        {
            var ranges = Ranges.Create();
            ranges = Ranges.AddRange(ranges, 0, 2);
            ranges = Ranges.AddRange(ranges, 4, 6);
            ranges = Ranges.AddRange(ranges, 8, 10);
            ranges = Ranges.AddRange(ranges, 20, 30);
            ranges = Ranges.AddRange(ranges, 1, 9);
            Assert.AreEqual("[0,10) [20,30)", Describe(ranges));
        }

        [Test]
        public void EmptyRangeIsIgnored()
        {
            var ranges = Ranges.AddRange(Ranges.Create(), 5, 5);
            Assert.AreEqual(0, Ranges.GetCount(ranges));
            Assert.IsFalse(Ranges.Contains(ranges, 5));
            Assert.IsFalse(Ranges.Contains(null, 5));
        }

        [Test]
        public void GrowsPastInitialCapacityKeepingOrder()
        {
            var ranges = Ranges.Create();
            for (long i = 40; i > 0; i -= 2) ranges = Ranges.Add(ranges, i);
            Assert.AreEqual(20, Ranges.GetCount(ranges));
            for (long i = 1; i <= 41; i++)
                Assert.AreEqual(i % 2 == 0, Ranges.Contains(ranges, i), $"value {i}");
            for (var i = 1; i < Ranges.GetCount(ranges); i++)
                Assert.Less(Ranges.GetEnd(ranges, i - 1), Ranges.GetStart(ranges, i));
        }

        [Test]
        public void LargeCountersWork()
        {
            const long max = (1L << 39) - 1;
            var ranges = Ranges.Add(Ranges.Create(), max);
            Assert.IsTrue(Ranges.Contains(ranges, max));
            Assert.IsFalse(Ranges.Contains(ranges, max - 1));
        }

        [Test]
        public void EntriesRoundTrip()
        {
            var data = new byte[64];
            var offset = Ranges.WriteEntry(data, 0, 3, 1, 1001);
            Assert.AreEqual(Ranges.GetEntrySize(3, 1, 1001), offset);
            offset = Ranges.WriteEntry(data, offset, 70000, (1L << 39) - 5, (1L << 39) - 1);

            var entry = new long[Ranges.EntrySize];
            var next = Ranges.ReadEntry(data, 0, offset, entry);
            Assert.AreEqual(3, entry[Ranges.EntryPlayerId]);
            Assert.AreEqual(1, entry[Ranges.EntryStart]);
            Assert.AreEqual(1001, entry[Ranges.EntryEnd]);
            Assert.AreEqual(offset, Ranges.ReadEntry(data, next, offset, entry));
            Assert.AreEqual(70000, entry[Ranges.EntryPlayerId]);
            Assert.AreEqual((1L << 39) - 5, entry[Ranges.EntryStart]);
            Assert.AreEqual((1L << 39) - 1, entry[Ranges.EntryEnd]);
        }

        [Test]
        public void MalformedEntriesAreRejected()
        {
            var entry = new long[Ranges.EntrySize];
            var data = new byte[16];

            // Player id 0
            var end = Ranges.WriteEntry(data, 0, 0, 1, 2);
            Assert.AreEqual(-1, Ranges.ReadEntry(data, 0, end, entry));

            // Empty range
            var offset = ReplicaBatchCodec.WriteVarInt(data, 0, 1);
            offset = ReplicaBatchCodec.WriteVarInt(data, offset, 5);
            offset = ReplicaBatchCodec.WriteVarInt(data, offset, 0);
            Assert.AreEqual(-1, Ranges.ReadEntry(data, 0, offset, entry));

            // Truncated
            end = Ranges.WriteEntry(data, 0, 1, 1, 300);
            Assert.AreEqual(-1, Ranges.ReadEntry(data, 0, end - 1, entry));
        }
    }
}
