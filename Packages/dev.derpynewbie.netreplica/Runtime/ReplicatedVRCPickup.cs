using JetBrains.Annotations;
using UnityEngine;
using VRC.SDK3.Components;
using VRC.SDKBase;
using VRC.Udon.Common;
namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// Makes a <see cref="VRCPickup"/> look the same on every client: who holds it, in which hand, and where it lies
    /// once dropped, late joiners included. Put it on the same GameObject as the VRCPickup, under a
    /// <see cref="ReplicatedObject"/>, instead of a VRC Object Sync.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Picking the object up takes its ReplicatedObject over and sends the hand and the object's offset from it as
    /// versioned state (<see cref="ReceivePickupState"/>). Others then place it at that hand every frame, so it
    /// costs no bandwidth while held. The hand is the holder's <see cref="ReplicatedHand"/> if the world has them,
    /// which matches what the holder sees closely; otherwise the hand's tracking data. While held, the holder
    /// resends the offset when it drifts (the desktop hand moves with the view, and some pickups can be moved in
    /// the hand).
    /// </para>
    /// <para>
    /// Dropping sends the pose and velocity; every client then simulates the throw on its own, and the holder
    /// sends the pose it came to rest at once the rigidbody sleeps, or after <see cref="settleTimeout"/>.
    /// </para>
    /// <para>
    /// Two players grabbing at once settle like any versioned state: the newer grab wins and the other player's
    /// hand lets go. While someone else holds it, it can't be picked up unless <see cref="allowTheft"/> is set.
    /// </para>
    /// </remarks>
    [RequireComponent(typeof(VRCPickup))]
    // following VRCPickup naming here
    // ReSharper disable once InconsistentNaming
    public class ReplicatedVRCPickup : ReplicatedBehaviour
    {
        private const string LogPrefix = "[<color=cyan>ReplicatedVRCPickup</color>] ";
        /// <summary>Frames between lookups of a hand that wasn't found (a world without ReplicatedHands).</summary>
        private const int HandLookupRetryFrames = 60;

        [Tooltip("Seconds between checks of the held offset on the holder.")]
        [SerializeField] private float offsetCheckInterval = 0.25f;
        [Tooltip("How far, in metres, the held object may move from its sent offset before it is sent again.")]
        [SerializeField] private float offsetPositionThreshold = 0.03f;
        [Tooltip("How far, in degrees, the held object may turn from its sent offset before it is sent again.")]
        [SerializeField] private float offsetAngleThreshold = 5f;
        [Tooltip("Seconds after a drop by which the resting pose is sent, even if the rigidbody hasn't come to rest.")]
        [SerializeField] private float settleTimeout = 8f;

        private VRCPickup _pickup;
        [CanBeNull] private Rigidbody _rigidbody;
        private bool _initialized;
        private bool _wasKinematic;
        private bool _defaultPickupable;

        /// <summary>Hand id (<see cref="ReplicatedHand.ToHandId"/>) holding the object, or InvalidHandId.</summary>
        private int _holderHandId = ReplicatedHand.InvalidHandId;
        /// <summary>While held: offset from the hand frame. Otherwise: world pose.</summary>
        private Vector3 _position;
        private Quaternion _rotation = Quaternion.identity;

        // Results of TryGetHandPose and ToHandLocal: UdonSharp has no out parameters on user methods
        private Vector3 _handPosition;
        private Quaternion _handRotation = Quaternion.identity;
        private Vector3 _localPosition;
        private Quaternion _localRotation = Quaternion.identity;

        [CanBeNull] private ReplicatedHand _cachedHand;
        private int _cachedHandId = ReplicatedHand.InvalidHandId;
        private int _cachedHandFrame = -HandLookupRetryFrames;

        private bool _offsetCheckScheduled;
        private bool _settleScheduled;
        private float _droppedTime;
        /// <summary>Set while we make the pickup let go because someone else took it.</summary>
        private bool _forcingDrop;

        [PublicAPI] public VRCPickup Pickup
        {
            get
            {
                EnsureInit();
                return _pickup;
            }
        }

        /// <summary>Whether a player holds it, as the network sees it.</summary>
        [PublicAPI] public bool IsHeld => _holderHandId != ReplicatedHand.InvalidHandId;

        /// <summary>The holding hand's id (see <see cref="ReplicatedHand.ToHandId"/>), or InvalidHandId.</summary>
        [PublicAPI] public int HolderHandId => _holderHandId;

        /// <summary>The player holding it, or null.</summary>
        [PublicAPI] [CanBeNull]
        public VRCPlayerApi Holder => IsHeld
            ? VRCPlayerApi.GetPlayerById(ReplicatedHand.GetPlayerIdFromHandId(_holderHandId))
            : null;

        /// <summary>Whether the local player holds it.</summary>
        [PublicAPI] public bool IsHeldLocally => ReplicatedHand.IsLocalHandId(_holderHandId);

        public override bool UsesVersionedState => true;

        private void Start()
        {
            EnsureInit();
        }

        private void EnsureInit()
        {
            if (_initialized) return;
            _pickup = (VRCPickup)GetComponent(typeof(VRCPickup));
            _rigidbody = GetComponent<Rigidbody>();
            if (_rigidbody != null) _wasKinematic = _rigidbody.isKinematic;
            if (_pickup != null) _defaultPickupable = _pickup.pickupable;
            _initialized = true;

            if (_pickup == null)
                Debug.LogError($"{LogPrefix}{name} has no VRCPickup; it must be on the same GameObject");
        }

        #region Pickup events
        public override void OnPickup()
        {
            EnsureInit();
            if (_pickup == null) return;

            var handType = _pickup.currentHand == VRC_Pickup.PickupHand.Left ? HandType.LEFT : HandType.RIGHT;
            var handId = ReplicatedHand.ToHandId(NetReplicaManager.GetLocalPlayerId(), handType);

            if (!TryGetHandPose(handId))
            {
                Debug.LogWarning($"{LogPrefix}{name}: no hand pose for the local player; others won't see it held");
                return;
            }

            BeginLocalChange();
            _holderHandId = handId;
            ToHandLocal();
            _position = _localPosition;
            _rotation = _localRotation;
            SendState();
            ScheduleOffsetCheck();
        }

        public override void OnDrop()
        {
            // Let go because another grab won: the new holder already sent the state
            if (_forcingDrop || !IsHeldLocally) return;

            // Taken from another player's hand while we kept it kinematic for them
            if (_rigidbody != null && _rigidbody.isKinematic != _wasKinematic) _rigidbody.isKinematic = _wasKinematic;

            BeginLocalChange();
            _holderHandId = ReplicatedHand.InvalidHandId;
            _position = transform.position;
            _rotation = transform.rotation;
            SendState();
            ScheduleSettle();
        }
        #endregion

        #region Per frame
        public override void PostLateUpdate()
        {
            // The holder's own pickup is placed by VRChat; others follow the hand
            if (!IsHeld || IsHeldLocally) return;
            ApplyHeldPose();
        }

        private void ApplyHeldPose()
        {
            if (!TryGetHandPose(_holderHandId)) return;
            transform.SetPositionAndRotation(_handPosition + _handRotation * _position, _handRotation * _rotation);
        }

        /// <summary>The holder's offset check: resends the offset when the object moved in the hand.</summary>
        public void _CheckOffset()
        {
            _offsetCheckScheduled = false;
            if (!IsHeldLocally || _pickup == null || !_pickup.IsHeld) return;

            if (TryGetHandPose(_holderHandId))
            {
                ToHandLocal();
                if (Vector3.Distance(_localPosition, _position) > offsetPositionThreshold ||
                    Quaternion.Angle(_localRotation, _rotation) > offsetAngleThreshold)
                {
                    BeginLocalChange();
                    _position = _localPosition;
                    _rotation = _localRotation;
                    SendState();
                }
            }

            ScheduleOffsetCheck();
        }

        private void ScheduleOffsetCheck()
        {
            if (_offsetCheckScheduled) return;
            _offsetCheckScheduled = true;
            SendCustomEventDelayedSeconds(nameof(_CheckOffset), Mathf.Max(0.05f, offsetCheckInterval));
        }
        #endregion

        #region Settling
        private void ScheduleSettle()
        {
            _droppedTime = Time.time;
            if (_settleScheduled) return;
            _settleScheduled = true;
            SendCustomEventDelayedSeconds(nameof(_CheckSettled), 0.5f);
        }

        /// <summary>The dropper's settle check: sends the resting pose once physics is done with it.</summary>
        public void _CheckSettled()
        {
            _settleScheduled = false;
            // Picked up again, or someone else changed it since
            if (IsHeld || !IsReplicaOwner || StateWriter != NetReplicaManager.GetLocalPlayerId()) return;
            // Nothing to simulate: the drop pose is where it stays
            if (_rigidbody == null || _rigidbody.isKinematic) return;

            if (!_rigidbody.IsSleeping() && Time.time - _droppedTime < settleTimeout)
            {
                _settleScheduled = true;
                SendCustomEventDelayedSeconds(nameof(_CheckSettled), 0.5f);
                return;
            }

            SendRestingPose();
        }

        private void SendRestingPose()
        {
            BeginLocalChange();
            _holderHandId = ReplicatedHand.InvalidHandId;
            _position = transform.position;
            _rotation = transform.rotation;
            SendReplicatedEvent(ReplicaEventTarget.Others, nameof(ReceivePickupState), StateVersion, StateWriter,
                _holderHandId, _position, _rotation, Vector3.zero, Vector3.zero);
        }

        public override void OnReplicaDespawning()
        {
            // Let go before the object is destroyed, without sending a drop for an object that is going away
            _holderHandId = ReplicatedHand.InvalidHandId;
            if (_pickup == null || !_pickup.IsHeld) return;
            _forcingDrop = true;
            _pickup.Drop();
            _forcingDrop = false;
        }

        public override void OnPlayerLeft(VRCPlayerApi player)
        {
            if (!IsHeld || !Utilities.IsValid(player)) return;
            if (ReplicatedHand.GetPlayerIdFromHandId(_holderHandId) != player.playerId) return;

            // The holder left without dropping: let it fall where it is, and have whoever owns it now send the pose
            _holderHandId = ReplicatedHand.InvalidHandId;
            _position = transform.position;
            _rotation = transform.rotation;
            RestorePhysics(Vector3.zero, Vector3.zero);
            SendCustomEventDelayedSeconds(nameof(_SendPoseIfOwner), 2f);
        }

        public void _SendPoseIfOwner()
        {
            if (IsHeld || !IsReplicaOwner) return;
            SendRestingPose();
        }
        #endregion

        #region Network
        /// <summary>
        /// A grab, drop or resting pose, or the current state sent to a late joiner. Not meant to be called directly.
        /// <paramref name="position"/> and <paramref name="rotation"/> are the offset from the hand while held,
        /// the world pose otherwise.
        /// </summary>
        [ReplicatedEvent]
        public void ReceivePickupState(int version, int writer, int handId, Vector3 position, Quaternion rotation,
                                       Vector3 velocity, Vector3 angularVelocity)
        {
            EnsureInit();
            if (!TryAcceptSentState(version, writer)) return;

            _holderHandId = handId;
            _position = position;
            _rotation = rotation;

            // Someone else's change won over our grab (their grab, or a drop sent at the same time): let go
            if (_pickup != null && _pickup.IsHeld && !IsHeldLocally)
            {
                _forcingDrop = true;
                _pickup.Drop();
                _forcingDrop = false;
            }

            if (IsHeld)
            {
                if (_rigidbody != null) _rigidbody.isKinematic = true;
                if (_pickup != null) _pickup.pickupable = _defaultPickupable && !_pickup.DisallowTheft;
                ApplyHeldPose();
                return;
            }

            transform.SetPositionAndRotation(position, rotation);
            RestorePhysics(velocity, angularVelocity);
        }

        public override void SendFullState()
        {
            // Not held: the pose here is the settled one, as far as this client knows
            if (!IsHeld)
            {
                _position = transform.position;
                _rotation = transform.rotation;
            }

            SendReplicatedEvent(ReplicaEventTarget.Others, nameof(ReceivePickupState), StateVersion, StateWriter,
                _holderHandId, _position, _rotation, Vector3.zero, Vector3.zero);
        }

        /// <remarks>The pose of a dropped object is left out: each client simulates its physics on its own.</remarks>
        public override long GetStateChecksum()
        {
            var hash = ReplicaChecksum.Mix(GetVersionChecksum(), _holderHandId);
            if (!IsHeld) return hash;
            hash = ReplicaChecksum.MixVector3(hash, _position);
            return ReplicaChecksum.MixQuaternion(hash, _rotation);
        }

        private void SendState()
        {
            if (ReplicatedObject == null || GetReplicatedEventIndex(nameof(ReceivePickupState)) < 0)
            {
                Debug.LogWarning($"{LogPrefix}{name} has no ReplicatedObject (or ids not baked); pickup stays local");
                return;
            }

            var velocity = Vector3.zero;
            var angularVelocity = Vector3.zero;
            if (!IsHeld && _rigidbody != null && !_rigidbody.isKinematic)
            {
                velocity = _rigidbody.linearVelocity;
                angularVelocity = _rigidbody.angularVelocity;
            }

            SendReplicatedEvent(ReplicaEventTarget.Others, nameof(ReceivePickupState), StateVersion, StateWriter,
                _holderHandId, _position, _rotation, velocity, angularVelocity);
        }
        #endregion

        #region Helpers
        private void RestorePhysics(Vector3 velocity, Vector3 angularVelocity)
        {
            if (_pickup != null) _pickup.pickupable = _defaultPickupable;
            if (_rigidbody == null) return;
            _rigidbody.isKinematic = _wasKinematic;
            if (_wasKinematic) return;
            _rigidbody.linearVelocity = velocity;
            _rigidbody.angularVelocity = angularVelocity;
            _rigidbody.WakeUp();
        }

        /// <summary>Sets _localPosition and _localRotation to this object's pose relative to the last hand pose.</summary>
        private void ToHandLocal()
        {
            var inverse = Quaternion.Inverse(_handRotation);
            _localPosition = inverse * (transform.position - _handPosition);
            _localRotation = inverse * transform.rotation;
        }

        /// <summary>
        /// Sets _handPosition and _handRotation to the pose of hand <paramref name="handId"/>: its
        /// <see cref="ReplicatedHand"/> if the player has one, so the holder and everyone else use the same frame,
        /// otherwise its tracking data.
        /// </summary>
        private bool TryGetHandPose(int handId)
        {
            if (handId == ReplicatedHand.InvalidHandId) return false;

            // Looking a hand up walks the player's PlayerObjects, so a missing one is only retried now and then
            if (_cachedHandId != handId ||
                (_cachedHand == null && Time.frameCount - _cachedHandFrame >= HandLookupRetryFrames))
            {
                _cachedHandId = handId;
                _cachedHandFrame = Time.frameCount;
                _cachedHand = ReplicatedHand.GetHandById(handId);
            }

            if (_cachedHand != null)
            {
                _cachedHand.UpdatePose();
                var handTransform = _cachedHand.transform;
                _handPosition = handTransform.position;
                _handRotation = handTransform.rotation;
                return true;
            }

            var player = VRCPlayerApi.GetPlayerById(ReplicatedHand.GetPlayerIdFromHandId(handId));
            if (!Utilities.IsValid(player)) return false;
            var trackingData = player.GetTrackingData(ReplicatedHand.GetHandTypeFromHandId(handId) == HandType.LEFT
                ? VRCPlayerApi.TrackingDataType.LeftHand
                : VRCPlayerApi.TrackingDataType.RightHand);
            _handPosition = trackingData.position;
            _handRotation = trackingData.rotation;
            return true;
        }
        #endregion
    }
}
