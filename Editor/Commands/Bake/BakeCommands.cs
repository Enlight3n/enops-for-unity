using System;
using System.Reflection;
using GameObjectOps;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace EnOps.Commands
{
    /// <summary>
    /// Asynchronous Lightmapping, NavMesh baking (NavMeshSurface &amp; legacy NavMeshBuilder), and bake progress status commands.
    /// </summary>
    internal static class BakeCommands
    {
        #region Bake Commands

        /// <summary>
        /// Starts, cancels, or clears Lightmapping for the active scene(s).
        /// </summary>
        [CliCommand("bake light", PlayMode = PlayModeGate.Edit, Summary = "Start async lightmap bake (or --sync, --cancel, --clear)")]
        public static CliResult BakeLighting(
            CliContext ctx,
            [Arg] bool sync = false,
            [Arg] bool cancel = false,
            [Arg] bool clear = false)
        {
            if (cancel)
            {
                if (ctx.DryRun)
                    return CliResult.Success("[dry-run] Would cancel active lightmap bake.");
                Lightmapping.Cancel();
                return CliResult.Success("Cancelled active lightmap bake.");
            }

            if (clear)
            {
                if (ctx.DryRun)
                    return CliResult.Success("[dry-run] Would clear baked lightmap data.");
                Lightmapping.Clear();
                Lightmapping.ClearLightingDataAsset();
                return CliResult.Success("Cleared baked lightmaps and lighting data asset.");
            }

            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Would start {(sync ? "synchronous" : "asynchronous")} lightmap bake.");

            bool ok = sync ? Lightmapping.Bake() : Lightmapping.BakeAsync();
            return ok
                ? CliResult.Success(sync ? "Completed synchronous lightmap bake." : "Started async lightmap bake (poll with 'enops bake status').")
                : CliResult.Fail("exception", "Lightmapping refused to start (verify active scene lighting settings).");
        }

        /// <summary>
        /// Builds or clears NavMesh data across scene NavMeshSurface components (or legacy NavMeshBuilder fallback).
        /// </summary>
        [CliCommand("bake navmesh", PlayMode = PlayModeGate.Edit, Summary = "Build or --clear NavMesh across scene NavMeshSurface components or built-in NavMeshBuilder")]
        public static CliResult BakeNavMesh(CliContext ctx, [Arg] bool clear = false)
        {
            var surfaceType = TypeCacheRegistry.ResolveComponentType("NavMeshSurface");
            if (surfaceType != null)
            {
                var surfaces = Object.FindObjectsOfType(surfaceType);
                if (surfaces.Length > 0)
                {
                    if (ctx.DryRun)
                        return CliResult.Success($"[dry-run] Would {(clear ? "clear" : "build")} {surfaces.Length} NavMeshSurface(s).");

                    var method = surfaceType.GetMethod(clear ? "RemoveData" : "BuildNavMesh", BindingFlags.Instance | BindingFlags.Public);
                    for (int i = 0; i < surfaces.Length; i++)
                        method?.Invoke(surfaces[i], null);

                    return CliResult.Success($"{(clear ? "Cleared" : "Built")} {surfaces.Length} NavMeshSurface component(s).");
                }
            }

            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Would {(clear ? "clear" : "build")} scene NavMesh via NavMeshBuilder.");

#pragma warning disable CS0618
            if (clear)
            {
                UnityEditor.AI.NavMeshBuilder.ClearAllNavMeshes();
                return CliResult.Success("Cleared scene NavMesh data.");
            }

            UnityEditor.AI.NavMeshBuilder.BuildNavMeshAsync();
            return CliResult.Success("Started async NavMesh build (poll with 'enops bake status').");
#pragma warning restore CS0618
        }

        /// <summary>
        /// Queries active Lightmapping, Occlusion Culling, and NavMesh build status and progress.
        /// </summary>
        [CliCommand("bake status", Summary = "Report active Lightmapping, StaticOcclusionCulling, and NavMesh build progress")]
        public static CliResult GetBakeStatus()
        {
#pragma warning disable CS0618
            bool navRunning = UnityEditor.AI.NavMeshBuilder.isRunning;
#pragma warning restore CS0618

            var data = new
            {
                lightmappingRunning = Lightmapping.isRunning,
                lightmappingProgress = Math.Round(Lightmapping.buildProgress, 3),
                occlusionRunning = StaticOcclusionCulling.isRunning,
                navMeshRunning = navRunning
            };

            return CliResult.Success(
                $"Lightmapping={data.lightmappingRunning} ({data.lightmappingProgress * 100:F0}%), NavMesh={navRunning}, Occlusion={data.occlusionRunning}",
                data);
        }

        #endregion
    }
}
