using System;
using System.Collections.Generic;
using GameObjectOps;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EnOps.Commands
{
    internal static class SceneCommands
    {
        [CliCommand("scene list", Summary = "List all currently loaded scenes")]
        public static CliResult List()
        {
            var list = new List<object>();
            var active = SceneManager.GetActiveScene();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                list.Add(new
                {
                    name = s.name,
                    path = s.path,
                    isActive = s == active,
                    isLoaded = s.isLoaded,
                    isDirty = s.isDirty,
                    rootCount = s.isLoaded ? s.rootCount : 0
                });
            }

            return CliResult.Success($"{list.Count} open scene(s).", list);
        }

        [CliCommand("scene open", PlayMode = PlayModeGate.Edit, Summary = "Open a scene asset in Single or Additive mode")]
        public static CliResult Open([Arg(Pos = 0)] string path, [Arg] bool additive = false)
        {
            ObjectResolver.EnsureAssetFreshOnDemand(path);
            var mode = additive ? OpenSceneMode.Additive : OpenSceneMode.Single;
            var scene = EditorSceneManager.OpenScene(path, mode);
            return CliResult.Success($"Opened scene '{scene.name}' ({mode}).", new { scene.name, scene.path });
        }

        [CliCommand("scene save", PlayMode = PlayModeGate.Edit, Summary = "Save active scene or save to a specified path")]
        public static CliResult Save([Arg(Pos = 0)] string path = null)
        {
            var scene = SceneManager.GetActiveScene();
            bool ok = string.IsNullOrWhiteSpace(path)
                ? EditorSceneManager.SaveScene(scene)
                : EditorSceneManager.SaveScene(scene, path);

            return ok
                ? CliResult.Success($"Saved scene '{scene.path}'.")
                : CliResult.Fail("exception", $"Failed to save scene '{scene.name}'.");
        }

        [CliCommand("scene new", PlayMode = PlayModeGate.Edit, Summary = "Create a new scene (defaultGameObjects or empty)")]
        public static CliResult NewScene([Arg(Pos = 0)] string path = null, [Arg] bool empty = false)
        {
            var setup = empty ? NewSceneSetup.EmptyScene : NewSceneSetup.DefaultGameObjects;
            var scene = EditorSceneManager.NewScene(setup, NewSceneMode.Single);
            if (!string.IsNullOrWhiteSpace(path))
            {
                var dir = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    System.IO.Directory.CreateDirectory(dir);
                EditorSceneManager.SaveScene(scene, path);
            }

            return CliResult.Success($"Created new scene '{scene.name}'.", new { scene.name, scene.path });
        }

        [CliCommand("scene find", Summary = "Search GameObjects in loaded scenes by name substring or tag")]
        public static CliResult Find([Arg(Pos = 0)] string query = "", [Arg] string tag = null, [Arg] int limit = 50)
        {
            var results = new List<object>();
            var scenes = ObjectResolver.CollectCandidateScenes(null, EditorApplication.isPlaying);

            foreach (var s in scenes)
            {
                foreach (var root in s.GetRootGameObjects())
                {
                    SearchRecursive(root.transform, query, tag, limit, results);
                    if (results.Count >= limit)
                        break;
                }
            }

            return CliResult.Success($"Matched {results.Count} GameObject(s).", results);
        }

        private static void SearchRecursive(Transform tr, string query, string tag, int limit, List<object> acc)
        {
            if (acc.Count >= limit)
                return;

            bool nameOk = string.IsNullOrEmpty(query) || tr.name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            bool tagOk = string.IsNullOrEmpty(tag) || string.Equals(tr.gameObject.tag, tag, StringComparison.OrdinalIgnoreCase);

            if (nameOk && tagOk)
            {
                acc.Add(new
                {
                    name = tr.name,
                    path = ObjectResolver.GetHierarchyPath(tr),
                    active = tr.gameObject.activeInHierarchy
                });
            }

            for (int i = 0; i < tr.childCount && acc.Count < limit; i++)
                SearchRecursive(tr.GetChild(i), query, tag, limit, acc);
        }
    }
}
