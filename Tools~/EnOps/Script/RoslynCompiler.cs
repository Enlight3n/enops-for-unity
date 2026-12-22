using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;

namespace EnOps.Cli
{
    internal sealed class CompileOutcome
    {
        public bool Success { get; set; }
        public byte[]? PeBytes { get; set; }
        public List<string> Errors { get; } = new List<string>();
        public List<string> Warnings { get; } = new List<string>();
    }

    /// <summary>
    /// Dynamically loads Unity's bundled Roslyn 4.3 assemblies from endpoint.roslynDir only when an eval cache miss occurs.
    /// Keeps Microsoft.CodeAnalysis warmed across requests when running in resident 'enops mcp' mode.
    /// </summary>
    internal static class RoslynCompiler
    {
        private static readonly object s_Lock = new object();
        private static bool s_Loaded;
        private static Assembly? s_CodeAnalysis;
        private static Assembly? s_CodeAnalysisCSharp;
        private static string s_CachedRefsFile = string.Empty;
        private static string s_CachedRefsContent = string.Empty;
        private static Array? s_CachedMetadataRefs;
        private static List<string> s_CachedAssemblyNames = new List<string>();

        public static CompileOutcome Compile(
            string projectRoot,
            EndpointInfo endpoint,
            string userCode,
            string hash,
            bool allowInternals)
        {
            var outcome = new CompileOutcome();
            var roslynDir = endpoint.RoslynDir;
            if (string.IsNullOrWhiteSpace(roslynDir) || !Directory.Exists(roslynDir))
            {
                outcome.Errors.Add($"Roslyn directory not found: '{roslynDir}'.");
                return outcome;
            }

            EnsureRoslynLoaded(roslynDir);

            var refsPath = Path.Combine(projectRoot, "Library", "EnOps", "refs.txt");
            if (!File.Exists(refsPath))
            {
                outcome.Errors.Add($"Reference list '{refsPath}' not found. Ensure Unity Editor finished startup.");
                return outcome;
            }

            var (metadataRefs, asmNames) = GetOrLoadMetadataReferences(refsPath);
            var wrappedSource = WrapSnippet(userCode, hash, allowInternals ? asmNames : null);

            var syntaxTreeType = s_CodeAnalysisCSharp!.GetType("Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree", throwOnError: true)!;
            var parseMethod = syntaxTreeType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == "ParseText" && m.GetParameters()[0].ParameterType == typeof(string) && m.GetParameters().Length >= 4);

            var parseArgs = new object?[parseMethod.GetParameters().Length];
            parseArgs[0] = wrappedSource;
            for (int i = 1; i < parseArgs.Length; i++)
                parseArgs[i] = parseMethod.GetParameters()[i].HasDefaultValue ? parseMethod.GetParameters()[i].DefaultValue : null;

            var syntaxTree = parseMethod.Invoke(null, parseArgs)!;
            var syntaxTreeBaseType = s_CodeAnalysis!.GetType("Microsoft.CodeAnalysis.SyntaxTree", throwOnError: true)!;
            var treesArray = Array.CreateInstance(syntaxTreeBaseType, 1);
            treesArray.SetValue(syntaxTree, 0);

            var outputKindType = s_CodeAnalysis.GetType("Microsoft.CodeAnalysis.OutputKind", throwOnError: true)!;
            var dllKind = Enum.Parse(outputKindType, "DynamicallyLinkedLibrary");

            var optionsType = s_CodeAnalysisCSharp.GetType("Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions", throwOnError: true)!;
            var optionsCtor = optionsType.GetConstructors()
                .OrderByDescending(c => c.GetParameters().Length)
                .First();
            var ctorParams = optionsCtor.GetParameters();
            var ctorArgs = new object?[ctorParams.Length];
            ctorArgs[0] = dllKind;
            for (int i = 1; i < ctorParams.Length; i++)
            {
                if (ctorParams[i].Name == "allowUnsafe")
                    ctorArgs[i] = true;
                else if (ctorParams[i].Name == "optimizationLevel")
                    ctorArgs[i] = Enum.Parse(ctorParams[i].ParameterType, "Release");
                else
                    ctorArgs[i] = ctorParams[i].HasDefaultValue ? ctorParams[i].DefaultValue : null;
            }

            object options = optionsCtor.Invoke(ctorArgs);

            if (allowInternals)
                options = EnableIgnoreAccessibilityOrThrow(optionsType, options);

            var compilationType = s_CodeAnalysisCSharp.GetType("Microsoft.CodeAnalysis.CSharp.CSharpCompilation", throwOnError: true)!;
            var metaRefBaseType = s_CodeAnalysis.GetType("Microsoft.CodeAnalysis.MetadataReference", throwOnError: true)!;
            var enumerableSyntax = typeof(IEnumerable<>).MakeGenericType(syntaxTreeBaseType);
            var enumerableRefs = typeof(IEnumerable<>).MakeGenericType(metaRefBaseType);

            var createMethod = compilationType.GetMethod(
                "Create",
                new[] { typeof(string), enumerableSyntax, enumerableRefs, optionsType })!;

            var compilation = createMethod.Invoke(null, new object?[]
            {
                $"__EnOpsEval_{hash[..12]}",
                treesArray,
                metadataRefs,
                options
            })!;

            using var peStream = new MemoryStream();
            var emitMethod = compilationType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .First(m => m.Name == "Emit" && m.GetParameters().Length >= 1 && m.GetParameters()[0].ParameterType == typeof(Stream));
            var emitParams = emitMethod.GetParameters();
            var emitArgs = new object?[emitParams.Length];
            emitArgs[0] = peStream;
            for (int i = 1; i < emitParams.Length; i++)
                emitArgs[i] = emitParams[i].HasDefaultValue ? emitParams[i].DefaultValue : null;

            var emitResult = emitMethod.Invoke(compilation, emitArgs)!;
            var emitSuccess = (bool)emitResult.GetType().GetProperty("Success")!.GetValue(emitResult)!;
            var diagnostics = (System.Collections.IEnumerable)emitResult.GetType().GetProperty("Diagnostics")!.GetValue(emitResult)!;

            foreach (var diag in diagnostics)
            {
                var sev = diag.GetType().GetProperty("Severity")!.GetValue(diag)!.ToString();
                if (sev == "Error")
                    outcome.Errors.Add(diag.ToString() ?? "Compilation error");
                else if (sev == "Warning")
                    outcome.Warnings.Add(diag.ToString() ?? "Warning");
            }

            if (emitSuccess)
            {
                outcome.Success = true;
                outcome.PeBytes = peStream.ToArray();
            }

            return outcome;
        }

        private static object EnableIgnoreAccessibilityOrThrow(Type optionsType, object options)
        {
            // 1. Import all internal/private metadata symbols from referenced assemblies.
            var importEnum = s_CodeAnalysis!.GetType("Microsoft.CodeAnalysis.MetadataImportOptions", throwOnError: false);
            var withImport = importEnum != null ? optionsType.GetMethod("WithMetadataImportOptions", new[] { importEnum }) : null;
            if (importEnum == null || withImport == null)
                throw new NotSupportedException("--internals failed: Roslyn MetadataImportOptions API is unavailable on this compiler build.");

            options = withImport.Invoke(options, new[] { Enum.Parse(importEnum, "All") })!;

            // 2. Set internal BinderFlags.IgnoreAccessibility on CSharpCompilationOptions (no silent fallback).
            var binderFlagsType = s_CodeAnalysisCSharp!.GetType("Microsoft.CodeAnalysis.CSharp.BinderFlags", throwOnError: false);
            var withBinderFlags = binderFlagsType != null
                ? optionsType.GetMethod("WithTopLevelBinderFlags", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { binderFlagsType }, null)
                : null;

            if (binderFlagsType == null || withBinderFlags == null)
                throw new NotSupportedException("--internals failed: Roslyn internal WithTopLevelBinderFlags(BinderFlags.IgnoreAccessibility) is unavailable on this Unity Roslyn version.");

            object ignoreFlag;
            try
            {
                ignoreFlag = Enum.Parse(binderFlagsType, "IgnoreAccessibility");
            }
            catch (Exception ex)
            {
                throw new NotSupportedException($"--internals failed: BinderFlags.IgnoreAccessibility enum value missing ({ex.Message}).");
            }

            return withBinderFlags.Invoke(options, new[] { ignoreFlag })!;
        }

        private static string WrapSnippet(string code, string hash, List<string>? ignoreAccessAssemblies)
        {
            var trimmed = code.Trim();
            var sb = new StringBuilder(trimmed.Length + 1024);

            if (trimmed.Contains("class __Eval", StringComparison.Ordinal))
            {
                // Place leading using directives BEFORE [assembly: IgnoresAccessChecksTo] to satisfy CS1529.
                var lines = trimmed.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                int idx = 0;
                while (idx < lines.Length)
                {
                    var t = lines[idx].Trim();
                    if (t.Length == 0 || t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith("using ", StringComparison.Ordinal))
                    {
                        sb.AppendLine(lines[idx]);
                        idx++;
                    }
                    else
                    {
                        break;
                    }
                }

                AppendIgnoresAccessAttributes(sb, ignoreAccessAssemblies);

                for (; idx < lines.Length; idx++)
                    sb.AppendLine(lines[idx]);
            }
            else
            {
                sb.AppendLine("using System;");
                sb.AppendLine("using System.Collections.Generic;");
                if (ignoreAccessAssemblies == null || ignoreAccessAssemblies.Count == 0)
                    sb.AppendLine("using System.IO;");
                sb.AppendLine("using System.Linq;");
                sb.AppendLine("using System.Threading.Tasks;");
                sb.AppendLine("using UnityEngine;");
                sb.AppendLine("using UnityEditor;");
                sb.AppendLine("using UnityEngine.SceneManagement;");
                sb.AppendLine("using Object = UnityEngine.Object;");

                AppendIgnoresAccessAttributes(sb, ignoreAccessAssemblies);

                sb.AppendLine("#pragma warning disable CS1998");
                sb.AppendLine("public static class __Eval");
                sb.AppendLine("{");
                sb.AppendLine("    public static async Task<object> Run(IDictionary<string, string> args)");
                sb.AppendLine("    {");
                sb.AppendLine("#line 1 \"eval.cs\"");
                if (!trimmed.Contains("return ", StringComparison.Ordinal) && !trimmed.EndsWith(";", StringComparison.Ordinal))
                {
                    sb.Append("        return ");
                    sb.Append(trimmed);
                    sb.AppendLine(";");
                }
                else
                {
                    sb.AppendLine(trimmed);
                    if (!trimmed.Contains("return ", StringComparison.Ordinal))
                        sb.AppendLine("        return null;");
                }
                sb.AppendLine("    }");
                sb.AppendLine("}");
            }

            if (ignoreAccessAssemblies != null && ignoreAccessAssemblies.Count > 0)
            {
                sb.AppendLine("namespace System.Runtime.CompilerServices {");
                sb.AppendLine("    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]");
                sb.AppendLine("    internal sealed class IgnoresAccessChecksToAttribute : Attribute {");
                sb.AppendLine("        public IgnoresAccessChecksToAttribute(string assemblyName) { }");
                sb.AppendLine("    }");
                sb.AppendLine("}");
            }

            return sb.ToString();
        }

        private static void AppendIgnoresAccessAttributes(StringBuilder sb, List<string>? ignoreAccessAssemblies)
        {
            if (ignoreAccessAssemblies == null || ignoreAccessAssemblies.Count == 0)
                return;

            foreach (var asmName in ignoreAccessAssemblies)
            {
                if (!string.IsNullOrWhiteSpace(asmName))
                    sb.AppendLine($"[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo(\"{asmName.Replace("\"", "")}\")]");
            }
        }

        private static (Array MetadataRefs, List<string> AssemblyNames) GetOrLoadMetadataReferences(string refsPath)
        {
            lock (s_Lock)
            {
                var content = File.ReadAllText(refsPath);
                if (s_CachedMetadataRefs != null && s_CachedRefsFile == refsPath && s_CachedRefsContent == content)
                    return (s_CachedMetadataRefs, s_CachedAssemblyNames);

                var metaRefType = s_CodeAnalysis!.GetType("Microsoft.CodeAnalysis.MetadataReference", throwOnError: true)!;
                var createFromFile = metaRefType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .First(m => m.Name == "CreateFromFile" && m.GetParameters().Length >= 1 && m.GetParameters()[0].ParameterType == typeof(string));
                var pLen = createFromFile.GetParameters().Length;

                var lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                var refsList = new List<object>();
                var namesList = new List<string>();

                foreach (var line in lines)
                {
                    var dllPath = line.Trim();
                    if (!File.Exists(dllPath))
                        continue;

                    try
                    {
                        var callArgs = new object?[pLen];
                        callArgs[0] = dllPath;
                        for (int i = 1; i < pLen; i++)
                            callArgs[i] = createFromFile.GetParameters()[i].DefaultValue;
                        var mr = createFromFile.Invoke(null, callArgs);
                        if (mr != null)
                        {
                            refsList.Add(mr);
                            namesList.Add(Path.GetFileNameWithoutExtension(dllPath));
                        }
                    }
                    catch
                    {
                        // Skip unreadable native/mixed modules.
                    }
                }

                var arr = Array.CreateInstance(metaRefType, refsList.Count);
                for (int i = 0; i < refsList.Count; i++)
                    arr.SetValue(refsList[i], i);

                s_CachedRefsFile = refsPath;
                s_CachedRefsContent = content;
                s_CachedMetadataRefs = arr;
                s_CachedAssemblyNames = namesList;
                return (arr, namesList);
            }
        }

        private static void EnsureRoslynLoaded(string roslynDir)
        {
            if (s_Loaded)
                return;

            lock (s_Lock)
            {
                if (s_Loaded)
                    return;

                AssemblyLoadContext.Default.Resolving += (ctx, name) =>
                {
                    var candidate = Path.Combine(roslynDir, name.Name + ".dll");
                    return File.Exists(candidate) ? ctx.LoadFromAssemblyPath(candidate) : null;
                };

                s_CodeAnalysis = AssemblyLoadContext.Default.LoadFromAssemblyPath(
                    Path.Combine(roslynDir, "Microsoft.CodeAnalysis.dll"));
                s_CodeAnalysisCSharp = AssemblyLoadContext.Default.LoadFromAssemblyPath(
                    Path.Combine(roslynDir, "Microsoft.CodeAnalysis.CSharp.dll"));
                s_Loaded = true;
            }
        }
    }
}
