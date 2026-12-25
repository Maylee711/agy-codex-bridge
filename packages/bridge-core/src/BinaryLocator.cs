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
        private static string _cachedDshPath;
        private static string _cachedGitPath;
        public static volatile bool InvalidConfiguredDshHome;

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

        public static bool TryResolveRealPathStrict(string path, out string resolved)
        {
            resolved = null;
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                string full = Path.GetFullPath(path);
                if (!File.Exists(full) && !Directory.Exists(full)) return false;
                const uint FILE_SHARE_READ = 1;
                const uint FILE_SHARE_WRITE = 2;
                const uint FILE_SHARE_DELETE = 4;
                const uint OPEN_EXISTING = 3;
                const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
                using (SafeFileHandle handle = CreateFileW(
                    full, 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero))
                {
                    if (handle == null || handle.IsInvalid) return false;
                    var sb = new StringBuilder(1024);
                    uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
                    if (len > sb.Capacity)
                    {
                        sb = new StringBuilder((int)len + 4);
                        len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
                    }
                    if (len == 0) return false;
                    string r = sb.ToString();
                    if (r.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                        resolved = @"\\" + r.Substring(8);
                    else if (r.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                        resolved = r.Substring(4);
                    else resolved = r;
                    return !string.IsNullOrEmpty(resolved);
                }
            }
            catch { return false; }
        }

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

        public static string ResolveDshHome()
        {
            if (InvalidConfiguredDshHome) return "";
            string cfgHome = Bridge.SettingString("dsh_home", "");
            if (!string.IsNullOrEmpty(cfgHome))
            {
                string realCfg;
                if (Path.IsPathRooted(cfgHome) && Directory.Exists(cfgHome) && TryResolveRealPathStrict(cfgHome, out realCfg))
                    return realCfg;
                InvalidConfiguredDshHome = true;
                return "";
            }
            string envHome = Environment.GetEnvironmentVariable("DSH_HOME");
            if (!string.IsNullOrWhiteSpace(envHome))
            {
                string realEnv;
                if (Path.IsPathRooted(envHome) && Directory.Exists(envHome) && TryResolveRealPathStrict(envHome, out realEnv))
                    return realEnv;
                InvalidConfiguredDshHome = true;
                return "";
            }

            string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string defaultDsh = Path.Combine(userHome, ".dsh");
            if (Directory.Exists(defaultDsh))
                return ResolveRealPath(defaultDsh);

            return envHome ?? defaultDsh;
        }

        public static string ResolveDshCliEntry(string dshExe)
        {
            if (string.IsNullOrWhiteSpace(dshExe)) return null;
            try
            {
                string dir = Path.GetDirectoryName(dshExe);
                if (string.IsNullOrEmpty(dir)) return null;
                if (!Bridge.Production)
                {
                    string unpacked = Path.Combine(dir, @"resources\app\dsh\node_modules\@deepseek-ai\dsh-desktop-host\lib\cli.js");
                    if (File.Exists(unpacked)) return unpacked;
                }
                string asar = Path.Combine(dir, @"resources\app.asar");
                string realAsar;
                if (File.Exists(asar) && (!Bridge.Production || (TryResolveRealPathStrict(asar, out realAsar) && string.Equals(realAsar, asar, StringComparison.OrdinalIgnoreCase))))
                    return Path.Combine(asar, @"dsh\node_modules\@deepseek-ai\dsh-desktop-host\lib\cli.js");
            }
            catch { }
            return null;
        }

        public static string ResolveDshLlmEntry(string dshExe)
        {
            if (string.IsNullOrWhiteSpace(dshExe)) return null;
            try
            {
                string dir = Path.GetDirectoryName(dshExe);
                if (string.IsNullOrEmpty(dir)) return null;
                if (!Bridge.Production)
                {
                    string unpacked = Path.Combine(dir, @"resources\app\dsh\node_modules\@deepseek-ai\dsh-llm-deepseek\lib\index.js");
                    if (File.Exists(unpacked)) return unpacked;
                }
                string asar = Path.Combine(dir, @"resources\app.asar");
                string realAsar;
                if (File.Exists(asar) && (!Bridge.Production || (TryResolveRealPathStrict(asar, out realAsar) && string.Equals(realAsar, asar, StringComparison.OrdinalIgnoreCase))))
                    return Path.Combine(asar, @"dsh\node_modules\@deepseek-ai\dsh-llm-deepseek\lib\index.js");
            }
            catch { }
            return null;
        }

        private static List<string> EnumerateRegistryDshInstallExes()
        {
            var results = new List<string>();
            string[] regRoots = new[]
            {
                @"Software\Microsoft\Windows\CurrentVersion\Uninstall",
                @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
            };
            foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
            {
                foreach (string regPath in regRoots)
                {
                    try
                    {
                        using (var key = hive.OpenSubKey(regPath))
                        {
                            if (key == null) continue;
                            foreach (string subName in key.GetSubKeyNames())
                            {
                                using (var sub = key.OpenSubKey(subName))
                                {
                                    if (sub == null) continue;
                                    string dn = (sub.GetValue("DisplayName") as string) ?? "";
                                    if (dn.IndexOf("DeepSeek Harness", StringComparison.OrdinalIgnoreCase) < 0) continue;
                                    string loc = (sub.GetValue("InstallLocation") as string) ?? "";
                                    if (!string.IsNullOrWhiteSpace(loc))
                                    {
                                        try { results.Add(Path.GetFullPath(Path.Combine(loc, "DeepSeek Harness.exe"))); } catch { }
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
            return results;
        }

        public static bool IsTrustedProductionDshPath(string fullPath)
        {
            string real;
            if (!TryResolveRealPathStrict(fullPath, out real)) return false;
            if (!string.Equals(real, fullPath, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(Path.GetFileName(real), "DeepSeek Harness.exe", StringComparison.OrdinalIgnoreCase)) return false;
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string configuredBin = Bridge.SettingString("dsh_bin", "");
            var allowedExes = new List<string>
            {
                Path.Combine(localApp, @"Programs\DeepSeek Harness\DeepSeek Harness.exe"),
                Path.Combine(localApp, @"Programs\deepseek-harness\DeepSeek Harness.exe"),
                Path.Combine(progFiles, @"DeepSeek Harness\DeepSeek Harness.exe"),
                configuredBin
            };
            allowedExes.AddRange(EnumerateRegistryDshInstallExes());
            bool pathAllowed = false;
            for (int i = 0; i < allowedExes.Count; i++)
            {
                if (!string.IsNullOrEmpty(allowedExes[i]) && string.Equals(real, allowedExes[i], StringComparison.OrdinalIgnoreCase))
                {
                    pathAllowed = true;
                    break;
                }
            }
            if (!pathAllowed) return false;
            string asar = Path.Combine(Path.GetDirectoryName(real), @"resources\app.asar");
            string realAsar;
            if (!File.Exists(asar) || !TryResolveRealPathStrict(asar, out realAsar) || !string.Equals(realAsar, asar, StringComparison.OrdinalIgnoreCase))
                return false;
            string expectedAsarSha = Bridge.SettingString("dsh_asar_sha256", "");
            if (!string.IsNullOrEmpty(expectedAsarSha) && !string.Equals(Bridge.ComputeFileSha256(realAsar), expectedAsarSha, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }

        private static string NormalizeDshCandidate(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return null;
            try
            {
                string full = Path.GetFullPath(candidate.Trim().Trim('"'));
                if (!Bridge.Production && string.Equals(Path.GetFileName(full), "dsh.cmd", StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                {
                    full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(full), @"..\..\..\..\DeepSeek Harness.exe"));
                }
                if (!string.Equals(Path.GetFileName(full), "DeepSeek Harness.exe", StringComparison.OrdinalIgnoreCase))
                    return null;
                if (!File.Exists(full) || ResolveDshCliEntry(full) == null)
                    return null;
                if (Bridge.Production && !IsTrustedProductionDshPath(full))
                    return null;
                string expectedSha = Bridge.SettingString("dsh_sha256", "");
                if (!string.IsNullOrEmpty(expectedSha) && !string.Equals(Bridge.ComputeFileSha256(full), expectedSha, StringComparison.OrdinalIgnoreCase))
                    return null;
                return full;
            }
            catch { }
            return null;
        }

        public static string ResolveDshBinary()
        {
            if (InvalidConfiguredDshHome) return null;
            string cfgBin = NormalizeDshCandidate(Bridge.SettingString("dsh_bin", ""));
            if (!string.IsNullOrEmpty(cfgBin))
                return _cachedDshPath = cfgBin;

            if (!string.IsNullOrEmpty(_cachedDshPath) && NormalizeDshCandidate(_cachedDshPath) != null)
                return _cachedDshPath;

            if (!Bridge.Production)
            {
                string envBin = NormalizeDshCandidate(Environment.GetEnvironmentVariable("DSH_BIN"));
                if (!string.IsNullOrEmpty(envBin))
                    return envBin;

                string fromPath = NormalizeDshCandidate(FindInPath("DeepSeek Harness.exe")) ?? NormalizeDshCandidate(FindInPath("dsh.cmd"));
                if (!string.IsNullOrEmpty(fromPath))
                    return _cachedDshPath = fromPath;
            }

            string pathCacheFile = Path.Combine(CacheDir, "dsh-bin-path.txt");
            try
            {
                if (File.Exists(pathCacheFile))
                {
                    string saved = NormalizeDshCandidate(File.ReadAllText(pathCacheFile, Encoding.UTF8));
                    if (!string.IsNullOrEmpty(saved))
                        return _cachedDshPath = saved;
                }
            }
            catch { }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string[] candidates = new[]
            {
                Path.Combine(localAppData, @"Programs\DeepSeek Harness\DeepSeek Harness.exe"),
                Path.Combine(localAppData, @"Programs\deepseek-harness\DeepSeek Harness.exe"),
                Path.Combine(progFiles, @"DeepSeek Harness\DeepSeek Harness.exe")
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                string found = NormalizeDshCandidate(candidates[i]);
                if (!string.IsNullOrEmpty(found))
                {
                    SaveCachedCodexPath(pathCacheFile, found);
                    return _cachedDshPath = found;
                }
            }

            string[] regRoots = new[]
            {
                @"Software\Microsoft\Windows\CurrentVersion\Uninstall",
                @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
            };
            foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
            {
                foreach (string regPath in regRoots)
                {
                    try
                    {
                        using (var key = hive.OpenSubKey(regPath))
                        {
                            if (key == null) continue;
                            foreach (string subName in key.GetSubKeyNames())
                            {
                                using (var sub = key.OpenSubKey(subName))
                                {
                                    if (sub == null) continue;
                                    string dn = (sub.GetValue("DisplayName") as string) ?? "";
                                    if (dn.IndexOf("DeepSeek Harness", StringComparison.OrdinalIgnoreCase) < 0) continue;
                                    string loc = (sub.GetValue("InstallLocation") as string) ?? "";
                                    if (!string.IsNullOrWhiteSpace(loc))
                                    {
                                        string found = NormalizeDshCandidate(Path.Combine(loc, "DeepSeek Harness.exe"));
                                        if (!string.IsNullOrEmpty(found))
                                        {
                                            SaveCachedCodexPath(pathCacheFile, found);
                                            return _cachedDshPath = found;
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                }
            }

            return null;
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
                using (var proc = Bridge.StartProcessLocked(psi))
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
            JsonNode hiddenCodex;
            return BuildDoctorReport(forceRefresh, out hiddenCodex);
        }

        public static JsonNode BuildDoctorReport(bool forceRefresh, out JsonNode hiddenCodexModels)
        {
#if TESTBRIDGE
            string fixBin = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixture.exe");
            var agyReport = ModelCatalog.ReadAgy(forceRefresh).Report(fixBin, true);
            var codexCat = ModelCatalog.ReadCodex();
            var codexReport = codexCat.Report(fixBin, false).Set("codex_home", ResolveCodexHome());
            hiddenCodexModels = codexCat.HiddenModels;
            var dshReport = ModelCatalog.ReadDsh(forceRefresh).Report(fixBin, false).Set("dsh_home", ResolveDshHome()).Set("trusted", true);
#else
            var agyReport = ModelCatalog.ReadAgy(forceRefresh).Report(ResolveAgyBinary(), true);
            var codexCat = ModelCatalog.ReadCodex();
            var codexReport = codexCat.Report(ResolveCodexBinary(), false)
                .Set("codex_home", ResolveCodexHome());
            hiddenCodexModels = codexCat.HiddenModels;
            string dshBin = ResolveDshBinary();
            var dshReport = ModelCatalog.ReadDsh(forceRefresh).Report(dshBin, false)
                .Set("dsh_home", ResolveDshHome())
                .Set("trusted", !string.IsNullOrEmpty(dshBin) && (!Bridge.Production || IsTrustedProductionDshPath(dshBin)));
#endif
            return JsonNode.Obj()
                .Set("bridge_version", Bridge.Version)
                .Set("bridge_root", BridgeRootDir)
                .Set("selection_policy", JsonNode.Obj()
                    .Set("two_step_selection", true)
                    .Set("step1", "select_model_from_target_backend_visible_list")
                    .Set("step2", "select_effort_from_selected_model_supported_efforts_only_skip_if_fixed")
                    .Set("effort_order", "strict_low_to_high_no_reorder")
                    .Set("recommended_inline_only", true)
                    .Set("forbid_silent_model_or_effort_change", true))
                .Set("catalog_cache", ModelCatalog.ReadCacheStatsReport())
                .Set("agy", agyReport)
                .Set("codex", codexReport)
                .Set("dsh", dshReport);
        }
    }
}
