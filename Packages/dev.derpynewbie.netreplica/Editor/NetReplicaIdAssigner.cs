using DerpyNewbie.NetReplica.Spawning;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UdonSharp;
using UdonSharpEditor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using VRC.SDK3.Data;
using VRC.Udon;

namespace DerpyNewbie.NetReplica.Editor
{
    /// <summary>
    /// Gives every <see cref="ReplicatedObject"/> in the open scenes a unique network id, kept in the scene's
    /// <see cref="NetReplicaManager"/> rather than on the objects, gives every <see cref="ReplicatedBehaviour"/> an id
    /// unique within its ReplicatedObject, bakes each ReplicatedObject's behaviour list, and wires up the manager
    /// reference. Runs on scene save, before entering play mode, and from the menu.
    /// Ids are baked into the scene, so every client of a build agrees on them.
    /// </summary>
    [InitializeOnLoad]
    public static class NetReplicaIdAssigner
    {
        private const string LogPrefix = "[NetReplica] ";

        static NetReplicaIdAssigner()
        {
            EditorSceneManager.sceneSaving += (scene, _) => AssignIds(scene);
            EditorApplication.playModeStateChanged += state =>
            {
                if (state != PlayModeStateChange.ExitingEditMode) return;
                AssignIdsInOpenScenes();
            };
        }

        [MenuItem("Tools/NetReplica/Assign Network Ids")]
        public static void AssignIdsInOpenScenes()
        {
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded) AssignIds(scene);
            }
        }

        public static void AssignIds(Scene scene)
        {
            if (!scene.IsValid() || !scene.isLoaded) return;

            var roots = scene.GetRootGameObjects();
            var replicas = roots.SelectMany(r => r.GetComponentsInChildren<ReplicatedObject>(true)).ToArray();
            var replicatedBehaviours = roots.SelectMany(r => r.GetComponentsInChildren<ReplicatedBehaviour>(true)).ToArray();
            var spawners = roots.SelectMany(r => r.GetComponentsInChildren<ReplicatedSpawner>(true)).ToArray();
            var despawners = roots.SelectMany(r => r.GetComponentsInChildren<ReplicatedDespawner>(true)).ToArray();
            var debugLogs = roots.SelectMany(r => r.GetComponentsInChildren<NetReplicaDebugLog>(true)).ToArray();
            var managers = NetReplicaManagerAutoCreator.FindManagers(scene);
            // A scene with only a manager still has its spawnable prefabs to bake
            if (replicas.Length == 0 && replicatedBehaviours.Length == 0 && spawners.Length == 0 &&
                despawners.Length == 0 && debugLogs.Length == 0 && managers.Length == 0) return;

            if (managers.Length > 1)
                Debug.LogWarning($"{LogPrefix}Scene '{scene.name}' has {managers.Length} NetReplicaManagers; only one is supported", managers[1]);

            // Reuses the manager of any loaded scene, and creates one only if there is none
            var needsManager = replicas.Length != 0 || spawners.Length != 0 || despawners.Length != 0 ||
                               debugLogs.Length != 0;
            var manager = needsManager ? NetReplicaManagerAutoCreator.EnsureManager(scene) : managers.FirstOrDefault();
            if (needsManager && manager == null)
                Debug.LogWarning($"{LogPrefix}Scene '{scene.name}' has replica components but no NetReplicaManager");
            // A manager in another scene can't hold references to this scene's objects, so it can't hold their ids
            if (manager != null && manager.gameObject.scene != scene)
            {
                if (replicas.Length != 0)
                    Debug.LogWarning($"{LogPrefix}Scene '{scene.name}' has {replicas.Length} ReplicatedObject(s) but its NetReplicaManager is in scene '{manager.gameObject.scene.name}'; they get no network id. Put a NetReplicaManager in the same scene", manager);
                manager = null;
            }

            var dirty = new HashSet<UdonSharpBehaviour>();
            var replicaSos = replicas.ToDictionary(r => r, r => new SerializedObject(r));

            // Replica ids live in the manager's table; objects already in it keep their id across saves
            var replicaIds = manager != null
                ? BakeSceneReplicaIds(manager, replicas, scene.name)
                : new Dictionary<ReplicatedObject, int>();

            foreach (var pair in replicaSos)
            {
                var so = pair.Value;
                if (manager != null)
                {
                    var managerProp = so.FindProperty("manager");
                    if (managerProp.objectReferenceValue == null) managerProp.objectReferenceValue = manager;
                }

                // Copies of a PlayerObject template share its id, so they must be made unique per player
                var perPlayerProp = so.FindProperty("perPlayer");
                if (IsUnderPlayerObject(pair.Key.transform)) perPlayerProp.boolValue = true;

                // A PlayerObject copy can't find itself in the manager's table, so it carries the template's id
                replicaIds.TryGetValue(pair.Key, out var id);
                so.FindProperty("playerObjectBaseId").intValue =
                    perPlayerProp.boolValue ? id : 0;
            }

            // Behaviour ids, unique per owning replica, and their event tables
            ReplicatedEventLayout.ClearCache();
            BakeBehaviours(replicaSos, replicatedBehaviours, dirty);

            foreach (var pair in replicaSos)
                if (pair.Value.ApplyModifiedProperties()) dirty.Add(pair.Key);

            // Spawn tags: unique per spawner in the scene, kept stable across saves like replica ids
            var spawnerSos = spawners.ToDictionary(i => i, i => new SerializedObject(i));
            AssignUniqueIds(
                spawnerSos.Values.Select(so => so.FindProperty("spawnTag")),
                int.MaxValue,
                $"ReplicatedSpawners in scene '{scene.name}'");
            foreach (var pair in spawnerSos)
                if (pair.Value.ApplyModifiedProperties()) dirty.Add(pair.Key);

            if (manager != null)
            {
                foreach (var spawner in spawners)
                    if (NetReplicaManagerAutoCreator.LinkManager(spawner, manager)) dirty.Add(spawner);
                foreach (var despawner in despawners)
                    if (NetReplicaManagerAutoCreator.LinkManager(despawner, manager)) dirty.Add(despawner);
                foreach (var debugLog in debugLogs)
                    if (NetReplicaManagerAutoCreator.LinkManager(debugLog, manager)) dirty.Add(debugLog);
            }

            foreach (var behaviour in dirty)
            {
                UdonSharpEditorUtility.CopyProxyToUdon(behaviour);
                EditorUtility.SetDirty(behaviour);
            }

            if (dirty.Count != 0)
                Debug.Log($"{LogPrefix}Updated {dirty.Count} replica component(s) in scene '{scene.name}'");

            if (manager != null)
            {
                var sceneSpawnables = replicaSos
                    .Where(pair => !pair.Value.FindProperty("perPlayer").boolValue)
                    .Select(pair => pair.Key)
                    .ToList();
                BakeSpawnables(manager, sceneSpawnables);
            }
        }

        /// <summary>
        /// Gives every behaviour an id unique within its owning replica (one of <paramref name="replicaSos"/>),
        /// writes each replica's behaviour list, and bakes each behaviour's event table. Applies the behaviours'
        /// changes and adds them to <paramref name="dirty"/>; the replicas' changes are left for the caller.
        /// </summary>
        private static void BakeBehaviours(Dictionary<ReplicatedObject, SerializedObject> replicaSos,
            ReplicatedBehaviour[] replicatedBehaviours, HashSet<UdonSharpBehaviour> dirty)
        {
            var behaviourSos = replicatedBehaviours.ToDictionary(b => b, b => new SerializedObject(b));
            var byOwner = new Dictionary<ReplicatedObject, List<ReplicatedBehaviour>>();
            foreach (var pair in behaviourSos)
            {
                var owner = ResolveOwner(pair.Key, pair.Value);
                if (owner == null)
                {
                    // Only worth a warning if it has events to receive; plain interactables don't need a replica
                    if (ReplicatedEventLayout.Get(pair.Key.GetType(), out _).Count != 0)
                        Debug.LogWarning($"{LogPrefix}{pair.Key.name} ({pair.Key.GetType().Name}) has no ReplicatedObject; it won't receive replicated events", pair.Key);
                    continue;
                }

                if (!byOwner.TryGetValue(owner, out var list)) byOwner[owner] = list = new List<ReplicatedBehaviour>();
                list.Add(pair.Key);
            }

            foreach (var pair in replicaSos)
            {
                byOwner.TryGetValue(pair.Key, out var owned);
                owned = owned ?? new List<ReplicatedBehaviour>();

                AssignUniqueIds(
                    owned.Select(b => behaviourSos[b].FindProperty("behaviourNetworkId")),
                    int.MaxValue,
                    $"ReplicatedBehaviours of {pair.Key.name}");

                var sorted = owned
                    .OrderBy(b => behaviourSos[b].FindProperty("behaviourNetworkId").intValue)
                    .ToArray();
                var arrayProp = pair.Value.FindProperty("behaviours");
                arrayProp.arraySize = sorted.Length;
                for (var i = 0; i < sorted.Length; i++)
                    arrayProp.GetArrayElementAtIndex(i).objectReferenceValue = sorted[i];
            }

            // Compiled names of [ReplicatedEvent] methods, so receivers can replay the call
            var reported = new HashSet<Type>();
            foreach (var pair in behaviourSos)
            {
                var type = pair.Key.GetType();
                var events = ReplicatedEventLayout.Get(type, out var errors);
                // Copy: Get returns the cached list
                errors = errors.Concat(ReplicatedBehaviourValidator.Validate(type)).ToList();
                if (errors.Count != 0 && reported.Add(type))
                    foreach (var error in errors)
                        Debug.LogError($"{LogPrefix}{type.Name}: {error}", pair.Key);

                BakeEvents(pair.Value, events);
            }

            foreach (var pair in behaviourSos)
                if (pair.Value.ApplyModifiedProperties()) dirty.Add(pair.Key);
        }

        private static readonly FieldInfo SceneNetworkIdsField = typeof(NetReplicaManager).GetField(
            "sceneNetworkIds", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>
        /// The manager's scene id table as (replica, id) pairs, in stored order. The table is keyed by the replicas'
        /// UdonBehaviours; entries whose object is gone are skipped.
        /// </summary>
        public static List<KeyValuePair<ReplicatedObject, int>> ReadSceneNetworkIds(NetReplicaManager manager)
        {
            var result = new List<KeyValuePair<ReplicatedObject, int>>();
            var table = manager != null ? SceneNetworkIdsField.GetValue(manager) as DataDictionary : null;
            if (table == null) return result;

            var keys = table.GetKeys();
            for (var i = 0; i < keys.Count; i++)
            {
                var key = keys[i];
                if (key.TokenType != TokenType.Reference) continue;
                var udon = key.Reference as UdonBehaviour;
                if (udon == null) continue;
                var replica = UdonSharpEditorUtility.GetProxyBehaviour(udon) as ReplicatedObject;
                if (replica == null) continue;
                if (!table.TryGetValue(key, TokenType.Int, out var id)) continue;
                result.Add(new KeyValuePair<ReplicatedObject, int>(replica, id.Int));
            }

            return result;
        }

        /// <summary>
        /// Writes the manager's scene id table: the network id of each of <paramref name="replicas"/>. Entries already
        /// in the table keep their id and position, so ids stay stable across saves; new objects are appended with the
        /// lowest free ids, in hierarchy order; objects no longer in the scene are removed.
        /// A duplicated object is a new object here, so it never takes over its original's id.
        /// </summary>
        /// <returns>The id of each replica.</returns>
        private static Dictionary<ReplicatedObject, int> BakeSceneReplicaIds(NetReplicaManager manager,
            ReplicatedObject[] replicas, string sceneName)
        {
            var stored = ReadSceneNetworkIds(manager);

            var inScene = new HashSet<ReplicatedObject>(replicas);
            var ids = new Dictionary<ReplicatedObject, int>();
            var used = new HashSet<int>();
            var order = new List<ReplicatedObject>();
            foreach (var entry in stored)
            {
                var replica = entry.Key;
                var id = entry.Value;
                if (!inScene.Contains(replica) || ids.ContainsKey(replica)) continue;
                if (id <= 0 || id > ReplicatedObject.MaxBaseNetworkId || !used.Add(id)) continue;
                ids[replica] = id;
                order.Add(replica);
            }

            var next = 1;
            foreach (var replica in replicas)
            {
                if (ids.ContainsKey(replica)) continue;
                // The table is keyed by the UdonBehaviour, which a component added a moment ago doesn't have yet;
                // it gets its id on the next pass
                if (UdonSharpEditorUtility.GetBackingUdonBehaviour(replica) == null) continue;
                while (used.Contains(next)) next++;
                if (next > ReplicatedObject.MaxBaseNetworkId)
                {
                    Debug.LogError($"{LogPrefix}Ran out of network ids for ReplicatedObjects in scene '{sceneName}'", replica);
                    break;
                }

                ids[replica] = next;
                used.Add(next);
                order.Add(replica);
            }

            var table = SceneNetworkIdsField.GetValue(manager) as DataDictionary;
            var changed = table == null || table.Count != order.Count || stored.Count != order.Count;
            for (var i = 0; !changed && i < order.Count; i++)
                changed = stored[i].Key != order[i] || stored[i].Value != ids[order[i]];

            if (changed)
            {
                table = new DataDictionary();
                foreach (var replica in order)
                    table.Add(new DataToken(UdonSharpEditorUtility.GetBackingUdonBehaviour(replica)), new DataToken(ids[replica]));

                // Not a Unity-serialized field, so there is no SerializedProperty to write it through
                Undo.RecordObject(manager, "Assign Network Ids");
                SceneNetworkIdsField.SetValue(manager, table);
                PrefabUtility.RecordPrefabInstancePropertyModifications(manager);
                UdonSharpEditorUtility.CopyProxyToUdon(manager);
                EditorUtility.SetDirty(manager);
                Debug.Log($"{LogPrefix}{manager.name}: {order.Count} scene ReplicatedObject id(s)", manager);
            }

            return ids;
        }

        /// <summary>
        /// Fills the manager's spawnable list with every prefab whose root has a ReplicatedObject and every
        /// ReplicatedObject in <paramref name="sceneReplicas"/>, then bakes the prefabs like a scene: behaviour ids and
        /// event tables. The replica's own id comes from <see cref="NetReplicaManager.Spawn"/> at runtime.
        /// Scene objects were already baked with their scene. Saves only prefabs that changed.
        /// </summary>
        private static void BakeSpawnables(NetReplicaManager manager, List<ReplicatedObject> sceneReplicas)
        {
            foreach (var original in CollectSpawnables(manager, sceneReplicas))
            {
                if (EditorUtility.IsPersistent(original))
                    BakeSpawnablePrefab(original, AssetDatabase.GetAssetPath(original));
            }
        }

        /// <summary>
        /// Writes the spawnable prefabs and scene objects into the manager's list. Entries already in the list keep
        /// their index; new ones are appended, prefabs sorted by path and then scene objects in hierarchy order; ones
        /// that no longer qualify are removed. The index is what goes over the network, and every client runs the
        /// same build, so they all agree on it.
        /// </summary>
        private static List<GameObject> CollectSpawnables(NetReplicaManager manager, List<ReplicatedObject> sceneReplicas)
        {
            var prefabs = FindReplicaPrefabs().OrderBy(AssetDatabase.GetAssetPath, StringComparer.Ordinal).ToList();
            var sceneObjects = new List<GameObject>();
            foreach (var replica in sceneReplicas)
            {
                // A copy would bring the nested replicas along with their scene ids, which are already taken
                if (replica.GetComponentsInChildren<ReplicatedObject>(true).Length > 1)
                {
                    Debug.LogWarning($"{LogPrefix}{replica.name} has nested ReplicatedObjects, so it can't be spawned", replica);
                    continue;
                }

                sceneObjects.Add(replica.gameObject);
            }

            var found = new HashSet<GameObject>(prefabs.Concat(sceneObjects));

            var so = new SerializedObject(manager);
            var list = so.FindProperty("spawnables");
            var result = new List<GameObject>();
            for (var i = 0; i < list.arraySize; i++)
            {
                var original = list.GetArrayElementAtIndex(i).objectReferenceValue as GameObject;
                if (original != null && found.Remove(original)) result.Add(original);
            }

            result.AddRange(prefabs.Where(found.Contains));
            result.AddRange(sceneObjects.Where(found.Contains));

            var changed = list.arraySize != result.Count;
            for (var i = 0; !changed && i < result.Count; i++)
                changed = list.GetArrayElementAtIndex(i).objectReferenceValue != result[i];

            if (changed)
            {
                list.arraySize = result.Count;
                for (var i = 0; i < result.Count; i++)
                    list.GetArrayElementAtIndex(i).objectReferenceValue = result[i];
                so.ApplyModifiedProperties();
                UdonSharpEditorUtility.CopyProxyToUdon(manager);
                EditorUtility.SetDirty(manager);
                var prefabCount = result.Count(EditorUtility.IsPersistent);
                Debug.Log($"{LogPrefix}{manager.name}: {prefabCount} spawnable prefab(s), {result.Count - prefabCount} scene object(s)", manager);
            }

            return result;
        }

        /// <summary>
        /// Prefab assets with a ReplicatedObject on their root. Prefab files are text, so candidates are found by
        /// the GUIDs they reference: the ReplicatedObject script, or another candidate prefab (variants and nested
        /// prefabs). Only candidates get loaded. Each file's GUIDs are cached by modification time, so later scans
        /// only read changed files.
        /// </summary>
        private static HashSet<GameObject> FindReplicaPrefabs()
        {
            var result = new HashSet<GameObject>();
            var scriptGuid = GetScriptGuid(typeof(ReplicatedObject));
            if (scriptGuid == null)
            {
                Debug.LogError($"{LogPrefix}Could not find the ReplicatedObject script asset");
                return result;
            }

            // prefab guid -> guids its file references
            var references = new Dictionary<string, HashSet<string>>();
            foreach (var guid in AssetDatabase.FindAssets("t:Prefab"))
            {
                var refs = GetReferencedGuids(AssetDatabase.GUIDToAssetPath(guid));
                if (refs != null) references[guid] = refs;
            }

            var candidates = new HashSet<string>(references.Where(r => r.Value.Contains(scriptGuid)).Select(r => r.Key));
            for (var added = true; added;)
            {
                added = false;
                foreach (var pair in references)
                {
                    if (candidates.Contains(pair.Key) || !pair.Value.Overlaps(candidates)) continue;
                    candidates.Add(pair.Key);
                    added = true;
                }
            }

            foreach (var guid in candidates)
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab == null) continue;
                if (prefab.GetComponent<ReplicatedObject>() != null)
                {
                    result.Add(prefab);
                    continue;
                }

                if (prefab.GetComponentInChildren<ReplicatedObject>(true) != null)
                    Debug.LogWarning($"{LogPrefix}Prefab {path} has a ReplicatedObject below its root, so it can't be spawned", prefab);
            }

            return result;
        }

        private static readonly Dictionary<string, (DateTime time, HashSet<string> guids)> ReferencedGuidCache =
            new Dictionary<string, (DateTime, HashSet<string>)>();

        private static readonly System.Text.RegularExpressions.Regex GuidPattern =
            new System.Text.RegularExpressions.Regex(@"guid: ([0-9a-f]{32})", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>GUIDs referenced by the asset file at <paramref name="assetPath"/>, or null if it can't be read.</summary>
        private static HashSet<string> GetReferencedGuids(string assetPath)
        {
            var file = FileUtil.GetPhysicalPath(assetPath);
            if (string.IsNullOrEmpty(file) || !System.IO.File.Exists(file)) return null;

            var time = System.IO.File.GetLastWriteTimeUtc(file);
            if (ReferencedGuidCache.TryGetValue(file, out var cached) && cached.time == time) return cached.guids;

            var guids = new HashSet<string>();
            foreach (System.Text.RegularExpressions.Match m in GuidPattern.Matches(System.IO.File.ReadAllText(file)))
                guids.Add(m.Groups[1].Value);

            ReferencedGuidCache[file] = (time, guids);
            return guids;
        }

        private static string GetScriptGuid(Type type)
        {
            foreach (var guid in AssetDatabase.FindAssets($"{type.Name} t:MonoScript"))
            {
                var script = AssetDatabase.LoadAssetAtPath<MonoScript>(AssetDatabase.GUIDToAssetPath(guid));
                if (script != null && script.GetClass() == type) return guid;
            }

            return null;
        }

        /// <summary>Edits the prefab asset's components in place through SerializedObject and saves it if changed.</summary>
        private static void BakeSpawnablePrefab(GameObject root, string path)
        {
            var replica = root.GetComponent<ReplicatedObject>();
            if (replica == null)
            {
                Debug.LogError($"{LogPrefix}Spawnable prefab {path} has no ReplicatedObject on its root", root);
                return;
            }

            if (root.GetComponentsInChildren<ReplicatedObject>(true).Length > 1)
            {
                Debug.LogError($"{LogPrefix}Spawnable prefab {path} has nested ReplicatedObjects, which spawning doesn't support", root);
                return;
            }

            var so = new SerializedObject(replica);
            so.FindProperty("playerObjectBaseId").intValue = 0;
            so.FindProperty("manager").objectReferenceValue = null;
            so.FindProperty("perPlayer").boolValue = false;

            var dirty = new HashSet<UdonSharpBehaviour>();
            var replicaSos = new Dictionary<ReplicatedObject, SerializedObject> { { replica, so } };
            BakeBehaviours(replicaSos, root.GetComponentsInChildren<ReplicatedBehaviour>(true), dirty);
            if (so.ApplyModifiedProperties()) dirty.Add(replica);
            if (dirty.Count == 0) return;

            // Udon reads the backing UdonBehaviour at runtime, so the proxy's new values must be copied there
            foreach (var behaviour in dirty)
            {
                UdonSharpEditorUtility.CopyProxyToUdon(behaviour);
                EditorUtility.SetDirty(behaviour);
            }

            AssetDatabase.SaveAssetIfDirty(root);
            Debug.Log($"{LogPrefix}Updated {dirty.Count} replica component(s) in spawnable prefab {path}", root);
        }

        /// <summary>
        /// Keeps ids that are in range and not yet seen, and gives the rest the lowest free ids starting from 1.
        /// Applies in enumeration (hierarchy) order, so on duplicates the first object keeps its id.
        /// </summary>
        private static void AssignUniqueIds(IEnumerable<SerializedProperty> idProps, int maxId, string what)
        {
            var props = idProps.ToList();
            var used = new HashSet<int>();
            var needsId = new List<SerializedProperty>();

            foreach (var prop in props)
            {
                var id = prop.intValue;
                if (id <= 0 || id > maxId || !used.Add(id)) needsId.Add(prop);
            }

            var next = 1;
            foreach (var prop in needsId)
            {
                while (used.Contains(next)) next++;
                if (next > maxId)
                {
                    Debug.LogError($"{LogPrefix}Ran out of network ids for {what}");
                    return;
                }

                prop.intValue = next;
                used.Add(next);
            }
        }

        private static void BakeEvents(SerializedObject so, List<ReplicatedEventLayout.EventLayout> events)
        {
            var names = so.FindProperty("replicatedEventNames");
            var exports = so.FindProperty("replicatedEventExports");
            var starts = so.FindProperty("replicatedEventParamStart");
            var symbols = so.FindProperty("replicatedEventParamSymbols");
            var tags = so.FindProperty("replicatedEventParamTags");

            names.arraySize = events.Count;
            exports.arraySize = events.Count;
            starts.arraySize = events.Count + 1;
            symbols.arraySize = events.Sum(e => e.ParamSymbols.Length);
            tags.arraySize = symbols.arraySize;

            var p = 0;
            for (var i = 0; i < events.Count; i++)
            {
                var e = events[i];
                names.GetArrayElementAtIndex(i).stringValue = e.Name;
                exports.GetArrayElementAtIndex(i).stringValue = e.Export;
                starts.GetArrayElementAtIndex(i).intValue = p;
                for (var j = 0; j < e.ParamSymbols.Length; j++, p++)
                {
                    symbols.GetArrayElementAtIndex(p).stringValue = e.ParamSymbols[j];
                    tags.GetArrayElementAtIndex(p).intValue = e.ParamTags[j];
                }
            }

            starts.GetArrayElementAtIndex(events.Count).intValue = p;
        }

        private static ReplicatedObject ResolveOwner(ReplicatedBehaviour behaviour, SerializedObject so)
        {
            var explicitOwner = so.FindProperty("ownerReplica").objectReferenceValue as ReplicatedObject;
            return explicitOwner != null ? explicitOwner : behaviour.GetComponentInParent<ReplicatedObject>(true);
        }

        private static bool IsUnderPlayerObject(Transform t)
        {
            // Matched by name so this doesn't depend on which SDK assembly the type lives in
            for (; t != null; t = t.parent)
            {
                foreach (var c in t.GetComponents<Component>())
                {
                    if (c != null && c.GetType().Name == "VRCPlayerObject") return true;
                }
            }

            return false;
        }
    }
}
