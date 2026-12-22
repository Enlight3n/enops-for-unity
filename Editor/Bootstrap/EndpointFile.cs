using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using UnityEngine;

namespace EnOps
{
    internal static class EndpointFile
    {
        public const int CurrentProto = 1;
        private static string s_ProjectRoot;

        public static string ProjectRoot
        {
            get
            {
                if (string.IsNullOrEmpty(s_ProjectRoot))
                    s_ProjectRoot = Path.GetDirectoryName(Application.dataPath) ?? Directory.GetCurrentDirectory();
                return s_ProjectRoot;
            }
        }

        public static string CliDir => Path.Combine(ProjectRoot, "Library", "EnOps");
        public static string EndpointPath => Path.Combine(CliDir, "endpoint.json");
        public static string CatalogPath => Path.Combine(CliDir, "catalog.json");
        public static string RefsPath => Path.Combine(CliDir, "refs.txt");
        public static string TicketsDir => Path.Combine(CliDir, "tickets");
        public static string PerfPath => Path.Combine(CliDir, "perf.ndjson");
        public static string BinDir => Path.Combine(CliDir, "Bin");

        public static void InitializeMainThreadPaths()
        {
            s_ProjectRoot = Path.GetDirectoryName(Application.dataPath) ?? Directory.GetCurrentDirectory();
            Directory.CreateDirectory(CliDir);
            Directory.CreateDirectory(TicketsDir);
        }

        public static void WriteEndpoint(
            int port,
            string token,
            string state,
            int epoch,
            string unityVersion,
            string catalogHash,
            string refsHash,
            string dotnetPath,
            string roslynDir)
        {
            // Zero-reflection manual JSON serialization keeps [InitializeOnLoad] under 2ms (avoids Newtonsoft cold reflection init).
            int pid = Process.GetCurrentProcess().Id;
            var sb = new StringBuilder(384);
            sb.Append("{\n");
            sb.Append("  \"proto\": ").Append(CurrentProto).Append(",\n");
            sb.Append("  \"pid\": ").Append(pid).Append(",\n");
            sb.Append("  \"port\": ").Append(port).Append(",\n");
            sb.Append("  \"token\": \"").Append(EscapeJson(token)).Append("\",\n");
            sb.Append("  \"state\": \"").Append(EscapeJson(state)).Append("\",\n");
            sb.Append("  \"epoch\": ").Append(epoch).Append(",\n");
            sb.Append("  \"unity\": \"").Append(EscapeJson(unityVersion)).Append("\",\n");
            sb.Append("  \"catalogHash\": \"").Append(EscapeJson(catalogHash)).Append("\",\n");
            sb.Append("  \"refsHash\": \"").Append(EscapeJson(refsHash)).Append("\",\n");
            sb.Append("  \"dotnetPath\": \"").Append(EscapeJson(dotnetPath)).Append("\",\n");
            sb.Append("  \"roslynDir\": \"").Append(EscapeJson(roslynDir)).Append("\"\n");
            sb.Append("}");

            AtomicWriteText(EndpointPath, sb.ToString());
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        public static void DeleteEndpoint()
        {
            try
            {
                if (File.Exists(EndpointPath))
                    File.Delete(EndpointPath);
            }
            catch
            {
                // Ignore cleanup error on shutdown.
            }
        }

        public static void AtomicWriteText(string targetPath, string content)
        {
            var dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tmpPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmpPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            try
            {
                if (File.Exists(targetPath))
                {
                    try
                    {
                        File.Replace(tmpPath, targetPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                        return;
                    }
                    catch
                    {
                        File.Delete(targetPath);
                    }
                }

                File.Move(tmpPath, targetPath);
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }
        }
    }
}
