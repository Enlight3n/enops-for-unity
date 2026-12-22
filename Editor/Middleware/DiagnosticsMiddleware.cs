using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace EnOps
{
    internal sealed class DiagnosticsSnapshot
    {
        public List<string> Errors = new List<string>();
        public List<string> Logs = new List<string>();
    }

    internal sealed class ConsoleEntry
    {
        public long Cursor;
        public DateTime TimestampUtc;
        public LogType Type;
        public string Condition;
        public string StackTrace;
    }

    internal sealed class DiagnosticsMiddleware : ICliMiddleware
    {
        private const int MaxRingSize = 512;
        private static readonly object s_Lock = new object();
        private static readonly List<ConsoleEntry> s_Ring = new List<ConsoleEntry>(MaxRingSize);
        private static long s_NextCursor;
        private static bool s_Hooked;

        public static void InitializeOnMainThread()
        {
            if (s_Hooked)
                return;
            s_Hooked = true;
            Application.logMessageReceivedThreaded += OnLogReceived;
        }

        public static (long Cursor, int Buffered, int Errors, int Warnings, int Logs) GetBufferStatus()
        {
            lock (s_Lock)
            {
                int err = 0, warn = 0, log = 0;
                for (int i = 0; i < s_Ring.Count; i++)
                {
                    var t = s_Ring[i].Type;
                    if (t == LogType.Error || t == LogType.Exception || t == LogType.Assert) err++;
                    else if (t == LogType.Warning) warn++;
                    else log++;
                }

                return (s_NextCursor, s_Ring.Count, err, warn, log);
            }
        }

        public static List<ConsoleEntry> GetRecentLogs(int maxCount, string levelFilter, string grep, long sinceCursor = 0)
        {
            lock (s_Lock)
            {
                var list = new List<ConsoleEntry>();
                for (int i = s_Ring.Count - 1; i >= 0 && list.Count < maxCount; i--)
                {
                    var item = s_Ring[i];
                    if (item.Cursor <= sinceCursor)
                        break;
                    if (!MatchesLevel(item.Type, levelFilter))
                        continue;
                    if (!string.IsNullOrEmpty(grep)
                        && item.Condition.IndexOf(grep, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    list.Add(item);
                }

                list.Reverse();
                return list;
            }
        }

        public static void ClearBuffer()
        {
            lock (s_Lock)
            {
                s_Ring.Clear();
            }
        }

        public async Task<CliResult> InvokeAsync(CommandEntry entry, CliContext ctx, Func<Task<CliResult>> next)
        {
            var (res, _) = await ExecuteWithSnapshotAsync(entry, ctx, next);
            return res;
        }

        public async Task<(CliResult Result, DiagnosticsSnapshot Snapshot)> ExecuteWithSnapshotAsync(
            CommandEntry entry,
            CliContext ctx,
            Func<Task<CliResult>> next)
        {
            int startIndex;
            lock (s_Lock)
            {
                startIndex = s_Ring.Count;
            }

            var res = await next();
            var snap = new DiagnosticsSnapshot();

            lock (s_Lock)
            {
                if (startIndex > s_Ring.Count)
                    startIndex = 0;

                for (int i = startIndex; i < s_Ring.Count; i++)
                {
                    var e = s_Ring[i];
                    if (e.Type == LogType.Error || e.Type == LogType.Exception || e.Type == LogType.Assert)
                        snap.Errors.Add($"[{e.Type}] {e.Condition}");
                    else
                        snap.Logs.Add($"[{e.Type}] {e.Condition}");
                }
            }

            return (res, snap);
        }

        private static void OnLogReceived(string condition, string stackTrace, LogType type)
        {
            lock (s_Lock)
            {
                if (s_Ring.Count >= MaxRingSize)
                    s_Ring.RemoveAt(0);

                s_Ring.Add(new ConsoleEntry
                {
                    Cursor = ++s_NextCursor,
                    TimestampUtc = DateTime.UtcNow,
                    Type = type,
                    Condition = condition ?? string.Empty,
                    StackTrace = stackTrace ?? string.Empty
                });
            }
        }

        private static bool MatchesLevel(LogType type, string filter)
        {
            if (string.IsNullOrWhiteSpace(filter) || string.Equals(filter, "all", StringComparison.OrdinalIgnoreCase))
                return true;
            if (filter.StartsWith("err", StringComparison.OrdinalIgnoreCase))
                return type == LogType.Error || type == LogType.Exception || type == LogType.Assert;
            if (filter.StartsWith("warn", StringComparison.OrdinalIgnoreCase))
                return type == LogType.Warning;
            return true;
        }
    }
}
