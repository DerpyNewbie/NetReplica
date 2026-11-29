using JetBrains.Annotations;
using UdonSharp;
using UnityEngine;

namespace DerpyNewbie.NetReplica.Spawning
{
    /// <summary>
    /// Spawns one of its assigned prefabs through <see cref="NetReplicaManager.Spawn"/>, so the copy appears on every
    /// client, late joiners included, and the local player owns it. With several prefabs, a weighted probability
    /// table picks which one.
    /// </summary>
    /// <remarks>
    /// Each prefab needs a ReplicatedObject on its root, which puts it in the manager's spawnable list; scene
    /// ReplicatedObjects work too. Only the client that calls <see cref="Spawn"/> rolls the table, and the result
    /// travels as the spawnable index, so every client gets the same object. Call it on one client only: calling it
    /// through a network event to everyone spawns one copy per client.
    /// </remarks>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class ReplicatedSpawner : UdonSharpBehaviour
    {
        private const string LogPrefix = "[<color=cyan>ReplicatedSpawner</color>] ";

        [Tooltip("Filled by the editor. Found by name at runtime if empty.")]
        [SerializeField] [CanBeNull] private NetReplicaManager manager;
        [Tooltip("Prefabs (or scene objects) with a ReplicatedObject on their root.")]
        [SerializeField] private GameObject[] prefabs = new GameObject[0];
        [Tooltip("Relative chance of each prefab, by index. Missing entries count as 1, negative ones as 0.")]
        [SerializeField] private float[] weights = new float[0];
        [Tooltip("Where copies appear. Defaults to this transform.")]
        [SerializeField] [CanBeNull] private Transform spawnPoint;
        [Tooltip("Assigned by the editor, unique in the scene. Marks the copies this spawner makes, so a " +
                 "ReplicatedDespawner can remove them.")]
        [SerializeField] private int spawnTag;

        [CanBeNull] private ReplicatedObject _lastSpawned;

        [PublicAPI] [CanBeNull]
        public NetReplicaManager Manager
        {
            get
            {
                EnsureManager();
                return manager;
            }
        }

        [PublicAPI] public int PrefabCount => prefabs == null ? 0 : prefabs.Length;

        /// <summary>The copy made by the last successful spawn on this client, or null (also once it is destroyed).</summary>
        [PublicAPI] [CanBeNull] public ReplicatedObject LastSpawned => _lastSpawned;

        [PublicAPI] public Transform SpawnPoint => spawnPoint != null ? spawnPoint : transform;

        /// <summary>Tag on every copy this spawner makes (see <see cref="ReplicatedObject.SpawnTag"/>); 0 if unassigned.</summary>
        [PublicAPI] public int SpawnTag => spawnTag;

        public override void Interact()
        {
            Spawn();
        }

        /// <summary>
        /// Spawns a prefab picked from the probability table at the spawn point. Takes no arguments, so UI events
        /// and SendCustomEvent can call it.
        /// </summary>
        [PublicAPI]
        public void Spawn()
        {
            var point = SpawnPoint;
            SpawnAt(point.position, point.rotation);
        }

        /// <summary>Spawns a prefab picked from the probability table.</summary>
        /// <returns>The local copy, or null if nothing could be spawned.</returns>
        [PublicAPI] [CanBeNull]
        public ReplicatedObject SpawnAt(Vector3 position, Quaternion rotation)
        {
            var index = PickPrefabIndex();
            if (index < 0)
            {
                Debug.LogWarning($"{LogPrefix}{name} has no prefab with a positive weight to spawn", this);
                return null;
            }

            return SpawnPrefab(index, position, rotation);
        }

        /// <summary>Spawns prefab <paramref name="index"/>, ignoring the probability table.</summary>
        /// <returns>The local copy, or null if it couldn't be spawned.</returns>
        [PublicAPI] [CanBeNull]
        public ReplicatedObject SpawnPrefab(int index, Vector3 position, Quaternion rotation)
        {
            var prefab = GetPrefab(index);
            if (prefab == null)
            {
                Debug.LogError($"{LogPrefix}{name} has no prefab #{index}", this);
                return null;
            }

            EnsureManager();
            if (manager == null)
            {
                Debug.LogError($"{LogPrefix}{name} has no NetReplicaManager assigned and none was found in the scene", this);
                return null;
            }

            var replica = manager.SpawnTagged(prefab, position, rotation, spawnTag);
            if (replica != null) _lastSpawned = replica;
            return replica;
        }

        /// <summary>
        /// Destroys every copy this spawner made, on every client and whoever spawned it. Takes no arguments,
        /// so UI events and SendCustomEvent can call it.
        /// </summary>
        [PublicAPI]
        public void DespawnSpawned()
        {
            if (spawnTag == 0)
            {
                Debug.LogError($"{LogPrefix}{name} has no spawn tag; save the scene to assign one", this);
                return;
            }

            EnsureManager();
            if (manager == null)
            {
                Debug.LogError($"{LogPrefix}{name} has no NetReplicaManager assigned and none was found in the scene", this);
                return;
            }

            manager.DespawnByTag(new[] { spawnTag });
        }

        /// <summary>
        /// Rolls the probability table on this client.
        /// </summary>
        /// <returns>The picked prefab index, or -1 if no prefab has a positive weight.</returns>
        [PublicAPI]
        public int PickPrefabIndex()
        {
            var total = GetTotalWeight();
            if (total <= 0) return -1;

            var roll = Random.value * total;
            var last = -1;
            for (var i = 0; i < PrefabCount; i++)
            {
                var weight = GetWeight(i);
                if (weight <= 0) continue;
                if (roll < weight) return i;
                roll -= weight;
                last = i;
            }

            // Random.value can be exactly 1, and float rounding can leave a sliver past the end
            return last;
        }

        [PublicAPI] [CanBeNull]
        public GameObject GetPrefab(int index)
        {
            if (prefabs == null || index < 0 || index >= prefabs.Length) return null;
            return prefabs[index];
        }

        /// <summary>Effective weight of prefab <paramref name="index"/>: 0 for empty slots and negative weights, 1 if unset.</summary>
        [PublicAPI]
        public float GetWeight(int index)
        {
            if (GetPrefab(index) == null) return 0;
            if (weights == null || index >= weights.Length) return 1;
            return Mathf.Max(0, weights[index]);
        }

        [PublicAPI]
        public float GetTotalWeight()
        {
            var total = 0f;
            for (var i = 0; i < PrefabCount; i++) total += GetWeight(i);
            return total;
        }

        /// <summary>Chance of prefab <paramref name="index"/> being picked, from 0 to 1.</summary>
        [PublicAPI]
        public float GetProbability(int index)
        {
            var total = GetTotalWeight();
            return total <= 0 ? 0 : GetWeight(index) / total;
        }

        private void EnsureManager()
        {
            if (manager != null) return;
            manager = NetReplicaManager.FindInScene();
        }
    }
}
