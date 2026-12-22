using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GameObjectOps;
using UnityEditor;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace EnOps.Commands
{
    /// <summary>
    /// UGUI canvas layout inspection and EventSystem pointer interaction commands.
    /// Property mutations on UI components use unified 'ops apply' or 'ops set'.
    /// </summary>
    internal static class UguiCommands
    {
        [CliCommand("ugui canvases", Summary = "List all UGUI Canvases in loaded scenes")]
        public static CliResult ListCanvases()
        {
            var canvases = Object.FindObjectsOfType<Canvas>(includeInactive: true)
                .Select(c => new
                {
                    name = c.name,
                    path = ObjectResolver.GetHierarchyPath(c.transform),
                    renderMode = c.renderMode.ToString(),
                    sortingOrder = c.sortingOrder,
                    active = c.gameObject.activeInHierarchy
                })
                .ToArray();

            return CliResult.Success($"Found {canvases.Length} Canvas(es).", canvases);
        }

        [CliCommand("ugui tree", Summary = "Export compact UGUI RectTransform layout & interactive widget tree")]
        public static CliResult Tree([Arg(Pos = 0)] string root = null, [Arg] int depth = 5)
        {
            GameObject rootGo;
            if (!string.IsNullOrWhiteSpace(root))
            {
                rootGo = ObjectResolver.Resolve(root).GameObject;
            }
            else
            {
                var canvas = Object.FindObjectOfType<Canvas>();
                rootGo = canvas != null ? canvas.gameObject : null;
            }

            if (rootGo == null)
                return CliResult.Fail("not_found", "No Canvas or target UI root found.");

            var tree = BuildUiNode(rootGo.transform, 0, depth);
            return CliResult.Success($"Exported UGUI tree under '{rootGo.name}'.", tree);
        }

        [CliCommand("ugui click", Summary = "Simulate pointer click (or Button.onClick) on a UGUI element")]
        public static CliResult Click([Arg(Pos = 0)] TargetUri target)
        {
            var go = ObjectResolver.Resolve(target).GameObject
                     ?? throw new CliCommandException("invalid_arg", "Target is not a GameObject.");

            if (EditorApplication.isPlaying)
            {
                var es = EventSystem.current;
                var pointer = new PointerEventData(es);
                ExecuteEvents.ExecuteHierarchy(go, pointer, ExecuteEvents.pointerClickHandler);
                return CliResult.Success($"Dispatched PointerClick to '{ObjectResolver.GetHierarchyPath(go.transform)}'.");
            }

            var btn = go.GetComponent<Button>();
            if (btn != null)
            {
                btn.onClick.Invoke();
                return CliResult.Success($"Invoked Button.onClick on '{go.name}' (EditMode).");
            }

            return CliResult.Fail("wrong_mode", "Enter PlayMode for EventSystem pointer click dispatch on non-Button handlers.");
        }

        [CliCommand("ugui raycast", PlayMode = PlayModeGate.Play, Summary = "Raycast EventSystem at screen pixel coordinates (x,y) to inspect hit order / blockers")]
        public static CliResult Raycast([Arg(Pos = 0)] Vector2 screenPos)
        {
            var es = EventSystem.current;
            if (es == null)
                return CliResult.Fail("not_found", "EventSystem.current is null in PlayMode.");

            UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
            Canvas.ForceUpdateCanvases();

            var data = new PointerEventData(es) { position = screenPos };
            var hits = new List<RaycastResult>();
            es.RaycastAll(data, hits);

            var mapped = hits.Select((h, i) => new
            {
                order = i,
                name = h.gameObject.name,
                path = ObjectResolver.GetHierarchyPath(h.gameObject.transform),
                depth = h.depth,
                sortingOrder = h.sortingOrder
            }).ToArray();

            return CliResult.Success($"Raycast at {screenPos} hit {mapped.Length} UI element(s).", mapped);
        }

        [CliCommand("ugui input", PlayMode = PlayModeGate.Play, Summary = "Set interactive widget value in PlayMode (InputField/TMP_InputField/Toggle/Slider/Dropdown/ScrollRect) and fire runtime callbacks")]
        public static CliResult InputValue([Arg(Pos = 0)] TargetUri target, [Arg(Pos = 1)] string value)
        {
            var go = ObjectResolver.Resolve(target).GameObject
                     ?? throw new CliCommandException("invalid_arg", "Target is not a GameObject.");

            var inputField = go.GetComponent<InputField>();
            if (inputField != null)
            {
                inputField.text = value ?? string.Empty;
                inputField.onEndEdit?.Invoke(inputField.text);
                return CliResult.Success($"Set InputField '{go.name}' = '{inputField.text}' (fired onValueChanged & onEndEdit).");
            }

            // Support TextMeshPro TMP_InputField without hard assembly dependency.
            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null) continue;
                var ct = c.GetType();
                if (string.Equals(ct.Name, "TMP_InputField", StringComparison.Ordinal))
                {
                    var textProp = ct.GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
                    textProp?.SetValue(c, value ?? string.Empty);
                    var endEditProp = ct.GetProperty("onEndEdit", BindingFlags.Public | BindingFlags.Instance);
                    var endEditEvt = endEditProp?.GetValue(c);
                    endEditEvt?.GetType().GetMethod("Invoke", new[] { typeof(string) })?.Invoke(endEditEvt, new object[] { value ?? string.Empty });
                    return CliResult.Success($"Set TMP_InputField '{go.name}' = '{value}' (fired onValueChanged & onEndEdit).");
                }
            }

            var toggle = go.GetComponent<Toggle>();
            if (toggle != null)
            {
                if (!ValueParser.TryParse(typeof(bool), value, out var b, out var bErr))
                    return CliResult.Fail("invalid_arg", bErr);
                toggle.isOn = (bool)b;
                return CliResult.Success($"Set Toggle '{go.name}'.isOn = {toggle.isOn} (fired onValueChanged).");
            }

            var slider = go.GetComponent<Slider>();
            if (slider != null)
            {
                if (!ValueParser.TryParse(typeof(float), value, out var f, out var fErr))
                    return CliResult.Fail("invalid_arg", fErr);
                slider.value = (float)f;
                return CliResult.Success($"Set Slider '{go.name}'.value = {slider.value} (fired onValueChanged).");
            }

            var scrollbar = go.GetComponent<Scrollbar>();
            if (scrollbar != null)
            {
                if (!ValueParser.TryParse(typeof(float), value, out var sb, out var sbErr))
                    return CliResult.Fail("invalid_arg", sbErr);
                scrollbar.value = (float)sb;
                return CliResult.Success($"Set Scrollbar '{go.name}'.value = {scrollbar.value} (fired onValueChanged).");
            }

            var dropdown = go.GetComponent<Dropdown>();
            if (dropdown != null)
            {
                if (!ValueParser.TryParse(typeof(int), value, out var idx, out var dErr))
                    return CliResult.Fail("invalid_arg", dErr);
                dropdown.value = (int)idx;
                return CliResult.Success($"Set Dropdown '{go.name}'.value = {dropdown.value} (fired onValueChanged).");
            }

            var scrollRect = go.GetComponent<ScrollRect>();
            if (scrollRect != null)
            {
                if (!ValueParser.TryParse(typeof(Vector2), value, out var pos, out var srErr))
                    return CliResult.Fail("invalid_arg", srErr);
                scrollRect.normalizedPosition = (Vector2)pos;
                scrollRect.onValueChanged?.Invoke(scrollRect.normalizedPosition);
                return CliResult.Success($"Set ScrollRect '{go.name}'.normalizedPosition = {scrollRect.normalizedPosition} (fired onValueChanged).");
            }

            return CliResult.Fail("invalid_arg", $"No supported interactive UI widget (InputField/TMP_InputField/Toggle/Slider/Scrollbar/Dropdown/ScrollRect) found on '{go.name}'.");
        }

        private static object BuildUiNode(Transform tr, int depth, int maxDepth)
        {
            var rt = tr as RectTransform;
            string textSnippet = ReadAnyText(tr.gameObject);
            var children = new List<object>();

            if (depth < maxDepth)
            {
                for (int i = 0; i < tr.childCount; i++)
                    children.Add(BuildUiNode(tr.GetChild(i), depth + 1, maxDepth));
            }

            return new
            {
                name = tr.name,
                path = ObjectResolver.GetHierarchyPath(tr),
                active = tr.gameObject.activeSelf,
                rect = rt != null ? $"{rt.rect.width:F0}x{rt.rect.height:F0}@{rt.anchoredPosition.x:F0},{rt.anchoredPosition.y:F0}" : null,
                interactable = tr.GetComponent<Selectable>() != null,
                text = textSnippet,
                children
            };
        }

        private static string ReadAnyText(GameObject go)
        {
            var t = go.GetComponent<Text>();
            if (t != null) return t.text;
            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null) continue;
                var ct = c.GetType();
                if (ct.Name.IndexOf("TMP_", StringComparison.Ordinal) >= 0 || ct.Name.IndexOf("TextMeshPro", StringComparison.Ordinal) >= 0)
                {
                    var p = ct.GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
                    if (p != null) return p.GetValue(c) as string;
                }
            }

            return null;
        }
    }
}
