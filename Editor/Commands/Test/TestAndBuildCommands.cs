using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EnOps.Commands
{
    internal static class TestAndBuildCommands
    {
        [CliCommand("test run", Gate = true, Summary = "Run EditMode or PlayMode NUnit tests (requires --yes)")]
        public static async Task<CliResult> RunTests(
            CliContext ctx,
            [Arg(Pos = 0)] string mode = "edit",
            [Arg] string filter = null)
        {
            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Would run {mode} tests (filter='{filter}').");

            var testMode = mode.StartsWith("play", StringComparison.OrdinalIgnoreCase)
                ? TestMode.PlayMode
                : TestMode.EditMode;

            // Prevent Unity TestRunner from popping a blocking 'Scene(s) Have Been Modified' modal dialog:
            // - Fail fast with actionable guidance if a saved disk scene has unsaved edits.
            // - Clear dirtiness on unsaved untitled scratch scenes (already gated by --yes).
            var clearDirtyMethod = typeof(EditorSceneManager).GetMethod("ClearSceneDirtiness", BindingFlags.Static | BindingFlags.NonPublic);
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (!sc.isLoaded || !sc.isDirty)
                    continue;

                if (!string.IsNullOrEmpty(sc.path))
                    return CliResult.Fail("dirty_scene", $"Scene '{sc.path}' has unsaved changes. Run 'enops editor save' before running tests.");

                clearDirtyMethod?.Invoke(null, new object[] { sc });
            }

            var api = ScriptableObject.CreateInstance<TestRunnerApi>();
            var tcs = new TaskCompletionSource<ITestResultAdaptor>(TaskCreationOptions.RunContinuationsAsynchronously);
            var failures = new List<string>();
            var callback = new CollectorCallbacks(tcs, failures);
            api.RegisterCallbacks(callback);
            using var pulseTimer = new Timer(_ => Wake.Pulse(), null, 30, 50);

            try
            {
                var f = new Filter { testMode = testMode };
                if (!string.IsNullOrWhiteSpace(filter))
                    f.groupNames = new[] { filter };

                api.Execute(new ExecutionSettings(f));
                var rootResult = await tcs.Task;

                bool allPassed = rootResult.FailCount == 0;
                var summary = $"Tests ({testMode}): Passed={rootResult.PassCount}, Failed={rootResult.FailCount}, Skipped={rootResult.SkipCount}";
                var data = new
                {
                    mode = testMode.ToString(),
                    passed = rootResult.PassCount,
                    failed = rootResult.FailCount,
                    skipped = rootResult.SkipCount,
                    failures
                };

                return allPassed
                    ? CliResult.Success(summary, data)
                    : CliResult.Fail("test_failed", summary, data);
            }
            finally
            {
                api.UnregisterCallbacks(callback);
                UnityEngine.Object.DestroyImmediate(api);
            }
        }

        [CliCommand("build target", Reload = true, PlayMode = PlayModeGate.Edit, Summary = "Inspect active BuildTarget or switch platform (switching requires --yes and tracks recompile via ticket)")]
        public static async Task<CliResult> ManageBuildTarget(CliContext ctx, [Arg(Pos = 0)] string platform = null)
        {
            var currentTarget = EditorUserBuildSettings.activeBuildTarget;
            var currentGroup = EditorUserBuildSettings.selectedBuildTargetGroup;

            if (string.IsNullOrWhiteSpace(platform))
            {
                return CliResult.Success(
                    $"Active BuildTarget = {currentTarget} (group={currentGroup}).",
                    new { activeTarget = currentTarget.ToString(), activeGroup = currentGroup.ToString() });
            }

            if (!TryParseBuildTarget(platform, out var newTarget))
                return CliResult.Fail("invalid_arg", $"Unknown BuildTarget '{platform}' (examples: StandaloneWindows64, Android, iOS, StandaloneOSX, WebGL).");

            var newGroup = BuildPipeline.GetBuildTargetGroup(newTarget);
            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Would switch BuildTarget from {currentTarget} to {newTarget} ({newGroup}).");

            if (newTarget == currentTarget)
                return CliResult.Success($"Active BuildTarget is already {currentTarget}.", new { activeTarget = currentTarget.ToString(), activeGroup = currentGroup.ToString() });

            if (!ctx.Yes)
                return CliResult.Fail("gated", $"Switching BuildTarget from '{currentTarget}' to '{newTarget}' reimports assets and requires '--yes'.");

            bool switched = EditorUserBuildSettings.SwitchActiveBuildTarget(newGroup, newTarget);
            if (!switched)
                return CliResult.Fail("build_failed", $"Unity failed switching BuildTarget to '{newTarget}' (verify target module is installed).");

            if (EditorApplication.isCompiling)
                return Tickets.IssueCompileTicket($"Switched BuildTarget to {newTarget}; awaiting script recompilation.");

            var refreshRes = await Tickets.RunRefreshWithTwoTickCheckAsync();
            if (!string.IsNullOrEmpty(refreshRes.PendingTicketId))
                return refreshRes;

            return CliResult.Success(
                $"Switched active BuildTarget to {newTarget} ({newGroup}).",
                new { activeTarget = newTarget.ToString(), activeGroup = newGroup.ToString() });
        }

        private static bool TryParseBuildTarget(string raw, out BuildTarget target)
        {
            var trimmed = raw.Trim();
            switch (trimmed.ToLowerInvariant())
            {
                case "win64":
                case "windows":
                case "windows64":
                    target = BuildTarget.StandaloneWindows64;
                    return true;
                case "osx":
                case "macos":
                case "mac":
                    target = BuildTarget.StandaloneOSX;
                    return true;
                case "linux":
                case "linux64":
                    target = BuildTarget.StandaloneLinux64;
                    return true;
            }

            return Enum.TryParse(trimmed, ignoreCase: true, out target);
        }

        [CliCommand("build scenes", Mutates = true, PlayMode = PlayModeGate.Edit, Summary = "List, add, remove, enable, or disable scenes in EditorBuildSettings")]
        public static CliResult ManageBuildScenes(
            CliContext ctx,
            [Arg] string add = null,
            [Arg] string remove = null,
            [Arg] string enable = null,
            [Arg] string disable = null,
            [Arg] bool clear = false)
        {
            var list = clear
                ? new List<EditorBuildSettingsScene>()
                : EditorBuildSettings.scenes.ToList();
            bool mutated = clear;

            if (!string.IsNullOrWhiteSpace(remove))
            {
                var norm = remove.Replace('\\', '/');
                mutated |= list.RemoveAll(s => string.Equals(s.path, norm, StringComparison.OrdinalIgnoreCase)) > 0;
            }

            if (!string.IsNullOrWhiteSpace(add))
            {
                var norm = add.Replace('\\', '/');
                if (!list.Any(s => string.Equals(s.path, norm, StringComparison.OrdinalIgnoreCase)))
                {
                    list.Add(new EditorBuildSettingsScene(norm, true));
                    mutated = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(enable))
            {
                var norm = enable.Replace('\\', '/');
                foreach (var s in list.Where(x => string.Equals(x.path, norm, StringComparison.OrdinalIgnoreCase)))
                {
                    s.enabled = true;
                    mutated = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(disable))
            {
                var norm = disable.Replace('\\', '/');
                foreach (var s in list.Where(x => string.Equals(x.path, norm, StringComparison.OrdinalIgnoreCase)))
                {
                    s.enabled = false;
                    mutated = true;
                }
            }

            if (mutated && !ctx.DryRun)
                EditorBuildSettings.scenes = list.ToArray();

            var items = list.Select((s, idx) => new { index = idx, path = s.path, enabled = s.enabled }).ToArray();
            return CliResult.Success(
                $"{(ctx.DryRun && mutated ? "[dry-run] " : "")}EditorBuildSettings has {items.Length} scene(s) ({items.Count(x => x.enabled)} enabled).",
                items);
        }

        [CliCommand("build run", Gate = true, PlayMode = PlayModeGate.Edit, Summary = "Build player for active or specified BuildTarget (requires --yes)")]
        public static CliResult RunBuild(
            CliContext ctx,
            [Arg] string @out = null,
            [Arg] string target = null,
            [Arg] bool development = false)
        {
            var buildTarget = EditorUserBuildSettings.activeBuildTarget;
            if (!string.IsNullOrWhiteSpace(target) && !Enum.TryParse(target, ignoreCase: true, out buildTarget))
                return CliResult.Fail("invalid_arg", $"Unknown BuildTarget '{target}'.");

            var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
            if (scenes.Length == 0)
                return CliResult.Fail("invalid_arg", "No enabled scenes in EditorBuildSettings.");

            var location = string.IsNullOrWhiteSpace(@out)
                ? System.IO.Path.Combine(EndpointFile.ProjectRoot, "Builds", buildTarget.ToString(), Application.productName + GetDefaultExt(buildTarget))
                : @out;

            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Would build {scenes.Length} scene(s) for {buildTarget} -> '{location}'.");

            var opts = new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = location,
                target = buildTarget,
                options = development ? BuildOptions.Development : BuildOptions.None
            };

            var report = BuildPipeline.BuildPlayer(opts);
            bool ok = report.summary.result == BuildResult.Succeeded;
            var summary = $"Build {report.summary.result} ({buildTarget}, {report.summary.totalTime.TotalSeconds:F1}s, errors={report.summary.totalErrors})";
            return ok
                ? CliResult.Success(summary, new { location, totalSize = report.summary.totalSize })
                : CliResult.Fail("build_failed", summary);
        }

        private static string GetDefaultExt(BuildTarget target)
        {
            if (target == BuildTarget.StandaloneWindows || target == BuildTarget.StandaloneWindows64)
                return ".exe";
            if (target == BuildTarget.Android)
                return ".apk";
            return string.Empty;
        }

        private sealed class CollectorCallbacks : ICallbacks
        {
            private readonly TaskCompletionSource<ITestResultAdaptor> m_Tcs;
            private readonly List<string> m_Failures;

            public CollectorCallbacks(TaskCompletionSource<ITestResultAdaptor> tcs, List<string> failures)
            {
                m_Tcs = tcs;
                m_Failures = failures;
            }

            public void RunStarted(ITestAdaptor testsToRun) { }

            public void RunFinished(ITestResultAdaptor result)
            {
                m_Tcs.TrySetResult(result);
            }

            public void TestStarted(ITestAdaptor test) { }

            public void TestFinished(ITestResultAdaptor result)
            {
                if (!result.HasChildren && result.TestStatus == TestStatus.Failed)
                    m_Failures.Add($"{result.FullName}: {result.Message}");
            }
        }
    }
}
