using JetBrains.Annotations;
using TMPro;
using UdonSharp;
using UnityEngine;
using VRC.SDK3.Data;
using VRC.SDKBase;

namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// In-world panel that lists every <see cref="ReplicatedObject"/> on this client and shows the selected one's
    /// state and its <see cref="NetReplicaDebugLog"/> entries: events sent and received, drops, ownership, spawns.
    /// </summary>
    /// <remarks>
    /// The list also shows network ids that only appear in the log, e.g. events that arrived for a replica this
    /// client doesn't have. "All" shows the log of everything. Local only; nothing is sent over the network.
    /// </remarks>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class NetReplicaDebugMenu : UdonSharpBehaviour
    {
        [SerializeField] private NetReplicaDebugLog log;
        [Tooltip("Inactive row copied for each list entry. Needs a NetReplicaDebugRow.")]
        [SerializeField] private GameObject rowTemplate;
        [Tooltip("Parent of the rows, e.g. a scroll view's content with a vertical layout group.")]
        [SerializeField] private Transform rowContainer;
        [SerializeField] [CanBeNull] private TMP_Text headerText;
        [SerializeField] private TMP_Text detailText;
        [SerializeField] private TMP_Text logText;
        [SerializeField] [CanBeNull] private TMP_Text pauseButtonText;
        [Tooltip("Label of the Lag button, which cycles the network simulation presets.")]
        [SerializeField] [CanBeNull] private TMP_Text lagButtonText;
        [Tooltip("Seconds between refreshes of the list and the details. The log redraws only when it has new entries.")]
        [SerializeField] private float refreshInterval = 0.5f;
        [Tooltip("Newest log entries shown.")]
        [SerializeField] private int maxLogLines = 80;

        private NetReplicaDebugRow[] _rows = new NetReplicaDebugRow[0];
        /// <summary>Selected network id, or InvalidNetworkId for the log of everything.</summary>
        private long _selectedId = NetReplicaManager.InvalidNetworkId;
        private int _shownRevision = -1;
        private long _shownLogId = -1;
        private float _nextRefreshTime;
        private int _lagPreset;

        // Network simulation presets for the Lag button: latency, jitter (ms), shuffled records
        private int[] _lagLatencies = { 0, 100, 250, 500 };
        private int[] _lagJitters = { 0, 0, 200, 450 };
        private bool[] _lagShuffles = { false, false, false, true };

        /// <summary>Selected network id, or 0 while showing the log of everything.</summary>
        [PublicAPI] public long SelectedId => _selectedId;

        private void Start()
        {
            if (rowTemplate != null) rowTemplate.SetActive(false);
            UpdatePauseLabel();
            UpdateLagLabel();
        }

        private void Update()
        {
            if (Time.time < _nextRefreshTime) return;
            _nextRefreshTime = Time.time + refreshInterval;
            Refresh();
        }

        #region UI events

        /// <summary>Called by <see cref="NetReplicaDebugRow"/>: shows <paramref name="networkId"/>, or the log of everything for 0.</summary>
        public void _Select(long networkId)
        {
            _selectedId = networkId;
            Refresh();
        }

        public void _ShowAll()
        {
            _Select(NetReplicaManager.InvalidNetworkId);
        }

        public void _Clear()
        {
            if (log != null) log.Clear();
            Refresh();
        }

        /// <summary>Asks every client for its view of every replica and marks the ones that differ.</summary>
        public void _CheckDesync()
        {
            var manager = log != null ? log.Manager : null;
            if (manager == null) return;
            manager.RequestDesyncCheck();
            Refresh();
        }

        /// <summary>Cycles the network simulation: off, 100 ms, 250±200 ms, 500±450 ms with shuffled records.</summary>
        public void _CycleLag()
        {
            var manager = log != null ? log.Manager : null;
            if (manager == null) return;
            _lagPreset = (_lagPreset + 1) % _lagLatencies.Length;
            manager.SetNetworkSimulation(_lagLatencies[_lagPreset], _lagJitters[_lagPreset], _lagShuffles[_lagPreset]);
            UpdateLagLabel();
            Refresh();
        }

        private void UpdateLagLabel()
        {
            if (lagButtonText == null) return;
            if (_lagPreset == 0)
            {
                lagButtonText.text = "Lag: off";
                return;
            }

            var text = $"Lag: {_lagLatencies[_lagPreset]}";
            if (_lagJitters[_lagPreset] > 0) text += $"±{_lagJitters[_lagPreset]}";
            if (_lagShuffles[_lagPreset]) text += " S";
            lagButtonText.text = text;
        }

        public void _TogglePause()
        {
            if (log == null) return;
            log.IsPaused = !log.IsPaused;
            UpdatePauseLabel();
            Refresh();
        }

        #endregion

        [PublicAPI]
        public void Refresh()
        {
            var manager = log != null ? log.Manager : null;
            if (log == null || manager == null)
            {
                if (detailText != null) detailText.text = "<color=red>No NetReplicaDebugLog, or it found no NetReplicaManager</color>";
                return;
            }

            var ids = CollectIds(manager);
            RefreshRows(manager, ids);
            RefreshHeader(manager, ids.Count);
            RefreshDetail(manager);
            RefreshLog();
        }

        /// <summary>Registered ids plus ids that only appear in the log, sorted.</summary>
        private DataList CollectIds(NetReplicaManager manager)
        {
            var seen = new DataDictionary();
            var ids = new DataList();

            var replicas = manager.GetReplicas();
            foreach (var replica in replicas)
            {
                if (replica == null) continue;
                var id = replica.NetworkId;
                if (seen.ContainsKey(id)) continue;
                seen[id] = true;
                ids.Add(id);
            }

            var logged = log.GetLoggedIds();
            for (var i = 0; i < logged.Count; i++)
            {
                var id = logged[i].Long;
                if (seen.ContainsKey(id)) continue;
                seen[id] = true;
                ids.Add(id);
            }

            // Ids only another client reported in the desync check
            var checkedIds = manager.GetDesyncIds();
            for (var i = 0; i < checkedIds.Count; i++)
            {
                var id = checkedIds[i].Long;
                if (seen.ContainsKey(id)) continue;
                seen[id] = true;
                ids.Add(id);
            }

            ids.Sort();
            return ids;
        }

        private void RefreshRows(NetReplicaManager manager, DataList ids)
        {
            EnsureRowCount(ids.Count);
            for (var i = 0; i < _rows.Length; i++)
            {
                var row = _rows[i];
                if (row == null) continue;
                if (i >= ids.Count)
                {
                    row.gameObject.SetActive(false);
                    continue;
                }

                var id = ids[i].Long;
                row.gameObject.SetActive(true);
                row._Setup(id, BuildRowText(manager, id));
            }
        }

        private void EnsureRowCount(int count)
        {
            if (_rows.Length >= count || rowTemplate == null || rowContainer == null) return;

            var rows = new NetReplicaDebugRow[count];
            for (var i = 0; i < _rows.Length; i++) rows[i] = _rows[i];
            for (var i = _rows.Length; i < count; i++)
            {
                var go = Instantiate(rowTemplate);
                go.transform.SetParent(rowContainer, false);
                go.SetActive(true);
                rows[i] = go.GetComponent<NetReplicaDebugRow>();
            }

            _rows = rows;
        }

        private string BuildRowText(NetReplicaManager manager, long id)
        {
            var replica = manager.GetReplica(id);
            string text;
            if (replica == null)
            {
                text = $"<color=#f88><b>{id}</b> (no replica)</color>";
            }
            else
            {
                var ownerColor = replica.IsOwner ? "#6f6" : "#fc6";
                text = $"<b>{id}</b> {replica.name} <color={ownerColor}>[{replica.OwnerId}]</color>";
            }

            var sent = log.GetSentCount(id);
            var received = log.GetReceivedCount(id);
            if (sent != 0 || received != 0) text += $" <color=#999><size=80%>out {sent} in {received}</size></color>";

            var status = manager.GetDesyncStatus(id);
            if (status == DesyncReport.StatusDesync) text += " <color=#f44><b>DESYNC</b></color>";
            else if (status == DesyncReport.StatusMissing) text += " <color=#f88>missing</color>";
            else if (status == DesyncReport.StatusBehind) text += " <color=#fc6>behind</color>";

            if (id == _selectedId) text = $"<mark=#ffffff30>> {text}</mark>";
            return text;
        }

        private void RefreshHeader(NetReplicaManager manager, int idCount)
        {
            if (headerText == null) return;
            var text = $"<b>NetReplica</b>  {manager.ReplicaCount} replicas ({manager.SpawnedCount} spawned), {idCount} listed" +
                       $"  local player {NetReplicaManager.GetLocalPlayerId()}, default owner {manager.GetDefaultOwnerId()}";
            if (log.IsPaused) text += "  <color=#fc6>PAUSED</color>";
            if (manager.IsSimulatingNetwork) text += $"  <color=#fc6>{manager.GetNetworkSimulationLabel()}</color>";
            if (manager.DesyncCheckId != 0) text += $"\n<size=80%>{manager.GetDesyncSummary()}</size>";
            headerText.text = text;
        }

        private void RefreshDetail(NetReplicaManager manager)
        {
            if (detailText == null) return;
            if (_selectedId == NetReplicaManager.InvalidNetworkId)
            {
                var all = "<b>All</b>\nEvery entry, newest first. Select a row to see one object.";
                if (manager.DesyncCheckId != 0)
                    all += $"\n\nDesync {manager.GetDesyncSummary()}\n<size=80%>DESYNC: same versions, different " +
                           "owner or state. behind: a version differs, probably still in flight; check again. " +
                           "missing: a client doesn't have it.</size>";
                detailText.text = all;
                return;
            }

            detailText.text = BuildDetailText(manager, _selectedId);
        }

        private void RefreshLog()
        {
            if (logText == null) return;
            if (log.Revision == _shownRevision && _selectedId == _shownLogId) return;
            _shownRevision = log.Revision;
            _shownLogId = _selectedId;

            logText.text = _selectedId == NetReplicaManager.InvalidNetworkId
                ? log.GetAllLogText(maxLogLines)
                : log.GetLogText(_selectedId, maxLogLines);
        }

        private string BuildDetailText(NetReplicaManager manager, long networkId)
        {
            var replica = manager.GetReplica(networkId);
            var info = "";

            if (replica == null)
            {
                info += $"<b>{networkId}</b> <color=#f88>no replica on this client</color>\n";
                info += DescribeId(networkId) + "\n";
                info += $"events out {log.GetSentCount(networkId)}, in {log.GetReceivedCount(networkId)}";
                if (manager.DesyncCheckId != 0) info += "\n" + manager.GetDesyncDetail(networkId);
                return info;
            }

            info += $"<b>{replica.name}</b>\n";
            info += $"id {networkId} {DescribeId(networkId)}";
            if (replica.IsPerPlayer) info += $", base {replica.BaseNetworkId}";
            info += "\n";

            info += $"registered: {YesNo(replica.IsRegistered)}";
            if (manager.GetReplica(networkId) != replica) info += " <color=red>(id maps to another object)</color>";
            info += replica.IsSpawned ? $", spawned from #{replica.SpawnableIndex} tag {replica.SpawnTag}\n" : ", scene object\n";

            var ownerColor = replica.IsOwner ? "#6f6" : "#fc6";
            info += $"owner: <color={ownerColor}>{NetReplicaDebugLog.FormatPlayerId(replica.OwnerId)}</color>";
            if (replica.IsPerPlayer) info += " per-player";
            else if (replica.ExplicitOwnerId == 0) info += " default";
            else info += $" v{replica.OwnershipVersion} by {replica.OwnershipWriter}";
            info += "\n";

            var position = replica.transform.position;
            info += $"position: {position}, active: {YesNo(replica.gameObject.activeInHierarchy)}\n";
            info += $"events out {log.GetSentCount(networkId)}, in {log.GetReceivedCount(networkId)}\n";

            var behaviours = replica.GetBehaviours();
            info += $"behaviours: {behaviours.Length}";
            foreach (var behaviour in behaviours)
            {
                if (behaviour == null) continue;
                info += $"\n  #{behaviour.NetworkId} <b>{NetReplicaDebugLog.GetShortTypeName(behaviour)}</b>";
                if (behaviour.gameObject != replica.gameObject) info += $" on {behaviour.name}";

                var eventCount = behaviour.ReplicatedEventCount;
                if (eventCount == 0) continue;
                var names = new string[eventCount];
                for (var i = 0; i < eventCount; i++) names[i] = behaviour.GetReplicatedEventName(i);
                info += $" <color=#999><size=80%>{string.Join(", ", names)}</size></color>";
            }

            if (manager.DesyncCheckId != 0) info += "\n" + manager.GetDesyncDetail(networkId);
            return info;
        }

        private static string DescribeId(long networkId)
        {
            if (NetReplicaManager.IsRuntimeNetworkId(networkId))
                return $"(runtime #{NetReplicaManager.GetCounterFromRuntimeId(networkId)} by player {NetReplicaManager.GetPlayerIdFromRuntimeId(networkId)})";
            var playerId = ReplicatedObject.GetPlayerIdFromNetworkId(networkId);
            if (playerId != 0) return $"(per-player of {playerId})";
            return "(scene)";
        }

        private void UpdatePauseLabel()
        {
            if (pauseButtonText == null) return;
            pauseButtonText.text = log != null && log.IsPaused ? "Resume" : "Pause";
        }

        private static string YesNo(bool value)
        {
            return value ? "<color=#6f6>yes</color>" : "<color=#f66>no</color>";
        }
    }
}
