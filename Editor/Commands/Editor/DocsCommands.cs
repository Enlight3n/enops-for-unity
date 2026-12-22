using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using GameObjectOps;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace EnOps.Commands
{
    /// <summary>
    /// Version-matched offline C# API reflection lookup ('docs api') and Unity Scripting/Manual/Package documentation resolver ('docs url').
    /// </summary>
    internal static class DocsCommands
    {
        #region Documentation Commands

        /// <summary>
        /// Inspects exact public properties, methods, fields, and enum values of any loaded Unity or project C# type (100% version-matched, zero network).
        /// </summary>
        [CliCommand("docs api", Summary = "Inspect exact version-matched C# API signatures of any loaded Unity/project type (--member <filter>)")]
        public static CliResult InspectApi(
            [Arg(Pos = 0)] string typeOrQuery,
            [Arg] string member = null,
            [Arg] int limit = 60)
        {
            if (string.IsNullOrWhiteSpace(typeOrQuery))
                return CliResult.Fail("invalid_arg", "Provide a type name or search keyword (e.g. 'Rigidbody', 'Lightmapping', 'AssetDatabase').");

            // Support 'TypeName.MemberName' shorthand in positional arg 0.
            string queryType = typeOrQuery.Trim();
            string memberFilter = member;
            var exactType = TypeCacheRegistry.ResolveType(queryType);

            if (exactType == null && queryType.IndexOf('.') > 0)
            {
                int lastDot = queryType.LastIndexOf('.');
                var prefixType = TypeCacheRegistry.ResolveType(queryType.Substring(0, lastDot));
                if (prefixType != null)
                {
                    exactType = prefixType;
                    if (string.IsNullOrWhiteSpace(memberFilter))
                        memberFilter = queryType.Substring(lastDot + 1);
                }
            }

            if (exactType == null)
            {
                var candidates = SearchMatchingTypeNames(queryType, 25);
                return candidates.Count > 0
                    ? CliResult.Success($"No exact type '{queryType}'; matched {candidates.Count} candidate type(s).", new { matchedExact = false, candidates })
                    : CliResult.Fail("not_found", $"No loaded type matched '{queryType}'.");
            }

            if (exactType.IsEnum)
            {
                var enumValues = Enum.GetNames(exactType)
                    .Select(n => new { name = n, value = Convert.ToInt64(Enum.Parse(exactType, n)) })
                    .ToArray();
                return CliResult.Success(
                    $"Enum '{exactType.FullName}' ({enumValues.Length} values).",
                    new { fullName = exactType.FullName, assembly = exactType.Assembly.GetName().Name, kind = "Enum", values = enumValues });
            }

            const BindingFlags PublicAll = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            bool MatchesFilter(string name) => string.IsNullOrWhiteSpace(memberFilter)
                                               || name.IndexOf(memberFilter, StringComparison.OrdinalIgnoreCase) >= 0;

            var props = exactType.GetProperties(PublicAll)
                .Where(p => MatchesFilter(p.Name) && p.GetCustomAttribute<ObsoleteAttribute>() == null)
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .Take(limit)
                .Select(p => new
                {
                    name = p.Name,
                    type = FriendlyTypeName(p.PropertyType),
                    isStatic = (p.GetMethod ?? p.SetMethod)?.IsStatic ?? false,
                    access = p.CanRead && p.CanWrite ? "get;set;" : (p.CanRead ? "get;" : "set;")
                })
                .ToArray();

            var methods = exactType.GetMethods(PublicAll)
                .Where(m => !m.IsSpecialName && MatchesFilter(m.Name) && m.GetCustomAttribute<ObsoleteAttribute>() == null)
                .OrderBy(m => m.Name, StringComparer.Ordinal)
                .Take(limit)
                .Select(FormatMethodSignature)
                .ToArray();

            var fields = exactType.GetFields(PublicAll)
                .Where(f => MatchesFilter(f.Name) && f.GetCustomAttribute<ObsoleteAttribute>() == null)
                .OrderBy(f => f.Name, StringComparer.Ordinal)
                .Take(limit)
                .Select(f => new
                {
                    name = f.Name,
                    type = FriendlyTypeName(f.FieldType),
                    isStatic = f.IsStatic,
                    isConst = f.IsLiteral
                })
                .ToArray();

            var data = new
            {
                fullName = exactType.FullName,
                assembly = exactType.Assembly.GetName().Name,
                unityVersion = Application.unityVersion,
                baseType = exactType.BaseType?.FullName,
                memberFilter,
                properties = props,
                methods,
                fields
            };

            return CliResult.Success(
                $"API '{exactType.FullName}' (Unity {Application.unityVersion}): props={props.Length}, methods={methods.Length}, fields={fields.Length}.",
                data);
        }

        /// <summary>
        /// Resolves local offline UPM package Documentation~ markdown files and version-matched docs.unity3d.com URLs.
        /// </summary>
        [CliCommand("docs url", Summary = "Resolve version-matched Unity Scripting/Manual URL or local UPM package Documentation~ markdown paths")]
        public static CliResult ResolveDocsUrl(
            [Arg(Pos = 0)] string topic = null,
            [Arg] string pkg = null,
            [Arg] bool manual = false)
        {
            string rawVer = Application.unityVersion;
            var verParts = rawVer.Split('.');
            string majorMinor = verParts.Length >= 2 ? $"{verParts[0]}.{verParts[1]}" : rawVer;

            if (!string.IsNullOrWhiteSpace(pkg))
            {
                var foundPkg = PackageInfo.GetAllRegisteredPackages()
                    .FirstOrDefault(p => string.Equals(p.name, pkg.Trim(), StringComparison.OrdinalIgnoreCase));
                if (foundPkg == null)
                    return CliResult.Fail("not_found", $"Package '{pkg}' is not installed in this project.");

                var docDir = Path.Combine(foundPkg.resolvedPath, "Documentation~");
                string[] localDocs = Directory.Exists(docDir)
                    ? Directory.GetFiles(docDir, "*.md", SearchOption.AllDirectories)
                    : Array.Empty<string>();

                var pv = foundPkg.version.Split('.');
                string pkgMajorMinor = pv.Length >= 2 ? $"{pv[0]}.{pv[1]}" : foundPkg.version;
                string onlineUrl = $"https://docs.unity3d.com/Packages/{foundPkg.name}@{pkgMajorMinor}/manual/index.html";

                return CliResult.Success(
                    $"Docs for '{foundPkg.name}@{foundPkg.version}' (localFiles={localDocs.Length}, url='{onlineUrl}').",
                    new
                    {
                        package = foundPkg.name,
                        version = foundPkg.version,
                        localDocumentationDir = Directory.Exists(docDir) ? docDir : null,
                        localMarkdownFiles = localDocs,
                        onlineUrl
                    });
            }

            if (string.IsNullOrWhiteSpace(topic))
                return CliResult.Fail("invalid_arg", "Provide an API topic (e.g. 'Rigidbody.AddForce') or '--pkg <packageName>'.");

            string clean = topic.Trim();
            if (manual)
            {
                string manualUrl = $"https://docs.unity3d.com/{majorMinor}/Documentation/Manual/{clean}.html";
                return CliResult.Success(manualUrl, new { unityMajorMinor = majorMinor, kind = "Manual", url = manualUrl });
            }

            // Unity ScriptReference convention: 'Rigidbody.AddForce' stays 'Rigidbody.AddForce.html', lowercase property 'Rigidbody.velocity' uses 'Rigidbody-velocity.html'.
            string apiSlug = clean;
            int dot = clean.LastIndexOf('.');
            if (dot > 0 && dot + 1 < clean.Length && char.IsLower(clean[dot + 1]))
                apiSlug = clean.Substring(0, dot) + "-" + clean.Substring(dot + 1);

            string apiUrl = $"https://docs.unity3d.com/{majorMinor}/Documentation/ScriptReference/{apiSlug}.html";
            string searchUrl = $"https://docs.unity3d.com/{majorMinor}/Documentation/ScriptReference/30_search.html?q={Uri.EscapeDataString(clean)}";
            return CliResult.Success(apiUrl, new { unityMajorMinor = majorMinor, kind = "ScriptReference", url = apiUrl, searchUrl });
        }

        #endregion

        #region Helpers

        private static List<string> SearchMatchingTypeNames(string query, int maxResults)
        {
            var results = new List<string>();
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var asmName = asm.GetName().Name ?? string.Empty;
                if (asmName.StartsWith("System", StringComparison.Ordinal)
                    || asmName.StartsWith("Microsoft", StringComparison.Ordinal)
                    || asmName.StartsWith("Mono.", StringComparison.Ordinal)
                    || asmName.StartsWith("Newtonsoft", StringComparison.Ordinal))
                    continue;

                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                catch { continue; }

                for (int i = 0; i < types.Length && results.Count < maxResults; i++)
                {
                    var t = types[i];
                    if (t == null || !t.IsPublic) continue;
                    if (t.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                        results.Add(t.FullName);
                }

                if (results.Count >= maxResults)
                    break;
            }

            results.Sort(StringComparer.Ordinal);
            return results;
        }

        private static string FormatMethodSignature(MethodInfo m)
        {
            var ps = m.GetParameters()
                .Select(p =>
                {
                    string def = p.HasDefaultValue ? $" = {p.DefaultValue ?? "null"}" : string.Empty;
                    return $"{FriendlyTypeName(p.ParameterType)} {p.Name}{def}";
                });
            string prefix = m.IsStatic ? "static " : string.Empty;
            return $"{prefix}{FriendlyTypeName(m.ReturnType)} {m.Name}({string.Join(", ", ps)})";
        }

        private static string FriendlyTypeName(Type t)
        {
            if (t == typeof(void)) return "void";
            if (t == typeof(int)) return "int";
            if (t == typeof(float)) return "float";
            if (t == typeof(double)) return "double";
            if (t == typeof(bool)) return "bool";
            if (t == typeof(string)) return "string";
            if (t == typeof(object)) return "object";
            if (t.IsArray) return FriendlyTypeName(t.GetElementType()) + "[]";
            if (t.IsGenericType)
            {
                var baseName = t.Name.Split('`')[0];
                var args = t.GetGenericArguments().Select(FriendlyTypeName);
                return $"{baseName}<{string.Join(", ", args)}>";
            }

            return t.Name;
        }

        #endregion
    }
}
