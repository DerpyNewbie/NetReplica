using System;
using System.Collections.Generic;
using System.Reflection;
using UdonSharp;
using UnityEditor;
using UnityEngine;

namespace DerpyNewbie.NetReplica.Editor
{
    /// <summary>
    /// Enforces <see cref="BehaviourSyncMode.None"/> on every <see cref="ReplicatedBehaviour"/>.
    /// </summary>
    /// <remarks>
    /// UdonSharp inherits the sync mode from the closest base class that declares one, so ReplicatedBehaviour's
    /// attribute applies to every subclass unless one overrides it. UdonSharp only checks [UdonSynced] fields
    /// against the class's own attribute, so an inheriting subclass with synced fields would compile.
    /// This catches both after every script reload, and NetReplicaIdAssigner reports them again on scene save.
    /// </remarks>
    [InitializeOnLoad]
    public static class ReplicatedBehaviourValidator
    {
        private const string LogPrefix = "[NetReplica] ";

        static ReplicatedBehaviourValidator()
        {
            foreach (var type in TypeCache.GetTypesDerivedFrom<ReplicatedBehaviour>())
            foreach (var error in Validate(type))
                Debug.LogError($"{LogPrefix}{type.Name}: {error}");
        }

        public static List<string> Validate(Type type)
        {
            var errors = new List<string>();
            for (var t = type; t != null && t != typeof(ReplicatedBehaviour); t = t.BaseType)
            {
                var attribute = t.GetCustomAttribute<UdonBehaviourSyncModeAttribute>(false);
                if (attribute != null && attribute.behaviourSyncMode != BehaviourSyncMode.None)
                    errors.Add($"{t.Name} sets sync mode {attribute.behaviourSyncMode}; ReplicatedBehaviours must use None " +
                               "(remove the [UdonBehaviourSyncMode] attribute and use replicated events instead)");

                foreach (var field in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                                                  BindingFlags.DeclaredOnly))
                {
                    if (field.GetCustomAttribute<UdonSyncedAttribute>() != null)
                        errors.Add($"{t.Name}.{field.Name} is [UdonSynced]; ReplicatedBehaviours can't sync variables");
                }
            }

            return errors;
        }
    }
}
