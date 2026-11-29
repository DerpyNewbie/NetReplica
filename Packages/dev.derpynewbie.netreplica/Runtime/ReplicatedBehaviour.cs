using JetBrains.Annotations;
using UdonSharp;
using UnityEngine;
using VRC.SDKBase;

namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// Base class for behaviours that call their own methods on other clients through a <see cref="ReplicatedObject"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each behaviour has a <see cref="NetworkId"/> that is unique within its ReplicatedObject and identical on
    /// every client; the ReplicatedObject uses it to route each event to the matching behaviour. The owning ReplicatedObject is
    /// <see cref="ownerReplica"/> if set, otherwise the closest one in the parents.
    /// </para>
    /// <para>
    /// Mark a public method with <see cref="ReplicatedEventAttribute"/>, then call it everywhere with
    /// <c>SendReplicatedEvent(ReplicaEventTarget.All, nameof(OnHit), point, damage)</c>.
    /// UdonSharp compiles a method call with parameters into SetProgramVariable on each parameter's symbol followed
    /// by SendCustomEvent on the method's export name. The editor bakes those compiled names into an event table on
    /// each behaviour (see NetReplicaIdAssigner), and the receiver replays exactly that sequence.
    /// </para>
    /// <para>
    /// Every client runs the same build, so the table is identical everywhere: the network carries only the event's
    /// index in it plus the arguments as bytes (see <see cref="ReplicatedEventCodec"/>).
    /// </para>
    /// <para>
    /// Sync mode is forced to <see cref="BehaviourSyncMode.None"/>: all networking goes through replicated events.
    /// Subclasses must not set another sync mode or declare [UdonSynced] fields; the editor reports an error if
    /// they do (see ReplicatedBehaviourValidator).
    /// </para>
    /// </remarks>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public abstract class ReplicatedBehaviour : UdonSharpBehaviour
    {
        private const string LogPrefix = "[<color=cyan>ReplicatedBehaviour</color>] ";

        [Tooltip("ReplicatedObject this behaviour belongs to. Leave empty to use the closest one in the parents.")]
        [SerializeField] [CanBeNull] private ReplicatedObject ownerReplica;
        [Tooltip("Assigned by the editor. Unique within the owning ReplicatedObject.")]
        [SerializeField] private int behaviourNetworkId;

        // Event table baked by the editor from the compiled program: one entry per [ReplicatedEvent] method.
        // An event's index in this table is what goes over the network.
        [SerializeField] [HideInInspector] private string[] replicatedEventNames = new string[0];
        [SerializeField] [HideInInspector] private string[] replicatedEventExports = new string[0];
        /// <summary>Parameters of event i are [replicatedEventParamStart[i], replicatedEventParamStart[i + 1]).</summary>
        [SerializeField] [HideInInspector] private int[] replicatedEventParamStart = new int[0];
        [SerializeField] [HideInInspector] private string[] replicatedEventParamSymbols = new string[0];
        [SerializeField] [HideInInspector] private int[] replicatedEventParamTags = new int[0];

        [CanBeNull] private ReplicatedObject _registeredReplica;
        [CanBeNull] private VRCPlayerApi _replicatedEventSender;

        /// <summary>Version of the applied state, 0 while it was never written. See <see cref="UsesVersionedState"/>.</summary>
        private int _stateVersion;
        /// <summary>Player id that wrote the applied state; breaks ties between equal versions.</summary>
        private int _stateWriter;

        /// <summary>This behaviour's id within its ReplicatedObject. 0 means unassigned.</summary>
        [PublicAPI]
        public int NetworkId => behaviourNetworkId;

        /// <summary>
        /// Player that sent the replicated event currently being handled. Only valid inside the event method;
        /// null otherwise. Use this (not parameters) for any authorization.
        /// </summary>
        [PublicAPI] [CanBeNull]
        public VRCPlayerApi ReplicatedEventSender => _replicatedEventSender;

        [PublicAPI] [CanBeNull]
        public ReplicatedObject ReplicatedObject
        {
            get
            {
                if (_registeredReplica == null)
                {
                    // Make the owning replica initialize (and register us) if it hasn't started yet
                    var owner = ownerReplica != null ? ownerReplica : GetComponentInParent<ReplicatedObject>();
                    if (owner != null) owner.RegisterBehaviour(this);
                }

                return _registeredReplica;
            }
        }

        /// <summary>Network id of the owning ReplicatedObject, or 0 if not registered.</summary>
        [PublicAPI]
        public long ReplicaNetworkId
        {
            get
            {
                var replica = ReplicatedObject;
                return replica != null ? replica.NetworkId : NetReplicaManager.InvalidNetworkId;
            }
        }

        /// <summary>Whether the local player owns this behaviour's ReplicatedObject. False if not registered.</summary>
        [PublicAPI]
        public bool IsReplicaOwner
        {
            get
            {
                var replica = ReplicatedObject;
                return replica != null && replica.IsOwner;
            }
        }

        /// <summary>
        /// Changes this behaviour's id. Use for behaviours spawned at runtime; the id must match on every client.
        /// Re-registers to the current ReplicatedObject if already registered.
        /// </summary>
        [PublicAPI]
        public void SetNetworkId(int newBehaviourId)
        {
            var replica = _registeredReplica;
            if (replica != null) replica.UnregisterBehaviour(this);
            behaviourNetworkId = newBehaviourId;
            if (replica != null) replica.RegisterBehaviour(this);
        }

        [PublicAPI]
        public void RegisterTo(ReplicatedObject replica)
        {
            if (replica == null) return;
            if (_registeredReplica != null && _registeredReplica != replica)
                _registeredReplica.UnregisterBehaviour(this);
            ownerReplica = replica;
            replica.RegisterBehaviour(this);
        }

        [PublicAPI]
        public void UnregisterFromReplica()
        {
            if (_registeredReplica != null) _registeredReplica.UnregisterBehaviour(this);
        }

        /// <summary>Index of <paramref name="eventName"/> in this behaviour's event table, or -1.</summary>
        [PublicAPI]
        public int GetReplicatedEventIndex(string eventName)
        {
            if (string.IsNullOrEmpty(eventName) || replicatedEventNames == null) return -1;
            for (var i = 0; i < replicatedEventNames.Length; i++)
                if (replicatedEventNames[i] == eventName) return i;
            return -1;
        }

        /// <summary>Number of [ReplicatedEvent] methods in this behaviour's event table.</summary>
        [PublicAPI]
        public int ReplicatedEventCount => replicatedEventNames == null ? 0 : replicatedEventNames.Length;

        /// <summary>Name of event <paramref name="eventIndex"/> in this behaviour's event table, or null.</summary>
        [PublicAPI] [CanBeNull]
        public string GetReplicatedEventName(int eventIndex)
        {
            if (replicatedEventNames == null || eventIndex < 0 || eventIndex >= replicatedEventNames.Length) return null;
            return replicatedEventNames[eventIndex];
        }

        /// <summary>
        /// Decodes <paramref name="payload"/> as the arguments of event <paramref name="eventIndex"/>, without calling
        /// it. Returns null if there is no such event or the payload is malformed. For debugging.
        /// </summary>
        [PublicAPI] [CanBeNull]
        public object[] DecodeReplicatedEventArgs(int eventIndex, [CanBeNull] byte[] payload)
        {
            if (replicatedEventNames == null || eventIndex < 0 || eventIndex >= replicatedEventNames.Length) return null;
            var start = replicatedEventParamStart[eventIndex];
            var count = replicatedEventParamStart[eventIndex + 1] - start;
            return ReplicatedEventCodec.Decode(payload, replicatedEventParamTags, start, count);
        }

        #region Sending

        [PublicAPI]
        public void SendReplicatedEvent(ReplicaEventTarget target, string eventName)
        {
            SendReplicatedEventWithArgs(target, eventName, new object[0]);
        }

        [PublicAPI]
        public void SendReplicatedEvent(ReplicaEventTarget target, string eventName, object arg0)
        {
            SendReplicatedEventWithArgs(target, eventName, new[] { arg0 });
        }

        [PublicAPI]
        public void SendReplicatedEvent(ReplicaEventTarget target, string eventName, object arg0, object arg1)
        {
            SendReplicatedEventWithArgs(target, eventName, new[] { arg0, arg1 });
        }

        [PublicAPI]
        public void SendReplicatedEvent(ReplicaEventTarget target, string eventName, object arg0, object arg1,
            object arg2)
        {
            SendReplicatedEventWithArgs(target, eventName, new[] { arg0, arg1, arg2 });
        }

        [PublicAPI]
        public void SendReplicatedEvent(ReplicaEventTarget target, string eventName, object arg0, object arg1,
            object arg2, object arg3)
        {
            SendReplicatedEventWithArgs(target, eventName, new[] { arg0, arg1, arg2, arg3 });
        }

        [PublicAPI]
        public void SendReplicatedEvent(ReplicaEventTarget target, string eventName, object arg0, object arg1,
            object arg2, object arg3, object arg4)
        {
            SendReplicatedEventWithArgs(target, eventName, new[] { arg0, arg1, arg2, arg3, arg4 });
        }

        [PublicAPI]
        public void SendReplicatedEvent(ReplicaEventTarget target, string eventName, object arg0, object arg1,
            object arg2, object arg3, object arg4, object arg5)
        {
            SendReplicatedEventWithArgs(target, eventName, new[] { arg0, arg1, arg2, arg3, arg4, arg5 });
        }

        [PublicAPI]
        public void SendReplicatedEvent(ReplicaEventTarget target, string eventName, object arg0, object arg1,
            object arg2, object arg3, object arg4, object arg5, object arg6)
        {
            SendReplicatedEventWithArgs(target, eventName, new[] { arg0, arg1, arg2, arg3, arg4, arg5, arg6 });
        }

        [PublicAPI]
        public void SendReplicatedEvent(ReplicaEventTarget target, string eventName, object arg0, object arg1,
            object arg2, object arg3, object arg4, object arg5, object arg6, object arg7)
        {
            SendReplicatedEventWithArgs(target, eventName, new[] { arg0, arg1, arg2, arg3, arg4, arg5, arg6, arg7 });
        }

        /// <summary>
        /// Calls the [ReplicatedEvent] method <paramref name="eventName"/> on this behaviour on the targeted clients.
        /// Arguments are checked against the method's parameter types before anything is sent.
        /// </summary>
        [PublicAPI]
        public void SendReplicatedEventWithArgs(ReplicaEventTarget target, string eventName, object[] args)
        {
            if (args == null) args = new object[0];

            var index = GetReplicatedEventIndex(eventName);
            if (index < 0)
            {
                Debug.LogError($"{LogPrefix}Cannot send '{eventName}' from {name}: not a [ReplicatedEvent] method (or ids not baked yet)");
                return;
            }

            if (!CheckArguments(index, args)) return;

            var payload = ReplicatedEventCodec.Encode(args, replicatedEventParamTags, replicatedEventParamStart[index]);
            if (payload == null)
            {
                Debug.LogError($"{LogPrefix}Cannot send '{eventName}' from {name}: failed to encode arguments");
                return;
            }

            var replica = ReplicatedObject;
            if (replica == null)
            {
                Debug.LogError($"{LogPrefix}Cannot send '{eventName}' from {name}: not registered to a ReplicatedObject");
                return;
            }

            replica.SendEvent(target, behaviourNetworkId, index, payload);
        }

        private bool CheckArguments(int index, object[] args)
        {
            var start = replicatedEventParamStart[index];
            var count = replicatedEventParamStart[index + 1] - start;
            var eventName = replicatedEventNames[index];
            if (args.Length != count)
            {
                Debug.LogError($"{LogPrefix}'{eventName}' on {name} takes {count} argument(s), got {args.Length}");
                return false;
            }

            for (var i = 0; i < count; i++)
            {
                var expected = replicatedEventParamTags[start + i];
                var actual = ReplicatedEventCodec.GetTag(args[i]);
                if (actual == expected) continue;
                if (actual == ReplicatedEventCodec.ArgNull && ReplicatedEventCodec.IsNullableTag(expected)) continue;

                Debug.LogError($"{LogPrefix}'{eventName}' on {name}: argument {i} has type tag {actual}, parameter expects {expected}");
                return false;
            }

            return true;
        }

        #endregion

        #region Versioned state

        /// <summary>
        /// Whether this behaviour keeps versioned state. Override to return true to opt in: the manager then asks
        /// the owner for the state on a late joiner (<see cref="RequestVersionedState"/>, answered by
        /// <see cref="SendFullState"/>), and the desync checker compares <see cref="GetStateChecksum"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Each state change carries a version and its writer's player id, and is applied only if it is newer
        /// (<see cref="VersionedState.IsNewer"/>), so every client settles on the same state whatever order changes
        /// arrive in. The base class keeps the version and writer; the subclass keeps the state itself and its own
        /// typed [ReplicatedEvent] methods, and decides who may send them (<see cref="IsSenderOwner"/>,
        /// <see cref="IsSenderWriter"/>).
        /// </para>
        /// <para>
        /// Local change: <see cref="StampLocalChange"/>, change the fields, send them with
        /// <see cref="StateVersion"/> and <see cref="StateWriter"/>. Incoming change: check the sender, then apply
        /// the fields only if <see cref="TryAcceptState"/> returns true.
        /// </para>
        /// </remarks>
        [PublicAPI]
        public virtual bool UsesVersionedState => false;

        /// <summary>Version of the applied state; 0 while it was never written.</summary>
        [PublicAPI]
        public int StateVersion => _stateVersion;

        /// <summary>Player id that wrote the applied state.</summary>
        [PublicAPI]
        public int StateWriter => _stateWriter;

        /// <summary>Marks a local change: one version up, written by the local player.</summary>
        protected void StampLocalChange()
        {
            _stateVersion++;
            _stateWriter = NetReplicaManager.GetLocalPlayerId();
        }

        /// <summary>
        /// Starts a local change of shared state: takes the ReplicatedObject over if another player owns it, then
        /// stamps the change (<see cref="StampLocalChange"/>). Apply the fields and send them after this.
        /// </summary>
        protected void BeginLocalChange()
        {
            var replica = ReplicatedObject;
            if (replica != null && !replica.IsOwner) replica.SetOwner(Networking.LocalPlayer);
            StampLocalChange();
        }

        /// <summary>
        /// Inside a [ReplicatedEvent] that carries versioned state: true when the sender wrote it (a new change) or owns
        /// this behaviour's ReplicatedObject (the current state resent to a late joiner) and it is newer than the
        /// applied state (<see cref="TryAcceptState"/>). Any other sender is ignored with a warning.
        /// </summary>
        protected bool TryAcceptSentState(int version, int writer)
        {
            var sender = _replicatedEventSender;
            if (!Utilities.IsValid(sender)) return false;
            if (!IsSenderWriter(writer) && !IsSenderOwner())
            {
                Debug.LogWarning($"{LogPrefix}Ignored state for {name} from {sender.displayName}: not the writer or owner");
                return false;
            }

            return TryAcceptState(version, writer);
        }

        /// <summary>
        /// Records (<paramref name="version"/>, <paramref name="writer"/>) if it is newer than the applied state.
        /// Apply the change's fields only when this returns true.
        /// </summary>
        protected bool TryAcceptState(int version, int writer)
        {
            if (!VersionedState.IsNewer(version, writer, _stateVersion, _stateWriter)) return false;
            _stateVersion = version;
            _stateWriter = writer;
            return true;
        }

        /// <summary>Inside a [ReplicatedEvent] method: whether the sender owns this behaviour's ReplicatedObject.</summary>
        protected bool IsSenderOwner()
        {
            var replica = ReplicatedObject;
            return replica != null && replica.IsOwnedBy(_replicatedEventSender);
        }

        /// <summary>Inside a [ReplicatedEvent] method: whether the sender is <paramref name="writer"/>.</summary>
        protected bool IsSenderWriter(int writer)
        {
            return Utilities.IsValid(_replicatedEventSender) && _replicatedEventSender.playerId == writer;
        }

        /// <summary>
        /// Sends the whole current state to <see cref="ReplicaEventTarget.Others"/>. Called on the owner when a late
        /// joiner asks for it, and only once the state was written. Override when <see cref="UsesVersionedState"/>.
        /// </summary>
        public virtual void SendFullState()
        {
        }

        /// <summary>
        /// Checksum of the replicated state (see <see cref="ReplicaChecksum"/>), equal on every client that agrees on
        /// it. The default covers the version and writer only; override and mix in the replicated fields, starting
        /// from <see cref="GetVersionChecksum"/>. Leave out anything each client simulates on its own, e.g. physics.
        /// </summary>
        [PublicAPI]
        public virtual long GetStateChecksum()
        {
            return GetVersionChecksum();
        }

        /// <summary>Checksum of <see cref="StateVersion"/> and <see cref="StateWriter"/>.</summary>
        [PublicAPI]
        public long GetVersionChecksum()
        {
            return ReplicaChecksum.Mix(ReplicaChecksum.Mix(ReplicaChecksum.Seed, _stateVersion), _stateWriter);
        }

        /// <summary>Sent by a late joiner to everyone; the owner answers with <see cref="SendFullState"/>.</summary>
        [ReplicatedEvent]
        public void RequestVersionedState()
        {
            if (!UsesVersionedState || _stateVersion == 0 || !IsReplicaOwner) return;
            SendFullState();
        }

        /// <summary>
        /// Called by <see cref="NetReplicaManager"/> on a late joiner: asks for the state if none has arrived yet.
        /// Sent to Others rather than the Owner target, since our view of the owner may still be the default; each
        /// receiver checks whether it owns the replica.
        /// </summary>
        public void _RequestVersionedStateIfUnknown()
        {
            if (!UsesVersionedState || _stateVersion != 0) return;
            if (ReplicatedObject == null || GetReplicatedEventIndex(nameof(RequestVersionedState)) < 0) return;
            SendReplicatedEvent(ReplicaEventTarget.Others, nameof(RequestVersionedState));
        }

        #endregion

        #region Receiving

        /// <summary>
        /// Called by <see cref="ReplicatedObject"/> when an event for this behaviour arrives.
        /// Sets each parameter's compiled symbol, then calls the method's compiled export name.
        /// </summary>
        public void _ReceiveReplicatedEvent(VRCPlayerApi sender, int eventIndex, byte[] payload)
        {
            if (replicatedEventNames == null || eventIndex < 0 || eventIndex >= replicatedEventNames.Length)
            {
                Debug.LogError($"{LogPrefix}Rejected event #{eventIndex} on {name}: no such [ReplicatedEvent]");
                return;
            }

            var start = replicatedEventParamStart[eventIndex];
            var count = replicatedEventParamStart[eventIndex + 1] - start;
            var args = ReplicatedEventCodec.Decode(payload, replicatedEventParamTags, start, count);
            if (args == null)
            {
                Debug.LogError($"{LogPrefix}Rejected '{replicatedEventNames[eventIndex]}' on {name}: malformed arguments");
                return;
            }

            for (var i = 0; i < count; i++)
                SetProgramVariable(replicatedEventParamSymbols[start + i], args[i]);

            _replicatedEventSender = sender;
            SendCustomEvent(replicatedEventExports[eventIndex]);
            _replicatedEventSender = null;
        }

        #endregion

        /// <summary>Called after this behaviour is registered to <paramref name="replica"/>.</summary>
        public virtual void OnReplicaRegistered(ReplicatedObject replica)
        {
        }

        /// <summary>Called after this behaviour is removed from <paramref name="replica"/>.</summary>
        public virtual void OnReplicaUnregistered(ReplicatedObject replica)
        {
        }

        /// <summary>
        /// Called on every client just before this behaviour's ReplicatedObject is despawned and destroyed, while it is
        /// still registered. Objects parented under it that must outlive it (another ReplicatedObject, such as a gun's
        /// attachments) should move out here. Don't despawn anything from inside this callback: Udon methods can't run
        /// inside themselves, so a nested despawn breaks the one in progress. Defer it a frame instead.
        /// </summary>
        public virtual void OnReplicaDespawning()
        {
        }

        public void _OnReplicaDespawning()
        {
            OnReplicaDespawning();
        }

        /// <summary>
        /// Called when the owner of this behaviour's ReplicatedObject changes, by a transfer or because the owner left.
        /// <paramref name="newOwner"/> is null if no player is left to own it.
        /// </summary>
        public virtual void OnReplicaOwnerChanged([CanBeNull] VRCPlayerApi newOwner)
        {
        }

        public void _OnReplicaOwnerChanged(VRCPlayerApi newOwner)
        {
            OnReplicaOwnerChanged(newOwner);
        }

        public void _OnRegistered(ReplicatedObject replica)
        {
            _registeredReplica = replica;
            OnReplicaRegistered(replica);
        }

        public void _OnUnregistered(ReplicatedObject replica)
        {
            if (_registeredReplica == replica) _registeredReplica = null;
            OnReplicaUnregistered(replica);
        }
    }
}
