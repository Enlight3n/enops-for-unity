using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace EnOps.Cli
{
    internal sealed class EditorInstanceLock
    {
        public int Pid { get; set; }
        public string Version { get; set; } = string.Empty;
        public string AppPath { get; set; } = string.Empty;
    }

    internal sealed class LogCompileError
    {
        public string File { get; set; } = string.Empty;
        public int Line { get; set; }
        public int Column { get; set; }
        public string Code { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>
    /// Out-of-process Unity Editor lifecycle manager, multi-instance scanner, and Safe Mode / Editor.log compiler error extractor.
    /// Works even when C# compile errors prevent Packages (including CliBootstrap) from loading.
    /// </summary>
    internal static class EditorProcessManager
    {
        private static readonly Regex s_CsErrorRegex = new Regex(
            @"^(?<file>.+?)\((?<line>\d+),(?<col>\d+)\):\s*error\s+(?<code>CS\d+):\s*(?<msg>.+)$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static EditorInstanceLock? TryReadEditorInstance(string projectRoot)
        {
            var path = Path.Combine(projectRoot, "Library", "EditorInstance.json");
            if (!File.Exists(path))
                return null;

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var root = doc.RootElement;
                int pid = root.TryGetProperty("process_id", out var p) ? p.GetInt32() : 0;
                if (pid <= 0)
                    return null;

                return new EditorInstanceLock
                {
                    Pid = pid,
                    Version = root.TryGetProperty("version", out var v) ? (v.GetString() ?? string.Empty) : string.Empty,
                    AppPath = root.TryGetProperty("app_path", out var a) ? (a.GetString() ?? string.Empty) : string.Empty
                };
            }
            catch
            {
                return null;
            }
        }

        public static int ResolveLiveUnityPid(string projectRoot)
        {
            var ep = EndpointLocator.TryRead(projectRoot);
            if (ep != null && EndpointLocator.IsEditorProcessAlive(ep.Pid))
                return ep.Pid;

            var inst = TryReadEditorInstance(projectRoot);
            if (inst != null && EndpointLocator.IsEditorProcessAlive(inst.Pid))
                return inst.Pid;

            return 0;
        }

        public static bool IsProcessInSafeMode(int pid, out string windowTitle)
        {
            windowTitle = string.Empty;
            if (pid <= 0)
                return false;

            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited)
                    return false;
                windowTitle = proc.MainWindowTitle ?? string.Empty;
                return windowTitle.IndexOf("[Safe Mode]", StringComparison.OrdinalIgnoreCase) >= 0
                       || windowTitle.IndexOf("Safe Mode", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch
            {
                return false;
            }
        }

        public static List<LogCompileError> ExtractCompileErrorsFromLog(string projectRoot, int maxErrors = 30)
        {
            var results = new List<LogCompileError>();
            var logPath = ResolveBestEditorLogPath(projectRoot);
            if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath))
                return results;

            try
            {
                using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                const int TailBytes = 262144; // Last 256 KB
                if (fs.Length > TailBytes)
                    fs.Seek(-TailBytes, SeekOrigin.End);

                using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var text = sr.ReadToEnd();
                var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

                var seen = new HashSet<string>(StringComparer.Ordinal);
                // Scan backwards up to the most recent compilation start marker so old fixed errors aren't mixed in.
                for (int i = lines.Length - 1; i >= 0 && results.Count < maxErrors; i--)
                {
                    var line = lines[i].Trim();
                    if (line.IndexOf("Starting compilation", StringComparison.OrdinalIgnoreCase) >= 0
                        || line.IndexOf("AssetDatabase: script compilation time", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (results.Count > 0)
                            break;
                    }

                    var m = s_CsErrorRegex.Match(line);
                    if (!m.Success)
                        continue;

                    var key = $"{m.Groups["file"].Value}:{m.Groups["line"].Value}:{m.Groups["code"].Value}";
                    if (!seen.Add(key))
                        continue;

                    results.Add(new LogCompileError
                    {
                        File = m.Groups["file"].Value.Trim(),
                        Line = int.TryParse(m.Groups["line"].Value, out var ln) ? ln : 0,
                        Column = int.TryParse(m.Groups["col"].Value, out var col) ? col : 0,
                        Code = m.Groups["code"].Value,
                        Message = m.Groups["msg"].Value.Trim()
                    });
                }

                results.Reverse();
            }
            catch
            {
                // Ignore log read race.
            }

            return results;
        }

        public static JsonElement BuildOfflineDiagnosticFailure(
            string projectRoot,
            IDialogBackend dialogBackend,
            string fallbackSummary)
        {
            int pid = ResolveLiveUnityPid(projectRoot);
            var compileErrors = ExtractCompileErrorsFromLog(projectRoot);

            if (pid > 0)
            {
                if (dialogBackend.IsSupported)
                {
                    var modal = dialogBackend.ProbeBlockingDialog(pid);
                    if (modal != null)
                    {
                        var dlgPayload = new
                        {
                            ok = false,
                            code = "blocked_by_dialog",
                            summary = $"Unity Editor (PID {pid}) is blocked by modal dialog '{modal.Title}' (buttons: [{string.Join(", ", modal.Buttons)}]).",
                            data = new { pid, dialog = modal, compileErrors },
                            diag = new
                            {
                                errors = compileErrors.Select(e => $"{e.File}({e.Line},{e.Column}): error {e.Code}: {e.Message}").ToArray(),
                                logs = Array.Empty<string>()
                            }
                        };
                        return CloneToJsonElement(dlgPayload);
                    }
                }

                bool safeMode = IsProcessInSafeMode(pid, out var title) || compileErrors.Count > 0;
                if (safeMode)
                {
                    var errLines = compileErrors.Select(e => $"{e.File}({e.Line},{e.Column}): error {e.Code}: {e.Message}").ToArray();
                    var safePayload = new
                    {
                        ok = false,
                        code = "safe_mode",
                        summary = $"Unity Editor (PID {pid}) is in Safe Mode / blocked by {compileErrors.Count} C# compile error(s); fix the scripts so Unity reloads packages.",
                        data = new { pid, windowTitle = title, safeMode = true, compileErrors },
                        diag = new { errors = errLines, logs = Array.Empty<string>() }
                    };
                    return CloneToJsonElement(safePayload);
                }

                var startingPayload = new
                {
                    ok = false,
                    code = "editor_starting",
                    summary = $"Unity Editor (PID {pid}) is running for '{projectRoot}', but EnOps listener is not ready yet (still importing or loading).",
                    data = new { pid, windowTitle = title }
                };
                return CloneToJsonElement(startingPayload);
            }

            if (compileErrors.Count > 0)
            {
                var errLines = compileErrors.Select(e => $"{e.File}({e.Line},{e.Column}): error {e.Code}: {e.Message}").ToArray();
                return CloneToJsonElement(new
                {
                    ok = false,
                    code = "editor_not_running",
                    summary = $"{fallbackSummary} (Last Editor.log recorded {compileErrors.Count} C# compile error(s)).",
                    data = new { compileErrors },
                    diag = new { errors = errLines, logs = Array.Empty<string>() }
                });
            }

            return TicketPoller.BuildSyntheticFailure("editor_not_running", fallbackSummary);
        }

        public static async Task<JsonElement> HandleStatusAsync(
            string projectRoot,
            bool untilReady,
            int timeoutMs,
            IDialogBackend dialogBackend,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            int budgetMs = untilReady ? Math.Max(timeoutMs, 5000) : 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var ep = EndpointLocator.TryRead(projectRoot);
                if (ep != null && EndpointLocator.IsEditorProcessAlive(ep.Pid)
                    && string.Equals(ep.State, "ready", StringComparison.OrdinalIgnoreCase))
                {
                    var probe = await Connection.ExecuteCommandAsync(
                        projectRoot,
                        "editor status",
                        new Dictionary<string, object?> { ["_"] = new List<string>() },
                        timeoutMs: untilReady ? 15000 : 5000,
                        waitReloadMs: untilReady ? 15000 : 5000,
                        dryRun: false,
                        yes: false,
                        dialogBackend,
                        ct).ConfigureAwait(false);
                    if (!untilReady
                        || (probe.TryGetProperty("ok", out var okP) && okP.GetBoolean())
                        || sw.ElapsedMilliseconds >= budgetMs)
                    {
                        return probe;
                    }
                }

                int livePid = ResolveLiveUnityPid(projectRoot);
                if (livePid > 0)
                {
                    if (dialogBackend.IsSupported && dialogBackend.ProbeBlockingDialog(livePid) != null)
                        return BuildOfflineDiagnosticFailure(projectRoot, dialogBackend, "Editor blocked by modal dialog.");
                    if (IsProcessInSafeMode(livePid, out _))
                        return BuildOfflineDiagnosticFailure(projectRoot, dialogBackend, "Editor is in Safe Mode.");
                }

                if (!untilReady || sw.ElapsedMilliseconds >= budgetMs)
                {
                    return BuildOfflineDiagnosticFailure(
                        projectRoot,
                        dialogBackend,
                        $"Unity Editor is not running for '{projectRoot}'. Run 'enops open' to launch it.");
                }

                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }

        public static JsonElement ListInstances(string currentProjectRoot, IDialogBackend dialogBackend)
        {
            var candidateProjects = DiscoverCandidateProjectRoots(currentProjectRoot);
            var pidToProject = new Dictionary<int, (string ProjectPath, EditorInstanceLock Lock)>();

            foreach (var proj in candidateProjects)
            {
                var inst = TryReadEditorInstance(proj);
                if (inst != null && EndpointLocator.IsEditorProcessAlive(inst.Pid))
                    pidToProject[inst.Pid] = (proj, inst);
            }

            var items = new List<object>();
            foreach (var proc in Process.GetProcessesByName("Unity"))
            {
                using (proc)
                {
                    try
                    {
                        if (proc.HasExited)
                            continue;

                        int pid = proc.Id;
                        try
                        {
                            var exePath = proc.MainModule?.FileName;
                            if (!string.IsNullOrEmpty(exePath)
                                && exePath.IndexOf("Unity Hub", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                continue;
                            }
                        }
                        catch
                        {
                            // Ignore MainModule access errors.
                        }

                        string title = proc.MainWindowTitle ?? string.Empty;
                        bool safeMode = title.IndexOf("Safe Mode", StringComparison.OrdinalIgnoreCase) >= 0;
                        IReadOnlyList<ModalDialogInfo> dialogs = dialogBackend.IsSupported
                            ? dialogBackend.ListDialogs(pid)
                            : Array.Empty<ModalDialogInfo>();

                        if (pidToProject.TryGetValue(pid, out var mapped))
                        {
                            var ep = EndpointLocator.TryRead(mapped.ProjectPath);
                            bool epAlive = ep != null && ep.Pid == pid;
                            items.Add(new
                            {
                                pid,
                                projectPath = mapped.ProjectPath,
                                unity = mapped.Lock.Version,
                                port = epAlive ? ep!.Port : 0,
                                state = dialogs.Count > 0 ? "blocked_by_dialog" : (safeMode ? "safe_mode" : (epAlive ? ep!.State : "unconnected")),
                                epoch = epAlive ? ep!.Epoch : 0,
                                windowTitle = title
                            });
                        }
                        else
                        {
                            items.Add(new
                            {
                                pid,
                                projectPath = string.Empty,
                                unity = string.Empty,
                                port = 0,
                                state = dialogs.Count > 0 ? "blocked_by_dialog" : (safeMode ? "safe_mode" : "external"),
                                epoch = 0,
                                windowTitle = title
                            });
                        }
                    }
                    catch
                    {
                        // Ignore inaccessible system/other-user processes.
                    }
                }
            }

            return CloneToJsonElement(new
            {
                ok = true,
                summary = $"Found {items.Count} running Unity Editor process(es).",
                data = items
            });
        }

        public static async Task<JsonElement> OpenProjectAsync(
            string projectRoot,
            bool batchMode,
            bool waitReady,
            int timeoutMs,
            IDialogBackend dialogBackend,
            CancellationToken ct)
        {
            int existingPid = ResolveLiveUnityPid(projectRoot);
            if (existingPid > 0)
            {
                if (waitReady)
                    return await HandleStatusAsync(projectRoot, untilReady: true, timeoutMs, dialogBackend, ct).ConfigureAwait(false);
                return CloneToJsonElement(new
                {
                    ok = true,
                    summary = $"Unity Editor (PID {existingPid}) is already open for '{projectRoot}'.",
                    data = new { pid = existingPid, projectPath = projectRoot, alreadyOpen = true }
                });
            }

            string projectVersion = ReadProjectEditorVersion(projectRoot);
            string? unityExe = LocateUnityExecutable(projectRoot, projectVersion);
            if (string.IsNullOrEmpty(unityExe) || !File.Exists(unityExe))
            {
                return TicketPoller.BuildSyntheticFailure(
                    "not_found",
                    $"Could not locate Unity Editor executable for version '{projectVersion}'. Pass UNITY_EDITOR_EXE env var or open once from Unity Hub.");
            }

            var argsSb = new StringBuilder();
            argsSb.Append("-projectPath \"").Append(projectRoot).Append('"');
            if (batchMode)
            {
                var logFile = Path.Combine(projectRoot, "Logs", "Editor.log");
                Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
                argsSb.Append(" -batchmode -enops -logFile \"").Append(logFile).Append('"');
            }

            bool isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            var psi = new ProcessStartInfo
            {
                FileName = unityExe,
                Arguments = argsSb.ToString(),
                // UseShellExecute=true on Windows prevents long-lived Unity.exe from inheriting redirected stdout/stderr pipes of AI/CI shells.
                UseShellExecute = isWin,
                CreateNoWindow = !isWin && batchMode,
                WindowStyle = batchMode ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal
            };

            var proc = Process.Start(psi);
            if (proc == null)
                return TicketPoller.BuildSyntheticFailure("exception", $"Failed to start '{unityExe}'.");

            if (!waitReady)
            {
                return CloneToJsonElement(new
                {
                    ok = true,
                    summary = $"Launched Unity Editor PID {proc.Id} ('{unityExe}', batch={batchMode}).",
                    data = new { pid = proc.Id, unityExe, batchMode, projectPath = projectRoot }
                });
            }

            return await HandleStatusAsync(projectRoot, untilReady: true, Math.Max(timeoutMs, 120000), dialogBackend, ct).ConfigureAwait(false);
        }

        public static JsonElement CloseProject(string projectRoot, bool force, bool yes, bool dryRun)
        {
            int pid = ResolveLiveUnityPid(projectRoot);
            if (pid <= 0)
                return TicketPoller.BuildSyntheticFailure("editor_not_running", $"No running Unity Editor found for '{projectRoot}'.");

            if (dryRun)
            {
                return CloneToJsonElement(new
                {
                    ok = true,
                    summary = $"[dry-run] Would close Unity Editor PID {pid} for '{projectRoot}' (force={force}).",
                    data = new { pid, projectPath = projectRoot, force }
                });
            }

            if (!yes)
            {
                return TicketPoller.BuildSyntheticFailure(
                    "gated",
                    $"Closing Unity Editor PID {pid} for '{projectRoot}' requires '--yes' (save dirty scenes via 'enops editor save' first).");
            }

            try
            {
                using var proc = Process.GetProcessById(pid);
                if (!force && proc.MainWindowHandle != IntPtr.Zero)
                {
                    proc.CloseMainWindow();
                    if (proc.WaitForExit(8000))
                    {
                        EndpointLocator.TryDeleteEndpointFile(projectRoot);
                        return CloneToJsonElement(new { ok = true, summary = $"Gracefully closed Unity Editor PID {pid}." });
                    }

                    return TicketPoller.BuildSyntheticFailure(
                        "blocked_by_dialog",
                        $"Unity Editor PID {pid} did not exit within 8s (likely awaiting an unsaved-changes dialog; inspect with 'enops dialog list' or pass '--force --yes').");
                }

                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(5000);
                EndpointLocator.TryDeleteEndpointFile(projectRoot);
                return CloneToJsonElement(new { ok = true, summary = $"Terminated Unity Editor PID {pid} for '{projectRoot}'." });
            }
            catch (Exception ex)
            {
                return TicketPoller.BuildSyntheticFailure("exception", $"Failed closing Unity Editor PID {pid}: {ex.Message}");
            }
        }

        public static async Task<JsonElement> RunOneshotAsync(
            string projectRoot,
            List<string> remainingTokens,
            IDialogBackend dialogBackend,
            CancellationToken ct)
        {
            // Mode A: enops oneshot --execute-method Namespace.Class.Method [--timeout 300]
            string? execMethod = null;
            int timeoutMs = 300000;
            var forwardedCmdTokens = new List<string>();

            for (int i = 0; i < remainingTokens.Count; i++)
            {
                var tok = remainingTokens[i];
                if (string.Equals(tok, "--execute-method", StringComparison.OrdinalIgnoreCase) && i + 1 < remainingTokens.Count)
                {
                    execMethod = remainingTokens[++i];
                }
                else if (string.Equals(tok, "--timeout", StringComparison.OrdinalIgnoreCase) && i + 1 < remainingTokens.Count
                         && int.TryParse(remainingTokens[i + 1], out var tVal))
                {
                    i++;
                    timeoutMs = tVal > 1000 ? tVal : tVal * 1000;
                }
                else
                {
                    forwardedCmdTokens.Add(tok);
                }
            }

            int existingPid = ResolveLiveUnityPid(projectRoot);
            if (!string.IsNullOrWhiteSpace(execMethod))
            {
                if (existingPid > 0)
                {
                    return TicketPoller.BuildSyntheticFailure(
                        "invalid_arg",
                        $"Project '{projectRoot}' is already open in Unity PID {existingPid}. Run 'enops state call <Class> <Method>' against the live Editor instead of batch -executeMethod.");
                }

                string ver = ReadProjectEditorVersion(projectRoot);
                string? exe = LocateUnityExecutable(projectRoot, ver);
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
                    return TicketPoller.BuildSyntheticFailure("not_found", $"Could not locate Unity executable for version '{ver}'.");

                var logFile = Path.Combine(projectRoot, "Logs", "OneshotBatch.log");
                Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);

                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = $"-batchmode -quit -projectPath \"{projectRoot}\" -executeMethod {execMethod} -logFile \"{logFile}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                    return TicketPoller.BuildSyntheticFailure("exception", $"Failed to start '{exe}'.");

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeoutMs);
                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { proc.Kill(); } catch { }
                    return TicketPoller.BuildSyntheticFailure("timeout", $"Batch -executeMethod '{execMethod}' timed out after {timeoutMs}ms.");
                }

                bool ok = proc.ExitCode == 0;
                var errs = ExtractCompileErrorsFromLog(projectRoot);
                return CloneToJsonElement(new
                {
                    ok,
                    code = ok ? null : "exception",
                    summary = $"Batch -executeMethod '{execMethod}' exited with code {proc.ExitCode}.",
                    data = new { exitCode = proc.ExitCode, executeMethod = execMethod, logFile, compileErrors = errs }
                });
            }

            if (forwardedCmdTokens.Count == 0)
            {
                return TicketPoller.BuildSyntheticFailure(
                    "invalid_arg",
                    "Usage: enops oneshot \"<step1>\" \"<step2>\"...   OR   enops oneshot @<plan.enops>   OR   enops oneshot --execute-method <Class.Method>");
            }

            if (!BatchRunner.TryParseCliPlan(projectRoot, forwardedCmdTokens, allowRedirectedStdin: false, out var batchSteps, out var batchOpts, out var parseErr))
                return TicketPoller.BuildSyntheticFailure("invalid_arg", parseErr ?? "Invalid oneshot batch plan.");
            batchOpts.TimeoutMs = Math.Max(batchOpts.TimeoutMs, timeoutMs);

            // Mode B: Reuse live Editor if already open; otherwise boot headless -batchmode -enops, run entire batch plan, and auto-close.
            if (existingPid > 0)
            {
                return await BatchRunner.ExecuteStepsAsync(projectRoot, batchSteps, batchOpts, dialogBackend, ct).ConfigureAwait(false);
            }

            var bootResp = await OpenProjectAsync(projectRoot, batchMode: true, waitReady: true, timeoutMs, dialogBackend, ct).ConfigureAwait(false);
            if (!(bootResp.TryGetProperty("ok", out var bootOk) && bootOk.GetBoolean()))
                return bootResp;

            try
            {
                return await BatchRunner.ExecuteStepsAsync(projectRoot, batchSteps, batchOpts, dialogBackend, ct).ConfigureAwait(false);
            }
            finally
            {
                Connection.ClosePooledConnection();
                CloseProject(projectRoot, force: true, yes: true, dryRun: false);
            }
        }

        private static string? ResolveBestEditorLogPath(string projectRoot)
        {
            var localLog = Path.Combine(projectRoot, "Logs", "Editor.log");
            string globalLog = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unity", "Editor", "Editor.log")
                : RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "Unity", "Editor.log")
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "unity3d", "Editor.log");

            if (File.Exists(localLog) && File.Exists(globalLog))
                return File.GetLastWriteTimeUtc(localLog) >= File.GetLastWriteTimeUtc(globalLog) ? localLog : globalLog;
            if (File.Exists(localLog))
                return localLog;
            if (File.Exists(globalLog))
                return globalLog;
            return null;
        }

        private static HashSet<string> DiscoverCandidateProjectRoots(string currentProjectRoot)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(currentProjectRoot) && Directory.Exists(currentProjectRoot))
                set.Add(Path.GetFullPath(currentProjectRoot));

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Software\Unity Technologies\Unity Editor 5.x");
                    if (key != null)
                    {
                        foreach (var name in key.GetValueNames())
                        {
                            if (!name.StartsWith("RecentlyUsedProjectPaths-", StringComparison.OrdinalIgnoreCase))
                                continue;
                            var val = key.GetValue(name);
                            string? pathStr = val switch
                            {
                                byte[] bytes => Encoding.UTF8.GetString(bytes).TrimEnd('\0'),
                                string s => s.TrimEnd('\0'),
                                _ => null
                            };
                            if (!string.IsNullOrWhiteSpace(pathStr) && Directory.Exists(pathStr))
                                set.Add(Path.GetFullPath(pathStr));
                        }
                    }
                }
                catch
                {
                    // Registry probe is optional best-effort.
                }
            }

            return set;
        }

        private static string ReadProjectEditorVersion(string projectRoot)
        {
            var path = Path.Combine(projectRoot, "ProjectSettings", "ProjectVersion.txt");
            if (!File.Exists(path))
                return string.Empty;

            foreach (var line in File.ReadAllLines(path))
            {
                if (line.StartsWith("m_EditorVersion:", StringComparison.Ordinal))
                    return line.Substring("m_EditorVersion:".Length).Trim();
            }

            return string.Empty;
        }

        private static string? LocateUnityExecutable(string projectRoot, string desiredVersion)
        {
            var envExe = Environment.GetEnvironmentVariable("UNITY_EDITOR_EXE");
            if (!string.IsNullOrWhiteSpace(envExe) && File.Exists(envExe))
                return envExe;

            var prevLock = TryReadEditorInstance(projectRoot);
            if (prevLock != null && !string.IsNullOrWhiteSpace(prevLock.AppPath) && File.Exists(prevLock.AppPath))
                return prevLock.AppPath;

            var ep = EndpointLocator.TryRead(projectRoot);
            if (ep != null && !string.IsNullOrWhiteSpace(ep.DotnetPath))
            {
                // DotnetPath is <Editor>/Data/NetCoreRuntime/dotnet.exe -> <Editor>/Unity.exe
                var dataDir = Path.GetDirectoryName(Path.GetDirectoryName(ep.DotnetPath));
                var editorDir = dataDir != null ? Path.GetDirectoryName(dataDir) : null;
                if (editorDir != null)
                {
                    var candidate = Path.Combine(editorDir, RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "Unity.exe" : "Unity");
                    if (File.Exists(candidate))
                        return candidate;
                }
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var roots = new List<string>
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Unity", "Hub", "Editor")
                };

                foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
                {
                    roots.Add(Path.Combine(drive.RootDirectory.FullName, "Unity", "Hub", "Editor"));
                    roots.Add(Path.Combine(drive.RootDirectory.FullName, "Unity", "Editor"));
                }

                string? firstFallback = null;
                foreach (var r in roots.Where(Directory.Exists))
                {
                    if (!string.IsNullOrEmpty(desiredVersion))
                    {
                        var exact = Path.Combine(r, desiredVersion, "Editor", "Unity.exe");
                        if (File.Exists(exact))
                            return exact;
                    }

                    foreach (var sub in Directory.GetDirectories(r))
                    {
                        var exe = Path.Combine(sub, "Editor", "Unity.exe");
                        if (!File.Exists(exe))
                            continue;
                        firstFallback ??= exe;
                        if (!string.IsNullOrEmpty(desiredVersion)
                            && Path.GetFileName(sub).StartsWith(desiredVersion.Split('.')[0], StringComparison.OrdinalIgnoreCase))
                        {
                            return exe;
                        }
                    }
                }

                if (firstFallback != null)
                    return firstFallback;
            }

            return null;
        }

        private static JsonElement CloneToJsonElement(object payload)
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(payload));
            return doc.RootElement.Clone();
        }
    }
}
