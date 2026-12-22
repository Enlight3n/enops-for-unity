using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GameObjectOps;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EnOps.Commands
{
    internal static class PrefabCommands
    {
        [CliCommand("prefab instantiate", Mutates = true, PlayMode = PlayModeGate.Edit, Summary = "Instantiate a Prefab asset into the active scene")]
        public static CliResult Instantiate(
            [Arg(Pos = 0)] string assetPath,
            [Arg] TargetUri parent = default,
            [Arg] string name = null,
            [Arg] string pos = null)
        {
            ObjectResolver.EnsureAssetFreshOnDemand(assetPath);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            if (prefab == null)
                return CliResult.Fail("not_found", $"Prefab asset not found at '{assetPath}'.");

            Transform parentTr = null;
            if (!parent.IsEmpty)
                parentTr = ObjectResolver.Resolve(parent).GameObject?.transform;

            var inst = (GameObject)PrefabUtility.InstantiatePrefab(prefab, parentTr);
            Undo.RegisterCreatedObjectUndo(inst, $"Instantiate {prefab.name}");
            if (!string.IsNullOrWhiteSpace(name))
                inst.name = name;

            if (!string.IsNullOrWhiteSpace(pos) && ValueParser.TryParse(typeof(Vector3), pos, out var p, out _))
                inst.transform.localPosition = (Vector3)p;

            EditorSceneManager.MarkSceneDirty(inst.scene);
            return CliResult.Success(
                $"Instantiated '{assetPath}' at '{ObjectResolver.GetHierarchyPath(inst.transform)}'.",
                new { path = ObjectResolver.GetHierarchyPath(inst.transform), gid = GlobalObjectId.GetGlobalObjectIdSlow(inst).ToString() });
        }

        [CliCommand("prefab apply", Mutates = true, PlayMode = PlayModeGate.Edit, Summary = "Apply all overrides on a Prefab instance back to its source asset")]
        public static CliResult Apply([Arg(Pos = 0)] TargetUri target)
        {
            var go = ObjectResolver.Resolve(target).GameObject
                     ?? throw new CliCommandException("invalid_arg", "Target is not a GameObject.");
            var root = PrefabUtility.GetOutermostPrefabInstanceRoot(go);
            if (root == null)
                return CliResult.Fail("invalid_arg", $"'{go.name}' is not a Prefab instance.");

            PrefabUtility.ApplyPrefabInstance(root, InteractionMode.AutomatedAction);
            return CliResult.Success($"Applied overrides from '{root.name}' to source Prefab.");
        }

        [CliCommand("prefab revert", Mutates = true, PlayMode = PlayModeGate.Edit, Summary = "Revert all overrides on a Prefab instance")]
        public static CliResult Revert([Arg(Pos = 0)] TargetUri target)
        {
            var go = ObjectResolver.Resolve(target).GameObject
                     ?? throw new CliCommandException("invalid_arg", "Target is not a GameObject.");
            var root = PrefabUtility.GetNearestPrefabInstanceRoot(go);
            if (root == null)
                return CliResult.Fail("invalid_arg", $"'{go.name}' is not part of a Prefab instance.");

            PrefabUtility.RevertPrefabInstance(root, InteractionMode.AutomatedAction);
            EditorSceneManager.MarkSceneDirty(root.scene);
            return CliResult.Success($"Reverted Prefab instance '{root.name}'.");
        }

        [CliCommand("prefab unpack", Mutates = true, PlayMode = PlayModeGate.Edit, Summary = "Unpack a Prefab instance in the scene")]
        public static CliResult Unpack([Arg(Pos = 0)] TargetUri target, [Arg] bool outermost = false)
        {
            var go = ObjectResolver.Resolve(target).GameObject
                     ?? throw new CliCommandException("invalid_arg", "Target is not a GameObject.");
            var root = PrefabUtility.GetNearestPrefabInstanceRoot(go);
            if (root == null)
                return CliResult.Fail("invalid_arg", $"'{go.name}' is not a Prefab instance root.");

            var mode = outermost ? PrefabUnpackMode.OutermostRoot : PrefabUnpackMode.Completely;
            PrefabUtility.UnpackPrefabInstance(root, mode, InteractionMode.AutomatedAction);
            EditorSceneManager.MarkSceneDirty(root.scene);
            return CliResult.Success($"Unpacked Prefab instance '{root.name}' ({mode}).");
        }

        [CliCommand("prefab save", Mutates = true, PlayMode = PlayModeGate.Edit, Summary = "Save a scene GameObject subtree as a .prefab asset and connect the instance")]
        public static CliResult SaveAsPrefab(
            CliContext ctx,
            [Arg(Pos = 0)] string assetPath,
            [Arg(Pos = 1)] TargetUri target)
        {
            var normalized = assetPath.Replace('\\', '/');
            if (!normalized.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                return CliResult.Fail("invalid_arg", $"Prefab path '{normalized}' must end with '.prefab'.");

            var go = ObjectResolver.Resolve(target).GameObject
                     ?? throw new CliCommandException("invalid_arg", $"Target '{target.Raw}' is not a GameObject.");
            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Would save '{go.name}' to '{normalized}'.");

            var dir = Path.GetDirectoryName(Path.Combine(EndpointFile.ProjectRoot, normalized));
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            PrefabUtility.SaveAsPrefabAssetAndConnect(go, normalized, InteractionMode.AutomatedAction, out bool ok);
            return ok
                ? CliResult.Success($"Saved '{go.name}' as Prefab '{normalized}'.", new { path = normalized, guid = AssetDatabase.AssetPathToGUID(normalized) })
                : CliResult.Fail("exception", $"Failed to save Prefab at '{normalized}'.");
        }

        [CliCommand("prefab variant", Mutates = true, PlayMode = PlayModeGate.Edit, Summary = "Create a linked Prefab Variant asset from a base .prefab")]
        public static CliResult CreateVariant(
            CliContext ctx,
            [Arg(Pos = 0)] string variantPath,
            [Arg(Pos = 1)] string basePrefabPath)
        {
            var normVariant = variantPath.Replace('\\', '/');
            var normBase = basePrefabPath.Replace('\\', '/');
            ObjectResolver.EnsureAssetFreshOnDemand(normBase);
            var baseAsset = AssetDatabase.LoadAssetAtPath<GameObject>(normBase);
            if (baseAsset == null)
                return CliResult.Fail("not_found", $"Base Prefab not found at '{normBase}'.");
            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Validated Prefab Variant '{normVariant}' -> base '{normBase}'.");

            var dir = Path.GetDirectoryName(Path.Combine(EndpointFile.ProjectRoot, normVariant));
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var tempInst = (GameObject)PrefabUtility.InstantiatePrefab(baseAsset);
            tempInst.name = Path.GetFileNameWithoutExtension(normVariant);
            try
            {
                PrefabUtility.SaveAsPrefabAsset(tempInst, normVariant, out bool ok);
                return ok
                    ? CliResult.Success($"Created Prefab Variant '{normVariant}' from '{normBase}'.", new { path = normVariant, basePrefab = normBase })
                    : CliResult.Fail("exception", $"Failed to create Prefab Variant at '{normVariant}'.");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(tempInst);
            }
        }

        [CliCommand("prefab overrides", Summary = "List property modifications, added/removed components, and added child objects on a Prefab instance")]
        public static CliResult InspectOverrides([Arg(Pos = 0)] TargetUri target)
        {
            var go = ObjectResolver.Resolve(target).GameObject
                     ?? throw new CliCommandException("invalid_arg", "Target is not a GameObject.");
            var root = PrefabUtility.GetNearestPrefabInstanceRoot(go);
            if (root == null)
                return CliResult.Fail("invalid_arg", $"'{go.name}' is not part of a Prefab instance.");

            var propMods = (PrefabUtility.GetPropertyModifications(root) ?? Array.Empty<PropertyModification>())
                .Where(m => m != null && m.target != null
                            && !m.propertyPath.StartsWith("m_LocalPosition.", StringComparison.Ordinal)
                            && !m.propertyPath.StartsWith("m_LocalRotation.", StringComparison.Ordinal)
                            && !m.propertyPath.StartsWith("m_LocalEulerAnglesHint.", StringComparison.Ordinal)
                            && m.propertyPath != "m_RootOrder"
                            && m.propertyPath != "m_Name")
                .Select(m => new { target = m.target.name, type = m.target.GetType().Name, property = m.propertyPath, value = m.value })
                .ToArray();

            var addedComps = PrefabUtility.GetAddedComponents(root)
                .Select(c => new { node = c.instanceComponent.gameObject.name, type = c.instanceComponent.GetType().Name })
                .ToArray();
            var removedComps = PrefabUtility.GetRemovedComponents(root)
                .Select(c => new { node = c.containingInstanceGameObject.name, type = c.assetComponent != null ? c.assetComponent.GetType().Name : "<Unknown>" })
                .ToArray();
            var addedGos = PrefabUtility.GetAddedGameObjects(root)
                .Select(g => ObjectResolver.GetHierarchyPath(g.instanceGameObject.transform))
                .ToArray();

            var data = new
            {
                instanceRoot = ObjectResolver.GetHierarchyPath(root.transform),
                sourceAsset = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root),
                propertyModifications = propMods,
                addedComponents = addedComps,
                removedComponents = removedComps,
                addedGameObjects = addedGos
            };

            int total = propMods.Length + addedComps.Length + removedComps.Length + addedGos.Length;
            return CliResult.Success(
                $"Overrides on '{root.name}': total={total} (props={propMods.Length}, +comp={addedComps.Length}, -comp={removedComps.Length}, +go={addedGos.Length}).",
                data);
        }

        [CliCommand("prefab audit", Summary = "Scan a .prefab asset or loaded scenes for MissingScripts and broken ObjectReferences")]
        public static CliResult Audit([Arg(Pos = 0)] string target = null)
        {
            var roots = new List<(string Scope, GameObject Root)>();
            if (!string.IsNullOrWhiteSpace(target) && !target.StartsWith("scene:", StringComparison.OrdinalIgnoreCase))
            {
                var norm = target.Replace('\\', '/');
                ObjectResolver.EnsureAssetFreshOnDemand(norm);
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(norm);
                if (prefab == null)
                    return CliResult.Fail("not_found", $"Prefab asset not found at '{norm}'.");
                roots.Add((norm, prefab));
            }
            else
            {
                for (int s = 0; s < SceneManager.sceneCount; s++)
                {
                    var sc = SceneManager.GetSceneAt(s);
                    if (!sc.isLoaded) continue;
                    foreach (var r in sc.GetRootGameObjects())
                        roots.Add(($"scene:{sc.name}", r));
                }
            }

            int missingScripts = 0;
            int brokenRefs = 0;
            var issues = new List<object>();

            foreach (var (scope, root) in roots)
                AuditRecursive(scope, root.transform, ref missingScripts, ref brokenRefs, issues);

            bool healthy = missingScripts == 0 && brokenRefs == 0;
            return CliResult.Success(
                $"Audit {(healthy ? "HEALTHY" : "ISSUES FOUND")}: missingScripts={missingScripts}, brokenRefs={brokenRefs}.",
                new { healthy, missingScripts, brokenReferences = brokenRefs, issues });
        }

        [CliCommand("prefab stage", PlayMode = PlayModeGate.Edit, Summary = "Inspect, open (<path>), or close (--close [--discard]) Unity PrefabStage for 'stage:/' operations")]
        public static CliResult ManageStage([Arg(Pos = 0)] string path = null, [Arg] bool close = false, [Arg] bool discard = false)
        {
            if (close)
            {
                var active = PrefabStageUtility.GetCurrentPrefabStage();
                if (active != null)
                {
                    const System.Reflection.BindingFlags Flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                    if (!discard && active.scene.isDirty)
                    {
                        var saveMethod = typeof(PrefabStage).GetMethod("Save", Flags, null, Type.EmptyTypes, null);
                        if (saveMethod != null)
                            saveMethod.Invoke(active, null);
                        else if (active.prefabContentsRoot != null && !string.IsNullOrEmpty(active.assetPath))
                            PrefabUtility.SaveAsPrefabAsset(active.prefabContentsRoot, active.assetPath);
                    }

                    typeof(PrefabStage).GetMethod("ClearDirtiness", Flags, null, Type.EmptyTypes, null)?.Invoke(active, null);
                }

                StageUtility.GoToMainStage();
                return CliResult.Success(discard
                    ? "Discarded PrefabStage changes and returned to MainStage."
                    : "Saved & closed PrefabStage and returned to MainStage.");
            }

            if (!string.IsNullOrWhiteSpace(path))
            {
                var norm = path.Replace('\\', '/');
                ObjectResolver.EnsureAssetFreshOnDemand(norm);
                var stage = PrefabStageUtility.OpenPrefab(norm);
                if (stage == null)
                    return CliResult.Fail("not_found", $"Could not open PrefabStage for '{norm}'.");
                return CliResult.Success($"Opened PrefabStage '{stage.assetPath}' (root='{stage.prefabContentsRoot?.name}').", new
                {
                    open = true,
                    assetPath = stage.assetPath,
                    rootName = stage.prefabContentsRoot?.name
                });
            }

            var current = PrefabStageUtility.GetCurrentPrefabStage();
            return current == null
                ? CliResult.Success("No PrefabStage currently open.", new { open = false })
                : CliResult.Success($"Active PrefabStage: '{current.assetPath}' (root='{current.prefabContentsRoot?.name}').", new
                {
                    open = true,
                    assetPath = current.assetPath,
                    rootName = current.prefabContentsRoot?.name
                });
        }

        private static void AuditRecursive(
            string scope,
            Transform tr,
            ref int missingScripts,
            ref int brokenRefs,
            List<object> issues)
        {
            var go = tr.gameObject;
            var nodePath = ObjectResolver.GetHierarchyPath(tr);
            int missingOnGo = GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(go);
            if (missingOnGo > 0)
            {
                missingScripts += missingOnGo;
                issues.Add(new { kind = "MissingScript", scope, node = nodePath, count = missingOnGo });
            }

            foreach (var comp in go.GetComponents<Component>())
            {
                if (comp == null)
                    continue;

                var so = new SerializedObject(comp);
                var iter = so.GetIterator();
                bool enter = true;
                while (iter.NextVisible(enter))
                {
                    enter = true;
                    if (iter.propertyType == SerializedPropertyType.ObjectReference
                        && iter.objectReferenceValue == null
                        && iter.objectReferenceInstanceIDValue != 0)
                    {
                        brokenRefs++;
                        issues.Add(new
                        {
                            kind = "BrokenReference",
                            scope,
                            node = nodePath,
                            component = comp.GetType().Name,
                            property = iter.propertyPath
                        });
                    }
                }
            }

            for (int i = 0; i < tr.childCount; i++)
                AuditRecursive(scope, tr.GetChild(i), ref missingScripts, ref brokenRefs, issues);
        }
    }
}
