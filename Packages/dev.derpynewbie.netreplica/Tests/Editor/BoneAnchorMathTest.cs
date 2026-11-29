using NUnit.Framework;
using UnityEngine;
using M = DerpyNewbie.NetReplica.BoneAnchorMath;

namespace DerpyNewbie.NetReplica.Tests.Editor
{
    public class BoneAnchorMathTest
    {
        private const float Epsilon = 1e-4f;

        private static void AssertNear(Vector3 expected, Vector3 actual, string message = null)
        {
            Assert.Less((expected - actual).magnitude, Epsilon, $"{message}: expected {expected}, got {actual}");
        }

        private static void AssertNear(Quaternion expected, Quaternion actual, string message = null)
        {
            Assert.Less(Quaternion.Angle(expected, actual), 0.01f, $"{message}: expected {expected.eulerAngles}, got {actual.eulerAngles}");
        }

        [Test]
        public void BoneLocalRoundTrips()
        {
            var bonePos = new Vector3(1, 0.9f, -2);
            var boneRot = Quaternion.Euler(10, 70, -25);
            var worldPos = new Vector3(1.2f, 1f, -1.8f);
            var worldRot = Quaternion.Euler(-5, 120, 3);

            var localPos = M.ToBoneLocalPosition(bonePos, boneRot, worldPos);
            var localRot = M.ToBoneLocalRotation(boneRot, worldRot);
            AssertNear(worldPos, M.FromBoneLocalPosition(bonePos, boneRot, localPos));
            AssertNear(worldRot, M.FromBoneLocalRotation(boneRot, localRot));
        }

        [Test]
        public void OffsetFollowsTheBone()
        {
            // Calibrated standing, then the hips turn 90 degrees: the anchor turns with them
            var bonePos = new Vector3(0, 1, 0);
            var localPos = M.ToBoneLocalPosition(bonePos, Quaternion.identity, new Vector3(0.2f, 1, 0));
            var turned = Quaternion.Euler(0, 90, 0);
            AssertNear(new Vector3(0, 1, -0.2f), M.FromBoneLocalPosition(bonePos, turned, localPos));
        }

        [Test]
        public void RigAxesDontChangeTheWorldPose()
        {
            // Two rigs whose hips bone points different local axes forward. The same body-space slot, calibrated
            // on each, lands on the same world pose for the same body pose.
            var bonePos = new Vector3(0, 0.95f, 0);
            var facing = Quaternion.Euler(0, 30, 0);
            var target = M.GetBodyTargetPosition(bonePos, facing, new Vector3(0.18f, 0, 0.05f), 1f);
            var targetRot = M.GetBodyTargetRotation(facing, new Vector3(0, 0, -90));

            foreach (var rigAxes in new[] { Quaternion.identity, Quaternion.Euler(-90, 0, 0), Quaternion.Euler(0, 180, 90) })
            {
                var boneRot = facing * rigAxes;
                var localPos = M.ToBoneLocalPosition(bonePos, boneRot, target);
                var localRot = M.ToBoneLocalRotation(boneRot, targetRot);
                AssertNear(target, M.FromBoneLocalPosition(bonePos, boneRot, localPos), $"rig {rigAxes.eulerAngles}");
                AssertNear(targetRot, M.FromBoneLocalRotation(boneRot, localRot), $"rig {rigAxes.eulerAngles}");
            }
        }

        [Test]
        public void BodyOffsetScalesWithEyeHeight()
        {
            Assert.AreEqual(1f, M.GetScale(1.6f), Epsilon);
            Assert.AreEqual(0.5f, M.GetScale(0.8f), Epsilon);
            Assert.AreEqual(1f, M.GetScale(0f), Epsilon, "no eye height yet");

            var offset = new Vector3(0.2f, 0, 0.1f);
            AssertNear(new Vector3(0.1f, 1, 0.05f), M.GetBodyTargetPosition(new Vector3(0, 1, 0), Quaternion.identity, offset, M.GetScale(0.8f)));
        }

        [Test]
        public void BodyOffsetFollowsTheFacing()
        {
            // Right of the player is +x facing +z; facing +x, right is -z
            var facing = Quaternion.Euler(0, 90, 0);
            AssertNear(new Vector3(0, 0, -0.2f), M.GetBodyTargetPosition(Vector3.zero, facing, new Vector3(0.2f, 0, 0), 1f));
        }

        [Test]
        public void AnchorIdsRoundTrip()
        {
            for (var player = 1; player < 3000; player += 97)
            for (var slot = 0; slot < M.MaxSlots; slot++)
            {
                var id = M.ToAnchorId(player, slot);
                Assert.AreNotEqual(M.InvalidAnchorId, id);
                Assert.AreEqual(player, M.GetPlayerIdFromAnchorId(id));
                Assert.AreEqual(slot, M.GetSlotFromAnchorId(id));
            }
        }
    }
}
