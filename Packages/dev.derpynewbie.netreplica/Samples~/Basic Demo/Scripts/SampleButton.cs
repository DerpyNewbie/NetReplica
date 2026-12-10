using UdonSharp;
using UnityEngine;

namespace DerpyNewbie.NetReplica.Samples
{
    /// <summary>Calls <see cref="eventName"/> on <see cref="target"/> on this client when used.</summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class SampleButton : UdonSharpBehaviour
    {
        [SerializeField] private UdonSharpBehaviour target;
        [SerializeField] private string eventName;

        public override void Interact()
        {
            if (target != null) target.SendCustomEvent(eventName);
        }
    }
}
