using DerpyNewbie.NetReplica.Spawning;
using System.Collections.Generic;
using System.Linq;
using UdonSharp;
using UdonSharpEditor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DerpyNewbie.NetReplica.Editor
{
    /// <summary>
    /// Makes sure there is exactly one <see cref="NetReplicaManager"/> object whenever a <see cref="ReplicatedObject"/>
    /// exists: when a ReplicatedObject is added in the Inspector, and on every id assignment (scene save, play).
    /// An existing manager in any loaded scene is reused; a new "NetReplicaManager" object is created only if none exists.
    /// </summary>
    [InitializeOnLoad]
    public static class NetReplicaManagerAutoCreator
    {
        private const string LogPrefix = "[NetReplica] ";

        private static readonly List<GameObject> Pending = new List<GameObject>();

        static NetReplicaManagerAutoCreator()
        {
            ObjectFactory.componentWasAdded += OnComponentAdded;
        }

        private static void OnComponentAdded(Component component)
        {
            if (!(component is ReplicatedObject) && !(component is ReplicatedSpawner) &&
                !(component is ReplicatedDespawner) && !(component is NetReplicaDebugLog)) return;

            // UdonSharp is still setting up the new component and may replace the proxy instance, so finish on a
            // later update and look the component up again. (delayCall doesn't run while the editor is unfocused.)
            if (Pending.Count == 0) EditorApplication.update += ProcessPending;
            Pending.Add(component.gameObject);
        }

        private static void ProcessPending()
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            EditorApplication.update -= ProcessPending;

            var objects = Pending.ToArray();
            Pending.Clear();
            foreach (var go in objects)
            {
                if (go == null) continue;
                var manager = EnsureManager(go.scene);
                if (manager == null || manager.gameObject.scene != go.scene) continue;

                foreach (var replica in go.GetComponents<ReplicatedObject>()) LinkManager(replica, manager);
                foreach (var spawner in go.GetComponents<ReplicatedSpawner>()) LinkManager(spawner, manager);
                foreach (var despawner in go.GetComponents<ReplicatedDespawner>()) LinkManager(despawner, manager);
                foreach (var debugLog in go.GetComponents<NetReplicaDebugLog>()) LinkManager(debugLog, manager);
            }
        }

        /// <summary>
        /// Sets the <c>manager</c> field of <paramref name="behaviour"/> if it is empty.
        /// </summary>
        /// <returns>Whether it changed.</returns>
        public static bool LinkManager(UdonSharpBehaviour behaviour, NetReplicaManager manager)
        {
            if (behaviour == null || manager == null) return false;
            var so = new SerializedObject(behaviour);
            var prop = so.FindProperty("manager");
            if (prop == null || prop.objectReferenceValue != null) return false;
            prop.objectReferenceValue = manager;
            so.ApplyModifiedProperties();
            // Before UdonSharp's setup there is no UdonBehaviour yet; the setup copies the proxy itself
            if (UdonSharpEditorUtility.GetBackingUdonBehaviour(behaviour) != null)
                UdonSharpEditorUtility.CopyProxyToUdon(behaviour);
            EditorUtility.SetDirty(behaviour);
            return true;
        }

        /// <summary>
        /// Returns the manager, creating it in <paramref name="scene"/> if no loaded scene has one.
        /// Returns null for prefab assets, prefab mode and play mode, where nothing is created.
        /// </summary>
        public static NetReplicaManager EnsureManager(Scene scene)
        {
            if (!scene.IsValid() || !scene.isLoaded) return null;
            if (EditorSceneManager.IsPreviewScene(scene) || PrefabStageUtility.GetCurrentPrefabStage() != null) return null;

            var existing = FindManagers(scene);
            if (existing.Length == 0)
            {
                // Additively loaded scenes share one manager too
                for (var i = 0; i < SceneManager.sceneCount && existing.Length == 0; i++)
                {
                    var other = SceneManager.GetSceneAt(i);
                    if (other != scene && other.isLoaded) existing = FindManagers(other);
                }
            }

            if (existing.Length != 0) return existing[0];
            if (EditorApplication.isPlaying) return null;

            var go = new GameObject(nameof(NetReplicaManager));
            SceneManager.MoveGameObjectToScene(go, scene);
            Undo.RegisterCreatedObjectUndo(go, "Create NetReplicaManager");
            var manager = go.AddUdonSharpComponent<NetReplicaManager>();
            EditorSceneManager.MarkSceneDirty(scene);
            Debug.Log($"{LogPrefix}Created NetReplicaManager in scene '{scene.name}'", go);
            return manager;
        }

        public static NetReplicaManager[] FindManagers(Scene scene)
        {
            return scene.GetRootGameObjects()
                .SelectMany(r => r.GetComponentsInChildren<NetReplicaManager>(true))
                .ToArray();
        }
    }
}
