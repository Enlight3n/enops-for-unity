using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEditor;
using UnityEditor.Compilation;

namespace EnOps
{
    /// <summary>
    /// 4-branch file-backed cross-reload Ticket state machine (Section 2.2 of v3 specification):
    /// 1. No compile triggered within 2 Editor ticks -> synchronous return (no ticket created).
    /// 2. compilationFinished with Error -> marks ticket 'done' (compile_error) immediately (Unity won't reload).
    /// 3. compilationFinished with 0 errors -> writes warnings, marked 'done' by new domain's [InitializeOnLoad].
    /// 4. PlayMode transition -> marked 'done' on PlayModeStateChange.EnteredPlayMode (covers disabled reload too).
    /// </summary>
    internal sealed class TicketDiagnostics
    {
        [JsonProperty("errors")] public List<string> Errors = new List<string>();
        [JsonProperty("logs")] public List<string> Logs = new List<string>();
    }

    internal sealed class TicketRecord
    {
        [JsonProperty("id")] public string Id;
        [JsonProperty("kind")] public string Kind; // "compile" | "play"
        [JsonProperty("state")] public string State; // "pending" | "awaiting_reload" | "done"
        [JsonProperty("epoch")] public int Epoch;
        [JsonProperty("ok")] public bool Ok;
        [JsonProperty("code")] public string Code;
        [JsonProperty("summary")] public string Summary;
        [JsonProperty("diag")] public TicketDiagnostics Diag = new TicketDiagnostics();

        [JsonIgnore]
        public List<string> Errors
        {
            get => EnsureDiag().Errors;
            set => EnsureDiag().Errors = value ?? new List<string>();
        }

        [JsonIgnore]
        public List<string> Warnings
        {
            get => EnsureDiag().Logs;
            set => EnsureDiag().Logs = value ?? new List<string>();
        }

        private TicketDiagnostics EnsureDiag()
        {
            if (Diag == null)
                Diag = new TicketDiagnostics();
            if (Diag.Errors == null)
                Diag.Errors = new List<string>();
            if (Diag.Logs == null)
                Diag.Logs = new List<string>();
            return Diag;
        }
    }

    internal static class Tickets
    {
        private const string CounterKey = "EnOps.v3.TicketSeq";
        private static readonly object s_Lock = new object();
        private static readonly List<string> s_AccumErrors = new List<string>();
        private static readonly List<string> s_AccumWarnings = new List<string>();
        private static TicketRecord s_ActiveCompileTicket;
        private static TicketRecord s_ActivePlayTicket;
        private static bool s_CompilationStartedObserved;
        private static int s_CurrentEpoch;
        private static bool s_Hooked;

        public static void InitializeOnMainThread(int currentEpoch)
        {
            s_CurrentEpoch = currentEpoch;
            if (s_Hooked)
                return;
            s_Hooked = true;

            CompilationPipeline.compilationStarted += OnCompilationStarted;
            CompilationPipeline.assemblyCompilationFinished += OnAssemblyCompilationFinished;
            CompilationPipeline.compilationFinished += OnCompilationFinished;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        }

        public static async Task<CliResult> RunRefreshWithTwoTickCheckAsync()
        {
            lock (s_Lock)
            {
                s_CompilationStartedObserved = false;
                s_AccumErrors.Clear();
                s_AccumWarnings.Clear();
            }

            AssetDatabase.Refresh();

            if (EditorApplication.isCompiling || s_CompilationStartedObserved)
                return IssueCompileTicket("Compilation started; awaiting completion.");

            // Wait 2 EditorApplication.update ticks because Unity may start compilation 1 frame after Refresh().
            await WaitEditorTicksAsync(2);

            if (EditorApplication.isCompiling || s_CompilationStartedObserved)
                return IssueCompileTicket("Deferred compilation started; awaiting completion.");

            return CliResult.Success("Assets synchronized (no script recompilation needed).");
        }

        public static CliResult IssueCompileTicket(string summary) =>
            IssueCompileTicket(summary, out _);

        public static CliResult IssueCompileTicket(string summary, out string ticketId)
        {
            lock (s_Lock)
            {
                if (s_ActiveCompileTicket != null && s_ActiveCompileTicket.State != "done")
                {
                    ticketId = s_ActiveCompileTicket.Id;
                    return CliResult.Pending(ticketId, summary);
                }

                s_CompilationStartedObserved = false;
                s_AccumErrors.Clear();
                s_AccumWarnings.Clear();
                var rec = CreateRecord("compile", summary);
                s_ActiveCompileTicket = rec;
                SaveRecord(rec);
                ticketId = rec.Id;
                return CliResult.Pending(rec.Id, summary);
            }
        }

        public static void SettleCompileTicketDirect(string ticketId, bool ok, string code, string summary)
        {
            lock (s_Lock)
            {
                if (s_ActiveCompileTicket == null || s_ActiveCompileTicket.Id != ticketId || s_ActiveCompileTicket.State == "done")
                    return;

                s_ActiveCompileTicket.State = "done";
                s_ActiveCompileTicket.Ok = ok;
                s_ActiveCompileTicket.Code = code;
                s_ActiveCompileTicket.Summary = summary;
                SaveRecord(s_ActiveCompileTicket);
                s_ActiveCompileTicket = null;
            }
        }

        public static CliResult IssuePlayModeTicket()
        {
            if (EditorApplication.isPlaying)
                return CliResult.Success("Already in PlayMode.");

            var rec = CreateRecord("play", "Entering PlayMode...");
            lock (s_Lock)
            {
                s_ActivePlayTicket = rec;
                SaveRecord(rec);
            }

            EditorApplication.isPlaying = true;

            // Verify on next tick that Unity didn't abort PlayMode entry due to pre-existing compile errors.
            EditorApplication.delayCall += () =>
            {
                if (!EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isPlaying)
                {
                    lock (s_Lock)
                    {
                        if (s_ActivePlayTicket != null && s_ActivePlayTicket.Id == rec.Id && s_ActivePlayTicket.State != "done")
                        {
                            s_ActivePlayTicket.State = "done";
                            s_ActivePlayTicket.Ok = false;
                            s_ActivePlayTicket.Code = "compile_error";
                            s_ActivePlayTicket.Summary = "Unity refused to enter PlayMode (check compile errors).";
                            SaveRecord(s_ActivePlayTicket);
                            s_ActivePlayTicket = null;
                        }
                    }
                }
            };

            return CliResult.Pending(rec.Id, "Entering PlayMode...");
        }

        public static void CompleteReloadTicketsOnStartup(int newEpoch)
        {
            if (!Directory.Exists(EndpointFile.TicketsDir))
                return;

            foreach (var file in Directory.GetFiles(EndpointFile.TicketsDir, "t-*.json"))
            {
                try
                {
                    var raw = File.ReadAllText(file);
                    if (raw.IndexOf("\"state\": \"done\"", StringComparison.Ordinal) >= 0)
                        continue;

                    var rec = JsonConvert.DeserializeObject<TicketRecord>(raw);
                    if (rec == null || rec.State == "done")
                        continue;

                    if (rec.Kind == "compile" && newEpoch > rec.Epoch)
                    {
                        rec.State = "done";
                        rec.Ok = rec.Errors.Count == 0;
                        rec.Code = rec.Ok ? null : "compile_error";
                        rec.Summary = rec.Ok
                            ? $"Compilation and domain reload succeeded (epoch {newEpoch}, {rec.Warnings.Count} warning(s))."
                            : $"Compilation failed with {rec.Errors.Count} error(s).";
                        SaveRecord(rec);
                    }
                    else if (rec.Kind == "play" && EditorApplication.isPlaying)
                    {
                        rec.State = "done";
                        rec.Ok = true;
                        rec.Summary = "Entered PlayMode.";
                        SaveRecord(rec);
                    }
                }
                catch
                {
                    // Skip malformed ticket files.
                }
            }
        }

        public static void FlushBeforeReload()
        {
            lock (s_Lock)
            {
                if (s_ActiveCompileTicket != null && s_ActiveCompileTicket.State != "done")
                {
                    s_ActiveCompileTicket.State = "awaiting_reload";
                    SaveRecord(s_ActiveCompileTicket);
                }

                if (s_ActivePlayTicket != null && s_ActivePlayTicket.State != "done")
                    SaveRecord(s_ActivePlayTicket);
            }
        }

        public static TicketRecord TryRead(string ticketId)
        {
            var path = GetTicketPath(ticketId);
            if (!File.Exists(path))
                return null;
            return JsonConvert.DeserializeObject<TicketRecord>(File.ReadAllText(path));
        }

        private static void OnCompilationStarted(object context)
        {
            lock (s_Lock)
            {
                s_CompilationStartedObserved = true;
                s_AccumErrors.Clear();
                s_AccumWarnings.Clear();
            }
        }

        private static void OnAssemblyCompilationFinished(string assemblyPath, CompilerMessage[] messages)
        {
            if (messages == null || messages.Length == 0)
                return;

            lock (s_Lock)
            {
                for (int i = 0; i < messages.Length; i++)
                {
                    var m = messages[i];
                    var formatted = $"{m.file}({m.line},{m.column}): {m.type} {m.message}";
                    if (m.type == CompilerMessageType.Error)
                        s_AccumErrors.Add(formatted);
                    else if (m.type == CompilerMessageType.Warning)
                        s_AccumWarnings.Add(formatted);
                }
            }
        }

        private static void OnCompilationFinished(object context)
        {
            lock (s_Lock)
            {
                if (s_ActiveCompileTicket == null || s_ActiveCompileTicket.State == "done")
                    return;

                s_ActiveCompileTicket.Errors = new List<string>(s_AccumErrors);
                s_ActiveCompileTicket.Warnings = new List<string>(s_AccumWarnings);

                if (s_AccumErrors.Count > 0)
                {
                    // Unity will NOT perform a Domain Reload when compilation fails -> settle immediately!
                    s_ActiveCompileTicket.State = "done";
                    s_ActiveCompileTicket.Ok = false;
                    s_ActiveCompileTicket.Code = "compile_error";
                    s_ActiveCompileTicket.Summary = $"Compilation failed with {s_AccumErrors.Count} error(s).";
                    SaveRecord(s_ActiveCompileTicket);
                    s_ActiveCompileTicket = null;
                }
                else
                {
                    // Zero errors -> Domain Reload will follow and [InitializeOnLoad] will mark done.
                    s_ActiveCompileTicket.State = "awaiting_reload";
                    s_ActiveCompileTicket.Summary = "Compilation succeeded; reloading domain...";
                    SaveRecord(s_ActiveCompileTicket);
                }
            }
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange change)
        {
            if (change != PlayModeStateChange.EnteredPlayMode)
                return;

            lock (s_Lock)
            {
                if (s_ActivePlayTicket != null && s_ActivePlayTicket.State != "done")
                {
                    s_ActivePlayTicket.State = "done";
                    s_ActivePlayTicket.Ok = true;
                    s_ActivePlayTicket.Summary = "Entered PlayMode.";
                    SaveRecord(s_ActivePlayTicket);
                    s_ActivePlayTicket = null;
                }
            }

            CompleteReloadTicketsOnStartup(s_CurrentEpoch);
        }

        private static TicketRecord CreateRecord(string kind, string summary)
        {
            int seq = SessionState.GetInt(CounterKey, 0) + 1;
            SessionState.SetInt(CounterKey, seq);
            return new TicketRecord
            {
                Id = $"t-{seq}",
                Kind = kind,
                State = "pending",
                Epoch = s_CurrentEpoch,
                Ok = false,
                Summary = summary
            };
        }

        private static void SaveRecord(TicketRecord rec)
        {
            EndpointFile.AtomicWriteText(GetTicketPath(rec.Id), JsonConvert.SerializeObject(rec, Formatting.Indented));
        }

        private static string GetTicketPath(string id) =>
            Path.Combine(EndpointFile.TicketsDir, id + ".json");

        private static Task WaitEditorTicksAsync(int tickCount)
        {
            var tcs = new TaskCompletionSource<bool>();
            int remaining = tickCount;
            EditorApplication.CallbackFunction handler = null;
            handler = () =>
            {
                if (--remaining <= 0)
                {
                    EditorApplication.update -= handler;
                    tcs.TrySetResult(true);
                }
            };
            EditorApplication.update += handler;
            Wake.Pulse();
            return tcs.Task;
        }
    }
}
