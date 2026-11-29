using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Sim = DerpyNewbie.NetReplica.NetworkSimulation;

namespace DerpyNewbie.NetReplica.Tests.Editor
{
    public class NetworkSimulationTest
    {
        private static byte[] MakeBatch(int records)
        {
            var data = new byte[1000];
            var offset = 0;
            for (var i = 0; i < records; i++)
                offset = ReplicaBatchCodec.WriteRecord(data, offset, i + 1, 1, i % 256, 0, new[] { (byte)i, (byte)(i * 3) });
            var batch = new byte[offset];
            System.Array.Copy(data, batch, offset);
            return batch;
        }

        private static List<long> ReadIds(byte[] batch)
        {
            var ids = new List<long>();
            var header = new long[ReplicaBatchCodec.HeaderSize];
            var offset = 0;
            while (offset < batch.Length)
            {
                offset = ReplicaBatchCodec.ReadRecordHeader(batch, offset, header);
                Assert.GreaterOrEqual(offset, 0, "shuffled batch is malformed");
                var payload = ReplicaBatchCodec.CopyPayload(batch, header);
                var i = (int)header[ReplicaBatchCodec.HeaderNetworkId] - 1;
                CollectionAssert.AreEqual(new[] { (byte)i, (byte)(i * 3) }, payload, "record content changed");
                ids.Add(header[ReplicaBatchCodec.HeaderNetworkId]);
            }

            return ids;
        }

        [Test]
        public void ShuffleKeepsEveryRecordIntact()
        {
            var batch = MakeBatch(20);
            var shuffled = Sim.ShuffleRecords(batch, 12345);
            Assert.AreEqual(batch.Length, shuffled.Length);
            var ids = ReadIds(shuffled);
            CollectionAssert.AreEquivalent(Enumerable.Range(1, 20).Select(i => (long)i), ids);
            CollectionAssert.AreNotEqual(Enumerable.Range(1, 20).Select(i => (long)i), ids, "order should change");
        }

        [Test]
        public void SameSeedSameOrder()
        {
            var batch = MakeBatch(10);
            CollectionAssert.AreEqual(Sim.ShuffleRecords(batch, 7), Sim.ShuffleRecords(batch, 7));
            CollectionAssert.AreNotEqual(Sim.ShuffleRecords(batch, 7), Sim.ShuffleRecords(batch, 8));
        }

        [Test]
        public void ShortOrMalformedBatchIsReturnedAsIs()
        {
            var one = MakeBatch(1);
            Assert.AreSame(one, Sim.ShuffleRecords(one, 1));
            var bad = new byte[] { 2, 1, 0 };
            Assert.AreSame(bad, Sim.ShuffleRecords(bad, 1));
            Assert.IsNull(Sim.ShuffleRecords(null, 1));
        }

        [Test]
        public void ReleaseTimeStaysInRange()
        {
            Assert.AreEqual(10.1f, Sim.GetReleaseTime(10f, 100, 200, 0f), 1e-5f);
            Assert.AreEqual(10.3f, Sim.GetReleaseTime(10f, 100, 200, 1f), 1e-5f);
            Assert.AreEqual(10.2f, Sim.GetReleaseTime(10f, 100, 200, 0.5f), 1e-5f);
            Assert.AreEqual(10f, Sim.GetReleaseTime(10f, -5, -5, 2f), 1e-5f);
        }

        [Test]
        public void InsertKeepsTimeOrderAndArrivalOrderForTies()
        {
            var times = new float[8];
            var arrivals = new int[8];
            var count = 0;
            var input = new[] { 3f, 1f, 2f, 1f, 3f, 0.5f };
            for (var a = 0; a < input.Length; a++)
            {
                var at = Sim.FindInsertIndex(times, count, input[a]);
                System.Array.Copy(times, at, times, at + 1, count - at);
                System.Array.Copy(arrivals, at, arrivals, at + 1, count - at);
                times[at] = input[a];
                arrivals[at] = a;
                count++;
            }

            CollectionAssert.AreEqual(new[] { 0.5f, 1f, 1f, 2f, 3f, 3f }, times.Take(count));
            CollectionAssert.AreEqual(new[] { 5, 1, 3, 2, 0, 4 }, arrivals.Take(count));
        }

        [Test]
        public void RandomStaysNonNegative()
        {
            var state = 1;
            for (var i = 0; i < 1000; i++)
            {
                state = Sim.NextRandom(state);
                Assert.GreaterOrEqual(state, 0);
            }
        }
    }
}
