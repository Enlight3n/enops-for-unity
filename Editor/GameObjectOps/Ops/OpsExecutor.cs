using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace GameObjectOps
{
    internal static class OpsExecutor
    {
        public static List<string> Execute(OpsDocument doc, IHierarchyHost host, GameObject contextRoot)
        {
            return Execute(doc, host, contextRoot, out _);
        }

        public static List<string> Execute(OpsDocument doc, IHierarchyHost host, GameObject contextRoot, out GameObject firstCreatedRoot)
        {
            var steps = new List<string>();
            var binder = new ReferenceBinder();
            firstCreatedRoot = null;

            if (doc.Mode == OpsDocumentMode.Create)
            {
                if (doc.CreateNodes.Count == 0 && contextRoot != null && !string.IsNullOrEmpty(doc.BasePrefab))
                {
                    firstCreatedRoot = contextRoot;
                    steps.Add($"Create Variant '{contextRoot.name}' from '{doc.BasePrefab}'");
                }

                for (int i = 0; i < doc.CreateNodes.Count; i++)
                {
                    var spec = doc.CreateNodes[i];
                    GameObject targetNode;
                    bool populatePrefabRoot = i == 0 && contextRoot != null && host is PrefabAssetHost
                                              && !spec.IsPrefabUse && string.IsNullOrEmpty(spec.Primitive)
                                              && (!string.IsNullOrEmpty(doc.BasePrefab)
                                                  || (contextRoot.transform.childCount == 0 && contextRoot.GetComponents<Component>().Length == 1));
                    if (populatePrefabRoot)
                    {
                        // Populate newly created PrefabAssetHost root (or Prefab Variant root) directly.
                        targetNode = contextRoot;
                        if (!string.IsNullOrWhiteSpace(spec.Name))
                            targetNode.name = spec.Name;
                        ConfigureNode(targetNode, null, spec, host, binder);
                    }
                    else
                    {
                        targetNode = BuildNodeTree(spec, contextRoot, host, binder);
                    }

                    if (firstCreatedRoot == null)
                        firstCreatedRoot = targetNode;
                    steps.Add($"Create '{targetNode.name}'");
                }
            }
            else
            {
                if (contextRoot == null && !TryGetHostScene(host, out _))
                    throw new InvalidOperationException("<Patch> requires a resolved root GameObject target.");

                for (int i = 0; i < doc.PatchOps.Count; i++)
                {
                    var op = doc.PatchOps[i];
                    ExecutePatchOp(op, contextRoot, host, binder);
                    steps.Add($"{op.Kind} '{op.Target}'");
                }
            }

            binder.ResolveAll();
            return steps;
        }

        private static GameObject BuildNodeTree(
            OpsNodeSpec spec,
            GameObject parent,
            IHierarchyHost host,
            ReferenceBinder binder)
        {
            GameObject go;
            if (spec.IsPrefabUse)
            {
                ObjectResolver.EnsureAssetFreshOnDemand(spec.PrefabPath);
                var prefabAsset = AssetDatabase.LoadAssetAtPath<GameObject>(spec.PrefabPath);
                if (prefabAsset == null)
                    throw new KeyNotFoundException($"Nested prefab asset not found at '{spec.PrefabPath}'.");

                go = (GameObject)PrefabUtility.InstantiatePrefab(prefabAsset, parent != null ? parent.transform : null);
                if (host.SupportsRollback && !(host is PrefabAssetHost))
                    Undo.RegisterCreatedObjectUndo(go, $"Instantiate {prefabAsset.name}");
                if (!string.IsNullOrWhiteSpace(spec.Name))
                    go.name = spec.Name;
            }
            else if (!string.IsNullOrWhiteSpace(spec.FromTemplate))
            {
                go = CloneFromTemplate(spec.FromTemplate, parent, host);
                if (!string.IsNullOrWhiteSpace(spec.Name))
                    go.name = spec.Name;
            }
            else
            {
                PrimitiveType? prim = ParseOptionalPrimitive(spec.Primitive);
                var nodeName = !string.IsNullOrWhiteSpace(spec.Name)
                    ? spec.Name
                    : (prim.HasValue ? prim.Value.ToString() : "GameObject");
                go = host.CreateChild(parent, nodeName, prim);
            }

            ConfigureNode(go, parent, spec, host, binder);
            return go;
        }

        private static void ConfigureNode(
            GameObject go,
            GameObject parent,
            OpsNodeSpec spec,
            IHierarchyHost host,
            ReferenceBinder binder)
        {
            binder.RegisterNode(spec.Id, go);

            bool shouldBeUi = IsUiContext(parent, spec);
            if (shouldBeUi && !(go.transform is RectTransform))
                host.AddComponent(go, typeof(RectTransform));

            if (spec.Active.HasValue)
            {
                host.RecordMutation(go, "Set Active");
                go.SetActive(spec.Active.Value);
            }

            if (!string.IsNullOrWhiteSpace(spec.Tag))
            {
                host.RecordMutation(go, "Set Tag");
                go.tag = spec.Tag;
            }

            if (!string.IsNullOrWhiteSpace(spec.Layer))
            {
                host.RecordMutation(go, "Set Layer");
                int layer = int.TryParse(spec.Layer, out var layerIdx) ? layerIdx : LayerMask.NameToLayer(spec.Layer);
                if (layer < 0)
                    throw new ArgumentException($"Unknown Unity layer '{spec.Layer}'.");
                go.layer = layer;
            }

            ApplyTransformAttributes(go, spec, host);

            for (int c = 0; c < spec.Components.Count; c++)
                ApplyOrAddComponent(go, spec.Components[c], host, binder);

            for (int k = 0; k < spec.Children.Count; k++)
                BuildNodeTree(spec.Children[k], go, host, binder);
        }

        private static void ExecutePatchOp(
            OpsPatchOp op,
            GameObject contextRoot,
            IHierarchyHost host,
            ReferenceBinder binder)
        {
            SplitTargetAndComponent(op.Target, out var nodeRelPath, out var compSpec);
            bool isSceneHost = TryGetHostScene(host, out var hostScene);

            if (op.Kind == PatchOpKind.Add && contextRoot == null && isSceneHost
                && (string.IsNullOrEmpty(nodeRelPath) || nodeRelPath == "." || nodeRelPath == "/"))
            {
                if (op.AddedComponents.Count > 0)
                    throw new InvalidOperationException("Cannot add Component directly to scene root '/'.");
                for (int n = 0; n < op.AddedNodes.Count; n++)
                    BuildNodeTree(op.AddedNodes[n], null, host, binder);
                return;
            }

            var targetGo = ResolvePatchNode(contextRoot, isSceneHost, hostScene, nodeRelPath);
            if (targetGo == null)
                throw new KeyNotFoundException($"Patch target node '{nodeRelPath}' not found under '{(contextRoot != null ? contextRoot.name : "/")}'.");

            switch (op.Kind)
            {
                case PatchOpKind.Add:
                    for (int c = 0; c < op.AddedComponents.Count; c++)
                        ApplyOrAddComponent(targetGo, op.AddedComponents[c], host, binder);
                    for (int n = 0; n < op.AddedNodes.Count; n++)
                        BuildNodeTree(op.AddedNodes[n], targetGo, host, binder);
                    break;

                case PatchOpKind.Set:
                    if (!string.IsNullOrEmpty(compSpec))
                    {
                        var comp = ObjectResolver.ResolveComponentOnGameObject(targetGo, compSpec);
                        host.RecordMutation(comp, $"Patch {comp.GetType().Name}");
                        AssignProperties(comp, op.Properties, binder);
                    }
                    else
                    {
                        ApplyGameObjectProperties(targetGo, op.Properties, host, binder);
                    }
                    break;

                case PatchOpKind.Remove:
                    if (!string.IsNullOrEmpty(compSpec))
                    {
                        var comp = ObjectResolver.ResolveComponentOnGameObject(targetGo, compSpec);
                        host.DestroyObject(comp);
                    }
                    else
                    {
                        if (ReferenceEquals(targetGo, contextRoot) && (host is PrefabAssetHost || host is StageHost))
                            throw new InvalidOperationException("Cannot <Remove> the Prefab root GameObject itself inside <Patch>.");
                        host.DestroyObject(targetGo);
                    }
                    break;

                case PatchOpKind.Move:
                    if (isSceneHost && op.NewParent == "/")
                    {
                        host.SetParent(targetGo.transform, null, op.SiblingIndex);
                    }
                    else
                    {
                        var newParentGo = ResolvePatchNode(contextRoot, isSceneHost, hostScene, op.NewParent);
                        if (newParentGo == null)
                            throw new KeyNotFoundException($"Move destination parent '{op.NewParent}' not found.");
                        host.SetParent(targetGo.transform, newParentGo.transform, op.SiblingIndex);
                    }
                    break;

                case PatchOpKind.Rename:
                    host.RecordMutation(targetGo, "Rename GameObject");
                    targetGo.name = op.NewName;
                    break;
            }
        }

        private static bool TryGetHostScene(IHierarchyHost host, out UnityEngine.SceneManagement.Scene scene)
        {
            if (host is LiveSceneHost live)
            {
                scene = live.TargetScene;
                return true;
            }

            if (host is PlayHost play)
            {
                scene = play.TargetScene;
                return true;
            }

            scene = default;
            return false;
        }

        private static GameObject ResolvePatchNode(
            GameObject contextRoot,
            bool isSceneHost,
            UnityEngine.SceneManagement.Scene hostScene,
            string nodePath)
        {
            if (contextRoot != null && (string.IsNullOrEmpty(nodePath) || !nodePath.StartsWith("/", StringComparison.Ordinal)))
                return ObjectResolver.ResolveFromRoot(contextRoot, nodePath, allowMatchRootName: true);

            if (isSceneHost)
                return ObjectResolver.ResolveInScene(hostScene, nodePath);

            return ObjectResolver.ResolveFromRoot(contextRoot, nodePath, allowMatchRootName: true);
        }

        private static void ApplyOrAddComponent(
            GameObject go,
            OpsComponentSpec spec,
            IHierarchyHost host,
            ReferenceBinder binder)
        {
            var compType = TypeCacheRegistry.ResolveComponentType(spec.TypeName);
            if (compType == null)
                throw new KeyNotFoundException($"Component type '{spec.TypeName}' could not be resolved.");

            Component comp;
            if (compType == typeof(Transform) || compType == typeof(RectTransform))
            {
                comp = go.GetComponent(compType) ?? host.AddComponent(go, compType);
                if (comp == null)
                    throw new InvalidOperationException($"Failed to attach component '{compType.FullName}' to '{go.name}'.");
                ApplyTransformComponentSugar(go, comp, spec.Properties, host, binder);
                if (spec.NestedFields.Count > 0)
                    AssignNestedFields(comp, spec.NestedFields, binder);
                return;
            }
            else
            {
                comp = host.AddComponent(go, compType);
            }

            if (comp == null)
                throw new InvalidOperationException($"Failed to attach component '{compType.FullName}' to '{go.name}'.");

            AssignProperties(comp, spec.Properties, binder);
            if (spec.NestedFields.Count > 0)
                AssignNestedFields(comp, spec.NestedFields, binder);
        }

        private static void AssignNestedFields(Object target, List<OpsNestedElement> nestedFields, ReferenceBinder binder)
        {
            var so = new SerializedObject(target);
            so.Update();
            for (int i = 0; i < nestedFields.Count; i++)
            {
                var field = nestedFields[i];
                var prop = SerializedWriter.FindSerializedPropertyFlexible(so, field.Name);
                if (prop == null)
                    throw new KeyNotFoundException($"Nested SerializedProperty '{field.Name}' not found on {target.GetType().Name}.");
                ApplyNestedProperty(target, prop, field, binder);
            }

            so.ApplyModifiedProperties();
            EditorUtility.SetDirty(target);
        }

        private static void ApplyNestedProperty(Object target, SerializedProperty prop, OpsNestedElement elem, ReferenceBinder binder)
        {
            if (prop.isArray && prop.propertyType != SerializedPropertyType.String)
            {
                prop.arraySize = elem.Children.Count;
                for (int i = 0; i < elem.Children.Count; i++)
                {
                    var childElem = elem.Children[i];
                    var arrItem = prop.GetArrayElementAtIndex(i);
                    ApplyNestedProperty(target, arrItem, childElem, binder);
                }

                return;
            }

            if (prop.propertyType == SerializedPropertyType.ManagedReference)
            {
                string refTypeAttr = null;
                if (!elem.Attributes.TryGetValue("refType", out refTypeAttr))
                    elem.Attributes.TryGetValue("type", out refTypeAttr);

                if (refTypeAttr == null && elem.Children.Count == 0 && elem.Attributes.Count <= 1)
                {
                    if (elem.Attributes.TryGetValue("value", out var vAttr))
                        refTypeAttr = vAttr;
                    else if (!string.IsNullOrWhiteSpace(elem.TextValue))
                        refTypeAttr = elem.TextValue;
                }

                if (refTypeAttr != null)
                {
                    var trimmedRef = refTypeAttr.Trim();
                    if (trimmedRef.Length == 0 || string.Equals(trimmedRef, "null", StringComparison.OrdinalIgnoreCase))
                    {
                        prop.managedReferenceValue = null;
                        return;
                    }

                    var typeName = trimmedRef.StartsWith("type:", StringComparison.OrdinalIgnoreCase)
                        ? trimmedRef.Substring(5).Trim()
                        : trimmedRef;
                    var subType = TypeCacheRegistry.ResolveType(typeName);
                    if (subType == null)
                        throw new KeyNotFoundException($"ManagedReference subtype '{typeName}' not found.");
                    prop.managedReferenceValue = Activator.CreateInstance(subType);
                    prop.serializedObject.ApplyModifiedPropertiesWithoutUndo();
                    prop.serializedObject.Update();
                }

                foreach (var kv in elem.Attributes)
                {
                    if (string.Equals(kv.Key, "refType", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kv.Key, "type", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var sub = SerializedWriter.FindPropertyRelativeFlexible(prop, kv.Key);
                    if (sub == null)
                        throw new KeyNotFoundException($"ManagedReference property '{kv.Key}' not found under '{prop.propertyPath}'.");
                    if (ValueParser.IsSymbolicRef(kv.Value, out var sym))
                        binder.Enqueue(target, sub.propertyPath, sym);
                    else
                        SerializedWriter.AssignSerializedProperty(sub, kv.Value);
                }

                for (int i = 0; i < elem.Children.Count; i++)
                {
                    var child = elem.Children[i];
                    var sub = SerializedWriter.FindPropertyRelativeFlexible(prop, child.Name);
                    if (sub == null)
                        throw new KeyNotFoundException($"ManagedReference child '{child.Name}' not found under '{prop.propertyPath}'.");
                    ApplyNestedProperty(target, sub, child, binder);
                }

                return;
            }

            if (prop.propertyType != SerializedPropertyType.Generic)
            {
                string rawVal = null;
                if (elem.Attributes.TryGetValue("value", out var attrVal))
                    rawVal = attrVal;
                else if (!string.IsNullOrEmpty(elem.TextValue))
                    rawVal = elem.TextValue;

                if (rawVal != null)
                {
                    if (ValueParser.IsSymbolicRef(rawVal, out var sym))
                        binder.Enqueue(target, prop.propertyPath, sym);
                    else
                        SerializedWriter.AssignSerializedProperty(prop, rawVal);
                }

                return;
            }

            foreach (var kv in elem.Attributes)
            {
                var sub = SerializedWriter.FindPropertyRelativeFlexible(prop, kv.Key);
                if (sub == null)
                    throw new KeyNotFoundException($"Nested property '{kv.Key}' not found under '{prop.propertyPath}' on {target.GetType().Name}.");

                if (ValueParser.IsSymbolicRef(kv.Value, out var sym))
                    binder.Enqueue(target, sub.propertyPath, sym);
                else
                    SerializedWriter.AssignSerializedProperty(sub, kv.Value);
            }

            for (int i = 0; i < elem.Children.Count; i++)
            {
                var child = elem.Children[i];
                var sub = SerializedWriter.FindPropertyRelativeFlexible(prop, child.Name);
                if (sub == null)
                    throw new KeyNotFoundException($"Nested child property '{child.Name}' not found under '{prop.propertyPath}' on {target.GetType().Name}.");
                ApplyNestedProperty(target, sub, child, binder);
            }
        }

        private static void AssignProperties(
            Object target,
            Dictionary<string, string> properties,
            ReferenceBinder binder)
        {
            if (properties == null || properties.Count == 0)
                return;

            List<KeyValuePair<string, string>> directPairs = null;
            bool hasSymbolic = false;

            foreach (var kv in properties)
            {
                if (ValueParser.IsSymbolicRef(kv.Value, out var sym))
                {
                    hasSymbolic = true;
                    binder.Enqueue(target, kv.Key, sym);
                }
                else if (hasSymbolic)
                {
                    directPairs?.Add(kv);
                }
            }

            if (!hasSymbolic)
            {
                SerializedWriter.SetMany(target, properties);
                return;
            }

            directPairs = new List<KeyValuePair<string, string>>(properties.Count);
            foreach (var kv in properties)
            {
                if (!ValueParser.IsSymbolicRef(kv.Value, out _))
                    directPairs.Add(kv);
            }

            if (directPairs.Count > 0)
                SerializedWriter.SetMany(target, directPairs);
        }

        internal static void ApplyGameObjectKeyValues(GameObject go, Dictionary<string, string> props, IHierarchyHost host)
        {
            ApplyGameObjectProperties(go, props, host, new ReferenceBinder());
        }

        private static void ApplyGameObjectProperties(
            GameObject go,
            Dictionary<string, string> props,
            IHierarchyHost host,
            ReferenceBinder binder)
        {
            var nodeSpec = new OpsNodeSpec();
            foreach (var kv in props)
            {
                switch (kv.Key.ToLowerInvariant())
                {
                    case "name":
                        host.RecordMutation(go, "Rename");
                        go.name = kv.Value;
                        break;
                    case "active":
                        host.RecordMutation(go, "Set Active");
                        go.SetActive(bool.Parse(kv.Value));
                        break;
                    case "tag":
                        host.RecordMutation(go, "Set Tag");
                        go.tag = kv.Value;
                        break;
                    case "layer":
                        host.RecordMutation(go, "Set Layer");
                        go.layer = int.TryParse(kv.Value, out var l) ? l : LayerMask.NameToLayer(kv.Value);
                        break;
                    case "pos":
                        nodeSpec.Pos = kv.Value;
                        break;
                    case "rot":
                    case "euler":
                        nodeSpec.Rot = kv.Value;
                        break;
                    case "scale":
                        nodeSpec.Scale = kv.Value;
                        break;
                    case "anchor":
                    case "preset":
                        nodeSpec.Anchor = kv.Value;
                        break;
                    case "size":
                        nodeSpec.Size = kv.Value;
                        break;
                    case "width":
                        nodeSpec.Width = kv.Value;
                        break;
                    case "height":
                        nodeSpec.Height = kv.Value;
                        break;
                    case "padding":
                        nodeSpec.Padding = kv.Value;
                        break;
                    case "pivot":
                        nodeSpec.Pivot = kv.Value;
                        break;
                    default:
                        if (ValueParser.IsSymbolicRef(kv.Value, out var sym))
                            binder.Enqueue(go, kv.Key, sym);
                        else
                            SerializedWriter.Set(go, kv.Key, kv.Value);
                        break;
                }
            }

            ApplyTransformAttributes(go, nodeSpec, host);
        }

        private static void ApplyTransformComponentSugar(
            GameObject go,
            Component comp,
            Dictionary<string, string> props,
            IHierarchyHost host,
            ReferenceBinder binder)
        {
            var sugar = new OpsNodeSpec();
            var rawRemainder = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var kv in props)
            {
                switch (kv.Key.ToLowerInvariant())
                {
                    case "pos": sugar.Pos = kv.Value; break;
                    case "rot":
                    case "euler": sugar.Rot = kv.Value; break;
                    case "scale": sugar.Scale = kv.Value; break;
                    case "anchor":
                    case "preset":
                    case "anchors": sugar.Anchor = kv.Value; break;
                    case "size": sugar.Size = kv.Value; break;
                    case "width": sugar.Width = kv.Value; break;
                    case "height": sugar.Height = kv.Value; break;
                    case "padding": sugar.Padding = kv.Value; break;
                    case "pivot": sugar.Pivot = kv.Value; break;
                    default: rawRemainder[kv.Key] = kv.Value; break;
                }
            }

            ApplyTransformAttributes(go, sugar, host);
            if (rawRemainder.Count > 0)
                AssignProperties(comp, rawRemainder, binder);
        }

        private static void ApplyTransformAttributes(GameObject go, OpsNodeSpec spec, IHierarchyHost host)
        {
            var tr = go.transform;
            var rt = tr as RectTransform;

            if (rt != null)
            {
                if (!string.IsNullOrEmpty(spec.Anchor) || !string.IsNullOrEmpty(spec.Size)
                    || !string.IsNullOrEmpty(spec.Width) || !string.IsNullOrEmpty(spec.Height)
                    || !string.IsNullOrEmpty(spec.Padding) || !string.IsNullOrEmpty(spec.Pivot)
                    || !string.IsNullOrEmpty(spec.Pos))
                {
                    host.RecordMutation(rt, "Configure RectTransform");
                }

                if (!string.IsNullOrEmpty(spec.Anchor))
                    ApplyAnchorPreset(rt, spec.Anchor);

                if (!string.IsNullOrEmpty(spec.Pivot) && ValueParser.TryParseFloats(spec.Pivot, 2, out var pv))
                    rt.pivot = new Vector2(pv[0], pv[1]);

                if (!string.IsNullOrEmpty(spec.Pos))
                {
                    if (ValueParser.TryParseFloats(spec.Pos, 2, out var p2))
                        rt.anchoredPosition = new Vector2(p2[0], p2[1]);
                    else if (ValueParser.TryParseFloats(spec.Pos, 3, out var p3))
                        rt.anchoredPosition3D = new Vector3(p3[0], p3[1], p3[2]);
                }

                if (!string.IsNullOrEmpty(spec.Size) && ValueParser.TryParseFloats(spec.Size, 2, out var sz))
                    rt.sizeDelta = new Vector2(sz[0], sz[1]);

                if (!string.IsNullOrEmpty(spec.Width) && float.TryParse(spec.Width, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var w))
                    rt.sizeDelta = new Vector2(w, rt.sizeDelta.y);

                if (!string.IsNullOrEmpty(spec.Height) && float.TryParse(spec.Height, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var h))
                    rt.sizeDelta = new Vector2(rt.sizeDelta.x, h);

                if (!string.IsNullOrEmpty(spec.Padding))
                {
                    if (ValueParser.TryParseFloats(spec.Padding, 4, out var pad4))
                    {
                        rt.offsetMin = new Vector2(pad4[0], pad4[1]);
                        rt.offsetMax = new Vector2(-pad4[2], -pad4[3]);
                    }
                    else if (ValueParser.TryParseFloats(spec.Padding, 2, out var pad2))
                    {
                        rt.offsetMin = new Vector2(pad2[0], pad2[1]);
                        rt.offsetMax = new Vector2(-pad2[0], -pad2[1]);
                    }
                    else if (float.TryParse(spec.Padding, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pad1))
                    {
                        rt.offsetMin = new Vector2(pad1, pad1);
                        rt.offsetMax = new Vector2(-pad1, -pad1);
                    }
                }
            }
            else if (!string.IsNullOrEmpty(spec.Pos))
            {
                host.RecordMutation(tr, "Set LocalPosition");
                if (!ValueParser.TryParse(typeof(Vector3), spec.Pos, out var posObj, out var err))
                    throw new FormatException(err);
                tr.localPosition = (Vector3)posObj;
            }

            if (!string.IsNullOrEmpty(spec.Rot))
            {
                host.RecordMutation(tr, "Set LocalRotation");
                if (!ValueParser.TryParse(typeof(Quaternion), spec.Rot, out var rotObj, out var err))
                    throw new FormatException(err);
                tr.localRotation = (Quaternion)rotObj;
            }

            if (!string.IsNullOrEmpty(spec.Scale))
            {
                host.RecordMutation(tr, "Set LocalScale");
                if (!ValueParser.TryParse(typeof(Vector3), spec.Scale, out var scaleObj, out var err))
                    throw new FormatException(err);
                tr.localScale = (Vector3)scaleObj;
            }
        }

        private static void ApplyAnchorPreset(RectTransform rt, string preset)
        {
            switch (preset.Trim().ToLowerInvariant())
            {
                case "stretch":
                case "full":
                    rt.anchorMin = Vector2.zero;
                    rt.anchorMax = Vector2.one;
                    rt.offsetMin = Vector2.zero;
                    rt.offsetMax = Vector2.zero;
                    break;
                case "center":
                    rt.anchorMin = new Vector2(0.5f, 0.5f);
                    rt.anchorMax = new Vector2(0.5f, 0.5f);
                    break;
                case "top":
                    rt.anchorMin = new Vector2(0.5f, 1f);
                    rt.anchorMax = new Vector2(0.5f, 1f);
                    break;
                case "bottom":
                    rt.anchorMin = new Vector2(0.5f, 0f);
                    rt.anchorMax = new Vector2(0.5f, 0f);
                    break;
                case "left":
                    rt.anchorMin = new Vector2(0f, 0.5f);
                    rt.anchorMax = new Vector2(0f, 0.5f);
                    break;
                case "right":
                    rt.anchorMin = new Vector2(1f, 0.5f);
                    rt.anchorMax = new Vector2(1f, 0.5f);
                    break;
                case "top-left":
                    rt.anchorMin = new Vector2(0f, 1f);
                    rt.anchorMax = new Vector2(0f, 1f);
                    break;
                case "top-right":
                    rt.anchorMin = new Vector2(1f, 1f);
                    rt.anchorMax = new Vector2(1f, 1f);
                    break;
                case "bottom-left":
                    rt.anchorMin = new Vector2(0f, 0f);
                    rt.anchorMax = new Vector2(0f, 0f);
                    break;
                case "bottom-right":
                    rt.anchorMin = new Vector2(1f, 0f);
                    rt.anchorMax = new Vector2(1f, 0f);
                    break;
                case "top-stretch":
                    rt.anchorMin = new Vector2(0f, 1f);
                    rt.anchorMax = new Vector2(1f, 1f);
                    break;
                case "bottom-stretch":
                    rt.anchorMin = new Vector2(0f, 0f);
                    rt.anchorMax = new Vector2(1f, 0f);
                    break;
                case "left-stretch":
                    rt.anchorMin = new Vector2(0f, 0f);
                    rt.anchorMax = new Vector2(0f, 1f);
                    break;
                case "right-stretch":
                    rt.anchorMin = new Vector2(1f, 0f);
                    rt.anchorMax = new Vector2(1f, 1f);
                    break;
                case "h-stretch":
                    rt.anchorMin = new Vector2(0f, 0.5f);
                    rt.anchorMax = new Vector2(1f, 0.5f);
                    break;
                case "v-stretch":
                    rt.anchorMin = new Vector2(0.5f, 0f);
                    rt.anchorMax = new Vector2(0.5f, 1f);
                    break;
                default:
                    if (ValueParser.TryParseFloats(preset, 4, out var a))
                    {
                        rt.anchorMin = new Vector2(a[0], a[1]);
                        rt.anchorMax = new Vector2(a[2], a[3]);
                    }
                    else
                    {
                        throw new FormatException($"Unknown anchor preset '{preset}'.");
                    }
                    break;
            }
        }

        private static bool IsUiContext(GameObject parent, OpsNodeSpec spec)
        {
            if (!string.IsNullOrEmpty(spec.Anchor) || !string.IsNullOrEmpty(spec.Size) || !string.IsNullOrEmpty(spec.Pivot))
                return true;
            if (parent != null && (parent.transform is RectTransform || parent.GetComponentInParent<Canvas>() != null))
                return true;

            for (int i = 0; i < spec.Components.Count; i++)
            {
                var t = TypeCacheRegistry.ResolveComponentType(spec.Components[i].TypeName);
                if (t != null && (t == typeof(Canvas) || t == typeof(RectTransform) || t.Namespace == "UnityEngine.UI"))
                    return true;
            }

            return false;
        }

        private static GameObject CloneFromTemplate(string fromSource, GameObject parent, IHierarchyHost host)
        {
            var resolved = ObjectResolver.Resolve(fromSource);
            var sourceGo = resolved.GameObject ?? throw new KeyNotFoundException($"Template '{fromSource}' did not resolve to a GameObject.");
            var clone = Object.Instantiate(sourceGo, parent != null ? parent.transform : null, worldPositionStays: false);
            if (PrefabUtility.IsPartOfPrefabInstance(clone))
                PrefabUtility.UnpackPrefabInstance(clone, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            if (host.SupportsRollback && !(host is PrefabAssetHost))
                Undo.RegisterCreatedObjectUndo(clone, $"Clone {sourceGo.name}");
            return clone;
        }

        private static PrimitiveType? ParseOptionalPrimitive(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            var cleaned = raw.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase) ? raw.Substring(8) : raw;
            if (Enum.TryParse<PrimitiveType>(cleaned, ignoreCase: true, out var pt))
                return pt;
            throw new FormatException($"Unknown PrimitiveType '{raw}'.");
        }

        private static void SplitTargetAndComponent(string raw, out string nodePath, out string compSpec)
        {
            var idx = raw.IndexOf('#');
            if (idx < 0)
            {
                nodePath = raw;
                compSpec = string.Empty;
            }
            else
            {
                nodePath = idx == 0 ? "." : raw.Substring(0, idx);
                compSpec = raw.Substring(idx + 1);
            }
        }
    }
}
