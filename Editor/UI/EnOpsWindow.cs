using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace EnOps
{
    /// <summary>
    /// Built-in 3-pane Window -> EnOps console:
    /// 1. Status bar + one-click Install enops to PATH & P0 Benchmark trigger
    /// 2. Instant fuzzy command explorer across all groups
    /// 3. Live execution feed & interactive REPL input
    /// </summary>
    public sealed class EnOpsWindow : EditorWindow
    {
        private TextField m_SearchField;
        private ScrollView m_CommandListScroll;
        private ScrollView m_LogScroll;
        private TextField m_ReplInput;
        private Label m_StatusLabel;

        [MenuItem("Window/EnOps/Open Console", priority = 3030)]
        public static void Open()
        {
            var wnd = GetWindow<EnOpsWindow>("EnOps");
            wnd.minSize = new Vector2(680, 420);
            wnd.Show();
        }

        private void OnEnable()
        {
            MainThreadQueue.OnCommandExecuted += OnCommandExecuted;
        }

        private void OnDisable()
        {
            MainThreadQueue.OnCommandExecuted -= OnCommandExecuted;
        }

        public void CreateGUI()
        {
            var root = rootVisualElement;
            root.style.paddingLeft = 8;
            root.style.paddingRight = 8;
            root.style.paddingTop = 6;
            root.style.paddingBottom = 6;

            // Top status & quick actions bar
            var topBar = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, marginBottom = 6 } };
            m_StatusLabel = new Label(BuildStatusText()) { style = { flexGrow = 1, unityFontStyleAndWeight = FontStyle.Bold } };
            topBar.Add(m_StatusLabel);

            var btnInstall = new Button(OnClickInstall) { text = "Install enops to PATH" };
            var btnCopyRule = new Button(OnClickCopyOnboarding) { text = "Copy AI Rule" };
            topBar.Add(btnInstall);
            topBar.Add(btnCopyRule);
            root.Add(topBar);

            // Split body: Left command search, Right execution feed
            var body = new VisualElement { style = { flexDirection = FlexDirection.Row, flexGrow = 1 } };

            var leftPane = new VisualElement { style = { width = 300, marginRight = 8 } };
            m_SearchField = new TextField { value = string.Empty };
            m_SearchField.RegisterValueChangedCallback(evt => RefreshCommandList(evt.newValue));
            leftPane.Add(new Label("Command Explorer (click to prefill REPL)"));
            leftPane.Add(m_SearchField);

            m_CommandListScroll = new ScrollView { style = { flexGrow = 1, marginTop = 4 } };
            leftPane.Add(m_CommandListScroll);
            body.Add(leftPane);

            var rightPane = new VisualElement { style = { flexGrow = 1 } };
            rightPane.Add(new Label("Execution Stream & Interactive REPL"));
            m_LogScroll = new ScrollView { style = { flexGrow = 1, marginTop = 4, marginBottom = 6 } };
            rightPane.Add(m_LogScroll);

            var replRow = new VisualElement { style = { flexDirection = FlexDirection.Row } };
            m_ReplInput = new TextField { value = "editor snapshot :: scene list :: console status", style = { flexGrow = 1 } };
            var btnRun = new Button(ExecuteReplLine) { text = "Run Batch" };
            replRow.Add(m_ReplInput);
            replRow.Add(btnRun);
            rightPane.Add(replRow);

            body.Add(rightPane);
            root.Add(body);

            RefreshCommandList(string.Empty);
        }

        private string BuildStatusText() =>
            $"● Active  |  127.0.0.1:{CliBootstrap.BoundPort}  |  Epoch {CliBootstrap.Epoch}  |  Init {CliBootstrap.LastInitDurationMs:F2}ms  |  SignalTick={(Wake.HasNativeSignalTick ? "Yes" : "Fallback")}";

        private void RefreshCommandList(string filter)
        {
            if (m_CommandListScroll == null)
                return;

            m_CommandListScroll.Clear();
            var kw = (filter ?? string.Empty).Trim();
            var commands = Registry.GetAll()
                .Where(c => !c.Attribute.Internal)
                .Where(c => string.IsNullOrEmpty(kw)
                            || c.Name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                            || c.Attribute.Summary.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase);

            foreach (var c in commands)
            {
                var cmdCopy = c;
                var btn = new Button(() =>
                {
                    if (m_ReplInput != null)
                        m_ReplInput.value = cmdCopy.Name;
                })
                {
                    text = c.Signature,
                    tooltip = c.Attribute.Summary,
                    style = { unityTextAlign = TextAnchor.MiddleLeft }
                };
                m_CommandListScroll.Add(btn);
            }
        }

        private async void ExecuteReplLine()
        {
            var line = m_ReplInput?.value?.Trim();
            if (string.IsNullOrEmpty(line))
                return;

            var allTokens = TokenizeQuoteAware(line);
            var stepTokenLists = new List<List<string>>();
            var cur = new List<string>();
            foreach (var tok in allTokens)
            {
                if (tok == "::")
                {
                    if (cur.Count > 0)
                    {
                        stepTokenLists.Add(cur);
                        cur = new List<string>();
                    }
                }
                else
                {
                    cur.Add(tok);
                }
            }

            if (cur.Count > 0)
                stepTokenLists.Add(cur);

            var batchReq = new WireBatchRequest { Id = 1, Atomic = true };

            foreach (var parts in stepTokenLists)
            {
                string stepText = string.Join(" ", parts);
                string cmdName = parts.Count >= 2 && !parts[1].StartsWith("-", StringComparison.Ordinal) && !parts[1].Contains("=")
                    ? $"{parts[0]} {parts[1]}"
                    : parts[0];

                int start = cmdName.Contains(" ") ? 2 : 1;
                var pos = new JArray();
                var kv = new JObject();
                var argsObj = new JObject();
                bool yes = false;
                bool dryRun = false;

                for (int i = start; i < parts.Count; i++)
                {
                    var tok = parts[i];
                    if (tok == "--yes") { yes = true; continue; }
                    if (tok == "--dry-run") { dryRun = true; continue; }
                    if (tok.StartsWith("--", StringComparison.Ordinal))
                    {
                        var key = tok.Substring(2);
                        var val = (i + 1 < parts.Count && !parts[i + 1].StartsWith("--", StringComparison.Ordinal)) ? parts[++i] : "true";
                        argsObj[key] = val;
                    }
                    else if (tok.Contains("=") && (char.IsLetter(tok[0]) || tok[0] == '_'))
                    {
                        var idx = tok.IndexOf('=');
                        var k = tok.Substring(0, idx);
                        var v = tok.Substring(idx + 1);
                        kv[k] = v;
                        argsObj[k] = v;
                    }
                    else
                    {
                        pos.Add(tok);
                    }
                }

                argsObj["_"] = pos;
                if (kv.Count > 0) argsObj["__kv"] = kv;
                batchReq.Steps.Add(new WireBatchStep { Label = stepText, Cmd = cmdName, Args = argsObj, Yes = yes, DryRun = dryRun });
            }

            if (batchReq.Steps.Count == 0)
                return;

            var (res, _) = await BatchExecutor.ExecuteOnMainThreadAsync(batchReq, default);
            AppendLog($"> enops {line}\n  {res.Summary}" + (res.Data != null ? "\n  " + JsonConvert.SerializeObject(res.Data) : string.Empty), !res.Ok);
        }

        private static List<string> TokenizeQuoteAware(string line)
        {
            var tokens = new List<string>();
            var sb = new System.Text.StringBuilder();
            bool inQuotes = false;
            char qChar = '"';

            for (int i = 0; i < line.Length; i++)
            {
                char ch = line[i];
                if (inQuotes)
                {
                    if (ch == '\\' && i + 1 < line.Length && line[i + 1] == qChar)
                    {
                        sb.Append(qChar);
                        i++;
                    }
                    else if (ch == qChar)
                    {
                        inQuotes = false;
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                }
                else if (ch == '"' || ch == '\'')
                {
                    inQuotes = true;
                    qChar = ch;
                }
                else if (char.IsWhiteSpace(ch))
                {
                    if (sb.Length > 0)
                    {
                        tokens.Add(sb.ToString());
                        sb.Clear();
                    }
                }
                else
                {
                    sb.Append(ch);
                }
            }

            if (sb.Length > 0)
                tokens.Add(sb.ToString());

            return tokens;
        }

        private void OnCommandExecuted(string cmd, double ms, bool ok)
        {
            var tag = ms >= PerfMiddleware.SlowThresholdMs ? $"[SlowCmd {ms:F1}ms]" : $"[{ms:F1}ms]";
            AppendLog($"{tag} {cmd} -> {(ok ? "OK" : "FAIL")}", !ok);
            if (m_StatusLabel != null)
                m_StatusLabel.text = BuildStatusText();
        }

        private void AppendLog(string text, bool isError)
        {
            if (m_LogScroll == null)
                return;

            var lbl = new Label(text)
            {
                style =
                {
                    whiteSpace = WhiteSpace.Normal,
                    color = isError ? new Color(0.95f, 0.35f, 0.35f) : StyleKeyword.Null,
                    marginBottom = 3
                }
            };
            m_LogScroll.Add(lbl);
        }

        private void OnClickInstall()
        {
            bool ok = EnOpsBuilder.InstallToUserPath(out var msg);
            AppendLog(ok ? $"[Install] {msg}" : $"[Install Failed] {msg}", !ok);
        }

        private void OnClickCopyOnboarding()
        {
            EditorGUIUtility.systemCopyBuffer =
                "EnOps is a Batch-Native Unity automation engine: NEVER run commands one-by-one across separate turns when steps can be planned together. Submit multi-step plans in ONE atomic batch call: `enops \"<step1>\" \"<step2>\" ...` (or `enops <s1> :: <s2>` or `enops @plan.enops`; MCP: `unity_batch` with `steps: [...]`). EditMode batches pre-validate all steps upfront and run inside a single UndoGroup with automatic rollback on failure. Use `enops -h`, `enops <group> -h`, and `enops find <kw>` to discover commands locally, `ops apply <targetUri> --file <xml>` for hierarchy creation/patching, and `ops set <targetUri> key=value` for property mutations.";
            AppendLog("[Copied] Batch-First AI onboarding rule copied to clipboard.", false);
        }
    }
}
