using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using GameObjectOps;
using Newtonsoft.Json.Linq;

namespace EnOps
{
    /// <summary>
    /// Pre-computed parameter metadata cached once per command during Registry initialization to eliminate per-call reflection.
    /// </summary>
    internal readonly struct ParamSpec
    {
        public readonly bool IsContext;
        public readonly bool IsKeyValueMap;
        public readonly string RawName;
        public readonly string KebabName;
        public readonly int PosIndex;
        public readonly bool HasDefault;
        public readonly object DefaultValue;
        public readonly Type ParameterType;

        public ParamSpec(
            bool isContext,
            bool isKeyValueMap,
            string rawName,
            string kebabName,
            int posIndex,
            bool hasDefault,
            object defaultValue,
            Type parameterType)
        {
            IsContext = isContext;
            IsKeyValueMap = isKeyValueMap;
            RawName = rawName;
            KebabName = kebabName;
            PosIndex = posIndex;
            HasDefault = hasDefault;
            DefaultValue = defaultValue;
            ParameterType = parameterType;
        }
    }

    internal static class Binder
    {
        #region Metadata Pre-Compilation

        /// <summary>
        /// Pre-builds parameter binding descriptors once per command method.
        /// </summary>
        public static ParamSpec[] BuildParamSpecs(MethodInfo method, out bool acceptsContext)
        {
            var parameters = method.GetParameters();
            var specs = new ParamSpec[parameters.Length];
            acceptsContext = false;
            int autoPosCounter = 0;

            for (int i = 0; i < parameters.Length; i++)
            {
                var p = parameters[i];
                if (p.ParameterType == typeof(CliContext))
                {
                    acceptsContext = true;
                    specs[i] = new ParamSpec(true, false, p.Name, string.Empty, -1, false, null, p.ParameterType);
                    continue;
                }

                if (p.ParameterType == typeof(Dictionary<string, string>))
                {
                    specs[i] = new ParamSpec(false, true, p.Name, string.Empty, -1, false, null, p.ParameterType);
                    continue;
                }

                var argAttr = p.GetCustomAttribute<ArgAttribute>();
                string kebabName = !string.IsNullOrWhiteSpace(argAttr?.Name)
                    ? argAttr.Name
                    : ToKebabCase(p.Name);

                int posIndex = argAttr != null ? argAttr.Pos : -1;
                if (argAttr == null && !p.HasDefaultValue)
                    posIndex = autoPosCounter++;
                else if (posIndex >= 0 && posIndex >= autoPosCounter)
                    autoPosCounter = posIndex + 1;

                object defaultVal = p.HasDefaultValue
                    ? ((p.DefaultValue == null || p.DefaultValue == DBNull.Value) ? GetDefault(p.ParameterType) : p.DefaultValue)
                    : null;

                specs[i] = new ParamSpec(false, false, p.Name, kebabName, posIndex, p.HasDefaultValue, defaultVal, p.ParameterType);
            }

            return specs;
        }

        /// <summary>
        /// Compiles a zero-reflection static method invoker delegate '(object[] args) => (object)Method(args...)'.
        /// </summary>
        public static Func<object[], object> CompileStaticInvoker(MethodInfo method)
        {
            var argsParam = Expression.Parameter(typeof(object[]), "args");
            var parameters = method.GetParameters();
            var callArgs = new Expression[parameters.Length];

            for (int i = 0; i < parameters.Length; i++)
            {
                var indexExpr = Expression.ArrayIndex(argsParam, Expression.Constant(i));
                callArgs[i] = Expression.Convert(indexExpr, parameters[i].ParameterType);
            }

            var callExpr = Expression.Call(null, method, callArgs);
            Expression body = method.ReturnType == typeof(void)
                ? Expression.Block(callExpr, Expression.Constant(null, typeof(object)))
                : Expression.Convert(callExpr, typeof(object));

            return Expression.Lambda<Func<object[], object>>(body, argsParam).Compile();
        }

        #endregion

        #region Hot-Path Argument Binding

        /// <summary>
        /// Binds a WireRequest's arguments against pre-cached ParamSpec descriptors with zero attribute reflection.
        /// </summary>
        public static object[] BindParameters(ParamSpec[] specs, WireRequest req, CliContext ctx)
        {
            if (specs.Length == 0)
                return Array.Empty<object>();

            var values = new object[specs.Length];
            var posArr = req.Args?["_"] as JArray;
            int posCount = posArr?.Count ?? 0;

            for (int i = 0; i < specs.Length; i++)
            {
                ref readonly var s = ref specs[i];
                if (s.IsContext)
                {
                    values[i] = ctx;
                    continue;
                }

                if (s.IsKeyValueMap)
                {
                    values[i] = ctx.KeyValues;
                    continue;
                }

                string rawStr = null;
                bool found = false;

                if (TryLookupNamedArg(req.Args, s.KebabName, s.RawName, out rawStr))
                {
                    found = true;
                }
                else if (s.PosIndex >= 0 && s.PosIndex < posCount)
                {
                    rawStr = posArr[s.PosIndex]?.ToString();
                    found = true;
                }

                if (!found)
                {
                    if (s.HasDefault)
                    {
                        values[i] = s.DefaultValue;
                        continue;
                    }

                    throw new CliCommandException("invalid_arg", $"Missing required argument '{s.KebabName}' for '{req.Cmd}'.");
                }

                if (!ValueParser.TryParse(s.ParameterType, rawStr, out var converted, out var parseError))
                    throw new CliCommandException("invalid_arg", $"Invalid argument '{s.KebabName}': {parseError}");

                values[i] = converted;
            }

            return values;
        }

        public static Dictionary<string, string> ExtractKeyValues(JObject args)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (args != null && args["__kv"] is JObject kvObj)
            {
                foreach (var prop in kvObj.Properties())
                    dict[prop.Name] = prop.Value?.ToString() ?? string.Empty;
            }

            return dict;
        }

        public static string ToKebabCase(string camel)
        {
            if (string.IsNullOrEmpty(camel))
                return string.Empty;

            var sb = new StringBuilder(camel.Length + 4);
            for (int i = 0; i < camel.Length; i++)
            {
                char c = camel[i];
                if (char.IsUpper(c) && i > 0)
                    sb.Append('-');
                sb.Append(char.ToLowerInvariant(c));
            }

            return sb.ToString();
        }

        private static bool TryLookupNamedArg(JObject args, string kebabName, string rawParamName, out string value)
        {
            value = null;
            if (args == null)
                return false;

            if (args.TryGetValue(kebabName, StringComparison.OrdinalIgnoreCase, out var directTok)
                || args.TryGetValue(rawParamName, StringComparison.OrdinalIgnoreCase, out directTok))
            {
                value = directTok.Type == JTokenType.Null ? null : directTok.ToString();
                return true;
            }

            foreach (var prop in args.Properties())
            {
                if (prop.Name == "_" || prop.Name == "__kv")
                    continue;
                if (string.Equals(prop.Name.Replace("_", "-"), kebabName, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value?.Type == JTokenType.Null ? null : prop.Value?.ToString();
                    return true;
                }
            }

            return false;
        }

        private static object GetDefault(Type t) => t.IsValueType ? Activator.CreateInstance(t) : null;

        #endregion
    }
}
