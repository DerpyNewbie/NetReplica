using JetBrains.Annotations;
using TMPro;
using UnityEngine;
using VRC.SDKBase;

namespace DerpyNewbie.NetReplica.Samples
{
    /// <summary>
    /// Ownership: use the pad to own it; use the bell to ping whoever owns it.
    /// </summary>
    /// <remarks>
    /// Ownership is NetReplica's own, not VRChat's: <see cref="ReplicatedObject.SetOwner"/> sends a versioned
    /// transfer that every client settles the same way, and <see cref="OnReplicaOwnerChanged"/> fires on all of
    /// them. The ping is sent with <see cref="ReplicaEventTarget.Owner"/>, so only the owner's client runs it.
    /// </remarks>
    public class SampleOwnershipPad : ReplicatedBehaviour
    {
        [SerializeField] private Renderer padRenderer;
        [SerializeField] private TMP_Text label;
        [SerializeField] private Color ownedByYouColor = new Color(0.3f, 0.85f, 0.4f);
        [SerializeField] private Color ownedByOtherColor = new Color(0.45f, 0.45f, 0.5f);
        [SerializeField] private Color pingColor = new Color(1f, 0.85f, 0.2f);

        [CanBeNull] private string _lastPingFrom;

        private void Start()
        {
            // Players aren't all known on the first frame
            SendCustomEventDelayedSeconds(nameof(_Refresh), 1f);
        }

        public override void Interact()
        {
            TakeOwnership();
        }

        public void TakeOwnership()
        {
            var replica = ReplicatedObject;
            if (replica == null || replica.IsOwner) return;
            replica.SetOwner(Networking.LocalPlayer);
            _Refresh();
        }

        public void PingOwner()
        {
            SendReplicatedEvent(ReplicaEventTarget.Owner, nameof(Ping));
        }

        [ReplicatedEvent]
        public void Ping()
        {
            var sender = ReplicatedEventSender;
            _lastPingFrom = Utilities.IsValid(sender) ? sender.displayName : "?";
            if (padRenderer != null) padRenderer.material.color = pingColor;
            SendCustomEventDelayedSeconds(nameof(_Refresh), 0.4f);
            RefreshView(false);
        }

        public override void OnReplicaOwnerChanged(VRCPlayerApi newOwner)
        {
            _lastPingFrom = null;
            _Refresh();
        }

        public override void OnPlayerJoined(VRCPlayerApi player)
        {
            _Refresh();
        }

        public override void OnPlayerLeft(VRCPlayerApi player)
        {
            _Refresh();
        }

        public void _Refresh()
        {
            RefreshView(true);
        }

        private void RefreshView(bool updateColor)
        {
            var replica = ReplicatedObject;
            if (replica == null) return;

            var owner = replica.Owner;
            var ownerName = Utilities.IsValid(owner) ? owner.displayName : "nobody";
            var isMine = replica.IsOwner;

            if (updateColor && padRenderer != null)
                padRenderer.material.color = isMine ? ownedByYouColor : ownedByOtherColor;

            if (label == null) return;
            var text = isMine ? "Owned by you" : $"Owned by {ownerName}";
            if (_lastPingFrom != null) text += $"\n<size=70%>Pinged by {_lastPingFrom}</size>";
            label.text = text;
        }
    }
}
