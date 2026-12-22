using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace EnOps
{
    /// <summary>
    /// Single command step inside a native wire batch frame.
    /// </summary>
    internal sealed class WireBatchStep
    {
        public string Label;
        public string Cmd;
        public JObject Args;
        public bool DryRun;
        public bool Yes;
    }

    /// <summary>
    /// Native multi-step wire request executed in one main-thread turn with optional atomic rollback.
    /// </summary>
    internal sealed class WireBatchRequest
    {
        public int Id;
        public string Token;
        public int Proto;
        public List<WireBatchStep> Steps = new List<WireBatchStep>();
        public int TimeoutMs = 30000;
        public bool Atomic = true;
        public bool ContinueOnError;
        public bool DryRun;
        public bool Yes;
    }

    /// <summary>
    /// Zero-scan AssetDatabase creation hook active only during an atomic batch transaction,
    /// allowing newly created disk assets (.mat, .prefab, .asset, folders) to be cleaned up on rollback.
    /// </summary>
    internal sealed class BatchAssetCreationTracker : AssetModificationProcessor
    {
        #region Fields

        /// <summary>Active asset path accumulator for the current main-thread atomic batch, or null when inactive.</summary>
        private static List<string> _activeCreatedPaths;

        #endregion

        #region Tracking Lifecycle

        /// <summary>
        /// Starts recording newly created AssetDatabase paths on the main thread.
        /// </summary>
        public static void Begin()
        {
            _activeCreatedPaths = new List<string>();
        }

        /// <summary>
        /// Stops recording and returns any newly created asset paths in creation order.
        /// </summary>
        public static List<string> End()
        {
            var captured = _activeCreatedPaths;
            _activeCreatedPaths = null;
            return captured ?? new List<string>();
        }

        /// <summary>
        /// Unity callback invoked immediately before a brand-new asset or .meta file is created.
        /// </summary>
        private static void OnWillCreateAsset(string assetName)
        {
            if (_activeCreatedPaths == null || string.IsNullOrEmpty(assetName))
                return;

            var norm = assetName.Replace('\\', '/');
            if (norm.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                norm = norm.Substring(0, norm.Length - 5);

            if (norm.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
                && !_activeCreatedPaths.Contains(norm))
            {
                _activeCreatedPaths.Add(norm);
            }
        }

        #endregion
    }

    /// <summary>
    /// Executes a multi-step batch on the Unity main thread using Two-Phase validation and single-UndoGroup atomic rollback.
    /// </summary>
    internal static class BatchExecutor
    {
        #region Internal Models

        private readonly struct PreparedStep
        {
            public readonly int Index;
            public readonly string Label;
            public readonly CommandEntry Entry;
            public readonly WireRequest Request;
            public readonly CliContext Context;
            public readonly object[] BoundArgs;

            public PreparedStep(int index, string label, CommandEntry entry, WireRequest request, CliContext context, object[] boundArgs)
            {
                Index = index;
                Label = label;
                Entry = entry;
                Request = request;
                Context = context;
                BoundArgs = boundArgs;
            }
        }

        #endregion

        #region Public Conductor API

        /// <summary>
        /// Validates all steps upfront (Phase 1) and executes them back-to-back on the main thread (Phase 2)
        /// within a single outer UndoGroup when atomic rollback is enabled.
        /// </summary>
        public static async Task<(CliResult Result, DiagnosticsSnapshot Diag)> ExecuteOnMainThreadAsync(
            WireBatchRequest batch,
            CancellationToken ct)
        {
            /* 目的：将多条命令作为单一原生事务执行，杜绝中途参数错误导致的半程脏状态。
               流程：1) Phase 1 全步预绑定与门禁/模式检查（失败则零执行早退）；2) Phase 2 开启单 UndoGroup 与新建资产追踪并顺序执行；3) 汇总结果、截图产物与日志增量，失败时按原子策略整批回滚。 */
            if (batch.Steps == null || batch.Steps.Count == 0)
                return (CliResult.Fail("invalid_arg", "Batch contains zero steps."), null);

            if (!TryPreValidateSteps(batch, ct, out var prepared, out var preflightFailure))
                return (preflightFailure, null);

            return await RunPreparedTransactionAsync(batch, prepared, ct);
        }

        #endregion

        #region Phase 1 - Zero-Side-Effect Pre-Validation

        /// <summary>
        /// Resolves every command in Registry, checks Gate and PlayMode constraints, and pre-binds typed arguments before step 1 runs.
        /// </summary>
        private static bool TryPreValidateSteps(
            WireBatchRequest batch,
            CancellationToken ct,
            out PreparedStep[] prepared,
            out CliResult failure)
        {
            int count = batch.Steps.Count;
            prepared = new PreparedStep[count];
            failure = null;
            bool isPlaying = EditorApplication.isPlaying;

            // 逐条校验命令存在性、安全门禁、Edit/Play 模式及强类型参数解析，任一步不合法即整批零副作用拒绝
            for (int i = 0; i < count; i++)
            {
                var step = batch.Steps[i];
                string label = string.IsNullOrWhiteSpace(step.Label) ? step.Cmd : step.Label;
                bool stepDryRun = batch.DryRun || step.DryRun;
                bool stepYes = batch.Yes || step.Yes;

                if (!Registry.TryGet(step.Cmd, out var entry))
                {
                    failure = BuildPreflightError(i, count, label, "unknown_command",
                        $"Unknown command '{step.Cmd}'. Use 'enops -h' or 'enops find'.");
                    return false;
                }

                if (entry.Attribute.Gate && !stepYes && !stepDryRun)
                {
                    failure = BuildPreflightError(i, count, label, "gated",
                        $"Command '{entry.Name}' has high side-effects and requires '--yes'.");
                    return false;
                }

                if (entry.Attribute.PlayMode == PlayModeGate.Play && !isPlaying)
                {
                    failure = BuildPreflightError(i, count, label, "wrong_mode",
                        $"Command '{entry.Name}' requires PlayMode.");
                    return false;
                }

                if (entry.Attribute.PlayMode == PlayModeGate.Edit && isPlaying)
                {
                    failure = BuildPreflightError(i, count, label, "wrong_mode",
                        $"Command '{entry.Name}' requires EditMode.");
                    return false;
                }

                var req = new WireRequest
                {
                    Id = batch.Id * 1000 + (i + 1),
                    Token = batch.Token,
                    Proto = batch.Proto,
                    Cmd = entry.Name,
                    Args = step.Args ?? new JObject(),
                    TimeoutMs = batch.TimeoutMs,
                    DryRun = stepDryRun,
                    Yes = stepYes
                };

                CliContext stepCtx;
                object[] boundArgs;
                try
                {
                    var kv = Binder.ExtractKeyValues(req.Args);
                    stepCtx = new CliContext(req.Id, entry.Name, kv, req.DryRun, req.Yes, req.TimeoutMs, ct);
                    boundArgs = Binder.BindParameters(entry.ParamSpecs, req, stepCtx);
                }
                catch (CliCommandException cce)
                {
                    failure = BuildPreflightError(i, count, label, cce.Code, cce.Message);
                    return false;
                }
                catch (Exception ex)
                {
                    failure = BuildPreflightError(i, count, label, "invalid_arg", ex.Message);
                    return false;
                }

                prepared[i] = new PreparedStep(i + 1, label, entry, req, stepCtx, boundArgs);
            }

            return true;
        }

        /// <summary>
        /// Formats a Phase 1 preflight rejection result explicitly stating that zero steps were executed.
        /// </summary>
        private static CliResult BuildPreflightError(int zeroBasedIdx, int total, string label, string code, string reason) =>
            CliResult.Fail(
                code,
                $"Batch preflight failed at step {zeroBasedIdx + 1}/{total} ('{label}'): {reason} (0 steps executed).",
                new { failedStep = zeroBasedIdx + 1, totalSteps = total, cmd = label, executedSteps = 0, rolledBack = false });

        #endregion

        #region Phase 2 - Transactional Execution & Rollback

        /// <summary>
        /// Executes pre-validated steps under a shared outer UndoGroup and newly-created-asset tracker when atomic mode is active.
        /// </summary>
        private static async Task<(CliResult Result, DiagnosticsSnapshot Diag)> RunPreparedTransactionAsync(
            WireBatchRequest batch,
            PreparedStep[] prepared,
            CancellationToken ct)
        {
            bool hasMutations = prepared.Any(p => p.Entry.Attribute.Mutates && !p.Request.DryRun);
            bool useAtomic = batch.Atomic && !batch.ContinueOnError && !EditorApplication.isPlaying && hasMutations;

            int outerUndoGroup = -1;
            if (useAtomic)
            {
                Undo.IncrementCurrentGroup();
                outerUndoGroup = Undo.GetCurrentGroup();
                Undo.SetCurrentGroupName($"enops batch ({prepared.Length} steps)");
                BatchAssetCreationTracker.Begin();
                UndoMiddleware.IsOuterBatchTransactionActive = true;
            }

            var stepRecords = new List<object>(prepared.Length);
            var artifacts = new List<string>();
            var aggDiag = new DiagnosticsSnapshot();
            int failedCount = 0;
            string firstFailCode = null;
            string firstFailSummary = null;
            int firstFailIndex = -1;
            string firstFailLabel = null;

            // 顺序执行每一步并收集耗时、诊断日志与产物路径；遇错且未开 ContinueOnError 时立即触发原子回滚
            try
            {
                for (int i = 0; i < prepared.Length; i++)
                {
                    var item = prepared[i];
                    var stepSw = Stopwatch.StartNew();
                    var (res, diag) = await Registry.InvokeThroughPipelineAsync(item.Entry, item.Request, ct, item.BoundArgs, item.Context);
                    stepSw.Stop();

                    if (diag != null)
                    {
                        aggDiag.Errors.AddRange(diag.Errors);
                        aggDiag.Logs.AddRange(diag.Logs);
                    }

                    if (res.Artifacts != null && res.Artifacts.Length > 0)
                        artifacts.AddRange(res.Artifacts);

                    stepRecords.Add(new
                    {
                        step = item.Index,
                        cmd = item.Label,
                        ok = res.Ok,
                        code = res.Ok ? null : res.Code,
                        ms = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2),
                        summary = res.Summary,
                        data = res.Data
                    });

                    if (!res.Ok)
                    {
                        failedCount++;
                        if (firstFailIndex < 0)
                        {
                            firstFailIndex = item.Index;
                            firstFailLabel = item.Label;
                            firstFailCode = string.IsNullOrEmpty(res.Code) ? "batch_step_failed" : res.Code;
                            firstFailSummary = res.Summary;
                        }

                        if (!batch.ContinueOnError)
                        {
                            bool rolledBack = false;
                            int deletedNewAssets = 0;
                            if (useAtomic && outerUndoGroup >= 0)
                            {
                                var createdAssets = BatchAssetCreationTracker.End();
                                deletedNewAssets = RollbackAtomicMutations(outerUndoGroup, createdAssets);
                                outerUndoGroup = -1;
                                rolledBack = true;
                            }

                            string rbNote = rolledBack
                                ? $" (Rolled back prior {i} step(s)" + (deletedNewAssets > 0 ? $" and removed {deletedNewAssets} newly created asset(s)" : string.Empty) + " cleanly)."
                                : string.Empty;

                            var failResult = CliResult.Fail(
                                firstFailCode,
                                $"Batch failed at step {item.Index}/{prepared.Length} ('{item.Label}'): {res.Summary}{rbNote}",
                                new
                                {
                                    totalSteps = prepared.Length,
                                    completedSteps = i,
                                    failedStep = item.Index,
                                    atomic = useAtomic,
                                    rolledBack,
                                    steps = stepRecords
                                });
                            return (failResult, aggDiag);
                        }
                    }
                }

                if (useAtomic && outerUndoGroup >= 0)
                {
                    BatchAssetCreationTracker.End();
                    Undo.CollapseUndoOperations(outerUndoGroup);
                    Undo.SetCurrentGroupName($"enops batch ({prepared.Length} steps)");
                    outerUndoGroup = -1;
                }
            }
            finally
            {
                UndoMiddleware.IsOuterBatchTransactionActive = false;
                if (useAtomic && outerUndoGroup >= 0)
                    BatchAssetCreationTracker.End();
            }

            var payload = new
            {
                totalSteps = prepared.Length,
                passedSteps = prepared.Length - failedCount,
                failedSteps = failedCount,
                atomic = useAtomic,
                rolledBack = false,
                steps = stepRecords
            };

            if (failedCount > 0)
            {
                return (CliResult.Fail(
                    firstFailCode ?? "batch_partial_failure",
                    $"Batch finished with {failedCount}/{prepared.Length} failed step(s) (first failure at step {firstFailIndex} '{firstFailLabel}': {firstFailSummary}).",
                    payload), aggDiag);
            }

            var okRes = CliResult.Success(
                $"Batch executed all {prepared.Length} step(s) ({(useAtomic ? "atomic UndoGroup" : "non-atomic")}).",
                payload,
                artifacts.Count > 0 ? artifacts.ToArray() : null);
            return (okRes, aggDiag);
        }

        /// <summary>
        /// Reverts the outer UndoGroup and deletes any brand-new disk assets created during the aborted transaction.
        /// </summary>
        private static int RollbackAtomicMutations(int outerUndoGroup, List<string> createdAssets)
        {
            Undo.RevertAllDownToGroup(outerUndoGroup);

            int removed = 0;
            if (createdAssets != null && createdAssets.Count > 0)
            {
                // 按路径深度倒序删除本次事务内刚创建的新资产或新目录，确保先删子文件再删新建父目录
                foreach (var path in createdAssets
                             .OrderByDescending(p => p.Length)
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (AssetDatabase.DeleteAsset(path))
                        removed++;
                }
            }

            return removed;
        }

        #endregion
    }
}
