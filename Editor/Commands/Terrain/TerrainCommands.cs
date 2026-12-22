using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GameObjectOps;
using UnityEditor;
using UnityEngine;

namespace EnOps.Commands
{
    /// <summary>
    /// Scene Terrain metadata inspection, world-coordinate height/slope/layer sampling, binary snapshotting, rollback restore, and brush sculpting.
    /// </summary>
    internal static class TerrainCommands
    {
        private const uint SnapshotMagic = 0x54534E50; // 'TSNP'
        private static string SnapshotsDir => Path.Combine(EndpointFile.CliDir, "terrain-snapshots");

        #region Terrain Read Commands

        /// <summary>
        /// Inspects active Terrain(s) dimensions, resolutions, TerrainLayers, and tree/detail counts.
        /// </summary>
        [CliCommand("terrain info", Summary = "Inspect active Terrain dimensions, heightmap/alphamap resolution, layers, and tree counts")]
        public static CliResult InspectTerrains([Arg(Pos = 0)] string target = null)
        {
            Terrain[] terrains;
            if (!string.IsNullOrWhiteSpace(target))
            {
                var resolved = ObjectResolver.Resolve(target);
                var single = resolved.Target as Terrain ?? resolved.GameObject?.GetComponent<Terrain>();
                if (single == null)
                    return CliResult.Fail("not_found", $"Target '{target}' does not have a Terrain component.");
                terrains = new[] { single };
            }
            else
            {
                terrains = Terrain.activeTerrains;
            }

            var list = terrains
                .Where(t => t != null && t.terrainData != null)
                .Select(t =>
                {
                    var td = t.terrainData;
                    return new
                    {
                        name = t.name,
                        path = ObjectResolver.GetHierarchyPath(t.transform),
                        position = new[] { t.transform.position.x, t.transform.position.y, t.transform.position.z },
                        size = new[] { td.size.x, td.size.y, td.size.z },
                        heightmapResolution = td.heightmapResolution,
                        alphamapResolution = td.alphamapResolution,
                        layers = (td.terrainLayers ?? Array.Empty<TerrainLayer>()).Select(l => l != null ? l.name : "<Null>").ToArray(),
                        treeInstanceCount = td.treeInstanceCount,
                        treePrototypes = (td.treePrototypes ?? Array.Empty<TreePrototype>()).Select(p => p?.prefab != null ? p.prefab.name : "<Null>").ToArray()
                    };
                })
                .ToArray();

            return CliResult.Success($"Inspected {list.Length} active Terrain(s).", list);
        }

        /// <summary>
        /// Samples world height, slope degrees, surface normal, splatmap layer weights, and optional footprint min/max/avg metrics at (x,z).
        /// </summary>
        [CliCommand("terrain sample", Summary = "Sample Terrain height, slope, normal, and layer weights at world x,z (optional --radius & --grid)")]
        public static CliResult SampleTerrain(
            [Arg(Pos = 0)] Vector2 xz,
            [Arg] string target = null,
            [Arg] float radius = 0f,
            [Arg] int grid = 5)
        {
            var terrain = ResolveTargetTerrain(target, xz);
            if (terrain == null || terrain.terrainData == null)
                return CliResult.Fail("not_found", "No active Terrain found in loaded scenes.");

            var td = terrain.terrainData;
            var origin = terrain.transform.position;
            float nx = Mathf.Clamp01((xz.x - origin.x) / Mathf.Max(0.001f, td.size.x));
            float nz = Mathf.Clamp01((xz.y - origin.z) / Mathf.Max(0.001f, td.size.z));

            float worldY = terrain.SampleHeight(new Vector3(xz.x, 0f, xz.y)) + origin.y;
            float slopeDeg = td.GetSteepness(nx, nz);
            Vector3 normal = td.GetInterpolatedNormal(nx, nz);

            var layerWeights = new Dictionary<string, double>();
            if (td.alphamapLayers > 0 && td.alphamapWidth > 0 && td.alphamapHeight > 0)
            {
                int ax = Mathf.Clamp(Mathf.RoundToInt(nx * (td.alphamapWidth - 1)), 0, td.alphamapWidth - 1);
                int az = Mathf.Clamp(Mathf.RoundToInt(nz * (td.alphamapHeight - 1)), 0, td.alphamapHeight - 1);
                var map = td.GetAlphamaps(ax, az, 1, 1);
                var layers = td.terrainLayers;
                for (int l = 0; l < td.alphamapLayers; l++)
                {
                    string lName = layers != null && l < layers.Length && layers[l] != null ? layers[l].name : $"Layer_{l}";
                    layerWeights[lName] = Math.Round(map[0, 0, l], 3);
                }
            }

            object areaStats = null;
            if (radius > 0f)
            {
                int steps = Math.Max(2, Math.Min(grid, 33));
                float minH = float.MaxValue, maxH = float.MinValue, sumH = 0f, maxSlope = 0f;
                int samples = 0;
                for (int gx = 0; gx < steps; gx++)
                {
                    float sx = xz.x - radius + (2f * radius * gx / (steps - 1));
                    for (int gz = 0; gz < steps; gz++)
                    {
                        float sz = xz.y - radius + (2f * radius * gz / (steps - 1));
                        float h = terrain.SampleHeight(new Vector3(sx, 0f, sz)) + origin.y;
                        float snx = Mathf.Clamp01((sx - origin.x) / Mathf.Max(0.001f, td.size.x));
                        float snz = Mathf.Clamp01((sz - origin.z) / Mathf.Max(0.001f, td.size.z));
                        float sl = td.GetSteepness(snx, snz);
                        if (h < minH) minH = h;
                        if (h > maxH) maxH = h;
                        if (sl > maxSlope) maxSlope = sl;
                        sumH += h;
                        samples++;
                    }
                }

                areaStats = new
                {
                    radius,
                    samples,
                    minHeight = Math.Round(minH, 3),
                    maxHeight = Math.Round(maxH, 3),
                    avgHeight = Math.Round(sumH / samples, 3),
                    maxSlopeDeg = Math.Round(maxSlope, 2)
                };
            }

            var data = new
            {
                terrain = terrain.name,
                xz = new[] { xz.x, xz.y },
                worldHeight = Math.Round(worldY, 3),
                slopeDeg = Math.Round(slopeDeg, 2),
                normal = new[] { Math.Round(normal.x, 3), Math.Round(normal.y, 3), Math.Round(normal.z, 3) },
                layerWeights,
                area = areaStats
            };

            return CliResult.Success(
                $"Terrain '{terrain.name}' @ ({xz.x:F1},{xz.y:F1}): height={worldY:F2}, slope={slopeDeg:F1}deg",
                data);
        }

        #endregion

        #region Terrain Snapshot, Restore & Sculpt Commands

        /// <summary>
        /// Saves, lists, or deletes compact binary Terrain heightmap &amp; alphamap snapshots under Library/EnOps/terrain-snapshots/.
        /// </summary>
        [CliCommand("terrain snapshot", Summary = "Save a binary Terrain heightmap/alphamap snapshot (--id <name>), or --list / --delete <id|all>")]
        public static CliResult ManageSnapshots(
            [Arg(Pos = 0)] string target = null,
            [Arg] string id = null,
            [Arg] bool list = false,
            [Arg] string delete = null)
        {
            Directory.CreateDirectory(SnapshotsDir);

            if (!string.IsNullOrWhiteSpace(delete))
            {
                if (string.Equals(delete, "all", StringComparison.OrdinalIgnoreCase))
                {
                    var files = Directory.GetFiles(SnapshotsDir, "*.tsnap");
                    foreach (var f in files) File.Delete(f);
                    return CliResult.Success($"Deleted all {files.Length} terrain snapshot(s).");
                }

                var snapFile = Path.Combine(SnapshotsDir, SanitizeId(delete) + ".tsnap");
                if (!File.Exists(snapFile))
                    return CliResult.Fail("not_found", $"Terrain snapshot '{delete}' not found.");
                File.Delete(snapFile);
                return CliResult.Success($"Deleted terrain snapshot '{delete}'.");
            }

            if (list)
            {
                var snaps = Directory.GetFiles(SnapshotsDir, "*.tsnap")
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .Select(f => new
                    {
                        id = Path.GetFileNameWithoutExtension(f),
                        bytes = new FileInfo(f).Length,
                        createdUtc = File.GetLastWriteTimeUtc(f).ToString("yyyy-MM-dd HH:mm:ss")
                    })
                    .ToArray();
                return CliResult.Success($"Found {snaps.Length} terrain snapshot(s).", snaps);
            }

            var terrain = ResolveTargetTerrain(target, null);
            if (terrain == null || terrain.terrainData == null)
                return CliResult.Fail("not_found", "No active Terrain found to snapshot.");

            var td = terrain.terrainData;
            string snapId = SanitizeId(string.IsNullOrWhiteSpace(id) ? $"{terrain.name}_{DateTime.Now:HHmmss}" : id);
            string outPath = Path.Combine(SnapshotsDir, snapId + ".tsnap");

            int hmRes = td.heightmapResolution;
            var heights = td.GetHeights(0, 0, hmRes, hmRes);
            int amW = td.alphamapWidth;
            int amH = td.alphamapHeight;
            int amL = td.alphamapLayers;
            float[,,] alphas = (amW > 0 && amH > 0 && amL > 0) ? td.GetAlphamaps(0, 0, amW, amH) : null;

            using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(SnapshotMagic);
                bw.Write(terrain.name ?? string.Empty);
                bw.Write(hmRes);
                for (int y = 0; y < hmRes; y++)
                    for (int x = 0; x < hmRes; x++)
                        bw.Write(heights[y, x]);

                if (alphas != null)
                {
                    bw.Write(amW);
                    bw.Write(amH);
                    bw.Write(amL);
                    for (int y = 0; y < amH; y++)
                        for (int x = 0; x < amW; x++)
                            for (int l = 0; l < amL; l++)
                                bw.Write(alphas[y, x, l]);
                }
                else
                {
                    bw.Write(0);
                    bw.Write(0);
                    bw.Write(0);
                }
            }

            long bytes = new FileInfo(outPath).Length;
            return CliResult.Success(
                $"Saved Terrain snapshot '{snapId}' ({hmRes}x{hmRes}, {bytes} bytes).",
                new { id = snapId, terrain = terrain.name, heightmapResolution = hmRes, bytes });
        }

        /// <summary>
        /// Restores a Terrain's heightmap and alphamap from a saved binary snapshot ID with Undo support.
        /// </summary>
        [CliCommand("terrain restore", Mutates = true, Summary = "Restore Terrain heightmap & alphamap from a saved snapshot ID")]
        public static CliResult RestoreSnapshot(
            CliContext ctx,
            [Arg(Pos = 0)] string id,
            [Arg(Pos = 1)] string target = null)
        {
            var snapFile = Path.Combine(SnapshotsDir, SanitizeId(id) + ".tsnap");
            if (!File.Exists(snapFile))
                return CliResult.Fail("not_found", $"Terrain snapshot '{id}' not found.");

            var terrain = ResolveTargetTerrain(target, null);
            if (terrain == null || terrain.terrainData == null)
                return CliResult.Fail("not_found", "No active Terrain found to restore.");

            var td = terrain.terrainData;
            using var fs = new FileStream(snapFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs);

            uint magic = br.ReadUInt32();
            if (magic != SnapshotMagic)
                return CliResult.Fail("invalid_arg", $"Snapshot '{id}' has invalid header.");

            string savedName = br.ReadString();
            int hmRes = br.ReadInt32();
            if (hmRes != td.heightmapResolution)
                return CliResult.Fail("invalid_arg", $"Snapshot heightmapResolution ({hmRes}) does not match Terrain '{terrain.name}' ({td.heightmapResolution}).");

            var heights = new float[hmRes, hmRes];
            for (int y = 0; y < hmRes; y++)
                for (int x = 0; x < hmRes; x++)
                    heights[y, x] = br.ReadSingle();

            int amW = br.ReadInt32();
            int amH = br.ReadInt32();
            int amL = br.ReadInt32();
            float[,,] alphas = null;
            if (amW > 0 && amH > 0 && amL > 0 && amW == td.alphamapWidth && amH == td.alphamapHeight && amL == td.alphamapLayers)
            {
                alphas = new float[amH, amW, amL];
                for (int y = 0; y < amH; y++)
                    for (int x = 0; x < amW; x++)
                        for (int l = 0; l < amL; l++)
                            alphas[y, x, l] = br.ReadSingle();
            }

            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Validated restore of snapshot '{id}' (from '{savedName}') onto '{terrain.name}'.");

            Undo.RegisterCompleteObjectUndo(td, "enops: terrain restore");
            td.SetHeights(0, 0, heights);
            if (alphas != null)
                td.SetAlphamaps(0, 0, alphas);
            EditorUtility.SetDirty(td);

            return CliResult.Success($"Restored Terrain '{terrain.name}' from snapshot '{id}'.", new { id, terrain = terrain.name, heightmapResolution = hmRes });
        }

        /// <summary>
        /// Modifies Terrain heights inside a world-space footprint (--op raise|set|smooth, --radius, --height) with Undo support.
        /// </summary>
        [CliCommand("terrain sculpt", Mutates = true, Summary = "Modify Terrain heightmap within a circular footprint (--op raise|set|smooth --radius R --height H)")]
        public static CliResult SculptTerrain(
            CliContext ctx,
            [Arg(Pos = 0)] Vector2 xz,
            [Arg] string op = "raise",
            [Arg] float radius = 8f,
            [Arg] float height = 2f,
            [Arg] string target = null)
        {
            var terrain = ResolveTargetTerrain(target, xz);
            if (terrain == null || terrain.terrainData == null)
                return CliResult.Fail("not_found", "No active Terrain found.");

            var td = terrain.terrainData;
            var origin = terrain.transform.position;
            int res = td.heightmapResolution;
            float cellX = td.size.x / (res - 1);
            float cellZ = td.size.z / (res - 1);

            int minX = Mathf.Clamp(Mathf.FloorToInt((xz.x - radius - origin.x) / cellX), 0, res - 1);
            int maxX = Mathf.Clamp(Mathf.CeilToInt((xz.x + radius - origin.x) / cellX), 0, res - 1);
            int minZ = Mathf.Clamp(Mathf.FloorToInt((xz.y - radius - origin.z) / cellZ), 0, res - 1);
            int maxZ = Mathf.Clamp(Mathf.CeilToInt((xz.y + radius - origin.z) / cellZ), 0, res - 1);

            int patchW = maxX - minX + 1;
            int patchH = maxZ - minZ + 1;
            if (patchW <= 0 || patchH <= 0)
                return CliResult.Fail("invalid_arg", $"Footprint at ({xz.x},{xz.y}) radius={radius} does not intersect Terrain '{terrain.name}'.");

            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Would sculpt Terrain '{terrain.name}' ({op}, patch={patchW}x{patchH} samples).");

            Undo.RegisterCompleteObjectUndo(td, $"enops: terrain sculpt ({op})");
            var patch = td.GetHeights(minX, minZ, patchW, patchH);
            var copy = (op.Equals("smooth", StringComparison.OrdinalIgnoreCase)) ? (float[,])patch.Clone() : null;
            int touched = 0;

            for (int pz = 0; pz < patchH; pz++)
            {
                float worldZ = origin.z + (minZ + pz) * cellZ;
                for (int px = 0; px < patchW; px++)
                {
                    float worldX = origin.x + (minX + px) * cellX;
                    float dist = Vector2.Distance(new Vector2(worldX, worldZ), xz);
                    if (dist > radius)
                        continue;

                    touched++;
                    float falloff = radius > 0.001f ? 0.5f * (1f + Mathf.Cos(Mathf.PI * (dist / radius))) : 1f;

                    switch (op.ToLowerInvariant())
                    {
                        case "raise":
                            patch[pz, px] = Mathf.Clamp01(patch[pz, px] + (height / Mathf.Max(0.001f, td.size.y)) * falloff);
                            break;
                        case "set":
                        case "flatten":
                            float normTarget = Mathf.Clamp01((height - origin.y) / Mathf.Max(0.001f, td.size.y));
                            patch[pz, px] = Mathf.Lerp(patch[pz, px], normTarget, falloff);
                            break;
                        case "smooth":
                            float sum = 0f;
                            int cnt = 0;
                            for (int dz = -1; dz <= 1; dz++)
                            {
                                int nz = pz + dz;
                                if (nz < 0 || nz >= patchH) continue;
                                for (int dx = -1; dx <= 1; dx++)
                                {
                                    int nx = px + dx;
                                    if (nx < 0 || nx >= patchW) continue;
                                    sum += copy[nz, nx];
                                    cnt++;
                                }
                            }
                            patch[pz, px] = Mathf.Lerp(patch[pz, px], sum / Math.Max(1, cnt), falloff);
                            break;
                        default:
                            throw new CliCommandException("invalid_arg", $"Unknown --op '{op}'. Expected raise, set, flatten, or smooth.");
                    }
                }
            }

            td.SetHeights(minX, minZ, patch);
            EditorUtility.SetDirty(td);
            return CliResult.Success(
                $"Sculpted Terrain '{terrain.name}' ({op}, touched={touched} height samples).",
                new { terrain = terrain.name, op, touchedSamples = touched });
        }

        #endregion

        #region Helpers

        private static Terrain ResolveTargetTerrain(string target, Vector2? xz)
        {
            if (!string.IsNullOrWhiteSpace(target))
            {
                var resolved = ObjectResolver.Resolve(target);
                return resolved.Target as Terrain ?? resolved.GameObject?.GetComponent<Terrain>();
            }

            if (xz.HasValue)
            {
                foreach (var t in Terrain.activeTerrains)
                {
                    if (t == null || t.terrainData == null) continue;
                    var p = t.transform.position;
                    var s = t.terrainData.size;
                    if (xz.Value.x >= p.x && xz.Value.x <= p.x + s.x && xz.Value.y >= p.z && xz.Value.y <= p.z + s.z)
                        return t;
                }
            }

            return Terrain.activeTerrains.Length > 0 ? Terrain.activeTerrains[0] : null;
        }

        private static string SanitizeId(string raw)
        {
            var chars = (raw ?? "snap").Trim().Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray();
            return new string(chars);
        }

        #endregion
    }
}
