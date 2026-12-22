using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace EnOps.Cli
{
    /// <summary>
    /// Warm persistent-process REPL and machine NDJSON pipeline ('enops shell [--ndjson] [--json]').
    /// Reuses a single .NET process and pooled TCP connection so sequential commands execute in ~1-3ms.
    /// </summary>
    internal static class ShellRunner
    {
        public static async Task<int> RunAsync(
            string initialProjectRoot,
            bool ndjsonMode,
            bool jsonMode,
            bool continueOnError,
            IDialogBackend dialogBackend,
            CancellationToken ct)
        {
            if (ndjsonMode)
                return await RunNdjsonLoopAsync(initialProjectRoot, dialogBackend, ct).ConfigureAwait(false);

            bool interactive = !Console.IsInputRedirected;
            using var stdinReader = interactive
                ? null
                : new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string currentProject = initialProjectRoot;
            int lastExit = 0;

            while (!ct.IsCancellationRequested)
            {
                if (interactive)
                    Console.Write(lastExit == 0 ? "enops> " : $"enops[{lastExit}]> ");

                string? line = stdinReader != null
                    ? await stdinReader.ReadLineAsync().ConfigureAwait(false)
                    : await Console.In.ReadLineAsync().ConfigureAwait(false);
                if (line == null)
                    break;

                var trimmed = line.Trim().TrimStart('\uFEFF');
                if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
                    continue;

                if (string.Equals(trimmed, "exit", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trimmed, "quit", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                var tokens = BatchRunner.TokenizeCommandLine(trimmed);
                if (tokens.Count == 0)
                    continue;

                if (string.Equals(tokens[0], "enops", StringComparison.OrdinalIgnoreCase))
                    tokens.RemoveAt(0);
                if (tokens.Count == 0)
                    continue;

                if (string.Equals(tokens[0], "use", StringComparison.OrdinalIgnoreCase) && tokens.Count >= 2)
                {
                    currentProject = EndpointLocator.ResolveProjectRoot(tokens[1]);
                    Connection.ClosePooledConnection();
                    Console.WriteLine($"Active project: {currentProject}");
                    lastExit = 0;
                    continue;
                }

                var resp = await Program.DispatchParsedTokensAsync(currentProject, tokens, dialogBackend, ct).ConfigureAwait(false);
                lastExit = TextFormatter.PrintResponseAndGetExitCode(resp, jsonMode);

                if (!interactive && lastExit != 0 && !continueOnError)
                    return lastExit;
            }

            return interactive ? 0 : lastExit;
        }

        private static async Task<int> RunNdjsonLoopAsync(
            string defaultProjectRoot,
            IDialogBackend dialogBackend,
            CancellationToken ct)
        {
            string currentProject = defaultProjectRoot;
            using var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line == null)
                    break;

                var trimmed = line.Trim().TrimStart('\uFEFF');
                if (trimmed.Length == 0)
                    continue;

                string? id = null;
                try
                {
                    using var reqDoc = JsonDocument.Parse(trimmed);
                    var root = reqDoc.RootElement;

                    if (root.TryGetProperty("id", out var idProp))
                        id = idProp.ValueKind == JsonValueKind.String ? idProp.GetString() : idProp.ToString();

                    if (root.TryGetProperty("type", out var typeProp)
                        && string.Equals(typeProp.GetString(), "shutdown", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    if (root.TryGetProperty("project", out var projProp) && projProp.ValueKind == JsonValueKind.String)
                    {
                        var nextProj = EndpointLocator.ResolveProjectRoot(projProp.GetString());
                        if (!string.Equals(nextProj, currentProject, StringComparison.OrdinalIgnoreCase))
                        {
                            currentProject = nextProj;
                            Connection.ClosePooledConnection();
                        }
                    }

                    List<string> tokens;
                    if (root.TryGetProperty("argv", out var argvProp) && argvProp.ValueKind == JsonValueKind.Array)
                    {
                        tokens = new List<string>();
                        foreach (var item in argvProp.EnumerateArray())
                            tokens.Add(item.GetString() ?? item.ToString());
                    }
                    else if (root.TryGetProperty("steps", out var stepsProp) && stepsProp.ValueKind == JsonValueKind.Array)
                    {
                        var stepStrings = new List<string>();
                        foreach (var item in stepsProp.EnumerateArray())
                            stepStrings.Add(item.GetString() ?? item.ToString());
                        var bOpts = new BatchOptions
                        {
                            Atomic = !(root.TryGetProperty("atomic", out var atP) && atP.ValueKind == JsonValueKind.False),
                            ContinueOnError = root.TryGetProperty("continueOnError", out var ceP) && ceP.ValueKind == JsonValueKind.True
                        };
                        if (bOpts.ContinueOnError) bOpts.Atomic = false;
                        var batchResp = await BatchRunner.ExecuteStepStringsAsync(currentProject, stepStrings, bOpts, dialogBackend, ct).ConfigureAwait(false);
                        WriteNdjsonFrame(id, DeriveExitCode(batchResp), batchResp);
                        continue;
                    }
                    else if (root.TryGetProperty("cmd", out var cmdProp) && cmdProp.ValueKind == JsonValueKind.String)
                    {
                        tokens = BatchRunner.TokenizeCommandLine(cmdProp.GetString() ?? string.Empty);
                    }
                    else if (root.TryGetProperty("command", out var commandProp) && commandProp.ValueKind == JsonValueKind.String)
                    {
                        tokens = BatchRunner.TokenizeCommandLine(commandProp.GetString() ?? string.Empty);
                    }
                    else
                    {
                        WriteNdjsonFrame(id, 2, TicketPoller.BuildSyntheticFailure("invalid_arg", "NDJSON request requires 'cmd' string or 'argv' array."));
                        continue;
                    }

                    var resp = await Program.DispatchParsedTokensAsync(currentProject, tokens, dialogBackend, ct).ConfigureAwait(false);
                    int code = DeriveExitCode(resp);
                    WriteNdjsonFrame(id, code, resp);
                }
                catch (Exception ex)
                {
                    WriteNdjsonFrame(id, 2, TicketPoller.BuildSyntheticFailure("invalid_arg", $"Malformed NDJSON frame: {ex.Message}"));
                }
            }

            return 0;
        }

        private static int DeriveExitCode(JsonElement resp)
        {
            if (resp.TryGetProperty("ok", out var ok) && ok.GetBoolean())
                return 0;

            var code = resp.TryGetProperty("code", out var c) ? (c.GetString() ?? string.Empty) : string.Empty;
            return code switch
            {
                "blocked_by_dialog" => 4,
                "editor_not_running" or "reload_timeout" or "timeout" or "editor_starting" or "safe_mode" => 3,
                "invalid_arg" or "unknown_command" => 2,
                _ => 1
            };
        }

        private static void WriteNdjsonFrame(string? id, int exitCode, JsonElement response)
        {
            var frame = new
            {
                id,
                exitCode,
                response
            };
            Console.Out.WriteLine(JsonSerializer.Serialize(frame));
            Console.Out.Flush();
        }
    }
}
