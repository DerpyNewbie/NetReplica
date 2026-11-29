using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UdonSharp;
using UdonSharpEditor;
using UnityEngine;
using VRC.SDK3.Data;

namespace DerpyNewbie.NetReplica.Editor
{
    /// <summary>
    /// Works out the Udon names UdonSharp compiles a method call into, so a received replicated event can be replayed
    /// with SetProgramVariable on each parameter symbol + SendCustomEvent on the export name.
    /// </summary>
    /// <remarks>
    /// Mirrors UdonSharp's CompilationContext.BuildLayout / BuildMethodLayout: walking from the first type below
    /// UdonSharpBehaviour down to the concrete type, every declared method (in declaration order) bumps per-name
    /// counters, and methods with parameters plus all parameters get "__{n}_{name}" ids. Overrides of user methods
    /// reuse the base layout. Every predicted name is then checked against the compiled program, so a mismatch is
    /// reported instead of silently calling the wrong symbol.
    /// </remarks>
    public static class ReplicatedEventLayout
    {
        public class EventLayout
        {
            public string Name;
            public string Export;
            public string[] ParamSymbols;
            public int[] ParamTags;
        }

        private struct MethodLayout
        {
            public string Export;
            public string[] Params;
        }

        /// <summary>Reflection access to UdonSharp's internal CompilerUdonInterface.</summary>
        private static class UdonInterface
        {
            private static readonly Type T =
                typeof(UdonSharpEditorUtility).Assembly.GetType("UdonSharp.Compiler.Udon.CompilerUdonInterface", true);

            private static readonly MethodInfo IsNameMethod = T.GetMethod("IsUdonEventName", BindingFlags.Public | BindingFlags.Static);
            private static readonly MethodInfo GetNameMethod = T.GetMethod("GetUdonEventName", BindingFlags.Public | BindingFlags.Static);
            private static readonly MethodInfo GetArgsMethod = T.GetMethod("GetUdonEventArgs", BindingFlags.Public | BindingFlags.Static);

            public static bool IsUdonEventName(string name) => (bool)IsNameMethod.Invoke(null, new object[] { name });

            public static string GetUdonEventName(string name) => (string)GetNameMethod.Invoke(null, new object[] { name });

            public static List<(string name, Type type)> GetUdonEventArgs(string name)
            {
                var result = new List<(string, Type)>();
                if (GetArgsMethod.Invoke(null, new object[] { name }) is IEnumerable args)
                    foreach (var arg in args)
                        result.Add(((string, Type))arg);
                return result;
            }
        }

        private const BindingFlags DeclaredMethods = BindingFlags.DeclaredOnly | BindingFlags.Public |
                                                     BindingFlags.NonPublic | BindingFlags.Instance |
                                                     BindingFlags.Static;

        private static readonly Dictionary<Type, (List<EventLayout> events, List<string> errors)> Cache =
            new Dictionary<Type, (List<EventLayout>, List<string>)>();

        /// <summary>Static methods skipped by the last <see cref="VerifyAllPrograms"/> because they weren't emitted.</summary>
        public static int LastStaticMisses { get; private set; }

        public static void ClearCache() => Cache.Clear();

        public static List<EventLayout> Get(Type type, out List<string> errors)
        {
            if (!Cache.TryGetValue(type, out var result))
            {
                result = Build(type);
                Cache[type] = result;
            }

            errors = result.errors;
            return result.events;
        }

        private static (List<EventLayout>, List<string>) Build(Type type)
        {
            var errors = new List<string>();
            var events = new List<EventLayout>();

            var layouts = BuildMethodLayouts(type);

            var marked = new List<MethodInfo>();
            for (var t = type; t != null && t != typeof(UdonSharpBehaviour); t = t.BaseType)
            {
                foreach (var m in t.GetMethods(DeclaredMethods))
                {
                    if (m.GetCustomAttribute<ReplicatedEventAttribute>(false) == null) continue;
                    // A derived override with the attribute and its base both point at one layout; keep the most derived
                    if (marked.Any(e => e.Name == m.Name && SameSignature(e, m))) continue;
                    marked.Add(m);
                }
            }

            foreach (var group in marked.GroupBy(m => m.Name))
            {
                if (group.Count() > 1)
                {
                    errors.Add($"[ReplicatedEvent] '{group.Key}' is overloaded; replicated events are looked up by name");
                    continue;
                }

                var method = group.First();
                if (!ValidateSignature(method, errors)) continue;

                var root = FindLayoutOwner(method);
                if (!layouts.TryGetValue(root, out var layout))
                {
                    errors.Add($"Could not determine the compiled layout of '{method.Name}'");
                    continue;
                }

                var ps = method.GetParameters();
                events.Add(new EventLayout
                {
                    Name = method.Name,
                    Export = layout.Export,
                    ParamSymbols = layout.Params,
                    ParamTags = ps.Select(p => GetTag(p.ParameterType)).ToArray(),
                });
            }

            // The event index travels as one byte (see ReplicaBatchCodec)
            if (events.Count > ReplicaBatchCodec.MaxEventIndex + 1)
            {
                errors.Add($"has {events.Count} [ReplicatedEvent] methods; at most {ReplicaBatchCodec.MaxEventIndex + 1} " +
                           "are supported, so the ones past that can't be sent");
            }

            VerifyAgainstProgram(type, events, errors);
            return (events, errors);
        }

        private static bool ValidateSignature(MethodInfo method, List<string> errors)
        {
            var ok = true;
            if (!method.IsPublic)
            {
                errors.Add($"[ReplicatedEvent] '{method.Name}' must be public");
                ok = false;
            }

            if (method.IsStatic)
            {
                errors.Add($"[ReplicatedEvent] '{method.Name}' must not be static");
                ok = false;
            }

            var ps = method.GetParameters();
            if (ps.Length > 8)
            {
                errors.Add($"[ReplicatedEvent] '{method.Name}' has more than 8 parameters");
                ok = false;
            }

            foreach (var p in ps)
            {
                if (p.ParameterType.IsByRef)
                {
                    errors.Add($"[ReplicatedEvent] '{method.Name}' parameter '{p.Name}' must not be ref/out");
                    ok = false;
                }
                else if (GetTag(p.ParameterType) == ReplicatedEventCodec.ArgUnsupported)
                {
                    errors.Add($"[ReplicatedEvent] '{method.Name}' parameter '{p.Name}' has unsupported type {p.ParameterType.Name}");
                    ok = false;
                }
            }

            return ok;
        }

        public static int GetTag(Type t) => ReplicatedEventCodec.GetTagForType(t);

        /// <summary>
        /// Checks the layout prediction for every method with parameters on every compiled UdonSharpBehaviour,
        /// not only replicated events. Returns (methods checked, mismatches).
        /// </summary>
        public static (int checkedCount, List<string> mismatches) VerifyAllPrograms()
        {
            var mismatches = new List<string>();
            var checkedCount = 0;
            var staticMisses = 0;
            var types = AppDomain.CurrentDomain.GetAssemblies()
                .SelectMany(a =>
                {
                    try { return a.GetTypes(); }
                    catch (ReflectionTypeLoadException) { return Type.EmptyTypes; }
                })
                .Where(t => typeof(UdonSharpBehaviour).IsAssignableFrom(t) && !t.IsAbstract && t != typeof(UdonSharpBehaviour));

            foreach (var type in types)
            {
                var program = LoadProgram(type);
                if (program == null) continue;

                foreach (var pair in BuildMethodLayouts(type))
                {
                    if (pair.Key.GetParameters().Length == 0) continue;
                    checkedCount++;
                    var missing = new List<string>();
                    // Only public methods are exported entry points; private ones still consume ids
                    if (pair.Key.IsPublic && !program.EntryPoints.HasExportedSymbol(pair.Value.Export))
                        missing.Add(pair.Value.Export);
                    missing.AddRange(pair.Value.Params.Where(s => !program.SymbolTable.HasAddressForSymbol(s)));
                    if (missing.Count == 0) continue;
                    // Static methods are only emitted into programs that call them, but still consume ids
                    if (pair.Key.IsStatic) { staticMisses++; continue; }
                    mismatches.Add($"{type.Name}.{pair.Key.Name}: {string.Join(", ", missing)}");
                }
            }

            LastStaticMisses = staticMisses;
            return (checkedCount, mismatches);
        }

        [UnityEditor.MenuItem("Tools/NetReplica/Verify Udon Layout Prediction")]
        private static void VerifyAllProgramsMenu()
        {
            var (count, mismatches) = VerifyAllPrograms();
            if (mismatches.Count == 0)
                Debug.Log($"[NetReplica] Layout prediction matched all {count} methods with parameters");
            else
                Debug.LogError($"[NetReplica] Layout prediction mismatched {mismatches.Count}/{count} methods:\n{string.Join("\n", mismatches)}");
        }

        #region UdonSharp layout mirror

        private static Dictionary<MethodInfo, MethodLayout> BuildMethodLayouts(Type type)
        {
            var chain = new List<Type>();
            for (var t = type; t != null && t != typeof(UdonSharpBehaviour); t = t.BaseType)
                chain.Insert(0, t);

            var layouts = new Dictionary<MethodInfo, MethodLayout>();
            // Counters carry over from base to derived types, like TypeLayout.SymbolCounters
            var counters = new Dictionary<string, int>();

            foreach (var t in chain)
            {
                foreach (var m in t.GetMethods(DeclaredMethods).OrderBy(m => m.MetadataToken))
                {
                    if (m.Name.StartsWith("<")) continue; // compiler generated

                    var overridden = GetOverriddenMethod(m);
                    if (overridden != null && !IsExternOrUsb(overridden.DeclaringType)) continue; // reuses base layout

                    layouts[m] = BuildMethodLayout(m, counters);
                }
            }

            return layouts;
        }

        private static MethodLayout BuildMethodLayout(MethodInfo m, Dictionary<string, int> counters)
        {
            var ps = m.GetParameters();
            var name = m.Name;
            var paramNames = new string[ps.Length];

            if (IsUdonEvent(m))
            {
                name = UdonInterface.GetUdonEventName(m.Name);
                var args = UdonInterface.GetUdonEventArgs(m.Name);
                for (var i = 0; i < paramNames.Length && i < args.Count; i++)
                    paramNames[i] = args[i].name;
            }
            else if (m.GetCustomAttributes(false).Any(a => a.GetType().Name == "NetworkCallableAttribute"))
            {
                for (var i = 0; i < ps.Length; i++)
                    paramNames[i] = GetUniqueId(counters, ps[i].Name + "__param");
            }
            else
            {
                if (ps.Length > 0) name = GetUniqueId(counters, name);
                for (var i = 0; i < ps.Length; i++)
                    paramNames[i] = GetUniqueId(counters, ps[i].Name + "__param");
            }

            if (m.ReturnType != typeof(void))
                GetUniqueId(counters, name + "__ret");

            return new MethodLayout { Export = name, Params = paramNames };
        }

        private static string GetUniqueId(Dictionary<string, int> counters, string id)
        {
            counters.TryGetValue(id, out var found);
            counters[id] = found + 1;
            return $"__{found}_{id}";
        }

        private static bool IsUdonEvent(MethodInfo m)
        {
            if (!UdonInterface.IsUdonEventName(m.Name)) return false;
            var ps = m.GetParameters();
            if (ps.Any(p => p.ParameterType.IsByRef)) return false;
            if (ps.Length == 0) return true;

            var args = UdonInterface.GetUdonEventArgs(m.Name);
            return ps.Select(p => p.ParameterType).SequenceEqual(args.Select(a => a.type));
        }

        /// <summary>The method this one directly overrides, or null.</summary>
        private static MethodInfo GetOverriddenMethod(MethodInfo m)
        {
            if (m.GetBaseDefinition() == m) return null;
            var types = m.GetParameters().Select(p => p.ParameterType).ToArray();
            for (var t = m.DeclaringType.BaseType; t != null; t = t.BaseType)
            {
                var found = t.GetMethod(m.Name, DeclaredMethods, null, types, null);
                if (found != null) return found;
            }

            return null;
        }

        /// <summary>Follows overrides of user methods back to the method that owns the layout.</summary>
        private static MethodInfo FindLayoutOwner(MethodInfo m)
        {
            while (true)
            {
                var overridden = GetOverriddenMethod(m);
                if (overridden == null || IsExternOrUsb(overridden.DeclaringType)) return m;
                m = overridden;
            }
        }

        private static bool IsExternOrUsb(Type t)
        {
            return t == typeof(UdonSharpBehaviour) || !typeof(UdonSharpBehaviour).IsAssignableFrom(t);
        }

        private static bool SameSignature(MethodInfo a, MethodInfo b)
        {
            return a.GetParameters().Select(p => p.ParameterType)
                .SequenceEqual(b.GetParameters().Select(p => p.ParameterType));
        }

        #endregion

        private static void VerifyAgainstProgram(Type type, List<EventLayout> events, List<string> errors)
        {
            if (events.Count == 0) return;

            var program = LoadProgram(type);
            if (program == null)
            {
                errors.Add($"{type.Name} has no compiled Udon program yet; replicated events were not baked");
                events.Clear();
                return;
            }

            for (var i = events.Count - 1; i >= 0; i--)
            {
                var e = events[i];
                var missing = new List<string>();
                if (!program.EntryPoints.HasExportedSymbol(e.Export)) missing.Add(e.Export);
                missing.AddRange(e.ParamSymbols.Where(s => !program.SymbolTable.HasAddressForSymbol(s)));
                if (missing.Count == 0) continue;

                errors.Add($"'{e.Name}': predicted compiled names not found in the program ({string.Join(", ", missing)}). " +
                           "The UdonSharp layout rules may have changed; this event was not baked");
                events.RemoveAt(i);
            }
        }

        private static VRC.Udon.Common.Interfaces.IUdonProgram LoadProgram(Type type)
        {
            var asset = UdonSharpEditorUtility.GetUdonSharpProgramAsset(type);
            if (asset == null) return null;

            // GetRealProgram is only populated once something loaded it; fall back to the serialized program
            var program = asset.GetRealProgram();
            if (program != null) return program;

            var serialized = asset.GetSerializedUdonProgramAsset();
            return serialized != null ? serialized.RetrieveProgram() : null;
        }
    }
}
