using System;
using System.IO;
using GameObjectOps;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace EnOps.Commands
{
    internal static class CaptureCommands
    {
        [CliCommand("capture game", Summary = "Render active Game camera (including ScreenSpaceOverlay UI) to PNG with optional --probe x,y")]
        public static CliResult CaptureGame(
            [Arg] string @out = null,
            [Arg] int width = 1280,
            [Arg] int height = 720,
            [Arg] string probe = null,
            [Arg] string camera = null,
            [Arg] bool noUi = false)
        {
            Camera cam = null;
            if (!string.IsNullOrWhiteSpace(camera))
            {
                var resolved = ObjectResolver.Resolve(camera);
                cam = resolved.Target as Camera ?? resolved.GameObject?.GetComponent<Camera>();
                if (cam == null)
                    return CliResult.Fail("not_found", $"Target '{camera}' is not a Camera.");
            }
            else
            {
                cam = Camera.main != null ? Camera.main : Object.FindObjectOfType<Camera>();
            }

            if (cam == null)
                return CliResult.Fail("not_found", "No active Camera found in scene.");

            string outPath = ResolveCapturePath(@out, "game");
            return RenderCameraToPng(cam, outPath, width, height, probe, restoreTransform: false, null, null, includeOverlayUi: !noUi, null, null);
        }

        [CliCommand("capture scene", Summary = "Render SceneView camera to PNG with optional --target framing, --pos, --look-at, --fov, --ortho")]
        public static CliResult CaptureScene(
            [Arg] string @out = null,
            [Arg] int width = 1280,
            [Arg] int height = 720,
            [Arg] string pos = null,
            [Arg] string lookAt = null,
            [Arg] string target = null,
            [Arg] float fov = 0f,
            [Arg] float ortho = 0f,
            [Arg] string probe = null)
        {
            var sv = SceneView.lastActiveSceneView;
            Camera tempCam = null;
            Camera cam = sv != null ? sv.camera : null;

            try
            {
                if (cam == null)
                {
                    var tempGo = new GameObject("__EnOpsSceneCaptureCam__") { hideFlags = HideFlags.HideAndDontSave };
                    tempCam = tempGo.AddComponent<Camera>();
                    tempCam.transform.position = new Vector3(0f, 10f, -15f);
                    tempCam.transform.LookAt(Vector3.zero);
                    cam = tempCam;
                }

                if (!string.IsNullOrWhiteSpace(target) && string.IsNullOrWhiteSpace(pos))
                {
                    var targetGo = ObjectResolver.Resolve(target).GameObject;
                    if (targetGo == null)
                        return CliResult.Fail("not_found", $"Framing target '{target}' did not resolve to a GameObject.");
                    ComputeAutoFraming(targetGo, cam, fov > 0f ? fov : cam.fieldOfView, out pos, out var autoLook);
                    if (string.IsNullOrWhiteSpace(lookAt))
                        lookAt = autoLook;
                }

                string outPath = ResolveCapturePath(@out, "scene");
                return RenderCameraToPng(
                    cam,
                    outPath,
                    width,
                    height,
                    probe,
                    restoreTransform: true,
                    pos,
                    lookAt,
                    includeOverlayUi: false,
                    fov > 0f ? (float?)fov : null,
                    ortho > 0f ? (float?)ortho : null);
            }
            finally
            {
                if (tempCam != null)
                    Object.DestroyImmediate(tempCam.gameObject);
            }
        }

        private readonly struct OverlayCanvasBackup
        {
            public readonly Canvas Canvas;
            public readonly RenderMode Mode;
            public readonly Camera WorldCamera;
            public readonly float PlaneDistance;

            public OverlayCanvasBackup(Canvas canvas)
            {
                Canvas = canvas;
                Mode = canvas.renderMode;
                WorldCamera = canvas.worldCamera;
                PlaneDistance = canvas.planeDistance;
            }

            public void Restore()
            {
                if (Canvas == null)
                    return;
                Canvas.renderMode = Mode;
                Canvas.worldCamera = WorldCamera;
                Canvas.planeDistance = PlaneDistance;
            }
        }

        private static CliResult RenderCameraToPng(
            Camera cam,
            string outPath,
            int width,
            int height,
            string probeCoord,
            bool restoreTransform,
            string overridePos,
            string overrideLookAt,
            bool includeOverlayUi,
            float? overrideFov,
            float? overrideOrthoSize)
        {
            var origPos = cam.transform.position;
            var origRot = cam.transform.rotation;
            var origFov = cam.fieldOfView;
            var origOrtho = cam.orthographic;
            var origOrthoSize = cam.orthographicSize;
            var prevTarget = cam.targetTexture;
            var prevActive = RenderTexture.active;

            var rt = RenderTexture.GetTemporary(width, height, 24, RenderTextureFormat.ARGB32);
            var tex = new Texture2D(width, height, TextureFormat.RGBA32, mipChain: false);
            var overlayBackups = includeOverlayUi ? new System.Collections.Generic.List<OverlayCanvasBackup>() : null;

            try
            {
                if (!string.IsNullOrEmpty(overridePos) && ValueParser.TryParse(typeof(Vector3), overridePos, out var p, out _))
                    cam.transform.position = (Vector3)p;
                if (!string.IsNullOrEmpty(overrideLookAt) && ValueParser.TryParse(typeof(Vector3), overrideLookAt, out var la, out _))
                    cam.transform.LookAt((Vector3)la);
                if (overrideFov.HasValue)
                {
                    cam.orthographic = false;
                    cam.fieldOfView = overrideFov.Value;
                }
                if (overrideOrthoSize.HasValue)
                {
                    cam.orthographic = true;
                    cam.orthographicSize = overrideOrthoSize.Value;
                }

                if (includeOverlayUi)
                {
                    float planeDist = Mathf.Clamp(cam.nearClipPlane + 0.5f, cam.nearClipPlane + 0.05f, Mathf.Max(cam.nearClipPlane + 0.1f, cam.farClipPlane * 0.5f));
                    foreach (var c in Object.FindObjectsOfType<Canvas>())
                    {
                        if (c == null || !c.isActiveAndEnabled || !c.isRootCanvas || c.renderMode != RenderMode.ScreenSpaceOverlay)
                            continue;
                        overlayBackups.Add(new OverlayCanvasBackup(c));
                        c.renderMode = RenderMode.ScreenSpaceCamera;
                        c.worldCamera = cam;
                        c.planeDistance = planeDist;
                    }

                    if (overlayBackups.Count > 0)
                        Canvas.ForceUpdateCanvases();
                }

                cam.targetTexture = rt;
                cam.Render();

                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                tex.Apply();

                string probeHex = null;
                if (!string.IsNullOrWhiteSpace(probeCoord) && ValueParser.TryParseInts(probeCoord, 2, out var xy))
                {
                    int px = Mathf.Clamp(xy[0], 0, width - 1);
                    int py = Mathf.Clamp(xy[1], 0, height - 1);
                    probeHex = "#" + ColorUtility.ToHtmlStringRGBA(tex.GetPixel(px, py));
                }

                var png = tex.EncodeToPNG();
                var outDir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(outDir))
                    Directory.CreateDirectory(outDir);
                File.WriteAllBytes(outPath, png);

                return CliResult.Success(
                    $"Captured {width}x{height} PNG -> '{outPath}'" + (probeHex != null ? $" (probe={probeHex})" : string.Empty),
                    new { path = outPath, width, height, probe = probeHex },
                    new[] { outPath });
            }
            finally
            {
                if (overlayBackups != null)
                {
                    for (int i = 0; i < overlayBackups.Count; i++)
                        overlayBackups[i].Restore();
                    if (overlayBackups.Count > 0)
                        Canvas.ForceUpdateCanvases();
                }

                if (restoreTransform)
                {
                    cam.transform.position = origPos;
                    cam.transform.rotation = origRot;
                    cam.fieldOfView = origFov;
                    cam.orthographic = origOrtho;
                    cam.orthographicSize = origOrthoSize;
                }

                cam.targetTexture = prevTarget;
                RenderTexture.active = prevActive;
                RenderTexture.ReleaseTemporary(rt);
                Object.DestroyImmediate(tex);
            }
        }

        private static void ComputeAutoFraming(GameObject targetGo, Camera cam, float fovDeg, out string posStr, out string lookAtStr)
        {
            var bounds = new Bounds(targetGo.transform.position, Vector3.one);
            bool hasBounds = false;

            foreach (var r in targetGo.GetComponentsInChildren<Renderer>())
            {
                if (!hasBounds) { bounds = r.bounds; hasBounds = true; }
                else bounds.Encapsulate(r.bounds);
            }

            if (!hasBounds)
            {
                foreach (var col in targetGo.GetComponentsInChildren<Collider>())
                {
                    if (!hasBounds) { bounds = col.bounds; hasBounds = true; }
                    else bounds.Encapsulate(col.bounds);
                }
            }

            if (!hasBounds && targetGo.transform is RectTransform rt)
            {
                var corners = new Vector3[4];
                rt.GetWorldCorners(corners);
                bounds = new Bounds(corners[0], Vector3.zero);
                for (int i = 1; i < 4; i++)
                    bounds.Encapsulate(corners[i]);
                hasBounds = true;
            }

            float radius = Mathf.Max(bounds.extents.magnitude, 0.75f);
            float halfRad = Mathf.Max(fovDeg * 0.5f * Mathf.Deg2Rad, 0.15f);
            float dist = (radius / Mathf.Sin(halfRad)) * 1.15f;
            var viewDir = (cam != null && cam.transform.forward.sqrMagnitude > 0.01f)
                ? -cam.transform.forward.normalized
                : new Vector3(-0.55f, 0.45f, -0.7f).normalized;

            var eye = bounds.center + viewDir * dist;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            posStr = string.Format(inv, "{0:F3},{1:F3},{2:F3}", eye.x, eye.y, eye.z);
            lookAtStr = string.Format(inv, "{0:F3},{1:F3},{2:F3}", bounds.center.x, bounds.center.y, bounds.center.z);
        }

        private static string ResolveCapturePath(string rawOut, string prefix)
        {
            if (!string.IsNullOrWhiteSpace(rawOut))
                return Path.IsPathRooted(rawOut) ? rawOut : Path.GetFullPath(Path.Combine(EndpointFile.ProjectRoot, rawOut));

            var dir = Path.Combine(EndpointFile.CliDir, "captures");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        }

        [CliCommand("capture window", Summary = "Capture an open Unity EditorWindow by title or type name (or omit name to list open windows)")]
        public static CliResult CaptureEditorWindow([Arg(Pos = 0)] string window = null, [Arg] string @out = null)
        {
            var windows = Resources.FindObjectsOfTypeAll<EditorWindow>();
            if (string.IsNullOrWhiteSpace(window))
            {
                var openList = new System.Collections.Generic.List<object>();
                for (int i = 0; i < windows.Length; i++)
                {
                    var w = windows[i];
                    if (w == null) continue;
                    openList.Add(new
                    {
                        title = w.titleContent?.text ?? string.Empty,
                        type = w.GetType().FullName,
                        rect = $"{w.position.width:F0}x{w.position.height:F0}@{w.position.x:F0},{w.position.y:F0}"
                    });
                }

                return CliResult.Success($"Found {openList.Count} open EditorWindow(s).", openList);
            }

            EditorWindow matched = null;
            for (int i = 0; i < windows.Length; i++)
            {
                var w = windows[i];
                if (w == null) continue;
                var title = w.titleContent?.text ?? string.Empty;
                var tName = w.GetType().Name;
                if (title.IndexOf(window, StringComparison.OrdinalIgnoreCase) >= 0
                    || tName.IndexOf(window, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    matched = w;
                    break;
                }
            }

            if (matched == null)
                return CliResult.Fail("not_found", $"No open EditorWindow matched '{window}'. Run 'enops capture window' to list open windows.");

            matched.Repaint();
            int width = Mathf.Max(1, Mathf.RoundToInt(matched.position.width));
            int height = Mathf.Max(1, Mathf.RoundToInt(matched.position.height));
            var pixels = UnityEditorInternal.InternalEditorUtility.ReadScreenPixel(
                new Vector2(matched.position.x, matched.position.y), width, height);

            var tex = new Texture2D(width, height, TextureFormat.RGBA32, mipChain: false);
            try
            {
                tex.SetPixels(pixels);
                tex.Apply();
                var outPath = ResolveCapturePath(@out, "window_" + matched.GetType().Name);
                var outDir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(outDir))
                    Directory.CreateDirectory(outDir);
                File.WriteAllBytes(outPath, tex.EncodeToPNG());
                return CliResult.Success(
                    $"Captured EditorWindow '{matched.titleContent?.text}' ({width}x{height}) -> '{outPath}'.",
                    new { window = matched.titleContent?.text, type = matched.GetType().FullName, path = outPath, width, height },
                    new[] { outPath });
            }
            finally
            {
                Object.DestroyImmediate(tex);
            }
        }
    }
}
