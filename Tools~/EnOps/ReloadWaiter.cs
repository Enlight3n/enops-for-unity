using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace EnOps.Cli
{
    internal static class ReloadWaiter
    {
        public static async Task<(EndpointInfo? Endpoint, string? ErrorCode, string? ErrorMessage)> WaitReadyAsync(
            string projectRoot,
            int waitTimeoutMs,
            int? minEpochExclusive = null,
            CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            EndpointInfo? firstSeen = EndpointLocator.TryRead(projectRoot);

            if (firstSeen == null)
            {
                return (null, "editor_not_running",
                    $"Unity Editor is not running for project '{projectRoot}' (Library/EnOps/endpoint.json not found). Open the project in Unity Editor first.");
            }

            if (!EndpointLocator.IsEditorProcessAlive(firstSeen.Pid))
            {
                return (null, "editor_not_running",
                    $"Stale endpoint.json (PID {firstSeen.Pid} is no longer running). Open '{projectRoot}' in Unity Editor.");
            }

            int baselineEpoch = minEpochExclusive ?? (string.Equals(firstSeen.State, "reloading", StringComparison.OrdinalIgnoreCase)
                ? firstSeen.Epoch - 1
                : -1);

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var ep = EndpointLocator.TryRead(projectRoot);
                if (ep != null)
                {
                    if (!EndpointLocator.IsEditorProcessAlive(ep.Pid))
                        return (null, "editor_not_running", $"Unity Editor process {ep.Pid} exited while waiting.");

                    bool epochSatisfied = baselineEpoch < 0 || ep.Epoch > baselineEpoch;
                    if (string.Equals(ep.State, "ready", StringComparison.OrdinalIgnoreCase) && epochSatisfied)
                        return (ep, null, null);
                }

                if (sw.ElapsedMilliseconds >= waitTimeoutMs)
                    return (null, "reload_timeout", $"Timed out after {waitTimeoutMs}ms waiting for Unity Editor domain reload to finish.");

                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
    }
}
