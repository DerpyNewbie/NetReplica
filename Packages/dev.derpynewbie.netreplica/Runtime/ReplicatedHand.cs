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

        /// <summary>Bones aren't settled on the frame the avatar changes or the player spawns.</summary>
        private const int CalibrateDelayFrames = 2;
        /// <summary>Frames between attempts while the avatar is still loading or its IK hasn't caught up.</summary>
        private const int CalibrateRetryFrames = 10;
        /// <summary>Attempts before giving up until the next avatar change (about 3 s at 60 fps).</summary>
        private const int MaxCalibrateAttempts = 20;
        /// <summary>
        /// Furthest the hand pose may be from its bone, in metres at a 1.6 m eye height, for a calibration to count.
        /// Further means the bones and tracking data disagree (avatar loading, IK not settled, a teleport between
        /// them), and the offset would put the hand in the wrong place for everyone else.
        /// </summary>
        private const float MaxCalibrateDistance = 1f;

        [SerializeField] private HandType handType;
        [Tooltip("Desktop only: where this hand sits in head space (x right, y up, z forward, metres at a 1.6 m eye " +
                 "height; mirrored for the left hand), so a held object follows where the player looks.")]
        [SerializeField] private Vector3 desktopHandOffset = new Vector3(0.15f, -0.15f, 0.35f);

        [UdonSynced]
        private int _trackingTarget;
        /// <summary>Whether the synced offset comes from a real calibration, not the defaults.</summary>
        [UdonSynced]
        private bool _offsetCalibrated;

        private VRCPlayerApi _targetPlayer;
        private int _playerId;
        private bool _isLocal;
        private bool _initialized;
        private bool _hasOffset;
        private int _lastPoseUpdateFrame = -1;
        private bool _calibrating;
        private int _calibrateAttempts;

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
            EnsureInit();
            ScheduleRecalibrate();
        }

        private void EnsureInit()
        {
            if (_initialized) return;
            _targetPlayer = Networking.GetOwner(gameObject);
            if (!Utilities.IsValid(_targetPlayer)) return;
            _isLocal = _targetPlayer.isLocal;
            _playerId = _targetPlayer.playerId;
            TrackingDataType = HandType == HandType.LEFT ? VRCPlayerApi.TrackingDataType.LeftHand : VRCPlayerApi.TrackingDataType.RightHand;

            // Remote replicas need a sane bone before the first deserialization arrives
            ApplyTrackingTarget((TrackingTarget)_trackingTarget);
            _initialized = true;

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
            // May arrive before Start on the joining client, so don't rely on Start having run
            EnsureInit();
            if (!_isLocal || player != _targetPlayer) return;
            ScheduleRecalibrate();
        }

        public override void OnAvatarEyeHeightChanged(VRCPlayerApi player, float prevEyeHeightAsMeters)
        {
            EnsureInit();
            if (!_isLocal || player != _targetPlayer) return;
            ScheduleRecalibrate();
        }

        public override void OnInputMethodChanged(VRCInputMethod inputMethod)
        {
            ScheduleRecalibrate();
        }

        public override void OnDeserialization()
        {
            // A late joiner may get the defaults before the owner ever calibrated; those aren't an offset
            _hasOffset = _offsetCalibrated;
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

        /// <summary>
        /// Calibrates a few frames from now, then retries until the bones and tracking data agree. A call while one is
        /// pending starts its attempts over.
        /// </summary>
        private void ScheduleRecalibrate()
        {
            if (!_initialized || !_isLocal) return;
            _calibrateAttempts = 0;
            if (_calibrating) return;
            _calibrating = true;
            SendCustomEventDelayedFrames(nameof(_Recalibrate), CalibrateDelayFrames);
        }

        public void _Recalibrate()
        {
            if (TryRecalibrate())
            {
                _calibrating = false;
                return;
            }

            _calibrateAttempts++;
            if (_calibrateAttempts >= MaxCalibrateAttempts)
            {
                _calibrating = false;
                Debug.LogWarning($"{LogPrefix}Could not calibrate {HandType} hand: no humanoid bone, or it stays too far from the tracked pose. Others see it from tracking data");
                return;
            }

            SendCustomEventDelayedFrames(nameof(_Recalibrate), CalibrateRetryFrames);
        }

        /// <returns>False if the pose can't be calibrated yet and should be tried again.</returns>
        private bool TryRecalibrate()
        {
            if (!_initialized || !_isLocal || !Networking.IsOwner(gameObject)) return true;

            // Use VR state rather than the last input method so touching the keyboard in VR doesn't swap targets
            _trackingTarget = !_targetPlayer.IsUserInVR() ? (int)TrackingTarget.Head :
                HandType == HandType.LEFT ? (int)TrackingTarget.LeftHand : (int)TrackingTarget.RightHand;
            ApplyTrackingTarget((TrackingTarget)_trackingTarget);

            var bonePos = _targetPlayer.GetBonePosition(Bone);
            // No humanoid bone yet (avatar loading, or a generic avatar): an offset from the origin is meaningless
            if (bonePos == Vector3.zero) return false;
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

            var scale = BoneAnchorMath.GetScale(_targetPlayer.GetAvatarEyeHeightAsMeters());
            if (Vector3.Distance(bonePos, handPos) > MaxCalibrateDistance * scale) return false;

            // Offset from the bone, so others rebuild the same pose from the bone they see
            AvatarOffsetPosition = BoneAnchorMath.ToBoneLocalPosition(bonePos, boneRot, handPos);
            AvatarOffsetRotation = BoneAnchorMath.ToBoneLocalRotation(boneRot, handRot);
            _offsetCalibrated = true;
            _hasOffset = true;

            RequestSerialization();
            return true;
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
