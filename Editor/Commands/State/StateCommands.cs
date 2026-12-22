using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using GameObjectOps;
using UnityEditor;
using UnityEngine;

namespace EnOps.Commands
{
    /// <summary>
    /// Zero-compile reflection and serialized property access ('state get / set / call') across instances and static C# types.
    /// </summary>
    internal static class StateCommands
    {
        private const BindingFlags AllFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.IgnoreCase;

        [CliCommand("state get", Summary = "Read a serialized property or reflected field/property on an object or static type")]
        public static CliResult Get([Arg(Pos = 0)] string targetOrType, [Arg(Pos = 1)] string member)
        {
            if (TryResolveInstanceOrStatic(targetOrType, out var instance, out var staticType))
            {
                if (instance != null)
                {
                    var val = SerializedWriter.Get(instance, member);
                    return CliResult.Success($"{instance.name}.{member} = {val}", new { value = val });
                }

                var pi = staticType.GetProperty(member, AllFlags);
                if (pi != null)
                {
                    var val = pi.GetValue(null);
                    return CliResult.Success($"{staticType.Name}.{pi.Name} = {val}", new { value = val });
                }

                var fi = staticType.GetField(member, AllFlags);
                if (fi != null)
                {
                    var val = fi.GetValue(null);
                    return CliResult.Success($"{staticType.Name}.{fi.Name} = {val}", new { value = val });
                }

                return CliResult.Fail("not_found", $"Static member '{member}' not found on '{staticType.FullName}'.");
            }

            return CliResult.Fail("not_found", $"Could not resolve TargetUri or Type '{targetOrType}'.");
        }

        [CliCommand("state set", Mutates = true, Summary = "Write serialized properties or reflected members on an object or static type")]
        public static CliResult Set(
            [Arg(Pos = 0)] string targetOrType,
            [Arg(Pos = 1)] string member = null,
            [Arg(Pos = 2)] string value = null,
            Dictionary<string, string> kv = null)
        {
            if (!TryResolveInstanceOrStatic(targetOrType, out var instance, out var staticType))
                return CliResult.Fail("not_found", $"Could not resolve TargetUri or Type '{targetOrType}'.");

            var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(member) && value != null)
                pairs[member] = value;
            if (kv != null)
            {
                foreach (var p in kv)
                    pairs[p.Key] = p.Value;
            }

            if (pairs.Count == 0)
                return CliResult.Fail("invalid_arg", "Provide '<member> <value>' or 'key=value' pairs.");

            if (instance != null)
            {
                SerializedWriter.SetMany(instance, pairs);
                return CliResult.Success($"Updated {pairs.Count} member(s) on '{instance.name}'.");
            }

            foreach (var p in pairs)
            {
                var pi = staticType.GetProperty(p.Key, AllFlags);
                if (pi != null && pi.CanWrite)
                {
                    if (!ValueParser.TryParse(pi.PropertyType, p.Value, out var parsed, out var err))
                        return CliResult.Fail("invalid_arg", err);
                    pi.SetValue(null, parsed);
                    continue;
                }

                var fi = staticType.GetField(p.Key, AllFlags);
                if (fi != null)
                {
                    if (!ValueParser.TryParse(fi.FieldType, p.Value, out var parsed, out var err))
                        return CliResult.Fail("invalid_arg", err);
                    fi.SetValue(null, parsed);
                    continue;
                }

                return CliResult.Fail("not_found", $"Writable static member '{p.Key}' not found on '{staticType.FullName}'.");
            }

            return CliResult.Success($"Updated {pairs.Count} static member(s) on '{staticType.Name}'.");
        }

        [CliCommand("state call", Summary = "Invoke a static or instance method via zero-compile reflection")]
        public static CliResult Call(
            [Arg(Pos = 0)] string targetOrType,
            [Arg(Pos = 1)] string methodName,
            [Arg] string[] args = null)
        {
            if (!TryResolveInstanceOrStatic(targetOrType, out var instance, out var type))
                return CliResult.Fail("not_found", $"Could not resolve TargetUri or Type '{targetOrType}'.");

            var targetType = instance != null ? instance.GetType() : type;
            var rawArgs = args ?? Array.Empty<string>();

            var candidates = targetType.GetMethods(AllFlags)
                .Where(m => string.Equals(m.Name, methodName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (candidates.Count == 0)
                return CliResult.Fail("not_found", $"Method '{methodName}' not found on '{targetType.FullName}'.");

            foreach (var m in candidates)
            {
                var ps = m.GetParameters();
                if (rawArgs.Length > ps.Length)
                    continue;

                var invokeArgs = new object[ps.Length];
                bool matched = true;
                for (int i = 0; i < ps.Length; i++)
                {
                    if (i < rawArgs.Length)
                    {
                        if (!ValueParser.TryParse(ps[i].ParameterType, rawArgs[i], out invokeArgs[i], out _))
                        {
                            matched = false;
                            break;
                        }
                    }
                    else if (ps[i].HasDefaultValue)
                    {
                        invokeArgs[i] = ps[i].DefaultValue;
                    }
                    else
                    {
                        matched = false;
                        break;
                    }
                }

                if (matched)
                {
                    var ret = m.Invoke(m.IsStatic ? null : instance, invokeArgs);
                    return CliResult.Success($"Invoked {targetType.Name}.{m.Name} -> {ret ?? "void"}", new { result = ret });
                }
            }

            return CliResult.Fail("invalid_arg", $"No overload of '{targetType.Name}.{methodName}' matched {rawArgs.Length} argument(s).");
        }

        [CliCommand("state wait", Summary = "Wait server-side per frame until a static or instance member meets --op (changed|eq|ne|gt|lt|contains) without client polling")]
        public static Task<CliResult> WaitConditionAsync(
            CliContext ctx,
            [Arg(Pos = 0)] string targetOrType,
            [Arg(Pos = 1)] string member,
            [Arg] string op = "changed",
            [Arg] string val = null,
            [Arg] int waitMs = 10000)
        {
            if (!TryEvaluateMemberValue(targetOrType, member, out var initialObj, out var evalErr))
                return Task.FromResult(CliResult.Fail("not_found", evalErr));

            string initialStr = Convert.ToString(initialObj, CultureInfo.InvariantCulture) ?? string.Empty;
            if (!string.Equals(op, "changed", StringComparison.OrdinalIgnoreCase) && EvaluatePredicate(initialObj, initialStr, op, val))
            {
                return Task.FromResult(CliResult.Success(
                    $"Condition '{targetOrType}.{member} {op} {val}' already met (value='{initialStr}').",
                    new { met = true, value = initialObj, initialValue = initialObj, framesObserved = 0, elapsedMs = 0.0, frameCount = Time.frameCount }));
            }

            int startFrame = Time.frameCount;
            var sw = Stopwatch.StartNew();
            int budget = waitMs > 0 ? waitMs : Math.Max(1000, ctx.TimeoutMs - 1000);
            var tcs = new TaskCompletionSource<CliResult>(TaskCreationOptions.RunContinuationsAsynchronously);

            EditorApplication.CallbackFunction tick = null;
            tick = () =>
            {
                if (ctx.CancellationToken.IsCancellationRequested)
                {
                    EditorApplication.update -= tick;
                    tcs.TrySetCanceled(ctx.CancellationToken);
                    return;
                }

                if (EditorApplication.isPlaying && !EditorApplication.isPaused)
                    EditorApplication.QueuePlayerLoopUpdate();

                if (TryEvaluateMemberValue(targetOrType, member, out var curObj, out _))
                {
                    string curStr = Convert.ToString(curObj, CultureInfo.InvariantCulture) ?? string.Empty;
                    bool met = string.Equals(op, "changed", StringComparison.OrdinalIgnoreCase)
                        ? !string.Equals(curStr, initialStr, StringComparison.Ordinal)
                        : EvaluatePredicate(curObj, curStr, op, val);

                    if (met)
                    {
                        EditorApplication.update -= tick;
                        sw.Stop();
                        int frames = Math.Max(0, Time.frameCount - startFrame);
                        tcs.TrySetResult(CliResult.Success(
                            $"Condition '{targetOrType}.{member} {op}' met in {sw.Elapsed.TotalMilliseconds:F1}ms ({frames} frame(s), value='{curStr}').",
                            new { met = true, value = curObj, initialValue = initialObj, framesObserved = frames, elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2), frameCount = Time.frameCount }));
                        return;
                    }
                }

                if (sw.ElapsedMilliseconds >= budget)
                {
                    EditorApplication.update -= tick;
                    sw.Stop();
                    int frames = Math.Max(0, Time.frameCount - startFrame);
                    tcs.TrySetResult(CliResult.Fail(
                        "timeout",
                        $"Timed out after {sw.ElapsedMilliseconds}ms ({frames} frame(s)) waiting for '{targetOrType}.{member} {op} {val}' (last='{initialStr}').",
                        new { met = false, initialValue = initialObj, framesObserved = frames, elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2), frameCount = Time.frameCount }));
                    return;
                }

                Wake.Pulse();
            };

            EditorApplication.update += tick;
            Wake.Pulse();
            return tcs.Task;
        }

        private static bool TryEvaluateMemberValue(string targetOrType, string member, out object value, out string error)
        {
            value = null;
            error = null;

            if (!TryResolveInstanceOrStatic(targetOrType, out var instance, out var staticType))
            {
                error = $"Could not resolve TargetUri or Type '{targetOrType}'.";
                return false;
            }

            if (instance != null)
            {
                try
                {
                    value = SerializedWriter.Get(instance, member);
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }

            var pi = staticType.GetProperty(member, AllFlags);
            if (pi != null)
            {
                value = pi.GetValue(null);
                return true;
            }

            var fi = staticType.GetField(member, AllFlags);
            if (fi != null)
            {
                value = fi.GetValue(null);
                return true;
            }

            error = $"Static member '{member}' not found on '{staticType.FullName}'.";
            return false;
        }

        private static bool EvaluatePredicate(object curObj, string curStr, string op, string expectedRaw)
        {
            string exp = expectedRaw ?? string.Empty;
            double expNum = 0.0;
            bool bothNum = double.TryParse(curStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var curNum)
                           && double.TryParse(exp, NumberStyles.Float, CultureInfo.InvariantCulture, out expNum);

            switch ((op ?? "eq").ToLowerInvariant())
            {
                case "eq":
                case "equals":
                case "==":
                    return bothNum ? Math.Abs(curNum - expNum) < 1e-5 : string.Equals(curStr, exp, StringComparison.OrdinalIgnoreCase);
                case "ne":
                case "notequals":
                case "!=":
                    return bothNum ? Math.Abs(curNum - expNum) >= 1e-5 : !string.Equals(curStr, exp, StringComparison.OrdinalIgnoreCase);
                case "gt":
                case "greaterthan":
                case ">":
                    return bothNum && curNum > expNum;
                case "lt":
                case "lessthan":
                case "<":
                    return bothNum && curNum < expNum;
                case "contains":
                    return curStr.IndexOf(exp, StringComparison.OrdinalIgnoreCase) >= 0;
                default:
                    throw new CliCommandException("invalid_arg", $"Unsupported --op '{op}'. Expected changed, eq, ne, gt, lt, or contains.");
            }
        }

        private static bool TryResolveInstanceOrStatic(string spec, out UnityEngine.Object instance, out Type staticType)
        {
            instance = null;
            staticType = TypeCacheRegistry.ResolveType(spec);
            if (staticType != null && !spec.Contains("/") && !spec.Contains(":"))
                return true;

            try
            {
                var resolved = ObjectResolver.Resolve(spec);
                instance = resolved.Target;
                if (instance != null)
                {
                    staticType = instance.GetType();
                    return true;
                }
            }
            catch
            {
                // Fall back to type lookup.
            }

            staticType = TypeCacheRegistry.ResolveType(spec);
            return staticType != null;
        }
    }
}
