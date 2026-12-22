using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using Object = UnityEngine.Object;

namespace GameObjectOps
{
    public readonly struct SymbolicRef
    {
        public string Id { get; }
        public string ComponentSpec { get; }

        public SymbolicRef(string id, string componentSpec)
        {
            Id = id;
            ComponentSpec = componentSpec ?? string.Empty;
        }
    }

    public static class ValueParser
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static bool IsSymbolicRef(string raw, out SymbolicRef symbolic)
        {
            symbolic = default;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            var trimmed = raw.Trim();
            if ((trimmed[0] != '$' && trimmed[0] != '@') || trimmed.Length < 2)
                return false;

            var body = trimmed.Substring(1);
            var hash = body.IndexOf('#');
            if (hash >= 0)
                symbolic = new SymbolicRef(body.Substring(0, hash), body.Substring(hash + 1));
            else
                symbolic = new SymbolicRef(body, string.Empty);

            return !string.IsNullOrWhiteSpace(symbolic.Id);
        }

        public static bool TryParse(Type targetType, string raw, out object result, out string error)
        {
            result = null;
            error = null;

            if (targetType == null)
            {
                error = "Target type is null.";
                return false;
            }

            var underlying = Nullable.GetUnderlyingType(targetType);
            if (underlying != null)
            {
                if (string.IsNullOrWhiteSpace(raw) || string.Equals(raw.Trim(), "null", StringComparison.OrdinalIgnoreCase))
                {
                    result = null;
                    return true;
                }

                targetType = underlying;
            }

            if (targetType == typeof(string))
            {
                result = raw ?? string.Empty;
                return true;
            }

            var text = (raw ?? string.Empty).Trim();

            if (targetType == typeof(TargetUri))
            {
                result = TargetUri.Parse(text);
                return true;
            }

            if (targetType == typeof(bool))
            {
                if (bool.TryParse(text, out var b)) { result = b; return true; }
                if (text == "1") { result = true; return true; }
                if (text == "0") { result = false; return true; }
                error = $"Cannot parse '{raw}' as Boolean.";
                return false;
            }

            if (targetType == typeof(int))
            {
                if (int.TryParse(text, NumberStyles.Integer, Inv, out var v)) { result = v; return true; }
                error = $"Cannot parse '{raw}' as Int32.";
                return false;
            }

            if (targetType == typeof(long))
            {
                if (long.TryParse(text, NumberStyles.Integer, Inv, out var v)) { result = v; return true; }
                error = $"Cannot parse '{raw}' as Int64.";
                return false;
            }

            if (targetType == typeof(float))
            {
                if (float.TryParse(text, NumberStyles.Float, Inv, out var v)) { result = v; return true; }
                error = $"Cannot parse '{raw}' as Single.";
                return false;
            }

            if (targetType == typeof(double))
            {
                if (double.TryParse(text, NumberStyles.Float, Inv, out var v)) { result = v; return true; }
                error = $"Cannot parse '{raw}' as Double.";
                return false;
            }

            if (targetType.IsEnum)
            {
                try
                {
                    result = Enum.Parse(targetType, text, ignoreCase: true);
                    return true;
                }
                catch
                {
                    error = $"Cannot parse '{raw}' as enum {targetType.Name}.";
                    return false;
                }
            }

            if (targetType == typeof(Vector2))
            {
                if (TryParseFloats(text, 2, out var f)) { result = new Vector2(f[0], f[1]); return true; }
                error = $"Expected 'x,y' for Vector2, got '{raw}'.";
                return false;
            }

            if (targetType == typeof(Vector3))
            {
                if (TryParseFloats(text, 3, out var f)) { result = new Vector3(f[0], f[1], f[2]); return true; }
                if (TryParseFloats(text, 2, out var f2)) { result = new Vector3(f2[0], f2[1], 0f); return true; }
                error = $"Expected 'x,y,z' for Vector3, got '{raw}'.";
                return false;
            }

            if (targetType == typeof(Vector4))
            {
                if (TryParseFloats(text, 4, out var f)) { result = new Vector4(f[0], f[1], f[2], f[3]); return true; }
                error = $"Expected 'x,y,z,w' for Vector4, got '{raw}'.";
                return false;
            }

            if (targetType == typeof(Vector2Int))
            {
                if (TryParseInts(text, 2, out var n)) { result = new Vector2Int(n[0], n[1]); return true; }
                error = $"Expected 'x,y' integers for Vector2Int, got '{raw}'.";
                return false;
            }

            if (targetType == typeof(Vector3Int))
            {
                if (TryParseInts(text, 3, out var n)) { result = new Vector3Int(n[0], n[1], n[2]); return true; }
                error = $"Expected 'x,y,z' integers for Vector3Int, got '{raw}'.";
                return false;
            }

            if (targetType == typeof(Quaternion))
            {
                if (TryParseFloats(text, 4, out var q)) { result = new Quaternion(q[0], q[1], q[2], q[3]); return true; }
                if (TryParseFloats(text, 3, out var e)) { result = Quaternion.Euler(e[0], e[1], e[2]); return true; }
                error = $"Expected Euler 'x,y,z' or Quaternion 'x,y,z,w', got '{raw}'.";
                return false;
            }

            if (targetType == typeof(Color) || targetType == typeof(Color32))
            {
                if (TryParseColor(text, out var c))
                {
                    result = targetType == typeof(Color32) ? (object)(Color32)c : c;
                    return true;
                }

                error = $"Expected '#RRGGBB[AA]' or 'r,g,b[,a]', got '{raw}'.";
                return false;
            }

            if (targetType == typeof(Rect))
            {
                if (TryParseFloats(text, 4, out var r)) { result = new Rect(r[0], r[1], r[2], r[3]); return true; }
                error = $"Expected 'x,y,w,h' for Rect, got '{raw}'.";
                return false;
            }

            if (targetType == typeof(Bounds))
            {
                if (TryParseFloats(text, 6, out var b))
                {
                    result = new Bounds(new Vector3(b[0], b[1], b[2]), new Vector3(b[3], b[4], b[5]));
                    return true;
                }

                error = $"Expected 'cx,cy,cz,sx,sy,sz' for Bounds, got '{raw}'.";
                return false;
            }

            if (targetType == typeof(AnimationCurve))
            {
                if (TryParseCurve(text, out var curve)) { result = curve; return true; }
                error = $"Expected 't0:v0, t1:v1' for AnimationCurve, got '{raw}'.";
                return false;
            }

            if (targetType == typeof(Gradient))
            {
                if (TryParseGradient(text, out var gradient)) { result = gradient; return true; }
                error = $"Expected 't0:#RRGGBB, t1:#RRGGBB' for Gradient, got '{raw}'.";
                return false;
            }

            if (targetType == typeof(LayerMask))
            {
                if (TryParseLayerMask(text, out var maskVal)) { result = (LayerMask)maskVal; return true; }
                error = $"Expected layer names ('Default|UI', 'Everything', 'Nothing') or int mask for LayerMask, got '{raw}'.";
                return false;
            }

            if (typeof(Object).IsAssignableFrom(targetType))
            {
                if (string.IsNullOrEmpty(text) || string.Equals(text, "null", StringComparison.OrdinalIgnoreCase))
                {
                    result = null;
                    return true;
                }

                try
                {
                    var resolved = ObjectResolver.Resolve(text);
                    if (resolved.Target != null && targetType.IsAssignableFrom(resolved.Target.GetType()))
                    {
                        result = resolved.Target;
                        return true;
                    }

                    if (resolved.GameObject != null && typeof(Component).IsAssignableFrom(targetType))
                    {
                        var comp = resolved.GameObject.GetComponent(targetType);
                        if (comp != null)
                        {
                            result = comp;
                            return true;
                        }
                    }

                    if (targetType == typeof(Sprite) && !string.IsNullOrEmpty(resolved.AssetPath))
                    {
                        var sprite = UnityEditor.AssetDatabase.LoadAssetAtPath<Sprite>(resolved.AssetPath);
                        if (sprite != null)
                        {
                            result = sprite;
                            return true;
                        }
                    }

                    error = $"Resolved '{text}' to {resolved.Target?.GetType().Name ?? "null"}, which is not assignable to {targetType.Name}.";
                    return false;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }

            if (targetType.IsArray)
            {
                var elemType = targetType.GetElementType();
                return TryParseCollection(elemType, text, asArray: true, out result, out error);
            }

            if (targetType.IsGenericType && targetType.GetGenericTypeDefinition() == typeof(List<>))
            {
                var elemType = targetType.GetGenericArguments()[0];
                return TryParseCollection(elemType, text, asArray: false, out result, out error);
            }

            error = $"Unsupported value conversion to type '{targetType.FullName}'.";
            return false;
        }

        public static bool TryParseLayerMask(string text, out int mask)
        {
            mask = 0;
            if (string.IsNullOrWhiteSpace(text) || string.Equals(text, "Nothing", StringComparison.OrdinalIgnoreCase))
            {
                mask = 0;
                return true;
            }

            if (string.Equals(text, "Everything", StringComparison.OrdinalIgnoreCase) || text == "~0")
            {
                mask = -1;
                return true;
            }

            if (int.TryParse(text, NumberStyles.Integer, Inv, out var directInt))
            {
                mask = directInt;
                return true;
            }

            var parts = text.Split(new[] { '|', ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                return false;

            int acc = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                var layerName = parts[i].Trim();
                int idx = LayerMask.NameToLayer(layerName);
                if (idx < 0)
                    return false;
                acc |= 1 << idx;
            }

            mask = acc;
            return true;
        }

        public static bool TryParseColor(string text, out Color color)
        {
            color = Color.white;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            var hex = text.StartsWith("#", StringComparison.Ordinal) ? text : "#" + text;
            if (text.StartsWith("#", StringComparison.Ordinal) && ColorUtility.TryParseHtmlString(hex, out color))
                return true;

            if (TryParseFloats(text, 4, out var rgba))
            {
                color = new Color(rgba[0], rgba[1], rgba[2], rgba[3]);
                return true;
            }

            if (TryParseFloats(text, 3, out var rgb))
            {
                color = new Color(rgb[0], rgb[1], rgb[2], 1f);
                return true;
            }

            return ColorUtility.TryParseHtmlString(text, out color);
        }

        public static bool TryParseFloats(string text, int expectedCount, out float[] values)
        {
            values = null;
            var cleaned = text.Trim('[', ']', '(', ')');
            var parts = cleaned.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != expectedCount)
                return false;

            var arr = new float[expectedCount];
            for (int i = 0; i < expectedCount; i++)
            {
                if (!float.TryParse(parts[i].Trim(), NumberStyles.Float, Inv, out arr[i]))
                    return false;
            }

            values = arr;
            return true;
        }

        public static bool TryParseInts(string text, int expectedCount, out int[] values)
        {
            values = null;
            var cleaned = text.Trim('[', ']', '(', ')');
            var parts = cleaned.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != expectedCount)
                return false;

            var arr = new int[expectedCount];
            for (int i = 0; i < expectedCount; i++)
            {
                if (!int.TryParse(parts[i].Trim(), NumberStyles.Integer, Inv, out arr[i]))
                    return false;
            }

            values = arr;
            return true;
        }

        private static bool TryParseCurve(string text, out AnimationCurve curve)
        {
            curve = null;
            var pairs = text.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (pairs.Length == 0)
                return false;

            var keys = new List<Keyframe>(pairs.Length);
            for (int i = 0; i < pairs.Length; i++)
            {
                var kv = pairs[i].Split(':');
                if (kv.Length != 2)
                    return false;
                if (!float.TryParse(kv[0].Trim(), NumberStyles.Float, Inv, out var t)
                    || !float.TryParse(kv[1].Trim(), NumberStyles.Float, Inv, out var v))
                    return false;
                keys.Add(new Keyframe(t, v));
            }

            curve = new AnimationCurve(keys.ToArray());
            return true;
        }

        private static bool TryParseGradient(string text, out Gradient gradient)
        {
            gradient = null;
            var pairs = text.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (pairs.Length == 0)
                return false;

            var colorKeys = new List<GradientColorKey>(pairs.Length);
            var alphaKeys = new List<GradientAlphaKey>(pairs.Length);

            for (int i = 0; i < pairs.Length; i++)
            {
                var kv = pairs[i].Split(':');
                if (kv.Length != 2)
                    return false;
                if (!float.TryParse(kv[0].Trim(), NumberStyles.Float, Inv, out var t)
                    || !TryParseColor(kv[1].Trim(), out var col))
                    return false;

                colorKeys.Add(new GradientColorKey(col, Mathf.Clamp01(t)));
                alphaKeys.Add(new GradientAlphaKey(col.a, Mathf.Clamp01(t)));
            }

            gradient = new Gradient();
            gradient.SetKeys(colorKeys.ToArray(), alphaKeys.ToArray());
            return true;
        }

        private static bool TryParseCollection(Type elemType, string text, bool asArray, out object result, out string error)
        {
            result = null;
            error = null;

            var items = string.IsNullOrWhiteSpace(text)
                ? Array.Empty<string>()
                : text.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);

            var arr = Array.CreateInstance(elemType, items.Length);
            for (int i = 0; i < items.Length; i++)
            {
                if (!TryParse(elemType, items[i].Trim(), out var parsed, out error))
                    return false;
                arr.SetValue(parsed, i);
            }

            if (asArray)
            {
                result = arr;
                return true;
            }

            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elemType));
            for (int i = 0; i < arr.Length; i++)
                list.Add(arr.GetValue(i));
            result = list;
            return true;
        }
    }
}
