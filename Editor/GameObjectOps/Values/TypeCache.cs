using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace GameObjectOps
{
    public static class TypeCacheRegistry
    {
        private static readonly object s_Lock = new object();
        private static bool s_ComponentsInitialized;
        private static bool s_AllTypesInitialized;
        private static Dictionary<string, Type> s_FullNameMap;
        private static Dictionary<string, List<Type>> s_ShortNameMap;
        private static Dictionary<string, Type> s_ComponentShortMap;

        private static readonly string[] s_PreferredComponentNamespaces =
        {
            "UnityEngine",
            "UnityEngine.UI",
            "TMPro",
            "UnityEngine.EventSystems",
            "UnityEngine.Rendering"
        };

        public static Type ResolveType(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;

            EnsureComponentsInitialized();
            var trimmed = name.Trim();

            var direct = Type.GetType(trimmed, throwOnError: false);
            if (direct != null)
                return direct;

            lock (s_Lock)
            {
                if (s_FullNameMap.TryGetValue(trimmed, out var compFull))
                    return compFull;
                if (s_ComponentShortMap.TryGetValue(trimmed, out var compShort))
                    return compShort;
            }

            // Lazily index non-Component user/Unity types only when ResolveType misses Component cache.
            EnsureAllTypesInitialized();

            lock (s_Lock)
            {
                if (s_FullNameMap.TryGetValue(trimmed, out var fullMatch))
                    return fullMatch;

                if (s_ShortNameMap.TryGetValue(trimmed, out var list) && list.Count > 0)
                    return PickPreferred(list);
            }

            return null;
        }

        public static Type ResolveComponentType(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;

            EnsureComponentsInitialized();
            var trimmed = name.Trim();

            lock (s_Lock)
            {
                if (s_FullNameMap.TryGetValue(trimmed, out var exact) && typeof(Component).IsAssignableFrom(exact))
                    return exact;

                if (s_ComponentShortMap.TryGetValue(trimmed, out var comp))
                    return comp;
            }

            var direct = Type.GetType(trimmed, throwOnError: false);
            return direct != null && typeof(Component).IsAssignableFrom(direct) ? direct : null;
        }

        private static void EnsureComponentsInitialized()
        {
            if (s_ComponentsInitialized)
                return;

            lock (s_Lock)
            {
                if (s_ComponentsInitialized)
                    return;

                s_FullNameMap = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
                s_ShortNameMap = new Dictionary<string, List<Type>>(StringComparer.OrdinalIgnoreCase);
                s_ComponentShortMap = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);

                foreach (var compType in TypeCache.GetTypesDerivedFrom<Component>())
                {
                    if (compType.IsAbstract || compType.IsGenericTypeDefinition)
                        continue;
                    RegisterType(compType);
                    if (!s_ComponentShortMap.TryGetValue(compType.Name, out var existing)
                        || ScoreNamespace(compType.Namespace) > ScoreNamespace(existing.Namespace))
                    {
                        s_ComponentShortMap[compType.Name] = compType;
                    }
                }

                foreach (var objType in TypeCache.GetTypesDerivedFrom<UnityEngine.Object>())
                {
                    if (objType.IsGenericTypeDefinition)
                        continue;
                    RegisterType(objType);
                }

                RegisterType(typeof(Transform));
                RegisterType(typeof(RectTransform));
                s_ComponentShortMap["Transform"] = typeof(Transform);
                s_ComponentShortMap["RectTransform"] = typeof(RectTransform);

                s_ComponentsInitialized = true;
            }
        }

        private static void EnsureAllTypesInitialized()
        {
            if (s_AllTypesInitialized)
                return;

            EnsureComponentsInitialized();

            lock (s_Lock)
            {
                if (s_AllTypesInitialized)
                    return;

                var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int a = 0; a < assemblies.Length; a++)
                {
                    var asm = assemblies[a];
                    if (asm.IsDynamic)
                        continue;

                    var asmName = asm.GetName().Name ?? string.Empty;
                    if (asmName.StartsWith("Microsoft.", StringComparison.Ordinal)
                        || asmName.StartsWith("Mono.", StringComparison.Ordinal)
                        || asmName.StartsWith("nunit.", StringComparison.Ordinal)
                        || asmName.StartsWith("Newtonsoft.", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    Type[] types;
                    try
                    {
                        types = asm.GetTypes();
                    }
                    catch (System.Reflection.ReflectionTypeLoadException ex)
                    {
                        types = ex.Types;
                    }
                    catch
                    {
                        continue;
                    }

                    if (types == null)
                        continue;

                    for (int t = 0; t < types.Length; t++)
                    {
                        var type = types[t];
                        if (type != null && type.IsPublic)
                            RegisterType(type);
                    }
                }

                s_AllTypesInitialized = true;
            }
        }

        private static void RegisterType(Type type)
        {
            if (!string.IsNullOrEmpty(type.FullName) && !s_FullNameMap.ContainsKey(type.FullName))
                s_FullNameMap[type.FullName] = type;

            if (!s_ShortNameMap.TryGetValue(type.Name, out var list))
            {
                list = new List<Type>(2);
                s_ShortNameMap[type.Name] = list;
            }

            if (!list.Contains(type))
                list.Add(type);
        }

        private static Type PickPreferred(List<Type> candidates)
        {
            Type best = candidates[0];
            int bestScore = ScoreNamespace(best.Namespace);
            for (int i = 1; i < candidates.Count; i++)
            {
                int score = ScoreNamespace(candidates[i].Namespace);
                if (score > bestScore)
                {
                    best = candidates[i];
                    bestScore = score;
                }
            }

            return best;
        }

        private static int ScoreNamespace(string ns)
        {
            if (string.IsNullOrEmpty(ns))
                return 5;
            for (int i = 0; i < s_PreferredComponentNamespaces.Length; i++)
            {
                if (string.Equals(ns, s_PreferredComponentNamespaces[i], StringComparison.Ordinal))
                    return 100 - i;
            }

            return 1;
        }
    }
}
