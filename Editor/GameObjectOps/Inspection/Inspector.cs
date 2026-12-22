using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace GameObjectOps
{
    public sealed class InspectOptions
    {
        public int MaxDepth { get; set; } = 4;
        public bool IncludeProperties { get; set; }
        public string ComponentFilter { get; set; }
        public int MaxPropertiesPerComponent { get; set; } = 64;
    }

    public sealed class InspectedNode
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public string GlobalId { get; set; }
        public bool ActiveSelf { get; set; }
        public string Tag { get; set; }
        public string Layer { get; set; }
        public List<InspectedComponent> Components { get; set; } = new List<InspectedComponent>();
        public int ChildCount { get; set; }
        public List<InspectedNode> Children { get; set; } = new List<InspectedNode>();
    }

    public sealed class InspectedComponent
    {
        public string Type { get; set; }
        public Dictionary<string, object> Properties { get; set; }
    }

    public static class Inspector
    {
        public static object Export(TargetUri uri, InspectOptions options = null)
        {
            options = options ?? new InspectOptions();
            var resolved = ObjectResolver.Resolve(uri);

            if (resolved.Target is Component singleComp && !string.IsNullOrEmpty(uri.ComponentSpec))
                return ExportComponent(singleComp, includeProps: true, options.MaxPropertiesPerComponent);

            if (resolved.GameObject != null)
                return ExportNode(resolved.GameObject, 0, options);

            if (resolved.Target != null)
                return ExportSerializedObject(resolved.Target, options.MaxPropertiesPerComponent);

            // Scene root listing when uri == scene:/
            var scenes = ObjectResolver.CollectCandidateScenes(uri.SceneName, includeDontDestroyOnLoad: uri.Kind == TargetKind.Play);
            var roots = new List<InspectedNode>();
            for (int s = 0; s < scenes.Count; s++)
            {
                var sceneRoots = scenes[s].GetRootGameObjects();
                for (int r = 0; r < sceneRoots.Length; r++)
                    roots.Add(ExportNode(sceneRoots[r], 0, options));
            }

            return roots;
        }

        public static InspectedNode ExportNode(GameObject go, int depth, InspectOptions options)
        {
            var gid = GlobalObjectId.GetGlobalObjectIdSlow(go).ToString();
            var node = new InspectedNode
            {
                Name = go.name,
                Path = ObjectResolver.GetHierarchyPath(go.transform),
                GlobalId = gid,
                ActiveSelf = go.activeSelf,
                Tag = go.tag,
                Layer = LayerMask.LayerToName(go.layer),
                ChildCount = go.transform.childCount
            };

            var comps = go.GetComponents<Component>();
            for (int i = 0; i < comps.Length; i++)
            {
                var c = comps[i];
                if (c == null)
                {
                    node.Components.Add(new InspectedComponent { Type = "<MissingScript>" });
                    continue;
                }

                if (!string.IsNullOrEmpty(options.ComponentFilter)
                    && c.GetType().Name.IndexOf(options.ComponentFilter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                node.Components.Add(ExportComponent(c, options.IncludeProperties, options.MaxPropertiesPerComponent));
            }

            if (depth < options.MaxDepth)
            {
                for (int i = 0; i < go.transform.childCount; i++)
                    node.Children.Add(ExportNode(go.transform.GetChild(i).gameObject, depth + 1, options));
            }

            return node;
        }

        public static InspectedComponent ExportComponent(Component comp, bool includeProps, int maxProps)
        {
            var model = new InspectedComponent { Type = comp.GetType().FullName };
            if (includeProps)
                model.Properties = ExportSerializedObject(comp, maxProps);
            return model;
        }

        public static Dictionary<string, object> ExportSerializedObject(UnityEngine.Object obj, int maxProps = 64)
        {
            var dict = new Dictionary<string, object>(StringComparer.Ordinal);
            var so = new SerializedObject(obj);
            var iter = so.GetIterator();
            bool enterChildren = true;
            int count = 0;

            while (iter.NextVisible(enterChildren) && count < maxProps)
            {
                enterChildren = false;
                if (iter.propertyPath == "m_Script")
                    continue;
                dict[iter.propertyPath] = SerializedWriter.ReadSerializedPropertyValue(iter);
                count++;
            }

            return dict;
        }
    }
}
