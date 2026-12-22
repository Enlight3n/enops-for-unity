using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace EnOps.Commands
{
    internal static class ConsoleAndTicketCommands
    {
        [CliCommand("console status", Thread = ThreadAffinity.Any, Summary = "Return current monotonic console cursor and buffered error/warning counts (zero side-effects)")]
        public static CliResult GetConsoleStatus()
        {
            var s = DiagnosticsMiddleware.GetBufferStatus();
            var data = new
            {
                cursor = s.Cursor,
                buffered = s.Buffered,
                errors = s.Errors,
                warnings = s.Warnings,
                logs = s.Logs
            };
            return CliResult.Success($"Console cursor={s.Cursor} (errors={s.Errors}, warnings={s.Warnings}, logs={s.Logs}).", data);
        }

        [CliCommand("console get", Thread = ThreadAffinity.Any, Summary = "Read buffered Console logs (supports --since <cursor> for clean deltas and --stack for full trace)")]
        public static CliResult GetLogs(
            [Arg] string level = "all",
            [Arg] int count = 50,
            [Arg] string grep = null,
            [Arg] long since = 0,
            [Arg] bool stack = false,
            [Arg] int frames = 5)
        {
            var rawEntries = DiagnosticsMiddleware.GetRecentLogs(count, level, grep, since);
            var status = DiagnosticsMiddleware.GetBufferStatus();
            var entries = rawEntries
                .Select(e =>
                {
                    bool isErr = e.Type == UnityEngine.LogType.Error
                                 || e.Type == UnityEngine.LogType.Exception
                                 || e.Type == UnityEngine.LogType.Assert;
                    string trace = null;
                    if (!string.IsNullOrWhiteSpace(e.StackTrace))
                    {
                        if (stack)
                        {
                            trace = e.StackTrace.Trim();
                        }
                        else if (isErr && frames > 0)
                        {
                            var lines = e.StackTrace
                                .Split(new[] { '\r', '\n' }, System.StringSplitOptions.RemoveEmptyEntries)
                                .Take(frames);
                            trace = string.Join("\n", lines);
                        }
                    }

                    return new
                    {
                        cursor = e.Cursor,
                        time = e.TimestampUtc.ToString("HH:mm:ss.fff"),
                        type = e.Type.ToString(),
                        message = e.Condition,
                        stackTrace = trace
                    };
                })
                .ToArray();

            return CliResult.Success(
                $"Returned {entries.Length} console entry(s) (cursor={status.Cursor}).",
                new { cursor = status.Cursor, entries });
        }

        [CliCommand("console clear", Summary = "Clear buffered Console logs and Unity Console window")]
        public static CliResult ClearLogs()
        {
            DiagnosticsMiddleware.ClearBuffer();
            var logEntriesType = System.Type.GetType("UnityEditor.LogEntries, UnityEditor");
            logEntriesType?.GetMethod("Clear", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)?.Invoke(null, null);
            return CliResult.Success("Cleared console logs.");
        }

        [CliCommand("editor perf", Thread = ThreadAffinity.Any, Summary = "Show top slow commands (>50ms) recorded in perf.ndjson")]
        public static CliResult Perf([Arg] int top = 20)
        {
            if (!File.Exists(EndpointFile.PerfPath))
                return CliResult.Success("No slow commands (>50ms) recorded yet.");

            var items = File.ReadLines(EndpointFile.PerfPath)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(JObject.Parse)
                .GroupBy(j => j.Value<string>("cmd") ?? "")
                .Select(g => new
                {
                    cmd = g.Key,
                    count = g.Count(),
                    maxMs = g.Max(x => x.Value<double>("ms")),
                    avgMs = System.Math.Round(g.Average(x => x.Value<double>("ms")), 2)
                })
                .OrderByDescending(x => x.maxMs)
                .Take(top)
                .ToArray();

            return CliResult.Success($"Top {items.Length} slow command group(s) from perf.ndjson.", items);
        }
    }
}
