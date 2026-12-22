using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using GameObjectOps;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace EnOps.Commands
{
    internal static class EditorCommands
    {
        [CliCommand("editor status", Thread = ThreadAffinity.Main, Summary = "Return live Unity Editor state, port, epoch, frameCount, autoTick, and init timing")]
        public static CliResult Status()
        {
            var data = new
            {
                unity = Application.unityVersion,
                epoch = CliBootstrap.Epoch,
                port = CliBootstrap.BoundPort,
                initMs = Math.Round(CliBootstrap.LastInitDurationMs, 3),
                hasSignalTick = Wake.HasNativeSignalTick,
                autoTick = Wake.IsAutoTickActive,
                runInBackground = Application.runInBackground,
                isPlaying = EditorApplication.isPlaying,
                isPaused = EditorApplication.isPaused,
                frameCount = Time.frameCount,
                time = Math.Round(Time.time, 3),
                timeScale = Time.timeScale,
                isCompiling = EditorApplication.isCompiling,
                isUpdating = EditorApplication.isUpdating,
                activeScene = SceneManager.GetActiveScene().path
            };

            return CliResult.Success(
                $"Ready (Unity {Application.unityVersion}, epoch={CliBootstrap.Epoch}, playing={EditorApplication.isPlaying}, frame={Time.frameCount}, init={CliBootstrap.LastInitDurationMs:F2}ms)",
                data);
        }

        [CliCommand("editor snapshot", Summary = "Capture one-screen orientation snapshot of scenes, pipeline, cameras, selection, and recent errors")]
        public static CliResult Snapshot()
        {
            var scenes = new List<object>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                scenes.Add(new { name = s.name, path = s.path, isLoaded = s.isLoaded, isDirty = s.isDirty, rootCount = s.isLoaded ? s.rootCount : 0 });
            }

            var rp = GraphicsSettings.currentRenderPipeline;
            var cams = UnityEngine.Object.FindObjectsOfType<Camera>()
                .Select(c => new { name = c.name, path = ObjectResolver.GetHierarchyPath(c.transform), pos = c.transform.position.ToString("F2"), enabled = c.enabled })
                .ToArray();

            var sel = Selection.objects
                .Where(o => o != null)
                .Select(o => o.name)
                .ToArray();

            var recentErrors = DiagnosticsMiddleware.GetRecentLogs(10, "error", null)
                .Select(e => e.Condition)
                .ToArray();

            var data = new
            {
                unity = Application.unityVersion,
                playMode = EditorApplication.isPlaying ? (EditorApplication.isPaused ? "Paused" : "Playing") : "EditMode",
                renderPipeline = rp != null ? rp.GetType().Name : "Built-in",
                scenes,
                cameras = cams,
                selection = sel,
                recentErrors
            };

            return CliResult.Success(
                $"Scene='{SceneManager.GetActiveScene().name}', Pipeline={(rp != null ? rp.GetType().Name : "Built-in")}, Cameras={cams.Length}, Errors={recentErrors.Length}",
                data);
        }

        [CliCommand("editor sync", Reload = true, Summary = "Refresh modified assets and wait via ticket if script compilation triggers")]
        public static Task<CliResult> Sync()
        {
            return Tickets.RunRefreshWithTwoTickCheckAsync();
        }

        [CliCommand("editor play", Reload = true, Summary = "Enter PlayMode via cross-reload ticket (auto-enables background frame ticking unless --no-keep-alive)")]
        public static CliResult Play([Arg] bool noKeepAlive = false, [Arg] int hz = 60)
        {
            if (!noKeepAlive)
            {
                int intervalMs = Math.Max(4, 1000 / Math.Max(1, hz));
                Wake.EnablePlayModeKeepAlive(intervalMs);
            }

            return Tickets.IssuePlayModeTicket();
        }

        [CliCommand("editor stop", Summary = "Exit PlayMode and restore original runInBackground state")]
        public static CliResult Stop()
        {
            EditorApplication.isPlaying = false;
            return CliResult.Success("Stopped PlayMode.");
        }

        [CliCommand("editor auto-tick", Summary = "Enable or disable background Editor loop pulsing for unfocused PlayMode / async tasks")]
        public static CliResult AutoTick([Arg(Pos = 0)] string state = "on", [Arg] int hz = 60)
        {
            bool enable = !string.Equals(state, "off", StringComparison.OrdinalIgnoreCase)
                          && !string.Equals(state, "false", StringComparison.OrdinalIgnoreCase)
                          && state != "0";
            int intervalMs = Math.Max(4, 1000 / Math.Max(1, hz));
            Wake.SetAutoTick(enable, intervalMs, persist: true, cliPlayOwned: false);
            return CliResult.Success($"AutoTick = {Wake.IsAutoTickActive} (interval={Wake.AutoTickIntervalMs}ms).");
        }

        [CliCommand("editor save", PlayMode = PlayModeGate.Edit, Summary = "Save all dirty open Scenes and modified AssetDatabase assets")]
        public static CliResult SaveAll(CliContext ctx)
        {
            int dirtyDiskScenes = 0;
            int untitledDirtyScenes = 0;
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (!s.isLoaded || !s.isDirty)
                    continue;
                if (!string.IsNullOrEmpty(s.path))
                    dirtyDiskScenes++;
                else
                    untitledDirtyScenes++;
            }

            if (ctx.DryRun)
            {
                return CliResult.Success(
                    $"[dry-run] Would save {dirtyDiskScenes} dirty scene(s) and modified project assets (skipping {untitledDirtyScenes} untitled scene(s)).");
            }

            int savedCount = 0;
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (!s.isLoaded || !s.isDirty || string.IsNullOrEmpty(s.path))
                    continue;
                if (!EditorSceneManager.SaveScene(s))
                    return CliResult.Fail("exception", $"Failed to save scene '{s.path}'.");
                savedCount++;
            }

            AssetDatabase.SaveAssets();
            string note = untitledDirtyScenes > 0
                ? $" (skipped {untitledDirtyScenes} untitled scene(s); use 'enops scene save <Assets/Path.unity>' to save untitled scenes)"
                : string.Empty;
            return CliResult.Success(
                $"Saved {savedCount} dirty scene(s) and flushed AssetDatabase{note}.",
                new { savedScenes = savedCount, skippedUntitledScenes = untitledDirtyScenes });
        }

        [CliCommand("editor pause", Summary = "Toggle or set PlayMode pause state")]
        public static CliResult Pause([Arg(Pos = 0)] string state = null)
        {
            if (string.IsNullOrWhiteSpace(state))
                EditorApplication.isPaused = !EditorApplication.isPaused;
            else
                EditorApplication.isPaused = bool.Parse(state);
            return CliResult.Success($"Paused = {EditorApplication.isPaused}");
        }

        [CliCommand("editor step", PlayMode = PlayModeGate.Play, Summary = "Advance single frame in PlayMode")]
        public static CliResult Step()
        {
            EditorApplication.Step();
            return CliResult.Success($"Stepped frame (frameCount={Time.frameCount}).");
        }

        [CliCommand("editor menu", Summary = "Execute a Unity Editor menu item by path")]
        public static CliResult Menu([Arg(Pos = 0)] string menuPath)
        {
            bool ok = EditorApplication.ExecuteMenuItem(menuPath);
            return ok
                ? CliResult.Success($"Executed menu '{menuPath}'.")
                : CliResult.Fail("not_found", $"Menu item '{menuPath}' not found or disabled.");
        }

        [CliCommand("editor select", Summary = "Select an object in the Unity Editor by TargetUri")]
        public static CliResult Select([Arg(Pos = 0)] TargetUri target)
        {
            var resolved = ObjectResolver.Resolve(target);
            Selection.activeObject = resolved.GameObject != null ? (UnityEngine.Object)resolved.GameObject : resolved.Target;
            return CliResult.Success($"Selected '{Selection.activeObject?.name}'.");
        }

        [CliCommand("editor undo", Summary = "Perform Unity Editor Undo")]
        public static CliResult UndoCmd()
        {
            Undo.PerformUndo();
            return CliResult.Success($"Performed Undo (currentGroup='{Undo.GetCurrentGroupName()}').");
        }

        [CliCommand("editor redo", Summary = "Perform Unity Editor Redo")]
        public static CliResult RedoCmd()
        {
            Undo.PerformRedo();
            return CliResult.Success("Performed Redo.");
        }

        [CliCommand("editor defines", Summary = "Inspect, add, or remove Scripting Define Symbols for active build target")]
        public static CliResult Defines([Arg] string add = null, [Arg] string remove = null)
        {
            var group = EditorUserBuildSettings.selectedBuildTargetGroup;
            var namedTarget = NamedBuildTarget.FromBuildTargetGroup(group);
            PlayerSettings.GetScriptingDefineSymbols(namedTarget, out var current);
            var set = new HashSet<string>(current, StringComparer.Ordinal);

            bool changed = false;
            if (!string.IsNullOrWhiteSpace(add))
            {
                foreach (var s in add.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                    changed |= set.Add(s.Trim());
            }

            if (!string.IsNullOrWhiteSpace(remove))
            {
                foreach (var s in remove.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                    changed |= set.Remove(s.Trim());
            }

            var finalArr = set.OrderBy(s => s, StringComparer.Ordinal).ToArray();
            if (changed)
                PlayerSettings.SetScriptingDefineSymbols(namedTarget, finalArr);

            return CliResult.Success(
                $"Defines ({namedTarget.TargetName}): [{string.Join(", ", finalArr)}]",
                new { target = namedTarget.TargetName, defines = finalArr, changed });
        }
    }
}
