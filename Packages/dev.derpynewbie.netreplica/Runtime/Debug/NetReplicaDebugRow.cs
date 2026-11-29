using JetBrains.Annotations;
using TMPro;
using UdonSharp;
using UnityEngine;

namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// One row in <see cref="NetReplicaDebugMenu"/>'s list. The row's button calls <see cref="_OnClick"/> through
    /// UdonBehaviour.SendCustomEvent.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class NetReplicaDebugRow : UdonSharpBehaviour
    {
        [SerializeField] private NetReplicaDebugMenu menu;
        [SerializeField] private TMP_Text label;

        private long _networkId;

        [PublicAPI] public long NetworkId => _networkId;

        public void _Setup(long networkId, string text)
        {
            _networkId = networkId;
            if (label != null) label.text = text;
        }

        public void _OnClick()
        {
            if (menu != null) menu._Select(_networkId);
        }
    }
}
