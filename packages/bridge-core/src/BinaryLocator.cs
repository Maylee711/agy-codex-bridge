using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgyCodexBridge
{
    /// <summary>
    /// 动态探测本机 Antigravity (agy.exe) 与 OpenAI Codex (codex.exe) 可执行文件路径、
    /// CODEX_HOME 配置目录、真实物理路径（消除 NTFS Junction/ReparsePoint）以及双方可用模型清单。
    /// </summary>
    public static class BinaryLocator
    {
        private static string _cachedAgyPath;
        private static string _cachedCodexPath;
        private static string _cachedGitPath;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(
            SafeFileHandle hFile,
            StringBuilder lpszFilePath,
            uint cchFilePath,
            uint dwFlags);

        public static string ResolveRealPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            string full = Path.GetFullPath(path);
            try
            {
                const uint FILE_SHARE_READ = 1;
                const uint FILE_SHARE_WRITE = 2;
                const uint FILE_SHARE_DELETE = 4;
                const uint OPEN_EXISTING = 3;
                const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

                if (!File.Exists(full) && !Directory.Exists(full))
                {
                    string parent = Path.GetDirectoryName(full);
                    string leaf = Path.GetFileName(full);
                    if (!string.IsNullOrEmpty(parent) && parent != full)
                    {
                        return Path.Combine(ResolveRealPath(parent), leaf);
                    }
                    return full;
                }

                using (SafeFileHandle handle = CreateFileW(
                    full,
                    0,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_BACKUP_SEMANTICS,
                    IntPtr.Zero))
                {
                    if (handle == null || handle.IsInvalid)
                        return full;

                    var sb = new StringBuilder(1024);
                    uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
                    if (len > sb.Capacity)
                    {
                        sb = new StringBuilder((int)len + 4);
                        len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
                    }
                    if (len > 0)
                    {
                        string resolved = sb.ToString();
                        if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                            return @"\\" + resolved.Substring(8);
                        if (resolved.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                            return resolved.Substring(4);
                        return resolved;
                    }
                }
            }
            catch
            {
                // 回退到普通全路径
            }
            return full;
        }

        public static string BridgeRootDir
        {
            get
            {
                string exePath = ResolveRealPath(System.Reflection.Assembly.GetExecutingAssembly().Location);
                string binDir = Path.GetDirectoryName(exePath);
                DirectoryInfo parentInfo = Directory.GetParent(binDir);
                string parent = parentInfo != null ? parentInfo.FullName : null;
                if (!string.IsNullOrEmpty(parent) &&
                    (Directory.Exists(Path.Combine(parent, "src")) ||
                     string.Equals(Path.GetFileName(binDir), "bin", StringComparison.OrdinalIgnoreCase)))
                    return ResolveRealPath(parent);
                return ResolveRealPath(binDir);
            }
        }

        public static string CacheDir
        {
            get
            {
                string dir = Path.Combine(Bridge.Home, "cache");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static string ResolveCodexHome()
        {
            string envHome = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (!string.IsNullOrWhiteSpace(envHome) && Directory.Exists(envHome))
                return envHome;

            string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string defaultCodex = Path.Combine(userHome, ".codex");
            if (Directory.Exists(defaultCodex))
                return defaultCodex;

            return envHome ?? defaultCodex;
        }

        public static string ResolveAgyBinary()
        {
            string envBin = Environment.GetEnvironmentVariable("AGY_BIN");
            if (!string.IsNullOrWhiteSpace(envBin) && File.Exists(envBin))
                return envBin;

            if (!string.IsNullOrEmpty(_cachedAgyPath) && File.Exists(_cachedAgyPath))
                return _cachedAgyPath;

            string fromPath = FindInPath("agy.exe");
            if (!string.IsNullOrEmpty(fromPath))
                return _cachedAgyPath = fromPath;

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string defaultBin = Path.Combine(localAppData, "agy", "bin", "agy.exe");
            if (File.Exists(defaultBin))
                return _cachedAgyPath = defaultBin;

            return null;
        }

        public static string ResolveCodexBinary()
        {
            string portable = Path.Combine(BridgeRootDir, @"runtime\node_modules\@openai\codex\vendor\x86_64-pc-windows-msvc\bin\codex.exe");
            if (File.Exists(portable)) return portable;
            string envBin = Environment.GetEnvironmentVariable("CODEX_BIN");
            if (!string.IsNullOrWhiteSpace(envBin) && File.Exists(envBin))
                return envBin;

            if (!string.IsNullOrEmpty(_cachedCodexPath) && File.Exists(_cachedCodexPath))
                return _cachedCodexPath;

            string fromPath = FindInPath("codex.exe");
            if (!string.IsNullOrEmpty(fromPath))
                return _cachedCodexPath = fromPath;

            // 本地持久化路径缓存（实时校验 File.Exists，避免每次新进程启动 PowerShell Get-AppxPackage 耗时 ~900ms）
            string pathCacheFile = Path.Combine(CacheDir, "codex-bin-path.txt");
            try
            {
                if (File.Exists(pathCacheFile))
                {
                    string saved = File.ReadAllText(pathCacheFile, Encoding.UTF8).Trim();
                    if (!string.IsNullOrEmpty(saved) && File.Exists(saved))
                        return _cachedCodexPath = saved;
                }
            }
            catch { }

            try
            {
                string winApps = @"C:\Program Files\WindowsApps";
                if (Directory.Exists(winApps))
                {
                    string[] dirs = Directory.GetDirectories(winApps, "OpenAI.Codex_*");
                    Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                    for (int i = dirs.Length - 1; i >= 0; i--)
                    {
                        string candidate = Path.Combine(dirs[i], "app", "resources", "codex.exe");
                        if (File.Exists(candidate))
                        {
                            SaveCachedCodexPath(pathCacheFile, candidate);
                            return _cachedCodexPath = candidate;
                        }
                    }
                }
            }
            catch { }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -NonInteractive -Command \"(Get-AppxPackage OpenAI.Codex | Select-Object -Last 1).InstallLocation\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                using (var proc = Process.Start(psi))
                {
                    string loc = proc.StandardOutput.ReadToEnd().Trim();
                    proc.WaitForExit(5000);
                    if (!string.IsNullOrEmpty(loc))
                    {
                        string candidate = Path.Combine(loc, "app", "resources", "codex.exe");
                        if (File.Exists(candidate))
                        {
                            SaveCachedCodexPath(pathCacheFile, candidate);
                            return _cachedCodexPath = candidate;
                        }
                    }
                }
            }
            catch { }

            return null;
        }

        private static void SaveCachedCodexPath(string cacheFile, string resolvedPath)
        {
            try
            {
                File.WriteAllText(cacheFile, resolvedPath ?? "", new UTF8Encoding(false));
            }
            catch { }
        }

        public static string ResolveGitBinary()
        {
            if (!string.IsNullOrEmpty(_cachedGitPath) && File.Exists(_cachedGitPath))
                return _cachedGitPath;

            string fromPath = FindInPath("git.exe");
            if (!string.IsNullOrEmpty(fromPath))
                return _cachedGitPath = fromPath;

            string[] candidates = new[]
            {
                @"C:\Program Files\Git\cmd\git.exe",
                @"C:\Program Files\Git\bin\git.exe",
                @"C:\Program Files (x86)\Git\cmd\git.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "cmd", "git.exe")
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i]))
                    return _cachedGitPath = candidates[i];
            }
            return null;
        }

        private static string FindInPath(string exeName)
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            string[] parts = pathEnv.Split(Path.PathSeparator);
            for (int i = 0; i < parts.Length; i++)
            {
                string dir = parts[i].Trim().Trim('"');
                if (string.IsNullOrEmpty(dir)) continue;
                try
                {
                    string full = Path.Combine(dir, exeName);
                    if (File.Exists(full)) return full;
                }
                catch { }
            }
            return null;
        }

        public static void EnsureStandardUserEnv(ProcessStartInfo psi)
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(userProfile))
            {
                if (string.IsNullOrEmpty(psi.EnvironmentVariables["USERPROFILE"]))
                    psi.EnvironmentVariables["USERPROFILE"] = userProfile;
                if (string.IsNullOrEmpty(psi.EnvironmentVariables["HOME"]))
                    psi.EnvironmentVariables["HOME"] = userProfile;
            }
            if (!string.IsNullOrEmpty(appData) && string.IsNullOrEmpty(psi.EnvironmentVariables["APPDATA"]))
                psi.EnvironmentVariables["APPDATA"] = appData;
            if (!string.IsNullOrEmpty(localAppData) && string.IsNullOrEmpty(psi.EnvironmentVariables["LOCALAPPDATA"]))
                psi.EnvironmentVariables["LOCALAPPDATA"] = localAppData;
        }

        public static JsonNode BuildDoctorReport(bool forceRefresh = false)
        {
            var agyReport = ModelCatalog.ReadAgy(forceRefresh).Report(ResolveAgyBinary(), true);
            var codexReport = ModelCatalog.ReadCodex().Report(ResolveCodexBinary(), false)
                .Set("codex_home", ResolveCodexHome());
            return JsonNode.Obj()
                .Set("bridge_version", Bridge.Version)
                .Set("bridge_root", BridgeRootDir)
                .Set("catalog_cache", ModelCatalog.ReadCacheStatsReport())
                .Set("agy", agyReport)
                .Set("codex", codexReport);
        }
    }
}
