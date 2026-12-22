using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace EnOps
{
    internal static class CatalogExporter
    {
        public static bool ExportIfChanged(out string catalogHash, out string refsHash)
        {
            var refsLines = CollectLoadedAssemblyPaths();
            var refsText = string.Join("\n", refsLines);
            refsHash = Sha256Hex(refsText);

            var commands = Registry.GetAll()
                .Where(c => !c.Attribute.Internal)
                .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(c => new
                {
                    cmd = c.Name,
                    signature = c.Signature,
                    summary = c.Attribute.Summary,
                    mutates = c.Attribute.Mutates,
                    reload = c.Attribute.Reload,
                    gate = c.Attribute.Gate,
                    playMode = c.Attribute.PlayMode.ToString().ToLowerInvariant()
                })
                .ToList();

            var catalogJson = JsonConvert.SerializeObject(new { proto = EndpointFile.CurrentProto, commands }, Formatting.Indented);
            catalogHash = Sha256Hex(catalogJson);

            bool wrote = false;
            if (!File.Exists(EndpointFile.RefsPath) || Sha256Hex(File.ReadAllText(EndpointFile.RefsPath)) != refsHash)
            {
                EndpointFile.AtomicWriteText(EndpointFile.RefsPath, refsText);
                wrote = true;
            }

            if (!File.Exists(EndpointFile.CatalogPath) || Sha256Hex(File.ReadAllText(EndpointFile.CatalogPath)) != catalogHash)
            {
                EndpointFile.AtomicWriteText(EndpointFile.CatalogPath, catalogJson);
                wrote = true;
            }

            return wrote;
        }

        private static List<string> CollectLoadedAssemblyPaths()
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic)
                    continue;
                try
                {
                    var loc = asm.Location;
                    if (!string.IsNullOrWhiteSpace(loc) && File.Exists(loc))
                        paths.Add(Path.GetFullPath(loc));
                }
                catch
                {
                    // Ignore dynamic or in-memory eval assemblies.
                }
            }

            return paths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string Sha256Hex(string content)
        {
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(content ?? string.Empty));
            return BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant();
        }
    }
}
