using System;
using System.Linq;
using System.Threading;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace EnOps.Commands
{
    /// <summary>
    /// UPM package listing, installation ('pkg add'), and removal ('pkg remove') with upfront cross-reload ticket tracking.
    /// </summary>
    internal static class PackageCommands
    {
        #region Package Commands

        /// <summary>
        /// Lists all registered UPM packages in the active project with version, source, and local resolved path.
        /// </summary>
        [CliCommand("pkg list", Summary = "List all registered UPM packages (name, version, source, resolvedPath)")]
        public static CliResult ListPackages([Arg(Pos = 0)] string filter = null)
        {
            var all = PackageInfo.GetAllRegisteredPackages();
            var filtered = all
                .Where(p => string.IsNullOrWhiteSpace(filter)
                            || p.name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
                            || (p.displayName != null && p.displayName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0))
                .OrderBy(p => p.name, StringComparer.OrdinalIgnoreCase)
                .Select(p => new
                {
                    name = p.name,
                    version = p.version,
                    source = p.source.ToString(),
                    resolvedPath = p.resolvedPath
                })
                .ToArray();

            return CliResult.Success($"Listed {filtered.Length} UPM package(s).", filtered);
        }

        /// <summary>
        /// Installs or updates a UPM package by registry ID, versioned ID, git URL, or file: path.
        /// </summary>
        [CliCommand("pkg add", Gate = true, Reload = true, PlayMode = PlayModeGate.Edit, Summary = "Add or update a UPM package by ID, git URL, or file: path (requires --yes)")]
        public static CliResult AddPackage(CliContext ctx, [Arg(Pos = 0)] string identifier)
        {
            if (string.IsNullOrWhiteSpace(identifier))
                return CliResult.Fail("invalid_arg", "Package identifier cannot be empty.");
            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Would install UPM package '{identifier}'.");

            var req = Client.Add(identifier.Trim());
            return TrackPackageRequest(
                req,
                $"Installing UPM package '{identifier}'...",
                r => $"Installed UPM package '{r.Result.name}@{r.Result.version}'.");
        }

        /// <summary>
        /// Removes an installed UPM package by package name.
        /// </summary>
        [CliCommand("pkg remove", Gate = true, Reload = true, PlayMode = PlayModeGate.Edit, Summary = "Remove an installed UPM package by name (requires --yes)")]
        public static CliResult RemovePackage(CliContext ctx, [Arg(Pos = 0)] string packageName)
        {
            if (string.IsNullOrWhiteSpace(packageName))
                return CliResult.Fail("invalid_arg", "Package name cannot be empty.");
            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Would remove UPM package '{packageName}'.");

            var req = Client.Remove(packageName.Trim());
            return TrackPackageRequest(
                req,
                $"Removing UPM package '{packageName}'...",
                r => $"Removed UPM package '{r.PackageIdOrName}'.");
        }

        private static CliResult TrackPackageRequest<TReq>(
            TReq req,
            string pendingSummary,
            Func<TReq, string> formatDirectSuccess) where TReq : Request
        {
            var pending = Tickets.IssueCompileTicket(pendingSummary, out string ticketId);
            int postCompleteTicks = 0;
            var pulseTimer = new Timer(_ => Wake.Pulse(), null, 40, 50);

            void StopPulse()
            {
                try { pulseTimer?.Dispose(); } catch { }
                pulseTimer = null;
            }

            AssemblyReloadEvents.AssemblyReloadCallback onBeforeReload = null;
            onBeforeReload = () =>
            {
                AssemblyReloadEvents.beforeAssemblyReload -= onBeforeReload;
                StopPulse();
            };
            AssemblyReloadEvents.beforeAssemblyReload += onBeforeReload;

            EditorApplication.CallbackFunction poll = null;
            poll = () =>
            {
                if (EditorApplication.isCompiling)
                {
                    EditorApplication.update -= poll;
                    AssemblyReloadEvents.beforeAssemblyReload -= onBeforeReload;
                    StopPulse();
                    return;
                }

                if (!req.IsCompleted)
                    return;

                if (req.Status == StatusCode.Failure)
                {
                    EditorApplication.update -= poll;
                    AssemblyReloadEvents.beforeAssemblyReload -= onBeforeReload;
                    StopPulse();
                    Tickets.SettleCompileTicketDirect(
                        ticketId,
                        ok: false,
                        code: "exception",
                        summary: req.Error != null ? req.Error.message : "PackageManager request failed.");
                    return;
                }

                if (EditorApplication.isUpdating || ++postCompleteTicks < 3)
                    return;

                EditorApplication.update -= poll;
                AssemblyReloadEvents.beforeAssemblyReload -= onBeforeReload;
                StopPulse();

                if (!EditorApplication.isCompiling)
                {
                    Tickets.SettleCompileTicketDirect(
                        ticketId,
                        ok: true,
                        code: null,
                        summary: formatDirectSuccess(req));
                }
            };

            EditorApplication.update += poll;
            Wake.Pulse();
            return pending;
        }

        #endregion
    }
}
