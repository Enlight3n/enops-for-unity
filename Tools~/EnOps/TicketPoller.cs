using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace EnOps.Cli
{
    internal static class TicketPoller
    {
        public static string GetTicketPath(string projectRoot, string ticketId) =>
            Path.Combine(projectRoot, "Library", "EnOps", "tickets", ticketId + ".json");

        public static JsonElement? TryReadTicket(string projectRoot, string ticketId)
        {
            var path = GetTicketPath(projectRoot, ticketId);
            if (!File.Exists(path))
                return null;

            for (int i = 0; i < 3; i++)
            {
                try
                {
                    var text = File.ReadAllText(path);
                    if (string.IsNullOrWhiteSpace(text))
                        return null;
                    using var doc = JsonDocument.Parse(text);
                    return doc.RootElement.Clone();
                }
                catch
                {
                    Thread.Sleep(10);
                }
            }

            return null;
        }

        public static async Task<JsonElement> WaitForTicketAsync(
            string projectRoot,
            string ticketId,
            int unityPid,
            int timeoutMs,
            IDialogBackend dialogBackend,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            long nextDialogCheckMs = 3000;

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                var ticket = TryReadTicket(projectRoot, ticketId);
                if (ticket.HasValue
                    && ticket.Value.TryGetProperty("state", out var stateProp)
                    && string.Equals(stateProp.GetString(), "done", StringComparison.OrdinalIgnoreCase))
                {
                    return ticket.Value;
                }

                if (unityPid > 0 && !EndpointLocator.IsEditorProcessAlive(unityPid))
                {
                    return BuildSyntheticFailure("editor_not_running", $"Unity Editor (PID {unityPid}) exited while ticket '{ticketId}' was pending.");
                }

                if (sw.ElapsedMilliseconds >= nextDialogCheckMs)
                {
                    nextDialogCheckMs += 2000;
                    var modal = dialogBackend.ProbeBlockingDialog(unityPid);
                    if (modal != null)
                        return BuildDialogBlockedResponse(modal);
                }

                if (sw.ElapsedMilliseconds >= timeoutMs)
                {
                    var hint = dialogBackend.IsSupported ? string.Empty : " (Editor main thread may be blocked by a native modal dialog)";
                    return BuildSyntheticFailure("reload_timeout", $"Ticket '{ticketId}' timed out after {timeoutMs}ms{hint}.");
                }

                await Task.Delay(80, ct).ConfigureAwait(false);
            }
        }

        public static JsonElement BuildDialogBlockedResponse(ModalDialogInfo modal)
        {
            var payload = new
            {
                id = 0,
                ok = false,
                code = "blocked_by_dialog",
                summary = $"Blocked by native modal dialog '{modal.Title}': {modal.Message}",
                data = modal
            };
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(payload));
            return doc.RootElement.Clone();
        }

        public static JsonElement BuildSyntheticFailure(string code, string summary)
        {
            var payload = new
            {
                id = 0,
                ok = false,
                code,
                summary
            };
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(payload));
            return doc.RootElement.Clone();
        }
    }
}
