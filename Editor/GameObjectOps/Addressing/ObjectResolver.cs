using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace GameObjectOps
{
    public sealed class ResolvedTarget
    {
        public TargetUri Uri { get; }
        public TargetKind Kind { get; }
        public Object Target { get; }
        public GameObject GameObject { get; }
        public IHierarchyHost Host { get; }
        public string AssetPath { get; }

        public ResolvedTarget(
            TargetUri uri,
            TargetKind kind,
            Object target,
            GameObject gameObject,
            IHierarchyHost host,
            string assetPath = null)
        {
            Uri = uri;
            Kind = kind;
            Target = target;
            GameObject = gameObject;
            Host = host;
            AssetPath = assetPath ?? string.Empty;
        }
    }

    public static class ObjectResolver
    {
        private static readonly Dictionary<string, long> s_ImportedMtimeTicks =
            new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<string, string> s_SettingsMap =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["physics"] = "ProjectSettings/DynamicsManager.asset",
                ["dynamics"] = "ProjectSettings/DynamicsManager.asset",
                ["physics2d"] = "ProjectSettings/Physics2DSettings.asset",
                ["time"] = "ProjectSettings/TimeManager.asset",
                ["tags"] = "ProjectSettings/TagManager.asset",
                ["layers"] = "ProjectSettings/TagManager.asset",
                ["tagmanager"] = "ProjectSettings/TagManager.asset",
                ["quality"] = "ProjectSettings/QualitySettings.asset",
                ["graphics"] = "ProjectSettings/GraphicsSettings.asset",
                ["audio"] = "ProjectSettings/AudioManager.asset",
                ["editor"] = "ProjectSettings/EditorSettings.asset",
                ["player"] = "ProjectSettings/ProjectSettings.asset",
                ["input"] = "ProjectSettings/InputManager.asset",
                ["navmesh"] = "ProjectSettings/NavMeshAreas.asset",
                ["build"] = "ProjectSettings/EditorBuildSettings.asset"
            };

        public static ResolvedTarget Resolve(string uriText)
        {
            return Resolve(TargetUri.Parse(uriText));
        }

        public static ResolvedTarget Resolve(TargetUri uri)
        {
            if (uri.IsEmpty)
                throw new ArgumentException("TargetUri is empty.");

            switch (uri.Kind)
            {
                case TargetKind.Asset:
                    return ResolveAsset(uri, uri.Path);

                case TargetKind.Guid:
                {
                    var assetPath = AssetDatabase.GUIDToAssetPath(uri.Path);
                    if (string.IsNullOrEmpty(assetPath))
                        throw new KeyNotFoundException($"No asset found for GUID '{uri.Path}'.");
                    return ResolveAsset(uri, assetPath);
                }

                case TargetKind.GlobalId:
                    return ResolveGlobalId(uri);

                case TargetKind.Builtin:
                    return ResolveBuiltin(uri);

                case TargetKind.Importer:
                    return ResolveImporter(uri);

                case TargetKind.Settings:
                    return ResolveSettings(uri);

                case TargetKind.Stage:
                    return ResolveStage(uri);

                case TargetKind.Play:
                    return ResolveSceneLike(uri, isPlayModeHost: true);

                case TargetKind.Scene:
                    return ResolveSceneLike(uri, isPlayModeHost: false);

                default:
                    throw new NotSupportedException($"Unsupported TargetKind '{uri.Kind}'.");
            }
        }

        /// <summary>
        /// Ensures a single disk asset file is up to date in AssetDatabase if its disk mtime is newer than its meta or last seen import.
        /// Never scans directories or uses FileSystemWatcher.
        /// </summary>
        public static void EnsureAssetFreshOnDemand(string assetPath)
        {
            if (string.IsNullOrWhiteSpace(assetPath))
                return;

            var normalized = assetPath.Replace('\\', '/');
            if (!normalized.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
                && !normalized.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
                return;

            var projectRoot = Path.GetDirectoryName(Application.dataPath) ?? string.Empty;
            var fullPath = Path.GetFullPath(Path.Combine(projectRoot, normalized));
            if (!File.Exists(fullPath))
                return;

            var assetTicks = File.GetLastWriteTimeUtc(fullPath).Ticks;
            var metaPath = fullPath + ".meta";
            var needsImport = false;

            if (!File.Exists(metaPath))
            {
                needsImport = true;
            }
            else if (string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(normalized)))
            {
                needsImport = true;
            }
            else if (s_ImportedMtimeTicks.TryGetValue(normalized, out var lastTicks))
            {
                if (assetTicks > lastTicks)
                    needsImport = true;
            }
            else
            {
                var metaTicks = File.GetLastWriteTimeUtc(metaPath).Ticks;
                // If file was modified strictly after .meta was written (with 2s tolerance), reimport this single file.
                if (assetTicks - metaTicks > TimeSpan.FromSeconds(2).Ticks)
                    needsImport = true;
            }

            if (needsImport)
            {
                AssetDatabase.ImportAsset(normalized, ImportAssetOptions.Default);
            }

            s_ImportedMtimeTicks[normalized] = File.GetLastWriteTimeUtc(fullPath).Ticks;
        }

        private static ResolvedTarget ResolveAsset(TargetUri uri, string assetPath)
        {
            var normalized = assetPath.Replace('\\', '/');
            EnsureAssetFreshOnDemand(normalized);

            var mainObj = AssetDatabase.LoadMainAssetAtPath(normalized);
            if (mainObj == null)
                throw new KeyNotFoundException($"Asset not found at '{normalized}'.");

            if (mainObj is GameObject prefabRoot)
            {
                var host = new PrefabAssetHost(normalized);
                GameObject targetGo = prefabRoot;
                if (!string.IsNullOrEmpty(uri.SubPath))
                {
                    var childTransform = FindHierarchyChild(prefabRoot.transform, uri.SubPath);
                    if (childTransform == null)
                        throw new KeyNotFoundException($"Child '{uri.SubPath}' not found inside prefab '{normalized}'.");
                    targetGo = childTransform.gameObject;
                }

                Object finalTarget = string.IsNullOrEmpty(uri.ComponentSpec)
                    ? (Object)targetGo
                    : ResolveComponentOnGameObject(targetGo, uri.ComponentSpec);

                return new ResolvedTarget(uri, TargetKind.Asset, finalTarget, targetGo, host, normalized);
            }

            if (!string.IsNullOrEmpty(uri.SubPath))
            {
                var allSub = AssetDatabase.LoadAllAssetsAtPath(normalized);
                for (int i = 0; i < allSub.Length; i++)
                {
                    if (allSub[i] != null && string.Equals(allSub[i].name, uri.SubPath, StringComparison.OrdinalIgnoreCase))
                        return new ResolvedTarget(uri, TargetKind.Asset, allSub[i], null, null, normalized);
                }

                throw new KeyNotFoundException($"Sub-asset '{uri.SubPath}' not found in '{normalized}'.");
            }

            return new ResolvedTarget(uri, TargetKind.Asset, mainObj, null, null, normalized);
        }

        private static ResolvedTarget ResolveImporter(TargetUri uri)
        {
            var normalized = uri.Path.Replace('\\', '/');
            EnsureAssetFreshOnDemand(normalized);
            var importer = AssetImporter.GetAtPath(normalized);
            if (importer == null)
                throw new KeyNotFoundException($"AssetImporter not found for '{normalized}'.");
            return new ResolvedTarget(uri, TargetKind.Importer, importer, null, null, normalized);
        }

        private static ResolvedTarget ResolveSettings(TargetUri uri)
        {
            var key = uri.Path.Trim();
            string settingsPath;
            if (!s_SettingsMap.TryGetValue(key, out settingsPath))
            {
                settingsPath = key.StartsWith("ProjectSettings/", StringComparison.OrdinalIgnoreCase)
                    ? key
                    : $"ProjectSettings/{(key.EndsWith(".asset", StringComparison.OrdinalIgnoreCase) ? key : key + ".asset")}";
            }

            var assets = AssetDatabase.LoadAllAssetsAtPath(settingsPath);
            if (assets == null || assets.Length == 0 || assets[0] == null)
                throw new KeyNotFoundException($"ProjectSettings asset not found at '{settingsPath}'.");

            return new ResolvedTarget(uri, TargetKind.Settings, assets[0], null, null, settingsPath);
        }

        private static ResolvedTarget ResolveBuiltin(TargetUri uri)
        {
            var key = (uri.Path ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(key))
                throw new ArgumentException("builtin: resource name cannot be empty.");

            Object found = TryLoadBuiltinObject(key);
            if (found == null)
                throw new KeyNotFoundException($"Built-in Unity resource 'builtin:{key}' could not be resolved.");

            return new ResolvedTarget(uri, TargetKind.Builtin, found, found as GameObject, null);
        }

        private static Object TryLoadBuiltinObject(string key)
        {
            // 1. Primitive Meshes (Cube, Sphere, Capsule, Cylinder, Plane, Quad)
            if (Enum.TryParse<PrimitiveType>(key, ignoreCase: true, out var primType))
            {
                var mesh = Resources.GetBuiltinResource<Mesh>(primType + ".fbx");
                if (mesh != null)
                    return mesh;

                var temp = GameObject.CreatePrimitive(primType);
                temp.hideFlags = HideFlags.HideAndDontSave;
                try
                {
                    var mf = temp.GetComponent<MeshFilter>();
                    return mf != null ? mf.sharedMesh : null;
                }
                finally
                {
                    Object.DestroyImmediate(temp);
                }
            }

            // 2. Built-in UI Sprites (UISprite, Background, InputFieldBackground, Knob, Checkmark, DropdownArrow, UIMask)
            switch (key.ToLowerInvariant())
            {
                case "uisprite":
                case "background":
                case "inputfieldbackground":
                case "knob":
                case "checkmark":
                case "dropdownarrow":
                case "uimask":
                {
                    string canonical = key;
                    if (key.Equals("uisprite", StringComparison.OrdinalIgnoreCase)) canonical = "UISprite";
                    else if (key.Equals("background", StringComparison.OrdinalIgnoreCase)) canonical = "Background";
                    else if (key.Equals("inputfieldbackground", StringComparison.OrdinalIgnoreCase)) canonical = "InputFieldBackground";
                    else if (key.Equals("knob", StringComparison.OrdinalIgnoreCase)) canonical = "Knob";
                    else if (key.Equals("checkmark", StringComparison.OrdinalIgnoreCase)) canonical = "Checkmark";
                    else if (key.Equals("dropdownarrow", StringComparison.OrdinalIgnoreCase)) canonical = "DropdownArrow";
                    else if (key.Equals("uimask", StringComparison.OrdinalIgnoreCase)) canonical = "UIMask";

                    var sprite = AssetDatabase.GetBuiltinExtraResource<Sprite>($"UI/Skin/{canonical}.psd");
                    if (sprite != null)
                        return sprite;
                    break;
                }
            }

            // 3. Built-in Fonts (LegacyRuntime.ttf, Arial.ttf)
            if (key.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase))
            {
                var font = Resources.GetBuiltinResource<Font>(key)
                           ?? Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf")
                           ?? Resources.GetBuiltinResource<Font>("Arial.ttf");
                if (font != null)
                    return font;
            }

            // 4. Built-in Materials (Default-Material, Sprites-Default, Default-Particle, Default-Line, Default-UI, etc.)
            if (key.Equals("Default-UI", StringComparison.OrdinalIgnoreCase) || key.Equals("UI-Default", StringComparison.OrdinalIgnoreCase))
            {
                return Canvas.GetDefaultCanvasMaterial();
            }

            var matName = key.EndsWith(".mat", StringComparison.OrdinalIgnoreCase) ? key : key + ".mat";
            var mat = AssetDatabase.GetBuiltinExtraResource<Material>(matName);
            if (mat != null)
                return mat;

            if (key.Equals("Default-Material", StringComparison.OrdinalIgnoreCase)
                && UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline != null)
            {
                var rpMat = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline.defaultMaterial;
                if (rpMat != null)
                    return rpMat;
            }

            // 5. Fallback to Shader.Find
            return Shader.Find(key);
        }

        private static ResolvedTarget ResolveGlobalId(TargetUri uri)
        {
            if (!GlobalObjectId.TryParse(uri.Path, out var gid))
                throw new FormatException($"Invalid GlobalObjectId '{uri.Path}'.");

            var obj = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid);
            if (obj == null)
                throw new KeyNotFoundException($"Object for GlobalObjectId '{uri.Path}' could not be resolved.");

            var go = obj as GameObject ?? (obj as Component)?.gameObject;
            IHierarchyHost host = null;
            if (go != null)
            {
                var assetPath = AssetDatabase.GetAssetPath(go);
                if (!string.IsNullOrEmpty(assetPath))
                    host = new PrefabAssetHost(assetPath);
                else if (EditorApplication.isPlaying)
                    host = new PlayHost(go);
                else
                    host = new LiveSceneHost(go.scene, go);
            }

            return new ResolvedTarget(uri, TargetKind.GlobalId, obj, go, host, AssetDatabase.GetAssetPath(obj));
        }

        private static ResolvedTarget ResolveStage(TargetUri uri)
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage == null || stage.prefabContentsRoot == null)
                throw new InvalidOperationException("No PrefabStage is currently open in Unity Editor.");

            var root = stage.prefabContentsRoot;
            var targetGo = ResolveFromRoot(root, uri.Path, allowMatchRootName: true);
            if (targetGo == null)
                throw new KeyNotFoundException($"Node '{uri.Path}' not found in active PrefabStage '{stage.assetPath}'.");

            Object finalTarget = string.IsNullOrEmpty(uri.ComponentSpec)
                ? (Object)targetGo
                : ResolveComponentOnGameObject(targetGo, uri.ComponentSpec);

            return new ResolvedTarget(uri, TargetKind.Stage, finalTarget, targetGo, new StageHost(stage, targetGo), stage.assetPath);
        }

        private static ResolvedTarget ResolveSceneLike(TargetUri uri, bool isPlayModeHost)
        {
            var scenes = CollectCandidateScenes(uri.SceneName, isPlayModeHost);
            if (scenes.Count == 0)
                throw new KeyNotFoundException($"No loaded scene matched '{uri.SceneName}'.");

            var trimmedPath = string.IsNullOrEmpty(uri.Path) ? "/" : uri.Path;
            if (trimmedPath == "/")
            {
                var scene = scenes[0];
                IHierarchyHost rootHost = isPlayModeHost
                    ? (IHierarchyHost)new PlayHost(scene, null)
                    : new LiveSceneHost(scene, null);
                return new ResolvedTarget(uri, uri.Kind, null, null, rootHost);
            }

            var rel = trimmedPath.TrimStart('/');
            var slashIdx = rel.IndexOf('/');
            var rootSegment = slashIdx >= 0 ? rel.Substring(0, slashIdx) : rel;
            var childRemainder = slashIdx >= 0 ? rel.Substring(slashIdx + 1) : string.Empty;
            ParseIndexedSegment(rootSegment, out var rootName, out var rootIndex);

            var matches = new List<GameObject>();
            for (int s = 0; s < scenes.Count; s++)
            {
                var roots = scenes[s].GetRootGameObjects();
                int seenSameName = 0;
                for (int r = 0; r < roots.Length; r++)
                {
                    if (!string.Equals(roots[r].name, rootName, StringComparison.Ordinal))
                        continue;

                    if (rootIndex >= 0 && seenSameName != rootIndex)
                    {
                        seenSameName++;
                        continue;
                    }

                    seenSameName++;
                    if (string.IsNullOrEmpty(childRemainder))
                    {
                        matches.Add(roots[r]);
                    }
                    else
                    {
                        var child = FindHierarchyChild(roots[r].transform, childRemainder);
                        if (child != null)
                            matches.Add(child.gameObject);
                    }
                }
            }

            if (matches.Count == 0)
                throw new KeyNotFoundException($"GameObject '{uri.Raw}' was not found in loaded scenes.");
            if (matches.Count > 1 && rootIndex < 0)
                throw new AmbiguousMatchException($"TargetUri '{uri.Raw}' matched {matches.Count} objects; disambiguate with scene name or [index].");

            var targetGo = matches[0];
            Object finalTarget = string.IsNullOrEmpty(uri.ComponentSpec)
                ? (Object)targetGo
                : ResolveComponentOnGameObject(targetGo, uri.ComponentSpec);

            IHierarchyHost host = isPlayModeHost
                ? (IHierarchyHost)new PlayHost(targetGo)
                : new LiveSceneHost(targetGo.scene, targetGo);

            return new ResolvedTarget(uri, uri.Kind, finalTarget, targetGo, host);
        }

        public static List<Scene> CollectCandidateScenes(string sceneNameFilter, bool includeDontDestroyOnLoad)
        {
            var list = new List<Scene>();
            bool matchDdol = string.Equals(sceneNameFilter, "DontDestroyOnLoad", StringComparison.OrdinalIgnoreCase);

            if (!matchDdol)
            {
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    var scene = SceneManager.GetSceneAt(i);
                    if (!scene.isLoaded)
                        continue;
                    if (!string.IsNullOrEmpty(sceneNameFilter)
                        && !string.Equals(scene.name, sceneNameFilter, StringComparison.OrdinalIgnoreCase))
                        continue;
                    list.Add(scene);
                }
            }

            if ((includeDontDestroyOnLoad || matchDdol) && Application.isPlaying)
            {
                var ddolScene = TryGetDontDestroyOnLoadScene();
                if (ddolScene.HasValue && ddolScene.Value.IsValid() && ddolScene.Value.isLoaded)
                {
                    if (string.IsNullOrEmpty(sceneNameFilter) || matchDdol)
                        list.Add(ddolScene.Value);
                }
            }

            return list;
        }

        private static Scene? TryGetDontDestroyOnLoadScene()
        {
            GameObject probe = null;
            try
            {
                probe = new GameObject("__enops_ddol_probe__") { hideFlags = HideFlags.HideAndDontSave };
                Object.DontDestroyOnLoad(probe);
                return probe.scene;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (probe != null)
                    Object.DestroyImmediate(probe);
            }
        }

        internal static GameObject ResolveInScene(Scene scene, string rawPath)
        {
            if (!scene.IsValid() || !scene.isLoaded || string.IsNullOrWhiteSpace(rawPath))
                return null;

            var rel = rawPath.Trim('/');
            if (string.IsNullOrEmpty(rel) || rel == ".")
                return null;

            var slashIdx = rel.IndexOf('/');
            var rootSegment = slashIdx >= 0 ? rel.Substring(0, slashIdx) : rel;
            var childRemainder = slashIdx >= 0 ? rel.Substring(slashIdx + 1) : string.Empty;
            ParseIndexedSegment(rootSegment, out var rootName, out var rootIndex);

            var roots = scene.GetRootGameObjects();
            int seenSameName = 0;
            for (int r = 0; r < roots.Length; r++)
            {
                if (!string.Equals(roots[r].name, rootName, StringComparison.Ordinal))
                    continue;

                if (rootIndex >= 0 && seenSameName != rootIndex)
                {
                    seenSameName++;
                    continue;
                }

                seenSameName++;
                if (string.IsNullOrEmpty(childRemainder))
                    return roots[r];

                var child = FindHierarchyChild(roots[r].transform, childRemainder);
                if (child != null)
                    return child.gameObject;
            }

            return null;
        }

        internal static GameObject ResolveFromRoot(GameObject root, string rawPath, bool allowMatchRootName)
        {
            if (root == null)
                return null;
            if (string.IsNullOrEmpty(rawPath) || rawPath == "/" || rawPath == ".")
                return root;

            var trimmed = rawPath.Trim('/');
            if (allowMatchRootName && string.Equals(trimmed, root.name, StringComparison.Ordinal))
                return root;

            if (allowMatchRootName && trimmed.StartsWith(root.name + "/", StringComparison.Ordinal))
                trimmed = trimmed.Substring(root.name.Length + 1);

            var child = FindHierarchyChild(root.transform, trimmed);
            return child != null ? child.gameObject : null;
        }

        public static Transform FindHierarchyChild(Transform parent, string relativePath)
        {
            if (parent == null || string.IsNullOrEmpty(relativePath) || relativePath == ".")
                return parent;

            var segments = relativePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var current = parent;

            for (int s = 0; s < segments.Length; s++)
            {
                if (segments[s] == ".")
                    continue;
                if (segments[s] == "..")
                {
                    current = current.parent;
                    if (current == null)
                        return null;
                    continue;
                }

                ParseIndexedSegment(segments[s], out var childName, out var targetIdx);
                Transform matched = null;
                int seen = 0;
                for (int i = 0; i < current.childCount; i++)
                {
                    var c = current.GetChild(i);
                    if (!string.Equals(c.name, childName, StringComparison.Ordinal))
                        continue;

                    if (targetIdx < 0 || seen == targetIdx)
                    {
                        matched = c;
                        break;
                    }

                    seen++;
                }

                if (matched == null)
                    return null;
                current = matched;
            }

            return current;
        }

        public static Component ResolveComponentOnGameObject(GameObject go, string componentSpec)
        {
            if (go == null)
                throw new ArgumentNullException(nameof(go));

            ParseIndexedSegment(componentSpec, out var typeName, out var index);
            var compType = TypeCacheRegistry.ResolveComponentType(typeName);
            if (compType == null)
                throw new KeyNotFoundException($"Component type '{typeName}' could not be found.");

            var comps = go.GetComponents(compType);
            if (comps == null || comps.Length == 0)
                throw new KeyNotFoundException($"Component '{typeName}' not found on GameObject '{go.name}'.");

            var actualIndex = index < 0 ? 0 : index;
            if (actualIndex >= comps.Length)
                throw new IndexOutOfRangeException($"Component '{typeName}[{actualIndex}]' out of range (count={comps.Length}) on '{go.name}'.");

            return comps[actualIndex];
        }

        internal static void ParseIndexedSegment(string segment, out string name, out int index)
        {
            index = -1;
            var open = segment.LastIndexOf('[');
            if (open > 0 && segment.EndsWith("]", StringComparison.Ordinal))
            {
                var numStr = segment.Substring(open + 1, segment.Length - open - 2);
                if (int.TryParse(numStr, out var parsed) && parsed >= 0)
                {
                    name = segment.Substring(0, open);
                    index = parsed;
                    return;
                }
            }

            name = segment;
        }

        public static string GetHierarchyPath(Transform transform)
        {
            if (transform == null)
                return string.Empty;

            var stack = new Stack<string>();
            var cur = transform;
            while (cur != null)
            {
                stack.Push(cur.name);
                cur = cur.parent;
            }

            return "/" + string.Join("/", stack);
        }
    }

    public sealed class AmbiguousMatchException : Exception
    {
        public AmbiguousMatchException(string message) : base(message) { }
    }
}
