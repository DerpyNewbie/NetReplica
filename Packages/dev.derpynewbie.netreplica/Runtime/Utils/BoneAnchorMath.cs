using JetBrains.Annotations;
using UnityEngine;

namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// Pose math and ids for <see cref="ReplicatedBoneAnchor"/> (the bone-local math is shared with
    /// <see cref="ReplicatedHand"/>), kept apart so EditMode tests can call it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A slot is authored in body space: an offset from its bone along the player's facing, in metres for an
    /// avatar with a <see cref="ReferenceEyeHeight"/> eye height, scaled by the avatar's eye height. The player
    /// turns that into an offset in the bone's local space with their own avatar's rig, and every client places
    /// the anchor at the bone plus that offset. Bone axes differ between rigs, so only the bone-local form is the
    /// same on every client that loads the same avatar.
    /// </para>
    /// </remarks>
    public static class BoneAnchorMath
    {
        /// <summary>Eye height the body-space offsets are authored for, in metres.</summary>
        public const float ReferenceEyeHeight = 1.6f;

        /// <summary>Anchor id bits used for the slot: 16 slots per player.</summary>
        public const int SlotBits = 4;
        public const int SlotMask = (1 << SlotBits) - 1;
        public const int MaxSlots = 1 << SlotBits;
        /// <summary>Anchor id meaning "no anchor". Player ids start at 1, so valid ids are at least 16.</summary>
        public const int InvalidAnchorId = 0;

        /// <summary>Scale for body-space offsets on an avatar with eye height <paramref name="eyeHeight"/>.</summary>
        [PublicAPI]
        public static float GetScale(float eyeHeight)
        {
            return eyeHeight > 0.01f ? eyeHeight / ReferenceEyeHeight : 1f;
        }

        /// <summary>World position of a body-space offset from <paramref name="origin"/> along the player's facing.</summary>
        [PublicAPI]
        public static Vector3 GetBodyTargetPosition(Vector3 origin, Quaternion facing, Vector3 bodyOffset, float scale)
        {
            return origin + facing * (bodyOffset * scale);
        }

        /// <summary>World rotation of a body-space rotation (Euler angles) relative to the player's facing.</summary>
        [PublicAPI]
        public static Quaternion GetBodyTargetRotation(Quaternion facing, Vector3 bodyEuler)
        {
            return facing * Quaternion.Euler(bodyEuler);
        }

        [PublicAPI]
        public static Vector3 ToBoneLocalPosition(Vector3 bonePosition, Quaternion boneRotation, Vector3 worldPosition)
        {
            return Quaternion.Inverse(boneRotation) * (worldPosition - bonePosition);
        }

        [PublicAPI]
        public static Quaternion ToBoneLocalRotation(Quaternion boneRotation, Quaternion worldRotation)
        {
            return Quaternion.Inverse(boneRotation) * worldRotation;
        }

        [PublicAPI]
        public static Vector3 FromBoneLocalPosition(Vector3 bonePosition, Quaternion boneRotation, Vector3 localPosition)
        {
            return bonePosition + boneRotation * localPosition;
        }

        [PublicAPI]
        public static Quaternion FromBoneLocalRotation(Quaternion boneRotation, Quaternion localRotation)
        {
            return boneRotation * localRotation;
        }

        [PublicAPI]
        public static int ToAnchorId(int playerId, int slot)
        {
            return (playerId << SlotBits) | (slot & SlotMask);
        }

        [PublicAPI]
        public static int GetPlayerIdFromAnchorId(int anchorId)
        {
            return anchorId >> SlotBits;
        }

        [PublicAPI]
        public static int GetSlotFromAnchorId(int anchorId)
        {
            return anchorId & SlotMask;
        }
    }
}
