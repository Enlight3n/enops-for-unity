using System;
using System.Text.Json;

namespace EnOps.Cli
{
    internal static class TextFormatter
    {
        public static int PrintResponseAndGetExitCode(JsonElement resp, bool jsonMode)
        {
            bool ok = resp.TryGetProperty("ok", out var okProp) && okProp.GetBoolean();
            string code = resp.TryGetProperty("code", out var codeProp) && codeProp.ValueKind == JsonValueKind.String
                ? (codeProp.GetString() ?? string.Empty)
                : string.Empty;

            if (jsonMode)
            {
                Console.WriteLine(JsonSerializer.Serialize(resp, new JsonSerializerOptions { WriteIndented = true }));
                return MapExitCode(ok, code);
            }

            string summary = resp.TryGetProperty("summary", out var sumProp) && sumProp.ValueKind == JsonValueKind.String
                ? (sumProp.GetString() ?? (ok ? "OK" : "Failed"))
                : (ok ? "OK" : "Failed");

            if (ok)
                Console.WriteLine(summary);
            else
                Console.Error.WriteLine(string.IsNullOrEmpty(code) ? $"ERROR: {summary}" : $"ERROR [{code}]: {summary}");

            if (resp.TryGetProperty("data", out var dataProp)
                && dataProp.ValueKind != JsonValueKind.Null
                && dataProp.ValueKind != JsonValueKind.Undefined)
            {
                if (dataProp.ValueKind == JsonValueKind.Object
                    && dataProp.TryGetProperty("steps", out var stepsArr)
                    && stepsArr.ValueKind == JsonValueKind.Array)
                {
                    PrintCompactBatchSteps(stepsArr);
                }
                else
                {
                    Console.WriteLine(JsonSerializer.Serialize(dataProp, new JsonSerializerOptions { WriteIndented = true }));
                }
            }

            if (resp.TryGetProperty("artifacts", out var artProp) && artProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var art in artProp.EnumerateArray())
                    Console.WriteLine($"  [artifact] {art.GetString()}");
            }

            if (resp.TryGetProperty("diag", out var diagProp) && diagProp.ValueKind == JsonValueKind.Object)
            {
                if (diagProp.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0)
                {
                    foreach (var err in errs.EnumerateArray())
                        Console.Error.WriteLine("  [diag] " + err.GetString());
                }
            }

            return MapExitCode(ok, code);
        }

        private static void PrintCompactBatchSteps(JsonElement stepsArr)
        {
            int total = stepsArr.GetArrayLength();
            foreach (var s in stepsArr.EnumerateArray())
            {
                int idx = s.TryGetProperty("step", out var sp) && sp.TryGetInt32(out var n) ? n : 0;
                bool sOk = s.TryGetProperty("ok", out var op) && op.GetBoolean();
                double ms = s.TryGetProperty("ms", out var mp) && mp.TryGetDouble(out var d) ? d : 0.0;
                string cmd = s.TryGetProperty("cmd", out var cp) ? (cp.GetString() ?? string.Empty) : string.Empty;
                string sum = s.TryGetProperty("summary", out var sump) ? (sump.GetString() ?? string.Empty) : string.Empty;
                Console.WriteLine($"  [{idx}/{total} {(sOk ? "OK" : "FAIL")} {ms:F2}ms] {cmd} -> {sum}");
            }
        }

        public static int MapExitCode(bool ok, string code)
        {
            if (ok)
                return 0;

            return code switch
            {
                "unknown_command" or "invalid_arg" => 2,
                "editor_not_running" or "reload_timeout" or "timeout" or "editor_starting" or "safe_mode" => 3,
                "blocked_by_dialog" => 4,
                _ => 1
            };
        }
    }
}
