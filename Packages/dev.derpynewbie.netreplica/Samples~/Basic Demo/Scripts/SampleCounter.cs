using TMPro;
using UnityEngine;

namespace DerpyNewbie.NetReplica.Samples
{
    /// <summary>
    /// Versioned state: a counter every client agrees on, late joiners included.
    /// </summary>
    /// <remarks>
    /// Each change takes the object over, stamps a new version and sends the whole value. Receivers apply it only if
    /// it is newer than what they have, so two players pressing at once still end on the same number. A late joiner
    /// gets the current value from the owner through <see cref="SendFullState"/>, and the desync checker in the debug
    /// menu compares <see cref="GetStateChecksum"/>.
    /// </remarks>
    public class SampleCounter : ReplicatedBehaviour
    {
        [SerializeField] private TMP_Text countText;

        private int _count;

        public override bool UsesVersionedState => true;

        private void Start()
        {
            Apply();
        }

        public override void Interact()
        {
            Increment();
        }

        public void Increment()
        {
            SetCount(_count + 1);
        }

        public void ResetCount()
        {
            SetCount(0);
        }

        private void SetCount(int count)
        {
            BeginLocalChange();
            _count = count;
            Apply();
            SendFullState();
        }

        public override void SendFullState()
        {
            SendReplicatedEvent(ReplicaEventTarget.Others, nameof(ReceiveCount), StateVersion, StateWriter, _count);
        }

        [ReplicatedEvent]
        public void ReceiveCount(int version, int writer, int count)
        {
            if (!TryAcceptSentState(version, writer)) return;
            _count = count;
            Apply();
        }

        public override long GetStateChecksum()
        {
            return ReplicaChecksum.Mix(GetVersionChecksum(), _count);
        }

        private void Apply()
        {
            if (countText != null) countText.text = _count.ToString();
        }
    }
}
