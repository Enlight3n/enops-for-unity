using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using GameObjectOps;
using UnityEditor;
using UnityEngine;
using UnityEngine.Profiling;
using Object = UnityEngine.Object;

namespace EnOps.Commands
{
    /// <summary>
    /// Structured JSON rendering statistics, runtime memory breakdown, and multi-frame PlayMode performance sampling.
    /// </summary>
    internal static class ProfilerCommands
    {
        #region Profiler Commands

        /// <summary>
        /// Reads immediate rendering and memory counters from UnityStats and Profiler.
        /// </summary>
        [CliCommand("profiler stats", Summary = "Read rendering counters (DrawCalls, Batches, SetPass, Tris, Verts) and Mono/Native/GFX memory")]
        public static CliResult GetStats()
        {
            const double Mb = 1024.0 * 1024.0;
            long totalAlloc = Profiler.GetTotalAllocatedMemoryLong();
            long totalReserved = Profiler.GetTotalReservedMemoryLong();
            long monoUsed = Profiler.GetMonoUsedSizeLong();
            long monoHeap = Profiler.GetMonoHeapSizeLong();
            long gfxDriver = Profiler.GetAllocatedMemoryForGraphicsDriver();

            var data = new
            {
                isPlaying = EditorApplication.isPlaying,
                frameCount = Time.frameCount,
                frameTimeMs = Math.Round(UnityStats.frameTime * 1000.0, 3),
                renderTimeMs = Math.Round(UnityStats.renderTime * 1000.0, 3),
                drawCalls = UnityStats.drawCalls,
                batches = UnityStats.batches,
                setPassCalls = UnityStats.setPassCalls,
                triangles = UnityStats.triangles,
                vertices = UnityStats.vertices,
                shadowCasters = UnityStats.shadowCasters,
                renderTextures = new
                {
                    count = UnityStats.renderTextureCount,
                    mb = Math.Round(UnityStats.renderTextureBytes / Mb, 2)
                },
                memoryMb = new
                {
                    totalAllocated = Math.Round(totalAlloc / Mb, 2),
                    totalReserved = Math.Round(totalReserved / Mb, 2),
                    monoUsed = Math.Round(monoUsed / Mb, 2),
                    monoHeap = Math.Round(monoHeap / Mb, 2),
                    gfxDriver = Math.Round(gfxDriver / Mb, 2)
                }
            };

            return CliResult.Success(
                $"Batches={data.batches}, SetPass={data.setPassCalls}, Tris={data.triangles}, Mono={data.memoryMb.monoUsed}MB, Native={data.memoryMb.totalAllocated}MB",
                data);
        }

        /// <summary>
        /// Profiles loaded UnityEngine.Object memory usage grouped by type and lists the top heaviest assets/instances.
        /// </summary>
        [CliCommand("profiler memory", Summary = "Rank loaded Unity objects by runtime memory footprint (--type Texture2D|Mesh|Material|... --top N)")]
        public static CliResult InspectMemory([Arg] string type = null, [Arg] int top = 20)
        {
            Type filterType = typeof(Object);
            if (!string.IsNullOrWhiteSpace(type))
            {
                filterType = TypeCacheRegistry.ResolveType(type);
                if (filterType == null || !typeof(Object).IsAssignableFrom(filterType))
                    return CliResult.Fail("invalid_arg", $"'{type}' is not a valid UnityEngine.Object subtype.");
            }

            const double Mb = 1024.0 * 1024.0;
            var allObjects = Resources.FindObjectsOfTypeAll(filterType);
            var byType = new Dictionary<string, (int Count, long Bytes)>(StringComparer.Ordinal);
            var entries = new List<(Object Obj, long Bytes)>(allObjects.Length);
            long totalBytes = 0;

            for (int i = 0; i < allObjects.Length; i++)
            {
                var o = allObjects[i];
                if (o == null)
                    continue;

                long sz = Profiler.GetRuntimeMemorySizeLong(o);
                totalBytes += sz;
                entries.Add((o, sz));

                var tName = o.GetType().Name;
                if (byType.TryGetValue(tName, out var cur))
                    byType[tName] = (cur.Count + 1, cur.Bytes + sz);
                else
                    byType[tName] = (1, sz);
            }

            var topCategories = byType
                .OrderByDescending(kv => kv.Value.Bytes)
                .Take(15)
                .Select(kv => new
                {
                    type = kv.Key,
                    count = kv.Value.Count,
                    mb = Math.Round(kv.Value.Bytes / Mb, 3),
                    bytes = kv.Value.Bytes
                })
                .ToArray();

            var topObjects = entries
                .OrderByDescending(e => e.Bytes)
                .Take(Math.Max(1, top))
                .Select(e => new
                {
                    name = e.Obj.name,
                    type = e.Obj.GetType().Name,
                    assetPath = AssetDatabase.GetAssetPath(e.Obj),
                    mb = Math.Round(e.Bytes / Mb, 3),
                    bytes = e.Bytes
                })
                .ToArray();

            double totalMb = Math.Round(totalBytes / Mb, 2);
            return CliResult.Success(
                $"Scanned {entries.Count} loaded '{filterType.Name}' object(s) totaling {totalMb} MB.",
                new { filter = filterType.Name, objectCount = entries.Count, totalMb, categories = topCategories, topObjects });
        }

        /// <summary>
        /// Samples N consecutive PlayMode frames to compute average/P95/max frame time, FPS, peak batches, and Mono heap delta.
        /// </summary>
        [CliCommand("profiler frames", PlayMode = PlayModeGate.Play, Summary = "Sample N live PlayMode frames and report avg/p95/max frameMs, FPS, peak batches, and GC delta")]
        public static Task<CliResult> SampleFramesAsync([Arg] int count = 30)
        {
            int targetFrames = Math.Max(2, Math.Min(count, 600));
            var frameDurationsMs = new List<double>(targetFrames);
            int lastFrame = Time.frameCount;
            long startMono = Profiler.GetMonoUsedSizeLong();
            int peakBatches = 0;
            int peakTris = 0;
            var tcs = new TaskCompletionSource<CliResult>(TaskCreationOptions.RunContinuationsAsynchronously);

            EditorApplication.CallbackFunction sampler = null;
            sampler = () =>
            {
                if (!EditorApplication.isPlaying)
                {
                    EditorApplication.update -= sampler;
                    tcs.TrySetResult(CliResult.Fail("wrong_mode", "PlayMode exited during frame sampling."));
                    return;
                }

                if (!EditorApplication.isPaused)
                    EditorApplication.QueuePlayerLoopUpdate();

                int curFrame = Time.frameCount;
                if (curFrame > lastFrame)
                {
                    lastFrame = curFrame;
                    frameDurationsMs.Add(Time.unscaledDeltaTime * 1000.0);
                    if (UnityStats.batches > peakBatches) peakBatches = UnityStats.batches;
                    if (UnityStats.triangles > peakTris) peakTris = UnityStats.triangles;

                    if (frameDurationsMs.Count >= targetFrames)
                    {
                        EditorApplication.update -= sampler;
                        frameDurationsMs.Sort();
                        double avgMs = frameDurationsMs.Average();
                        double p95Ms = frameDurationsMs[Math.Min(frameDurationsMs.Count - 1, (int)(frameDurationsMs.Count * 0.95))];
                        double maxMs = frameDurationsMs[frameDurationsMs.Count - 1];
                        long monoDelta = Profiler.GetMonoUsedSizeLong() - startMono;

                        var data = new
                        {
                            frames = frameDurationsMs.Count,
                            avgFrameMs = Math.Round(avgMs, 3),
                            p95FrameMs = Math.Round(p95Ms, 3),
                            maxFrameMs = Math.Round(maxMs, 3),
                            avgFps = avgMs > 0.001 ? Math.Round(1000.0 / avgMs, 1) : 0.0,
                            peakBatches,
                            peakTriangles = peakTris,
                            monoDeltaBytes = monoDelta
                        };

                        tcs.TrySetResult(CliResult.Success(
                            $"Sampled {data.frames} frames: avg={data.avgFrameMs}ms ({data.avgFps} FPS), p95={data.p95FrameMs}ms, peakBatches={peakBatches}, monoDelta={monoDelta}B",
                            data));
                        return;
                    }
                }

                Wake.Pulse();
            };

            EditorApplication.update += sampler;
            Wake.Pulse();
            return tcs.Task;
        }

        #endregion
    }
}
