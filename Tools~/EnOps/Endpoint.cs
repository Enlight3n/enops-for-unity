using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EnOps.Cli
{
    internal sealed class EndpointInfo
    {
        [JsonPropertyName("proto")] public int Proto { get; set; } = 1;
        [JsonPropertyName("pid")] public int Pid { get; set; }
        [JsonPropertyName("port")] public int Port { get; set; }
        [JsonPropertyName("token")] public string Token { get; set; } = string.Empty;
        [JsonPropertyName("state")] public string State { get; set; } = string.Empty;
        [JsonPropertyName("epoch")] public int Epoch { get; set; }
        [JsonPropertyName("unity")] public string Unity { get; set; } = string.Empty;
        [JsonPropertyName("catalogHash")] public string CatalogHash { get; set; } = string.Empty;
        [JsonPropertyName("refsHash")] public string RefsHash { get; set; } = string.Empty;
        [JsonPropertyName("dotnetPath")] public string DotnetPath { get; set; } = string.Empty;
        [JsonPropertyName("roslynDir")] public string RoslynDir { get; set; } = string.Empty;
    }

    internal static class EndpointLocator
    {
        public const int CurrentProto = 1;

        public static string ResolveProjectRoot(string? explicitProject)
        {
            if (!string.IsNullOrWhiteSpace(explicitProject))
                return Path.GetFullPath(explicitProject);

            var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Library", "EnOps", "endpoint.json"))
                    || (Directory.Exists(Path.Combine(dir.FullName, "Assets"))
                        && Directory.Exists(Path.Combine(dir.FullName, "ProjectSettings"))))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }

            return Directory.GetCurrentDirectory();
        }

        public static string GetEnOpsDir(string projectRoot) =>
            Path.Combine(projectRoot, "Library", "EnOps");

        public static string GetEndpointPath(string projectRoot) =>
            Path.Combine(projectRoot, "Library", "EnOps", "endpoint.json");

        public static void TryDeleteEndpointFile(string projectRoot)
        {
            try
            {
                var p = GetEndpointPath(projectRoot);
                if (File.Exists(p))
                    File.Delete(p);
            }
            catch
            {
                // Ignore best-effort cleanup.
            }
        }

        public static EndpointInfo? TryRead(string projectRoot)
        {
            var path = GetEndpointPath(projectRoot);
            if (!File.Exists(path))
                return null;

            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    var json = File.ReadAllText(path);
                    if (string.IsNullOrWhiteSpace(json))
                        return null;
                    return JsonSerializer.Deserialize<EndpointInfo>(json);
                }
                catch (IOException)
                {
                    System.Threading.Thread.Sleep(10);
                }
                catch (JsonException)
                {
                    System.Threading.Thread.Sleep(10);
                }
            }

            return null;
        }

        public static bool IsEditorProcessAlive(int pid)
        {
            if (pid <= 0)
                return false;

            try
            {
                using var proc = Process.GetProcessById(pid);
                return !proc.HasExited;
            }
            catch
            {
                return false;
            }
        }
    }
}
