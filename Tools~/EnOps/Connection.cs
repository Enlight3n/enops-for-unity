using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace EnOps.Cli
{
    internal static class Connection
    {
        #region Fields

        private static int _nextId;
        private static readonly SemaphoreSlim _poolGate = new SemaphoreSlim(1, 1);
        private static TcpClient? _pooledClient;
        private static int _pooledPort;
        private static int _pooledEpoch;
        private static string _pooledToken = string.Empty;

        #endregion

        #region Public API

        /// <summary>
        /// Closes and resets any pooled TCP socket to the Unity Editor.
        /// </summary>
        public static void ClosePooledConnection()
        {
            var old = Interlocked.Exchange(ref _pooledClient, null);
            try { old?.Dispose(); } catch { }
            _pooledPort = 0;
            _pooledEpoch = 0;
            _pooledToken = string.Empty;
        }

        /// <summary>
        /// Sends a single command request frame to the Unity Editor (1-step fast path and reload-ticket commands).
        /// </summary>
        public static Task<JsonElement> ExecuteCommandAsync(
            string projectRoot,
            string cmd,
            Dictionary<string, object?> args,
            int timeoutMs,
            int waitReloadMs,
            bool dryRun,
            bool yes,
            IDialogBackend dialogBackend,
            CancellationToken ct = default)
        {
            var body = new Dictionary<string, object?>
            {
                ["cmd"] = cmd,
                ["args"] = args,
                ["opts"] = new Dictionary<string, object?>
                {
                    ["timeoutMs"] = timeoutMs,
                    ["dryRun"] = dryRun,
                    ["yes"] = yes
                }
            };
            return SendWirePayloadAsync(projectRoot, cmd, body, timeoutMs, waitReloadMs, dialogBackend, ct);
        }

        /// <summary>
        /// Sends a multi-step native batch frame to the Unity Editor for single-turn Two-Phase execution and atomic UndoGroup rollback.
        /// </summary>
        public static Task<JsonElement> ExecuteBatchSegmentAsync(
            string projectRoot,
            List<Dictionary<string, object?>> steps,
            bool atomic,
            bool continueOnError,
            int timeoutMs,
            int waitReloadMs,
            bool dryRun,
            bool yes,
            IDialogBackend dialogBackend,
            CancellationToken ct = default)
        {
            var body = new Dictionary<string, object?>
            {
                ["steps"] = steps,
                ["opts"] = new Dictionary<string, object?>
                {
                    ["timeoutMs"] = timeoutMs,
                    ["atomic"] = atomic,
                    ["continueOnError"] = continueOnError,
                    ["dryRun"] = dryRun,
                    ["yes"] = yes
                }
            };
            return SendWirePayloadAsync(projectRoot, $"batch ({steps.Count} steps)", body, timeoutMs, waitReloadMs, dialogBackend, ct);
        }

        #endregion

        #region Wire Transport & Socket Pool

        /// <summary>
        /// Dispatches a framed JSON request over the pooled loopback TCP connection with cross-reload retry and Win32 modal dialog detection.
        /// </summary>
        private static async Task<JsonElement> SendWirePayloadAsync(
            string projectRoot,
            string label,
            Dictionary<string, object?> reqObj,
            int timeoutMs,
            int waitReloadMs,
            IDialogBackend dialogBackend,
            CancellationToken ct)
        {
            var (ep, errCode, errMsg) = await ReloadWaiter.WaitReadyAsync(projectRoot, waitReloadMs, null, ct).ConfigureAwait(false);
            if (ep == null)
            {
                if (errCode == "editor_not_running")
                    return EditorProcessManager.BuildOfflineDiagnosticFailure(projectRoot, dialogBackend, errMsg ?? "Editor unavailable.");
                return TicketPoller.BuildSyntheticFailure(errCode ?? "editor_not_running", errMsg ?? "Editor unavailable.");
            }

            int reqId = Interlocked.Increment(ref _nextId);
            reqObj["id"] = reqId;
            reqObj["token"] = ep.Token;
            reqObj["proto"] = EndpointLocator.CurrentProto;

            string reqJson = JsonSerializer.Serialize(reqObj);

            await _poolGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // 首次连接遭遇域重载断连时自动等待新 Epoch 就绪并重发一次；超过阈值自动探测阻塞模态弹窗
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        var tcp = await AcquirePooledSocketAsync(ep, timeoutMs, ct).ConfigureAwait(false);
                        var stream = tcp.GetStream();
                        await Framing.WriteFrameAsync(stream, reqJson, ct).ConfigureAwait(false);

                        var readTask = Framing.ReadFrameAsync(stream, ct);
                        var respJson = await WaitWithDialogProbeAsync(readTask, ep.Pid, timeoutMs, dialogBackend, ct).ConfigureAwait(false);
                        if (respJson.Dialog != null)
                        {
                            ClosePooledConnection();
                            return TicketPoller.BuildDialogBlockedResponse(respJson.Dialog);
                        }

                        if (respJson.TimedOut)
                        {
                            ClosePooledConnection();
                            var hint = dialogBackend.IsSupported ? string.Empty : " (Editor may be blocked by a modal dialog)";
                            return TicketPoller.BuildSyntheticFailure("timeout", $"Request '{label}' timed out after {timeoutMs}ms{hint}.");
                        }

                        if (string.IsNullOrEmpty(respJson.Payload))
                            throw new EndOfStreamException("Connection closed by Editor during reload.");

                        using var doc = JsonDocument.Parse(respJson.Payload);
                        var root = doc.RootElement.Clone();

                        if (root.TryGetProperty("pending", out var pendingProp)
                            && pendingProp.ValueKind == JsonValueKind.String)
                        {
                            var ticketId = pendingProp.GetString();
                            if (!string.IsNullOrEmpty(ticketId))
                            {
                                ClosePooledConnection();
                                return await TicketPoller.WaitForTicketAsync(
                                    projectRoot, ticketId, ep.Pid, Math.Max(timeoutMs, waitReloadMs), dialogBackend, ct).ConfigureAwait(false);
                            }
                        }

                        return root;
                    }
                    catch (Exception ex) when (attempt == 0 && (ex is SocketException || ex is IOException || ex is OperationCanceledException) && !ct.IsCancellationRequested)
                    {
                        ClosePooledConnection();
                        var (nextEp, rCode, rMsg) = await ReloadWaiter.WaitReadyAsync(projectRoot, waitReloadMs, ep.Epoch, ct).ConfigureAwait(false);
                        if (nextEp == null)
                            return TicketPoller.BuildSyntheticFailure(rCode ?? "editor_not_running", rMsg ?? ex.Message);
                        ep = nextEp;
                        reqObj["token"] = ep.Token;
                        reqJson = JsonSerializer.Serialize(reqObj);
                    }
                    catch (Exception ex)
                    {
                        ClosePooledConnection();
                        return TicketPoller.BuildSyntheticFailure("editor_not_running", $"Failed communicating with Unity Editor: {ex.Message}");
                    }
                }

                return TicketPoller.BuildSyntheticFailure("editor_not_running", "Failed to reach Unity Editor after reload retry.");
            }
            finally
            {
                _poolGate.Release();
            }
        }

        private static async Task<TcpClient> AcquirePooledSocketAsync(EndpointInfo ep, int timeoutMs, CancellationToken ct)
        {
            if (_pooledClient != null
                && _pooledClient.Connected
                && _pooledPort == ep.Port
                && _pooledEpoch == ep.Epoch
                && string.Equals(_pooledToken, ep.Token, StringComparison.Ordinal))
            {
                var sock = _pooledClient.Client;
                if (!(sock.Poll(0, SelectMode.SelectRead) && sock.Available == 0))
                    return _pooledClient;
            }

            ClosePooledConnection();
            var tcp = new TcpClient();
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(Math.Min(3000, timeoutMs));
            await tcp.ConnectAsync("127.0.0.1", ep.Port, connectCts.Token).ConfigureAwait(false);
            tcp.NoDelay = true;

            _pooledClient = tcp;
            _pooledPort = ep.Port;
            _pooledEpoch = ep.Epoch;
            _pooledToken = ep.Token;
            return tcp;
        }

        private static async Task<(string? Payload, ModalDialogInfo? Dialog, bool TimedOut)> WaitWithDialogProbeAsync(
            Task<string?> readTask,
            int unityPid,
            int timeoutMs,
            IDialogBackend dialogBackend,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            int firstProbeMs = 3000;

            while (!readTask.IsCompleted)
            {
                int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
                if (remaining <= 0)
                    return (null, null, true);

                int slice = Math.Min(remaining, sw.ElapsedMilliseconds < firstProbeMs
                    ? Math.Max(50, firstProbeMs - (int)sw.ElapsedMilliseconds)
                    : 1000);

                var completed = await Task.WhenAny(readTask, Task.Delay(slice, ct)).ConfigureAwait(false);
                if (completed == readTask)
                    return (await readTask.ConfigureAwait(false), null, false);

                if (sw.ElapsedMilliseconds >= firstProbeMs)
                {
                    var modal = dialogBackend.ProbeBlockingDialog(unityPid);
                    if (modal != null)
                        return (null, modal, false);
                }
            }

            return (await readTask.ConfigureAwait(false), null, false);
        }

        #endregion
    }
}
