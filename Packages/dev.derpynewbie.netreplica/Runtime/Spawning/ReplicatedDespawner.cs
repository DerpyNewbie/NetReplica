using JetBrains.Annotations;
using UdonSharp;
using UnityEngine;
using UnityEngine.Serialization;

namespace DerpyNewbie.NetReplica.Spawning
{
    /// <summary>
    /// Destroys spawned ReplicatedObjects on every client, whoever owns them: copies of its prefabs, copies made by its
    /// spawners, or every spawned object if both lists are empty. Scene objects are never removed.
    /// </summary>
    /// <remarks>
    /// Interact with it, or call <see cref="Despawn"/> from a UI event or SendCustomEvent. Call it on one client only;
    /// any player can. It removes the copies the calling client knows about, including ones still on their way to a
    /// late joiner; a copy spawned elsewhere that hasn't reached the caller yet survives.
    /// </remarks>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class ReplicatedDespawner : UdonSharpBehaviour
    {
        private const string LogPrefix = "[<color=cyan>ReplicatedDespawner</color>] ";

        [Tooltip("Filled by the editor. Found by name at runtime if empty.")]
        [SerializeField] [CanBeNull] private NetReplicaManager manager;
        [Tooltip("Remove copies of these prefabs (or scene objects), whoever spawned them.")]
        [SerializeField] private GameObject[] prefabs = new GameObject[0];
        [Tooltip("Remove copies these spawners made. If both lists are empty, every spawned object is removed.")]
        [SerializeField] [FormerlySerializedAs("instantiators")]
        private ReplicatedSpawner[] spawners = new ReplicatedSpawner[0];

        [PublicAPI] [CanBeNull]
        public NetReplicaManager Manager
        {
            get
            {
                EnsureManager();
                return manager;
            }
        }

        /// <summary>Whether this removes every spawned object, because no prefab or spawner is set.</summary>
        [PublicAPI]
        public bool DespawnsAll
        {
            get
            {
                if (prefabs != null)
                    foreach (var prefab in prefabs)
                        if (prefab != null) return false;
                if (spawners != null)
                    foreach (var spawner in spawners)
                        if (spawner != null) return false;
                return true;
            }
        }

        public override void Interact()
        {
            Despawn();
        }

        /// <summary>
        /// Removes the matching spawned objects on every client. Takes no arguments, so UI events and
        /// SendCustomEvent can call it.
        /// </summary>
        [PublicAPI]
        public void Despawn()
        {
            DespawnAndCount();
        }

        /// <summary>Like <see cref="Despawn"/>.</summary>
        /// <returns>How many objects were destroyed on this client.</returns>
        [PublicAPI]
        public int DespawnAndCount()
        {
            EnsureManager();
            if (manager == null)
            {
                Debug.LogError($"{LogPrefix}{name} has no NetReplicaManager assigned and none was found in the scene", this);
                return 0;
            }

            if (DespawnsAll) return manager.DespawnAll();

            var destroyed = 0;

            var indices = GetSpawnableIndices();
            if (indices.Length != 0) destroyed += manager.DespawnBySpawnable(indices);

            var tags = GetSpawnTags();
            if (tags.Length != 0) destroyed += manager.DespawnByTag(tags);

            return destroyed;
        }

        private int[] GetSpawnableIndices()
        {
            var result = new int[prefabs == null ? 0 : prefabs.Length];
            var count = 0;
            for (var i = 0; i < result.Length; i++)
            {
                if (prefabs[i] == null) continue;
                var index = manager.GetSpawnableIndex(prefabs[i]);
                if (index < 0)
                {
                    Debug.LogWarning($"{LogPrefix}{name}: {prefabs[i].name} is not in the spawnable list", this);
                    continue;
                }

                result[count++] = index;
            }

            return Trim(result, count);
        }

        private int[] GetSpawnTags()
        {
            var result = new int[spawners == null ? 0 : spawners.Length];
            var count = 0;
            for (var i = 0; i < result.Length; i++)
            {
                var spawner = spawners[i];
                if (spawner == null) continue;
                if (spawner.SpawnTag == 0)
                {
                    Debug.LogWarning($"{LogPrefix}{name}: {spawner.name} has no spawn tag; save the scene to assign one", this);
                    continue;
                }

                result[count++] = spawner.SpawnTag;
            }

            return Trim(result, count);
        }

        private void EnsureManager()
        {
            if (manager != null) return;
            manager = NetReplicaManager.FindInScene();
        }

        private static int[] Trim(int[] values, int count)
        {
            if (count == values.Length) return values;
            var result = new int[count];
            for (var i = 0; i < count; i++) result[i] = values[i];
            return result;
        }
    }
}
