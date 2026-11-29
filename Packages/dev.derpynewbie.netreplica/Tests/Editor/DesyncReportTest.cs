using NUnit.Framework;
using Report = DerpyNewbie.NetReplica.DesyncReport;

namespace DerpyNewbie.NetReplica.Tests.Editor
{
    public class DesyncReportTest
    {
        private static long[] Entry(long id, int owner, int ownershipVersion, int stateVersions, long checksum)
        {
            return new[] { id, owner, ownershipVersion, stateVersions, checksum };
        }

        [Test]
        public void EntriesRoundTrip()
        {
            var a = Entry(12, 3, 4, 17, 0xDEADBEEFL);
            var b = Entry(-((5L << 39) | 77), 5, 0, 0, 0);
            var data = new byte[64];
            var offset = Report.WriteEntry(data, 0, a);
            Assert.AreEqual(Report.GetEntrySize(a), offset);
            offset = Report.WriteEntry(data, offset, b);

            var read = new long[Report.EntrySize];
            var next = Report.ReadEntry(data, 0, offset, read);
            CollectionAssert.AreEqual(a, read);
            Assert.AreEqual(offset, Report.ReadEntry(data, next, offset, read));
            CollectionAssert.AreEqual(b, read);
        }

        [Test]
        public void TruncatedEntryIsRejected()
        {
            var data = new byte[32];
            var end = Report.WriteEntry(data, 0, Entry(1, 1, 1, 1, 0xFFFFFFFFL));
            Assert.AreEqual(-1, Report.ReadEntry(data, 0, end - 1, new long[Report.EntrySize]));
        }

        [Test]
        public void ChecksumOver32BitsIsRejected()
        {
            var data = new byte[32];
            var end = Report.WriteEntry(data, 0, Entry(1, 1, 1, 1, 1L << 33));
            Assert.AreEqual(-1, Report.ReadEntry(data, 0, end, new long[Report.EntrySize]));
        }

        [Test]
        public void Classification()
        {
            var local = Entry(1, 2, 3, 4, 99);
            Assert.AreEqual(Report.StatusSame, Report.Classify(local, Entry(1, 2, 3, 4, 99)));
            Assert.AreEqual(Report.StatusBehind, Report.Classify(local, Entry(1, 2, 3, 5, 98)), "state version differs");
            Assert.AreEqual(Report.StatusBehind, Report.Classify(local, Entry(1, 7, 4, 4, 99)), "ownership version differs");
            Assert.AreEqual(Report.StatusDesync, Report.Classify(local, Entry(1, 2, 3, 4, 98)), "same versions, other state");
            Assert.AreEqual(Report.StatusDesync, Report.Classify(local, Entry(1, 5, 3, 4, 99)), "same versions, other owner");
            Assert.AreEqual(Report.StatusMissing, Report.Classify(local, null));
            Assert.AreEqual(Report.StatusMissing, Report.Classify(null, local));
            Assert.AreEqual(Report.StatusUnknown, Report.Classify(null, null));
        }

        [Test]
        public void WorstPicksDesyncThenMissingThenBehind()
        {
            Assert.AreEqual(Report.StatusDesync, Report.Worst(Report.StatusMissing, Report.StatusDesync));
            Assert.AreEqual(Report.StatusMissing, Report.Worst(Report.StatusMissing, Report.StatusBehind));
            Assert.AreEqual(Report.StatusBehind, Report.Worst(Report.StatusSame, Report.StatusBehind));
            Assert.AreEqual(Report.StatusSame, Report.Worst(Report.StatusUnknown, Report.StatusSame));
        }

        [Test]
        public void UnorderedCombineIgnoresOrder()
        {
            var a = ReplicaChecksum.CombineUnordered(ReplicaChecksum.CombineUnordered(0, 0xFFFFFFF0L), 0x20);
            var b = ReplicaChecksum.CombineUnordered(ReplicaChecksum.CombineUnordered(0, 0x20), 0xFFFFFFF0L);
            Assert.AreEqual(a, b);
            Assert.AreEqual(0x10, a, "wraps at 32 bits");
        }
    }
}
