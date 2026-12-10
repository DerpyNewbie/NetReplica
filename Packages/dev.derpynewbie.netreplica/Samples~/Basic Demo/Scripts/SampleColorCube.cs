using JetBrains.Annotations;
using TMPro;
using UnityEngine;
using VRC.SDKBase;

namespace DerpyNewbie.NetReplica.Samples
{
    /// <summary>
    /// Replicated events: use the cube to give it a random color on every client.
    /// </summary>
    /// <remarks>
    /// The color is picked on the client that used the cube and sent as a typed argument, so everyone sees the same
    /// one. This is a plain event with no versioned state: players who join later see the default color until
    /// someone uses it again. Compare with <see cref="SampleCounter"/>, which keeps its state for late joiners.
    /// </remarks>
    public class SampleColorCube : ReplicatedBehaviour
    {
        [SerializeField] private Renderer cubeRenderer;
        [SerializeField] [CanBeNull] private TMP_Text label;

        public override void Interact()
        {
            var color = Color.HSVToRGB(Random.value, 0.7f, 1f);
            SendReplicatedEvent(ReplicaEventTarget.All, nameof(SetColor), color);
        }

        [ReplicatedEvent]
        public void SetColor(Color color)
        {
            if (cubeRenderer != null) cubeRenderer.material.color = color;
            if (label == null) return;

            var sender = ReplicatedEventSender;
            label.text = $"Painted by {(Utilities.IsValid(sender) ? sender.displayName : "?")}";
        }
    }
}
