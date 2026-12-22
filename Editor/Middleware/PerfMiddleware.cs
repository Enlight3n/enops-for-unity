using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace EnOps
{
    internal sealed class PerfMiddleware : ICliMiddleware
    {
        public const double SlowThresholdMs = 50.0;
        private static readonly object s_FileLock = new object();

        public async Task<CliResult> InvokeAsync(CommandEntry entry, CliContext ctx, Func<Task<CliResult>> next)
        {
            long start = Stopwatch.GetTimestamp();
            CliResult result = null;
            try
            {
                result = await next();
                return result;
            }
            finally
            {
                double elapsedMs = (Stopwatch.GetTimestamp() - start) * (1000.0 / Stopwatch.Frequency);
                if (elapsedMs >= SlowThresholdMs)
                {
                    AppendSlowRecord(entry.Name, elapsedMs, result?.Ok ?? false);
                }
            }
        }

        private static void AppendSlowRecord(string cmd, double ms, bool ok)
        {
            try
            {
                var line = JsonConvert.SerializeObject(new
                {
                    ts = DateTime.UtcNow.ToString("O"),
                    cmd,
                    ms = Math.Round(ms, 2),
                    ok
                }) + "\n";

                lock (s_FileLock)
                {
                    File.AppendAllText(EndpointFile.PerfPath, line, new UTF8Encoding(false));
                }
            }
            catch
            {
                // Best-effort O(1) append.
            }
        }
    }
}
