using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace EnOps.Cli
{
    internal static class CatalogReader
    {
        public static int RenderTopLevelHelp(string projectRoot)
        {
            var entries = ReadEntries(projectRoot);
            if (entries == null)
            {
                Console.WriteLine("enops v3 - Batch-Native CLI for Unity (open project in Unity once to generate Library/EnOps/catalog.json)");
                Console.WriteLine("Batch syntax: enops \"<step1>\" \"<step2>\" ... | enops <s1> :: <s2> ... | enops @<plan.enops>");
                Console.WriteLine("Built-ins: enops -h | enops <group> -h | enops find <kw> | enops dialog list/click | enops mcp | enops install");
                return 0;
            }

            var groups = entries
                .GroupBy(e => e.Group, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => $"{g.Key} ({g.Count()})");

            Console.WriteLine("Batch-First: enops \"<step1>\" \"<step2>\" ...  |  enops <s1> :: <s2> ...  |  enops @<plan.enops> [--no-atomic] [--continue-on-error]");
            Console.WriteLine("Groups: " + string.Join(" | ", groups));
            Console.WriteLine("Inspect group: enops <group> -h   |   Search all: enops find <keyword>");
            return 0;
        }

        public static int RenderGroupHelp(string projectRoot, string group)
        {
            var entries = ReadEntries(projectRoot);
            if (entries == null)
            {
                Console.Error.WriteLine("catalog.json not found. Open the Unity project in Editor first.");
                return 3;
            }

            var matches = entries
                .Where(e => string.Equals(e.Group, group, StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.Verb, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (matches.Count == 0)
            {
                Console.Error.WriteLine($"Unknown group '{group}'. Run 'enops -h' to list groups.");
                return 2;
            }

            foreach (var m in matches)
                Console.WriteLine(FormatOneLine(m));

            return 0;
        }

        public static string SearchCommandsText(string projectRoot, string keyword)
        {
            var entries = ReadEntries(projectRoot);
            if (entries == null)
                return "catalog.json not found. Open the Unity project in Editor first.";

            var kw = (keyword ?? string.Empty).Trim();
            var matches = entries
                .Where(e => string.IsNullOrEmpty(kw)
                            || e.Cmd.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                            || e.Summary.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                            || e.Signature.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(e => e.Cmd, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (matches.Count == 0)
                return $"No commands matched '{keyword}'.";

            var sb = new StringBuilder();
            foreach (var m in matches)
                sb.AppendLine(FormatOneLine(m));
            return sb.ToString().TrimEnd();
        }

        private static string FormatOneLine(CatalogItem item)
        {
            var flags = new List<string>();
            if (item.Reload) flags.Add("ticket");
            if (item.Gate) flags.Add("--yes");
            var badge = flags.Count > 0 ? $" [{string.Join(",", flags)}]" : string.Empty;
            return $"enops {item.Signature}{badge}  # {item.Summary}";
        }

        private static readonly CatalogItem[] s_ClientBuiltins =
        {
            new CatalogItem { Cmd = "dialog list", Group = "dialog", Verb = "list", Signature = "dialog list", Summary = "Detect blocking native Win32 modal dialogs out-of-process (works in Safe Mode)" },
            new CatalogItem { Cmd = "dialog click", Group = "dialog", Verb = "click", Signature = "dialog click <button>", Summary = "Click a button on a blocking native Win32 modal dialog" },
            new CatalogItem { Cmd = "editor instances", Group = "editor", Verb = "instances", Signature = "editor instances", Summary = "List all running Unity Editor processes on this machine (including Safe Mode)" },
            new CatalogItem { Cmd = "editor open", Group = "editor", Verb = "open", Signature = "editor open [--batch] [--no-wait]", Summary = "Launch Unity Editor for project (matching ProjectVersion.txt) and wait until ready" },
            new CatalogItem { Cmd = "editor close", Group = "editor", Verb = "close", Signature = "editor close [--force]", Gate = true, Summary = "Close running Unity Editor for this project by PID" },
            new CatalogItem { Cmd = "editor oneshot", Group = "editor", Verb = "oneshot", Signature = "oneshot \"<step1>\" \"<step2>\"... | oneshot @<plan> | oneshot --execute-method <M>", Summary = "Reuse open Editor if running, or auto-boot headless Editor, run batch plan, and exit" },
            new CatalogItem { Cmd = "shell", Group = "shell", Verb = "run", Signature = "shell [--ndjson] [--json]", Summary = "Run warm persistent-TCP REPL or NDJSON stream (~1-3ms per frame)" },
            new CatalogItem { Cmd = "script eval", Group = "script", Verb = "eval", Signature = "script eval <code> [--internals]", Summary = "Compile C# snippet out-of-process via Roslyn 4.3 + eval-cache and execute" },
            new CatalogItem { Cmd = "script run", Group = "script", Verb = "run", Signature = "script run <file.cs> [--args <json>] [--internals]", Summary = "Compile & execute a .cs utility script via eval-cache" },
            new CatalogItem { Cmd = "ticket get", Group = "ticket", Verb = "get", Signature = "ticket get <ticket-id>", Summary = "Read cross-reload ticket status directly from local disk" },
            new CatalogItem { Cmd = "ticket wait", Group = "ticket", Verb = "wait", Signature = "ticket wait <ticket-id>", Summary = "Poll cross-reload ticket file until completion or modal dialog block" }
        };

        private static List<CatalogItem>? ReadEntries(string projectRoot)
        {
            var path = Path.Combine(projectRoot, "Library", "EnOps", "catalog.json");
            if (!File.Exists(path))
                return null;

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (!doc.RootElement.TryGetProperty("commands", out var cmds) || cmds.ValueKind != JsonValueKind.Array)
                    return null;

                var map = new Dictionary<string, CatalogItem>(StringComparer.OrdinalIgnoreCase);
                foreach (var b in s_ClientBuiltins)
                    map[b.Cmd] = b;

                foreach (var el in cmds.EnumerateArray())
                {
                    var cmd = el.GetProperty("cmd").GetString() ?? string.Empty;
                    var parts = cmd.Split(' ', 2);
                    map[cmd] = new CatalogItem
                    {
                        Cmd = cmd,
                        Group = parts[0],
                        Verb = parts.Length > 1 ? parts[1] : string.Empty,
                        Signature = el.TryGetProperty("signature", out var s) ? (s.GetString() ?? cmd) : cmd,
                        Summary = el.TryGetProperty("summary", out var sum) ? (sum.GetString() ?? string.Empty) : string.Empty,
                        Reload = el.TryGetProperty("reload", out var r) && r.GetBoolean(),
                        Gate = el.TryGetProperty("gate", out var g) && g.GetBoolean()
                    };
                }

                return map.Values.OrderBy(x => x.Cmd, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch
            {
                return null;
            }
        }

        private sealed class CatalogItem
        {
            public string Cmd { get; set; } = string.Empty;
            public string Group { get; set; } = string.Empty;
            public string Verb { get; set; } = string.Empty;
            public string Signature { get; set; } = string.Empty;
            public string Summary { get; set; } = string.Empty;
            public bool Reload { get; set; }
            public bool Gate { get; set; }
        }
    }
}
