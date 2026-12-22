using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace EnOps
{
    internal static class MainThreadQueue
    {
        private sealed class QueuedCommand
        {
            public CommandEntry Entry;
            public WireRequest Request;
            public WireBatchRequest BatchRequest;
            public CancellationToken Ct;
            public TaskCompletionSource<(CliResult, DiagnosticsSnapshot)> Tcs;
        }

        private static readonly ConcurrentQueue<QueuedCommand> s_Queue = new ConcurrentQueue<QueuedCommand>();
        private static readonly ConcurrentQueue<TaskCompletionSource<bool>> s_InitWaiters = new ConcurrentQueue<TaskCompletionSource<bool>>();
        private static bool s_Hooked;
        public static double FrameBudgetMs { get; set; } = 8.0;

        public static event Action<string, double, bool> OnCommandExecuted;

        public static void InitializeOnMainThread()
        {
            if (s_Hooked)
                return;
            s_Hooked = true;
            EditorApplication.update += Pump;
        }

        public static Task<(CliResult, DiagnosticsSnapshot)> EnqueueAsync(
            CommandEntry entry,
            WireRequest request,
            CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<(CliResult, DiagnosticsSnapshot)>(TaskCreationOptions.RunContinuationsAsynchronously);
            s_Queue.Enqueue(new QueuedCommand
            {
                Entry = entry,
                Request = request,
                Ct = ct,
                Tcs = tcs
            });

            Wake.Pulse();
            return tcs.Task;
        }

        public static Task<(CliResult, DiagnosticsSnapshot)> EnqueueBatchAsync(
            WireBatchRequest batchRequest,
            CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<(CliResult, DiagnosticsSnapshot)>(TaskCreationOptions.RunContinuationsAsynchronously);
            s_Queue.Enqueue(new QueuedCommand
            {
                BatchRequest = batchRequest,
                Ct = ct,
                Tcs = tcs
            });

            Wake.Pulse();
            return tcs.Task;
        }

        public static Task EnsureRegistryInitializedAsync(CancellationToken ct)
        {
            if (Registry.IsInitialized)
                return Task.CompletedTask;

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (ct.CanBeCanceled)
                ct.Register(() => tcs.TrySetCanceled(ct));

            s_InitWaiters.Enqueue(tcs);
            Wake.Pulse();
            return tcs.Task;
        }

        private static void Pump()
        {
            if (!s_InitWaiters.IsEmpty)
            {
                try
                {
                    Registry.InitializeOnMainThread();
                    while (s_InitWaiters.TryDequeue(out var waiter))
                        waiter.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    while (s_InitWaiters.TryDequeue(out var waiter))
                        waiter.TrySetException(ex);
                }
            }

            if (s_Queue.IsEmpty)
                return;

            var frameSw = Stopwatch.StartNew();
            while (frameSw.Elapsed.TotalMilliseconds < FrameBudgetMs && s_Queue.TryDequeue(out var item))
            {
                _ = ExecuteOneOnMainThreadAsync(item);
            }

            if (!s_Queue.IsEmpty)
            {
                EditorApplication.QueuePlayerLoopUpdate();
                Wake.Pulse();
            }
        }

        private static async Task ExecuteOneOnMainThreadAsync(QueuedCommand item)
        {
            var sw = Stopwatch.StartNew();
            string label = item.BatchRequest != null
                ? $"batch ({item.BatchRequest.Steps.Count} steps)"
                : item.Request.Cmd;
            try
            {
                if (item.BatchRequest != null)
                {
                    var batchRes = await BatchExecutor.ExecuteOnMainThreadAsync(item.BatchRequest, item.Ct);
                    sw.Stop();
                    OnCommandExecuted?.Invoke(label, sw.Elapsed.TotalMilliseconds, batchRes.Result.Ok);
                    item.Tcs.TrySetResult(batchRes);
                    return;
                }

                if (item.Entry.Attribute.PlayMode == PlayModeGate.Play && !EditorApplication.isPlaying)
                {
                    var wrong = CliResult.Fail("wrong_mode", $"Command '{item.Request.Cmd}' requires PlayMode.");
                    item.Tcs.TrySetResult((wrong, null));
                    return;
                }

                if (item.Entry.Attribute.PlayMode == PlayModeGate.Edit && EditorApplication.isPlaying)
                {
                    var wrong = CliResult.Fail("wrong_mode", $"Command '{item.Request.Cmd}' requires EditMode.");
                    item.Tcs.TrySetResult((wrong, null));
                    return;
                }

                var res = await Registry.InvokeThroughPipelineAsync(item.Entry, item.Request, item.Ct);
                sw.Stop();
                OnCommandExecuted?.Invoke(item.Request.Cmd, sw.Elapsed.TotalMilliseconds, res.Result.Ok);
                item.Tcs.TrySetResult(res);
            }
            catch (Exception ex)
            {
                sw.Stop();
                OnCommandExecuted?.Invoke(label, sw.Elapsed.TotalMilliseconds, false);
                item.Tcs.TrySetResult((CliResult.Fail("exception", ex.Message), null));
            }
        }
    }
}
