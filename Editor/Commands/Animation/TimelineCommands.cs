using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using GameObjectOps;
using UnityEditor;
using UnityEngine;
using UnityEngine.Playables;
using Object = UnityEngine.Object;

namespace EnOps.Commands
{
    /// <summary>
    /// Zero-coupling PlayableDirector &amp; TimelineAsset (.playable) inspection, track creation, and clip scheduling commands.
    /// Operates without a hard asmdef reference to com.unity.timeline so projects without Timeline still compile cleanly.
    /// </summary>
    internal static class TimelineCommands
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        #region Timeline Commands

        /// <summary>
        /// Inspects a PlayableDirector component or a .playable TimelineAsset (tracks, clips, timings, and director bindings).
        /// </summary>
        [CliCommand("timeline info", Summary = "Inspect a scene PlayableDirector or .playable TimelineAsset (tracks, clips, duration, bindings)")]
        public static CliResult InspectTimeline([Arg(Pos = 0)] string target)
        {
            var norm = target.Replace('\\', '/');
            ObjectResolver.EnsureAssetFreshOnDemand(norm);

            PlayableDirector director = null;
            Object assetObj = AssetDatabase.LoadMainAssetAtPath(norm);

            if (assetObj == null)
            {
                var resolved = ObjectResolver.Resolve(target);
                director = resolved.Target as PlayableDirector ?? resolved.GameObject?.GetComponent<PlayableDirector>();
                if (director != null)
                    assetObj = director.playableAsset;
                else
                    assetObj = resolved.Target;
            }

            if (director == null && assetObj == null)
                return CliResult.Fail("not_found", $"Target '{target}' did not resolve to a PlayableDirector or TimelineAsset.");

            object assetModel = null;
            if (assetObj != null)
            {
                var tType = assetObj.GetType();
                double duration = (assetObj as PlayableAsset)?.duration ?? 0.0;
                var tracksList = new List<object>();

                var getOutputTracks = tType.GetMethod("GetOutputTracks", Flags);
                if (getOutputTracks != null && getOutputTracks.Invoke(assetObj, null) is IEnumerable tracksEnum)
                {
                    foreach (var track in tracksEnum)
                    {
                        if (track == null) continue;
                        var trType = track.GetType();
                        string trName = (track as Object)?.name ?? string.Empty;
                        bool muted = (bool)(trType.GetProperty("muted", Flags)?.GetValue(track) ?? false);
                        var clipsList = new List<object>();

                        var getClips = trType.GetMethod("GetClips", Flags);
                        if (getClips != null && getClips.Invoke(track, null) is IEnumerable clipsEnum)
                        {
                            foreach (var clip in clipsEnum)
                            {
                                if (clip == null) continue;
                                var cType = clip.GetType();
                                clipsList.Add(new
                                {
                                    displayName = cType.GetProperty("displayName", Flags)?.GetValue(clip)?.ToString(),
                                    start = cType.GetProperty("start", Flags)?.GetValue(clip),
                                    duration = cType.GetProperty("duration", Flags)?.GetValue(clip),
                                    timeScale = cType.GetProperty("timeScale", Flags)?.GetValue(clip),
                                    asset = (cType.GetProperty("asset", Flags)?.GetValue(clip) as Object)?.name
                                });
                            }
                        }

                        tracksList.Add(new { name = trName, type = trType.Name, muted, clipCount = clipsList.Count, clips = clipsList });
                    }
                }

                assetModel = new
                {
                    name = assetObj.name,
                    type = tType.FullName,
                    path = AssetDatabase.GetAssetPath(assetObj),
                    durationSec = Math.Round(duration, 4),
                    trackCount = tracksList.Count,
                    tracks = tracksList
                };
            }

            if (director != null)
            {
                return CliResult.Success(
                    $"PlayableDirector '{director.name}' (state={director.state}, time={director.time:F2}/{director.duration:F2}s, asset='{director.playableAsset?.name ?? "<None>"}').",
                    new
                    {
                        director = director.name,
                        state = director.state.ToString(),
                        time = Math.Round(director.time, 3),
                        duration = Math.Round(director.duration, 3),
                        wrapMode = director.extrapolationMode.ToString(),
                        playOnAwake = director.playOnAwake,
                        playableAsset = assetModel
                    });
            }

            return CliResult.Success($"TimelineAsset '{assetObj.name}'.", assetModel);
        }

        /// <summary>
        /// Creates a new .playable TimelineAsset on disk (requires com.unity.timeline installed in the project).
        /// </summary>
        [CliCommand("timeline create", Mutates = true, PlayMode = PlayModeGate.Edit, Summary = "Create a new .playable TimelineAsset (requires com.unity.timeline)")]
        public static CliResult CreateTimeline(CliContext ctx, [Arg(Pos = 0)] string path, [Arg] double fps = 60.0)
        {
            if (!TryResolveTimelineAssetType(out var timelineType, out var pkgErr))
                return pkgErr;

            var norm = path.Replace('\\', '/');
            if (!norm.EndsWith(".playable", StringComparison.OrdinalIgnoreCase))
                return CliResult.Fail("invalid_arg", $"Timeline path '{norm}' must end with '.playable'.");

            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Validated TimelineAsset creation at '{norm}' (fps={fps}).");

            var dir = Path.GetDirectoryName(Path.Combine(EndpointFile.ProjectRoot, norm));
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var inst = ScriptableObject.CreateInstance(timelineType);
            var editorSettings = timelineType.GetProperty("editorSettings", Flags)?.GetValue(inst);
            if (editorSettings != null && fps > 0)
            {
                var fpsProp = editorSettings.GetType().GetProperty("frameRate", Flags)
                              ?? editorSettings.GetType().GetProperty("fps", Flags);
                if (fpsProp != null && fpsProp.CanWrite)
                    fpsProp.SetValue(editorSettings, Convert.ChangeType(fps, fpsProp.PropertyType));
            }

            AssetDatabase.CreateAsset(inst, norm);
            AssetDatabase.SaveAssets();
            return CliResult.Success($"Created TimelineAsset '{norm}'.", new { path = norm, guid = AssetDatabase.AssetPathToGUID(norm) });
        }

        /// <summary>
        /// Appends a TrackAsset (e.g. AnimationTrack, AudioTrack, ActivationTrack, ControlTrack, SignalTrack) to a .playable TimelineAsset.
        /// </summary>
        [CliCommand("timeline add-track", Mutates = true, PlayMode = PlayModeGate.Edit, Summary = "Add a track (AnimationTrack/AudioTrack/ActivationTrack/ControlTrack/...) to a .playable TimelineAsset")]
        public static CliResult AddTrack(
            CliContext ctx,
            [Arg(Pos = 0)] string timelinePath,
            [Arg(Pos = 1)] string trackType,
            [Arg] string name = null)
        {
            if (!TryLoadTimelineAsset(timelinePath, out var timeline, out var err))
                return err;

            var resolvedTrackType = TypeCacheRegistry.ResolveType(trackType)
                                    ?? TypeCacheRegistry.ResolveType("UnityEngine.Timeline." + trackType);
            var baseTrackType = TypeCacheRegistry.ResolveType("UnityEngine.Timeline.TrackAsset");
            if (resolvedTrackType == null || baseTrackType == null || !baseTrackType.IsAssignableFrom(resolvedTrackType))
                return CliResult.Fail("invalid_arg", $"'{trackType}' is not a valid UnityEngine.Timeline.TrackAsset type.");

            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Would add '{resolvedTrackType.Name}' to '{timelinePath}'.");

            var createTrack = timeline.GetType().GetMethod("CreateTrack", new[] { typeof(Type), baseTrackType, typeof(string) });
            if (createTrack == null)
                return CliResult.Fail("exception", "TimelineAsset.CreateTrack signature not found.");

            string trackName = string.IsNullOrWhiteSpace(name) ? resolvedTrackType.Name : name;
            var track = createTrack.Invoke(timeline, new object[] { resolvedTrackType, null, trackName }) as Object;
            EditorUtility.SetDirty(timeline);
            AssetDatabase.SaveAssets();

            return CliResult.Success($"Added track '{track?.name}' ({resolvedTrackType.Name}) to '{timelinePath}'.", new { track = track?.name, type = resolvedTrackType.FullName });
        }

        /// <summary>
        /// Adds a TimelineClip onto a named track in a .playable TimelineAsset and optionally binds an AnimationClip or AudioClip.
        /// </summary>
        [CliCommand("timeline add-clip", Mutates = true, PlayMode = PlayModeGate.Edit, Summary = "Add a clip to a named Timeline track (--asset <clipPath> --start <sec> --duration <sec>)")]
        public static CliResult AddClip(
            CliContext ctx,
            [Arg(Pos = 0)] string timelinePath,
            [Arg(Pos = 1)] string trackName,
            [Arg] string asset = null,
            [Arg] double start = 0.0,
            [Arg] double duration = 0.0,
            [Arg] string name = null)
        {
            if (!TryLoadTimelineAsset(timelinePath, out var timeline, out var err))
                return err;

            Object matchedTrack = null;
            var getOutputTracks = timeline.GetType().GetMethod("GetOutputTracks", Flags);
            if (getOutputTracks?.Invoke(timeline, null) is IEnumerable tracks)
            {
                foreach (var t in tracks)
                {
                    if (t is Object to && string.Equals(to.name, trackName, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedTrack = to;
                        break;
                    }
                }
            }

            if (matchedTrack == null)
                return CliResult.Fail("not_found", $"Track '{trackName}' not found in '{timelinePath}'.");
            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Would add clip to track '{trackName}' at start={start}s.");

            object tlClip = null;
            var trType = matchedTrack.GetType();
            if (!string.IsNullOrWhiteSpace(asset))
            {
                var normAsset = asset.Replace('\\', '/');
                ObjectResolver.EnsureAssetFreshOnDemand(normAsset);
                var animClip = AssetDatabase.LoadAssetAtPath<AnimationClip>(normAsset);
                var audioClip = animClip == null ? AssetDatabase.LoadAssetAtPath<AudioClip>(normAsset) : null;

                if (animClip != null)
                {
                    var createAnimClip = trType.GetMethod("CreateClip", new[] { typeof(AnimationClip) });
                    if (createAnimClip != null)
                        tlClip = createAnimClip.Invoke(matchedTrack, new object[] { animClip });
                }
                else if (audioClip != null)
                {
                    var createAudioClip = trType.GetMethod("CreateClip", new[] { typeof(AudioClip) });
                    if (createAudioClip != null)
                        tlClip = createAudioClip.Invoke(matchedTrack, new object[] { audioClip });
                }
            }

            if (tlClip == null)
            {
                var createDefault = trType.GetMethod("CreateDefaultClip", Flags, null, Type.EmptyTypes, null);
                tlClip = createDefault?.Invoke(matchedTrack, null);
            }

            if (tlClip == null)
                return CliResult.Fail("exception", $"Could not create clip on track '{trackName}' ({trType.Name}).");

            var cType = tlClip.GetType();
            cType.GetProperty("start", Flags)?.SetValue(tlClip, start);
            if (duration > 0.0)
                cType.GetProperty("duration", Flags)?.SetValue(tlClip, duration);
            if (!string.IsNullOrWhiteSpace(name))
                cType.GetProperty("displayName", Flags)?.SetValue(tlClip, name);

            EditorUtility.SetDirty(matchedTrack);
            EditorUtility.SetDirty(timeline);
            AssetDatabase.SaveAssets();

            return CliResult.Success(
                $"Added clip '{cType.GetProperty("displayName", Flags)?.GetValue(tlClip)}' to track '{trackName}' (start={start}s).",
                new
                {
                    track = trackName,
                    displayName = cType.GetProperty("displayName", Flags)?.GetValue(tlClip)?.ToString(),
                    start,
                    duration = cType.GetProperty("duration", Flags)?.GetValue(tlClip)
                });
        }

        #endregion

        #region Helpers

        private static bool TryResolveTimelineAssetType(out Type timelineType, out CliResult errorResult)
        {
            timelineType = TypeCacheRegistry.ResolveType("UnityEngine.Timeline.TimelineAsset");
            if (timelineType == null)
            {
                errorResult = CliResult.Fail("not_found", "Package 'com.unity.timeline' is not installed in this project (install with 'enops pkg add com.unity.timeline --yes').");
                return false;
            }

            errorResult = null;
            return true;
        }

        private static bool TryLoadTimelineAsset(string path, out Object timeline, out CliResult errorResult)
        {
            timeline = null;
            if (!TryResolveTimelineAssetType(out var tlType, out errorResult))
                return false;

            var norm = path.Replace('\\', '/');
            ObjectResolver.EnsureAssetFreshOnDemand(norm);
            timeline = AssetDatabase.LoadAssetAtPath(norm, tlType);
            if (timeline == null)
            {
                errorResult = CliResult.Fail("not_found", $"TimelineAsset not found at '{norm}'.");
                return false;
            }

            return true;
        }

        #endregion
    }
}
