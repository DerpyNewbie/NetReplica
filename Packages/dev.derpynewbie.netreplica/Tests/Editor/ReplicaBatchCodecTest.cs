using NUnit.Framework;
using Batch = DerpyNewbie.NetReplica.ReplicaBatchCodec;

namespace DerpyNewbie.NetReplica.Tests.Editor
{
    public class ReplicaBatchCodecTest
    {
        private static readonly long[] VarIntValues =
        {
            0, 1, 127, 128, 255, 300, 16383, 16384, int.MaxValue, (long)int.MaxValue + 1, uint.MaxValue,
            long.MaxValue, long.MinValue, -1, -2, int.MinValue,
        };

        [Test]
        public void ZigZagRoundTripsAndKeepsSmallNumbersSmall()
        {
            Assert.AreEqual(0, Batch.ZigZagEncode(0));
            Assert.AreEqual(1, Batch.ZigZagEncode(-1));
            Assert.AreEqual(2, Batch.ZigZagEncode(1));
            Assert.AreEqual(3, Batch.ZigZagEncode(-2));
            foreach (var value in VarIntValues)
                Assert.AreEqual(value, Batch.ZigZagDecode(Batch.ZigZagEncode(value)), $"value {value}");
        }

        [Test]
        public void VarIntRoundTripsWithPredictedSize()
        {
            foreach (var value in VarIntValues)
            {
                var data = new byte[Batch.MaxVarIntSize + 1];
                var end = Batch.WriteVarInt(data, 1, value);
                Assert.AreEqual(1 + Batch.GetVarIntSize(value), end, $"size of {value}");

                var result = new long[1];
                Assert.AreEqual(end, Batch.ReadVarInt(data, 1, data.Length, result, 0), $"read end of {value}");
                Assert.AreEqual(value, result[0]);
            }
        }

        [Test]
        public void VarIntSizes()
        {
            Assert.AreEqual(1, Batch.GetVarIntSize(0));
            Assert.AreEqual(1, Batch.GetVarIntSize(127));
            Assert.AreEqual(2, Batch.GetVarIntSize(128));
            Assert.AreEqual(5, Batch.GetVarIntSize(uint.MaxValue));
            Assert.AreEqual(10, Batch.GetVarIntSize(-1));
        }

        [Test]
        public void TruncatedOrOverlongVarIntIsRejected()
        {
            var result = new long[1];
            Assert.AreEqual(-1, Batch.ReadVarInt(new byte[] { 0x80, 0x80 }, 0, 2, result, 0));
            Assert.AreEqual(-1, Batch.ReadVarInt(new byte[0], 0, 0, result, 0));

            var overlong = new byte[11];
            for (var i = 0; i < overlong.Length; i++) overlong[i] = 0x80;
            Assert.AreEqual(-1, Batch.ReadVarInt(overlong, 0, overlong.Length, result, 0));

            // 10th byte may only carry the 64th bit
            var tooWide = new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x02 };
            Assert.AreEqual(-1, Batch.ReadVarInt(tooWide, 0, tooWide.Length, result, 0));
        }

        [Test]
        public void RecordsRoundTripInOrder()
        {
            var payloadA = new byte[] { 1, 2, 3 };
            var payloadB = new byte[300];
            for (var i = 0; i < payloadB.Length; i++) payloadB[i] = (byte)i;

            var data = new byte[Batch.MaxBatchSize];
            var offset = Batch.WriteRecord(data, 0, 42, 3, 7, 0, payloadA);
            Assert.AreEqual(Batch.GetRecordSize(42, 3, payloadA.Length), offset);
            var second = offset;
            offset = Batch.WriteRecord(data, offset, -((5L << 39) | 9), 1, 255, Batch.FlagOwnerOnly, payloadB);
            Assert.AreEqual(second + Batch.GetRecordSize(-((5L << 39) | 9), 1, payloadB.Length), offset);
            offset = Batch.WriteRecord(data, offset, 0, Batch.ManagerBehaviourId, 2, 0, null);

            var batch = new byte[offset];
            System.Array.Copy(data, batch, offset);
            Assert.AreEqual(3, Batch.CountRecords(batch));

            var header = new long[Batch.HeaderSize];
            var next = Batch.ReadRecordHeader(batch, 0, header);
            Assert.AreEqual(second, next);
            Assert.AreEqual(42, header[Batch.HeaderNetworkId]);
            Assert.AreEqual(3, header[Batch.HeaderBehaviourId]);
            Assert.AreEqual(7, header[Batch.HeaderEventIndex]);
            Assert.AreEqual(0, header[Batch.HeaderFlags]);
            CollectionAssert.AreEqual(payloadA, Batch.CopyPayload(batch, header));

            next = Batch.ReadRecordHeader(batch, next, header);
            Assert.AreEqual(-((5L << 39) | 9), header[Batch.HeaderNetworkId]);
            Assert.AreEqual(1, header[Batch.HeaderBehaviourId]);
            Assert.AreEqual(255, header[Batch.HeaderEventIndex]);
            Assert.AreEqual(Batch.FlagOwnerOnly, header[Batch.HeaderFlags]);
            CollectionAssert.AreEqual(payloadB, Batch.CopyPayload(batch, header));

            next = Batch.ReadRecordHeader(batch, next, header);
            Assert.AreEqual(batch.Length, next);
            Assert.AreEqual(Batch.ManagerBehaviourId, header[Batch.HeaderBehaviourId]);
            Assert.AreEqual(0, Batch.CopyPayload(batch, header).Length);
        }

        [Test]
        public void SceneObjectRecordHeaderIsSmall()
        {
            // Scene id below 64, behaviour 1, payload under 128 bytes: 5 bytes of header
            Assert.AreEqual(5 + 41, Batch.GetRecordSize(12, 1, 41));
        }

        [Test]
        public void PayloadPastTheEndIsRejected()
        {
            var data = new byte[16];
            var end = Batch.WriteRecord(data, 0, 1, 1, 0, 0, new byte[] { 9, 9, 9, 9 });
            var truncated = new byte[end - 1];
            System.Array.Copy(data, truncated, truncated.Length);

            Assert.AreEqual(-1, Batch.ReadRecordHeader(truncated, 0, new long[Batch.HeaderSize]));
            Assert.AreEqual(-1, Batch.CountRecords(truncated));
        }

        [Test]
        public void HeaderCutBeforeFlagsIsRejected()
        {
            // network id 1, behaviour 1, then only the event index
            Assert.AreEqual(-1, Batch.ReadRecordHeader(new byte[] { 2, 1, 0 }, 0, new long[Batch.HeaderSize]));
        }

        [Test]
        public void BehaviourIdOutsideIntIsRejected()
        {
            var data = new byte[32];
            var offset = Batch.WriteVarInt(data, 0, Batch.ZigZagEncode(1));
            offset = Batch.WriteVarInt(data, offset, (long)int.MaxValue + 1);
            data[offset++] = 0;
            data[offset++] = 0;
            offset = Batch.WriteVarInt(data, offset, 0);
            var record = new byte[offset];
            System.Array.Copy(data, record, offset);

            Assert.AreEqual(-1, Batch.ReadRecordHeader(record, 0, new long[Batch.HeaderSize]));
        }

        [Test]
        public void EmptyBatchHasNoRecords()
        {
            Assert.AreEqual(0, Batch.CountRecords(new byte[0]));
            Assert.AreEqual(-1, Batch.CountRecords(null));
        }

        [Test]
        public void SendRingAllowsNPerSecond()
        {
            // Steps of 1/32 s are exact in float
            const float step = 0.03125f;
            var times = Batch.CreateSendTimes(20);
            var head = 0;
            for (var i = 0; i < 20; i++)
            {
                Assert.IsTrue(Batch.HasFreeSendSlot(times, head, 10f + i * step), $"send {i}");
                head = Batch.RecordSend(times, head, 10f + i * step);
            }

            Assert.IsFalse(Batch.HasFreeSendSlot(times, head, 10.75f), "21st send in the same second");
            Assert.IsFalse(Batch.HasFreeSendSlot(times, head, 11f - step));
            Assert.IsTrue(Batch.HasFreeSendSlot(times, head, 11f), "a second after the oldest send");
            head = Batch.RecordSend(times, head, 11f);
            Assert.IsFalse(Batch.HasFreeSendSlot(times, head, 11f), "second oldest was at 10 + step");
            Assert.IsTrue(Batch.HasFreeSendSlot(times, head, 11f + step));
        }
    }
}
