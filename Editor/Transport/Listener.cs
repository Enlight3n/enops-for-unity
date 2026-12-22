using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace EnOps
{
    internal sealed class WireRequest
    {
        public int Id;
        public string Token;
        public int Proto;
        public string Cmd;
        public JObject Args;
        public int TimeoutMs = 30000;
        public bool DryRun;
        public bool Yes;
    }

    internal sealed class Listener
    {
        private readonly string m_ExpectedToken;
        private TcpListener m_TcpListener;
        private CancellationTokenSource m_Cts;

        public Listener(string expectedToken)
        {
            m_ExpectedToken = expectedToken;
        }

        public int Start(int preferredPort)
        {
            m_Cts = new CancellationTokenSource();

            if (preferredPort > 0 && TryBind(preferredPort, out m_TcpListener))
            {
                _ = AcceptLoopAsync(m_TcpListener, m_Cts.Token);
                return preferredPort;
            }

            if (TryBind(0, out m_TcpListener))
            {
                int assigned = ((IPEndPoint)m_TcpListener.LocalEndpoint).Port;
                _ = AcceptLoopAsync(m_TcpListener, m_Cts.Token);
                return assigned;
            }

            return 0;
        }

        public void Stop()
        {
            try { m_Cts?.Cancel(); } catch { }
            try { m_TcpListener?.Stop(); } catch { }
            m_TcpListener = null;
        }

        private static bool TryBind(int port, out TcpListener listener)
        {
            listener = null;
            try
            {
                var l = new TcpListener(IPAddress.Loopback, port);
                l.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                l.Start();
                listener = l;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = HandleClientAsync(client, ct);
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                client.NoDelay = true;
                var stream = client.GetStream();

                while (!ct.IsCancellationRequested)
                {
                    string rawFrame;
                    try
                    {
                        rawFrame = await Framing.ReadFrameAsync(stream, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        break;
                    }

                    if (rawFrame == null)
                        break;

                    var responseJson = await ProcessFrameAsync(rawFrame, ct).ConfigureAwait(false);
                    try
                    {
                        await Framing.WriteFrameAsync(stream, responseJson, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        break;
                    }
                }
            }
        }

        private async Task<string> ProcessFrameAsync(string rawJson, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            int reqId = 0;

            try
            {
                var root = JObject.Parse(rawJson);
                reqId = root.Value<int?>("id") ?? 0;
                int proto = root.Value<int?>("proto") ?? 0;
                string token = root.Value<string>("token") ?? string.Empty;

                if (proto != EndpointFile.CurrentProto)
                {
                    return SerializeWireResponse(reqId, CliResult.Fail(
                        "proto_mismatch",
                        $"Protocol mismatch (client={proto}, editor={EndpointFile.CurrentProto}). Reinstall enops via 'Window -> EnOps -> Open Console -> Install'."),
                        sw.Elapsed.TotalMilliseconds, null);
                }

                if (!Auth.ValidateToken(m_ExpectedToken, token))
                {
                    return SerializeWireResponse(reqId, CliResult.Fail("unauthorized", "Invalid session token."),
                        sw.Elapsed.TotalMilliseconds, null);
                }

                var opts = root["opts"] as JObject;
                int timeoutMs = opts?.Value<int?>("timeoutMs") ?? 30000;
                bool dryRun = opts?.Value<bool?>("dryRun") ?? false;
                bool yes = opts?.Value<bool?>("yes") ?? false;

                if (root["steps"] is JArray stepsArr)
                {
                    if (!Registry.IsInitialized)
                        await MainThreadQueue.EnsureRegistryInitializedAsync(ct).ConfigureAwait(false);

                    var batchReq = new WireBatchRequest
                    {
                        Id = reqId,
                        Token = token,
                        Proto = proto,
                        TimeoutMs = timeoutMs,
                        Atomic = opts?.Value<bool?>("atomic") ?? true,
                        ContinueOnError = opts?.Value<bool?>("continueOnError") ?? false,
                        DryRun = dryRun,
                        Yes = yes
                    };

                    foreach (var el in stepsArr)
                    {
                        if (el is not JObject sObj)
                            continue;
                        batchReq.Steps.Add(new WireBatchStep
                        {
                            Label = sObj.Value<string>("label") ?? sObj.Value<string>("cmd") ?? string.Empty,
                            Cmd = (sObj.Value<string>("cmd") ?? string.Empty).Trim(),
                            Args = sObj["args"] as JObject ?? new JObject(),
                            DryRun = sObj.Value<bool?>("dryRun") ?? false,
                            Yes = sObj.Value<bool?>("yes") ?? false
                        });
                    }

                    var (batchRes, batchDiag) = await MainThreadQueue.EnqueueBatchAsync(batchReq, ct).ConfigureAwait(false);
                    return SerializeWireResponse(reqId, batchRes, sw.Elapsed.TotalMilliseconds, batchDiag);
                }

                var req = new WireRequest
                {
                    Id = reqId,
                    Token = token,
                    Proto = proto,
                    Cmd = (root.Value<string>("cmd") ?? string.Empty).Trim(),
                    Args = root["args"] as JObject ?? new JObject(),
                    TimeoutMs = timeoutMs,
                    DryRun = dryRun,
                    Yes = yes
                };

                if (string.Equals(req.Cmd, "ping", StringComparison.OrdinalIgnoreCase))
                {
                    return SerializeWireResponse(reqId, CliResult.Success("pong", new { epoch = CliBootstrap.Epoch }),
                        sw.Elapsed.TotalMilliseconds, null);
                }

                if (!Registry.IsInitialized)
                {
                    await MainThreadQueue.EnsureRegistryInitializedAsync(ct).ConfigureAwait(false);
                }

                if (!Registry.TryGet(req.Cmd, out var entry))
                {
                    return SerializeWireResponse(reqId, CliResult.Fail(
                        "unknown_command",
                        $"Unknown command '{req.Cmd}'. Use 'enops -h' or 'enops find'."),
                        sw.Elapsed.TotalMilliseconds, null);
                }

                if (entry.Attribute.Gate && !req.Yes && !req.DryRun)
                {
                    return SerializeWireResponse(reqId, CliResult.Fail(
                        "gated",
                        $"Command '{req.Cmd}' has high side-effects and requires '--yes'."),
                        sw.Elapsed.TotalMilliseconds, null);
                }

                if (entry.Attribute.Thread == ThreadAffinity.Any)
                {
                    var (res, diag) = await Registry.InvokeThroughPipelineAsync(entry, req, ct).ConfigureAwait(false);
                    return SerializeWireResponse(reqId, res, sw.Elapsed.TotalMilliseconds, diag);
                }

                var (mainRes, mainDiag) = await MainThreadQueue.EnqueueAsync(entry, req, ct).ConfigureAwait(false);
                return SerializeWireResponse(reqId, mainRes, sw.Elapsed.TotalMilliseconds, mainDiag);
            }
            catch (Exception ex)
            {
                return SerializeWireResponse(reqId, CliResult.Fail("exception", ex.Message), sw.Elapsed.TotalMilliseconds, null);
            }
        }

        private static string SerializeWireResponse(int id, CliResult res, double elapsedMs, DiagnosticsSnapshot diag)
        {
            var obj = new Dictionary<string, object>
            {
                ["id"] = id,
                ["ok"] = res.Ok,
                ["summary"] = res.Summary ?? (res.Ok ? "OK" : "Failed"),
                ["data"] = res.Data,
                ["diag"] = new
                {
                    errors = diag != null ? (IReadOnlyList<string>)diag.Errors : Array.Empty<string>(),
                    logs = diag != null ? (IReadOnlyList<string>)diag.Logs : Array.Empty<string>()
                },
                ["ms"] = Math.Round(elapsedMs, 2),
                ["pending"] = res.PendingTicketId
            };

            if (!res.Ok && !string.IsNullOrEmpty(res.Code))
                obj["code"] = res.Code;
            if (res.Artifacts != null && res.Artifacts.Length > 0)
                obj["artifacts"] = res.Artifacts;

            return JsonConvert.SerializeObject(obj);
        }
    }
}
