using System.Collections.Generic;
using System.Threading;

namespace EnOps
{
    public sealed class CliContext
    {
        public int RequestId { get; }
        public string CommandName { get; }
        public Dictionary<string, string> KeyValues { get; }
        public bool DryRun { get; }
        public bool Yes { get; }
        public int TimeoutMs { get; }
        public CancellationToken CancellationToken { get; }

        public CliContext(
            int requestId,
            string commandName,
            Dictionary<string, string> keyValues,
            bool dryRun,
            bool yes,
            int timeoutMs,
            CancellationToken ct)
        {
            RequestId = requestId;
            CommandName = commandName;
            KeyValues = keyValues ?? new Dictionary<string, string>();
            DryRun = dryRun;
            Yes = yes;
            TimeoutMs = timeoutMs;
            CancellationToken = ct;
        }
    }
}
