using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityEditor;
using Debug = UnityEngine.Debug;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace EnOps
{
    /// <summary>
    /// Compiles Tools~/EnOps/*.cs into Library/EnOps/Bin/enops.dll using Unity's bundled NetCoreRuntime + DotNetSdkRoslyn/csc.dll.
    /// Zero apphost required; cached by SHA-256 of source files.
    /// </summary>
    internal static class EnOpsBuilder
    {
        public static string DotnetExecutablePath { get; private set; } = string.Empty;
        public static string RoslynDirectoryPath { get; private set; } = string.Empty;
        public static string OutputDllPath => Path.Combine(EndpointFile.BinDir, "enops.dll");

        private static string s_PackageRoot;
        private static readonly object s_BuildLock = new object();

        public static void CaptureEditorToolPathsOnMainThread()
        {
            var contents = EditorApplication.applicationContentsPath;
            bool isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            string dotnetName = isWin ? "dotnet.exe" : "dotnet";

            string[] dotnetCandidates =
            {
                Path.Combine(contents, "NetCoreRuntime", dotnetName),
                Path.Combine(contents, "Resources", "Scripting", "NetCoreRuntime", dotnetName)
            };

            foreach (var c in dotnetCandidates)
            {
                if (File.Exists(c))
                {
                    DotnetExecutablePath = Path.GetFullPath(c);
                    break;
                }
            }

            string[] roslynCandidates =
            {
                Path.Combine(contents, "DotNetSdkRoslyn"),
                Path.Combine(contents, "Tools", "Roslyn"),
                Path.Combine(contents, "Resources", "Scripting", "DotNetSdkRoslyn")
            };

            foreach (var r in roslynCandidates)
            {
                if (Directory.Exists(r) && File.Exists(Path.Combine(r, "csc.dll")))
                {
                    RoslynDirectoryPath = Path.GetFullPath(r);
                    break;
                }
            }
        }

        public static void ResolvePackageRootOnMainThread()
        {
            if (!string.IsNullOrEmpty(s_PackageRoot))
                return;
            var pkg = PackageInfo.FindForAssembly(typeof(EnOpsBuilder).Assembly);
            s_PackageRoot = pkg != null ? pkg.resolvedPath : string.Empty;
        }

        public static Task<bool> EnsureBuiltAsync(bool forceRebuild = false)
        {
            ResolvePackageRootOnMainThread();
            var pkgRoot = s_PackageRoot;
            var dotnet = DotnetExecutablePath;
            var roslyn = RoslynDirectoryPath;
            var binDir = EndpointFile.BinDir;

            return Task.Run(() => BuildInternal(pkgRoot, dotnet, roslyn, binDir, forceRebuild));
        }

        private static bool BuildInternal(string pkgRoot, string dotnetExe, string roslynDir, string binDir, bool force)
        {
            lock (s_BuildLock)
            {
                if (string.IsNullOrEmpty(pkgRoot) || string.IsNullOrEmpty(dotnetExe) || string.IsNullOrEmpty(roslynDir))
                    return false;

                var srcDir = Path.Combine(pkgRoot, "Tools~", "EnOps");
                if (!Directory.Exists(srcDir))
                    return false;

                var csFiles = Directory.GetFiles(srcDir, "*.cs", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.Ordinal)
                    .ToArray();
                if (csFiles.Length == 0)
                    return false;

                var sourceHash = ComputeSourcesHash(csFiles, dotnetExe, roslynDir);
                Directory.CreateDirectory(binDir);
                var dllPath = Path.Combine(binDir, "enops.dll");
                var hashFile = Path.Combine(binDir, "enops.hash");

                if (!force && File.Exists(dllPath) && File.Exists(hashFile)
                    && string.Equals(File.ReadAllText(hashFile).Trim(), sourceHash, StringComparison.Ordinal))
                {
                    return true;
                }

                var netCoreRoot = Path.GetDirectoryName(dotnetExe);
                if (string.IsNullOrEmpty(netCoreRoot))
                    return false;
                var sharedAppBase = Path.Combine(netCoreRoot, "shared", "Microsoft.NETCore.App");
                if (!Directory.Exists(sharedAppBase))
                    return false;

                var versionDir = Directory.GetDirectories(sharedAppBase)
                    .OrderByDescending(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (string.IsNullOrEmpty(versionDir))
                    return false;

                var runtimeVer = Path.GetFileName(versionDir);
                var tfmMajor = runtimeVer.Split('.')[0];

                var tmpDllPath = Path.Combine(binDir, $"enops.{Guid.NewGuid():N}.tmp.dll");
                var rspPath = Path.Combine(binDir, "enops_build.rsp");
                var rsp = new StringBuilder();
                rsp.AppendLine("-target:exe");
                rsp.AppendLine("-optimize+");
                rsp.AppendLine("-nullable:enable");
                rsp.AppendLine("-langversion:latest");
                rsp.AppendLine("-nostdlib");
                rsp.AppendLine($"-out:\"{tmpDllPath}\"");

                foreach (var bclDll in Directory.GetFiles(versionDir, "*.dll"))
                {
                    var name = Path.GetFileName(bclDll);
                    if (name.EndsWith(".Native.dll", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (name.StartsWith("System.", StringComparison.Ordinal)
                        || name.StartsWith("Microsoft.CSharp", StringComparison.Ordinal)
                        || name.StartsWith("Microsoft.Win32", StringComparison.Ordinal)
                        || name == "netstandard.dll"
                        || name == "mscorlib.dll")
                    {
                        rsp.AppendLine($"-r:\"{bclDll}\"");
                    }
                }

                foreach (var cs in csFiles)
                    rsp.AppendLine($"\"{cs}\"");

                File.WriteAllText(rspPath, rsp.ToString(), new UTF8Encoding(false));

                var cscDll = Path.Combine(roslynDir, "csc.dll");
                var psi = new ProcessStartInfo
                {
                    FileName = dotnetExe,
                    Arguments = $"\"{cscDll}\" -noconfig @\"{rspPath}\"",
                    WorkingDirectory = binDir,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                    return false;

                var stdout = proc.StandardOutput.ReadToEnd();
                var stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(30000);

                if (proc.ExitCode != 0)
                {
                    try { if (File.Exists(tmpDllPath)) File.Delete(tmpDllPath); } catch { }
                    Debug.LogError($"[EnOps] Failed to build enops.dll (exit {proc.ExitCode}):\n{stdout}\n{stderr}");
                    return false;
                }

                // Cleanup any stale .old.dll files from earlier swaps (best-effort).
                foreach (var stale in Directory.GetFiles(binDir, "enops.*.old.dll"))
                {
                    try { File.Delete(stale); } catch { }
                }

                bool swapped = false;
                try
                {
                    if (File.Exists(dllPath))
                    {
                        try
                        {
                            File.Delete(dllPath);
                        }
                        catch (IOException)
                        {
                            // On Windows, a loaded DLL often cannot be deleted, so rename it out of the way first.
                            var oldPath = Path.Combine(binDir, $"enops.{Guid.NewGuid():N}.old.dll");
                            File.Move(dllPath, oldPath);
                        }
                    }

                    File.Move(tmpDllPath, dllPath);
                    swapped = true;
                }
                catch (IOException)
                {
                    try { if (File.Exists(tmpDllPath)) File.Delete(tmpDllPath); } catch { }
                    // Keep existing running enops.dll intact; hash is not updated so next idle run swaps cleanly.
                    if (!File.Exists(dllPath))
                        return false;
                }

                var runtimeConfig = new
                {
                    runtimeOptions = new
                    {
                        tfm = $"net{tfmMajor}.0",
                        rollForward = "LatestMajor",
                        framework = new
                        {
                            name = "Microsoft.NETCore.App",
                            version = runtimeVer
                        }
                    }
                };

                EndpointFile.AtomicWriteText(
                    Path.Combine(binDir, "enops.runtimeconfig.json"),
                    JsonConvert.SerializeObject(runtimeConfig, Formatting.Indented));
                if (swapped)
                    EndpointFile.AtomicWriteText(hashFile, sourceHash);
                return true;
            }
        }

        public static bool InstallToUserPath(out string message)
        {
            ResolvePackageRootOnMainThread();
            if (!BuildInternal(s_PackageRoot, DotnetExecutablePath, RoslynDirectoryPath, EndpointFile.BinDir, force: false))
            {
                message = "Failed to compile enops.dll with bundled Unity toolchain.";
                return false;
            }

            var psi = new ProcessStartInfo
            {
                FileName = DotnetExecutablePath,
                Arguments = $"\"{OutputDllPath}\" --project \"{EndpointFile.ProjectRoot}\" install",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                message = "Failed to launch dotnet install process.";
                return false;
            }

            var outText = proc.StandardOutput.ReadToEnd();
            var errText = proc.StandardError.ReadToEnd();
            proc.WaitForExit(10000);
            message = (outText + "\n" + errText).Trim();
            return proc.ExitCode == 0;
        }

        private static string ComputeSourcesHash(string[] files, string dotnetExe, string roslynDir)
        {
            using var sha = SHA256.Create();
            var header = Encoding.UTF8.GetBytes($"{dotnetExe}|{roslynDir}|");
            sha.TransformBlock(header, 0, header.Length, null, 0);

            foreach (var f in files)
            {
                var nameBytes = Encoding.UTF8.GetBytes(Path.GetFileName(f));
                sha.TransformBlock(nameBytes, 0, nameBytes.Length, null, 0);
                var data = File.ReadAllBytes(f);
                sha.TransformBlock(data, 0, data.Length, null, 0);
            }

            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return BitConverter.ToString(sha.Hash).Replace("-", string.Empty).ToLowerInvariant();
        }
    }
}
