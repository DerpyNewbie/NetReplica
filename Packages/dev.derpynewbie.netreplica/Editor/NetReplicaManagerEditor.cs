using System.Linq;
using UdonSharpEditor;
using UnityEditor;
using UnityEngine;

namespace DerpyNewbie.NetReplica.Editor
{
    /// <summary>
    /// Adds the scene network id table to the <see cref="NetReplicaManager"/> inspector, read-only. The table is a
    /// DataDictionary saved through Odin, which Unity's inspector can't draw.
    /// </summary>
    [CustomEditor(typeof(NetReplicaManager))]
    public class NetReplicaManagerEditor : UnityEditor.Editor
    {
        private const float IdWidth = 64;

        private static bool _showSceneIds = true;

        public override void OnInspectorGUI()
        {
            if (UdonSharpGUI.DrawDefaultUdonSharpBehaviourHeader(target)) return;

            DrawDefaultInspector();

            var entries = NetReplicaIdAssigner.ReadSceneNetworkIds((NetReplicaManager)target)
                .OrderBy(e => e.Value)
                .ToList();

            EditorGUILayout.Space();
            _showSceneIds = EditorGUILayout.Foldout(_showSceneIds,
                new GUIContent($"Scene Network Ids ({entries.Count})",
                    "Network id of every ReplicatedObject in this scene. Filled by the editor on scene save and play, " +
                    "or from Tools > NetReplica > Assign Network Ids."), true);
            if (!_showSceneIds) return;

            using (new EditorGUI.IndentLevelScope())
            using (new EditorGUI.DisabledScope(true))
            {
                foreach (var entry in entries)
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        EditorGUILayout.LabelField(entry.Value.ToString(), GUILayout.Width(IdWidth));
                        EditorGUILayout.ObjectField(entry.Key, typeof(ReplicatedObject), true);
                    }
                }
            }
        }
    }
}
