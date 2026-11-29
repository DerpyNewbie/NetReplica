using JetBrains.Annotations;
using UdonSharp;
using UnityEngine;
using VRC.SDK3.Data;
using VRC.SDKBase;

namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// Records what <see cref="NetReplicaManager"/> and its <see cref="ReplicatedObject"/>s do on this client:
    /// replicated events sent and received (with decoded arguments), dropped events, ownership changes, spawns,
    /// despawns and registrations. Kept per network id, plus one log of everything.
    /// </summary>
    /// <remarks>
    /// Attaches itself to the manager on Start; while no log is attached, the manager records nothing and pays only
    /// a null check. Entries are local to this client and never sent. The NetReplicaDebugMenu prefab shows them.
    /// </remarks>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class NetReplicaDebugLog : UdonSharpBehaviour
    {
        private const string LogPrefix = "[<color=cyan>NetReplicaDebugLog</color>] ";

        public const string KindSend = "SEND";
        public const string KindReceive = "RECV";
        public const string KindDrop = "DROP";
        public const string KindOwnership = "OWNER";
        public const string KindSpawn = "SPAWN";
        public const string KindDespawn = "DESPAWN";
        public const string KindRegister = "REG";
        public const string KindInfo = "INFO";

        [Tooltip("Filled by the editor on scene save and play when the manager is in the same scene. " +
                 "Otherwise an object named NetReplicaManager is looked up at runtime.")]
        [SerializeField] [CanBeNull] private NetReplicaManager manager;
        [Tooltip("Entries kept for each network id. Older ones are dropped.")]
        [SerializeField] private int maxEntriesPerObject = 100;
        [Tooltip("Entries kept in the log of everything. Older ones are dropped.")]
        [SerializeField] private int maxAllEntries = 300;
        [Tooltip("Also write every entry to the Unity log.")]
        [SerializeField] private bool logToConsole;

        /// <summary>networkId (Long) -> DataList of entry strings, oldest first</summary>
        private DataDictionary _entries;
        /// <summary>Every entry, oldest first, prefixed with its network id</summary>
        private DataList _allEntries;
        /// <summary>networkId (Long) -> events sent (int)</summary>
        private DataDictionary _sentCounts;
        /// <summary>networkId (Long) -> events received (int)</summary>
        private DataDictionary _receivedCounts;
        private int _revision;
        private bool _initialized;

        [PublicAPI] [CanBeNull] public NetReplicaManager Manager => manager;

        /// <summary>Goes up on every new entry and on <see cref="Clear"/>, so viewers can skip redrawing.</summary>
        [PublicAPI] public int Revision => _revision;

        /// <summary>While set, nothing new is recorded.</summary>
        [PublicAPI] public bool IsPaused { get; set; }

        private void Start()
        {
            EnsureInit();
            if (manager == null)
            {
                manager = NetReplicaManager.FindInScene();
            }

            if (manager == null)
            {
                Debug.LogError($"{LogPrefix}No NetReplicaManager assigned and no object named NetReplicaManager was found");
                return;
            }

            manager._SetDebugLog(this);

            // Replicas that registered before this log started
            var replicas = manager.GetReplicas();
            foreach (var replica in replicas)
            {
                if (replica != null) Log(replica.NetworkId, KindRegister, $"{replica.name} (registered before the log started)");
            }
        }

        private void EnsureInit()
        {
            if (_initialized) return;
            _initialized = true;
            _entries = new DataDictionary();
            _allEntries = new DataList();
            _sentCounts = new DataDictionary();
            _receivedCounts = new DataDictionary();
        }

        #region Recording

        /// <summary>
        /// Adds an entry for <paramref name="networkId"/>, or a general one for
        /// <see cref="NetReplicaManager.InvalidNetworkId"/>. <paramref name="kind"/> is one of the Kind constants.
        /// </summary>
        [PublicAPI]
        public void Log(long networkId, string kind, string message)
        {
            if (IsPaused) return;
            EnsureInit();

            var line = $"<color=#999>{FormatTime(Time.time)}</color> {ColorKind(kind)} {message}";

            if (networkId != NetReplicaManager.InvalidNetworkId)
            {
                DataList list;
                if (_entries.TryGetValue(networkId, out var token)) list = token.DataList;
                else
                {
                    list = new DataList();
                    _entries[networkId] = list;
                }

                list.Add(line);
                while (list.Count > maxEntriesPerObject) list.RemoveAt(0);
            }

            var idText = networkId == NetReplicaManager.InvalidNetworkId ? "-" : networkId.ToString();
            _allEntries.Add($"<color=#8cf>[{idText}]</color> {line}");
            while (_allEntries.Count > maxAllEntries) _allEntries.RemoveAt(0);

            _revision++;
            if (logToConsole) Debug.Log($"{LogPrefix}[{idText}] {kind} {message}");
        }

        /// <summary>Called by <see cref="NetReplicaManager"/> for each replicated event it sends.</summary>
        public void _LogEventSent(int target, long networkId, int behaviourId, int eventIndex, byte[] payload)
        {
            if (IsPaused) return;
            Increment(_sentCounts, networkId);
            Log(networkId, KindSend, $"to {GetTargetName(target)}: {FormatEvent(networkId, behaviourId, eventIndex, payload)}");
        }

        /// <summary>
        /// Called by <see cref="NetReplicaManager"/> for each replicated event that arrives, before it is dispatched.
        /// <paramref name="dropReason"/> is null if it is delivered.
        /// </summary>
        public void _LogEventReceived(VRCPlayerApi sender, long networkId, int behaviourId, int eventIndex, byte[] payload,
            [CanBeNull] string dropReason)
        {
            if (IsPaused) return;
            var text = $"from {FormatPlayer(sender)}: {FormatEvent(networkId, behaviourId, eventIndex, payload)}";
            if (dropReason != null)
            {
                Log(networkId, KindDrop, $"{text} <color=#f88>({dropReason})</color>");
                return;
            }

            Increment(_receivedCounts, networkId);
            Log(networkId, KindReceive, text);
        }

        /// <summary>Forgets every entry and count.</summary>
        [PublicAPI]
        public void Clear()
        {
            EnsureInit();
            _entries.Clear();
            _allEntries.Clear();
            _sentCounts.Clear();
            _receivedCounts.Clear();
            _revision++;
        }

        #endregion

        #region Reading

        /// <summary>Network ids that have entries, including ids with no replica on this client.</summary>
        [PublicAPI]
        public DataList GetLoggedIds()
        {
            EnsureInit();
            return _entries.GetKeys();
        }

        [PublicAPI]
        public int GetEntryCount(long networkId)
        {
            EnsureInit();
            return _entries.TryGetValue(networkId, out var token) ? token.DataList.Count : 0;
        }

        [PublicAPI]
        public int GetSentCount(long networkId)
        {
            EnsureInit();
            return _sentCounts.TryGetValue(networkId, out var token) ? token.Int : 0;
        }

        [PublicAPI]
        public int GetReceivedCount(long networkId)
        {
            EnsureInit();
            return _receivedCounts.TryGetValue(networkId, out var token) ? token.Int : 0;
        }

        /// <summary>Up to <paramref name="maxLines"/> newest entries for <paramref name="networkId"/>, newest first.</summary>
        [PublicAPI]
        public string GetLogText(long networkId, int maxLines)
        {
            EnsureInit();
            if (!_entries.TryGetValue(networkId, out var token)) return "<color=#999>(no entries)</color>";
            return JoinNewestFirst(token.DataList, maxLines);
        }

        /// <summary>Up to <paramref name="maxLines"/> newest entries of everything, newest first.</summary>
        [PublicAPI]
        public string GetAllLogText(int maxLines)
        {
            EnsureInit();
            if (_allEntries.Count == 0) return "<color=#999>(no entries)</color>";
            return JoinNewestFirst(_allEntries, maxLines);
        }

        private static string JoinNewestFirst(DataList list, int maxLines)
        {
            var count = Mathf.Min(list.Count, Mathf.Max(maxLines, 1));
            var lines = new string[count];
            for (var i = 0; i < count; i++) lines[i] = list[list.Count - 1 - i].String;
            return string.Join("\n", lines);
        }

        #endregion

        #region Formatting

        /// <summary>"Type#behaviourId.Event(args)" for an event, decoded with the receiving behaviour's event table.</summary>
        [PublicAPI]
        public string FormatEvent(long networkId, int behaviourId, int eventIndex, [CanBeNull] byte[] payload)
        {
            var size = payload == null ? 0 : payload.Length;
            var replica = manager != null ? manager.GetReplica(networkId) : null;
            var behaviour = replica != null ? replica.GetBehaviour(behaviourId) : null;
            if (behaviour == null) return $"#{behaviourId}.event{eventIndex} ({size} bytes)";

            var eventName = behaviour.GetReplicatedEventName(eventIndex);
            if (eventName == null) eventName = $"event{eventIndex}";

            var args = behaviour.DecodeReplicatedEventArgs(eventIndex, payload);
            string argText;
            if (args == null)
            {
                argText = $"<color=#f88>malformed, {size} bytes</color>";
            }
            else
            {
                var parts = new string[args.Length];
                for (var i = 0; i < args.Length; i++) parts[i] = FormatValue(args[i]);
                argText = string.Join(", ", parts);
            }

            return $"<b>{GetShortTypeName(behaviour)}</b>#{behaviourId}.<b>{eventName}</b>({argText})";
        }

        [PublicAPI]
        public static string FormatPlayer([CanBeNull] VRCPlayerApi player)
        {
            if (!Utilities.IsValid(player)) return "<color=#f88>invalid player</color>";
            return player.isLocal ? $"self ({player.playerId})" : $"{player.displayName} ({player.playerId})";
        }

        [PublicAPI]
        public static string FormatPlayerId(int playerId)
        {
            if (playerId == 0) return "none (0)";
            var player = VRCPlayerApi.GetPlayerById(playerId);
            return Utilities.IsValid(player) ? FormatPlayer(player) : $"left ({playerId})";
        }

        [PublicAPI]
        public static string GetShortTypeName(UdonSharpBehaviour behaviour)
        {
            var typeName = behaviour.GetUdonTypeName();
            var dot = typeName.LastIndexOf('.');
            return dot < 0 ? typeName : typeName.Substring(dot + 1);
        }

        private static string FormatValue([CanBeNull] object value)
        {
            if (value == null) return "null";
            if (value.GetType() == typeof(string)) return $"\"{value}\"";
            return value.ToString();
        }

        private static string GetTargetName(int target)
        {
            switch (target)
            {
                case (int)ReplicaEventTarget.All: return "All";
                case (int)ReplicaEventTarget.Others: return "Others";
                case (int)ReplicaEventTarget.Self: return "Self";
                case (int)ReplicaEventTarget.Owner: return "Owner";
                default: return $"target {target}";
            }
        }

        private static string ColorKind(string kind)
        {
            string color;
            switch (kind)
            {
                case KindSend: color = "#6cf"; break;
                case KindReceive: color = "#6f6"; break;
                case KindDrop: color = "#f66"; break;
                case KindOwnership: color = "#fc6"; break;
                case KindSpawn:
                case KindDespawn: color = "#c9f"; break;
                case KindRegister: color = "#ccc"; break;
                default: color = "#fff"; break;
            }

            return $"<color={color}>{kind}</color>";
        }

        private static string FormatTime(float time)
        {
            var minutes = Mathf.FloorToInt(time / 60f);
            var seconds = time - minutes * 60f;
            return $"{minutes:00}:{seconds:00.00}";
        }

        private static void Increment(DataDictionary counts, long networkId)
        {
            var count = counts.TryGetValue(networkId, out var token) ? token.Int : 0;
            counts[networkId] = count + 1;
        }

        #endregion
    }
}
