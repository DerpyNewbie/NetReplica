using DerpyNewbie.NetReplica.Spawning;
using UdonSharpEditor;
using UnityEditor;
using UnityEngine;

namespace DerpyNewbie.NetReplica.Editor
{
    /// <summary>
    /// Draws the prefabs and weights of a <see cref="ReplicatedSpawner"/> as one probability table, with each
    /// row's chance and a warning for prefabs the manager can't spawn. In play mode it adds a Spawn button.
    /// </summary>
    [CustomEditor(typeof(ReplicatedSpawner))]
    public class ReplicatedSpawnerEditor : UnityEditor.Editor
    {
        private const float WeightWidth = 56;
        private const float ChanceWidth = 52;
        private const float ButtonWidth = 22;

        private SerializedProperty _manager;
        private SerializedProperty _prefabs;
        private SerializedProperty _weights;
        private SerializedProperty _spawnPoint;
        private SerializedProperty _spawnTag;

        private void OnEnable()
        {
            _manager = serializedObject.FindProperty("manager");
            _prefabs = serializedObject.FindProperty("prefabs");
            _weights = serializedObject.FindProperty("weights");
            _spawnPoint = serializedObject.FindProperty("spawnPoint");
            _spawnTag = serializedObject.FindProperty("spawnTag");
        }

        public override void OnInspectorGUI()
        {
            if (UdonSharpGUI.DrawDefaultUdonSharpBehaviourHeader(target)) return;

            serializedObject.Update();

            EditorGUILayout.PropertyField(_manager);
            EditorGUILayout.PropertyField(_spawnPoint);
            using (new EditorGUI.DisabledScope(true))
            {
                EditorGUILayout.IntField(new GUIContent("Spawn Tag", "Assigned on scene save and play; marks this " +
                    "spawner's copies for ReplicatedDespawner"), _spawnTag.intValue);
            }
            EditorGUILayout.Space();

            // One weight per prefab; new rows start at 1
            var oldWeightCount = _weights.arraySize;
            if (oldWeightCount != _prefabs.arraySize)
            {
                _weights.arraySize = _prefabs.arraySize;
                for (var i = oldWeightCount; i < _weights.arraySize; i++)
                    _weights.GetArrayElementAtIndex(i).floatValue = 1;
            }

            DrawTable();

            serializedObject.ApplyModifiedProperties();

            if (Application.isPlaying) DrawPlayModeControls();
        }

        private void DrawTable()
        {
            EditorGUILayout.LabelField("Probability Table", EditorStyles.boldLabel);

            var total = 0f;
            for (var i = 0; i < _prefabs.arraySize; i++)
            {
                if (_prefabs.GetArrayElementAtIndex(i).objectReferenceValue == null) continue;
                total += Mathf.Max(0, _weights.GetArrayElementAtIndex(i).floatValue);
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("Prefab", EditorStyles.miniBoldLabel);
                EditorGUILayout.LabelField("Weight", EditorStyles.miniBoldLabel, GUILayout.Width(WeightWidth));
                EditorGUILayout.LabelField("Chance", EditorStyles.miniBoldLabel, GUILayout.Width(ChanceWidth));
                GUILayout.Space(ButtonWidth + 4);
            }

            var allowSceneObjects = !EditorUtility.IsPersistent(target);
            var removeAt = -1;
            for (var i = 0; i < _prefabs.arraySize; i++)
            {
                var prefabProp = _prefabs.GetArrayElementAtIndex(i);
                var weightProp = _weights.GetArrayElementAtIndex(i);

                using (new EditorGUILayout.HorizontalScope())
                {
                    prefabProp.objectReferenceValue = EditorGUILayout.ObjectField(
                        prefabProp.objectReferenceValue, typeof(GameObject), allowSceneObjects);

                    weightProp.floatValue = Mathf.Max(0,
                        EditorGUILayout.FloatField(weightProp.floatValue, GUILayout.Width(WeightWidth)));

                    var weight = prefabProp.objectReferenceValue == null ? 0 : weightProp.floatValue;
                    var chance = total <= 0 ? 0 : weight / total;
                    EditorGUILayout.LabelField(chance.ToString("0.#%"), GUILayout.Width(ChanceWidth));

                    if (GUILayout.Button("-", GUILayout.Width(ButtonWidth))) removeAt = i;
                }

                var problem = GetSpawnProblem(prefabProp.objectReferenceValue as GameObject);
                if (problem != null) EditorGUILayout.HelpBox(problem, MessageType.Warning);
            }

            if (removeAt >= 0)
            {
                // DeleteArrayElementAtIndex only clears a set object reference, so null it first
                _prefabs.GetArrayElementAtIndex(removeAt).objectReferenceValue = null;
                _prefabs.DeleteArrayElementAtIndex(removeAt);
                _weights.DeleteArrayElementAtIndex(removeAt);
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("Add Prefab", GUILayout.Width(100)))
                {
                    _prefabs.arraySize++;
                    _weights.arraySize = _prefabs.arraySize;
                    _prefabs.GetArrayElementAtIndex(_prefabs.arraySize - 1).objectReferenceValue = null;
                    _weights.GetArrayElementAtIndex(_weights.arraySize - 1).floatValue = 1;
                }
            }

            DrawDropArea(allowSceneObjects);

            if (_prefabs.arraySize == 0)
                EditorGUILayout.HelpBox("Add at least one prefab to spawn.", MessageType.Info);
            else if (total <= 0)
                EditorGUILayout.HelpBox("No prefab has a positive weight, so nothing will spawn.", MessageType.Warning);
        }

        /// <summary>Lets several prefabs be dragged in at once, each added with weight 1.</summary>
        private void DrawDropArea(bool allowSceneObjects)
        {
            var rect = GUILayoutUtility.GetRect(0, 28, GUILayout.ExpandWidth(true));
            GUI.Box(rect, "Drop prefabs here", EditorStyles.helpBox);

            var evt = Event.current;
            if (!rect.Contains(evt.mousePosition)) return;
            if (evt.type != EventType.DragUpdated && evt.type != EventType.DragPerform) return;

            DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
            if (evt.type != EventType.DragPerform) return;

            DragAndDrop.AcceptDrag();
            foreach (var obj in DragAndDrop.objectReferences)
            {
                if (!(obj is GameObject go)) continue;
                if (!allowSceneObjects && !EditorUtility.IsPersistent(go)) continue;

                _prefabs.arraySize++;
                _weights.arraySize = _prefabs.arraySize;
                _prefabs.GetArrayElementAtIndex(_prefabs.arraySize - 1).objectReferenceValue = go;
                _weights.GetArrayElementAtIndex(_weights.arraySize - 1).floatValue = 1;
            }

            evt.Use();
        }

        private void DrawPlayModeControls()
        {
            EditorGUILayout.Space();
            var spawner = (ReplicatedSpawner)target;
            var udon = UdonSharpEditorUtility.GetBackingUdonBehaviour(spawner);
            using (new EditorGUI.DisabledScope(udon == null))
            {
                if (GUILayout.Button("Spawn")) udon.SendCustomEvent(nameof(ReplicatedSpawner.Spawn));
            }
        }

        /// <summary>Why the manager can't spawn <paramref name="original"/>, or null if it can (or the slot is empty).</summary>
        private static string GetSpawnProblem(GameObject original)
        {
            if (original == null) return null;

            if (original.GetComponent<ReplicatedObject>() == null)
            {
                return original.GetComponentInChildren<ReplicatedObject>(true) != null
                    ? $"{original.name} has a ReplicatedObject below its root. Move it to the root to spawn it."
                    : $"{original.name} has no ReplicatedObject on its root, so it isn't spawnable.";
            }

            if (original.GetComponentsInChildren<ReplicatedObject>(true).Length > 1 && !EditorUtility.IsPersistent(original))
                return $"{original.name} has nested ReplicatedObjects, so scene copies of it can't be spawned.";

            return null;
        }
    }
}
