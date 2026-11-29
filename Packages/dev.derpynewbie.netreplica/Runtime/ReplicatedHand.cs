using JetBrains.Annotations;
using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon.Common;

namespace DerpyNewbie.NetReplica
{
    public enum TrackingTarget
    {
        LeftHand,
        RightHand,
        Head,
    }

    /// <summary>
    /// Network replica of a player's hand. Spawned as a PlayerObject so every client has one per player per hand.
    /// The owner (local player) follows tracking data directly, remote clients reconstruct the hand position
    /// from avatar bones using the synced bone offset.
    /// </summary>
    /// <remarks>
    /// Unlike the rest of NetReplica, this uses manual Udon sync rather than replicated events, and needs no
    /// <see cref="ReplicatedObject"/> or <see cref="NetReplicaManager"/>: a PlayerObject is owned by its player for
    /// its whole life, so VRChat ownership is reliable here, and the synced offset is resent to late joiners by
    /// VRChat itself. For other body-attached points, see <see cref="ReplicatedBoneAnchor"/>.
    /// </remarks>
    [UdonBehaviourSyncMode(BehaviourSyncMode.Manual)]
    public class ReplicatedHand : UdonSharpBehaviour
    {
        private const string LogPrefix = "[<color=cyan>ReplicatedHand</color>] ";

        /// <summary>
        /// Hand id that represents "no hand". Player ids start at 1 so valid hand ids are always >= 2.
        /// </summary>
        public const int InvalidHandId = 0;


        [SerializeField] private HandType handType;
        [Tooltip("Desktop only: where this hand sits in head space (x right, y up, z forward, metres at a 1.6 m eye " +
                 "height; mirrored for the left hand), so a held object follows where the player looks.")]
        [SerializeField] private Vector3 desktopHandOffset = new Vector3(0.15f, -0.15f, 0.35f);

        [UdonSynced]
        private int _trackingTarget;

        private VRCPlayerApi _targetPlayer;
        private int _playerId;
        private bool _isLocal;
        private bool _initialized;
        private bool _hasOffset;
        private int _lastPoseUpdateFrame = -1;

        [PublicAPI] public HandType HandType => handType;
        [PublicAPI] public HumanBodyBones Bone { get; private set; }
        [PublicAPI] public VRCPlayerApi.TrackingDataType TrackingDataType { get; private set; }
        [PublicAPI] public VRCPlayerApi TargetPlayer => _targetPlayer;

        [PublicAPI] [field: UdonSynced]
        public Vector3 AvatarOffsetPosition { get; private set; }
        [PublicAPI] [field: UdonSynced]
        public Quaternion AvatarOffsetRotation { get; private set; }

        private void Start()
        {
            _targetPlayer = Networking.GetOwner(gameObject);
            _isLocal = _targetPlayer.isLocal;
            _playerId = _targetPlayer.playerId;
            TrackingDataType = HandType == HandType.LEFT ? VRCPlayerApi.TrackingDataType.LeftHand : VRCPlayerApi.TrackingDataType.RightHand;

            // Remote replicas need a sane bone before the first deserialization arrives
            ApplyTrackingTarget((TrackingTarget)_trackingTarget);
            _initialized = true;

            Recalibrate();

#if NETREPLICA_VERBOSE
            Debug.Log($"{LogPrefix}Created hand {HandType}:{GetHandId()} for {_targetPlayer.displayName} ({_playerId})");
#endif
        }

        public override void PostLateUpdate()
        {
            UpdatePose();
        }

        public override void OnAvatarChanged(VRCPlayerApi player)
        {
            if (player != _targetPlayer || !player.isLocal) return;

            // Bones aren't settled on the frame the avatar swaps
            SendCustomEventDelayedFrames(nameof(_Recalibrate), 2);
        }

        public override void OnAvatarEyeHeightChanged(VRCPlayerApi player, float prevEyeHeightAsMeters)
        {
            if (player != _targetPlayer || !player.isLocal) return;

            SendCustomEventDelayedFrames(nameof(_Recalibrate), 2);
        }

        public override void OnInputMethodChanged(VRCInputMethod inputMethod)
        {
            Recalibrate();
        }

        public override void OnDeserialization()
        {
            _hasOffset = true;
            ApplyTrackingTarget((TrackingTarget)_trackingTarget);
        }

        /// <summary>
        /// Moves this replica to the latest hand pose. Safe to call multiple times per frame;
        /// consumers should call this before reading the transform so update order does not matter.
        /// </summary>
        [PublicAPI]
        public void UpdatePose()
        {
            if (!_initialized || _lastPoseUpdateFrame == Time.frameCount) return;
            if (!Utilities.IsValid(_targetPlayer)) return;
            _lastPoseUpdateFrame = Time.frameCount;

            if (_isLocal)
            {
                if ((TrackingTarget)_trackingTarget == TrackingTarget.Head)
                {
                    transform.SetPositionAndRotation(GetDesktopHandPosition(), GetDesktopHandRotation());
                    return;
                }

                var tt = _targetPlayer.GetTrackingData(TrackingDataType);
                transform.SetPositionAndRotation(tt.position, tt.rotation * GetTrackingGripRotation());
                return;
            }

            var bonePos = _targetPlayer.GetBonePosition(Bone);
            if (!_hasOffset || bonePos == Vector3.zero)
            {
                // Offset not received yet, or avatar has no humanoid bone (generic avatar / still loading); fall back to approximated tracking data
                var tt = _targetPlayer.GetTrackingData(TrackingDataType);
                transform.SetPositionAndRotation(tt.position, tt.rotation * GetTrackingGripRotation());
                return;
            }

            var boneRot = _targetPlayer.GetBoneRotation(Bone);
            transform.SetPositionAndRotation(BoneAnchorMath.FromBoneLocalPosition(bonePos, boneRot, AvatarOffsetPosition),
                BoneAnchorMath.FromBoneLocalRotation(boneRot, AvatarOffsetRotation));
        }

        public void _Recalibrate()
        {
            Recalibrate();
        }

        private void Recalibrate()
        {
            if (!_initialized || !_isLocal || !Networking.IsOwner(gameObject)) return;

            // Use VR state rather than the last input method so touching the keyboard in VR doesn't swap targets
            _trackingTarget = !_targetPlayer.IsUserInVR() ? (int)TrackingTarget.Head :
                HandType == HandType.LEFT ? (int)TrackingTarget.LeftHand : (int)TrackingTarget.RightHand;
            ApplyTrackingTarget((TrackingTarget)_trackingTarget);

            var bonePos = _targetPlayer.GetBonePosition(Bone);
            var boneRot = _targetPlayer.GetBoneRotation(Bone);

            // The hand pose as this client places it: the tracked hand in VR, the head-space point on desktop
            Vector3 handPos;
            Quaternion handRot;
            if ((TrackingTarget)_trackingTarget == TrackingTarget.Head)
            {
                handPos = GetDesktopHandPosition();
                handRot = GetDesktopHandRotation();
            }
            else
            {
                var trackingData = _targetPlayer.GetTrackingData(TrackingDataType);
                handPos = trackingData.position;
                handRot = trackingData.rotation * GetTrackingGripRotation();
            }

            // Offset from the bone, so others rebuild the same pose from the bone they see
            AvatarOffsetPosition = BoneAnchorMath.ToBoneLocalPosition(bonePos, boneRot, handPos);
            AvatarOffsetRotation = BoneAnchorMath.ToBoneLocalRotation(boneRot, handRot);
            _hasOffset = true;

            RequestSerialization();
        }

        /// <summary>Turns VRChat's hand tracking rotation into the hand's grip rotation.</summary>
        private static Quaternion GetTrackingGripRotation()
        {
            return Quaternion.Euler(0, -45, 0);
        }

        private Vector3 GetDesktopHandPosition()
        {
            var head = _targetPlayer.GetTrackingData(VRCPlayerApi.TrackingDataType.Head);
            var scale = BoneAnchorMath.GetScale(_targetPlayer.GetAvatarEyeHeightAsMeters());
            return DesktopHandMath.GetHandPosition(head.position, head.rotation, desktopHandOffset, scale,
                handType == HandType.LEFT);
        }

        private Quaternion GetDesktopHandRotation()
        {
            return DesktopHandMath.GetHandRotation(_targetPlayer.GetTrackingData(VRCPlayerApi.TrackingDataType.Head).rotation);
        }

        private void ApplyTrackingTarget(TrackingTarget target)
        {
            switch (target)
            {
                case TrackingTarget.Head:
                    Bone = HumanBodyBones.Head;
                    break;
                case TrackingTarget.LeftHand:
                    Bone = HumanBodyBones.LeftHand;
                    break;
                case TrackingTarget.RightHand:
                    Bone = HumanBodyBones.RightHand;
                    break;
                default:
                    Debug.LogError($"{LogPrefix}Invalid tracking target: {target}");
                    break;
            }
        }

        [PublicAPI]
        public int GetHandId()
        {
            return ToHandId(_playerId, HandType);
        }

        [PublicAPI]
        public static int ToHandId(int playerId, HandType handType)
        {
            return playerId * 2 + (handType == HandType.LEFT ? 0 : 1);
        }

        [PublicAPI]
        public static int GetPlayerIdFromHandId(int handId)
        {
            return handId / 2;
        }

        [PublicAPI]
        public static HandType GetHandTypeFromHandId(int handId)
        {
            return handId % 2 == 0 ? HandType.LEFT : HandType.RIGHT;
        }

        [PublicAPI]
        public static bool IsLocalHandId(int handId)
        {
            if (handId == InvalidHandId) return false;
            return GetPlayerIdFromHandId(handId) == Networking.LocalPlayer.playerId;
        }

        [PublicAPI] [CanBeNull]
        public static ReplicatedHand GetHandById(int handId)
        {
            if (handId == InvalidHandId) return null;

            var player = VRCPlayerApi.GetPlayerById(GetPlayerIdFromHandId(handId));
            if (!Utilities.IsValid(player)) return null;

            return player.GetReplicatedHand(GetHandTypeFromHandId(handId));
        }
    }

    /// <summary>Lookup of a player's <see cref="ReplicatedHand"/>s from their PlayerObjects.</summary>
    public static class ReplicatedHandExtensions
    {
        [PublicAPI] [CanBeNull]
        public static ReplicatedHand GetReplicatedHand(this VRCPlayerApi vrcPlayerApi, HandType handType)
        {
            if (!Utilities.IsValid(vrcPlayerApi)) return null;

            foreach (var go in vrcPlayerApi.GetPlayerObjects())
            {
                if (go == null) continue;
                foreach (var hand in go.GetComponentsInChildren<ReplicatedHand>())
                {
                    if (hand == null || hand.HandType != handType)
                        continue;
                    return hand;
                }
            }

            return null;
        }
    }
}
