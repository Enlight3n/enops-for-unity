using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace EnOps.Cli
{
    /// <summary>
    /// Batch-Native 3-tool stdio MCP bridge (unity_find, unity_batch, unity_eval).
    /// Enforces multi-step batch submission via 'steps: string[]' and auto-embeds PNG images produced by any 'capture' step.
    /// </summary>
    internal static class McpServer
    {
        #region Public Entry

        public static async Task<int> RunStdioAsync(string projectRoot, IDialogBackend dialogBackend, CancellationToken ct)
        {
            using var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                var trimmed = line.Trim().TrimStart('\uFEFF');
                if (trimmed.Length == 0)
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    await HandleRpcMessageAsync(projectRoot, doc.RootElement, dialogBackend, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    WriteJsonLine(new { jsonrpc = "2.0", id = (object?)null, error = new { code = -32700, message = ex.Message } });
                }
            }

            return 0;
        }

        #endregion

        #region JSON-RPC Dispatch

        private static async Task HandleRpcMessageAsync(
            string projectRoot,
            JsonElement msg,
            IDialogBackend dialogBackend,
            CancellationToken ct)
        {
            bool hasId = msg.TryGetProperty("id", out var idElem);
            string method = msg.TryGetProperty("method", out var mElem) ? (mElem.GetString() ?? string.Empty) : string.Empty;

            if (method == "initialize")
            {
                if (!hasId) return;
                WriteResult(idElem, new
                {
                    protocolVersion = "2024-11-05",
                    capabilities = new { tools = new { } },
                    serverInfo = new { name = "enops-for-unity", version = "3.0.0" }
                });
                return;
            }

            if (method.StartsWith("notifications/", StringComparison.Ordinal))
                return;

            if (method == "tools/list")
            {
                if (!hasId) return;
                WriteResult(idElem, new { tools = GetToolDefinitions() });
                return;
            }

            if (method == "tools/call")
            {
                if (!hasId) return;
                var paramsObj = msg.GetProperty("params");
                var toolName = paramsObj.GetProperty("name").GetString() ?? string.Empty;
                var argsObj = paramsObj.TryGetProperty("arguments", out var a) ? a : default;

                var toolResult = await ExecuteToolAsync(projectRoot, toolName, argsObj, dialogBackend, ct).ConfigureAwait(false);
                WriteResult(idElem, toolResult);
                return;
            }

            if (hasId)
                WriteJsonLine(new { jsonrpc = "2.0", id = idElem, error = new { code = -32601, message = $"Unknown method '{method}'" } });
        }

        private static async Task<object> ExecuteToolAsync(
            string projectRoot,
            string toolName,
            JsonElement args,
            IDialogBackend dialogBackend,
            CancellationToken ct)
        {
            switch (toolName)
            {
                case "unity_find":
                {
                    string kw = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("keyword", out var k)
                        ? (k.GetString() ?? string.Empty)
                        : string.Empty;
                    string text = CatalogReader.SearchCommandsText(projectRoot, kw);
                    return new { content = new object[] { new { type = "text", text } } };
                }

                case "unity_batch":
                {
                    var stepList = new List<string>();
                    if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("steps", out var stepsArr) && stepsArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in stepsArr.EnumerateArray())
                        {
                            var s = el.GetString();
                            if (!string.IsNullOrWhiteSpace(s))
                                stepList.Add(s);
                        }
                    }

                    var batchOpts = new BatchOptions
                    {
                        Atomic = !(args.ValueKind == JsonValueKind.Object && args.TryGetProperty("atomic", out var atP) && atP.ValueKind == JsonValueKind.False),
                        ContinueOnError = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("continueOnError", out var ceP) && ceP.ValueKind == JsonValueKind.True,
                        DryRun = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("dryRun", out var drP) && drP.ValueKind == JsonValueKind.True,
                        Yes = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("yes", out var yP) && yP.ValueKind == JsonValueKind.True
                    };
                    if (batchOpts.ContinueOnError)
                        batchOpts.Atomic = false;

                    var resp = await BatchRunner.ExecuteStepStringsAsync(projectRoot, stepList, batchOpts, dialogBackend, ct).ConfigureAwait(false);
                    bool ok = resp.TryGetProperty("ok", out var okP) && okP.GetBoolean();
                    var contentItems = new List<object>();

                    // 自动内联回传本批次中任意 capture 步骤产出的 PNG 图像，无需单独调用截图工具
                    if (resp.TryGetProperty("artifacts", out var artArr) && artArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var art in artArr.EnumerateArray())
                        {
                            var path = art.GetString();
                            if (!string.IsNullOrEmpty(path)
                                && path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                                && File.Exists(path))
                            {
                                var b64 = Convert.ToBase64String(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false));
                                contentItems.Add(new { type = "image", data = b64, mimeType = "image/png" });
                            }
                        }
                    }

                    contentItems.Add(new { type = "text", text = JsonSerializer.Serialize(resp) });
                    return new
                    {
                        isError = !ok,
                        content = contentItems.ToArray()
                    };
                }

                case "unity_eval":
                {
                    string code = args.GetProperty("code").GetString() ?? string.Empty;
                    bool internals = args.TryGetProperty("internals", out var intP) && intP.GetBoolean();
                    var resp = await Program.RunScriptEvalAsync(projectRoot, code, isFile: false, internals, dryRun: false, 30000, 120000, dialogBackend, ct).ConfigureAwait(false);
                    bool ok = resp.TryGetProperty("ok", out var okP) && okP.GetBoolean();
                    return new
                    {
                        isError = !ok,
                        content = new object[] { new { type = "text", text = JsonSerializer.Serialize(resp) } }
                    };
                }

                default:
                    return new { isError = true, content = new object[] { new { type = "text", text = $"Unknown tool '{toolName}'. Available tools: unity_find, unity_batch, unity_eval." } } };
            }
        }

        private static object[] GetToolDefinitions() => new object[]
        {
            new
            {
                name = "unity_find",
                description = "Search EnOps command signatures locally by keyword (<2ms). Always discover commands before planning a batch.",
                inputSchema = new
                {
                    type = "object",
                    properties = new { keyword = new { type = "string", description = "Keyword or group name (empty lists all)" } }
                }
            },
            new
            {
                name = "unity_batch",
                description = "Execute an ordered batch of 1..N EnOps commands as ONE plan. Always submit all planned steps together instead of calling one-by-one. EditMode batches pre-validate all steps and run atomically in a single UndoGroup (auto-rollback on error). Automatically crosses Domain Reloads/PlayMode and embeds PNG images from any 'capture' step.",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        steps = new
                        {
                            type = "array",
                            items = new { type = "string" },
                            description = "Ordered EnOps command lines, e.g. [\"ops apply scene:/ --file hud.xml\", \"capture game --out Library/EnOps/verify.png\"]"
                        },
                        atomic = new { type = "boolean", description = "Default true: roll back all prior EditMode mutations if any step fails" },
                        continueOnError = new { type = "boolean", description = "Default false: continue executing remaining steps on error (disables atomic)" },
                        dryRun = new { type = "boolean", description = "Validate all steps without mutating" },
                        yes = new { type = "boolean", description = "Confirm gated commands (test/build/delete/pkg/close)" }
                    },
                    required = new[] { "steps" }
                }
            },
            new
            {
                name = "unity_eval",
                description = "Compile (warm Roslyn 4.3 + eval-cache) and run a C# snippet on Unity Editor main thread when declarative 'unity_batch' commands cannot express custom algorithmic logic.",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        code = new { type = "string" },
                        internals = new { type = "boolean" }
                    },
                    required = new[] { "code" }
                }
            }
        };

        private static void WriteResult(JsonElement id, object result) =>
            WriteJsonLine(new { jsonrpc = "2.0", id, result });

        private static void WriteJsonLine(object payload)
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(payload));
            Console.Out.Flush();
        }

        #endregion
    }
}
