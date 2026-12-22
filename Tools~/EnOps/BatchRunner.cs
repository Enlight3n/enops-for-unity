using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace EnOps.Cli
{
    /// <summary>
    /// Options governing a first-class multi-step EnOps batch plan.
    /// </summary>
    internal sealed class BatchOptions
    {
        public bool Atomic { get; set; } = true;
        public bool ContinueOnError { get; set; }
        public bool DryRun { get; set; }
        public bool Yes { get; set; }
        public int TimeoutMs { get; set; } = 30000;
        public int WaitReloadMs { get; set; } = 120000;
    }

    /// <summary>
    /// Batch-Native planner and executor: parses inline quoted step arrays ('enops "s1" "s2"'),
    /// '::' chains ('enops s1 :: s2'), '@plan.enops' files, piped multiline scripts, and MCP 'steps[]' arrays,
    /// grouping same-domain commands into single-frame atomic Editor transactions while seamlessly crossing Domain Reloads.
    /// </summary>
    internal static class BatchRunner
    {
        #region Fields

        private static readonly HashSet<string> _boundaryCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "editor sync",
            "editor play",
            "editor stop",
            "pkg add",
            "pkg remove",
            "script recompile",
            "script eval",
            "script run",
            "state wait",
            "test run",
            "build run",
            "status",
            "instances",
            "editor instances",
            "open",
            "editor open",
            "close",
            "editor close",
            "oneshot"
        };

        #endregion

        #region Public Conductor API

        /// <summary>
        /// Parses CLI tokens into a 1..N step batch plan (supporting '@file', piped stdin, quoted multi-arg steps, and '::' chains).
        /// </summary>
        public static bool TryParseCliPlan(
            string projectRoot,
            List<string> rawTokens,
            bool allowRedirectedStdin,
            out List<List<string>> steps,
            out BatchOptions options,
            out string? errorMessage)
        {
            steps = new List<List<string>>();
            options = new BatchOptions();
            errorMessage = null;

            string? planFile = null;
            var filtered = new List<string>(rawTokens.Count);

            // 提取顶层批次级选项（--no-atomic / --atomic / --continue-on-error / --in <file>）
            for (int i = 0; i < rawTokens.Count; i++)
            {
                var tok = rawTokens[i];
                if (string.Equals(tok, "--no-atomic", StringComparison.OrdinalIgnoreCase))
                {
                    options.Atomic = false;
                }
                else if (string.Equals(tok, "--atomic", StringComparison.OrdinalIgnoreCase))
                {
                    options.Atomic = true;
                }
                else if (string.Equals(tok, "--continue-on-error", StringComparison.OrdinalIgnoreCase))
                {
                    options.ContinueOnError = true;
                    options.Atomic = false;
                }
                else if (string.Equals(tok, "--in", StringComparison.OrdinalIgnoreCase) && i + 1 < rawTokens.Count)
                {
                    planFile = rawTokens[++i];
                }
                else if (tok.Length > 1 && tok[0] == '@' && filtered.Count == 0)
                {
                    planFile = tok.Substring(1);
                }
                else
                {
                    filtered.Add(tok);
                }
            }

            if (!string.IsNullOrWhiteSpace(planFile))
            {
                ApplyTrailingBatchFlags(filtered, options);
                var fullPath = Path.IsPathRooted(planFile) ? planFile : Path.Combine(projectRoot, planFile);
                if (!File.Exists(fullPath))
                {
                    errorMessage = $"Batch plan file not found: '{fullPath}'.";
                    return false;
                }

                return TryParseScriptText(File.ReadAllText(fullPath), out steps, out errorMessage);
            }

            if ((filtered.Count == 0 && allowRedirectedStdin && Console.IsInputRedirected)
                || (filtered.Count == 1 && filtered[0] == "-"))
            {
                using var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var stdinText = reader.ReadToEnd();
                if (string.IsNullOrWhiteSpace(stdinText))
                {
                    errorMessage = "Empty batch input on stdin.";
                    return false;
                }

                return TryParseScriptText(stdinText, out steps, out errorMessage);
            }

            if (filtered.Count == 0)
            {
                errorMessage = "No command steps specified.";
                return false;
            }

            // 模式 A：多参数引号步骤数组（如 enops "ops apply ..." "capture game ..." [--dry-run] [--yes]）
            if (ContainsWhitespace(filtered[0]))
            {
                ExtractStandaloneBatchFlags(filtered, options, out var stepStrings);
                return TryParseStepStrings(stepStrings, out steps, out errorMessage);
            }

            // 模式 B：单行 '::' 串联或单步命令（如 enops scene list :: console status）
            SplitByDoubleColon(filtered, steps);
            return steps.Count > 0;
        }

        /// <summary>
        /// Executes an array of step command strings (used directly by MCP 'unity_batch' and quoted CLI batches).
        /// </summary>
        public static Task<JsonElement> ExecuteStepStringsAsync(
            string projectRoot,
            IEnumerable<string> rawStepStrings,
            BatchOptions options,
            IDialogBackend dialogBackend,
            CancellationToken ct)
        {
            if (!TryParseStepStrings(rawStepStrings, out var steps, out var err))
                return Task.FromResult(TicketPoller.BuildSyntheticFailure("invalid_arg", err ?? "Invalid batch steps."));

            return ExecuteStepsAsync(projectRoot, steps, options, dialogBackend, ct);
        }

        /// <summary>
        /// Executes 1..N parsed command steps: 1-step plans take the direct fast path; multi-step plans auto-batch consecutive
        /// in-editor commands into single-frame atomic transactions and seamlessly bridge across Domain Reload / PlayMode boundaries.
        /// </summary>
        public static async Task<JsonElement> ExecuteStepsAsync(
            string projectRoot,
            List<List<string>> rawSteps,
            BatchOptions options,
            IDialogBackend dialogBackend,
            CancellationToken ct)
        {
            /* 目的：统一单步与多步批处理执行路径，兼顾同域单帧原子回滚与跨域重载自动续跑。
               流程：1) 归一化每步前缀并应用全局 dryRun/yes；2) 单步直接走直通快路径；3) 多步按同域可合包段与重载/客户端边界段切分，依次执行并汇总结果、截图产物与日志增量。 */
            var steps = NormalizeSteps(rawSteps, options);
            if (steps.Count == 0)
                return TicketPoller.BuildSyntheticFailure("invalid_arg", "Batch contains zero executable steps.");

            if (steps.Count == 1)
                return await Program.DispatchParsedTokensAsync(projectRoot, steps[0], dialogBackend, ct).ConfigureAwait(false);

            var segments = BuildExecutionSegments(steps, options);

            // 纯同域单段批次：1 次 TCP 往返直达编辑器内核 BatchExecutor（完整享受 Phase 1 全步预检 + Phase 2 单 UndoGroup 原子回滚）
            if (segments.Count == 1 && segments[0].IsEditorBatch)
            {
                return await Connection.ExecuteBatchSegmentAsync(
                    projectRoot,
                    segments[0].WireSteps!,
                    options.Atomic,
                    options.ContinueOnError,
                    options.TimeoutMs,
                    options.WaitReloadMs,
                    options.DryRun,
                    options.Yes,
                    dialogBackend,
                    ct).ConfigureAwait(false);
            }

            return await ExecuteMultiSegmentPlanAsync(projectRoot, steps.Count, segments, options, dialogBackend, ct).ConfigureAwait(false);
        }

        #endregion

        #region Script & Token Parsing Helpers

        /// <summary>
        /// Tokenizes a single command line while respecting single/double quotes and escaped quotes.
        /// </summary>
        public static List<string> TokenizeCommandLine(string line)
        {
            var tokens = new List<string>();
            if (string.IsNullOrWhiteSpace(line))
                return tokens;

            var current = new StringBuilder();
            bool inQuotes = false;
            char quoteChar = '"';

            // 扫描命令行字符流，处理单双引号包裹与反斜杠转义，按空白切分出完整参数 Token
            for (int i = 0; i < line.Length; i++)
            {
                char ch = line[i];
                if (inQuotes)
                {
                    if (ch == '\\' && i + 1 < line.Length && line[i + 1] == quoteChar)
                    {
                        current.Append(quoteChar);
                        i++;
                    }
                    else if (ch == quoteChar)
                    {
                        inQuotes = false;
                    }
                    else
                    {
                        current.Append(ch);
                    }
                }
                else if (ch == '"' || ch == '\'')
                {
                    inQuotes = true;
                    quoteChar = ch;
                }
                else if (char.IsWhiteSpace(ch))
                {
                    if (current.Length > 0)
                    {
                        tokens.Add(current.ToString());
                        current.Clear();
                    }
                }
                else
                {
                    current.Append(ch);
                }
            }

            if (current.Length > 0)
                tokens.Add(current.ToString());

            return tokens;
        }

        private static bool TryParseStepStrings(
            IEnumerable<string> rawStrings,
            out List<List<string>> steps,
            out string? errorMessage)
        {
            steps = new List<List<string>>();
            errorMessage = null;

            foreach (var raw in rawStrings)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                var trimmed = raw.Trim().TrimStart('\uFEFF');
                if (trimmed.Contains("\n") || trimmed.Contains("\r"))
                {
                    if (!TryParseScriptText(trimmed, out var subSteps, out errorMessage))
                        return false;
                    steps.AddRange(subSteps);
                    continue;
                }

                var tokens = TokenizeCommandLine(trimmed);
                SplitByDoubleColon(tokens, steps);
            }

            if (steps.Count == 0)
            {
                errorMessage = "Batch contains zero non-empty command steps.";
                return false;
            }

            return true;
        }

        private static bool TryParseScriptText(
            string rawContent,
            out List<List<string>> steps,
            out string? errorMessage)
        {
            steps = new List<List<string>>();
            errorMessage = null;
            var cleaned = (rawContent ?? string.Empty).TrimStart('\uFEFF').Trim();
            if (cleaned.Length == 0)
            {
                errorMessage = "Batch plan content is empty.";
                return false;
            }

            // 兼容 JSON 格式（{"steps": [...]} 或 ["cmd1", "cmd2"]）与纯文本行脚本（# / // 注释及 \ 续行）
            if (cleaned[0] == '{' || cleaned[0] == '[')
            {
                try
                {
                    using var doc = JsonDocument.Parse(cleaned);
                    JsonElement arr = doc.RootElement;
                    if (arr.ValueKind == JsonValueKind.Object)
                    {
                        if (!arr.TryGetProperty("steps", out arr) || arr.ValueKind != JsonValueKind.Array)
                        {
                            errorMessage = "JSON batch file must be an array or an object containing a 'steps' array.";
                            return false;
                        }
                    }

                    var list = new List<string>();
                    foreach (var el in arr.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.String)
                            list.Add(el.GetString() ?? string.Empty);
                        else if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("run", out var r))
                            list.Add(r.GetString() ?? string.Empty);
                    }

                    return TryParseStepStrings(list, out steps, out errorMessage);
                }
                catch (JsonException ex)
                {
                    errorMessage = $"Malformed JSON batch plan: {ex.Message}";
                    return false;
                }
            }

            var lineStrings = new List<string>();
            var continuation = new StringBuilder();
            using (var sr = new StringReader(cleaned))
            {
                string? line;
                while ((line = sr.ReadLine()) != null)
                {
                    var t = line.Trim();
                    if (t.Length == 0 || t.StartsWith("#", StringComparison.Ordinal) || t.StartsWith("//", StringComparison.Ordinal))
                        continue;

                    if (t.EndsWith("\\", StringComparison.Ordinal))
                    {
                        continuation.Append(t, 0, t.Length - 1).Append(' ');
                        continue;
                    }

                    if (continuation.Length > 0)
                    {
                        continuation.Append(t);
                        lineStrings.Add(continuation.ToString());
                        continuation.Clear();
                    }
                    else
                    {
                        lineStrings.Add(t);
                    }
                }
            }

            if (continuation.Length > 0)
                lineStrings.Add(continuation.ToString());

            return TryParseStepStrings(lineStrings, out steps, out errorMessage);
        }

        private static void SplitByDoubleColon(List<string> tokens, List<List<string>> target)
        {
            var current = new List<string>();
            for (int i = 0; i < tokens.Count; i++)
            {
                if (tokens[i] == "::")
                {
                    if (current.Count > 0)
                    {
                        target.Add(current);
                        current = new List<string>();
                    }
                }
                else
                {
                    current.Add(tokens[i]);
                }
            }

            if (current.Count > 0)
                target.Add(current);
        }

        private static bool ContainsWhitespace(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                if (char.IsWhiteSpace(s[i]))
                    return true;
            }

            return false;
        }

        private static void ApplyTrailingBatchFlags(List<string> extraTokens, BatchOptions options)
        {
            for (int i = 0; i < extraTokens.Count; i++)
            {
                var tok = extraTokens[i];
                if (string.Equals(tok, "--dry-run", StringComparison.OrdinalIgnoreCase))
                    options.DryRun = true;
                else if (string.Equals(tok, "--yes", StringComparison.OrdinalIgnoreCase))
                    options.Yes = true;
            }
        }

        private static void ExtractStandaloneBatchFlags(
            List<string> rawArgs,
            BatchOptions options,
            out List<string> stepStrings)
        {
            stepStrings = new List<string>(rawArgs.Count);
            for (int i = 0; i < rawArgs.Count; i++)
            {
                var tok = rawArgs[i];
                if (string.Equals(tok, "--dry-run", StringComparison.OrdinalIgnoreCase))
                    options.DryRun = true;
                else if (string.Equals(tok, "--yes", StringComparison.OrdinalIgnoreCase))
                    options.Yes = true;
                else if (string.Equals(tok, "--timeout", StringComparison.OrdinalIgnoreCase) && i + 1 < rawArgs.Count && int.TryParse(rawArgs[i + 1], out var t))
                {
                    i++;
                    options.TimeoutMs = t > 500 ? t : t * 1000;
                }
                else if (string.Equals(tok, "--wait", StringComparison.OrdinalIgnoreCase) && i + 1 < rawArgs.Count && int.TryParse(rawArgs[i + 1], out var w))
                {
                    i++;
                    options.WaitReloadMs = w > 500 ? w : w * 1000;
                }
                else
                {
                    stepStrings.Add(tok);
                }
            }
        }

        #endregion

        #region Segmentation & Multi-Segment Execution

        private sealed class ExecutionSegment
        {
            public bool IsEditorBatch;
            public List<Dictionary<string, object?>>? WireSteps;
            public List<string>? SingleBoundaryTokens;
            public int StepNumber;
            public string StepLabel = string.Empty;
        }

        private static List<List<string>> NormalizeSteps(List<List<string>> rawSteps, BatchOptions options)
        {
            var list = new List<List<string>>(rawSteps.Count);
            foreach (var s in rawSteps)
            {
                if (s == null || s.Count == 0)
                    continue;

                var copy = new List<string>(s);
                if (string.Equals(copy[0], "enops", StringComparison.OrdinalIgnoreCase))
                    copy.RemoveAt(0);
                if (copy.Count == 0)
                    continue;

                if (options.DryRun && !copy.Exists(x => string.Equals(x, "--dry-run", StringComparison.OrdinalIgnoreCase)))
                    copy.Add("--dry-run");
                if (options.Yes && !copy.Exists(x => string.Equals(x, "--yes", StringComparison.OrdinalIgnoreCase)))
                    copy.Add("--yes");

                list.Add(copy);
            }

            return list;
        }

        private static List<ExecutionSegment> BuildExecutionSegments(List<List<string>> steps, BatchOptions options)
        {
            var segments = new List<ExecutionSegment>();
            List<Dictionary<string, object?>>? currentBatch = null;

            for (int i = 0; i < steps.Count; i++)
            {
                var stepTokens = steps[i];
                string label = FormatStepLabel(stepTokens);

                if (TryBuildInEditorWireStep(stepTokens, label, options, out var wireStep))
                {
                    currentBatch ??= new List<Dictionary<string, object?>>();
                    currentBatch.Add(wireStep!);
                }
                else
                {
                    if (currentBatch != null && currentBatch.Count > 0)
                    {
                        segments.Add(new ExecutionSegment { IsEditorBatch = true, WireSteps = currentBatch });
                        currentBatch = null;
                    }

                    segments.Add(new ExecutionSegment
                    {
                        IsEditorBatch = false,
                        SingleBoundaryTokens = stepTokens,
                        StepNumber = i + 1,
                        StepLabel = label
                    });
                }
            }

            if (currentBatch != null && currentBatch.Count > 0)
                segments.Add(new ExecutionSegment { IsEditorBatch = true, WireSteps = currentBatch });

            return segments;
        }

        private static bool TryBuildInEditorWireStep(
            List<string> tokens,
            string label,
            BatchOptions options,
            out Dictionary<string, object?>? wireStep)
        {
            wireStep = null;
            string group = tokens[0].ToLowerInvariant();
            if (group == "dialog" || group == "ticket")
                return false;

            Program.ParseCommandArgs(tokens, out string cmdName, out var argDict, out int stepTimeout, out int stepWait, out bool dryRun, out bool yes);
            if (stepTimeout > options.TimeoutMs) options.TimeoutMs = stepTimeout;
            if (stepWait > options.WaitReloadMs) options.WaitReloadMs = stepWait;

            if (_boundaryCommands.Contains(cmdName))
                return false;

            // 'editor status --until-ready' is handled client-side; 'build target <platform>' triggers recompile/reload.
            if (cmdName == "editor status" && argDict.ContainsKey("until-ready"))
                return false;
            if (cmdName == "build target" && argDict.TryGetValue("_", out var posObj) && posObj is List<string> pos && pos.Count > 0)
                return false;

            wireStep = new Dictionary<string, object?>
            {
                ["label"] = label,
                ["cmd"] = cmdName,
                ["args"] = argDict,
                ["dryRun"] = dryRun || options.DryRun,
                ["yes"] = yes || options.Yes
            };
            return true;
        }

        private static async Task<JsonElement> ExecuteMultiSegmentPlanAsync(
            string projectRoot,
            int totalStepCount,
            List<ExecutionSegment> segments,
            BatchOptions options,
            IDialogBackend dialogBackend,
            CancellationToken ct)
        {
            var totalSw = Stopwatch.StartNew();
            var allStepRecords = new List<object>(totalStepCount);
            var allArtifacts = new List<string>();
            var diagErrors = new List<string>();
            var diagLogs = new List<string>();
            int globalStepIdx = 0;
            int failedSteps = 0;
            string? firstFailCode = null;
            string? firstFailSummary = null;

            // 跨重载/跨 PlayMode 多段计划：同域子段发单帧 WireBatch，重载或客户端边界步单步跨票据等待，统一聚合成一份批次响应
            foreach (var seg in segments)
            {
                if (seg.IsEditorBatch && seg.WireSteps != null)
                {
                    var segResp = await Connection.ExecuteBatchSegmentAsync(
                        projectRoot,
                        seg.WireSteps,
                        options.Atomic,
                        options.ContinueOnError,
                        options.TimeoutMs,
                        options.WaitReloadMs,
                        options.DryRun,
                        options.Yes,
                        dialogBackend,
                        ct).ConfigureAwait(false);

                    CollectArtifactsAndDiag(segResp, allArtifacts, diagErrors, diagLogs);
                    bool segOk = segResp.TryGetProperty("ok", out var okP) && okP.GetBoolean();

                    if (segResp.TryGetProperty("data", out var dataP)
                        && dataP.ValueKind == JsonValueKind.Object
                        && dataP.TryGetProperty("steps", out var stepsArr)
                        && stepsArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var sEl in stepsArr.EnumerateArray())
                        {
                            globalStepIdx++;
                            bool sOk = sEl.TryGetProperty("ok", out var so) && so.GetBoolean();
                            allStepRecords.Add(RenumberStepElement(sEl, globalStepIdx));
                            if (!sOk)
                                failedSteps++;
                        }
                    }
                    else
                    {
                        globalStepIdx += seg.WireSteps.Count;
                        if (!segOk) failedSteps++;
                    }

                    if (!segOk)
                    {
                        firstFailCode ??= ExtractString(segResp, "code") ?? "batch_step_failed";
                        firstFailSummary ??= ExtractString(segResp, "summary") ?? "Segment failed.";
                        if (!options.ContinueOnError)
                        {
                            totalSw.Stop();
                            return SerializeCompositeResult(false, firstFailCode, firstFailSummary, totalStepCount, allStepRecords, allArtifacts, diagErrors, diagLogs, totalSw.Elapsed.TotalMilliseconds);
                        }
                    }
                }
                else if (seg.SingleBoundaryTokens != null)
                {
                    globalStepIdx++;
                    var stepSw = Stopwatch.StartNew();
                    var resp = await Program.DispatchParsedTokensAsync(projectRoot, seg.SingleBoundaryTokens, dialogBackend, ct).ConfigureAwait(false);
                    stepSw.Stop();

                    CollectArtifactsAndDiag(resp, allArtifacts, diagErrors, diagLogs);
                    bool ok = resp.TryGetProperty("ok", out var okP) && okP.GetBoolean();
                    string? code = ok ? null : (ExtractString(resp, "code") ?? "batch_step_failed");
                    string summary = ExtractString(resp, "summary") ?? (ok ? "OK" : "Failed");
                    object? stepData = resp.TryGetProperty("data", out var dp) && dp.ValueKind != JsonValueKind.Undefined && dp.ValueKind != JsonValueKind.Null
                        ? dp.Clone()
                        : null;

                    allStepRecords.Add(new
                    {
                        step = globalStepIdx,
                        cmd = seg.StepLabel,
                        ok,
                        code,
                        ms = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2),
                        summary,
                        data = stepData
                    });

                    if (!ok)
                    {
                        failedSteps++;
                        firstFailCode ??= code;
                        firstFailSummary ??= $"Batch failed at step {globalStepIdx}/{totalStepCount} ('{seg.StepLabel}'): {summary}";
                        if (!options.ContinueOnError)
                        {
                            totalSw.Stop();
                            return SerializeCompositeResult(false, firstFailCode, firstFailSummary, totalStepCount, allStepRecords, allArtifacts, diagErrors, diagLogs, totalSw.Elapsed.TotalMilliseconds);
                        }
                    }
                }
            }

            totalSw.Stop();
            bool allOk = failedSteps == 0;
            string finalSummary = allOk
                ? $"Batch completed all {totalStepCount} step(s) across {segments.Count} segment(s)."
                : (firstFailSummary ?? $"Batch finished with {failedSteps}/{totalStepCount} failed step(s).");

            return SerializeCompositeResult(allOk, firstFailCode, finalSummary, totalStepCount, allStepRecords, allArtifacts, diagErrors, diagLogs, totalSw.Elapsed.TotalMilliseconds);
        }

        private static string FormatStepLabel(List<string> tokens)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < tokens.Count; i++)
            {
                if (i > 0) sb.Append(' ');
                var t = tokens[i];
                if (ContainsWhitespace(t))
                    sb.Append('"').Append(t).Append('"');
                else
                    sb.Append(t);
            }

            return sb.ToString();
        }

        private static void CollectArtifactsAndDiag(
            JsonElement resp,
            List<string> artifacts,
            List<string> diagErrors,
            List<string> diagLogs)
        {
            if (resp.TryGetProperty("artifacts", out var artArr) && artArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in artArr.EnumerateArray())
                {
                    var s = a.GetString();
                    if (!string.IsNullOrEmpty(s))
                        artifacts.Add(s);
                }
            }

            if (resp.TryGetProperty("diag", out var diagObj) && diagObj.ValueKind == JsonValueKind.Object)
            {
                if (diagObj.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var e in errs.EnumerateArray())
                    {
                        var s = e.GetString();
                        if (!string.IsNullOrEmpty(s)) diagErrors.Add(s);
                    }
                }

                if (diagObj.TryGetProperty("logs", out var logs) && logs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var l in logs.EnumerateArray())
                    {
                        var s = l.GetString();
                        if (!string.IsNullOrEmpty(s)) diagLogs.Add(s);
                    }
                }
            }
        }

        private static object RenumberStepElement(JsonElement sEl, int globalStep) => new
        {
            step = globalStep,
            cmd = ExtractString(sEl, "cmd") ?? string.Empty,
            ok = sEl.TryGetProperty("ok", out var okP) && okP.GetBoolean(),
            code = ExtractString(sEl, "code"),
            ms = sEl.TryGetProperty("ms", out var msP) && msP.TryGetDouble(out var d) ? d : 0.0,
            summary = ExtractString(sEl, "summary") ?? string.Empty,
            data = sEl.TryGetProperty("data", out var dp) && dp.ValueKind != JsonValueKind.Null && dp.ValueKind != JsonValueKind.Undefined
                ? (object?)dp.Clone()
                : null
        };

        private static string? ExtractString(JsonElement obj, string prop) =>
            obj.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

        private static JsonElement SerializeCompositeResult(
            bool ok,
            string? code,
            string summary,
            int totalSteps,
            List<object> steps,
            List<string> artifacts,
            List<string> diagErrors,
            List<string> diagLogs,
            double totalMs)
        {
            var dict = new Dictionary<string, object?>
            {
                ["id"] = 0,
                ["ok"] = ok,
                ["summary"] = summary,
                ["data"] = new
                {
                    totalSteps,
                    completedSteps = steps.Count,
                    steps
                },
                ["diag"] = new
                {
                    errors = diagErrors,
                    logs = diagLogs
                },
                ["ms"] = Math.Round(totalMs, 2)
            };

            if (!ok && !string.IsNullOrEmpty(code))
                dict["code"] = code;
            if (artifacts.Count > 0)
                dict["artifacts"] = artifacts;

            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(dict));
            return doc.RootElement.Clone();
        }

        #endregion
    }
}
