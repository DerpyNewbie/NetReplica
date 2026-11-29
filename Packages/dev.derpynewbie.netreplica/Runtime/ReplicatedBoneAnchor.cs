using JetBrains.Annotations;
using UdonSharp;
using UnityEngine;
using VRC.SDKBase;

namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// A per-player attachment point that follows one humanoid bone, in the same place on every client: holsters,
    /// slings and anything else worn on the body. Put it under a PlayerObject with a per-player
    /// <see cref="ReplicatedObject"/>, one per slot.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The slot is authored in body space (see <see cref="BoneAnchorMath"/>). The anchor's player turns it into an
    /// offset in the bone's local space with their own avatar's rig and sends it as versioned state
    /// (<see cref="ReceiveCalibration"/>); everyone, the player included, then places the anchor at the bone plus
    /// that offset, so it follows the bone as it bends and twists. Recalibrated on start and whenever the avatar
    /// or its eye height changes; <see cref="SetOffsetFromWorldPose"/> sets it directly.
    /// </para>
    /// <para>
    /// Runs no code per frame: whatever is attached calls <see cref="UpdatePose"/> before reading the transform,
    /// and an anchor with nothing attached costs nothing. While the bone isn't available (a generic avatar, or one
    /// still loading) it falls back to the player's position and facing.
    /// </para>
    /// <para>
    /// A client that sees a fallback or blocked version of the avatar has other bones and puts the anchor
    /// elsewhere; the desync checker compares state, not poses, so it won't flag that.
    /// </para>
    /// </remarks>
    public class ReplicatedBoneAnchor : ReplicatedBehaviour
    {
        private const string LogPrefix = "[<color=cyan>ReplicatedBoneAnchor</color>] ";
        /// <summary>Bones aren't settled on the frame the avatar changes.</summary>
        private const int RecalibrateDelayFrames = 2;

        [Tooltip("Slot number, unique among this player's anchors (0 to 15). Part of the anchor id.")]
        [SerializeField] private int slot;
        [SerializeField] private HumanBodyBones bone = HumanBodyBones.Hips;
        [Tooltip("Offset from the bone along the player's facing (x right, y up, z forward), in metres for an avatar " +
                 "with a 1.6 m eye height. Scaled by the avatar's eye height.")]
        [SerializeField] private Vector3 bodyOffsetPosition;
        [Tooltip("Rotation relative to the player's facing, as Euler angles.")]
        [SerializeField] private Vector3 bodyOffsetRotation;
        [Tooltip("Height of the bone above the player's feet, in metres at a 1.6 m eye height. Only used while the " +
                 "bone isn't available.")]
        [SerializeField] private float fallbackBoneHeight = 0.95f;

        private VRCPlayerApi _player;
        private bool _isLocal;
        private bool _initialized;
        private bool _hasOffset;
        private Vector3 _offsetPosition;
        private Quaternion _offsetRotation = Quaternion.identity;
        private int _lastPoseFrame = -1;

        [PublicAPI] public int Slot => slot;
        [PublicAPI] public HumanBodyBones Bone => bone;
        [PublicAPI] [CanBeNull] public VRCPlayerApi Player => _player;
        /// <summary>Whether a calibration was made or received; until then the anchor uses the fallback pose.</summary>
        [PublicAPI] public bool HasOffset => _hasOffset;
        /// <summary>Offset in the bone's local space.</summary>
        [PublicAPI] public Vector3 OffsetPosition => _offsetPosition;
        [PublicAPI] public Quaternion OffsetRotation => _offsetRotation;

        public override bool UsesVersionedState => true;

        private void Start()
        {
            EnsureInit();
            Recalibrate();
        }

        private void EnsureInit()
        {
            if (_initialized) return;
            _player = Networking.GetOwner(gameObject);
            if (!Utilities.IsValid(_player)) return;
            _isLocal = _player.isLocal;
            _initialized = true;
        }

        public override void OnAvatarChanged(VRCPlayerApi player)
        {
            if (!_isLocal || player != _player) return;
            SendCustomEventDelayedFrames(nameof(_Recalibrate), RecalibrateDelayFrames);
        }

        public override void OnAvatarEyeHeightChanged(VRCPlayerApi player, float prevEyeHeightAsMeters)
        {
            if (!_isLocal || player != _player) return;
            SendCustomEventDelayedFrames(nameof(_Recalibrate), RecalibrateDelayFrames);
        }

        [PublicAPI]
        public int GetAnchorId()
        {
            EnsureInit();
            return _initialized ? BoneAnchorMath.ToAnchorId(_player.playerId, slot) : BoneAnchorMath.InvalidAnchorId;
        }

        /// <summary>
        /// Moves the anchor to the bone plus its offset. Safe to call several times a frame; call it before reading
        /// the transform.
        /// </summary>
        [PublicAPI]
        public void UpdatePose()
        {
            EnsureInit();
            if (!_initialized || _lastPoseFrame == Time.frameCount || !Utilities.IsValid(_player)) return;
            _lastPoseFrame = Time.frameCount;

            var bonePosition = _player.GetBonePosition(bone);
            if (!_hasOffset || bonePosition == Vector3.zero)
            {
                SetFallbackPose();
                return;
            }

            var boneRotation = _player.GetBoneRotation(bone);
            transform.SetPositionAndRotation(
                BoneAnchorMath.FromBoneLocalPosition(bonePosition, boneRotation, _offsetPosition),
                BoneAnchorMath.FromBoneLocalRotation(boneRotation, _offsetRotation));
        }

        /// <summary>
        /// The anchor's player only: makes the anchor sit at this world pose relative to the bone as it is now, and
        /// sends that to everyone. E.g. after the player drags a holster to where they like it.
        /// </summary>
        [PublicAPI]
        public void SetOffsetFromWorldPose(Vector3 position, Quaternion rotation)
        {
            EnsureInit();
            if (!_initialized || !_isLocal) return;

            var bonePosition = _player.GetBonePosition(bone);
            if (bonePosition == Vector3.zero) return;
            var boneRotation = _player.GetBoneRotation(bone);
            Commit(BoneAnchorMath.ToBoneLocalPosition(bonePosition, boneRotation, position),
                BoneAnchorMath.ToBoneLocalRotation(boneRotation, rotation));
        }

        public void _Recalibrate()
        {
            Recalibrate();
        }

        /// <summary>The anchor's player only: computes the offset from the authored body-space slot and sends it.</summary>
        [PublicAPI]
        public void Recalibrate()
        {
            EnsureInit();
            if (!_initialized || !_isLocal) return;

            var bonePosition = _player.GetBonePosition(bone);
            // No humanoid bone yet; OnAvatarChanged calibrates once the avatar is in
            if (bonePosition == Vector3.zero) return;

            var scale = BoneAnchorMath.GetScale(_player.GetAvatarEyeHeightAsMeters());
            var facing = _player.GetRotation();
            var target = BoneAnchorMath.GetBodyTargetPosition(bonePosition, facing, bodyOffsetPosition, scale);
            var targetRotation = BoneAnchorMath.GetBodyTargetRotation(facing, bodyOffsetRotation);
            SetOffsetFromWorldPose(target, targetRotation);
        }

        private void Commit(Vector3 offsetPosition, Quaternion offsetRotation)
        {
            StampLocalChange();
            _offsetPosition = offsetPosition;
            _offsetRotation = offsetRotation;
            _hasOffset = true;
            _lastPoseFrame = -1;
            SendCalibration();
        }

        private void SetFallbackPose()
        {
            var scale = BoneAnchorMath.GetScale(_player.GetAvatarEyeHeightAsMeters());
            var facing = _player.GetRotation();
            var origin = _player.GetPosition() + Vector3.up * (fallbackBoneHeight * scale);
            transform.SetPositionAndRotation(
                BoneAnchorMath.GetBodyTargetPosition(origin, facing, bodyOffsetPosition, scale),
                BoneAnchorMath.GetBodyTargetRotation(facing, bodyOffsetRotation));
        }

        #region Network

        /// <summary>The player's calibration, or the current one sent to a late joiner. Not meant to be called directly.</summary>
        [ReplicatedEvent]
        public void ReceiveCalibration(int version, int writer, Vector3 offsetPosition, Quaternion offsetRotation)
        {
            // Only the anchor's own player calibrates it
            if (!IsSenderOwner())
            {
                var sender = ReplicatedEventSender;
                Debug.LogWarning($"{LogPrefix}Ignored calibration of slot {slot} from {(Utilities.IsValid(sender) ? sender.displayName : "?")}: not its player");
                return;
            }

            if (!TryAcceptState(version, writer)) return;
            _offsetPosition = offsetPosition;
            _offsetRotation = offsetRotation;
            _hasOffset = true;
            _lastPoseFrame = -1;
        }

        public override void SendFullState()
        {
            SendCalibration();
        }

        public override long GetStateChecksum()
        {
            var hash = ReplicaChecksum.MixVector3(GetVersionChecksum(), _offsetPosition);
            return ReplicaChecksum.MixQuaternion(hash, _offsetRotation);
        }

        private void SendCalibration()
        {
            if (ReplicatedObject == null || GetReplicatedEventIndex(nameof(ReceiveCalibration)) < 0)
            {
                Debug.LogWarning($"{LogPrefix}Slot {slot} has no ReplicatedObject (or ids not baked); calibration stays local");
                return;
            }

            SendReplicatedEvent(ReplicaEventTarget.Others, nameof(ReceiveCalibration),
                StateVersion, StateWriter, _offsetPosition, _offsetRotation);
        }

        #endregion

        #region Lookup

        /// <summary>Anchor <paramref name="slotIndex"/> of <paramref name="player"/>, from their PlayerObjects, or null.</summary>
        [PublicAPI] [CanBeNull]
        public static ReplicatedBoneAnchor GetAnchor([CanBeNull] VRCPlayerApi player, int slotIndex)
        {
            if (!Utilities.IsValid(player)) return null;
            foreach (var go in player.GetPlayerObjects())
            {
                if (go == null) continue;
                foreach (var anchor in go.GetComponentsInChildren<ReplicatedBoneAnchor>(true))
                    if (anchor != null && anchor.Slot == slotIndex) return anchor;
            }

            return null;
        }

        /// <summary>The anchor with <paramref name="anchorId"/> (see <see cref="BoneAnchorMath.ToAnchorId"/>), or null.</summary>
        [PublicAPI] [CanBeNull]
        public static ReplicatedBoneAnchor GetAnchorById(int anchorId)
        {
            if (anchorId == BoneAnchorMath.InvalidAnchorId) return null;
            var player = VRCPlayerApi.GetPlayerById(BoneAnchorMath.GetPlayerIdFromAnchorId(anchorId));
            return GetAnchor(player, BoneAnchorMath.GetSlotFromAnchorId(anchorId));
        }

        #endregion
    }
}
