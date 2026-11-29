using NUnit.Framework;
using UnityEngine;

namespace DerpyNewbie.NetReplica.Tests.Editor
{
    public class VersionedStateTest
    {
        [Test]
        public void HigherVersionWins()
        {
            Assert.IsTrue(VersionedState.IsNewer(2, 1, 1, 5));
            Assert.IsFalse(VersionedState.IsNewer(1, 5, 2, 1));
        }

        [Test]
        public void SameVersionGoesToHigherWriter()
        {
            Assert.IsTrue(VersionedState.IsNewer(3, 7, 3, 2));
            Assert.IsFalse(VersionedState.IsNewer(3, 2, 3, 7));
        }

        [Test]
        public void SameVersionAndWriterIsNotNewer()
        {
            Assert.IsFalse(VersionedState.IsNewer(3, 2, 3, 2));
            Assert.IsFalse(VersionedState.IsNewer(0, 0, 0, 0));
        }

        [Test]
        public void AnyOrderSettlesOnTheSameState()
        {
            // Three concurrent changes, applied in every order, always end on (5, 9)
            var changes = new[] { new[] { 5, 3 }, new[] { 5, 9 }, new[] { 4, 20 } };
            int[][] orders = { new[] { 0, 1, 2 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 }, new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 2, 1, 0 } };
            foreach (var order in orders)
            {
                int version = 0, writer = 0;
                foreach (var i in order)
                {
                    if (!VersionedState.IsNewer(changes[i][0], changes[i][1], version, writer)) continue;
                    version = changes[i][0];
                    writer = changes[i][1];
                }

                Assert.AreEqual(5, version);
                Assert.AreEqual(9, writer);
            }
        }
    }

    public class ReplicaChecksumTest
    {
        [Test]
        public void MatchesFnv1aOfTheBytes()
        {
            // FNV-1a 32 of "a" is 0xE40C292C
            Assert.AreEqual(0xE40C292CL, ReplicaChecksum.MixByte(ReplicaChecksum.Seed, 'a'));
        }

        [Test]
        public void StaysWithin32BitsAndPositive()
        {
            var hash = ReplicaChecksum.Seed;
            for (var i = 0; i < 1000; i++)
            {
                hash = ReplicaChecksum.Mix(hash, i * 7919 - 500000);
                Assert.GreaterOrEqual(hash, 0);
                Assert.LessOrEqual(hash, 0xFFFFFFFFL);
            }
        }

        [Test]
        public void OrderAndValuesMatter()
        {
            var a = ReplicaChecksum.Mix(ReplicaChecksum.Mix(ReplicaChecksum.Seed, 1), 2);
            var b = ReplicaChecksum.Mix(ReplicaChecksum.Mix(ReplicaChecksum.Seed, 2), 1);
            Assert.AreNotEqual(a, b);
            Assert.AreEqual(a, ReplicaChecksum.Mix(ReplicaChecksum.Mix(ReplicaChecksum.Seed, 1), 2));
        }

        [Test]
        public void FloatsAndVectorsHashByBits()
        {
            var seed = ReplicaChecksum.Seed;
            Assert.AreEqual(ReplicaChecksum.MixFloat(seed, 1.5f), ReplicaChecksum.MixFloat(seed, 1.5f));
            Assert.AreNotEqual(ReplicaChecksum.MixFloat(seed, 0f), ReplicaChecksum.MixFloat(seed, -0f));
            Assert.AreNotEqual(ReplicaChecksum.MixVector3(seed, new Vector3(1, 2, 3)),
                ReplicaChecksum.MixVector3(seed, new Vector3(1, 2, 3.0001f)));
            Assert.AreEqual(ReplicaChecksum.MixQuaternion(seed, Quaternion.identity),
                ReplicaChecksum.MixQuaternion(seed, new Quaternion(0, 0, 0, 1)));
        }

        [Test]
        public void LongMixesAllEightBytes()
        {
            var seed = ReplicaChecksum.Seed;
            Assert.AreNotEqual(ReplicaChecksum.MixLong(seed, 1L << 40), ReplicaChecksum.MixLong(seed, 1L << 41));
            Assert.AreNotEqual(ReplicaChecksum.MixLong(seed, -1), ReplicaChecksum.MixLong(seed, long.MaxValue));
        }
    }
}
