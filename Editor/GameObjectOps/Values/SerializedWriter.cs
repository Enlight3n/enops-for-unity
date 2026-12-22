using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace GameObjectOps
{
    public static class SerializedWriter
    {
        public static void Set(Object target, string propertyOrMember, string rawValue)
        {
            if (target == null)
                throw new ArgumentNullException(nameof(target));
            if (string.IsNullOrWhiteSpace(propertyOrMember))
                throw new ArgumentException("Property name is empty.", nameof(propertyOrMember));

            var so = new SerializedObject(target);
            so.Update();

            var prop = FindSerializedPropertyFlexible(so, propertyOrMember);
            if (prop != null)
            {
                // If C++ TypeTree exposes an enum as Integer (e.g. TextureImporter.m_TextureType) and user passed enum name, prefer reflected enum setter.
                if (prop.propertyType == SerializedPropertyType.Integer
                    && !long.TryParse((rawValue ?? string.Empty).Trim(), out _)
                    && TrySetReflectedMember(target, propertyOrMember, rawValue, out _))
                {
                    EditorUtility.SetDirty(target);
                    return;
                }

                AssignSerializedProperty(prop, rawValue);
                so.ApplyModifiedProperties();
                EditorUtility.SetDirty(target);
                return;
            }

            // Fallback to public/non-public C# property or field (with Undo.RecordObject).
            if (TrySetReflectedMember(target, propertyOrMember, rawValue, out var reflectError))
            {
                EditorUtility.SetDirty(target);
                return;
            }

            throw new KeyNotFoundException(
                $"Member or SerializedProperty '{propertyOrMember}' not found on {target.GetType().Name}. {reflectError}");
        }

        /// <summary>
        /// Assigns multiple serialized properties or reflected members on a single target using ONE SerializedObject and ONE ApplyModifiedProperties() flush.
        /// </summary>
        public static void SetMany(Object target, IEnumerable<KeyValuePair<string, string>> properties)
        {
            if (target == null)
                throw new ArgumentNullException(nameof(target));
            if (properties == null)
                return;

            SerializedObject so = null;
            bool soModified = false;
            bool anyWritten = false;

            // 复用同一 SerializedObject 批量写入所有字段，仅在遇到反射回退成员时按序先刷盘再 Update，收尾单次 ApplyModifiedProperties
            foreach (var kv in properties)
            {
                var propertyOrMember = kv.Key;
                var rawValue = kv.Value;
                if (string.IsNullOrWhiteSpace(propertyOrMember))
                    throw new ArgumentException("Property name is empty.", nameof(properties));

                if (so == null)
                {
                    so = new SerializedObject(target);
                    so.Update();
                }

                var prop = FindSerializedPropertyFlexible(so, propertyOrMember);
                if (prop != null)
                {
                    if (prop.propertyType == SerializedPropertyType.Integer
                        && !long.TryParse((rawValue ?? string.Empty).Trim(), out _))
                    {
                        if (soModified)
                        {
                            so.ApplyModifiedProperties();
                            soModified = false;
                        }

                        if (TrySetReflectedMember(target, propertyOrMember, rawValue, out _))
                        {
                            so.Update();
                            anyWritten = true;
                            continue;
                        }
                    }

                    AssignSerializedProperty(prop, rawValue);
                    soModified = true;
                    anyWritten = true;
                    continue;
                }

                if (soModified)
                {
                    so.ApplyModifiedProperties();
                    soModified = false;
                }

                if (TrySetReflectedMember(target, propertyOrMember, rawValue, out var reflectError))
                {
                    so.Update();
                    anyWritten = true;
                    continue;
                }

                throw new KeyNotFoundException(
                    $"Member or SerializedProperty '{propertyOrMember}' not found on {target.GetType().Name}. {reflectError}");
            }

            if (soModified && so != null)
                so.ApplyModifiedProperties();
            if (anyWritten)
                EditorUtility.SetDirty(target);
        }

        public static object Get(Object target, string propertyOrMember)
        {
            if (target == null)
                throw new ArgumentNullException(nameof(target));

            var so = new SerializedObject(target);
            so.Update();
            var prop = FindSerializedPropertyFlexible(so, propertyOrMember);
            if (prop != null)
                return ReadSerializedPropertyValue(prop);

            var type = target.GetType();
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.IgnoreCase;
            var pi = type.GetProperty(propertyOrMember, Flags);
            if (pi != null && pi.CanRead)
                return pi.GetValue(target);

            var fi = type.GetField(propertyOrMember, Flags);
            if (fi != null)
                return fi.GetValue(target);

            throw new KeyNotFoundException($"Property '{propertyOrMember}' not found on {type.Name}.");
        }

        public static SerializedProperty FindSerializedPropertyFlexible(SerializedObject so, string path)
        {
            var normalized = NormalizeArraySyntax(path);
            var direct = so.FindProperty(normalized);
            if (direct != null)
                return direct;

            if (!normalized.StartsWith("m_", StringComparison.Ordinal) && normalized.Length > 0)
            {
                var pascal = "m_" + char.ToUpperInvariant(normalized[0]) + normalized.Substring(1);
                var mProp = so.FindProperty(pascal);
                if (mProp != null)
                    return mProp;
            }

            if (normalized.IndexOf('.') < 0 && normalized.IndexOf("k__BackingField", StringComparison.Ordinal) < 0)
            {
                var backing = so.FindProperty($"<{normalized}>k__BackingField");
                if (backing != null)
                    return backing;

                // Match space-separated C++ ProjectSettings properties like "Fixed Timestep" via canonical key "fixedTimestep".
                var canonicalTarget = CanonicalizeKey(normalized);
                if (canonicalTarget.Length > 0)
                {
                    var iter = so.GetIterator();
                    bool enterChildren = true;
                    while (iter.NextVisible(enterChildren))
                    {
                        enterChildren = false;
                        if (string.Equals(CanonicalizeKey(iter.propertyPath), canonicalTarget, StringComparison.OrdinalIgnoreCase))
                            return so.FindProperty(iter.propertyPath);
                    }
                }
            }

            return null;
        }

        private static string CanonicalizeKey(string key)
        {
            if (string.IsNullOrEmpty(key))
                return string.Empty;

            var s = key.StartsWith("m_", StringComparison.OrdinalIgnoreCase) ? key.Substring(2) : key;
            var sb = new System.Text.StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsLetterOrDigit(c))
                    sb.Append(c);
            }

            return sb.ToString();
        }

        public static SerializedProperty FindPropertyRelativeFlexible(SerializedProperty parent, string name)
        {
            var direct = parent.FindPropertyRelative(name);
            if (direct != null)
                return direct;

            if (!name.StartsWith("m_", StringComparison.Ordinal) && name.Length > 0)
            {
                var mProp = parent.FindPropertyRelative("m_" + char.ToUpperInvariant(name[0]) + name.Substring(1));
                if (mProp != null)
                    return mProp;
            }

            if (name.IndexOf('.') < 0 && name.IndexOf("k__BackingField", StringComparison.Ordinal) < 0)
            {
                var backing = parent.FindPropertyRelative($"<{name}>k__BackingField");
                if (backing != null)
                    return backing;
            }

            return null;
        }

        public static void AssignSerializedProperty(SerializedProperty prop, string rawValue)
        {
            var text = (rawValue ?? string.Empty).Trim();

            switch (prop.propertyType)
            {
                case SerializedPropertyType.Integer:
                    if (!ValueParser.TryParse(typeof(long), text, out var lVal, out var iErr))
                        throw new FormatException($"Property '{prop.propertyPath}': {iErr}");
                    prop.longValue = (long)lVal;
                    break;

                case SerializedPropertyType.Boolean:
                    if (!ValueParser.TryParse(typeof(bool), text, out var bVal, out var bErr))
                        throw new FormatException($"Property '{prop.propertyPath}': {bErr}");
                    prop.boolValue = (bool)bVal;
                    break;

                case SerializedPropertyType.Float:
                    if (!ValueParser.TryParse(typeof(double), text, out var dVal, out var fErr))
                        throw new FormatException($"Property '{prop.propertyPath}': {fErr}");
                    prop.doubleValue = (double)dVal;
                    break;

                case SerializedPropertyType.String:
                    prop.stringValue = rawValue ?? string.Empty;
                    break;

                case SerializedPropertyType.Color:
                    if (!ValueParser.TryParseColor(text, out var col))
                        throw new FormatException($"Property '{prop.propertyPath}': invalid color '{rawValue}'.");
                    prop.colorValue = col;
                    break;

                case SerializedPropertyType.LayerMask:
                    if (!ValueParser.TryParseLayerMask(text, out var mask))
                        throw new FormatException($"Property '{prop.propertyPath}': invalid LayerMask '{rawValue}'.");
                    prop.intValue = mask;
                    break;

                case SerializedPropertyType.Enum:
                    AssignEnumProperty(prop, text);
                    break;

                case SerializedPropertyType.Vector2:
                    if (!ValueParser.TryParse(typeof(Vector2), text, out var v2, out var v2Err))
                        throw new FormatException($"Property '{prop.propertyPath}': {v2Err}");
                    prop.vector2Value = (Vector2)v2;
                    break;

                case SerializedPropertyType.Vector3:
                    if (!ValueParser.TryParse(typeof(Vector3), text, out var v3, out var v3Err))
                        throw new FormatException($"Property '{prop.propertyPath}': {v3Err}");
                    prop.vector3Value = (Vector3)v3;
                    break;

                case SerializedPropertyType.Vector4:
                    if (!ValueParser.TryParse(typeof(Vector4), text, out var v4, out var v4Err))
                        throw new FormatException($"Property '{prop.propertyPath}': {v4Err}");
                    prop.vector4Value = (Vector4)v4;
                    break;

                case SerializedPropertyType.Vector2Int:
                    if (!ValueParser.TryParse(typeof(Vector2Int), text, out var v2i, out var v2iErr))
                        throw new FormatException($"Property '{prop.propertyPath}': {v2iErr}");
                    prop.vector2IntValue = (Vector2Int)v2i;
                    break;

                case SerializedPropertyType.Vector3Int:
                    if (!ValueParser.TryParse(typeof(Vector3Int), text, out var v3i, out var v3iErr))
                        throw new FormatException($"Property '{prop.propertyPath}': {v3iErr}");
                    prop.vector3IntValue = (Vector3Int)v3i;
                    break;

                case SerializedPropertyType.Quaternion:
                    if (!ValueParser.TryParse(typeof(Quaternion), text, out var quat, out var qErr))
                        throw new FormatException($"Property '{prop.propertyPath}': {qErr}");
                    prop.quaternionValue = (Quaternion)quat;
                    break;

                case SerializedPropertyType.Rect:
                    if (!ValueParser.TryParse(typeof(Rect), text, out var rect, out var rErr))
                        throw new FormatException($"Property '{prop.propertyPath}': {rErr}");
                    prop.rectValue = (Rect)rect;
                    break;

                case SerializedPropertyType.Bounds:
                    if (!ValueParser.TryParse(typeof(Bounds), text, out var bounds, out var bndErr))
                        throw new FormatException($"Property '{prop.propertyPath}': {bndErr}");
                    prop.boundsValue = (Bounds)bounds;
                    break;

                case SerializedPropertyType.AnimationCurve:
                    if (!ValueParser.TryParse(typeof(AnimationCurve), text, out var curve, out var cErr))
                        throw new FormatException($"Property '{prop.propertyPath}': {cErr}");
                    prop.animationCurveValue = (AnimationCurve)curve;
                    break;

                case SerializedPropertyType.Gradient:
                    if (!ValueParser.TryParse(typeof(Gradient), text, out var grad, out var gErr))
                        throw new FormatException($"Property '{prop.propertyPath}': {gErr}");
                    SetGradientValue(prop, (Gradient)grad);
                    break;

                case SerializedPropertyType.ObjectReference:
                    if (string.IsNullOrEmpty(text) || string.Equals(text, "null", StringComparison.OrdinalIgnoreCase))
                    {
                        prop.objectReferenceValue = null;
                    }
                    else
                    {
                        var resolved = ObjectResolver.Resolve(text);
                        prop.objectReferenceValue = CoerceObjectReference(prop, resolved);
                    }
                    break;

                case SerializedPropertyType.ManagedReference:
                    if (string.IsNullOrEmpty(text) || string.Equals(text, "null", StringComparison.OrdinalIgnoreCase))
                    {
                        prop.managedReferenceValue = null;
                    }
                    else
                    {
                        var typeName = text.StartsWith("type:", StringComparison.OrdinalIgnoreCase)
                            ? text.Substring(5).Trim()
                            : text;
                        var subType = TypeCacheRegistry.ResolveType(typeName);
                        if (subType == null)
                            throw new KeyNotFoundException($"ManagedReference subtype '{typeName}' not found.");
                        prop.managedReferenceValue = Activator.CreateInstance(subType);
                    }
                    break;

                case SerializedPropertyType.Generic:
                    if (prop.isArray)
                    {
                        char sep = text.IndexOf('|') >= 0 ? '|' : ',';
                        var items = string.IsNullOrWhiteSpace(text)
                            ? Array.Empty<string>()
                            : text.Split(new[] { sep }, StringSplitOptions.RemoveEmptyEntries);
                        prop.arraySize = items.Length;
                        for (int i = 0; i < items.Length; i++)
                            AssignSerializedProperty(prop.GetArrayElementAtIndex(i), items[i].Trim());
                        break;
                    }
                    throw new NotSupportedException($"Composite generic property '{prop.propertyPath}' must be addressed via leaf sub-properties.");

                default:
                    throw new NotSupportedException($"Unsupported SerializedPropertyType '{prop.propertyType}' on '{prop.propertyPath}'.");
            }
        }

        public static object ReadSerializedPropertyValue(SerializedProperty prop)
        {
            switch (prop.propertyType)
            {
                case SerializedPropertyType.Integer: return prop.longValue;
                case SerializedPropertyType.LayerMask: return prop.intValue;
                case SerializedPropertyType.Boolean: return prop.boolValue;
                case SerializedPropertyType.Float: return prop.doubleValue;
                case SerializedPropertyType.String: return prop.stringValue;
                case SerializedPropertyType.Color: return "#" + ColorUtility.ToHtmlStringRGBA(prop.colorValue);
                case SerializedPropertyType.Enum:
                    var names = prop.enumNames;
                    return prop.enumValueIndex >= 0 && prop.enumValueIndex < names.Length
                        ? names[prop.enumValueIndex]
                        : prop.intValue.ToString();
                case SerializedPropertyType.Vector2: return new[] { prop.vector2Value.x, prop.vector2Value.y };
                case SerializedPropertyType.Vector3: return new[] { prop.vector3Value.x, prop.vector3Value.y, prop.vector3Value.z };
                case SerializedPropertyType.Vector4: return new[] { prop.vector4Value.x, prop.vector4Value.y, prop.vector4Value.z, prop.vector4Value.w };
                case SerializedPropertyType.Vector2Int: return new[] { prop.vector2IntValue.x, prop.vector2IntValue.y };
                case SerializedPropertyType.Vector3Int: return new[] { prop.vector3IntValue.x, prop.vector3IntValue.y, prop.vector3IntValue.z };
                case SerializedPropertyType.Quaternion:
                    var e = prop.quaternionValue.eulerAngles;
                    return new[] { e.x, e.y, e.z };
                case SerializedPropertyType.Rect:
                    var r = prop.rectValue;
                    return new[] { r.x, r.y, r.width, r.height };
                case SerializedPropertyType.ObjectReference:
                    if (prop.objectReferenceValue == null)
                        return null;
                    var path = AssetDatabase.GetAssetPath(prop.objectReferenceValue);
                    return !string.IsNullOrEmpty(path) ? path : prop.objectReferenceValue.name;
                default:
                    return prop.propertyType.ToString();
            }
        }

        public static string CaptureSnapshotJson(Object target)
        {
            return target != null ? EditorJsonUtility.ToJson(target) : null;
        }

        public static void RestoreSnapshotJson(Object target, string snapshotJson)
        {
            if (target != null && !string.IsNullOrEmpty(snapshotJson))
            {
                EditorJsonUtility.FromJsonOverwrite(snapshotJson, target);
                EditorUtility.SetDirty(target);
            }
        }

        private static Object CoerceObjectReference(SerializedProperty prop, ResolvedTarget resolved)
        {
            if (resolved.Target == null)
                return null;

            // Match Sprite sub-asset automatically when assigning a Texture2D asset path to a Sprite field.
            if (prop.type.IndexOf("Sprite", StringComparison.OrdinalIgnoreCase) >= 0
                && !(resolved.Target is Sprite)
                && !string.IsNullOrEmpty(resolved.AssetPath))
            {
                var sprite = AssetDatabase.LoadAssetAtPath<Sprite>(resolved.AssetPath);
                if (sprite != null)
                    return sprite;
            }

            if (resolved.GameObject != null
                && prop.type.StartsWith("PPtr<$", StringComparison.Ordinal))
            {
                var expectedType = prop.type.Substring(6, prop.type.Length - 7);
                if (!string.Equals(expectedType, "GameObject", StringComparison.Ordinal))
                {
                    var compType = TypeCacheRegistry.ResolveComponentType(expectedType);
                    if (compType != null)
                    {
                        var comp = resolved.GameObject.GetComponent(compType);
                        if (comp != null)
                            return comp;
                    }
                }
            }

            return resolved.Target;
        }

        private static void AssignEnumProperty(SerializedProperty prop, string text)
        {
            var names = prop.enumNames;
            for (int i = 0; i < names.Length; i++)
            {
                if (string.Equals(names[i], text, StringComparison.OrdinalIgnoreCase))
                {
                    prop.enumValueIndex = i;
                    return;
                }
            }

            if (int.TryParse(text, out var intVal))
            {
                prop.intValue = intVal;
                return;
            }

            throw new FormatException($"Invalid enum value '{text}' for '{prop.propertyPath}'.");
        }

        private static void SetGradientValue(SerializedProperty prop, Gradient gradient)
        {
            var pi = typeof(SerializedProperty).GetProperty(
                "gradientValue",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (pi == null)
                throw new NotSupportedException("SerializedProperty.gradientValue reflection unavailable.");
            pi.SetValue(prop, gradient);
        }

        private static bool TrySetReflectedMember(Object target, string memberName, string rawValue, out string error)
        {
            error = string.Empty;
            var type = target.GetType();
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.IgnoreCase;

            var pi = type.GetProperty(memberName, Flags);
            if (pi != null && pi.CanWrite)
            {
                if (!ValueParser.TryParse(pi.PropertyType, rawValue, out var val, out error))
                    return false;
                Undo.RecordObject(target, $"Set {type.Name}.{pi.Name}");
                pi.SetValue(target, val);
                return true;
            }

            var fi = type.GetField(memberName, Flags);
            if (fi != null)
            {
                if (!ValueParser.TryParse(fi.FieldType, rawValue, out var val, out error))
                    return false;
                Undo.RecordObject(target, $"Set {type.Name}.{fi.Name}");
                fi.SetValue(target, val);
                return true;
            }

            return false;
        }

        private static string NormalizeArraySyntax(string path)
        {
            if (string.IsNullOrEmpty(path) || path.IndexOf('[') < 0)
                return path;

            // Convert foo[2].bar -> foo.Array.data[2].bar
            var sb = new System.Text.StringBuilder(path.Length + 16);
            for (int i = 0; i < path.Length; i++)
            {
                if (path[i] == '[' && (i < 5 || !path.Substring(i - 4, 4).Equals("data", StringComparison.Ordinal)))
                {
                    var close = path.IndexOf(']', i);
                    if (close > i)
                    {
                        sb.Append(".Array.data");
                        sb.Append(path, i, close - i + 1);
                        i = close;
                        continue;
                    }
                }

                sb.Append(path[i]);
            }

            return sb.ToString();
        }
    }
}
