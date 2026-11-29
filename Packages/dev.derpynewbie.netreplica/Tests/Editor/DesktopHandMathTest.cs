using NUnit.Framework;
using UnityEngine;

namespace DerpyNewbie.NetReplica.Tests.Editor
{
    public class DesktopHandMathTest
    {
        private static readonly Vector3 Offset = new Vector3(0.15f, -0.15f, 0.35f);

        private static void AssertNear(Vector3 expected, Vector3 actual)
        {
            Assert.Less((expected - actual).magnitude, 1e-4f, $"expected {expected}, got {actual}");
        }

        [Test]
        public void RightHandIsInFrontRightBelowTheView()
        {
            AssertNear(new Vector3(0.15f, 1.45f, 0.35f),
                DesktopHandMath.GetHandPosition(new Vector3(0, 1.6f, 0), Quaternion.identity, Offset, 1f, false));
        }

        [Test]
        public void LeftHandIsMirrored()
        {
            AssertNear(new Vector3(-0.15f, 1.45f, 0.35f),
                DesktopHandMath.GetHandPosition(new Vector3(0, 1.6f, 0), Quaternion.identity, Offset, 1f, true));
        }

        [Test]
        public void FollowsThePitchOfTheView()
        {
            // Looking 90 degrees down: forward is -y, down is -z... the hand goes below the head, not ahead of the feet
            var down = Quaternion.Euler(90, 0, 0);
            var hand = DesktopHandMath.GetHandPosition(Vector3.zero, down, new Vector3(0, 0, 0.35f), 1f, false);
            AssertNear(new Vector3(0, -0.35f, 0), hand);
            Assert.AreEqual(down, DesktopHandMath.GetHandRotation(down));
        }

        [Test]
        public void TurnsVRGripsToFaceTheView()
        {
            // A grip's forward (+X) and up (+Z) become the desktop hand's forward (+Z) and up (+Y)
            var grip = DesktopHandMath.GetGripRotation();
            AssertNear(Vector3.forward, grip * Vector3.right);
            AssertNear(Vector3.up, grip * Vector3.forward);
        }

        [Test]
        public void ScalesWithTheAvatar()
        {
            AssertNear(new Vector3(0.075f, -0.075f, 0.175f),
                DesktopHandMath.GetHandPosition(Vector3.zero, Quaternion.identity, Offset, 0.5f, false));
        }
    }
}
