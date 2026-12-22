using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace EnOps
{
    internal sealed class CommandEntry
    {
        public string Name;
        public string Group;
        public string Verb;
        public CliCommandAttribute Attribute;
        public MethodInfo Method;
        public ParamSpec[] ParamSpecs;
        public bool AcceptsContext;
        public Func<object[], object> Invoker;
        public string Signature;
    }

    internal static class Registry
    {
        #region Fields

        private static readonly object _lock = new object();
        private static volatile Dictionary<string, CommandEntry> _commands;
        private static ICliMiddleware[] _middlewares;

        #endregion

        #region Public API

        public static bool IsInitialized => _commands != null;

        public static void InitializeOnMainThread()
        {
            EnsureBuilt();
        }

        public static IReadOnlyCollection<CommandEntry> GetAll()
        {
            EnsureBuilt();
            return _commands.Values;
        }

        public static bool TryGet(string commandName, out CommandEntry entry)
        {
            EnsureBuilt();
            return _commands.TryGetValue(NormalizeCommandName(commandName), out entry);
        }

        /// <summary>
        /// Executes a command entry through the 3-layer middleware onion, optionally reusing pre-bound arguments from BatchExecutor Phase 1.
        /// </summary>
        public static async Task<(CliResult Result, DiagnosticsSnapshot Diag)> InvokeThroughPipelineAsync(
            CommandEntry entry,
            WireRequest req,
            CancellationToken ct,
            object[] preBoundArgs = null,
            CliContext preBuiltContext = null)
        {
            EnsureBuilt();
            if (entry.Attribute.Gate && !req.Yes && !req.DryRun)
                return (CliResult.Fail("gated", $"Command '{entry.Name}' has high side-effects and requires '--yes'."), null);

            var ctx = preBuiltContext ?? new CliContext(
                req.Id,
                entry.Name,
                Binder.ExtractKeyValues(req.Args),
                req.DryRun,
                req.Yes,
                req.TimeoutMs,
                ct);
            DiagnosticsSnapshot capturedDiag = null;

            Func<Task<CliResult>> terminal = async () =>
            {
                var boundArgs = preBoundArgs ?? Binder.BindParameters(entry.ParamSpecs, req, ctx);
                if (req.DryRun && entry.Attribute.Mutates && !entry.AcceptsContext)
                    return CliResult.Success($"[dry-run] Validated '{entry.Name}' arguments.");

                var rawReturn = entry.Invoker(boundArgs);
                if (rawReturn is CliResult direct)
                    return direct;
                if (rawReturn is Task<CliResult> taskRes)
                    return await taskRes;
                if (rawReturn is Task plainTask)
                {
                    await plainTask;
                    return CliResult.Success("OK");
                }

                return CliResult.Success("OK", rawReturn);
            };

            Func<Task<CliResult>> pipeline = terminal;
            for (int i = _middlewares.Length - 1; i >= 0; i--)
            {
                var mw = _middlewares[i];
                var next = pipeline;
                if (mw is DiagnosticsMiddleware diagMw)
                {
                    pipeline = async () =>
                    {
                        var (r, d) = await diagMw.ExecuteWithSnapshotAsync(entry, ctx, next);
                        capturedDiag = d;
                        return r;
                    };
                }
                else
                {
                    pipeline = () => mw.InvokeAsync(entry, ctx, next);
                }
            }

            var finalResult = await pipeline();
            return (finalResult, capturedDiag);
        }

        #endregion

        #region Command Table Construction

        private static void EnsureBuilt()
        {
            if (_commands != null)
                return;

            lock (_lock)
            {
                if (_commands != null)
                    return;

                var map = new Dictionary<string, CommandEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var method in TypeCache.GetMethodsWithAttribute<CliCommandAttribute>())
                {
                    if (!method.IsStatic)
                        continue;

                    var attr = method.GetCustomAttribute<CliCommandAttribute>();
                    if (attr == null || string.IsNullOrWhiteSpace(attr.Name))
                        continue;

                    var norm = NormalizeCommandName(attr.Name);
                    var parts = norm.Split(new[] { ' ' }, 2);
                    var specs = Binder.BuildParamSpecs(method, out bool acceptsContext);

                    map[norm] = new CommandEntry
                    {
                        Name = norm,
                        Group = parts[0],
                        Verb = parts.Length > 1 ? parts[1] : string.Empty,
                        Attribute = attr,
                        Method = method,
                        ParamSpecs = specs,
                        AcceptsContext = acceptsContext,
                        Invoker = Binder.CompileStaticInvoker(method),
                        Signature = BuildSignature(norm, specs)
                    };
                }

                _middlewares = new ICliMiddleware[]
                {
                    new PerfMiddleware(),
                    new DiagnosticsMiddleware(),
                    new UndoMiddleware()
                };

                _commands = map;
            }
        }

        private static string BuildSignature(string cmdName, ParamSpec[] specs)
        {
            var tokens = new List<string>(specs.Length + 1) { cmdName };

            for (int i = 0; i < specs.Length; i++)
            {
                ref readonly var p = ref specs[i];
                if (p.IsContext)
                    continue;
                if (p.IsKeyValueMap)
                {
                    tokens.Add("[key=val...]");
                    continue;
                }

                if (p.PosIndex >= 0)
                    tokens.Add(p.HasDefault ? $"[{p.KebabName}]" : $"<{p.KebabName}>");
                else if (p.ParameterType == typeof(bool))
                    tokens.Add($"[--{p.KebabName}]");
                else
                    tokens.Add(p.HasDefault ? $"[--{p.KebabName} <{ShortType(p.ParameterType)}>]" : $"--{p.KebabName} <{ShortType(p.ParameterType)}>");
            }

            return string.Join(" ", tokens);
        }

        private static string ShortType(Type t)
        {
            var u = Nullable.GetUnderlyingType(t) ?? t;
            if (u == typeof(string)) return "str";
            if (u == typeof(int) || u == typeof(long)) return "int";
            if (u == typeof(float) || u == typeof(double)) return "num";
            if (u.IsArray) return ShortType(u.GetElementType()) + ",";
            return u.Name;
        }

        private static string NormalizeCommandName(string raw) =>
            string.Join(" ", (raw ?? string.Empty).Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

        #endregion
    }
}
