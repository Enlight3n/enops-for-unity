using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace GameObjectOps
{
    public sealed class ReferenceBinder
    {
        private readonly struct PendingBinding
        {
            public readonly Object Target;
            public readonly string PropertyName;
            public readonly SymbolicRef Symbol;

            public PendingBinding(Object target, string propertyName, SymbolicRef symbol)
            {
                Target = target;
                PropertyName = propertyName;
                Symbol = symbol;
            }
        }

        private readonly Dictionary<string, GameObject> m_SymbolMap =
            new Dictionary<string, GameObject>(StringComparer.Ordinal);

        private readonly List<PendingBinding> m_Pending = new List<PendingBinding>();

        public void RegisterNode(string id, GameObject go)
        {
            if (string.IsNullOrWhiteSpace(id) || go == null)
                return;

            if (m_SymbolMap.ContainsKey(id))
                throw new InvalidOperationException($"Duplicate node id '${id}' in XML document.");

            m_SymbolMap[id] = go;
        }

        public void Enqueue(Object target, string propertyName, SymbolicRef symbol)
        {
            m_Pending.Add(new PendingBinding(target, propertyName, symbol));
        }

        public void ResolveAll()
        {
            for (int i = 0; i < m_Pending.Count; i++)
            {
                var item = m_Pending[i];
                if (!m_SymbolMap.TryGetValue(item.Symbol.Id, out var refGo) || refGo == null)
                    throw new KeyNotFoundException($"Unresolved symbolic reference '${item.Symbol.Id}' for '{item.Target.name}.{item.PropertyName}'.");

                Object valueObj = string.IsNullOrEmpty(item.Symbol.ComponentSpec)
                    ? (Object)refGo
                    : ObjectResolver.ResolveComponentOnGameObject(refGo, item.Symbol.ComponentSpec);

                AssignDirectObject(item.Target, item.PropertyName, valueObj);
            }
        }

        private static void AssignDirectObject(Object target, string propertyName, Object valueObj)
        {
            var so = new SerializedObject(target);
            so.Update();
            var prop = SerializedWriter.FindSerializedPropertyFlexible(so, propertyName);
            if (prop != null && prop.propertyType == SerializedPropertyType.ObjectReference)
            {
                if (valueObj is GameObject go && prop.type.StartsWith("PPtr<$", StringComparison.Ordinal))
                {
                    var expectedType = prop.type.Substring(6, prop.type.Length - 7);
                    if (!string.Equals(expectedType, "GameObject", StringComparison.Ordinal))
                    {
                        var compType = TypeCacheRegistry.ResolveComponentType(expectedType);
                        if (compType != null)
                        {
                            var comp = go.GetComponent(compType);
                            if (comp != null)
                                valueObj = comp;
                        }
                    }
                }

                prop.objectReferenceValue = valueObj;
                so.ApplyModifiedProperties();
                EditorUtility.SetDirty(target);
                return;
            }

            throw new KeyNotFoundException(
                $"ObjectReference property '{propertyName}' not found on {target.GetType().Name} while binding symbol.");
        }
    }
}
