using System;
using System.Diagnostics;
using UnityEditor;
using UnityEngine;

namespace EnOps
{
    /// <summary>
    /// Ultra-lean (< 2ms) [InitializeOnLoad] entry point.
    /// Zero directory scans, zero FileSystemWatcher, zero upfront reflection sweeps.
    /// </summary>
    [InitializeOnLoad]
    internal static class CliBootstrap
    {
        private const string TokenKey = "EnOps.v3.Token";
        private const string PortKey = "EnOps.v3.Port";
        private const string EpochKey = "EnOps.v3.Epoch";
        private const string CatalogHashKey = "EnOps.v3.CatalogHash";
        private const string RefsHashKey = "EnOps.v3.RefsHash";

        public static bool IsActive { get; private set; }
        public static int BoundPort { get; private set; }
        public static string SessionToken { get; private set; } = string.Empty;
        public static int Epoch { get; private set; }
        public static double LastInitDurationMs { get; private set; }
        public static string UnityVersion { get; private set; } = string.Empty;

        private static Listener s_Listener;

        static CliBootstrap()
        {
            var sw = Stopwatch.StartNew();

            if (IsExcludedProcess())
                return;

            UnityVersion = Application.unityVersion;
            EndpointFile.InitializeMainThreadPaths();
            EnOpsBuilder.CaptureEditorToolPathsOnMainThread();

            SessionToken = SessionState.GetString(TokenKey, string.Empty);
            if (string.IsNullOrEmpty(SessionToken))
            {
                SessionToken = Guid.NewGuid().ToString("N");
                SessionState.SetString(TokenKey, SessionToken);
            }

            int preferredPort = SessionState.GetInt(PortKey, 0);
            Epoch = SessionState.GetInt(EpochKey, 0) + 1;
            SessionState.SetInt(EpochKey, Epoch);

            Wake.InitializeOnMainThread();
            MainThreadQueue.InitializeOnMainThread();
            DiagnosticsMiddleware.InitializeOnMainThread();
            Tickets.InitializeOnMainThread(Epoch);

            s_Listener = new Listener(SessionToken);
            BoundPort = s_Listener.Start(preferredPort);
            SessionState.SetInt(PortKey, BoundPort);
            IsActive = BoundPort > 0;

            var cachedCatalogHash = SessionState.GetString(CatalogHashKey, string.Empty);
            var cachedRefsHash = SessionState.GetString(RefsHashKey, string.Empty);

            // Finish settling reload tickets BEFORE flipping endpoint state to "ready".
            Tickets.CompleteReloadTicketsOnStartup(Epoch);

            EndpointFile.WriteEndpoint(
                BoundPort,
                SessionToken,
                state: "ready",
                Epoch,
                UnityVersion,
                cachedCatalogHash,
                cachedRefsHash,
                EnOpsBuilder.DotnetExecutablePath,
                EnOpsBuilder.RoslynDirectoryPath);

            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            EditorApplication.quitting += OnEditorQuitting;
            EditorApplication.delayCall += OnIdlePostStartup;

            sw.Stop();
            LastInitDurationMs = sw.Elapsed.TotalMilliseconds;
        }

        private static bool IsExcludedProcess()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
                return true;

            var args = Environment.GetCommandLineArgs();
            bool isBatch = Application.isBatchMode;
            bool hasExplicitEnOps = false;

            for (int i = 0; i < args.Length; i++)
            {
                var a = args[i];
                if (string.Equals(a, "-batchmode", StringComparison.OrdinalIgnoreCase))
                    isBatch = true;
                else if (string.Equals(a, "-enops", StringComparison.OrdinalIgnoreCase))
                    hasExplicitEnOps = true;
                else if (a.IndexOf("AssetImportWorker", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            if (isBatch && !hasExplicitEnOps)
                return true;

            return false;
        }

        private static void OnIdlePostStartup()
        {
            bool changed = CatalogExporter.ExportIfChanged(out var catalogHash, out var refsHash);
            if (changed)
            {
                SessionState.SetString(CatalogHashKey, catalogHash);
                SessionState.SetString(RefsHashKey, refsHash);
                EndpointFile.WriteEndpoint(
                    BoundPort,
                    SessionToken,
                    state: "ready",
                    Epoch,
                    UnityVersion,
                    catalogHash,
                    refsHash,
                    EnOpsBuilder.DotnetExecutablePath,
                    EnOpsBuilder.RoslynDirectoryPath);
            }

            _ = EnOpsBuilder.EnsureBuiltAsync(forceRebuild: false);
        }

        private static void OnBeforeAssemblyReload()
        {
            int nextEpoch = Epoch + 1;
            Tickets.FlushBeforeReload();

            EndpointFile.WriteEndpoint(
                BoundPort,
                SessionToken,
                state: "reloading",
                nextEpoch,
                UnityVersion,
                SessionState.GetString(CatalogHashKey, string.Empty),
                SessionState.GetString(RefsHashKey, string.Empty),
                EnOpsBuilder.DotnetExecutablePath,
                EnOpsBuilder.RoslynDirectoryPath);

            Wake.Shutdown();
            s_Listener?.Stop();
        }

        private static void OnEditorQuitting()
        {
            Wake.Shutdown();
            s_Listener?.Stop();
            EndpointFile.DeleteEndpoint();
        }

        public static void RestartListenerForTest()
        {
            Wake.Shutdown();
            s_Listener?.Stop();
            s_Listener = new Listener(SessionToken);
            BoundPort = s_Listener.Start(BoundPort);
            SessionState.SetInt(PortKey, BoundPort);
            EndpointFile.WriteEndpoint(
                BoundPort,
                SessionToken,
                state: "ready",
                Epoch,
                UnityVersion,
                SessionState.GetString(CatalogHashKey, string.Empty),
                SessionState.GetString(RefsHashKey, string.Empty),
                EnOpsBuilder.DotnetExecutablePath,
                EnOpsBuilder.RoslynDirectoryPath);
        }
    }
}
