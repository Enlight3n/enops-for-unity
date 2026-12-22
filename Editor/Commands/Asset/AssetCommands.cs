using System.Collections.Generic;
using System.IO;
using System.Linq;
using GameObjectOps;
using UnityEditor;

namespace EnOps.Commands
{
    internal static class AssetCommands
    {
        [CliCommand("asset find", Summary = "Search AssetDatabase using standard Unity filter syntax (e.g. 't:Material Hero')")]
        public static CliResult Find([Arg(Pos = 0)] string filter = "", [Arg] string folder = null, [Arg] int limit = 100)
        {
            var guids = string.IsNullOrWhiteSpace(folder)
                ? AssetDatabase.FindAssets(filter)
                : AssetDatabase.FindAssets(filter, new[] { folder });

            var items = guids
                .Take(limit)
                .Select(g => new { guid = g, path = AssetDatabase.GUIDToAssetPath(g) })
                .ToArray();

            return CliResult.Success($"Found {items.Length} asset(s) (total matches={guids.Length}).", items);
        }

        [CliCommand("asset info", Summary = "Inspect asset GUID, main type, and file metadata")]
        public static CliResult Info([Arg(Pos = 0)] string path)
        {
            ObjectResolver.EnsureAssetFreshOnDemand(path);
            var guid = AssetDatabase.AssetPathToGUID(path);
            var mainType = AssetDatabase.GetMainAssetTypeAtPath(path);
            if (string.IsNullOrEmpty(guid) || mainType == null)
                return CliResult.Fail("not_found", $"Asset not found at '{path}'.");

            return CliResult.Success($"{path} ({mainType.Name}, guid={guid})", new
            {
                path,
                guid,
                type = mainType.FullName
            });
        }

        [CliCommand("asset deps", Summary = "List assets that the target asset depends on")]
        public static CliResult Deps([Arg(Pos = 0)] string path, [Arg] bool recursive = false)
        {
            var deps = AssetDatabase.GetDependencies(path, recursive)
                .Where(p => !string.Equals(p, path, System.StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p)
                .ToArray();
            return CliResult.Success($"{deps.Length} dependency(s) for '{path}'.", deps);
        }

        [CliCommand("asset import", Summary = "Import or reimport a specific asset path without full project refresh")]
        public static CliResult Import([Arg(Pos = 0)] string path)
        {
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            return CliResult.Success($"Imported '{path}'.");
        }

        [CliCommand("asset mkdir", Mutates = true, Summary = "Create folder path inside Assets/")]
        public static CliResult Mkdir([Arg(Pos = 0)] string path)
        {
            var full = Path.Combine(EndpointFile.ProjectRoot, path);
            Directory.CreateDirectory(full);
            AssetDatabase.ImportAsset(path.Replace('\\', '/'));
            return CliResult.Success($"Created folder '{path}'.");
        }

        [CliCommand("asset move", Summary = "Move or rename an asset preserving its GUID and references")]
        public static CliResult Move(CliContext ctx, [Arg(Pos = 0)] string source, [Arg(Pos = 1)] string dest)
        {
            var validation = AssetDatabase.ValidateMoveAsset(source, dest);
            if (!string.IsNullOrEmpty(validation))
                return CliResult.Fail("invalid_arg", validation);
            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Validated move '{source}' -> '{dest}'.");

            var err = AssetDatabase.MoveAsset(source, dest);
            return string.IsNullOrEmpty(err)
                ? CliResult.Success($"Moved '{source}' -> '{dest}' (rollback=unsupported).")
                : CliResult.Fail("exception", err);
        }

        [CliCommand("asset copy", Mutates = true, Summary = "Duplicate an asset to a new path")]
        public static CliResult Copy(CliContext ctx, [Arg(Pos = 0)] string source, [Arg(Pos = 1)] string dest)
        {
            if (!File.Exists(Path.Combine(EndpointFile.ProjectRoot, source)))
                return CliResult.Fail("not_found", $"Source asset '{source}' does not exist.");
            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Validated copy '{source}' -> '{dest}'.");

            bool ok = AssetDatabase.CopyAsset(source, dest);
            return ok
                ? CliResult.Success($"Copied '{source}' -> '{dest}'.")
                : CliResult.Fail("exception", $"Failed to copy '{source}' to '{dest}'.");
        }

        [CliCommand("asset delete", Gate = true, Summary = "Delete an asset (requires --yes; supports --dry-run)")]
        public static CliResult Delete(CliContext ctx, [Arg(Pos = 0)] string path)
        {
            if (string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path)))
                return CliResult.Fail("not_found", $"Asset '{path}' not found.");
            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Would delete '{path}'.");

            bool ok = AssetDatabase.DeleteAsset(path);
            return ok
                ? CliResult.Success($"Deleted '{path}' (irreversible).")
                : CliResult.Fail("exception", $"Failed to delete '{path}'.");
        }

        [CliCommand("asset create", Mutates = true, PlayMode = PlayModeGate.Edit, Summary = "Create a ScriptableObject (or RenderTexture) .asset file with optional key=val properties")]
        public static CliResult Create(
            CliContext ctx,
            [Arg(Pos = 0)] string path,
            [Arg(Pos = 1)] string type,
            Dictionary<string, string> kv = null)
        {
            var normalized = path.Replace('\\', '/');
            var resolvedType = TypeCacheRegistry.ResolveType(type);
            if (resolvedType == null)
                return CliResult.Fail("not_found", $"Type '{type}' could not be resolved.");

            UnityEngine.Object inst;
            if (typeof(UnityEngine.ScriptableObject).IsAssignableFrom(resolvedType) && !resolvedType.IsAbstract)
            {
                inst = UnityEngine.ScriptableObject.CreateInstance(resolvedType);
            }
            else if (resolvedType == typeof(UnityEngine.RenderTexture))
            {
                inst = new UnityEngine.RenderTexture(256, 256, 16);
            }
            else
            {
                return CliResult.Fail("invalid_arg", $"Type '{resolvedType.FullName}' is not a concrete ScriptableObject or RenderTexture (use 'mat create' for Materials or 'ops apply' for Prefabs).");
            }

            try
            {
                if (kv != null)
                {
                    foreach (var pair in kv)
                        SerializedWriter.Set(inst, pair.Key, pair.Value);
                }

                if (ctx.DryRun)
                {
                    UnityEngine.Object.DestroyImmediate(inst);
                    return CliResult.Success($"[dry-run] Validated asset '{normalized}' of type '{resolvedType.FullName}'.");
                }

                var fullDir = Path.GetDirectoryName(Path.Combine(EndpointFile.ProjectRoot, normalized));
                if (!string.IsNullOrEmpty(fullDir) && !Directory.Exists(fullDir))
                    Directory.CreateDirectory(fullDir);

                AssetDatabase.CreateAsset(inst, normalized);
                AssetDatabase.SaveAssets();
                return CliResult.Success(
                    $"Created '{normalized}' ({resolvedType.Name}).",
                    new { path = normalized, type = resolvedType.FullName, guid = AssetDatabase.AssetPathToGUID(normalized) });
            }
            catch
            {
                if (inst != null && string.IsNullOrEmpty(AssetDatabase.GetAssetPath(inst)))
                    UnityEngine.Object.DestroyImmediate(inst);
                throw;
            }
        }

        [CliCommand("asset refs", Summary = "Find all assets (Prefabs, Scenes, Materials, ScriptableObjects) that reference the target asset")]
        public static CliResult Refs([Arg(Pos = 0)] string path, [Arg] string folder = "Assets", [Arg] int limit = 200)
        {
            var normalized = path.Replace('\\', '/');
            ObjectResolver.EnsureAssetFreshOnDemand(normalized);
            var targetGuid = AssetDatabase.AssetPathToGUID(normalized);
            if (string.IsNullOrEmpty(targetGuid))
                return CliResult.Fail("not_found", $"Asset not found at '{normalized}'.");

            var searchFolders = string.IsNullOrWhiteSpace(folder) ? new[] { "Assets" } : new[] { folder.Replace('\\', '/') };
            var candidateGuids = AssetDatabase.FindAssets("t:Prefab t:Scene t:ScriptableObject t:Material t:AnimatorController", searchFolders);
            var referrers = new System.Collections.Generic.List<string>();

            for (int i = 0; i < candidateGuids.Length && referrers.Count < limit; i++)
            {
                var candidatePath = AssetDatabase.GUIDToAssetPath(candidateGuids[i]);
                if (string.IsNullOrEmpty(candidatePath) || string.Equals(candidatePath, normalized, System.StringComparison.OrdinalIgnoreCase))
                    continue;

                var deps = AssetDatabase.GetDependencies(candidatePath, recursive: false);
                for (int d = 0; d < deps.Length; d++)
                {
                    if (string.Equals(deps[d], normalized, System.StringComparison.OrdinalIgnoreCase))
                    {
                        referrers.Add(candidatePath);
                        break;
                    }
                }
            }

            referrers.Sort(System.StringComparer.OrdinalIgnoreCase);
            return CliResult.Success($"Found {referrers.Count} asset(s) referencing '{normalized}'.", referrers);
        }

        [CliCommand("asset export-pkg", PlayMode = PlayModeGate.Edit, Summary = "Export one or more Assets/... paths (comma/pipe-separated) to a .unitypackage archive")]
        public static CliResult ExportUnityPackage(
            CliContext ctx,
            [Arg(Pos = 0)] string outPath,
            [Arg(Pos = 1)] string assetPaths,
            [Arg] bool noDeps = false)
        {
            if (string.IsNullOrWhiteSpace(outPath) || string.IsNullOrWhiteSpace(assetPaths))
                return CliResult.Fail("invalid_arg", "Usage: enops asset export-pkg <out.unitypackage> <Assets/Path1[,Assets/Path2...]> [--no-deps]");

            var roots = assetPaths
                .Split(new[] { ',', '|' }, System.StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim().Replace('\\', '/'))
                .ToArray();

            foreach (var r in roots)
            {
                if (string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(r)))
                    return CliResult.Fail("not_found", $"Export source path '{r}' not found in AssetDatabase.");
            }

            var fullOut = Path.IsPathRooted(outPath) ? outPath : Path.GetFullPath(Path.Combine(EndpointFile.ProjectRoot, outPath));
            if (!fullOut.EndsWith(".unitypackage", System.StringComparison.OrdinalIgnoreCase))
                fullOut += ".unitypackage";

            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Would export {roots.Length} root path(s) to '{fullOut}' (includeDeps={!noDeps}).");

            var dir = Path.GetDirectoryName(fullOut);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var opts = ExportPackageOptions.Recurse | (noDeps ? ExportPackageOptions.Default : ExportPackageOptions.IncludeDependencies);
            AssetDatabase.ExportPackage(roots, fullOut, opts);
            long sizeBytes = File.Exists(fullOut) ? new FileInfo(fullOut).Length : 0;

            return CliResult.Success(
                $"Exported {roots.Length} root(s) -> '{fullOut}' ({sizeBytes} bytes).",
                new { path = fullOut, bytes = sizeBytes, roots, includeDependencies = !noDeps },
                new[] { fullOut });
        }

        [CliCommand("asset import-pkg", Gate = true, Reload = true, PlayMode = PlayModeGate.Edit, Summary = "Silently import a .unitypackage archive into the project (requires --yes)")]
        public static async System.Threading.Tasks.Task<CliResult> ImportUnityPackageAsync(
            CliContext ctx,
            [Arg(Pos = 0)] string packagePath)
        {
            var fullPkg = Path.IsPathRooted(packagePath)
                ? packagePath
                : Path.GetFullPath(Path.Combine(EndpointFile.ProjectRoot, packagePath));

            if (!File.Exists(fullPkg))
                return CliResult.Fail("not_found", $"'.unitypackage' file not found at '{fullPkg}'.");
            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Would silently import '{fullPkg}'.");

            AssetDatabase.ImportPackage(fullPkg, interactive: false);
            var syncRes = await Tickets.RunRefreshWithTwoTickCheckAsync();
            if (!string.IsNullOrEmpty(syncRes.PendingTicketId))
                return syncRes;

            return CliResult.Success($"Imported package '{fullPkg}'.", new { path = fullPkg });
        }
    }
}
