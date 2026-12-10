using JetBrains.Annotations;
using TMPro;
using UnityEngine;
using VRC.SDKBase;

namespace DerpyNewbie.NetReplica.Samples
{
    /// <summary>
    /// Lives on the spawnable prefabs. Tinted by its owner: whoever spawned it, or last picked it up. Use it while
    /// holding it to despawn it.
    /// </summary>
    /// <remarks>
    /// The prefab needs a <see cref="ReplicatedObject"/> on its root, which puts it in the manager's spawnable list.
    /// It is also a VRCPickup with a <see cref="ReplicatedVRCPickup"/>, which takes the ReplicatedObject over on
    /// pickup and shows everyone who holds it and where it lands. The tint comes from the owner's player id, so every
    /// client, late joiners included, shows the same one without sending anything. Only the owner may call
    /// <see cref="NetReplicaManager.Despawn"/>, and the holder is always the owner.
    /// </remarks>
    public class SampleSpawnedObject : ReplicatedBehaviour
    {
        [SerializeField] private Renderer bodyRenderer;
        [SerializeField] [CanBeNull] private TMP_Text label;

        private void Start()
        {
            _Refresh();
        }

        public override void OnPickupUseDown()
        {
            var replica = ReplicatedObject;
            if (replica == null) return;
            if (!replica.IsOwner)
            {
                Debug.Log($"[NetReplica Sample] Only {GetOwnerName(replica)} can despawn {name}");
                return;
            }

            replica.Manager.Despawn(replica);
        }

        public override void OnReplicaOwnerChanged(VRCPlayerApi newOwner)
        {
            _Refresh();
        }

        public override void OnReplicaDespawning()
        {
            Debug.Log($"[NetReplica Sample] {name} is being despawned");
        }

        public void _Refresh()
        {
            var replica = ReplicatedObject;
            if (replica == null) return;

            var hue = (replica.OwnerId * 0.618034f) % 1f;
            if (bodyRenderer != null) bodyRenderer.material.color = Color.HSVToRGB(hue, 0.6f, 1f);
            if (label != null)
                label.text = replica.IsOwner ? "Yours\n<size=70%>hold and use to despawn</size>" : GetOwnerName(replica);
        }

        private static string GetOwnerName(ReplicatedObject replica)
        {
            var owner = replica.Owner;
            return Utilities.IsValid(owner) ? owner.displayName : "nobody";
        }
    }
}
