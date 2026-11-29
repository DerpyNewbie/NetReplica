using JetBrains.Annotations;
using UdonSharp;
using UnityEngine;
using VRC.SDK3.Data;
using VRC.SDK3.UdonNetworkCalling;
using VRC.SDKBase;
using VRC.Udon.Common.Interfaces;
using VRC.Udon.Serialization.OdinSerializer;

namespace DerpyNewbie.NetReplica
{
    public enum ReplicaEventTarget
    {
        /// <summary>Every client, including the sender.</summary>
        All,
        /// <summary>Every client except the sender.</summary>
        Others,
        /// <summary>Only the sender. Never touches the network.</summary>
        Self,
        /// <summary>Only the client that owns the target ReplicatedObject (see <see cref="ReplicatedObject.Owner"/>).</summary>
        Owner,
    }

    /// <summary>
    /// Keeps the network id -> <see cref="ReplicatedObject"/> map for this client and routes replica events.
    /// Also holds the network ids the editor assigned to the scene's ReplicatedObjects, the way a
    /// VRC_SceneDescriptor holds the scene's network ids; the objects themselves store none.
    /// Exactly one per scene. ReplicatedObjects do not need to be networked themselves: every event travels
    /// through this behaviour and is dispatched locally on each receiving client.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.NoVariableSync)]
    public class NetReplicaManager : UdonSharpBehaviour
    {
        private const string LogPrefix = "[<color=cyan>NetReplicaManager</color>] ";

        public const long InvalidNetworkId = 0;

        /// <summary>
        /// The scene's manager, found by its object name (the editor names it NetReplicaManager), or null. For
        /// components whose manager field was left empty.
        /// </summary>
        [PublicAPI] [CanBeNull]
        public static NetReplicaManager FindInScene()
        {
            var go = GameObject.Find(nameof(NetReplicaManager));
            return go != null ? go.GetComponent<NetReplicaManager>() : null;
        }

        /// <summary>
        /// Every replica event and manager record a client sends goes out in a frame batch (see
        /// <see cref="ReplicaBatchCodec"/>). A batch is flushed at the end of the frame while fewer than this many
        /// went out in the last second, otherwise at the next free slot, so a client never needs more network
        /// events than this however many replicas it drives.
        /// </summary>
        private const int MaxBatchesPerSecond = 20;

        // Manager records: event indices under ReplicaBatchCodec.ManagerBehaviourId
        private const int RecordOwnership = 0;
        private const int RecordSpawn = 1;
        private const int RecordDespawn = 2;
        private const int RecordDespawnMarks = 3;
        /// <summary>Desync check asked; the record's network id is the check id.</summary>
        private const int RecordDesyncRequest = 4;
        /// <summary>Answer to a desync check: requester player id, then <see cref="DesyncReport"/> entries.</summary>
        private const int RecordDesyncReport = 5;

        /// <summary>A client answers at most one desync check per this many seconds from each requester.</summary>
        private const float DesyncAnswerInterval = 2f;

        // Kinds of received events the network simulation holds back
        private const int SimulatedBatch = 0;
        private const int SimulatedSpawnSnapshot = 1;
        private const int SimulatedOwnershipSnapshot = 2;
        private const int SimulatedDespawnSnapshot = 3;

        /// <summary>
        /// Delay after joining before asking for the spawned objects and current owners, so the other clients see
        /// us first.
        /// </summary>
        private const float SnapshotDelay = 2f;

        // Wire encodings: records in a batch, despawn range snapshots and desync reports use varints (see
        // ReplicaBatchCodec), since their size depends on the values. Ownership snapshot entries and despawn marks
        // use fixed-width little-endian fields instead, so a payload can be split into entries and checked by its
        // length alone; spawn snapshots use ReplicatedEventCodec, like any event's arguments.

        /// <summary>Ownership snapshot entries per network event: networkId (int64), ownerId, version, writer (int32).</summary>
        private const int SnapshotEntriesPerEvent = 200;
        private const int SnapshotEntrySize = 20;
        /// <summary>A despawn range snapshot event is sent before it passes this size.</summary>
        private const int DespawnSnapshotMaxSize = 1000;

        /// <summary>
        /// Runtime ids are negative 64-bit: -(playerId &lt;&lt; RuntimeIdPlayerShift | counter), 24 bits of player id
        /// and 39 of counter, so each player allocates from its own range without asking anyone, and they never
        /// collide with editor-assigned or per-player ids, which stay positive.
        /// </summary>
        private const int RuntimeIdPlayerShift = 39;
        private const long MaxRuntimeIdCounter = (1L << RuntimeIdPlayerShift) - 1;
        private const int MaxRuntimeIdPlayerId = (1 << 24) - 1;
        /// <summary>Spawn snapshot entries per network event: spawnable index, network id, spawn tag, position, rotation.</summary>
        private const int SpawnSnapshotEntriesPerEvent = 64;
        private const int SpawnSnapshotValuesPerEntry = 5;

        /// <summary>Despawn filter: every spawned object.</summary>
        private const int DespawnFilterAll = 0;
        /// <summary>Despawn filter: copies of the given spawnable indices.</summary>
        private const int DespawnFilterSpawnable = 1;
        /// <summary>Despawn filter: copies spawned with the given spawn tags (see <see cref="SpawnTagged"/>).</summary>
        private const int DespawnFilterTag = 2;
        /// <summary>Bytes per despawn mark: filter kind, filter value, player id (int32), counter (int64).</summary>
        private const int DespawnMarkSize = 20;

        [Tooltip("Filled by the editor on scene save and play: every prefab with a ReplicatedObject on its root, " +
                 "then every ReplicatedObject in this scene. Spawn copies any of them on every client. " +
                 "Only the index in this list is sent.")]
        [SerializeField] private GameObject[] spawnables = new GameObject[0];
        /// <summary>
        /// ReplicatedObject (Reference) -> network id (Int), for every ReplicatedObject in this scene. Filled by the
        /// editor on scene save and play. Unity can't serialize a DataDictionary, so it is saved through Odin, which
        /// stores it entry by entry. The keys are the objects' UdonBehaviours, which is what they are at runtime.
        /// </summary>
        [OdinSerialize] private DataDictionary sceneNetworkIds;

        /// <summary>networkId (Long) -> ReplicatedObject</summary>
        private DataDictionary _replicas;
        /// <summary>playerId (int) -> true, for players that left. Player ids are never reused.</summary>
        private DataDictionary _leftPlayers;
        /// <summary>networkId (Long) -> [ownerId, version, writer], for ownership that arrived before its replica registered</summary>
        private DataDictionary _pendingOwnership;
        /// <summary>
        /// playerId (Int) -> runtime id counters of that player's despawned copies, as a <see cref="DespawnRanges"/>
        /// set (Reference to long[]), so a late spawn can't bring them back. Copies mostly despawn in order, so this
        /// stays a few ranges per player.
        /// </summary>
        private DataDictionary _despawnRanges;
        /// <summary>
        /// despawn mark key (string, see <see cref="GetDespawnMarkKey"/>) -> runtime id counter (Long): copies matching
        /// that filter, spawned by that player up to this counter, were despawned and can't be spawned again
        /// </summary>
        private DataDictionary _despawnMarks;
        private long _nextRuntimeIdCounter = 1;
        /// <summary>Whether this client already asked for versioned state after joining.</summary>
        private bool _versionedStatesRequested;

        /// <summary>Records waiting for the next flush, in send order.</summary>
        private byte[] _batch;
        private int _batchLength;
        private int _batchRecordCount;
        /// <summary>Send times of the last <see cref="MaxBatchesPerSecond"/> batches, oldest at <see cref="_batchSendHead"/>.</summary>
        private float[] _batchSendTimes;
        private int _batchSendHead;
        /// <summary>Scratch for <see cref="ReplicaBatchCodec.ReadRecordHeader"/>.</summary>
        private long[] _recordHeader;
        private int _batchesSent;
        private int _batchBytesSent;
        private int _batchesReceived;

        /// <summary>Id of the last desync check this client asked for; 0 if none.</summary>
        private int _desyncCheckId;
        /// <summary>networkId (Long) -> <see cref="DesyncReport"/> entry (long[]): this client's values when it asked</summary>
        private DataDictionary _desyncLocal;
        /// <summary>playerId (Int) -> DataDictionary of networkId (Long) -> entry (long[]), from each report</summary>
        private DataDictionary _desyncRemote;
        /// <summary>playerId (Int) -> time (Float) we last answered that player's desync check</summary>
        private DataDictionary _desyncAnswered;

        // Debug-only network simulation, see SetNetworkSimulation. Runtime only, never serialized.
        private int _simLatencyMs;
        private int _simJitterMs;
        private bool _simShuffle;
        private int _simShuffleSeed = 1;
        /// <summary>Held-back received events, sorted by release time: parallel arrays, the first _simCount used.</summary>
        private float[] _simTimes;
        private int[] _simKinds;
        private int[] _simSenders;
        private object[] _simData;
        private int[] _simCounts;
        private int _simCount;

        [CanBeNull] private NetReplicaDebugLog _debugLog;

        /// <summary>Log recording this manager's traffic, or null. See <see cref="NetReplicaDebugLog"/>.</summary>
        [PublicAPI] [CanBeNull]
        public NetReplicaDebugLog DebugLog => _debugLog;

        [PublicAPI]
        public int ReplicaCount => _replicas == null ? 0 : _replicas.Count;

        [PublicAPI]
        public int SpawnableCount => spawnables == null ? 0 : spawnables.Length;

        /// <summary>Number of scene ReplicatedObjects the editor gave a network id.</summary>
        [PublicAPI]
        public int SceneReplicaCount => sceneNetworkIds == null ? 0 : sceneNetworkIds.Count;

        /// <summary>Objects created by <see cref="Spawn"/> that exist on this client.</summary>
        [PublicAPI]
        public int SpawnedCount
        {
            get
            {
                EnsureInit();
                var replicas = _replicas.GetValues();
                var count = 0;
                for (var i = 0; i < replicas.Count; i++)
                {
                    var replica = (ReplicatedObject)replicas[i].Reference;
                    if (replica != null && replica.IsSpawned) count++;
                }

                return count;
            }
        }

        /// <summary>Frame batches this client sent.</summary>
        [PublicAPI] public int BatchesSent => _batchesSent;
        /// <summary>Bytes of frame batches this client sent.</summary>
        [PublicAPI] public int BatchBytesSent => _batchBytesSent;
        /// <summary>Frame batches this client received.</summary>
        [PublicAPI] public int BatchesReceived => _batchesReceived;
        /// <summary>Bytes waiting for the next flush.</summary>
        [PublicAPI] public int PendingBatchBytes => _batchLength;

        public override void PostLateUpdate()
        {
            if (_simCount != 0) ReleaseSimulated(false);
            if (_batchLength == 0) return;
            if (!ReplicaBatchCodec.HasFreeSendSlot(_batchSendTimes, _batchSendHead, Time.realtimeSinceStartup)) return;
            FlushBatch();
        }

        public override void OnPlayerJoined(VRCPlayerApi player)
        {
            if (!player.isLocal) return;
            SendCustomEventDelayedSeconds(nameof(_RequestSnapshot), SnapshotDelay);
            SendCustomEventDelayedSeconds(nameof(_RequestVersionedStates), SnapshotDelay);
        }

        /// <summary>
        /// Late join: asks the owners for the state of every behaviour with versioned state that hasn't received any.
        /// Copies created later from the spawn snapshot ask for theirs when they are created.
        /// </summary>
        public void _RequestVersionedStates()
        {
            EnsureInit();
            _versionedStatesRequested = true;
            var replicas = _replicas.GetValues();
            for (var i = 0; i < replicas.Count; i++)
                RequestVersionedStates((ReplicatedObject)replicas[i].Reference);
        }

        /// <summary>
        /// Called by <see cref="ReplicatedObject"/> once it and its behaviours are registered. Another player's
        /// PlayerObject copy can appear after the join-time request went out; it asks for its state then.
        /// Spawned copies don't need this: their owner's state follows the spawn record in the same stream.
        /// </summary>
        public void _OnReplicaReady(ReplicatedObject replica)
        {
            if (!_versionedStatesRequested || replica == null || !replica.IsPerPlayer || replica.IsOwner) return;
            RequestVersionedStates(replica);
        }

        private static void RequestVersionedStates([CanBeNull] ReplicatedObject replica)
        {
            if (replica == null) return;
            var behaviours = replica.GetBehaviours();
            foreach (var behaviour in behaviours)
                if (behaviour != null) behaviour._RequestVersionedStateIfUnknown();
        }

        public override void OnPlayerLeft(VRCPlayerApi player)
        {
            EnsureInit();
            _leftPlayers[player.playerId] = true;

            var replicas = _replicas.GetValues();
            for (var i = 0; i < replicas.Count; i++)
            {
                var replica = (ReplicatedObject)replicas[i].Reference;
                if (replica != null) replica._OnPlayerLeft(player.playerId);
            }
        }

        /// <summary>Called by <see cref="NetReplicaDebugLog"/> to start recording. Null stops it.</summary>
        public void _SetDebugLog([CanBeNull] NetReplicaDebugLog log)
        {
            _debugLog = log;
        }

        private void EnsureInit()
        {
            if (_replicas == null) _replicas = new DataDictionary();
            if (_leftPlayers == null) _leftPlayers = new DataDictionary();
            if (_pendingOwnership == null) _pendingOwnership = new DataDictionary();
            if (_despawnRanges == null) _despawnRanges = new DataDictionary();
            if (_despawnMarks == null) _despawnMarks = new DataDictionary();
            if (_batch == null) _batch = new byte[ReplicaBatchCodec.MaxBatchSize];
            if (_batchSendTimes == null) _batchSendTimes = ReplicaBatchCodec.CreateSendTimes(MaxBatchesPerSecond);
            if (_recordHeader == null) _recordHeader = new long[ReplicaBatchCodec.HeaderSize];
            if (_desyncLocal == null) _desyncLocal = new DataDictionary();
            if (_desyncRemote == null) _desyncRemote = new DataDictionary();
            if (_desyncAnswered == null) _desyncAnswered = new DataDictionary();
        }

        #region Registry

        /// <summary>
        /// The network id the editor assigned to <paramref name="replica"/>, or <see cref="InvalidNetworkId"/> if it
        /// isn't one of this scene's objects (a runtime copy, or an object in another scene). For per-player
        /// replicas this is the base id of the PlayerObject template.
        /// </summary>
        [PublicAPI]
        public long GetSceneNetworkId(ReplicatedObject replica)
        {
            if (replica == null || sceneNetworkIds == null) return InvalidNetworkId;
            if (!sceneNetworkIds.TryGetValue(new DataToken(replica), TokenType.Int, out var id)) return InvalidNetworkId;
            return id.Int;
        }

        /// <summary>
        /// Registers a replica under its current <see cref="ReplicatedObject.NetworkId"/>.
        /// Fails if the id is invalid or already taken by another replica.
        /// </summary>
        [PublicAPI]
        public bool Register(ReplicatedObject replica)
        {
            if (replica == null) return false;
            EnsureInit();

            var id = replica.NetworkId;
            if (id == InvalidNetworkId)
            {
                Debug.LogError($"{LogPrefix}Cannot register {replica.name}: network id is not assigned");
                return false;
            }

            if (_replicas.TryGetValue(id, out var existing))
            {
                var existingReplica = (ReplicatedObject)existing.Reference;
                if (existingReplica == replica) return true;
                if (existingReplica != null)
                {
                    Debug.LogError(
                        $"{LogPrefix}Cannot register {replica.name}: network id {id} is already used by {existingReplica.name}");
                    return false;
                }
            }

            _replicas[id] = new DataToken(replica);
            if (_debugLog != null) _debugLog.Log(id, NetReplicaDebugLog.KindRegister, $"{replica.name} registered");

            if (_pendingOwnership.TryGetValue(id, out var pending))
            {
                _pendingOwnership.Remove(id);
                var entry = pending.DataList;
                replica._ApplyOwnership(entry[0].Int, entry[1].Int, entry[2].Int);
            }

            return true;
        }

        /// <summary>
        /// Removes the mapping for <paramref name="networkId"/>, but only if it still points at <paramref name="replica"/>.
        /// </summary>
        [PublicAPI]
        public void Unregister(ReplicatedObject replica, long networkId)
        {
            if (_replicas == null || networkId == InvalidNetworkId) return;
            if (!_replicas.TryGetValue(networkId, out var existing)) return;

            var existingReplica = (ReplicatedObject)existing.Reference;
            if (existingReplica != null && existingReplica != replica) return;

            _replicas.Remove(networkId);
            if (_debugLog != null)
            {
                var replicaName = replica != null ? replica.name : "(destroyed)";
                _debugLog.Log(networkId, NetReplicaDebugLog.KindRegister, $"{replicaName} unregistered");
            }
        }

        [PublicAPI] [CanBeNull]
        public ReplicatedObject GetReplica(long networkId)
        {
            if (_replicas == null || networkId == InvalidNetworkId) return null;
            if (!_replicas.TryGetValue(networkId, out var token)) return null;
            return (ReplicatedObject)token.Reference;
        }

        [PublicAPI]
        public bool HasReplica(long networkId)
        {
            return GetReplica(networkId) != null;
        }

        /// <summary>Replicas registered on this client, in no particular order.</summary>
        [PublicAPI]
        public ReplicatedObject[] GetReplicas()
        {
            EnsureInit();
            var values = _replicas.GetValues();
            var result = new ReplicatedObject[values.Count];
            for (var i = 0; i < result.Length; i++) result[i] = (ReplicatedObject)values[i].Reference;
            return result;
        }

        #endregion

        #region Events

        /// <summary>
        /// Sends event <paramref name="eventIndex"/> of the ReplicatedBehaviour with <paramref name="behaviourId"/> on
        /// the replica with <paramref name="networkId"/> to the targeted clients.
        /// <paramref name="payload"/> is the arguments encoded by <see cref="ReplicatedEventCodec"/>.
        /// Prefer <see cref="ReplicatedBehaviour.SendReplicatedEvent(ReplicaEventTarget,string)"/>.
        /// </summary>
        [PublicAPI]
        public void SendEvent(ReplicaEventTarget target, long networkId, int behaviourId, int eventIndex,
            [CanBeNull] byte[] payload)
        {
            if (networkId == InvalidNetworkId)
            {
                Debug.LogError($"{LogPrefix}Cannot send event #{eventIndex}: invalid network id");
                return;
            }

            if (behaviourId == ReplicatedObject.InvalidBehaviourId)
            {
                Debug.LogError($"{LogPrefix}Cannot send event #{eventIndex} to {networkId}: invalid behaviour id");
                return;
            }

            if (eventIndex < 0 || eventIndex > ReplicaBatchCodec.MaxEventIndex)
            {
                Debug.LogError($"{LogPrefix}Cannot send event to {networkId}/{behaviourId}: invalid event index {eventIndex}");
                return;
            }

            if (payload == null) payload = new byte[0];
            if (_debugLog != null) _debugLog._LogEventSent((int)target, networkId, behaviourId, eventIndex, payload);

            // Every queued record goes to Others: All and Owner are resolved locally first
            switch (target)
            {
                case ReplicaEventTarget.Self:
                    Dispatch(Networking.LocalPlayer, networkId, behaviourId, eventIndex, payload, false);
                    return;
                case ReplicaEventTarget.All:
                    Dispatch(Networking.LocalPlayer, networkId, behaviourId, eventIndex, payload, false);
                    QueueRecord(networkId, behaviourId, eventIndex, 0, payload);
                    return;
                case ReplicaEventTarget.Others:
                    QueueRecord(networkId, behaviourId, eventIndex, 0, payload);
                    return;
                case ReplicaEventTarget.Owner:
                    // Network events can't target a single player, so broadcast and let non-owners drop it
                    var replica = GetReplica(networkId);
                    if (replica != null && replica.IsOwner)
                    {
                        Dispatch(Networking.LocalPlayer, networkId, behaviourId, eventIndex, payload, false);
                        return;
                    }

                    QueueRecord(networkId, behaviourId, eventIndex, ReplicaBatchCodec.FlagOwnerOnly, payload);
                    return;
                default:
                    Debug.LogError($"{LogPrefix}Unknown event target: {target}");
                    return;
            }
        }

        /// <summary>Sends every queued record now, ignoring the batch rate. Use before sending anything outside the batch.</summary>
        [PublicAPI]
        public void FlushBatch()
        {
            if (_batchLength == 0) return;

            var data = new byte[_batchLength];
            System.Array.Copy(_batch, 0, data, 0, _batchLength);
            _batchLength = 0;
            _batchRecordCount = 0;
            SendBatch(data);
        }

        private void SendBatch(byte[] data)
        {
            EnsureInit();
            _batchSendHead = ReplicaBatchCodec.RecordSend(_batchSendTimes, _batchSendHead, Time.realtimeSinceStartup);
            _batchesSent++;
            _batchBytesSent += data.Length;
            SendCustomNetworkEvent(NetworkEventTarget.Others, nameof(_ReceiveBatch), data);
        }

        /// <summary>
        /// Adds a record for the other clients to the current batch. A batch that would pass
        /// <see cref="ReplicaBatchCodec.MaxBatchSize"/> goes out first, whatever the rate, so it is never split;
        /// VRChat queues events over its rate limit rather than dropping them, so order is kept.
        /// </summary>
        private void QueueRecord(long networkId, int behaviourId, int eventIndex, int flags, byte[] payload)
        {
            EnsureInit();
            var size = ReplicaBatchCodec.GetRecordSize(networkId, behaviourId, payload.Length);
            if (_batchLength + size > ReplicaBatchCodec.MaxBatchSize) FlushBatch();

            if (size > ReplicaBatchCodec.MaxBatchSize)
            {
                // Too big for any batch: send it alone. VRChat splits it, and each part counts toward its rate limit.
                var single = new byte[size];
                ReplicaBatchCodec.WriteRecord(single, 0, networkId, behaviourId, eventIndex, flags, payload);
                SendBatch(single);
                return;
            }

            _batchLength = ReplicaBatchCodec.WriteRecord(_batch, _batchLength, networkId, behaviourId, eventIndex,
                flags, payload);
            _batchRecordCount++;
        }

        private void QueueManagerRecord(long networkId, int recordKind, byte[] payload)
        {
            QueueRecord(networkId, ReplicaBatchCodec.ManagerBehaviourId, recordKind, 0, payload);
        }

        /// <summary>
        /// Network entry point: a frame batch of replica events and manager records, handled in order.
        /// Not meant to be called directly; use <see cref="SendEvent"/>.
        /// </summary>
        [NetworkCallable(MaxBatchesPerSecond)]
        public void _ReceiveBatch(byte[] batch)
        {
            if (!NetworkCalling.InNetworkCall || batch == null) return;
            var sender = NetworkCalling.CallingPlayer;
            if (!Utilities.IsValid(sender)) return;

            if (IsSimulatingNetwork) QueueSimulated(SimulatedBatch, sender, batch, 0);
            else HandleBatch(sender, batch);
        }

        private void HandleBatch(VRCPlayerApi sender, byte[] batch)
        {
            EnsureInit();
            _batchesReceived++;
            var offset = 0;
            while (offset < batch.Length)
            {
                var next = ReplicaBatchCodec.ReadRecordHeader(batch, offset, _recordHeader);
                if (next < 0)
                {
                    Debug.LogError($"{LogPrefix}Rejected the rest of a batch from {sender.displayName}: malformed record at byte {offset} of {batch.Length}");
                    return;
                }

                // Read everything out of the shared header before dispatching: a handler may send events
                var networkId = _recordHeader[ReplicaBatchCodec.HeaderNetworkId];
                var behaviourId = (int)_recordHeader[ReplicaBatchCodec.HeaderBehaviourId];
                var eventIndex = (int)_recordHeader[ReplicaBatchCodec.HeaderEventIndex];
                var flags = (int)_recordHeader[ReplicaBatchCodec.HeaderFlags];
                var payload = ReplicaBatchCodec.CopyPayload(batch, _recordHeader);
                offset = next;

                if (behaviourId == ReplicaBatchCodec.ManagerBehaviourId)
                    ReceiveManagerRecord(sender, networkId, eventIndex, payload);
                else
                    Dispatch(sender, networkId, behaviourId, eventIndex, payload,
                        (flags & ReplicaBatchCodec.FlagOwnerOnly) != 0);
            }
        }

        private void ReceiveManagerRecord(VRCPlayerApi sender, long networkId, int recordKind, byte[] payload)
        {
            switch (recordKind)
            {
                case RecordOwnership:
                {
                    var args = ReplicatedEventCodec.Decode(payload, GetOwnershipTags(), 0, 2);
                    if (args == null) break;
                    ApplyOwnership(networkId, (int)args[0], (int)args[1], sender.playerId);
                    return;
                }
                case RecordSpawn:
                {
                    var args = ReplicatedEventCodec.Decode(payload, GetSpawnTags(), 0, 4);
                    if (args == null) break;
                    ReceiveSpawn(sender, (int)args[0], networkId, (int)args[1], (Vector3)args[2], (Quaternion)args[3]);
                    return;
                }
                case RecordDespawn:
                    ReceiveDespawn(sender, networkId);
                    return;
                case RecordDespawnMarks:
                    if (payload.Length % DespawnMarkSize != 0) break;
                    ApplyDespawnMarks(payload);
                    return;
                case RecordDesyncRequest:
                    AnswerDesyncCheck(sender, networkId);
                    return;
                case RecordDesyncReport:
                    if (!ReceiveDesyncReport(sender, networkId, payload)) break;
                    return;
            }

            Debug.LogError($"{LogPrefix}Rejected manager record {recordKind} for {networkId} from {sender.displayName}: malformed");
        }

        private static int[] GetOwnershipTags()
        {
            return new[] { ReplicatedEventCodec.ArgInt, ReplicatedEventCodec.ArgInt };
        }

        private static int[] GetSpawnTags()
        {
            return new[]
            {
                ReplicatedEventCodec.ArgInt, ReplicatedEventCodec.ArgInt, ReplicatedEventCodec.ArgVector3,
                ReplicatedEventCodec.ArgQuaternion
            };
        }

        private void Dispatch(VRCPlayerApi sender, long networkId, int behaviourId, int eventIndex, byte[] payload,
            bool ownerOnly)
        {
            var replica = GetReplica(networkId);
            if (replica == null)
            {
                // Expected for late joiners / replicas that haven't started yet on this client
                Debug.LogWarning($"{LogPrefix}Dropped event #{eventIndex}: no replica with network id {networkId}");
                if (_debugLog != null)
                    _debugLog._LogEventReceived(sender, networkId, behaviourId, eventIndex, payload, "no replica with this id");
                return;
            }

            if (ownerOnly && !replica.IsOwner)
            {
                if (_debugLog != null)
                    _debugLog._LogEventReceived(sender, networkId, behaviourId, eventIndex, payload, "for the owner only");
                return;
            }

            if (_debugLog != null)
            {
                var dropReason = replica.GetBehaviour(behaviourId) == null ? "no behaviour with this id" : null;
                _debugLog._LogEventReceived(sender, networkId, behaviourId, eventIndex, payload, dropReason);
            }

            replica._DispatchNetworkEvent(sender, behaviourId, eventIndex, payload);
        }

        #endregion

        #region Network simulation

        /// <summary>Whether received events are held back by <see cref="SetNetworkSimulation"/>.</summary>
        [PublicAPI] public bool IsSimulatingNetwork => _simLatencyMs > 0 || _simJitterMs > 0 || _simShuffle;
        [PublicAPI] public int SimulatedLatencyMs => _simLatencyMs;
        [PublicAPI] public int SimulatedJitterMs => _simJitterMs;
        [PublicAPI] public bool IsShufflingRecords => _simShuffle;
        /// <summary>Received events held back, waiting for their release time.</summary>
        [PublicAPI] public int SimulatedQueueCount => _simCount;

        /// <summary>
        /// Debug only: holds back what this client receives (batches and the late-join snapshots) by
        /// <paramref name="latencyMs"/> plus a random 0 to <paramref name="jitterMs"/> per event, so enough jitter
        /// lets batches overtake each other. <paramref name="shuffle"/> also shuffles the records inside each batch,
        /// which VRChat never does, to stress the version rules. Sending and local dispatch are not delayed.
        /// All zero and false turns it off and releases everything held back, in order. Only this client is
        /// affected, nothing is sent, and it is never saved.
        /// </summary>
        [PublicAPI]
        public void SetNetworkSimulation(int latencyMs, int jitterMs, bool shuffle)
        {
            _simLatencyMs = latencyMs < 0 ? 0 : latencyMs;
            _simJitterMs = jitterMs < 0 ? 0 : jitterMs;
            _simShuffle = shuffle;

            var label = IsSimulatingNetwork ? GetNetworkSimulationLabel() : "off";
            Debug.LogWarning($"{LogPrefix}Network simulation: {label}");
            if (_debugLog != null) _debugLog.Log(InvalidNetworkId, NetReplicaDebugLog.KindInfo, $"network simulation: {label}");

            if (!IsSimulatingNetwork) ReleaseSimulated(true);
        }

        /// <summary>The simulation settings and queue as one line, e.g. "LAG 250±200 ms, 3 queued"; empty when off.</summary>
        [PublicAPI]
        public string GetNetworkSimulationLabel()
        {
            if (!IsSimulatingNetwork) return "";
            var text = $"LAG {_simLatencyMs}";
            if (_simJitterMs > 0) text += $"±{_simJitterMs}";
            text += " ms";
            if (_simShuffle) text += " shuffled";
            return text + $", {_simCount} queued";
        }

        private void QueueSimulated(int kind, VRCPlayerApi sender, byte[] data, int count)
        {
            EnsureSimulatedCapacity(_simCount + 1);
            if (kind == SimulatedBatch && _simShuffle)
            {
                _simShuffleSeed = NetworkSimulation.NextRandom(_simShuffleSeed);
                data = NetworkSimulation.ShuffleRecords(data, _simShuffleSeed);
            }

            var time = NetworkSimulation.GetReleaseTime(Time.realtimeSinceStartup, _simLatencyMs, _simJitterMs,
                Random.value);
            var at = NetworkSimulation.FindInsertIndex(_simTimes, _simCount, time);
            var tail = _simCount - at;
            if (tail > 0)
            {
                System.Array.Copy(_simTimes, at, _simTimes, at + 1, tail);
                System.Array.Copy(_simKinds, at, _simKinds, at + 1, tail);
                System.Array.Copy(_simSenders, at, _simSenders, at + 1, tail);
                System.Array.Copy(_simData, at, _simData, at + 1, tail);
                System.Array.Copy(_simCounts, at, _simCounts, at + 1, tail);
            }

            _simTimes[at] = time;
            _simKinds[at] = kind;
            _simSenders[at] = sender.playerId;
            _simData[at] = data;
            _simCounts[at] = count;
            _simCount++;
        }

        /// <summary>Handles the held-back events that are due, or all of them.</summary>
        private void ReleaseSimulated(bool all)
        {
            if (_simCount == 0) return;
            var now = Time.realtimeSinceStartup;
            var due = 0;
            while (due < _simCount && (all || _simTimes[due] <= now)) due++;
            if (due == 0) return;

            // Take them out of the queue first: a handler may run long enough for more to arrive
            var kinds = new int[due];
            var senders = new int[due];
            var data = new object[due];
            var counts = new int[due];
            System.Array.Copy(_simKinds, 0, kinds, 0, due);
            System.Array.Copy(_simSenders, 0, senders, 0, due);
            System.Array.Copy(_simData, 0, data, 0, due);
            System.Array.Copy(_simCounts, 0, counts, 0, due);

            var rest = _simCount - due;
            if (rest > 0)
            {
                System.Array.Copy(_simTimes, due, _simTimes, 0, rest);
                System.Array.Copy(_simKinds, due, _simKinds, 0, rest);
                System.Array.Copy(_simSenders, due, _simSenders, 0, rest);
                System.Array.Copy(_simData, due, _simData, 0, rest);
                System.Array.Copy(_simCounts, due, _simCounts, 0, rest);
            }

            for (var i = rest; i < _simCount; i++) _simData[i] = null;
            _simCount = rest;

            for (var i = 0; i < due; i++)
            {
                var sender = VRCPlayerApi.GetPlayerById(senders[i]);
                if (!Utilities.IsValid(sender))
                {
                    // It would have arrived while they were still here
                    if (_debugLog != null)
                        _debugLog.Log(InvalidNetworkId, NetReplicaDebugLog.KindDrop,
                            $"simulated delay: dropped an event from player {senders[i]}, who left");
                    continue;
                }

                var bytes = (byte[])data[i];
                switch (kinds[i])
                {
                    case SimulatedBatch:
                        HandleBatch(sender, bytes);
                        break;
                    case SimulatedSpawnSnapshot:
                        HandleSpawnSnapshot(sender, bytes, counts[i]);
                        break;
                    case SimulatedOwnershipSnapshot:
                        HandleOwnershipSnapshot(sender, bytes);
                        break;
                    case SimulatedDespawnSnapshot:
                        HandleDespawnSnapshot(sender, bytes);
                        break;
                }
            }
        }

        private void EnsureSimulatedCapacity(int capacity)
        {
            if (_simTimes != null && _simTimes.Length >= capacity) return;
            var size = _simTimes == null ? 16 : _simTimes.Length * 2;
            while (size < capacity) size *= 2;

            var times = new float[size];
            var kinds = new int[size];
            var senders = new int[size];
            var data = new object[size];
            var counts = new int[size];
            if (_simTimes != null)
            {
                System.Array.Copy(_simTimes, 0, times, 0, _simCount);
                System.Array.Copy(_simKinds, 0, kinds, 0, _simCount);
                System.Array.Copy(_simSenders, 0, senders, 0, _simCount);
                System.Array.Copy(_simData, 0, data, 0, _simCount);
                System.Array.Copy(_simCounts, 0, counts, 0, _simCount);
            }

            _simTimes = times;
            _simKinds = kinds;
            _simSenders = senders;
            _simData = data;
            _simCounts = counts;
        }

        #endregion

        #region Desync check

        /// <summary>Id of the last desync check this client asked for, or 0.</summary>
        [PublicAPI] public int DesyncCheckId => _desyncCheckId;

        /// <summary>Number of clients that answered the last desync check.</summary>
        [PublicAPI] public int DesyncReportCount => _desyncRemote == null ? 0 : _desyncRemote.Count;

        /// <summary>
        /// Asks every other client for its view of every replica (owner, versions, state checksum) and keeps this
        /// client's view from now to compare with. Answers come back in their batches; read the result with
        /// <see cref="GetDesyncStatus"/>. For debugging: nothing is sent until someone calls this.
        /// </summary>
        /// <returns>The check's id.</returns>
        [PublicAPI]
        public int RequestDesyncCheck()
        {
            EnsureInit();
            _desyncCheckId++;
            _desyncLocal = new DataDictionary();
            _desyncRemote = new DataDictionary();

            var replicas = _replicas.GetValues();
            for (var i = 0; i < replicas.Count; i++)
            {
                var replica = (ReplicatedObject)replicas[i].Reference;
                if (replica == null) continue;
                _desyncLocal[replica.NetworkId] = new DataToken(GetDesyncEntry(replica));
            }

            QueueManagerRecord(_desyncCheckId, RecordDesyncRequest, new byte[0]);
            if (_debugLog != null)
                _debugLog.Log(InvalidNetworkId, NetReplicaDebugLog.KindInfo,
                    $"desync check #{_desyncCheckId} asked, {_desyncLocal.Count} replicas here");
            return _desyncCheckId;
        }

        /// <summary>
        /// This client's <see cref="DesyncReport"/> entry for <paramref name="replica"/>: owner, ownership version,
        /// and the sum of state versions and the combined checksum of its behaviours with versioned state.
        /// </summary>
        [PublicAPI]
        public long[] GetDesyncEntry(ReplicatedObject replica)
        {
            var entry = new long[DesyncReport.EntrySize];
            entry[DesyncReport.EntryNetworkId] = replica.NetworkId;
            entry[DesyncReport.EntryOwnerId] = replica.OwnerId;
            entry[DesyncReport.EntryOwnershipVersion] = replica.OwnershipVersion;

            long versions = 0;
            long checksum = 0;
            var behaviours = replica.GetBehaviours();
            foreach (var behaviour in behaviours)
            {
                if (behaviour == null || !behaviour.UsesVersionedState) continue;
                versions += behaviour.StateVersion;
                // Behaviours may be listed in another order on another client, so combine without order
                var part = ReplicaChecksum.MixLong(ReplicaChecksum.Mix(ReplicaChecksum.Seed, behaviour.NetworkId),
                    behaviour.GetStateChecksum());
                checksum = ReplicaChecksum.CombineUnordered(checksum, part);
            }

            entry[DesyncReport.EntryStateVersionSum] = versions;
            entry[DesyncReport.EntryChecksum] = checksum;
            return entry;
        }

        /// <summary>
        /// Worst <see cref="DesyncReport"/> status of <paramref name="networkId"/> across the answers to the last
        /// check, or <see cref="DesyncReport.StatusUnknown"/> if there is none yet.
        /// </summary>
        [PublicAPI]
        public int GetDesyncStatus(long networkId)
        {
            if (_desyncCheckId == 0 || _desyncRemote == null) return DesyncReport.StatusUnknown;
            var local = GetDesyncEntryFrom(_desyncLocal, networkId);
            var status = DesyncReport.StatusUnknown;
            var reports = _desyncRemote.GetValues();
            for (var i = 0; i < reports.Count; i++)
                status = DesyncReport.Worst(status,
                    DesyncReport.Classify(local, GetDesyncEntryFrom(reports[i].DataDictionary, networkId)));
            return status;
        }

        /// <summary>Every network id in the last check, here or in any answer.</summary>
        [PublicAPI]
        public DataList GetDesyncIds()
        {
            var ids = new DataList();
            if (_desyncLocal == null || _desyncRemote == null) return ids;
            var seen = new DataDictionary();
            AddKeys(_desyncLocal, ids, seen);
            var reports = _desyncRemote.GetValues();
            for (var i = 0; i < reports.Count; i++) AddKeys(reports[i].DataDictionary, ids, seen);
            return ids;
        }

        /// <summary>One line on the last check: how many answered, and how many replicas differ.</summary>
        [PublicAPI]
        public string GetDesyncSummary()
        {
            if (_desyncCheckId == 0) return "";
            int desync = 0, missing = 0, behind = 0;
            var ids = GetDesyncIds();
            for (var i = 0; i < ids.Count; i++)
            {
                var status = GetDesyncStatus(ids[i].Long);
                if (status == DesyncReport.StatusDesync) desync++;
                else if (status == DesyncReport.StatusMissing) missing++;
                else if (status == DesyncReport.StatusBehind) behind++;
            }

            var text = $"check #{_desyncCheckId}: {DesyncReportCount} answered";
            if (DesyncReportCount == 0) return text;
            if (desync == 0 && missing == 0 && behind == 0) return text + ", all same";
            return text + $", {desync} desync, {missing} missing, {behind} behind";
        }

        /// <summary>This client's and every answer's values for <paramref name="networkId"/>, one line each.</summary>
        [PublicAPI]
        public string GetDesyncDetail(long networkId)
        {
            if (_desyncCheckId == 0) return "";
            var local = GetDesyncEntryFrom(_desyncLocal, networkId);
            var text = $"desync check #{_desyncCheckId}\n  here: {FormatDesyncEntry(local)}";

            var players = _desyncRemote.GetKeys();
            for (var i = 0; i < players.Count; i++)
            {
                var remote = GetDesyncEntryFrom(_desyncRemote[players[i]].DataDictionary, networkId);
                var status = DesyncReport.Classify(local, remote);
                text += $"\n  {NetReplicaDebugLog.FormatPlayerId(players[i].Int)}: {FormatDesyncEntry(remote)} " +
                        $"<b>{DesyncReport.GetStatusName(status)}</b>";
            }

            return text;
        }

        private void AnswerDesyncCheck(VRCPlayerApi requester, long checkId)
        {
            EnsureInit();
            var now = Time.realtimeSinceStartup;
            var requesterId = requester.playerId;
            if (_desyncAnswered.TryGetValue(requesterId, out var last) && now - last.Float < DesyncAnswerInterval) return;
            _desyncAnswered[requesterId] = now;

            var replicas = _replicas.GetValues();
            var entries = new long[replicas.Count][];
            var count = 0;
            var size = ReplicaBatchCodec.GetVarIntSize(requesterId);
            for (var i = 0; i < replicas.Count; i++)
            {
                var replica = (ReplicatedObject)replicas[i].Reference;
                if (replica == null) continue;
                var entry = GetDesyncEntry(replica);
                size += DesyncReport.GetEntrySize(entry);
                entries[count++] = entry;
            }

            var payload = new byte[size];
            var offset = ReplicaBatchCodec.WriteVarInt(payload, 0, requesterId);
            for (var i = 0; i < count; i++) offset = DesyncReport.WriteEntry(payload, offset, entries[i]);

            QueueManagerRecord(checkId, RecordDesyncReport, payload);
            if (_debugLog != null)
                _debugLog.Log(InvalidNetworkId, NetReplicaDebugLog.KindInfo,
                    $"answered desync check #{checkId} from {NetReplicaDebugLog.FormatPlayer(requester)}: {count} replicas, {size} bytes");
        }

        /// <returns>False if the report is malformed.</returns>
        private bool ReceiveDesyncReport(VRCPlayerApi sender, long checkId, byte[] payload)
        {
            EnsureInit();
            var header = new long[1];
            var offset = ReplicaBatchCodec.ReadVarInt(payload, 0, payload.Length, header, 0);
            if (offset < 0) return false;
            // Everyone gets every answer; keep only answers to our current check
            if (header[0] != GetLocalPlayerId() || checkId != _desyncCheckId) return true;

            var entries = new DataDictionary();
            while (offset < payload.Length)
            {
                var entry = new long[DesyncReport.EntrySize];
                offset = DesyncReport.ReadEntry(payload, offset, payload.Length, entry);
                if (offset < 0) return false;
                entries[entry[DesyncReport.EntryNetworkId]] = new DataToken(entry);
            }

            _desyncRemote[sender.playerId] = entries;
            if (_debugLog != null)
                _debugLog.Log(InvalidNetworkId, NetReplicaDebugLog.KindInfo,
                    $"desync check #{checkId}: {entries.Count} replicas from {NetReplicaDebugLog.FormatPlayer(sender)}");
            return true;
        }

        [CanBeNull]
        private static long[] GetDesyncEntryFrom([CanBeNull] DataDictionary entries, long networkId)
        {
            if (entries == null || !entries.TryGetValue(networkId, out var token)) return null;
            return (long[])token.Reference;
        }

        private static void AddKeys(DataDictionary entries, DataList ids, DataDictionary seen)
        {
            var keys = entries.GetKeys();
            for (var i = 0; i < keys.Count; i++)
            {
                if (seen.ContainsKey(keys[i])) continue;
                seen[keys[i]] = true;
                ids.Add(keys[i]);
            }
        }

        private static string FormatDesyncEntry([CanBeNull] long[] entry)
        {
            if (entry == null) return "<color=#f88>none</color>";
            return $"owner {entry[DesyncReport.EntryOwnerId]} v{entry[DesyncReport.EntryOwnershipVersion]}, " +
                   $"state v{entry[DesyncReport.EntryStateVersionSum]}, sum {entry[DesyncReport.EntryChecksum]}";
        }

        #endregion

        #region Ownership

        [PublicAPI]
        public static int GetLocalPlayerId()
        {
            var local = Networking.LocalPlayer;
            return Utilities.IsValid(local) ? local.playerId : 0;
        }

        /// <summary>
        /// Owner of replicas nobody has taken: the present player with the lowest player id.
        /// Every client agrees on it without sending anything.
        /// </summary>
        [PublicAPI]
        public int GetDefaultOwnerId()
        {
            return GetLowestPlayerId(0);
        }

        /// <summary>Lowest id among present players, skipping <paramref name="excludeId"/> and players that left.</summary>
        private int GetLowestPlayerId(int excludeId)
        {
            EnsureInit();
            var players = new VRCPlayerApi[VRCPlayerApi.GetPlayerCount()];
            VRCPlayerApi.GetPlayers(players);

            var lowest = 0;
            foreach (var player in players)
            {
                if (!Utilities.IsValid(player)) continue;
                var id = player.playerId;
                if (id == excludeId || _leftPlayers.ContainsKey(id)) continue;
                if (lowest == 0 || id < lowest) lowest = id;
            }

            return lowest;
        }

        /// <summary>
        /// Sends an ownership change of the replica with <paramref name="networkId"/> to the other clients.
        /// Use <see cref="ReplicatedObject.SetOwner"/>, which applies it locally first.
        /// </summary>
        [PublicAPI]
        public void SendOwnership(long networkId, int ownerId, int version)
        {
            if (networkId == InvalidNetworkId) return;
            if (_debugLog != null)
                _debugLog.Log(networkId, NetReplicaDebugLog.KindOwnership,
                    $"sent: owner {NetReplicaDebugLog.FormatPlayerId(ownerId)} v{version}");
            // In the batch, so it reaches others before any event the new owner sends after it
            var payload = ReplicatedEventCodec.Encode(new object[] { ownerId, version }, GetOwnershipTags(), 0);
            QueueManagerRecord(networkId, RecordOwnership, payload);
        }

        private void ApplyOwnership(long networkId, int ownerId, int version, int writer)
        {
            EnsureInit();
            var replica = GetReplica(networkId);
            if (replica != null)
            {
                replica._ApplyOwnership(ownerId, version, writer);
                return;
            }

            // The replica hasn't started on this client yet; keep the newest and apply it when it registers
            if (_pendingOwnership.TryGetValue(networkId, out var pending))
            {
                var entry = pending.DataList;
                if (!VersionedState.IsNewer(version, writer, entry[1].Int, entry[2].Int)) return;
            }

            var list = new DataList();
            list.Add(ownerId);
            list.Add(version);
            list.Add(writer);
            _pendingOwnership[networkId] = list;
            if (_debugLog != null)
                _debugLog.Log(networkId, NetReplicaDebugLog.KindOwnership,
                    $"held until the replica registers: owner {NetReplicaDebugLog.FormatPlayerId(ownerId)} v{version} by {writer}");
        }

        public void _RequestSnapshot()
        {
            SendCustomNetworkEvent(NetworkEventTarget.Others, nameof(_ReceiveSnapshotRequest));
        }

        /// <summary>
        /// A late joiner asks for the spawned objects and the current owners. The present player with the lowest
        /// id, other than the joiner, answers. Not meant to be called directly.
        /// </summary>
        [NetworkCallable(10)]
        public void _ReceiveSnapshotRequest()
        {
            if (!NetworkCalling.InNetworkCall) return;
            var requester = NetworkCalling.CallingPlayer;
            if (!Utilities.IsValid(requester)) return;
            if (GetLowestPlayerId(requester.playerId) != GetLocalPlayerId()) return;

            if (_debugLog != null)
                _debugLog.Log(InvalidNetworkId, NetReplicaDebugLog.KindInfo,
                    $"sending snapshot to {NetReplicaDebugLog.FormatPlayer(requester)}");

            // Anything already queued goes out first, so the snapshot is never older than a record behind it.
            // Despawn ranges first, so a spawn still on its way can't bring back what is gone. Then spawns, so most
            // ownership entries find their replica. The rest wait in _pendingOwnership.
            FlushBatch();
            SendDespawnSnapshot();
            SendSpawnSnapshot();
            SendOwnershipSnapshot();
        }

        private void SendOwnershipSnapshot()
        {
            EnsureInit();
            var replicas = _replicas.GetValues();

            // Only replicas that were ever transferred; the rest are on the default owner everywhere
            var entries = new ReplicatedObject[replicas.Count];
            var count = 0;
            for (var i = 0; i < replicas.Count; i++)
            {
                var replica = (ReplicatedObject)replicas[i].Reference;
                if (replica == null || replica.IsPerPlayer || replica.OwnershipVersion == 0) continue;
                entries[count++] = replica;
            }

            for (var start = 0; start < count; start += SnapshotEntriesPerEvent)
            {
                var n = Mathf.Min(SnapshotEntriesPerEvent, count - start);
                var data = new byte[n * SnapshotEntrySize];
                for (var i = 0; i < n; i++)
                {
                    var replica = entries[start + i];
                    var o = i * SnapshotEntrySize;
                    WriteLong(data, o, replica.NetworkId);
                    WriteInt(data, o + 8, replica.ExplicitOwnerId);
                    WriteInt(data, o + 12, replica.OwnershipVersion);
                    WriteInt(data, o + 16, replica.OwnershipWriter);
                }

                SendCustomNetworkEvent(NetworkEventTarget.Others, nameof(_ReceiveOwnershipSnapshot), data);
            }
        }

        /// <summary>Current owners sent to a late joiner. Not meant to be called directly.</summary>
        [NetworkCallable(10)]
        public void _ReceiveOwnershipSnapshot(byte[] data)
        {
            if (!NetworkCalling.InNetworkCall || data == null) return;
            var sender = NetworkCalling.CallingPlayer;
            if (!Utilities.IsValid(sender)) return;

            if (IsSimulatingNetwork) QueueSimulated(SimulatedOwnershipSnapshot, sender, data, 0);
            else HandleOwnershipSnapshot(sender, data);
        }

        private void HandleOwnershipSnapshot(VRCPlayerApi sender, byte[] data)
        {
            if (data.Length % SnapshotEntrySize != 0)
            {
                Debug.LogError($"{LogPrefix}Rejected ownership snapshot: bad length {data.Length}");
                return;
            }

            if (_debugLog != null)
                _debugLog.Log(InvalidNetworkId, NetReplicaDebugLog.KindInfo,
                    $"ownership snapshot from {NetReplicaDebugLog.FormatPlayer(sender)}: {data.Length / SnapshotEntrySize} entries");

            for (var o = 0; o < data.Length; o += SnapshotEntrySize)
                ApplyOwnership(ReadLong(data, o), ReadInt(data, o + 8), ReadInt(data, o + 12), ReadInt(data, o + 16));
        }

        private void SendDespawnSnapshot()
        {
            EnsureInit();
            var players = _despawnRanges.GetKeys();
            var data = new byte[DespawnSnapshotMaxSize];
            var length = 0;
            for (var i = 0; i < players.Count; i++)
            {
                var playerId = players[i].Int;
                var ranges = GetDespawnRanges(playerId);
                var count = DespawnRanges.GetCount(ranges);
                for (var r = 0; r < count; r++)
                {
                    var start = DespawnRanges.GetStart(ranges, r);
                    var end = DespawnRanges.GetEnd(ranges, r);
                    if (length + DespawnRanges.GetEntrySize(playerId, start, end) > data.Length)
                    {
                        SendDespawnSnapshotPart(data, length);
                        length = 0;
                    }

                    length = DespawnRanges.WriteEntry(data, length, playerId, start, end);
                }
            }

            if (length != 0) SendDespawnSnapshotPart(data, length);
        }

        private void SendDespawnSnapshotPart(byte[] data, int length)
        {
            var part = new byte[length];
            System.Array.Copy(data, 0, part, 0, length);
            SendCustomNetworkEvent(NetworkEventTarget.Others, nameof(_ReceiveDespawnSnapshot), part);
        }

        /// <summary>
        /// Despawned runtime ids sent to a late joiner, as <see cref="DespawnRanges"/> entries. Not meant to be called
        /// directly.
        /// </summary>
        [NetworkCallable(10)]
        public void _ReceiveDespawnSnapshot(byte[] data)
        {
            if (!NetworkCalling.InNetworkCall || data == null) return;
            var sender = NetworkCalling.CallingPlayer;
            if (!Utilities.IsValid(sender)) return;

            if (IsSimulatingNetwork) QueueSimulated(SimulatedDespawnSnapshot, sender, data, 0);
            else HandleDespawnSnapshot(sender, data);
        }

        private void HandleDespawnSnapshot(VRCPlayerApi sender, byte[] data)
        {
            EnsureInit();

            var entry = new long[DespawnRanges.EntrySize];
            var entries = 0;
            var offset = 0;
            while (offset < data.Length)
            {
                offset = DespawnRanges.ReadEntry(data, offset, data.Length, entry);
                if (offset < 0)
                {
                    Debug.LogError($"{LogPrefix}Rejected the rest of a despawn snapshot: malformed entry");
                    break;
                }

                var playerId = (int)entry[DespawnRanges.EntryPlayerId];
                if (playerId > MaxRuntimeIdPlayerId) continue;
                AddDespawnedRange(playerId, entry[DespawnRanges.EntryStart], entry[DespawnRanges.EntryEnd]);
                entries++;
            }

            if (_debugLog != null)
                _debugLog.Log(InvalidNetworkId, NetReplicaDebugLog.KindInfo,
                    $"despawn snapshot from {NetReplicaDebugLog.FormatPlayer(sender)}: {entries} ranges");

            // A spawn that reached us before the snapshot may already be gone everywhere else
            DestroyDespawnedReplicas();
        }

        private static void WriteInt(byte[] data, int offset, int value)
        {
            data[offset] = (byte)(value & 0xFF);
            data[offset + 1] = (byte)((value >> 8) & 0xFF);
            data[offset + 2] = (byte)((value >> 16) & 0xFF);
            data[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        private static int ReadInt(byte[] data, int offset)
        {
            return data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24);
        }

        private static void WriteLong(byte[] data, int offset, long value)
        {
            for (var i = 0; i < 8; i++) data[offset + i] = (byte)((value >> (8 * i)) & 0xFF);
        }

        private static long ReadLong(byte[] data, int offset)
        {
            long value = 0;
            for (var i = 0; i < 8; i++) value |= (long)data[offset + i] << (8 * i);
            return value;
        }

        #endregion

        #region Spawning

        [PublicAPI] [CanBeNull]
        public GameObject GetSpawnable(int spawnableIndex)
        {
            if (spawnables == null || spawnableIndex < 0 || spawnableIndex >= spawnables.Length) return null;
            return spawnables[spawnableIndex];
        }

        /// <summary>Index of <paramref name="original"/> in the spawnable list, or -1.</summary>
        [PublicAPI]
        public int GetSpawnableIndex(GameObject original)
        {
            if (original == null || spawnables == null) return -1;
            for (var i = 0; i < spawnables.Length; i++)
                if (spawnables[i] == original) return i;
            return -1;
        }

        /// <summary>Whether <paramref name="networkId"/> was allocated at runtime (see <see cref="AllocateNetworkId"/>).</summary>
        [PublicAPI]
        public static bool IsRuntimeNetworkId(long networkId)
        {
            return networkId < 0;
        }

        /// <summary>Player who allocated the runtime <paramref name="networkId"/>, or 0 for other ids.</summary>
        [PublicAPI]
        public static int GetPlayerIdFromRuntimeId(long networkId)
        {
            if (!IsRuntimeNetworkId(networkId) || networkId == long.MinValue) return 0;
            return (int)(((-networkId) >> RuntimeIdPlayerShift) & MaxRuntimeIdPlayerId);
        }

        /// <summary>Per-player counter of the runtime <paramref name="networkId"/>, or 0 for other ids.</summary>
        [PublicAPI]
        public static long GetCounterFromRuntimeId(long networkId)
        {
            if (!IsRuntimeNetworkId(networkId) || networkId == long.MinValue) return 0;
            return (-networkId) & MaxRuntimeIdCounter;
        }

        /// <summary>
        /// Allocates a network id no other client will allocate, from the local player's own range.
        /// <see cref="Spawn"/> uses it; call it directly to set up an object yourself, then share the id.
        /// </summary>
        /// <returns>The new id, or <see cref="InvalidNetworkId"/> if the local range is used up.</returns>
        [PublicAPI]
        public long AllocateNetworkId()
        {
            var playerId = GetLocalPlayerId();
            if (playerId <= 0 || playerId > MaxRuntimeIdPlayerId)
            {
                Debug.LogError($"{LogPrefix}Cannot allocate a network id: player id {playerId} is out of range");
                return InvalidNetworkId;
            }

            EnsureInit();
            while (_nextRuntimeIdCounter <= MaxRuntimeIdCounter)
            {
                var id = -(((long)playerId << RuntimeIdPlayerShift) | _nextRuntimeIdCounter++);
                if (!HasReplica(id) && !IsDespawnedId(id)) return id;
            }

            Debug.LogError($"{LogPrefix}Cannot allocate a network id: all {MaxRuntimeIdCounter} runtime ids of this player are used");
            return InvalidNetworkId;
        }

        /// <summary>
        /// Instantiates a copy of <paramref name="original"/> on every client, including late joiners, under a new
        /// network id. The local player owns it. <paramref name="original"/> is a prefab or a scene object from the
        /// spawnable list.
        /// </summary>
        /// <returns>The local copy, or null if it couldn't be spawned.</returns>
        [PublicAPI] [CanBeNull]
        public ReplicatedObject Spawn(GameObject original, Vector3 position, Quaternion rotation)
        {
            var index = GetSpawnableIndex(original);
            if (index < 0)
            {
                Debug.LogError($"{LogPrefix}Cannot spawn {(original != null ? original.name : "null")}: not in the spawnable list");
                return null;
            }

            return SpawnByIndexTagged(index, position, rotation, 0);
        }

        /// <summary>
        /// Like <see cref="Spawn"/>, and marks the copy with <paramref name="spawnTag"/> on every client, so
        /// <see cref="DespawnByTag"/> can remove the copies made with that tag. 0 means no tag.
        /// </summary>
        [PublicAPI] [CanBeNull]
        public ReplicatedObject SpawnTagged(GameObject original, Vector3 position, Quaternion rotation, int spawnTag)
        {
            var index = GetSpawnableIndex(original);
            if (index < 0)
            {
                Debug.LogError($"{LogPrefix}Cannot spawn {(original != null ? original.name : "null")}: not in the spawnable list");
                return null;
            }

            return SpawnByIndexTagged(index, position, rotation, spawnTag);
        }

        /// <summary>Like <see cref="Spawn"/>, with the original's index in the spawnable list.</summary>
        [PublicAPI] [CanBeNull]
        public ReplicatedObject SpawnByIndex(int spawnableIndex, Vector3 position, Quaternion rotation)
        {
            return SpawnByIndexTagged(spawnableIndex, position, rotation, 0);
        }

        /// <summary>Like <see cref="SpawnTagged"/>, with the original's index in the spawnable list.</summary>
        [PublicAPI] [CanBeNull]
        public ReplicatedObject SpawnByIndexTagged(int spawnableIndex, Vector3 position, Quaternion rotation, int spawnTag)
        {
            if (GetSpawnable(spawnableIndex) == null)
            {
                Debug.LogError($"{LogPrefix}Cannot spawn #{spawnableIndex}: no such spawnable");
                return null;
            }

            var id = AllocateNetworkId();
            if (id == InvalidNetworkId) return null;

            var replica = InstantiateReplica(spawnableIndex, id, spawnTag, position, rotation);
            if (replica == null) return null;

            var payload = ReplicatedEventCodec.Encode(new object[] { spawnableIndex, spawnTag, position, rotation },
                GetSpawnTags(), 0);
            QueueManagerRecord(id, RecordSpawn, payload);
            return replica;
        }

        /// <summary>
        /// Destroys a spawned object on every client. Only its owner can despawn it; scene objects can't be.
        /// </summary>
        [PublicAPI]
        public bool Despawn(ReplicatedObject replica)
        {
            if (replica == null) return false;
            if (!replica.IsSpawned)
            {
                Debug.LogError($"{LogPrefix}Cannot despawn {replica.name}: not spawned at runtime");
                return false;
            }

            if (!replica.IsOwner)
            {
                Debug.LogError($"{LogPrefix}Cannot despawn {replica.name}: only its owner can");
                return false;
            }

            var id = replica.NetworkId;
            DestroyReplica(id);
            QueueManagerRecord(id, RecordDespawn, new byte[0]);
            return true;
        }

        /// <summary>
        /// Destroys every spawned object on every client, whoever owns it. Scene objects stay. Any player can call it.
        /// </summary>
        /// <returns>How many objects were destroyed on this client.</returns>
        [PublicAPI]
        public int DespawnAll()
        {
            return DespawnFiltered(DespawnFilterAll, null);
        }

        /// <summary>
        /// Like <see cref="DespawnAll"/>, for the copies of the spawnables at <paramref name="spawnableIndices"/> only.
        /// </summary>
        [PublicAPI]
        public int DespawnBySpawnable(int[] spawnableIndices)
        {
            return DespawnFiltered(DespawnFilterSpawnable, spawnableIndices);
        }

        /// <summary>
        /// Like <see cref="DespawnAll"/>, for the copies spawned with one of <paramref name="spawnTags"/> only.
        /// </summary>
        [PublicAPI]
        public int DespawnByTag(int[] spawnTags)
        {
            return DespawnFiltered(DespawnFilterTag, spawnTags);
        }

        /// <summary>
        /// Destroys, on every client and whoever owns them, the spawned objects matching the filter
        /// (<see cref="DespawnFilterAll"/>, <see cref="DespawnFilterSpawnable"/> or <see cref="DespawnFilterTag"/>
        /// with <paramref name="values"/>). Scene objects stay. Any player can call it.
        /// </summary>
        /// <remarks>
        /// Covers the copies this client knows about: for each spawning player, everything matching up to the newest
        /// copy seen here, including copies still on their way to other clients (e.g. in a late joiner's snapshot).
        /// A copy spawned elsewhere that hasn't reached this client survives.
        /// </remarks>
        /// <returns>How many objects were destroyed on this client.</returns>
        private int DespawnFiltered(int filterKind, [CanBeNull] int[] values)
        {
            if (filterKind != DespawnFilterAll && (values == null || values.Length == 0)) return 0;

            var data = GetDespawnMarks(filterKind, values);
            if (data.Length == 0) return 0;

            var destroyed = ApplyDespawnMarks(data);
            QueueManagerRecord(InvalidNetworkId, RecordDespawnMarks, data);
            return destroyed;
        }

        /// <summary>Handles a spawn record from <paramref name="sender"/>'s batch.</summary>
        private void ReceiveSpawn(VRCPlayerApi sender, int spawnableIndex, long networkId, int spawnTag,
            Vector3 position, Quaternion rotation)
        {
            // A new spawn must use an id from the sender's own range
            if (GetPlayerIdFromRuntimeId(networkId) != sender.playerId)
            {
                Debug.LogWarning($"{LogPrefix}Ignored spawn of {networkId} from {sender.displayName}: not their id");
                if (_debugLog != null)
                    _debugLog.Log(networkId, NetReplicaDebugLog.KindDrop,
                        $"spawn from {NetReplicaDebugLog.FormatPlayer(sender)} ignored: not their id");
                return;
            }

            InstantiateReplica(spawnableIndex, networkId, spawnTag, position, rotation);
        }

        /// <summary>Handles a despawn record from <paramref name="sender"/>'s batch.</summary>
        private void ReceiveDespawn(VRCPlayerApi sender, long networkId)
        {
            if (!IsRuntimeNetworkId(networkId)) return;

            var replica = GetReplica(networkId);
            // Our view of the owner may lag behind a transfer, so the original spawner is accepted too
            if (replica != null && !replica.IsOwnedBy(sender) && GetPlayerIdFromRuntimeId(networkId) != sender.playerId)
            {
                Debug.LogWarning($"{LogPrefix}Ignored despawn of {replica.name} from {sender.displayName}: not the owner");
                if (_debugLog != null)
                    _debugLog.Log(networkId, NetReplicaDebugLog.KindDrop,
                        $"despawn from {NetReplicaDebugLog.FormatPlayer(sender)} ignored: not the owner");
                return;
            }

            DestroyReplica(networkId);
        }

        /// <summary>Spawned objects that still exist, sent to a late joiner. Not meant to be called directly.</summary>
        [NetworkCallable(10)]
        public void _ReceiveSpawnSnapshot(byte[] data, int count)
        {
            if (!NetworkCalling.InNetworkCall || data == null || count <= 0 || count > SpawnSnapshotEntriesPerEvent) return;
            var sender = NetworkCalling.CallingPlayer;
            if (!Utilities.IsValid(sender)) return;

            if (IsSimulatingNetwork) QueueSimulated(SimulatedSpawnSnapshot, sender, data, count);
            else HandleSpawnSnapshot(sender, data, count);
        }

        private void HandleSpawnSnapshot(VRCPlayerApi sender, byte[] data, int count)
        {

            var args = ReplicatedEventCodec.Decode(data, GetSpawnSnapshotTags(count), 0, count * SpawnSnapshotValuesPerEntry);
            if (args == null)
            {
                Debug.LogError($"{LogPrefix}Rejected spawn snapshot: malformed data");
                return;
            }

            if (_debugLog != null)
                _debugLog.Log(InvalidNetworkId, NetReplicaDebugLog.KindInfo,
                    $"spawn snapshot from {NetReplicaDebugLog.FormatPlayer(sender)}: {count} entries");

            for (var i = 0; i < count; i++)
            {
                var a = i * SpawnSnapshotValuesPerEntry;
                var replica = InstantiateReplica((int)args[a], (long)args[a + 1], (int)args[a + 2], (Vector3)args[a + 3],
                    (Quaternion)args[a + 4]);
                // Its owner's state events were sent before we joined
                RequestVersionedStates(replica);
            }
        }

        private void SendSpawnSnapshot()
        {
            EnsureInit();
            var replicas = _replicas.GetValues();

            var spawned = new ReplicatedObject[replicas.Count];
            var count = 0;
            for (var i = 0; i < replicas.Count; i++)
            {
                var replica = (ReplicatedObject)replicas[i].Reference;
                if (replica != null && replica.IsSpawned) spawned[count++] = replica;
            }

            for (var start = 0; start < count; start += SpawnSnapshotEntriesPerEvent)
            {
                var n = Mathf.Min(SpawnSnapshotEntriesPerEvent, count - start);
                var args = new object[n * SpawnSnapshotValuesPerEntry];
                for (var i = 0; i < n; i++)
                {
                    var replica = spawned[start + i];
                    var t = replica.transform;
                    var a = i * SpawnSnapshotValuesPerEntry;
                    args[a] = replica.SpawnableIndex;
                    args[a + 1] = replica.NetworkId;
                    args[a + 2] = replica.SpawnTag;
                    args[a + 3] = t.position;
                    args[a + 4] = t.rotation;
                }

                var data = ReplicatedEventCodec.Encode(args, GetSpawnSnapshotTags(n), 0);
                if (data == null)
                {
                    Debug.LogError($"{LogPrefix}Failed to encode spawn snapshot");
                    return;
                }

                SendCustomNetworkEvent(NetworkEventTarget.Others, nameof(_ReceiveSpawnSnapshot), data, n);
            }
        }

        private static int[] GetSpawnSnapshotTags(int count)
        {
            var tags = new int[count * SpawnSnapshotValuesPerEntry];
            for (var i = 0; i < count; i++)
            {
                var a = i * SpawnSnapshotValuesPerEntry;
                tags[a] = ReplicatedEventCodec.ArgInt;
                tags[a + 1] = ReplicatedEventCodec.ArgLong;
                tags[a + 2] = ReplicatedEventCodec.ArgInt;
                tags[a + 3] = ReplicatedEventCodec.ArgVector3;
                tags[a + 4] = ReplicatedEventCodec.ArgQuaternion;
            }

            return tags;
        }

        /// <summary>
        /// Instantiates a copy of spawnable <paramref name="spawnableIndex"/> as the replica <paramref name="networkId"/>,
        /// owned by the player who allocated the id. Does nothing if that replica exists or was despawned.
        /// </summary>
        [CanBeNull]
        private ReplicatedObject InstantiateReplica(int spawnableIndex, long networkId, int spawnTag, Vector3 position,
            Quaternion rotation)
        {
            EnsureInit();
            if (!IsRuntimeNetworkId(networkId) || HasReplica(networkId)) return null;
            if (IsDespawned(networkId, spawnableIndex, spawnTag))
            {
                if (_debugLog != null)
                    _debugLog.Log(networkId, NetReplicaDebugLog.KindSpawn, $"skipped spawn of #{spawnableIndex}: already despawned");
                return null;
            }

            var original = GetSpawnable(spawnableIndex);
            if (original == null)
            {
                Debug.LogError($"{LogPrefix}Cannot spawn {networkId}: no spawnable #{spawnableIndex}");
                return null;
            }

            var go = Instantiate(original);
            go.transform.SetPositionAndRotation(position, rotation);

            var replica = go.GetComponent<ReplicatedObject>();
            if (replica == null)
            {
                Debug.LogError($"{LogPrefix}Cannot spawn {original.name}: its root has no ReplicatedObject");
                Destroy(go);
                return null;
            }

            replica._InitializeSpawned(this, networkId, spawnableIndex, spawnTag, GetPlayerIdFromRuntimeId(networkId));
            if (_debugLog != null)
                _debugLog.Log(networkId, NetReplicaDebugLog.KindSpawn,
                    $"spawned {original.name} (#{spawnableIndex}, tag {spawnTag}) by {NetReplicaDebugLog.FormatPlayerId(GetPlayerIdFromRuntimeId(networkId))} at {position}");
            return replica;
        }

        private void DestroyReplica(long networkId)
        {
            EnsureInit();
            if (IsRuntimeNetworkId(networkId))
            {
                var counter = GetCounterFromRuntimeId(networkId);
                AddDespawnedRange(GetPlayerIdFromRuntimeId(networkId), counter, counter + 1);
            }

            _pendingOwnership.Remove(networkId);

            var replica = GetReplica(networkId);
            if (_debugLog != null)
                _debugLog.Log(networkId, NetReplicaDebugLog.KindDespawn, replica != null ? $"despawned {replica.name}" : "marked despawned");
            if (replica == null) return;

            // Children that are replicas of their own (a gun's attachments) get a chance to leave first
            replica._NotifyDespawning();
            Unregister(replica, networkId);
            Destroy(replica.gameObject);
        }

        /// <summary>
        /// Despawn marks for the spawned objects here that match the filter: for each spawning player (and filter
        /// value), the highest runtime id counter seen. Spawn ids only count up, so a mark covers every earlier copy.
        /// </summary>
        private byte[] GetDespawnMarks(int filterKind, [CanBeNull] int[] values)
        {
            EnsureInit();

            // mark key -> [filter value, player id, counter]
            var marks = new DataDictionary();
            var replicas = _replicas.GetValues();
            for (var i = 0; i < replicas.Count; i++)
            {
                var replica = (ReplicatedObject)replicas[i].Reference;
                if (replica == null || !replica.IsSpawned) continue;

                var value = GetFilterValue(filterKind, replica.SpawnableIndex, replica.SpawnTag);
                if (filterKind != DespawnFilterAll && !ContainsValue(values, value)) continue;
                if (filterKind == DespawnFilterTag && value == 0) continue;

                var id = replica.NetworkId;
                var playerId = GetPlayerIdFromRuntimeId(id);
                var counter = GetCounterFromRuntimeId(id);
                var key = GetDespawnMarkKey(filterKind, value, playerId);
                if (marks.TryGetValue(key, out var token) && token.DataList[2].Long >= counter) continue;

                var mark = new DataList();
                mark.Add(value);
                mark.Add(playerId);
                mark.Add(counter);
                marks[key] = mark;
            }

            var entries = marks.GetValues();
            var data = new byte[entries.Count * DespawnMarkSize];
            for (var i = 0; i < entries.Count; i++)
            {
                var mark = entries[i].DataList;
                var o = i * DespawnMarkSize;
                WriteInt(data, o, filterKind);
                WriteInt(data, o + 4, mark[0].Int);
                WriteInt(data, o + 8, mark[1].Int);
                WriteLong(data, o + 12, mark[2].Long);
            }

            return data;
        }

        /// <summary>Raises the despawn marks from <paramref name="data"/> and destroys the spawned objects they cover.</summary>
        /// <returns>How many objects were destroyed.</returns>
        private int ApplyDespawnMarks(byte[] data)
        {
            EnsureInit();
            for (var o = 0; o < data.Length; o += DespawnMarkSize)
            {
                var filterKind = ReadInt(data, o);
                var value = ReadInt(data, o + 4);
                var playerId = ReadInt(data, o + 8);
                var counter = ReadLong(data, o + 12);
                if (filterKind < DespawnFilterAll || filterKind > DespawnFilterTag) continue;
                if (playerId <= 0 || playerId > MaxRuntimeIdPlayerId || counter <= 0 || counter > MaxRuntimeIdCounter) continue;

                var key = GetDespawnMarkKey(filterKind, value, playerId);
                if (_despawnMarks.TryGetValue(key, out var token) && token.Long >= counter) continue;
                _despawnMarks[key] = counter;
            }

            return DestroyDespawnedReplicas();
        }

        /// <summary>Destroys the spawned objects here that a despawn or a despawn mark covers.</summary>
        /// <returns>How many objects were destroyed.</returns>
        private int DestroyDespawnedReplicas()
        {
            EnsureInit();

            // Collect first: destroying unregisters, which changes the dictionary
            var replicas = _replicas.GetValues();
            var ids = new long[replicas.Count];
            var count = 0;
            for (var i = 0; i < replicas.Count; i++)
            {
                var replica = (ReplicatedObject)replicas[i].Reference;
                if (replica == null || !replica.IsSpawned) continue;
                var id = replica.NetworkId;
                if (IsDespawned(id, replica.SpawnableIndex, replica.SpawnTag)) ids[count++] = id;
            }

            for (var i = 0; i < count; i++) DestroyReplica(ids[i]);
#if NETREPLICA_VERBOSE
            if (count != 0) Debug.Log($"{LogPrefix}Despawned {count} object(s)");
#endif
            return count;
        }

        /// <summary>Whether the copy with <paramref name="networkId"/> was despawned, on its own or by a despawn mark.</summary>
        private bool IsDespawned(long networkId, int spawnableIndex, int spawnTag)
        {
            EnsureInit();
            if (IsDespawnedId(networkId)) return true;
            if (!IsRuntimeNetworkId(networkId) || _despawnMarks.Count == 0) return false;

            var playerId = GetPlayerIdFromRuntimeId(networkId);
            var counter = GetCounterFromRuntimeId(networkId);
            if (IsCoveredByMark(GetDespawnMarkKey(DespawnFilterAll, 0, playerId), counter)) return true;
            if (IsCoveredByMark(GetDespawnMarkKey(DespawnFilterSpawnable, spawnableIndex, playerId), counter)) return true;
            return spawnTag != 0 && IsCoveredByMark(GetDespawnMarkKey(DespawnFilterTag, spawnTag, playerId), counter);
        }

        private bool IsCoveredByMark(string key, long counter)
        {
            return _despawnMarks.TryGetValue(key, out var token) && counter <= token.Long;
        }

        /// <summary>Whether the runtime id <paramref name="networkId"/> was despawned on its own (not by a mark).</summary>
        private bool IsDespawnedId(long networkId)
        {
            if (!IsRuntimeNetworkId(networkId)) return false;
            return DespawnRanges.Contains(GetDespawnRanges(GetPlayerIdFromRuntimeId(networkId)),
                GetCounterFromRuntimeId(networkId));
        }

        [CanBeNull]
        private long[] GetDespawnRanges(int playerId)
        {
            EnsureInit();
            return _despawnRanges.TryGetValue(playerId, out var token) ? (long[])token.Reference : null;
        }

        private void AddDespawnedRange(int playerId, long start, long end)
        {
            if (playerId <= 0) return;
            var ranges = DespawnRanges.AddRange(GetDespawnRanges(playerId), start, end);
            _despawnRanges[playerId] = new DataToken(ranges);
        }

        /// <summary>
        /// Number of despawned-id ranges kept for <paramref name="playerId"/>. For debugging: the despawn history of
        /// a player usually folds into a few.
        /// </summary>
        [PublicAPI]
        public int GetDespawnRangeCount(int playerId)
        {
            return DespawnRanges.GetCount(GetDespawnRanges(playerId));
        }

        private static int GetFilterValue(int filterKind, int spawnableIndex, int spawnTag)
        {
            if (filterKind == DespawnFilterSpawnable) return spawnableIndex;
            if (filterKind == DespawnFilterTag) return spawnTag;
            return 0;
        }

        private static bool ContainsValue(int[] values, int value)
        {
            foreach (var v in values)
                if (v == value) return true;
            return false;
        }

        private static string GetDespawnMarkKey(int filterKind, int value, int playerId)
        {
            return $"{filterKind}/{value}/{playerId}";
        }

        #endregion
    }
}
