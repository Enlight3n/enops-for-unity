using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using GameObjectOps;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace EnOps.Commands
{
    /// <summary>
    /// Direct Material and Shader inspection, mutation, zombie-property cleanup, and Shader compiler diagnostic commands.
    /// </summary>
    internal static class MaterialAndShaderCommands
    {
        #region Material Commands

        /// <summary>
        /// Creates a new Material asset bound to the specified Shader and optionally assigns initial shader properties.
        /// </summary>
        [CliCommand("mat create", Mutates = true, PlayMode = PlayModeGate.Edit, Summary = "Create a .mat asset with a target Shader and optional initial prop=val pairs")]
        public static CliResult CreateMaterial(
            CliContext ctx,
            [Arg(Pos = 0)] string path,
            [Arg(Pos = 1)] string shader,
            Dictionary<string, string> kv = null)
        {
            var normalized = NormalizeAssetPath(path);
            if (!normalized.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
                return CliResult.Fail("invalid_arg", $"Material path '{normalized}' must end with '.mat'.");

            var resolvedShader = ResolveShader(shader);
            if (resolvedShader == null)
                return CliResult.Fail("not_found", $"Shader '{shader}' could not be found.");

            var tempMat = new Material(resolvedShader);
            try
            {
                var applied = ApplyMaterialProperties(tempMat, kv);
                if (ctx.DryRun)
                {
                    UnityEngine.Object.DestroyImmediate(tempMat);
                    return CliResult.Success($"[dry-run] Validated Material '{normalized}' with shader '{resolvedShader.name}' ({applied.Count} property(s)).");
                }

                EnsureParentFolderExists(normalized);
                AssetDatabase.CreateAsset(tempMat, normalized);
                AssetDatabase.SaveAssets();
                return CliResult.Success(
                    $"Created Material '{normalized}' (shader='{resolvedShader.name}', props={applied.Count}).",
                    new { path = normalized, shader = resolvedShader.name, applied });
            }
            catch
            {
                if (tempMat != null && string.IsNullOrEmpty(AssetDatabase.GetAssetPath(tempMat)))
                    UnityEngine.Object.DestroyImmediate(tempMat);
                throw;
            }
        }

        /// <summary>
        /// Exports shader name, renderQueue, active keywords, and current property values with range metadata.
        /// </summary>
        [CliCommand("mat info", Summary = "Inspect Material shader, renderQueue, keywords, and typed property values")]
        public static CliResult InspectMaterial([Arg(Pos = 0)] string target)
        {
            var mat = ResolveMaterial(target);
            if (mat == null)
                return CliResult.Fail("not_found", $"Material not found for '{target}'.");

            var shader = mat.shader;
            var props = new List<object>();
            if (shader != null)
            {
                int count = shader.GetPropertyCount();
                for (int i = 0; i < count; i++)
                {
                    var pName = shader.GetPropertyName(i);
                    var pType = shader.GetPropertyType(i);
                    var range = pType == ShaderPropertyType.Range
                        ? new[] { shader.GetPropertyRangeLimits(i).x, shader.GetPropertyRangeLimits(i).y }
                        : null;
                    props.Add(new
                    {
                        name = pName,
                        type = pType.ToString(),
                        value = ReadMaterialPropertyValue(mat, pName, pType),
                        range
                    });
                }
            }

            var data = new
            {
                name = mat.name,
                path = AssetDatabase.GetAssetPath(mat),
                shader = shader != null ? shader.name : "<Missing>",
                renderQueue = mat.renderQueue,
                keywords = mat.shaderKeywords,
                propertyCount = props.Count,
                properties = props
            };

            return CliResult.Success(
                $"Material '{mat.name}' (shader='{data.shader}', queue={mat.renderQueue}, props={props.Count}, keywords={mat.shaderKeywords.Length}).",
                data);
        }

        /// <summary>
        /// Mutates Material shader, renderQueue, keywords, and typed shader properties with Undo support.
        /// </summary>
        [CliCommand("mat set", Mutates = true, Summary = "Set Material shader, renderQueue, keywords (--kw-on/--kw-off), and typed prop=val pairs")]
        public static CliResult SetMaterial(
            CliContext ctx,
            [Arg(Pos = 0)] string target,
            [Arg] string shader = null,
            [Arg] int queue = -999,
            [Arg] string kwOn = null,
            [Arg] string kwOff = null,
            Dictionary<string, string> kv = null)
        {
            var mat = ResolveMaterial(target);
            if (mat == null)
                return CliResult.Fail("not_found", $"Material not found for '{target}'.");

            var snapshot = ctx.DryRun ? EditorJsonUtility.ToJson(mat) : null;
            try
            {
                if (!ctx.DryRun)
                    Undo.RecordObject(mat, "enops: mat set");

                var changes = new List<string>();
                if (!string.IsNullOrWhiteSpace(shader))
                {
                    var newShader = ResolveShader(shader);
                    if (newShader == null)
                        return CliResult.Fail("not_found", $"Shader '{shader}' not found.");
                    mat.shader = newShader;
                    changes.Add($"shader={newShader.name}");
                }

                if (queue != -999)
                {
                    mat.renderQueue = queue;
                    changes.Add($"renderQueue={queue}");
                }

                if (!string.IsNullOrWhiteSpace(kwOn))
                {
                    foreach (var kw in kwOn.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var k = kw.Trim();
                        mat.EnableKeyword(k);
                        changes.Add($"+kw:{k}");
                    }
                }

                if (!string.IsNullOrWhiteSpace(kwOff))
                {
                    foreach (var kw in kwOff.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var k = kw.Trim();
                        mat.DisableKeyword(k);
                        changes.Add($"-kw:{k}");
                    }
                }

                changes.AddRange(ApplyMaterialProperties(mat, kv));
                if (changes.Count == 0)
                    return CliResult.Fail("invalid_arg", "No material changes specified (pass prop=val, --shader, --queue, --kw-on, or --kw-off).");

                if (ctx.DryRun)
                {
                    EditorJsonUtility.FromJsonOverwrite(snapshot, mat);
                    return CliResult.Success($"[dry-run] Validated {changes.Count} change(s) on Material '{mat.name}'.", changes);
                }

                EditorUtility.SetDirty(mat);
                if (!string.IsNullOrEmpty(AssetDatabase.GetAssetPath(mat)))
                    AssetDatabase.SaveAssetIfDirty(mat);

                return CliResult.Success($"Updated {changes.Count} setting(s) on Material '{mat.name}'.", changes);
            }
            catch
            {
                if (ctx.DryRun && !string.IsNullOrEmpty(snapshot))
                    EditorJsonUtility.FromJsonOverwrite(snapshot, mat);
                throw;
            }
        }

        /// <summary>
        /// Strips stale serialized properties from m_SavedProperties that no longer exist on the Material's current Shader.
        /// </summary>
        [CliCommand("mat clean", Mutates = true, Summary = "Remove stale serialized m_SavedProperties (m_TexEnvs/m_Floats/m_Ints/m_Colors) absent from current Shader")]
        public static CliResult CleanMaterial(CliContext ctx, [Arg(Pos = 0)] string target)
        {
            var mat = ResolveMaterial(target);
            if (mat == null)
                return CliResult.Fail("not_found", $"Material not found for '{target}'.");
            if (mat.shader == null)
                return CliResult.Fail("invalid_arg", $"Material '{mat.name}' has no valid Shader assigned.");

            var so = new SerializedObject(mat);
            so.Update();

            var removed = new List<string>();
            string[] buckets = { "m_SavedProperties.m_TexEnvs", "m_SavedProperties.m_Floats", "m_SavedProperties.m_Ints", "m_SavedProperties.m_Colors" };
            foreach (var bucketPath in buckets)
            {
                var arr = so.FindProperty(bucketPath);
                if (arr == null || !arr.isArray)
                    continue;

                for (int i = arr.arraySize - 1; i >= 0; i--)
                {
                    var elem = arr.GetArrayElementAtIndex(i);
                    var keyProp = elem.FindPropertyRelative("first");
                    var propName = keyProp != null ? keyProp.stringValue : null;
                    if (!string.IsNullOrEmpty(propName) && mat.shader.FindPropertyIndex(propName) < 0)
                    {
                        removed.Add(propName);
                        if (!ctx.DryRun)
                            arr.DeleteArrayElementAtIndex(i);
                    }
                }
            }

            if (!ctx.DryRun && removed.Count > 0)
            {
                Undo.RecordObject(mat, "enops: mat clean");
                so.ApplyModifiedProperties();
                EditorUtility.SetDirty(mat);
                if (!string.IsNullOrEmpty(AssetDatabase.GetAssetPath(mat)))
                    AssetDatabase.SaveAssetIfDirty(mat);
            }

            string prefix = ctx.DryRun ? "[dry-run] Would remove" : "Removed";
            return CliResult.Success(
                $"{prefix} {removed.Count} stale property(s) from Material '{mat.name}'.",
                new { material = mat.name, removedCount = removed.Count, removed });
        }

        #endregion

        #region Shader Commands

        /// <summary>
        /// Inspects a single Shader / ComputeShader's properties and compiler diagnostics, or scans the project for shaders with compile errors.
        /// </summary>
        [CliCommand("shader info", Summary = "Inspect Shader properties & compile errors, or omit path to scan project for broken Shaders")]
        public static CliResult ShaderInfo([Arg(Pos = 0)] string nameOrPath = null, [Arg] bool errorsOnly = false)
        {
            if (string.IsNullOrWhiteSpace(nameOrPath))
                return ScanProjectShaders(errorsOnly: true);

            var normalized = nameOrPath.Replace('\\', '/');
            ObjectResolver.EnsureAssetFreshOnDemand(normalized);

            var compute = AssetDatabase.LoadAssetAtPath<ComputeShader>(normalized);
            if (compute != null)
            {
                var msgs = ShaderUtil.GetComputeShaderMessages(compute)
                    .Select(FormatShaderMessage)
                    .ToArray();
                return CliResult.Success(
                    $"ComputeShader '{compute.name}' (messages={msgs.Length}).",
                    new { name = compute.name, path = normalized, kind = "ComputeShader", messages = msgs });
            }

            var shader = ResolveShader(nameOrPath);
            if (shader == null)
                return CliResult.Fail("not_found", $"Shader '{nameOrPath}' not found.");

            var messages = ShaderUtil.GetShaderMessages(shader)
                .Where(m => !errorsOnly || m.severity == ShaderCompilerMessageSeverity.Error)
                .Select(FormatShaderMessage)
                .ToArray();

            var props = new List<object>();
            int count = shader.GetPropertyCount();
            for (int i = 0; i < count; i++)
            {
                var pType = shader.GetPropertyType(i);
                var range = pType == ShaderPropertyType.Range
                    ? new[] { shader.GetPropertyRangeLimits(i).x, shader.GetPropertyRangeLimits(i).y }
                    : null;
                props.Add(new
                {
                    name = shader.GetPropertyName(i),
                    type = pType.ToString(),
                    description = shader.GetPropertyDescription(i),
                    range
                });
            }

            bool hasErrors = ShaderUtil.ShaderHasError(shader);
            return CliResult.Success(
                $"Shader '{shader.name}' (hasError={hasErrors}, props={props.Count}, messages={messages.Length}).",
                new
                {
                    name = shader.name,
                    path = AssetDatabase.GetAssetPath(shader),
                    hasError = hasErrors,
                    propertyCount = props.Count,
                    properties = props,
                    messages
                });
        }

        #endregion

        #region Internal Helpers

        /// <summary>
        /// Scans all Shader and ComputeShader assets in the project and reports any with compiler errors or warnings.
        /// </summary>
        private static CliResult ScanProjectShaders(bool errorsOnly)
        {
            var broken = new List<object>();
            foreach (var guid in AssetDatabase.FindAssets("t:Shader"))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var s = AssetDatabase.LoadAssetAtPath<Shader>(path);
                if (s == null)
                    continue;
                int msgCount = ShaderUtil.GetShaderMessageCount(s);
                if (msgCount == 0 && !ShaderUtil.ShaderHasError(s))
                    continue;

                var msgs = ShaderUtil.GetShaderMessages(s)
                    .Where(m => !errorsOnly || m.severity == ShaderCompilerMessageSeverity.Error)
                    .Select(FormatShaderMessage)
                    .ToArray();
                if (msgs.Length > 0)
                    broken.Add(new { name = s.name, path, kind = "Shader", messages = msgs });
            }

            foreach (var guid in AssetDatabase.FindAssets("t:ComputeShader"))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var cs = AssetDatabase.LoadAssetAtPath<ComputeShader>(path);
                if (cs == null || ShaderUtil.GetComputeShaderMessageCount(cs) == 0)
                    continue;

                var msgs = ShaderUtil.GetComputeShaderMessages(cs)
                    .Where(m => !errorsOnly || m.severity == ShaderCompilerMessageSeverity.Error)
                    .Select(FormatShaderMessage)
                    .ToArray();
                if (msgs.Length > 0)
                    broken.Add(new { name = cs.name, path, kind = "ComputeShader", messages = msgs });
            }

            return CliResult.Success($"Scanned project shaders: {broken.Count} shader(s) with compiler errors.", broken);
        }

        /// <summary>
        /// Formats a Unity ShaderMessage record into a serializable diagnostic object.
        /// </summary>
        private static object FormatShaderMessage(ShaderMessage m) => new
        {
            severity = m.severity.ToString(),
            file = m.file,
            line = m.line,
            platform = m.platform.ToString(),
            message = m.message
        };

        /// <summary>
        /// Resolves a Material from an asset path, TargetUri, or scene Renderer target.
        /// </summary>
        private static Material ResolveMaterial(string spec)
        {
            if (string.IsNullOrWhiteSpace(spec))
                return null;

            var normalized = NormalizeAssetPath(spec);
            ObjectResolver.EnsureAssetFreshOnDemand(normalized);
            var direct = AssetDatabase.LoadAssetAtPath<Material>(normalized);
            if (direct != null)
                return direct;

            var resolved = ObjectResolver.Resolve(spec);
            if (resolved.Target is Material m)
                return m;
            if (resolved.Target is Renderer r)
                return r.sharedMaterial;
            if (resolved.GameObject != null)
            {
                var goRenderer = resolved.GameObject.GetComponent<Renderer>();
                if (goRenderer != null)
                    return goRenderer.sharedMaterial;
            }

            return null;
        }

        /// <summary>
        /// Resolves a Shader by asset path or registered shader name.
        /// </summary>
        private static Shader ResolveShader(string shaderNameOrPath)
        {
            if (string.IsNullOrWhiteSpace(shaderNameOrPath))
                return null;

            var normalized = NormalizeAssetPath(shaderNameOrPath);
            if (normalized.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
            {
                ObjectResolver.EnsureAssetFreshOnDemand(normalized);
                var assetShader = AssetDatabase.LoadAssetAtPath<Shader>(normalized);
                if (assetShader != null)
                    return assetShader;
            }

            return Shader.Find(shaderNameOrPath);
        }

        /// <summary>
        /// Applies typed key=value shader properties (including _ST texture scale/offset) to a Material.
        /// </summary>
        private static List<string> ApplyMaterialProperties(Material mat, Dictionary<string, string> kv)
        {
            var applied = new List<string>();
            if (kv == null || kv.Count == 0)
                return applied;

            var shader = mat.shader ?? throw new CliCommandException("invalid_arg", $"Material '{mat.name}' has no Shader assigned.");

            foreach (var pair in kv)
            {
                var propName = pair.Key;
                var rawVal = (pair.Value ?? string.Empty).Trim();

                // Support <TexProp>_ST=sx,sy,ox,oy texture scale & offset shorthand.
                if (propName.EndsWith("_ST", StringComparison.Ordinal) && propName.Length > 3)
                {
                    var baseTex = propName.Substring(0, propName.Length - 3);
                    if (shader.FindPropertyIndex(baseTex) >= 0 && ValueParser.TryParseFloats(rawVal, 4, out var st))
                    {
                        mat.SetTextureScale(baseTex, new Vector2(st[0], st[1]));
                        mat.SetTextureOffset(baseTex, new Vector2(st[2], st[3]));
                        applied.Add($"{propName}={rawVal}");
                        continue;
                    }
                }

                int idx = shader.FindPropertyIndex(propName);
                if (idx < 0)
                {
                    var validNames = Enumerable.Range(0, shader.GetPropertyCount()).Select(shader.GetPropertyName);
                    throw new CliCommandException(
                        "invalid_arg",
                        $"Shader '{shader.name}' has no property '{propName}'. Valid properties: [{string.Join(", ", validNames)}]");
                }

                var pType = shader.GetPropertyType(idx);
                switch (pType)
                {
                    case ShaderPropertyType.Color:
                        if (!ValueParser.TryParseColor(rawVal, out var col))
                            throw new CliCommandException("invalid_arg", $"Invalid Color '{rawVal}' for '{propName}'.");
                        mat.SetColor(propName, col);
                        break;

                    case ShaderPropertyType.Vector:
                        if (ValueParser.TryParseFloats(rawVal, 4, out var v4))
                            mat.SetVector(propName, new Vector4(v4[0], v4[1], v4[2], v4[3]));
                        else if (ValueParser.TryParseFloats(rawVal, 3, out var v3))
                            mat.SetVector(propName, new Vector4(v3[0], v3[1], v3[2], 0f));
                        else if (ValueParser.TryParseFloats(rawVal, 2, out var v2))
                            mat.SetVector(propName, new Vector4(v2[0], v2[1], 0f, 0f));
                        else
                            throw new CliCommandException("invalid_arg", $"Invalid Vector '{rawVal}' for '{propName}'.");
                        break;

                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range:
                        if (!float.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var flt))
                            throw new CliCommandException("invalid_arg", $"Invalid Float '{rawVal}' for '{propName}'.");
                        mat.SetFloat(propName, flt);
                        break;

                    case ShaderPropertyType.Int:
                        if (!int.TryParse(rawVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
                            throw new CliCommandException("invalid_arg", $"Invalid Int '{rawVal}' for '{propName}'.");
                        mat.SetInt(propName, intVal);
                        break;

                    case ShaderPropertyType.Texture:
                        if (string.IsNullOrEmpty(rawVal) || string.Equals(rawVal, "null", StringComparison.OrdinalIgnoreCase))
                        {
                            mat.SetTexture(propName, null);
                        }
                        else
                        {
                            var resolvedTex = ObjectResolver.Resolve(rawVal).Target as Texture;
                            if (resolvedTex == null)
                                throw new CliCommandException("invalid_arg", $"Target '{rawVal}' did not resolve to a Texture for '{propName}'.");
                            mat.SetTexture(propName, resolvedTex);
                        }
                        break;
                }

                applied.Add($"{propName}={rawVal}");
            }

            return applied;
        }

        /// <summary>
        /// Reads the current typed value of a Material shader property for JSON inspection.
        /// </summary>
        private static object ReadMaterialPropertyValue(Material mat, string propName, ShaderPropertyType propType)
        {
            switch (propType)
            {
                case ShaderPropertyType.Color:
                    return "#" + ColorUtility.ToHtmlStringRGBA(mat.GetColor(propName));
                case ShaderPropertyType.Vector:
                    var v = mat.GetVector(propName);
                    return new[] { v.x, v.y, v.z, v.w };
                case ShaderPropertyType.Float:
                case ShaderPropertyType.Range:
                    return mat.GetFloat(propName);
                case ShaderPropertyType.Int:
                    return mat.GetInt(propName);
                case ShaderPropertyType.Texture:
                    var tex = mat.GetTexture(propName);
                    if (tex == null)
                        return null;
                    var path = AssetDatabase.GetAssetPath(tex);
                    return !string.IsNullOrEmpty(path) ? path : tex.name;
                default:
                    return null;
            }
        }

        /// <summary>
        /// Strips optional 'asset:' prefix and normalizes path separators.
        /// </summary>
        private static string NormalizeAssetPath(string raw)
        {
            var t = (raw ?? string.Empty).Trim();
            if (t.StartsWith("asset:", StringComparison.OrdinalIgnoreCase))
                t = t.Substring(6).Trim();
            return t.Replace('\\', '/');
        }

        /// <summary>
        /// Ensures the parent directory of an asset path exists on disk.
        /// </summary>
        private static void EnsureParentFolderExists(string assetPath)
        {
            var full = Path.Combine(EndpointFile.ProjectRoot, assetPath);
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
        }

        #endregion
    }
}
