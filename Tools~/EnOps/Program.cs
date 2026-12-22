using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace EnOps.Cli
{
    internal static class Program
    {
        public const string Version = "3.0.0";

        public static async Task<int> Main(string[] args)
        {
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            string? explicitProject = null;
            bool jsonMode = false;
            var remaining = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                if ((args[i] == "--project" || args[i] == "-p") && i + 1 < args.Length)
                    explicitProject = args[++i];
                else if (args[i] == "--json")
                    jsonMode = true;
                else
                    remaining.Add(args[i]);
            }

            string projectRoot = EndpointLocator.ResolveProjectRoot(explicitProject);
            var dialogBackend = DialogBackendFactory.Create();

            if (remaining.Count > 0 && (remaining[0] == "-h" || remaining[0] == "--help" || remaining[0] == "help"))
                return CatalogReader.RenderTopLevelHelp(projectRoot);

            if (remaining.Count == 0 && !Console.IsInputRedirected)
                return CatalogReader.RenderTopLevelHelp(projectRoot);

            if (remaining.Count == 2 && !remaining[0].Contains(' ') && (remaining[1] == "-h" || remaining[1] == "--help"))
                return CatalogReader.RenderGroupHelp(projectRoot, remaining[0]);

            if (remaining.Count > 0 && string.Equals(remaining[0], "find", StringComparison.OrdinalIgnoreCase))
            {
                var kw = remaining.Count > 1 ? string.Join(" ", remaining.GetRange(1, remaining.Count - 1)) : string.Empty;
                Console.WriteLine(CatalogReader.SearchCommandsText(projectRoot, kw));
                return 0;
            }

            if (remaining.Count > 0 && string.Equals(remaining[0], "mcp", StringComparison.OrdinalIgnoreCase))
                return await McpServer.RunStdioAsync(projectRoot, dialogBackend, cts.Token).ConfigureAwait(false);

            if (remaining.Count > 0 && string.Equals(remaining[0], "shell", StringComparison.OrdinalIgnoreCase))
            {
                bool ndjson = remaining.Exists(a => string.Equals(a, "--ndjson", StringComparison.OrdinalIgnoreCase));
                bool cont = remaining.Exists(a => string.Equals(a, "--continue-on-error", StringComparison.OrdinalIgnoreCase));
                return await ShellRunner.RunAsync(projectRoot, ndjson, jsonMode, cont, dialogBackend, cts.Token).ConfigureAwait(false);
            }

            if (remaining.Count > 0 && string.Equals(remaining[0], "install", StringComparison.OrdinalIgnoreCase))
                return InstallGlobalCli(projectRoot, remaining);

            if (remaining.Count > 0 && string.Equals(remaining[0], "oneshot", StringComparison.OrdinalIgnoreCase))
            {
                var tail = remaining.Count > 1 ? remaining.GetRange(1, remaining.Count - 1) : new List<string>();
                var oneResp = await EditorProcessManager.RunOneshotAsync(projectRoot, tail, dialogBackend, cts.Token).ConfigureAwait(false);
                return TextFormatter.PrintResponseAndGetExitCode(oneResp, jsonMode);
            }

            if (!BatchRunner.TryParseCliPlan(projectRoot, remaining, allowRedirectedStdin: true, out var steps, out var batchOpts, out var parseErr))
            {
                var errResp = TicketPoller.BuildSyntheticFailure("invalid_arg", parseErr ?? "Invalid batch command plan.");
                return TextFormatter.PrintResponseAndGetExitCode(errResp, jsonMode);
            }

            var resp = await BatchRunner.ExecuteStepsAsync(projectRoot, steps, batchOpts, dialogBackend, cts.Token).ConfigureAwait(false);
            return TextFormatter.PrintResponseAndGetExitCode(resp, jsonMode);
        }

        public static async Task<JsonElement> DispatchParsedTokensAsync(
            string projectRoot,
            List<string> tokens,
            IDialogBackend dialogBackend,
            CancellationToken ct)
        {
            if (tokens.Count == 0)
                return TicketPoller.BuildSyntheticFailure("invalid_arg", "Empty command.");

            // Local client-handled groups: dialog, ticket, and script eval/run pre-compilation.
            string group = tokens[0].ToLowerInvariant();
            string verb = tokens.Count > 1 ? tokens[1].ToLowerInvariant() : string.Empty;

            if (group == "dialog")
                return HandleLocalDialog(projectRoot, verb, tokens, dialogBackend);

            if (group == "ticket")
                return await HandleLocalTicketAsync(projectRoot, verb, tokens, dialogBackend, ct).ConfigureAwait(false);

            ParseCommandArgs(tokens, out string cmdName, out var argDict, out int timeoutMs, out int waitMs, out bool dryRun, out bool yes);

            if (cmdName == "status" || (cmdName == "editor status" && argDict.ContainsKey("until-ready")))
            {
                bool untilReady = argDict.TryGetValue("until-ready", out var ur) && IsTruthy(ur);
                return await EditorProcessManager.HandleStatusAsync(projectRoot, untilReady, Math.Max(timeoutMs, waitMs), dialogBackend, ct).ConfigureAwait(false);
            }

            if (cmdName == "instances" || cmdName == "editor instances")
                return EditorProcessManager.ListInstances(projectRoot, dialogBackend);

            if (cmdName == "open" || cmdName == "editor open")
            {
                bool batch = argDict.TryGetValue("batch", out var bObj) && IsTruthy(bObj);
                bool noWait = argDict.TryGetValue("no-wait", out var nwObj) && IsTruthy(nwObj);
                return await EditorProcessManager.OpenProjectAsync(projectRoot, batch, waitReady: !noWait, Math.Max(timeoutMs, waitMs), dialogBackend, ct).ConfigureAwait(false);
            }

            if (cmdName == "close" || cmdName == "editor close")
            {
                bool force = argDict.TryGetValue("force", out var fObj) && IsTruthy(fObj);
                return EditorProcessManager.CloseProject(projectRoot, force, yes, dryRun);
            }

            if (cmdName == "script eval" || cmdName == "script run")
            {
                bool isRun = cmdName == "script run";
                var pos = (List<string>)argDict["_"]!;
                string codeOrFile = pos.Count > 0 ? pos[0] : string.Empty;
                bool isFile = isRun;
                if (argDict.TryGetValue("file", out var fObj) && fObj is string fStr && !string.IsNullOrEmpty(fStr))
                {
                    codeOrFile = fStr;
                    isFile = true;
                }
                else if (argDict.TryGetValue("code", out var cObj) && cObj is string cStr)
                {
                    codeOrFile = cStr;
                    isFile = false;
                }

                bool internals = argDict.TryGetValue("internals", out var intObj) && IsTruthy(intObj);
                string? extraArgsJson = argDict.TryGetValue("args", out var aObj) ? aObj?.ToString() : null;
                return await RunScriptEvalAsync(projectRoot, codeOrFile, isFile, internals, dryRun, timeoutMs, waitMs, dialogBackend, ct, extraArgsJson).ConfigureAwait(false);
            }

            return await Connection.ExecuteCommandAsync(
                projectRoot, cmdName, argDict, timeoutMs, waitMs, dryRun, yes, dialogBackend, ct).ConfigureAwait(false);
        }

        public static async Task<JsonElement> RunScriptEvalAsync(
            string projectRoot,
            string codeOrPath,
            bool isFile,
            bool internals,
            bool dryRun,
            int timeoutMs,
            int waitMs,
            IDialogBackend dialogBackend,
            CancellationToken ct,
            string? scriptArgsJson = null)
        {
            string sourceCode = codeOrPath;
            if (isFile)
            {
                var full = Path.IsPathRooted(codeOrPath) ? codeOrPath : Path.Combine(projectRoot, codeOrPath);
                if (!File.Exists(full))
                    return TicketPoller.BuildSyntheticFailure("not_found", $"Script file not found: '{full}'.");
                sourceCode = await File.ReadAllTextAsync(full, ct).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(sourceCode))
                return TicketPoller.BuildSyntheticFailure("invalid_arg", "Script source code is empty.");

            var (ep, errCode, errMsg) = await ReloadWaiter.WaitReadyAsync(projectRoot, waitMs, null, ct).ConfigureAwait(false);
            if (ep == null)
                return TicketPoller.BuildSyntheticFailure(errCode ?? "editor_not_running", errMsg ?? "Editor not running.");

            var hash = EvalCache.ComputeHash(sourceCode, ep.RefsHash, internals);
            byte[]? peBytes = !dryRun ? EvalCache.TryReadPe(projectRoot, hash) : null;
            bool cacheHit = peBytes != null;

            if (peBytes == null)
            {
                CompileOutcome outcome;
                try
                {
                    outcome = RoslynCompiler.Compile(projectRoot, ep, sourceCode, hash, internals);
                }
                catch (Exception ex)
                {
                    return TicketPoller.BuildSyntheticFailure("compile_error", ex.Message);
                }

                if (!outcome.Success || outcome.PeBytes == null)
                {
                    var payload = new
                    {
                        ok = false,
                        code = "compile_error",
                        summary = $"Compilation failed ({outcome.Errors.Count} error(s)).",
                        diag = new { errors = outcome.Errors, logs = outcome.Warnings }
                    };
                    using var errDoc = JsonDocument.Parse(JsonSerializer.Serialize(payload));
                    return errDoc.RootElement.Clone();
                }

                peBytes = outcome.PeBytes;
                EvalCache.StorePe(projectRoot, hash, peBytes);

                if (dryRun)
                {
                    var dryPayload = new
                    {
                        ok = true,
                        summary = $"Compile dry-run succeeded ({peBytes.Length} bytes PE).",
                        data = new { hash, peBytes = peBytes.Length }
                    };
                    using var dryDoc = JsonDocument.Parse(JsonSerializer.Serialize(dryPayload));
                    return dryDoc.RootElement.Clone();
                }
            }

            var execArgs = new Dictionary<string, object?>
            {
                ["_"] = new List<string>(),
                ["hash"] = hash,
                ["peBase64"] = Convert.ToBase64String(peBytes),
                ["cacheHit"] = cacheHit ? "true" : "false",
                ["scriptArgs"] = scriptArgsJson ?? "{}"
            };

            return await Connection.ExecuteCommandAsync(
                projectRoot, "script exec-pe", execArgs, timeoutMs, waitMs, dryRun: false, yes: true, dialogBackend, ct).ConfigureAwait(false);
        }

        private static JsonElement HandleLocalDialog(
            string projectRoot,
            string verb,
            List<string> tokens,
            IDialogBackend dialogBackend)
        {
            int livePid = EditorProcessManager.ResolveLiveUnityPid(projectRoot);
            if (livePid <= 0)
                return TicketPoller.BuildSyntheticFailure("editor_not_running", "Unity Editor is not running.");

            if (!dialogBackend.IsSupported)
                return TicketPoller.BuildSyntheticFailure("invalid_arg", "Dialog inspection/clicking is only supported on Windows in v1.");

            if (verb == "list" || string.IsNullOrEmpty(verb))
            {
                var dialogs = dialogBackend.ListDialogs(livePid);
                var payload = new
                {
                    ok = true,
                    summary = dialogs.Count == 0 ? "No modal dialogs active." : $"Found {dialogs.Count} blocking modal dialog(s).",
                    data = dialogs
                };
                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(payload));
                return doc.RootElement.Clone();
            }

            if (verb == "click")
            {
                string btn = tokens.Count > 2 ? tokens[2] : string.Empty;
                for (int i = 2; i < tokens.Count; i++)
                {
                    if ((tokens[i] == "--button" || tokens[i] == "-b") && i + 1 < tokens.Count)
                        btn = tokens[i + 1];
                }

                if (string.IsNullOrWhiteSpace(btn))
                    return TicketPoller.BuildSyntheticFailure("invalid_arg", "Usage: enops dialog click <buttonLabelOrIndex>");

                bool clicked = dialogBackend.ClickButton(livePid, btn, out string msg);
                var payload = new { ok = clicked, code = clicked ? null : "not_found", summary = msg };
                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(payload));
                return doc.RootElement.Clone();
            }

            return TicketPoller.BuildSyntheticFailure("unknown_command", $"Unknown dialog command 'dialog {verb}'. Expected 'list' or 'click'.");
        }

        private static async Task<JsonElement> HandleLocalTicketAsync(
            string projectRoot,
            string verb,
            List<string> tokens,
            IDialogBackend dialogBackend,
            CancellationToken ct)
        {
            if (tokens.Count < 3)
                return TicketPoller.BuildSyntheticFailure("invalid_arg", "Usage: enops ticket <get|wait> <ticketId>");

            string ticketId = tokens[2];
            if (verb == "get")
            {
                var t = TicketPoller.TryReadTicket(projectRoot, ticketId);
                return t ?? TicketPoller.BuildSyntheticFailure("not_found", $"Ticket '{ticketId}' not found.");
            }

            if (verb == "wait")
            {
                var ep = EndpointLocator.TryRead(projectRoot);
                int pid = ep?.Pid ?? 0;
                return await TicketPoller.WaitForTicketAsync(projectRoot, ticketId, pid, 120000, dialogBackend, ct).ConfigureAwait(false);
            }

            return TicketPoller.BuildSyntheticFailure("unknown_command", $"Unknown ticket command 'ticket {verb}'.");
        }

        internal static void ParseCommandArgs(
            List<string> tokens,
            out string cmdName,
            out Dictionary<string, object?> args,
            out int timeoutMs,
            out int waitMs,
            out bool dryRun,
            out bool yes)
        {
            timeoutMs = 30000;
            waitMs = 120000;
            dryRun = false;
            yes = false;

            int startIdx;
            if (tokens.Count >= 2 && !tokens[1].StartsWith("-", StringComparison.Ordinal) && !tokens[1].Contains('='))
            {
                cmdName = $"{tokens[0].ToLowerInvariant()} {tokens[1].ToLowerInvariant()}";
                startIdx = 2;
            }
            else
            {
                cmdName = tokens[0].ToLowerInvariant();
                startIdx = 1;
            }

            var positional = new List<string>();
            var kvPairs = new Dictionary<string, string>(StringComparer.Ordinal);
            args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

            for (int i = startIdx; i < tokens.Count; i++)
            {
                var tok = tokens[i];
                if (tok.StartsWith("--", StringComparison.Ordinal))
                {
                    var flag = tok.Substring(2);
                    string val = "true";
                    int eq = flag.IndexOf('=');
                    if (eq > 0)
                    {
                        val = flag.Substring(eq + 1);
                        flag = flag.Substring(0, eq);
                    }
                    else if (i + 1 < tokens.Count && !tokens[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        if (flag != "dry-run" && flag != "yes" && flag != "internals" && flag != "additive"
                            && flag != "until-ready" && flag != "batch" && flag != "no-wait" && flag != "force"
                            && flag != "stack" && flag != "no-ui" && flag != "close" && flag != "discard"
                            && flag != "clear" && flag != "errors-only" && flag != "recursive" && flag != "outermost"
                            && flag != "create" && flag != "sync" && flag != "cancel" && flag != "no-keep-alive"
                            && flag != "continue-on-error" && flag != "no-deps" && flag != "list" && flag != "manual"
                            && flag != "no-atomic" && flag != "atomic")
                        {
                            val = tokens[++i];
                        }
                    }

                    if (flag == "timeout" && int.TryParse(val, out int tSec))
                        timeoutMs = tSec > 500 ? tSec : tSec * 1000;
                    else if (flag == "wait" && int.TryParse(val, out int wSec))
                        waitMs = wSec > 500 ? wSec : wSec * 1000;
                    else if (flag == "dry-run")
                        dryRun = true;
                    else if (flag == "yes")
                        yes = true;
                    else
                        args[flag] = val;
                }
                else if (TrySplitKeyValueToken(tok, out var k, out var v))
                {
                    kvPairs[k] = v;
                    if (!args.ContainsKey(k))
                        args[k] = v;
                }
                else
                {
                    positional.Add(tok);
                }
            }

            args["_"] = positional;
            if (kvPairs.Count > 0)
                args["__kv"] = kvPairs;
        }

        private static bool TrySplitKeyValueToken(string token, out string key, out string val)
        {
            key = string.Empty;
            val = string.Empty;
            int eq = token.IndexOf('=');
            if (eq <= 0)
                return false;

            char first = token[0];
            if (!(char.IsLetter(first) || first == '_'))
                return false;

            for (int i = 1; i < eq; i++)
            {
                char c = token[i];
                if (!(char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '[' || c == ']' || c == '-'))
                    return false;
            }

            key = token.Substring(0, eq);
            val = token.Substring(eq + 1);
            return true;
        }

        private static bool IsTruthy(object? val) =>
            val is bool b ? b : string.Equals(val?.ToString(), "true", StringComparison.OrdinalIgnoreCase);

        public static int InstallGlobalCli(string projectRoot, List<string> tokens)
        {
            var selfDll = typeof(Program).Assembly.Location;
            if (string.IsNullOrEmpty(selfDll) || !File.Exists(selfDll))
            {
                Console.Error.WriteLine("ERROR: Cannot resolve enops.dll location.");
                return 1;
            }

            var ep = EndpointLocator.TryRead(projectRoot);
            string dotnetExe = !string.IsNullOrEmpty(ep?.DotnetPath) && File.Exists(ep.DotnetPath)
                ? ep.DotnetPath
                : (Environment.ProcessPath ?? "dotnet");

            string baseDir = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "enops", Version)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "enops", Version);

            Directory.CreateDirectory(baseDir);
            var targetDll = Path.Combine(baseDir, "enops.dll");
            File.Copy(selfDll, targetDll, overwrite: true);

            var runtimeCfg = Path.ChangeExtension(selfDll, ".runtimeconfig.json");
            if (File.Exists(runtimeCfg))
                File.Copy(runtimeCfg, Path.Combine(baseDir, "enops.runtimeconfig.json"), overwrite: true);

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var cmdPath = Path.Combine(baseDir, "enops.cmd");
                File.WriteAllText(cmdPath, $"@echo off\r\n\"{dotnetExe}\" \"{targetDll}\" %*\r\n");

                var userPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? string.Empty;
                if (userPath.IndexOf(baseDir, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    var updated = string.IsNullOrEmpty(userPath) ? baseDir : userPath.TrimEnd(';') + ";" + baseDir;
                    Environment.SetEnvironmentVariable("PATH", updated, EnvironmentVariableTarget.User);
                }
            }
            else
            {
                var shPath = Path.Combine(baseDir, "enops");
                File.WriteAllText(shPath, $"#!/usr/bin/env sh\nexec \"{dotnetExe}\" \"{targetDll}\" \"$@\"\n");
            }

            Console.WriteLine($"Installed enops {Version} to '{baseDir}' (using runtime '{dotnetExe}').");
            return 0;
        }
    }
}
