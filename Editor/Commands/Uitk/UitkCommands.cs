using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GameObjectOps;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace EnOps.Commands
{
    /// <summary>
    /// UI Toolkit (UIDocument and EditorWindow VisualElement) hierarchy inspection and interactive click/toggle dispatch.
    /// </summary>
    internal static class UitkCommands
    {
        #region UI Toolkit Commands

        /// <summary>
        /// Exports the VisualElement layout tree of a scene UIDocument or an open EditorWindow.
        /// </summary>
        [CliCommand("uitk tree", Summary = "Export UI Toolkit VisualElement hierarchy for a scene UIDocument or open EditorWindow")]
        public static CliResult ExportTree([Arg(Pos = 0)] string targetOrWindow = null, [Arg] int depth = 5)
        {
            if (!TryResolveRootVisualElement(targetOrWindow, out var root, out var ownerLabel, out var err))
                return CliResult.Fail("not_found", err);

            var tree = BuildElementNode(root, 0, depth);
            return CliResult.Success($"Exported UI Toolkit tree for '{ownerLabel}'.", new { owner = ownerLabel, tree });
        }

        /// <summary>
        /// Simulates a click or toggle interaction on a UI Toolkit VisualElement matched by #name, .class, or text substring.
        /// </summary>
        [CliCommand("uitk click", Summary = "Invoke a UI Toolkit Button/Toggle or ClickEvent by '#name', '.class', or label text")]
        public static CliResult ClickElement([Arg(Pos = 0)] string targetOrWindow, [Arg(Pos = 1)] string query)
        {
            if (!TryResolveRootVisualElement(targetOrWindow, out var root, out var ownerLabel, out var err))
                return CliResult.Fail("not_found", err);

            var elem = QueryVisualElement(root, query);
            if (elem == null)
                return CliResult.Fail("not_found", $"No VisualElement matched '{query}' inside '{ownerLabel}'.");

            if (elem is Toggle tog)
            {
                tog.value = !tog.value;
                return CliResult.Success($"Toggled UI Toolkit Toggle '{elem.name}' -> {tog.value} in '{ownerLabel}'.");
            }

            if (elem is Button btn)
            {
                // Invoke Button.clickable internal Invoke or standard NavigationSubmitEvent so EditorWindow buttons trigger reliably.
                var clickable = btn.clickable;
                var invokeMethod = clickable?.GetType().GetMethod("Invoke", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(EventBase) }, null);
                using (var submit = NavigationSubmitEvent.GetPooled())
                {
                    submit.target = btn;
                    if (invokeMethod != null)
                        invokeMethod.Invoke(clickable, new object[] { submit });
                    else
                        btn.SendEvent(submit);
                }

                return CliResult.Success($"Clicked UI Toolkit Button '{(string.IsNullOrEmpty(btn.name) ? btn.text : btn.name)}' in '{ownerLabel}'.");
            }

            using (var clickEvt = ClickEvent.GetPooled())
            {
                clickEvt.target = elem;
                elem.SendEvent(clickEvt);
            }

            return CliResult.Success($"Dispatched ClickEvent to VisualElement '{elem.GetType().Name}#{elem.name}' in '{ownerLabel}'.");
        }

        #endregion

        #region Helpers

        private static bool TryResolveRootVisualElement(string spec, out VisualElement root, out string label, out string error)
        {
            root = null;
            label = null;
            error = null;

            if (string.IsNullOrWhiteSpace(spec))
            {
                var doc = Object.FindObjectOfType<UIDocument>();
                if (doc != null && doc.rootVisualElement != null)
                {
                    root = doc.rootVisualElement;
                    label = $"UIDocument:{doc.name}";
                    return true;
                }

                error = "No active UIDocument in scene. Specify a UIDocument TargetUri or EditorWindow title/type.";
                return false;
            }

            // 1. Try open EditorWindow by title or type name first when spec doesn't look like a scene path.
            foreach (var win in Resources.FindObjectsOfTypeAll<EditorWindow>())
            {
                if (win == null) continue;
                var title = win.titleContent?.text ?? string.Empty;
                var tName = win.GetType().Name;
                if (string.Equals(title, spec, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(tName, spec, StringComparison.OrdinalIgnoreCase)
                    || title.IndexOf(spec, StringComparison.OrdinalIgnoreCase) >= 0
                    || tName.IndexOf(spec, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    root = win.rootVisualElement;
                    label = $"EditorWindow:{title}({tName})";
                    return root != null;
                }
            }

            // 2. Try scene UIDocument via TargetUri.
            try
            {
                var resolved = ObjectResolver.Resolve(spec);
                var doc = resolved.Target as UIDocument ?? resolved.GameObject?.GetComponent<UIDocument>();
                if (doc != null && doc.rootVisualElement != null)
                {
                    root = doc.rootVisualElement;
                    label = $"UIDocument:{doc.name}";
                    return true;
                }
            }
            catch
            {
                // Reported below.
            }

            error = $"Could not find open EditorWindow or scene UIDocument matching '{spec}'.";
            return false;
        }

        private static VisualElement QueryVisualElement(VisualElement root, string query)
        {
            if (root == null || string.IsNullOrWhiteSpace(query))
                return null;

            var q = query.Trim();
            if (q.StartsWith("#", StringComparison.Ordinal))
                return root.Q(name: q.Substring(1));
            if (q.StartsWith(".", StringComparison.Ordinal))
                return root.Q(className: q.Substring(1));

            var byName = root.Q(name: q);
            if (byName != null)
                return byName;

            return FindByTextRecursive(root, q);
        }

        private static VisualElement FindByTextRecursive(VisualElement current, string textQuery)
        {
            if (current is TextElement te && !string.IsNullOrEmpty(te.text)
                && te.text.IndexOf(textQuery, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return current;
            }

            int count = current.hierarchy.childCount;
            for (int i = 0; i < count; i++)
            {
                var hit = FindByTextRecursive(current.hierarchy[i], textQuery);
                if (hit != null)
                    return hit;
            }

            return null;
        }

        private static object BuildElementNode(VisualElement ve, int depth, int maxDepth)
        {
            var children = new List<object>();
            int childCount = ve.hierarchy.childCount;
            if (depth < maxDepth)
            {
                for (int i = 0; i < childCount; i++)
                    children.Add(BuildElementNode(ve.hierarchy[i], depth + 1, maxDepth));
            }

            var r = ve.layout;
            return new
            {
                type = ve.GetType().Name,
                name = string.IsNullOrEmpty(ve.name) ? null : ve.name,
                classes = ve.GetClasses().ToArray(),
                text = (ve as TextElement)?.text,
                visible = ve.visible,
                enabled = ve.enabledInHierarchy,
                layout = $"{r.width:F0}x{r.height:F0}@{r.x:F0},{r.y:F0}",
                childCount,
                children
            };
        }

        #endregion
    }
}
