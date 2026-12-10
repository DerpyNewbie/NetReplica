using DerpyNewbie.NetReplica.Spawning;
using UdonSharp;
using UnityEngine;

namespace DerpyNewbie.NetReplica.Samples
{
    /// <summary>
    /// Spawns through a <see cref="ReplicatedSpawner"/> at a random spot around its spawn point, so copies don't
    /// stack. The spawner picks the prefab from its weighted table; position and prefab travel with the spawn, so
    /// every client puts the copy in the same place.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class SampleScatterSpawn : UdonSharpBehaviour
    {
        [SerializeField] private ReplicatedSpawner spawner;
        [SerializeField] private float radius = 1.2f;

        public override void Interact()
        {
            if (spawner == null) return;
            var point = spawner.SpawnPoint;
            var offset = Random.insideUnitCircle * radius;
            spawner.SpawnAt(point.position + new Vector3(offset.x, 0, offset.y), point.rotation);
        }
    }
}
