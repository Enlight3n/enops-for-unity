using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace EnOps
{
    /// <summary>
    /// Loads Roslyn-compiled PE bytes sent by enops and caches the entry delegate by SHA-256 hash.
    /// Assemblies unload naturally on the next Domain Reload.
    /// </summary>
    internal static class EvalExecutor
    {
        private static readonly Dictionary<string, Func<IDictionary<string, string>, Task<object>>> s_DelegateCache =
            new Dictionary<string, Func<IDictionary<string, string>, Task<object>>>(StringComparer.Ordinal);

        public static async Task<CliResult> ExecuteCompiledPeAsync(string hash, string peBase64, bool clientDiskCacheHit, string scriptArgsJson)
        {
            if (string.IsNullOrWhiteSpace(hash))
                return CliResult.Fail("invalid_arg", "Missing script hash.");

            bool domainCacheHit = s_DelegateCache.TryGetValue(hash, out var runner);
            if (!domainCacheHit)
            {
                if (string.IsNullOrWhiteSpace(peBase64))
                    return CliResult.Fail("invalid_arg", "Missing compiled PE payload.");

                var peBytes = Convert.FromBase64String(peBase64);
                var asm = Assembly.Load(peBytes);
                var evalType = asm.GetType("__Eval", throwOnError: false);
                if (evalType == null)
                    return CliResult.Fail("compile_error", "Compiled assembly does not define public static class '__Eval'.");

                var runMethod = evalType.GetMethod("Run", BindingFlags.Public | BindingFlags.Static);
                if (runMethod == null)
                    return CliResult.Fail("compile_error", "Class '__Eval' must define public static method 'Run'.");

                runner = BuildRunnerDelegate(runMethod);
                s_DelegateCache[hash] = runner;
            }

            Dictionary<string, string> argMap;
            try
            {
                argMap = string.IsNullOrWhiteSpace(scriptArgsJson)
                    ? new Dictionary<string, string>()
                    : (JsonConvert.DeserializeObject<Dictionary<string, string>>(scriptArgsJson) ?? new Dictionary<string, string>());
            }
            catch
            {
                argMap = new Dictionary<string, string>();
            }

            var returnValue = await runner(argMap);
            return CliResult.Success(
                $"Evaluated script (clientCache={clientDiskCacheHit}, domainCache={domainCacheHit}).",
                new
                {
                    result = returnValue,
                    hash,
                    clientCacheHit = clientDiskCacheHit,
                    domainCacheHit
                });
        }

        private static Func<IDictionary<string, string>, Task<object>> BuildRunnerDelegate(MethodInfo runMethod)
        {
            var ps = runMethod.GetParameters();
            if (ps.Length == 1 && typeof(IDictionary<string, string>).IsAssignableFrom(ps[0].ParameterType)
                && runMethod.ReturnType == typeof(Task<object>))
            {
                return (Func<IDictionary<string, string>, Task<object>>)Delegate.CreateDelegate(
                    typeof(Func<IDictionary<string, string>, Task<object>>), runMethod);
            }

            return async args =>
            {
                object[] invokeArgs = ps.Length == 0 ? Array.Empty<object>() : new object[] { args };
                var raw = runMethod.Invoke(null, invokeArgs);
                if (raw is Task<object> tObj)
                    return await tObj;
                if (raw is Task t)
                {
                    await t;
                    var resProp = t.GetType().GetProperty("Result");
                    return resProp != null ? resProp.GetValue(t) : null;
                }

                return raw;
            };
        }
    }
}
