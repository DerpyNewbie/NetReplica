using NUnit.Framework;
using UnityEngine;
using Codec = DerpyNewbie.NetReplica.ReplicatedEventCodec;

namespace DerpyNewbie.NetReplica.Tests.Editor
{
    public class ReplicatedEventCodecTest
    {
        private static object RoundTrip(object value, int tag)
        {
            var tags = new[] { tag };
            var data = Codec.Encode(new[] { value }, tags, 0);
            Assert.IsNotNull(data, "encode failed");
            var decoded = Codec.Decode(data, tags, 0, 1);
            Assert.IsNotNull(decoded, "decode failed");
            return decoded[0];
        }

        [Test]
        public void FixedSizeTypesRoundTrip()
        {
            Assert.AreEqual(true, RoundTrip(true, Codec.ArgBool));
            Assert.AreEqual((byte)200, RoundTrip((byte)200, Codec.ArgByte));
            Assert.AreEqual((sbyte)-100, RoundTrip((sbyte)-100, Codec.ArgSByte));
            Assert.AreEqual((short)-30000, RoundTrip((short)-30000, Codec.ArgShort));
            Assert.AreEqual((ushort)60000, RoundTrip((ushort)60000, Codec.ArgUShort));
            Assert.AreEqual(int.MinValue, RoundTrip(int.MinValue, Codec.ArgInt));
            Assert.AreEqual(uint.MaxValue, RoundTrip(uint.MaxValue, Codec.ArgUInt));
            Assert.AreEqual(long.MinValue, RoundTrip(long.MinValue, Codec.ArgLong));
            Assert.AreEqual(ulong.MaxValue, RoundTrip(ulong.MaxValue, Codec.ArgULong));
            Assert.AreEqual(1.5f, RoundTrip(1.5f, Codec.ArgFloat));
            Assert.AreEqual(-2.25d, RoundTrip(-2.25d, Codec.ArgDouble));
            Assert.AreEqual(new Vector2(1, 2), RoundTrip(new Vector2(1, 2), Codec.ArgVector2));
            Assert.AreEqual(new Vector3(1, 2, 3), RoundTrip(new Vector3(1, 2, 3), Codec.ArgVector3));
            Assert.AreEqual(new Vector4(1, 2, 3, 4), RoundTrip(new Vector4(1, 2, 3, 4), Codec.ArgVector4));
            Assert.AreEqual(new Quaternion(0.1f, 0.2f, 0.3f, 0.9f),
                RoundTrip(new Quaternion(0.1f, 0.2f, 0.3f, 0.9f), Codec.ArgQuaternion));
            Assert.AreEqual(new Color(0.1f, 0.2f, 0.3f, 0.4f),
                RoundTrip(new Color(0.1f, 0.2f, 0.3f, 0.4f), Codec.ArgColor));
        }

        [Test]
        public void StringRoundTripsIncludingNull()
        {
            Assert.AreEqual("hello, 世界", RoundTrip("hello, 世界", Codec.ArgString));
            Assert.AreEqual("", RoundTrip("", Codec.ArgString));
            Assert.IsNull(RoundTrip(null, Codec.ArgString));
        }

        [Test]
        public void ByteArrayRoundTrips()
        {
            var bytes = new byte[] { 0, 1, 2, 250, 255 };
            CollectionAssert.AreEqual(bytes, (byte[])RoundTrip(bytes, Codec.ArgByteArray));
        }

        [Test]
        public void EmptyByteArrayStaysEmptyNotNull()
        {
            var decoded = RoundTrip(new byte[0], Codec.ArgByteArray);
            Assert.IsNotNull(decoded);
            Assert.AreEqual(0, ((byte[])decoded).Length);
        }

        [Test]
        public void NullByteArrayRoundTripsAsNull()
        {
            Assert.IsNull(RoundTrip(null, Codec.ArgByteArray));
        }

        [Test]
        public void ByteArrayIsCopiedNotShared()
        {
            var bytes = new byte[] { 1, 2, 3 };
            var tags = new[] { Codec.ArgByteArray };
            var data = Codec.Encode(new object[] { bytes }, tags, 0);
            bytes[0] = 99;
            var decoded = (byte[])Codec.Decode(data, tags, 0, 1)[0];
            Assert.AreEqual(1, decoded[0]);
        }

        [Test]
        public void ByteArrayTagIsKnownAndNullable()
        {
            Assert.AreEqual(Codec.ArgByteArray, Codec.GetTagForType(typeof(byte[])));
            Assert.AreEqual(Codec.ArgByteArray, Codec.GetTag(new byte[1]));
            Assert.IsTrue(Codec.IsNullableTag(Codec.ArgByteArray));
        }

        [Test]
        public void MixedArgumentsRoundTripInOrder()
        {
            var tags = new[] { Codec.ArgInt, Codec.ArgByteArray, Codec.ArgString, Codec.ArgVector3, Codec.ArgByteArray };
            var args = new object[] { 42, new byte[] { 7, 8 }, "x", new Vector3(4, 5, 6), null };
            var decoded = Codec.Decode(Codec.Encode(args, tags, 0), tags, 0, tags.Length);
            Assert.IsNotNull(decoded);
            Assert.AreEqual(42, decoded[0]);
            CollectionAssert.AreEqual(new byte[] { 7, 8 }, (byte[])decoded[1]);
            Assert.AreEqual("x", decoded[2]);
            Assert.AreEqual(new Vector3(4, 5, 6), decoded[3]);
            Assert.IsNull(decoded[4]);
        }

        [Test]
        public void TagStartOffsetSelectsTheRightParameters()
        {
            // Two events share one tag table, as the baked table does; event 2's parameters start at index 1
            var tags = new[] { Codec.ArgFloat, Codec.ArgByteArray, Codec.ArgInt };
            var args = new object[] { new byte[] { 9 }, 5 };
            var decoded = Codec.Decode(Codec.Encode(args, tags, 1), tags, 1, 2);
            Assert.IsNotNull(decoded);
            CollectionAssert.AreEqual(new byte[] { 9 }, (byte[])decoded[0]);
            Assert.AreEqual(5, decoded[1]);
        }

        [Test]
        public void TruncatedPayloadIsRejected()
        {
            var tags = new[] { Codec.ArgByteArray };
            var data = Codec.Encode(new object[] { new byte[] { 1, 2, 3, 4 } }, tags, 0);
            var cut = new byte[data.Length - 1];
            System.Array.Copy(data, cut, cut.Length);
            Assert.IsNull(Codec.Decode(cut, tags, 0, 1));
        }

        [Test]
        public void TrailingBytesAreRejected()
        {
            var tags = new[] { Codec.ArgInt };
            var data = Codec.Encode(new object[] { 1 }, tags, 0);
            var longer = new byte[data.Length + 1];
            System.Array.Copy(data, longer, data.Length);
            Assert.IsNull(Codec.Decode(longer, tags, 0, 1));
        }

        [Test]
        public void NegativeLengthOtherThanNullIsRejected()
        {
            var tags = new[] { Codec.ArgByteArray };
            var data = System.BitConverter.GetBytes(-2);
            Assert.IsNull(Codec.Decode(data, tags, 0, 1));
        }

        [Test]
        public void LengthPastTheEndIsRejected()
        {
            var tags = new[] { Codec.ArgByteArray };
            var data = new byte[4 + 2];
            System.Array.Copy(System.BitConverter.GetBytes(100), data, 4);
            Assert.IsNull(Codec.Decode(data, tags, 0, 1));
        }
    }
}
