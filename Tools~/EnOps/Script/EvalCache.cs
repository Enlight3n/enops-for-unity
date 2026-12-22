using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace EnOps.Cli
{
    /// <summary>
    /// Computes SHA-256(source + refsHash + flags) and checks Library/EnOps/eval-cache/<hash>.pe
    /// BEFORE touching Roslyn assemblies, avoiding cold Roslyn JIT/load overhead on cache hits.
    /// </summary>
    internal static class EvalCache
    {
        public static string ComputeHash(string code, string refsHash, bool allowInternals)
        {
            var payload = $"v1|{refsHash}|{(allowInternals ? 1 : 0)}|{code}";
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        public static byte[]? TryReadPe(string projectRoot, string hash)
        {
            var path = GetPePath(projectRoot, hash);
            if (!File.Exists(path))
                return null;

            try
            {
                return File.ReadAllBytes(path);
            }
            catch
            {
                return null;
            }
        }

        public static void StorePe(string projectRoot, string hash, byte[] peBytes)
        {
            try
            {
                var path = GetPePath(projectRoot, hash);
                var dir = Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(dir);
                var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(tmp, peBytes);
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                // Best-effort disk cache write.
            }
        }

        private static string GetPePath(string projectRoot, string hash) =>
            Path.Combine(projectRoot, "Library", "EnOps", "eval-cache", hash + ".pe");
    }
}
