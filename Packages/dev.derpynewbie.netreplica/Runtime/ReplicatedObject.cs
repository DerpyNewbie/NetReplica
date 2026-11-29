using JetBrains.Annotations;
using UdonSharp;
using UnityEngine;
using VRC.SDK3.Data;
using VRC.SDKBase;

namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// A GameObject addressable by network id through <see cref="NetReplicaManager"/>.
    /// Holds its <see cref="ReplicatedBehaviour"/>s by their per-object network id and routes each replica event to the one it targets.
    /// </summary>
    /// <remarks>
    /// Scene objects get their ids (and their behaviours' ids) assigned by the editor on scene save, when entering
    /// play mode, or from Tools > NetReplica > Assign Network Ids. The ids are kept in the
    /// <see cref="NetReplicaManager"/>'s table, not on the objects, and each object asks the manager for its own.
    /// Copies of a PlayerObject can't be looked up there, so they carry the template's id in a baked field, and
    /// <see cref="perPlayer"/> folds the owning player id into the upper bits to keep them unique.
    /// Objects created at runtime come from <see cref="NetReplicaManager.Spawn"/>, which gives them a new id and
    /// creates them on every client, late joiners included. Objects you instantiate yourself must call
    /// <see cref="SetNetworkId"/> with an id every client agrees on, e.g. from <see cref="NetReplicaManager.AllocateNetworkId"/>.
    /// <para>
    /// Ownership is tracked here rather than with Networking.GetOwner/SetOwner, which aren't reliable on these
    /// non-synced objects. Until someone calls <see cref="SetOwner"/>, the owner is the present player with the lowest
    /// player id, which every client works out the same way. Transfers go through the manager with a version, ties broken by
    /// the writer's player id, so all clients settle on the same owner. If the owner leaves, ownership falls back to
    /// that default. Late joiners get the current owners from the manager. Per-player replicas are always owned by
    /// their player.
    /// </para>
    /// </remarks>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class ReplicatedObject : UdonSharpBehaviour
    {
        private const string LogPrefix = "[<color=cyan>ReplicatedObject</color>] ";

        /// <summary>Base ids live below this bit; per-player ids put the player id above it.</summary>
        public const int PlayerIdShift = 20;
        public const int MaxBaseNetworkId = (1 << PlayerIdShift) - 1;

        /// <summary>Behaviour id meaning "unassigned". Valid behaviour ids start at 1.</summary>
        public const int InvalidBehaviourId = 0;

        [SerializeField] private NetReplicaManager manager;
        [Tooltip("Baked by the editor for per-player objects only: the template's id in the manager's table. " +
                 "A PlayerObject copy has no other way to learn it.")]
        [SerializeField] [HideInInspector] private int playerObjectBaseId;
        [Tooltip("Add the owner's player id to the network id. Required for PlayerObjects.")]
        [SerializeField] private bool perPlayer;
        [Tooltip("Baked by the editor: ReplicatedBehaviours owned by this object, sorted by their network id.")]
        [SerializeField] private ReplicatedBehaviour[] behaviours = new ReplicatedBehaviour[0];

        /// <summary>behaviour network id (int) -> ReplicatedBehaviour</summary>
        private DataDictionary _behaviours;
        /// <summary>Id before the per-player part: from the manager's table, the baked per-player id, or set at runtime.</summary>
        private long _baseId;
        private long _effectiveId;
        private bool _initialized;
        private bool _registered;

        /// <summary>Owner set by <see cref="SetOwner"/>; 0 means the default owner.</summary>
        private int _ownerId;
        private int _ownerVersion;
        /// <summary>Player id that wrote the current ownership; breaks ties between equal versions.</summary>
        private int _ownerWriter;
        /// <summary>Owner the behaviours were last told about.</summary>
        private int _notifiedOwnerId;

        private bool _isSpawned;
        private int _spawnableIndex = -1;
        private int _spawnTag;

        [PublicAPI]
        public NetReplicaManager Manager
        {
            get
            {
                EnsureInit();
                return manager;
            }
        }

        /// <summary>The id this object is registered under, including the per-player part.</summary>
        [PublicAPI]
        public long NetworkId
        {
            get
            {
                EnsureInit();
                return _effectiveId;
            }
        }

        /// <summary>Player id of the current owner, or 0 if there is no one to own it.</summary>
        [PublicAPI]
        public int OwnerId
        {
            get
            {
                EnsureInit();
                if (perPlayer) return GetPlayerIdFromNetworkId(_effectiveId);
                if (_ownerId != 0) return _ownerId;
                return manager != null ? manager.GetDefaultOwnerId() : NetReplicaManager.GetLocalPlayerId();
            }
        }

        [PublicAPI] [CanBeNull]
        public VRCPlayerApi Owner => VRCPlayerApi.GetPlayerById(OwnerId);

        /// <summary>Whether the local player owns this object.</summary>
        [PublicAPI]
        public bool IsOwner => OwnerId == NetReplicaManager.GetLocalPlayerId();

        /// <summary>Owner set explicitly, or 0 while the default owner applies.</summary>
        [PublicAPI] public int ExplicitOwnerId => _ownerId;
        [PublicAPI] public int OwnershipVersion => _ownerVersion;
        [PublicAPI] public int OwnershipWriter => _ownerWriter;

        /// <summary>The id without the per-player part.</summary>
        [PublicAPI]
        public long BaseNetworkId
        {
            get
            {
                EnsureInit();
                return _baseId;
            }
        }

        [PublicAPI] public bool IsPerPlayer => perPlayer;
        [PublicAPI] public bool IsRegistered => _registered;
        /// <summary>Whether this object was created at runtime by <see cref="NetReplicaManager.Spawn"/>.</summary>
        [PublicAPI] public bool IsSpawned => _isSpawned;
        /// <summary>Index of the prefab or scene object this was copied from in the manager's spawnable list, or -1 if not spawned.</summary>
        [PublicAPI] public int SpawnableIndex => _spawnableIndex;
        /// <summary>Tag given at spawn (see <see cref="NetReplicaManager.SpawnTagged"/>), e.g. the ReplicatedSpawner's; 0 if none.</summary>
        [PublicAPI] public int SpawnTag => _spawnTag;

        [PublicAPI]
        public int BehaviourCount => _behaviours == null ? 0 : _behaviours.Count;

        private void Start()
        {
            EnsureInit();
        }

        private void OnDestroy()
        {
            if (_registered && manager != null) manager.Unregister(this, _effectiveId);
            _registered = false;
        }

        [PublicAPI]
        public bool IsOwnedBy([CanBeNull] VRCPlayerApi player)
        {
            return Utilities.IsValid(player) && player.playerId == OwnerId;
        }

        private void EnsureInit()
        {
            if (_initialized) return;
            _initialized = true;

            if (_behaviours == null) _behaviours = new DataDictionary();

            if (manager == null)
            {
                manager = NetReplicaManager.FindInScene();
                if (manager == null)
                {
                    Debug.LogError($"{LogPrefix}{name} has no NetReplicaManager assigned and none was found in the scene");
                }
            }

            // A runtime copy isn't in the manager's table and stays unregistered until SetNetworkId
            if (_baseId == NetReplicaManager.InvalidNetworkId)
            {
                if (perPlayer) _baseId = playerObjectBaseId;
                else if (manager != null) _baseId = manager.GetSceneNetworkId(this);
            }

            _effectiveId = ComputeEffectiveId(_baseId);
            Register();

            if (behaviours != null)
            {
                foreach (var behaviour in behaviours)
                    RegisterBehaviour(behaviour);
            }

            _notifiedOwnerId = OwnerId;
            if (_registered && manager != null) manager._OnReplicaReady(this);
        }

        private long ComputeEffectiveId(long baseId)
        {
            if (baseId == NetReplicaManager.InvalidNetworkId) return NetReplicaManager.InvalidNetworkId;
            if (!perPlayer) return baseId;

            // The one place VRChat ownership is used: a PlayerObject is owned by its player for its whole life
            var owner = Networking.GetOwner(gameObject);
            if (!Utilities.IsValid(owner))
            {
                Debug.LogError($"{LogPrefix}{name} is per-player but has no valid owner");
                return NetReplicaManager.InvalidNetworkId;
            }

            return ToPerPlayerId(baseId, owner.playerId);
        }

        private void Register()
        {
            if (manager == null || _effectiveId == NetReplicaManager.InvalidNetworkId) return;
            _registered = manager.Register(this);
        }

        #region Ownership

        /// <summary>
        /// Makes <paramref name="player"/> the owner on every client. Anyone can call it, as with Networking.SetOwner.
        /// Takes effect locally at once; other clients follow when the transfer arrives.
        /// </summary>
        [PublicAPI]
        public void SetOwner(VRCPlayerApi player)
        {
            EnsureInit();
            if (!Utilities.IsValid(player)) return;
            if (perPlayer)
            {
                Debug.LogWarning($"{LogPrefix}Cannot transfer {name}: per-player replicas are always owned by their player");
                return;
            }

            if (_ownerId == player.playerId) return;

            var version = _ownerVersion + 1;
            ApplyOwnership(player.playerId, version, NetReplicaManager.GetLocalPlayerId());

            if (manager != null && _registered) manager.SendOwnership(_effectiveId, player.playerId, version);
            else Debug.LogWarning($"{LogPrefix}Ownership of {name} changed locally only: not registered to a NetReplicaManager");
        }

        /// <summary>
        /// Called by <see cref="NetReplicaManager"/> for a transfer or a late-join snapshot entry.
        /// Applies it only if it is newer than the current ownership.
        /// </summary>
        public bool _ApplyOwnership(int ownerId, int version, int writer)
        {
            EnsureInit();
            if (perPlayer) return false;
            return ApplyOwnership(ownerId, version, writer);
        }

        private bool ApplyOwnership(int ownerId, int version, int writer)
        {
            var log = manager != null ? manager.DebugLog : null;
            if (!VersionedState.IsNewer(version, writer, _ownerVersion, _ownerWriter))
            {
                if (log != null)
                    log.Log(_effectiveId, NetReplicaDebugLog.KindOwnership,
                        $"ignored older: owner {NetReplicaDebugLog.FormatPlayerId(ownerId)} v{version} by {writer} " +
                        $"(have v{_ownerVersion} by {_ownerWriter})");
                return false;
            }

            if (log != null)
                log.Log(_effectiveId, NetReplicaDebugLog.KindOwnership,
                    $"owner {NetReplicaDebugLog.FormatPlayerId(ownerId)} v{version} by {writer}");

            _ownerId = ownerId;
            _ownerVersion = version;
            _ownerWriter = writer;
            NotifyOwnerIfChanged();
            return true;
        }

        /// <summary>Called by <see cref="NetReplicaManager"/> after a player left.</summary>
        public void _OnPlayerLeft(int playerId)
        {
            // Every client drops a departed owner the same way, so no transfer is sent
            if (_ownerId == playerId)
            {
                _ownerId = 0;
                var log = manager != null ? manager.DebugLog : null;
                if (log != null)
                    log.Log(_effectiveId, NetReplicaDebugLog.KindOwnership,
                        $"owner {playerId} left; back to the default owner {NetReplicaDebugLog.FormatPlayerId(OwnerId)}");
            }

            NotifyOwnerIfChanged();
        }

        private void NotifyOwnerIfChanged()
        {
            var ownerId = OwnerId;
            if (ownerId == _notifiedOwnerId) return;
            _notifiedOwnerId = ownerId;

            if (_behaviours == null) return;
            var owner = VRCPlayerApi.GetPlayerById(ownerId);
            var registered = _behaviours.GetValues();
            for (var i = 0; i < registered.Count; i++)
            {
                var behaviour = (ReplicatedBehaviour)registered[i].Reference;
                if (behaviour != null) behaviour._OnReplicaOwnerChanged(owner);
            }
        }

        #endregion

        /// <summary>
        /// Tells every registered behaviour that this object is about to be despawned. Called by
        /// <see cref="NetReplicaManager"/> on every client; don't call it directly.
        /// </summary>
        public void _NotifyDespawning()
        {
            if (_behaviours == null) return;
            var registered = _behaviours.GetValues();
            for (var i = 0; i < registered.Count; i++)
            {
                var behaviour = (ReplicatedBehaviour)registered[i].Reference;
                if (behaviour != null) behaviour._OnReplicaDespawning();
            }
        }

        /// <summary>
        /// Re-registers this object under a new network id. Use for objects spawned at runtime.
        /// When <see cref="IsPerPlayer"/> is set, <paramref name="newBaseId"/> is combined with the owner's player id.
        /// </summary>
        [PublicAPI]
        public void SetNetworkId(long newBaseId)
        {
            EnsureInit();
            if (_registered && manager != null) manager.Unregister(this, _effectiveId);
            _registered = false;

            _baseId = newBaseId;
            _effectiveId = ComputeEffectiveId(newBaseId);
            Register();
        }

        /// <summary>
        /// Called by <see cref="NetReplicaManager"/> right after it instantiates this object from a spawnable prefab or scene object.
        /// Registers it under <paramref name="newNetworkId"/>, owned by <paramref name="spawnerId"/>.
        /// Not meant to be called directly; use <see cref="NetReplicaManager.Spawn"/>.
        /// </summary>
        public void _InitializeSpawned(NetReplicaManager spawner, long newNetworkId, int spawnableIndex, int spawnTag,
            int spawnerId)
        {
            manager = spawner;
            perPlayer = false;
            _isSpawned = true;
            _spawnableIndex = spawnableIndex;
            _spawnTag = spawnTag;

            if (_initialized)
            {
                // Something touched this object before the manager got to it, e.g. a behaviour's OnEnable
                SetNetworkId(newNetworkId);
            }
            else
            {
                _baseId = newNetworkId;
                EnsureInit();
            }

            // Every client starts it owned by the spawner. Anything newer, e.g. from a late joiner's ownership
            // snapshot applied on registration, wins over this.
            ApplyOwnership(spawnerId, 1, spawnerId);
        }

        #region Behaviours

        /// <summary>
        /// Registers <paramref name="behaviour"/> under its <see cref="ReplicatedBehaviour.NetworkId"/>.
        /// The id must be non-zero, unique within this object, and the same on every client.
        /// </summary>
        [PublicAPI]
        public bool RegisterBehaviour(ReplicatedBehaviour behaviour)
        {
            if (behaviour == null) return false;
            EnsureInit();

            var id = behaviour.NetworkId;
            if (id == InvalidBehaviourId)
            {
                Debug.LogError($"{LogPrefix}Cannot register {behaviour.name} to {name}: behaviour network id is not assigned");
                return false;
            }

            if (_behaviours.TryGetValue(id, out var existing))
            {
                var existingBehaviour = (ReplicatedBehaviour)existing.Reference;
                if (existingBehaviour == behaviour) return true;
                if (existingBehaviour != null)
                {
                    Debug.LogError(
                        $"{LogPrefix}Cannot register {behaviour.name} to {name}: behaviour id {id} is already used by {existingBehaviour.name}");
                    return false;
                }
            }

            _behaviours[id] = new DataToken(behaviour);
            behaviour._OnRegistered(this);
            return true;
        }

        [PublicAPI]
        public void UnregisterBehaviour(ReplicatedBehaviour behaviour)
        {
            if (behaviour == null || _behaviours == null) return;

            var id = behaviour.NetworkId;
            if (!_behaviours.TryGetValue(id, out var existing)) return;
            if ((ReplicatedBehaviour)existing.Reference != behaviour) return;

            _behaviours.Remove(id);
            behaviour._OnUnregistered(this);
        }

        /// <summary>Returns the behaviour registered under <paramref name="behaviourId"/> on this client, or null.</summary>
        [PublicAPI] [CanBeNull]
        public ReplicatedBehaviour GetBehaviour(int behaviourId)
        {
            EnsureInit();
            if (behaviourId == InvalidBehaviourId) return null;
            if (!_behaviours.TryGetValue(behaviourId, out var token)) return null;
            return (ReplicatedBehaviour)token.Reference;
        }

        /// <summary>Behaviours registered on this client, in no particular order.</summary>
        [PublicAPI]
        public ReplicatedBehaviour[] GetBehaviours()
        {
            EnsureInit();
            var values = _behaviours.GetValues();
            var result = new ReplicatedBehaviour[values.Count];
            for (var i = 0; i < result.Length; i++) result[i] = (ReplicatedBehaviour)values[i].Reference;
            return result;
        }

        #endregion

        #region Events

        /// <summary>
        /// Sends event <paramref name="eventIndex"/> of the behaviour with <paramref name="behaviourId"/> on this
        /// object to the targeted clients. <paramref name="payload"/> is the arguments encoded by
        /// <see cref="ReplicatedEventCodec"/>. Prefer <see cref="ReplicatedBehaviour.SendReplicatedEvent(ReplicaEventTarget,string)"/>,
        /// which resolves the index and checks and encodes the arguments.
        /// </summary>
        [PublicAPI]
        public void SendEvent(ReplicaEventTarget target, int behaviourId, int eventIndex, [CanBeNull] byte[] payload)
        {
            EnsureInit();
            if (manager == null)
            {
                Debug.LogError($"{LogPrefix}Cannot send event #{eventIndex} from {name}: no NetReplicaManager");
                return;
            }

            if (!_registered)
            {
                Debug.LogError($"{LogPrefix}Cannot send event #{eventIndex} from {name}: not registered (network id {_effectiveId})");
                return;
            }

            manager.SendEvent(target, _effectiveId, behaviourId, eventIndex, payload);
        }

        /// <summary>
        /// Called by <see cref="NetReplicaManager"/> when an event for this object arrives.
        /// Routes it to the behaviour registered under <paramref name="behaviourId"/>.
        /// </summary>
        public void _DispatchNetworkEvent(VRCPlayerApi sender, int behaviourId, int eventIndex, byte[] payload)
        {
            var behaviour = GetBehaviour(behaviourId);
            if (behaviour == null)
            {
                Debug.LogWarning($"{LogPrefix}Dropped event #{eventIndex} for {name}: no behaviour with id {behaviourId}");
                return;
            }

            behaviour._ReceiveReplicatedEvent(sender, eventIndex, payload);
        }

        #endregion

        /// <summary>
        /// Id of a per-player copy: the player id above <see cref="PlayerIdShift"/> bits, the base id below.
        /// </summary>
        [PublicAPI]
        public static long ToPerPlayerId(long baseId, int playerId)
        {
            return ((long)playerId << PlayerIdShift) | (baseId & MaxBaseNetworkId);
        }

        [PublicAPI]
        public static long GetBaseIdFromNetworkId(long id)
        {
            return id & MaxBaseNetworkId;
        }

        /// <summary>Player id of a per-player id; 0 for scene ids, and for runtime ids (see <see cref="NetReplicaManager.GetPlayerIdFromRuntimeId"/>).</summary>
        [PublicAPI]
        public static int GetPlayerIdFromNetworkId(long id)
        {
            if (id < 0) return 0;
            return (int)((id >> PlayerIdShift) & int.MaxValue);
        }
    }
}
