using JetBrains.Annotations;
using UnityEngine;

namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// Where a desktop player's hand is: a fixed point in head space, so what they hold follows where they look.
    /// Used by <see cref="ReplicatedHand"/>; kept apart so EditMode tests can call it.
    /// </summary>
    public static class DesktopHandMath
    {
        /// <summary>
        /// The hand point for <paramref name="headPosition"/> and <paramref name="headRotation"/>:
        /// <paramref name="offset"/> (x right, y up, z forward, metres at a 1.6 m eye height) scaled by
        /// <paramref name="scale"/>, mirrored to the left for the left hand.
        /// </summary>
        [PublicAPI]
        public static Vector3 GetHandPosition(Vector3 headPosition, Quaternion headRotation, Vector3 offset,
            float scale, bool isLeft)
        {
            if (isLeft) offset.x = -offset.x;
            return headPosition + headRotation * (offset * scale);
        }

        /// <summary>The hand faces where the head looks (z forward, y up).</summary>
        [PublicAPI]
        public static Quaternion GetHandRotation(Quaternion headRotation)
        {
            return headRotation;
        }

        /// <summary>
        /// Turns a grip set up for VR hands (forward along +X, up along +Z, as VR tracking holds it) to the desktop
        /// hand's axes (forward +Z, up +Y), so a held gun points at the view's centre: in hand space, put it before the
        /// grip's offset.
        /// </summary>
        [PublicAPI]
        public static Quaternion GetGripRotation()
        {
            return Quaternion.LookRotation(Vector3.up, Vector3.right);
        }
    }
}
