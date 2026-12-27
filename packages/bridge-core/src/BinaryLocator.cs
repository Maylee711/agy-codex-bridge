using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace AgyCodexBridge
{
    /// <summary>
    /// 动态探测本机 Antigravity (agy.exe)、OpenAI Codex (codex.exe) 与 DeepSeek Harness 可执行文件路径、
    /// 配置目录、真实物理路径（消除 NTFS Junction/ReparsePoint）以及三端可用模型清单。
    /// </summary>
    public static class BinaryLocator
    {
        private sealed class DshSigCacheEntry
        {
            public bool Valid;
            public DateTime ExpiresUtc;
            public string ExeSha256;
        }
        private static string _cachedAgyPath;
        private static string _cachedCodexPath;
        private static string _cachedDshPath;
        private static string _cachedGitPath;
        private static readonly object _probeCacheLock = new object();
        private static readonly object _codexProbeLock = new object();
        private static DateTime _codexMissUntilUtc = DateTime.MinValue;
        private static readonly Dictionary<string, DshSigCacheEntry> _dshSigCache = new Dictionary<string, DshSigCacheEntry>(StringComparer.OrdinalIgnoreCase);
        public static volatile bool InvalidConfiguredCodexHome;
        public static volatile bool InvalidConfiguredDshHome;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WINTRUST_FILE_INFO
        {
            public uint cbStruct;
            public string pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WINTRUST_DATA
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CRYPT_PROVIDER_CERT
        {
            public uint cbStruct;
            public IntPtr pCert;
        }

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
        private static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid pgActionID, IntPtr pWVTData);

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
        private static extern IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
        private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr pProvData, uint idxSigner, bool fCounterSigner, uint idxCounterSigner);

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
        private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr pSgnr, uint idxCert);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr hLibModule);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindResourceW(IntPtr hModule, string lpName, string lpType);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LoadResource(IntPtr hModule, IntPtr hResInfo);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LockResource(IntPtr hResData);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint SizeofResource(IntPtr hModule, IntPtr hResInfo);

        public static bool IsSafeLocalAbsolutePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                string t = path.Trim().Trim('"');
                if (t.Length < 3) return false;
                if (t.StartsWith(@"\\", StringComparison.Ordinal)) return false;
                // Strictly require drive-letter + colon + directory separator (rejects drive-relative "C:foo")
                if (!char.IsLetter(t[0]) || t[1] != ':' || (t[2] != '\\' && t[2] != '/')) return false;
                if (!Path.IsPathRooted(t)) return false;
                string root = Path.GetPathRoot(t);
                if (string.IsNullOrEmpty(root) || root.Length < 3 || root[1] != ':') return false;
                string full = Path.GetFullPath(t);
                if (full.StartsWith(@"\\", StringComparison.Ordinal)) return false;
                var di = new DriveInfo(root);
                if (di.DriveType == DriveType.Network || di.DriveType == DriveType.NoRootDirectory) return false;
                return true;
            }
            catch { return false; }
        }

        private static bool IsExactDeepSeekPublisher(X509Certificate2 cert)
        {
            if (cert == null) return false;
            const string expected = "Hangzhou DeepSeek Artificial Intelligence Co., Ltd.";
            try
            {
                string formatted = cert.SubjectName.Format(true) ?? "";
                bool cnOk = false, oOk = false;
                foreach (string rawLine in formatted.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = rawLine.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = rawLine.Substring(0, eq).Trim();
                    string v = rawLine.Substring(eq + 1).Trim().Trim('"');
                    if (string.Equals(k, "CN", StringComparison.OrdinalIgnoreCase) && string.Equals(v, expected, StringComparison.Ordinal))
                        cnOk = true;
                    if (string.Equals(k, "O", StringComparison.OrdinalIgnoreCase) && string.Equals(v, expected, StringComparison.Ordinal))
                        oOk = true;
                }
                return cnOk && oOk;
            }
            catch { return false; }
        }

        private static readonly Dictionary<string, DshSigCacheEntry> _dshAsarCache = new Dictionary<string, DshSigCacheEntry>(StringComparer.OrdinalIgnoreCase);

        public static bool VerifyDeepSeekAuthenticode(string realExePath, bool bypassCache = false)
        {
            if (string.IsNullOrWhiteSpace(realExePath) || !File.Exists(realExePath)) return false;
            string exeSha = "";
            string contentKey = "";
            try
            {
                // P0-R2-01 Residual B: Bind signature cache key strictly to actual EXE SHA-256 content (never weak FileLength|LastWriteTimeUtc)!
                exeSha = Bridge.ComputeFileSha256(realExePath);
                if (string.IsNullOrEmpty(exeSha)) return false;
                contentKey = realExePath + "|" + exeSha;
                if (!bypassCache)
                {
                    lock (_probeCacheLock)
                    {
                        DshSigCacheEntry cached;
                        if (_dshSigCache.TryGetValue(contentKey, out cached) &&
                            DateTime.UtcNow < cached.ExpiresUtc &&
                            string.Equals(cached.ExeSha256, exeSha, StringComparison.OrdinalIgnoreCase))
                            return cached.Valid;
                    }
                }
            }
            catch { return false; }

            bool verified = false;
            IntPtr pFileInfo = IntPtr.Zero;
            IntPtr pTrustData = IntPtr.Zero;
            bool fileInfoMarshaled = false;
            bool needsClose = false;
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
            try
            {
                var fileInfo = new WINTRUST_FILE_INFO
                {
                    cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)),
                    pcwszFilePath = realExePath,
                    hFile = IntPtr.Zero,
                    pgKnownSubject = IntPtr.Zero
                };
                pFileInfo = Marshal.AllocCoTaskMem(Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)));
                Marshal.StructureToPtr(fileInfo, pFileInfo, false);
                fileInfoMarshaled = true;

                var data = new WINTRUST_DATA
                {
                    cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_DATA)),
                    pPolicyCallbackData = IntPtr.Zero,
                    pSIPClientData = IntPtr.Zero,
                    dwUIChoice = 2, // WTD_UI_NONE
                    fdwRevocationChecks = 0, // WTD_REVOKE_NONE (offline safe)
                    dwUnionChoice = 1, // WTD_CHOICE_FILE
                    pFile = pFileInfo,
                    dwStateAction = 1, // WTD_STATEACTION_VERIFY
                    hWVTStateData = IntPtr.Zero,
                    pwszURLReference = IntPtr.Zero,
                    dwProvFlags = 0x00001000, // WTD_CACHE_ONLY_URL_RETRIEVAL
                    dwUIContext = 0
                };
                pTrustData = Marshal.AllocCoTaskMem(Marshal.SizeOf(typeof(WINTRUST_DATA)));
                Marshal.StructureToPtr(data, pTrustData, false);

                needsClose = true;
                int status = WinVerifyTrust(IntPtr.Zero, action, pTrustData);
                if (status == 0)
                {
                    // P0-R2-01 Residual C: Extract signer certificate directly from the verified WinTrust state data
                    // BEFORE closing state (eliminates second path-based CreateFromSignedFile TOCTOU read).
                    var verifiedData = (WINTRUST_DATA)Marshal.PtrToStructure(pTrustData, typeof(WINTRUST_DATA));
                    IntPtr pProvData = verifiedData.hWVTStateData != IntPtr.Zero ? WTHelperProvDataFromStateData(verifiedData.hWVTStateData) : IntPtr.Zero;
                    IntPtr pSgnr = pProvData != IntPtr.Zero ? WTHelperGetProvSignerFromChain(pProvData, 0, false, 0) : IntPtr.Zero;
                    IntPtr pProvCert = pSgnr != IntPtr.Zero ? WTHelperGetProvCertFromChain(pSgnr, 0) : IntPtr.Zero;
                    if (pProvCert != IntPtr.Zero)
                    {
                        var provCert = (CRYPT_PROVIDER_CERT)Marshal.PtrToStructure(pProvCert, typeof(CRYPT_PROVIDER_CERT));
                        if (provCert.pCert != IntPtr.Zero)
                        {
                            using (var cert = new X509Certificate2(provCert.pCert))
                            {
                                string postSha = Bridge.ComputeFileSha256(realExePath);
                                verified = string.Equals(exeSha, postSha, StringComparison.OrdinalIgnoreCase) && IsExactDeepSeekPublisher(cert);
                            }
                        }
                    }
                }
            }
            catch { verified = false; }
            finally
            {
                if (needsClose && pTrustData != IntPtr.Zero)
                {
                    try
                    {
                        var closeData = (WINTRUST_DATA)Marshal.PtrToStructure(pTrustData, typeof(WINTRUST_DATA));
                        closeData.dwStateAction = 2; // WTD_STATEACTION_CLOSE
                        Marshal.StructureToPtr(closeData, pTrustData, false);
                        WinVerifyTrust(IntPtr.Zero, action, pTrustData);
                    }
                    catch { }
                }
                if (pTrustData != IntPtr.Zero) Marshal.FreeCoTaskMem(pTrustData);
                if (pFileInfo != IntPtr.Zero)
                {
                    if (fileInfoMarshaled)
                    {
                        try { Marshal.DestroyStructure(pFileInfo, typeof(WINTRUST_FILE_INFO)); } catch { }
                    }
                    Marshal.FreeCoTaskMem(pFileInfo);
                }
            }

            if (!string.IsNullOrEmpty(contentKey))
            {
                lock (_probeCacheLock)
                {
                    if (_dshSigCache.Count > 32) _dshSigCache.Clear();
                    _dshSigCache[contentKey] = new DshSigCacheEntry
                    {
                        Valid = verified,
                        ExpiresUtc = DateTime.UtcNow.AddSeconds(30),
                        ExeSha256 = exeSha
                    };
                }
            }
            return verified;
        }

        private sealed class AsarFileEntry
        {
            public string RelPath;
            public long Offset;
            public long Size;
            public string ExpectedHash;
            public int BlockSize;
            public List<string> Blocks;
        }

        private static bool CollectAsarEntries(JsonNode node, string prefix, List<AsarFileEntry> entries, HashSet<string> verifiedPaths)
        {
            if (node == null || node.Kind != JsonKind.Object) return false;
            if (!node.Has("files") || node["files"].Kind != JsonKind.Object) return true;
            foreach (var kv in node["files"].AsObjectPairs())
            {
                string rel = string.IsNullOrEmpty(prefix) ? kv.Key : (prefix + "/" + kv.Key);
                JsonNode val = kv.Value;
                if (val == null || val.Kind != JsonKind.Object) return false;
                if (val.Has("files"))
                {
                    if (!CollectAsarEntries(val, rel, entries, verifiedPaths)) return false;
                    continue;
                }
                if (val.GetBool("unpacked", false)) continue;
                if (val.Has("link")) continue;
                long size = 0;
                if (val.Has("size"))
                {
                    double szd = val["size"].AsDouble(-1);
                    size = (szd >= 0 && szd <= (double)long.MaxValue) ? (long)szd : -1;
                }
                if (size < 0) return false;
                long offset = -1;
                if (val.Has("offset"))
                {
                    string offStr = val["offset"].AsString("");
                    if (!long.TryParse(offStr, out offset) || offset < 0) return false;
                }
                else if (size == 0)
                {
                    offset = 0;
                }
                if (offset < 0) return false;
                // Require SHA256 integrity metadata for every in-archive file so payload tampering anywhere in app.asar is rejected
                if (!val.Has("integrity") || val["integrity"].Kind != JsonKind.Object) return false;
                JsonNode integ = val["integrity"];
                string alg = integ.GetString("algorithm", "");
                string hash = integ.GetString("hash", "");
                int blockSize = integ.GetInt("blockSize", 0);
                if (!string.Equals(alg, "SHA256", StringComparison.OrdinalIgnoreCase) || hash.Length != 64 || blockSize <= 0) return false;
                var blocks = new List<string>();
                if (integ.Has("blocks") && integ["blocks"].Kind == JsonKind.Array)
                {
                    foreach (var b in integ["blocks"].AsArray())
                    {
                        string bh = b.AsString("");
                        if (bh.Length != 64) return false;
                        blocks.Add(bh);
                    }
                }
                if (size > 0 && blocks.Count == 0) return false;
                entries.Add(new AsarFileEntry
                {
                    RelPath = rel,
                    Offset = offset,
                    Size = size,
                    ExpectedHash = hash,
                    BlockSize = blockSize,
                    Blocks = blocks
                });
                verifiedPaths.Add(rel);
            }
            return true;
        }

        private static bool VerifyStreamSliceHashes(FileStream fs, long dataOffset, AsarFileEntry entry, byte[] ioBuf, SHA256 fileSha, SHA256 blockSha)
        {
            long absStart = dataOffset + entry.Offset;
            if (absStart < dataOffset || absStart + entry.Size > fs.Length) return false;
            if (fs.Position != absStart) fs.Seek(absStart, SeekOrigin.Begin);
            fileSha.Initialize();
            long remaining = entry.Size;
            int blockIdx = 0;
            if (entry.Size == 0)
            {
                fileSha.TransformFinalBlock(new byte[0], 0, 0);
                string emptyHash = BitConverter.ToString(fileSha.Hash).Replace("-", "");
                return string.Equals(emptyHash, entry.ExpectedHash, StringComparison.OrdinalIgnoreCase);
            }
            while (remaining > 0)
            {
                if (blockIdx >= entry.Blocks.Count) return false;
                long blockRem = Math.Min(remaining, (long)entry.BlockSize);
                blockSha.Initialize();
                while (blockRem > 0)
                {
                    int want = (int)Math.Min(blockRem, (long)ioBuf.Length);
                    int got = fs.Read(ioBuf, 0, want);
                    if (got <= 0) return false;
                    fileSha.TransformBlock(ioBuf, 0, got, null, 0);
                    blockSha.TransformBlock(ioBuf, 0, got, null, 0);
                    blockRem -= got;
                    remaining -= got;
                }
                blockSha.TransformFinalBlock(new byte[0], 0, 0);
                string actualBlockHash = BitConverter.ToString(blockSha.Hash).Replace("-", "");
                if (!string.Equals(actualBlockHash, entry.Blocks[blockIdx], StringComparison.OrdinalIgnoreCase))
                    return false;
                blockIdx++;
            }
            if (blockIdx != entry.Blocks.Count) return false;
            fileSha.TransformFinalBlock(new byte[0], 0, 0);
            string actualFileHash = BitConverter.ToString(fileSha.Hash).Replace("-", "");
            return string.Equals(actualFileHash, entry.ExpectedHash, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool VerifyAsarHeaderAndPayload(string realAsarPath, string expectedHeaderSha, string[] requiredEntries)
        {
            if (string.IsNullOrWhiteSpace(realAsarPath) || string.IsNullOrWhiteSpace(expectedHeaderSha) || !File.Exists(realAsarPath))
                return false;
            try
            {
                using (var fs = new FileStream(realAsarPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    byte[] hdr = new byte[16];
                    if (fs.Read(hdr, 0, 16) != 16) return false;
                    uint headerPayloadSize = BitConverter.ToUInt32(hdr, 4);
                    uint jsonLen = BitConverter.ToUInt32(hdr, 12);
                    long dataOffset = 8L + (long)headerPayloadSize;
                    if (jsonLen == 0 || jsonLen > 64u * 1024u * 1024u || dataOffset < 16L + (long)jsonLen || dataOffset > fs.Length)
                        return false;
                    byte[] jsonBuf = new byte[jsonLen];
                    int read = 0;
                    while (read < (int)jsonLen)
                    {
                        int n = fs.Read(jsonBuf, read, (int)jsonLen - read);
                        if (n <= 0) return false;
                        read += n;
                    }
                    using (var hdrSha = SHA256.Create())
                    {
                        string actualHdr = BitConverter.ToString(hdrSha.ComputeHash(jsonBuf)).Replace("-", "");
                        if (!string.Equals(actualHdr, expectedHeaderSha, StringComparison.OrdinalIgnoreCase))
                            return false;
                    }
                    // Parse the cryptographically verified ASAR header JSON and verify every in-archive file's SHA-256 & block hashes!
                    JsonNode tree;
                    if (!JsonNode.TryParse(Encoding.UTF8.GetString(jsonBuf), out tree) || tree.Kind != JsonKind.Object)
                        return false;
                    var entries = new List<AsarFileEntry>();
                    var verifiedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (!CollectAsarEntries(tree, "", entries, verifiedPaths))
                        return false;
                    if (requiredEntries != null)
                    {
                        for (int i = 0; i < requiredEntries.Length; i++)
                        {
                            if (!verifiedPaths.Contains(requiredEntries[i])) return false;
                        }
                    }
                    entries.Sort((a, b) => a.Offset.CompareTo(b.Offset));
                    byte[] ioBuf = new byte[65536];
                    using (var fileSha = SHA256.Create())
                    using (var blockSha = SHA256.Create())
                    {
                        for (int i = 0; i < entries.Count; i++)
                        {
                            if (!VerifyStreamSliceHashes(fs, dataOffset, entries[i], ioBuf, fileSha, blockSha))
                                return false;
                        }
                    }
                    return true;
                }
            }
            catch { return false; }
        }

        private static readonly string[] RequiredDshAsarEntries = new[]
        {
            "dsh/node_modules/@deepseek-ai/dsh-desktop-host/lib/cli.js",
            "dsh/node_modules/@deepseek-ai/dsh-llm-deepseek/lib/index.js",
            "dsh/node_modules/yaml/dist/index.js"
        };

        public static bool VerifyDeepSeekAsarIntegrity(string realExePath, string realAsarPath, bool bypassCache = false)
        {
            if (string.IsNullOrWhiteSpace(realExePath) || string.IsNullOrWhiteSpace(realAsarPath)) return false;
            if (!File.Exists(realExePath) || !File.Exists(realAsarPath)) return false;
            string expectedHeaderSha = null;
            IntPtr hMod = IntPtr.Zero;
            try
            {
                // LOAD_LIBRARY_AS_DATAFILE (0x2) | LOAD_LIBRARY_AS_IMAGE_RESOURCE (0x20)
                hMod = LoadLibraryExW(realExePath, IntPtr.Zero, 0x00000002u | 0x00000020u);
                if (hMod == IntPtr.Zero) return false;
                IntPtr hRes = FindResourceW(hMod, "ElectronAsar", "INTEGRITY");
                if (hRes == IntPtr.Zero) return false;
                uint sz = SizeofResource(hMod, hRes);
                if (sz == 0 || sz > 1024 * 1024) return false;
                IntPtr hData = LoadResource(hMod, hRes);
                if (hData == IntPtr.Zero) return false;
                IntPtr ptr = LockResource(hData);
                if (ptr == IntPtr.Zero) return false;
                byte[] resBytes = new byte[sz];
                Marshal.Copy(ptr, resBytes, 0, (int)sz);
                JsonNode parsed;
                if (!JsonNode.TryParse(Encoding.UTF8.GetString(resBytes), out parsed) || parsed.Kind != JsonKind.Array) return false;
                foreach (var item in parsed.AsArray())
                {
                    string f = item.GetString("file", "");
                    string alg = item.GetString("alg", "");
                    string val = item.GetString("value", "");
                    if (string.Equals(f, @"resources\app.asar", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(alg, "SHA256", StringComparison.OrdinalIgnoreCase) &&
                        val.Length == 64)
                    {
                        expectedHeaderSha = val;
                        break;
                    }
                }
            }
            catch { return false; }
            finally { if (hMod != IntPtr.Zero) FreeLibrary(hMod); }

            if (string.IsNullOrEmpty(expectedHeaderSha)) return false;

            // Content-bound cache key using full ASAR SHA-256 + expectedHeaderSha so any 1-bit payload change misses immediately!
            string asarSha = Bridge.ComputeFileSha256(realAsarPath);
            if (string.IsNullOrEmpty(asarSha)) return false;
            string cacheKey = realAsarPath + "|" + expectedHeaderSha + "|" + asarSha;
            if (!bypassCache)
            {
                lock (_probeCacheLock)
                {
                    DshSigCacheEntry cached;
                    if (_dshAsarCache.TryGetValue(cacheKey, out cached) && DateTime.UtcNow < cached.ExpiresUtc)
                        return cached.Valid;
                }
            }

            bool ok = VerifyAsarHeaderAndPayload(realAsarPath, expectedHeaderSha, RequiredDshAsarEntries);
            if (ok)
            {
                // Verify ASAR file did not mutate while streaming its entries
                string postAsarSha = Bridge.ComputeFileSha256(realAsarPath);
                if (!string.Equals(asarSha, postAsarSha, StringComparison.OrdinalIgnoreCase)) ok = false;
            }
            lock (_probeCacheLock)
            {
                if (_dshAsarCache.Count > 16) _dshAsarCache.Clear();
                _dshAsarCache[cacheKey] = new DshSigCacheEntry
                {
                    Valid = ok,
                    ExpiresUtc = DateTime.UtcNow.AddSeconds(60),
                    ExeSha256 = asarSha
                };
            }
            return ok;
        }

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

        public static bool IsTestBackendDisabled(string backend)
        {
#if TESTBRIDGE
            if (string.IsNullOrEmpty(backend)) return false;
            if (string.Equals(Environment.GetEnvironmentVariable("BRIDGE_TEST_DISABLE_" + backend.ToUpperInvariant()), "1", StringComparison.Ordinal))
                return true;
            try
            {
                if (!string.IsNullOrEmpty(Bridge.Home) && File.Exists(Path.Combine(Bridge.Home, ".test-disable-" + backend.ToLowerInvariant())))
                    return true;
            }
            catch { }
            return false;
#else
            return false;
#endif
        }

        internal static string TryReadManifestHostRoot(string hostKey)
        {
            if (string.IsNullOrWhiteSpace(hostKey)) return "";
            try
            {
                string exeRaw = System.Reflection.Assembly.GetExecutingAssembly().Location;
                string exeReal = ResolveRealPath(exeRaw);
                string rootDir = BridgeRootDir;
                if (string.IsNullOrEmpty(rootDir) || !IsSafeLocalAbsolutePath(rootDir)) return "";
                string manifestPath = Path.Combine(rootDir, ".bridge-install-manifest.json");
                if (!File.Exists(manifestPath)) return "";
                if ((File.GetAttributes(rootDir) & FileAttributes.ReparsePoint) != 0) return "";
                if ((File.GetAttributes(manifestPath) & FileAttributes.ReparsePoint) != 0) return "";
                string realManifest;
                if (!TryResolveRealPathStrict(manifestPath, out realManifest) || !string.Equals(realManifest, manifestPath, StringComparison.OrdinalIgnoreCase))
                    return "";
                JsonNode manifest;
                if (!JsonNode.TryParse(File.ReadAllText(manifestPath, Encoding.UTF8), out manifest) || manifest.Kind != JsonKind.Object)
                    return "";
                if (!string.Equals(manifest.GetString("product", ""), "agy-codex-bridge", StringComparison.Ordinal))
                    return "";
                string manExe = manifest.GetString("exe_path", "");
                if (string.IsNullOrWhiteSpace(manExe) || !IsSafeLocalAbsolutePath(manExe)) return "";
                string manExeFull = Path.GetFullPath(manExe);
                if (!string.Equals(manExeFull, Path.GetFullPath(exeRaw), StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(ResolveRealPath(manExeFull), exeReal, StringComparison.OrdinalIgnoreCase))
                    return "";
                if (!manifest.Has("host_roots") || manifest["host_roots"].Kind != JsonKind.Object) return "";
                string val = manifest["host_roots"].GetString(hostKey, "").Trim();
                if (string.IsNullOrEmpty(val) || !IsSafeLocalAbsolutePath(val)) return "";
                string fullVal = Path.GetFullPath(val);
                if (Directory.Exists(fullVal))
                {
                    if ((File.GetAttributes(fullVal) & FileAttributes.ReparsePoint) != 0) return "";
                    string realVal;
                    if (!TryResolveRealPathStrict(fullVal, out realVal) || !string.Equals(realVal, fullVal, StringComparison.OrdinalIgnoreCase))
                        return "";
                    return realVal;
                }
                return fullVal;
            }
            catch { return ""; }
        }

        public static string ResolveAgyPluginDir()
        {
            // Discovery priority is independent of path usability. The legacy alias is isolated-only.
            string cfgPluginDir = Bridge.BootSettingString("agy_plugin_dir", "");
            if (!string.IsNullOrEmpty(cfgPluginDir) && IsSafeLocalAbsolutePath(cfgPluginDir))
                return Path.GetFullPath(cfgPluginDir);
            string envPluginDir = (Environment.GetEnvironmentVariable("BRIDGE_AGY_PLUGIN_DIR") ?? "").Trim();
            if (string.IsNullOrEmpty(envPluginDir) && !Bridge.Production)
                envPluginDir = (Environment.GetEnvironmentVariable("AGY_PLUGIN_DIR") ?? "").Trim();
            if (!string.IsNullOrEmpty(envPluginDir) && IsSafeLocalAbsolutePath(envPluginDir))
                return Path.GetFullPath(envPluginDir);
            string manifestDir = TryReadManifestHostRoot("antigravity");
            if (!string.IsNullOrEmpty(manifestDir))
                return manifestDir;
            string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(userHome, @".gemini\config\plugins\agy-codex-bridge");
        }

        public static string ResolveCodexHome()
        {
            // P1-R3-07: Unified precedence: settings.json > CODEX_HOME > manifest.host_roots.codex > default
            if (InvalidConfiguredCodexHome) return "";
            string cfgHome = Bridge.BootSettingString("codex_home", "");
            if (!string.IsNullOrEmpty(cfgHome))
            {
                string realCfg;
                if (Path.IsPathRooted(cfgHome) && Directory.Exists(cfgHome) && TryResolveRealPathStrict(cfgHome, out realCfg))
                    return realCfg;
                InvalidConfiguredCodexHome = true;
                return "";
            }
            string envHome = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (!string.IsNullOrWhiteSpace(envHome))
            {
                if (Directory.Exists(envHome)) return envHome;
                return envHome;
            }
            string manifestHome = TryReadManifestHostRoot("codex");
            if (!string.IsNullOrEmpty(manifestHome))
                return manifestHome;

            string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string defaultCodex = Path.Combine(userHome, ".codex");
            if (Directory.Exists(defaultCodex))
                return defaultCodex;

            return defaultCodex;
        }

        public static bool HasExplicitCodexHome()
        {
            return !string.IsNullOrWhiteSpace(Bridge.BootSettingString("codex_home", "")) ||
                   !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CODEX_HOME")) ||
                   !string.IsNullOrWhiteSpace(TryReadManifestHostRoot("codex"));
        }

        public static string ResolveDshHome()
        {
            // P1-R3-07: Unified precedence: settings.json > DSH_HOME > manifest.host_roots.dsh > default
            if (InvalidConfiguredDshHome) return "";
            string cfgHome = Bridge.BootSettingString("dsh_home", "");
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
            string manifestHome = TryReadManifestHostRoot("dsh");
            if (!string.IsNullOrEmpty(manifestHome))
                return manifestHome;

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
                            string[] subNames;
                            try { subNames = key.GetSubKeyNames(); } catch { continue; }
                            foreach (string subName in subNames)
                            {
                                try
                                {
                                    using (var sub = key.OpenSubKey(subName))
                                    {
                                        if (sub == null) continue;
                                        string dn = (sub.GetValue("DisplayName") as string) ?? "";
                                        if (dn.IndexOf("DeepSeek Harness", StringComparison.OrdinalIgnoreCase) < 0) continue;
                                        string loc = ((sub.GetValue("InstallLocation") as string) ?? "").Trim().Trim('"');
                                        if (!IsSafeLocalAbsolutePath(loc)) continue;
                                        string candidate = Path.GetFullPath(Path.Combine(loc, "DeepSeek Harness.exe"));
                                        if (IsSafeLocalAbsolutePath(candidate)) results.Add(candidate);
                                    }
                                }
                                catch { }
                            }
                        }
                    }
                    catch { }
                }
            }
            return results;
        }

        public static bool IsTrustedProductionDshPath(string fullPath, bool bypassCache = false)
        {
            if (!IsSafeLocalAbsolutePath(fullPath)) return false;
            string real;
            if (!TryResolveRealPathStrict(fullPath, out real)) return false;
            if (!string.Equals(real, fullPath, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(Path.GetFileName(real), "DeepSeek Harness.exe", StringComparison.OrdinalIgnoreCase)) return false;
            string asar = Path.Combine(Path.GetDirectoryName(real), @"resources\app.asar");
            string realAsar;
            if (!File.Exists(asar) || !TryResolveRealPathStrict(asar, out realAsar) || !string.Equals(realAsar, asar, StringComparison.OrdinalIgnoreCase))
                return false;

            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string configuredBin = Bridge.BootSettingString("dsh_bin", "");
            var standardExes = new List<string>
            {
                Path.Combine(localApp, @"Programs\DeepSeek Harness\DeepSeek Harness.exe"),
                Path.Combine(localApp, @"Programs\deepseek-harness\DeepSeek Harness.exe"),
                Path.Combine(progFiles, @"DeepSeek Harness\DeepSeek Harness.exe"),
                configuredBin
            };
            bool standardTrusted = false;
            for (int i = 0; i < standardExes.Count; i++)
            {
                if (!string.IsNullOrEmpty(standardExes[i]) && string.Equals(real, standardExes[i], StringComparison.OrdinalIgnoreCase))
                {
                    standardTrusted = true;
                    break;
                }
            }
            string expectedAsarSha = Bridge.BootSettingString("dsh_asar_sha256", "");
            if (!standardTrusted)
            {
                var regExes = EnumerateRegistryDshInstallExes();
                bool inReg = false;
                for (int i = 0; i < regExes.Count; i++)
                {
                    if (string.Equals(real, regExes[i], StringComparison.OrdinalIgnoreCase))
                    {
                        inReg = true;
                        break;
                    }
                }
                if (!inReg) return false;
                // Registry-discovered custom install locations MUST prove cryptographic integrity of BOTH:
                // 1) Executable via OS Authenticode (exact DeepSeek CN+O publisher) or explicit boot dsh_sha256, AND
                // 2) Accompanying resources\app.asar via the signed EXE's embedded ElectronAsar INTEGRITY PE resource or explicit boot dsh_asar_sha256.
                string pinnedSha = Bridge.BootSettingString("dsh_sha256", "");
                bool exePinnedMatch = !string.IsNullOrEmpty(pinnedSha) && string.Equals(Bridge.ComputeFileSha256(real), pinnedSha, StringComparison.OrdinalIgnoreCase);
                bool exeVerified = exePinnedMatch || VerifyDeepSeekAuthenticode(real, bypassCache);
                if (!exeVerified) return false;
                bool asarPinnedMatch = !string.IsNullOrEmpty(expectedAsarSha) && string.Equals(Bridge.ComputeFileSha256(realAsar), expectedAsarSha, StringComparison.OrdinalIgnoreCase);
                bool asarVerified = asarPinnedMatch || VerifyDeepSeekAsarIntegrity(real, realAsar, bypassCache);
                if (!asarVerified) return false;
            }
            if (!string.IsNullOrEmpty(expectedAsarSha) && !string.Equals(Bridge.ComputeFileSha256(realAsar), expectedAsarSha, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }

        public static string TryDiscoverRawDshBinary()
        {
            if (IsTestBackendDisabled("dsh") || InvalidConfiguredDshHome) return null;
            var rawCandidates = new List<string>();
            string cfg = Bridge.BootSettingString("dsh_bin", "");
            if (!string.IsNullOrWhiteSpace(cfg)) rawCandidates.Add(cfg);
            if (!Bridge.Production)
            {
                string envBin = Environment.GetEnvironmentVariable("DSH_BIN");
                if (!string.IsNullOrWhiteSpace(envBin)) rawCandidates.Add(envBin);
            }
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            rawCandidates.Add(Path.Combine(localAppData, @"Programs\DeepSeek Harness\DeepSeek Harness.exe"));
            rawCandidates.Add(Path.Combine(localAppData, @"Programs\deepseek-harness\DeepSeek Harness.exe"));
            rawCandidates.Add(Path.Combine(progFiles, @"DeepSeek Harness\DeepSeek Harness.exe"));
            rawCandidates.AddRange(EnumerateRegistryDshInstallExes());
            foreach (string c in rawCandidates)
            {
                try
                {
                    if (!IsSafeLocalAbsolutePath(c)) continue;
                    string full = Path.GetFullPath(c.Trim().Trim('"'));
                    if (string.Equals(Path.GetFileName(full), "DeepSeek Harness.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                        return full;
                }
                catch { }
            }
            return null;
        }

        private static string NormalizeDshCandidate(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return null;
            try
            {
                string trimmed = candidate.Trim().Trim('"');
                if (!IsSafeLocalAbsolutePath(trimmed)) return null;
                string full = Path.GetFullPath(trimmed);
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
                string expectedSha = Bridge.BootSettingString("dsh_sha256", "");
                if (!string.IsNullOrEmpty(expectedSha) && !string.Equals(Bridge.ComputeFileSha256(full), expectedSha, StringComparison.OrdinalIgnoreCase))
                    return null;
                return full;
            }
            catch { }
            return null;
        }

        public static string ResolveDshBinary()
        {
            if (IsTestBackendDisabled("dsh") || InvalidConfiguredDshHome) return null;
            string cfgBin = NormalizeDshCandidate(Bridge.BootSettingString("dsh_bin", ""));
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

            foreach (string regExe in EnumerateRegistryDshInstallExes())
            {
                string found = NormalizeDshCandidate(regExe);
                if (!string.IsNullOrEmpty(found))
                {
                    SaveCachedCodexPath(pathCacheFile, found);
                    return _cachedDshPath = found;
                }
            }

            return null;
        }

        public static string ResolveAgyBinary()
        {
            if (IsTestBackendDisabled("agy")) return null;
            string cfgBin = Bridge.BootSettingString("agy_bin", "");
            if (!string.IsNullOrWhiteSpace(cfgBin) && File.Exists(cfgBin))
                return ResolveRealPath(cfgBin);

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

        public static string ResolveCodexBinary(bool bypassNegativeCache = false)
        {
            if (IsTestBackendDisabled("codex") || InvalidConfiguredCodexHome) return null;
            string cfgBin = Bridge.BootSettingString("codex_bin", "");
            if (!string.IsNullOrWhiteSpace(cfgBin) && File.Exists(cfgBin))
                return ResolveRealPath(cfgBin);

            string portable = Path.Combine(BridgeRootDir, @"runtime\node_modules\@openai\codex\vendor\x86_64-pc-windows-msvc\bin\codex.exe");
            if (File.Exists(portable)) return portable;
            string envBin = Environment.GetEnvironmentVariable("CODEX_BIN");
            if (!string.IsNullOrWhiteSpace(envBin) && File.Exists(envBin))
                return envBin;

            if (!string.IsNullOrEmpty(_cachedCodexPath) && File.Exists(_cachedCodexPath))
                return _cachedCodexPath;

            if (!bypassNegativeCache)
            {
                lock (_probeCacheLock)
                {
                    if (DateTime.UtcNow < _codexMissUntilUtc) return null;
                }
            }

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

            lock (_codexProbeLock)
            {
                if (!string.IsNullOrEmpty(_cachedCodexPath) && File.Exists(_cachedCodexPath))
                    return _cachedCodexPath;
                if (!bypassNegativeCache)
                {
                    lock (_probeCacheLock)
                    {
                        if (DateTime.UtcNow < _codexMissUntilUtc) return null;
                    }
                }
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
                        var outTask = proc.StandardOutput.ReadToEndAsync();
                        var errTask = proc.StandardError.ReadToEndAsync();
                        if (!proc.WaitForExit(5000))
                        {
                            try { proc.Kill(); } catch { }
                        }
                        else if (Task.WaitAll(new Task[] { outTask, errTask }, 1000))
                        {
                            string loc = (outTask.Result ?? "").Trim();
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
                }
                catch { }

                lock (_probeCacheLock) { _codexMissUntilUtc = DateTime.UtcNow.AddSeconds(15); }
            }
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

        private static string ParseYamlScalarValue(string block, string key)
        {
            if (string.IsNullOrEmpty(block)) return "";
            var sq = System.Text.RegularExpressions.Regex.Match(block, @"(?m)^\s*" + key + @":\s*'((?:''|[^'])*)'");
            if (sq.Success) return sq.Groups[1].Value.Replace("''", "'");
            var dq = System.Text.RegularExpressions.Regex.Match(block, @"(?m)^\s*" + key + @":\s*""((?:\\.|[^""])*)""");
            if (dq.Success) return dq.Groups[1].Value.Replace(@"\\", @"\").Replace(@"\""", "\"");
            var pl = System.Text.RegularExpressions.Regex.Match(block, @"(?m)^\s*" + key + @":\s*([^#\r\n]+)");
            return pl.Success ? pl.Groups[1].Value.Trim() : "";
        }

        public static JsonNode BuildSelectionPolicy()
        {
            return JsonNode.Obj()
                .Set("two_step_selection", true)
                .Set("step1", "select_model_from_target_backend_visible_list")
                .Set("step2", "select_effort_from_selected_model_supported_efforts_only_skip_if_fixed")
                .Set("effort_order", "strict_low_to_high_no_reorder")
                .Set("recommended_inline_only", true)
                .Set("forbid_silent_model_or_effort_change", true)
                .Set("skip_uninstalled_backends", true);
        }

        private static void UpdateTomlMultilineFlags(string line, ref bool inTripleDouble, ref bool inTripleSingle)
        {
            // P1-R5-02: Character-level TOML lexer distinguishing '...' literals (e.g. note = '"""'), "..." strings, escapes, comments, and multiline strings.
            int len = line.Length;
            int i = 0;
            bool inDq = false;
            bool inSq = false;
            while (i < len)
            {
                if (inTripleDouble)
                {
                    if (line[i] == '\\') { i += 2; continue; }
                    if (i + 2 < len && line[i] == '"' && line[i + 1] == '"' && line[i + 2] == '"')
                    {
                        inTripleDouble = false;
                        i += 3;
                        continue;
                    }
                    i++;
                    continue;
                }
                if (inTripleSingle)
                {
                    if (i + 2 < len && line[i] == '\'' && line[i + 1] == '\'' && line[i + 2] == '\'')
                    {
                        inTripleSingle = false;
                        i += 3;
                        continue;
                    }
                    i++;
                    continue;
                }
                if (inDq)
                {
                    if (line[i] == '\\') { i += 2; continue; }
                    if (line[i] == '"') { inDq = false; }
                    i++;
                    continue;
                }
                if (inSq)
                {
                    if (line[i] == '\'') { inSq = false; }
                    i++;
                    continue;
                }
                char ch = line[i];
                if (ch == '#') break;
                if (i + 2 < len && ch == '"' && line[i + 1] == '"' && line[i + 2] == '"')
                {
                    inTripleDouble = true;
                    i += 3;
                    continue;
                }
                if (i + 2 < len && ch == '\'' && line[i + 1] == '\'' && line[i + 2] == '\'')
                {
                    inTripleSingle = true;
                    i += 3;
                    continue;
                }
                if (ch == '"') { inDq = true; i++; continue; }
                if (ch == '\'') { inSq = true; i++; continue; }
                i++;
            }
        }

        private static bool TryUnescapeTomlBasicString(string raw, bool multiline, out string decoded)
        {
            decoded = "";
            var sb = new StringBuilder(raw.Length);
            int i = 0, len = raw.Length;
            while (i < len)
            {
                char ch = raw[i];
                if (ch != '\\')
                {
                    sb.Append(ch);
                    i++;
                    continue;
                }
                i++;
                if (i >= len) return false;
                char esc = raw[i];
                if (multiline && (esc == ' ' || esc == '\t' || esc == '\r' || esc == '\n'))
                {
                    int j = i;
                    while (j < len && (raw[j] == ' ' || raw[j] == '\t')) j++;
                    if (j >= len || (raw[j] != '\n' && raw[j] != '\r')) return false;
                    while (j < len && (raw[j] == ' ' || raw[j] == '\t' || raw[j] == '\r' || raw[j] == '\n')) j++;
                    i = j;
                    continue;
                }
                switch (esc)
                {
                    case '"': sb.Append('"'); i++; break;
                    case '\\': sb.Append('\\'); i++; break;
                    case 'b': sb.Append('\b'); i++; break;
                    case 'f': sb.Append('\f'); i++; break;
                    case 'n': sb.Append('\n'); i++; break;
                    case 'r': sb.Append('\r'); i++; break;
                    case 't': sb.Append('\t'); i++; break;
                    case 'u':
                        if (i + 5 > len) return false;
                        int u16;
                        if (!int.TryParse(raw.Substring(i + 1, 4), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out u16)) return false;
                        sb.Append((char)u16);
                        i += 5;
                        break;
                    case 'U':
                        if (i + 9 > len) return false;
                        int u32;
                        if (!int.TryParse(raw.Substring(i + 1, 8), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out u32) || u32 < 0 || u32 > 0x10FFFF) return false;
                        sb.Append(char.ConvertFromUtf32(u32));
                        i += 9;
                        break;
                    default:
                        return false;
                }
            }
            decoded = sb.ToString();
            return true;
        }

        private static bool TryParseTomlKeySegments(string rawKey, out List<string> segments)
        {
            // P1-R6-01: Preserve exact TOML key segment boundaries so ["mcp_servers.agy_codex_bridge"] (1 segment)
            // is NEVER conflated with [mcp_servers.agy_codex_bridge] / [mcp_servers."agy_codex_bridge"] (2 segments).
            segments = new List<string>();
            if (string.IsNullOrWhiteSpace(rawKey)) return false;
            int i = 0, len = rawKey.Length;
            while (true)
            {
                while (i < len && (rawKey[i] == ' ' || rawKey[i] == '\t')) i++;
                if (i >= len) return false;
                if (rawKey[i] == '"')
                {
                    i++;
                    int start = i;
                    bool closed = false;
                    while (i < len)
                    {
                        if (rawKey[i] == '\\') { i += 2; continue; }
                        if (rawKey[i] == '"') { closed = true; break; }
                        i++;
                    }
                    if (!closed) return false;
                    string decoded;
                    if (!TryUnescapeTomlBasicString(rawKey.Substring(start, i - start), false, out decoded)) return false;
                    segments.Add(decoded);
                    i++;
                }
                else if (rawKey[i] == '\'')
                {
                    i++;
                    int start = i;
                    while (i < len && rawKey[i] != '\'') i++;
                    if (i >= len) return false;
                    segments.Add(rawKey.Substring(start, i - start));
                    i++;
                }
                else
                {
                    int start = i;
                    while (i < len && (char.IsLetterOrDigit(rawKey[i]) || rawKey[i] == '_' || rawKey[i] == '-')) i++;
                    if (i == start) return false;
                    segments.Add(rawKey.Substring(start, i - start));
                }
                while (i < len && (rawKey[i] == ' ' || rawKey[i] == '\t')) i++;
                if (i >= len) return segments.Count > 0;
                if (rawKey[i] != '.') return false;
                i++;
            }
        }

        private static bool IsTomlKeyPath(string rawKey, params string[] expected)
        {
            List<string> segs;
            if (!TryParseTomlKeySegments(rawKey, out segs) || segs.Count != expected.Length) return false;
            for (int i = 0; i < expected.Length; i++)
                if (!string.Equals(segs[i], expected[i], StringComparison.Ordinal)) return false;
            return true;
        }

        private static bool TryParseTomlKeyValue(string line, out List<string> keySegments, out string rawValue)
        {
            keySegments = null;
            rawValue = "";
            if (string.IsNullOrWhiteSpace(line)) return false;
            bool inDq = false, inSq = false, esc = false;
            int eqIdx = -1;
            for (int i = 0; i < line.Length; i++)
            {
                char ch = line[i];
                if (esc) { esc = false; continue; }
                if (inDq) { if (ch == '\\') esc = true; else if (ch == '"') inDq = false; continue; }
                if (inSq) { if (ch == '\'') inSq = false; continue; }
                if (ch == '#') break;
                if (ch == '"') { inDq = true; continue; }
                if (ch == '\'') { inSq = true; continue; }
                if (ch == '=') { eqIdx = i; break; }
            }
            if (eqIdx <= 0) return false;
            if (!TryParseTomlKeySegments(line.Substring(0, eqIdx).Trim(), out keySegments)) return false;
            rawValue = line.Substring(eqIdx + 1);
            return true;
        }

        private static bool IsTomlTrailingCommentOrEmpty(string s)
        {
            string t = (s ?? "").Trim();
            return t.Length == 0 || t[0] == '#';
        }

        private static bool TryParseTomlStringValue(List<string> lines, int startIdx, string rawValue, out string decoded, out int endIdx)
        {
            decoded = "";
            endIdx = startIdx;
            string v = (rawValue ?? "").TrimStart(' ', '\t');
            if (v.Length == 0) return false;
            if (v.StartsWith("\"\"\"", StringComparison.Ordinal))
            {
                var sb = new StringBuilder();
                string rest = v.Substring(3);
                bool needNewline = false;
                for (int idx = startIdx; idx < lines.Count; idx++)
                {
                    string chunk = idx == startIdx ? rest : lines[idx];
                    if (idx == startIdx && chunk.Length == 0) continue;
                    if (needNewline) sb.Append('\n');
                    int pos = 0;
                    while (pos < chunk.Length)
                    {
                        if (chunk[pos] == '\\')
                        {
                            if (pos + 1 < chunk.Length) { sb.Append(chunk[pos]); sb.Append(chunk[pos + 1]); pos += 2; }
                            else { sb.Append(chunk[pos]); pos++; }
                            continue;
                        }
                        if (chunk[pos] == '"')
                        {
                            int qRun = 0;
                            while (pos + qRun < chunk.Length && chunk[pos + qRun] == '"') qRun++;
                            if (qRun >= 3 && qRun <= 5)
                            {
                                sb.Append('"', qRun - 3);
                                string trailing = chunk.Substring(pos + qRun);
                                if (!IsTomlTrailingCommentOrEmpty(trailing)) return false;
                                endIdx = idx;
                                return TryUnescapeTomlBasicString(sb.ToString(), true, out decoded);
                            }
                            sb.Append('"', qRun);
                            pos += qRun;
                            continue;
                        }
                        sb.Append(chunk[pos]);
                        pos++;
                    }
                    needNewline = true;
                }
                return false;
            }
            if (v.StartsWith("'''", StringComparison.Ordinal))
            {
                var sb = new StringBuilder();
                string rest = v.Substring(3);
                bool needNewline = false;
                for (int idx = startIdx; idx < lines.Count; idx++)
                {
                    string chunk = idx == startIdx ? rest : lines[idx];
                    if (idx == startIdx && chunk.Length == 0) continue;
                    if (needNewline) sb.Append('\n');
                    int pos = 0;
                    while (pos < chunk.Length)
                    {
                        if (chunk[pos] == '\'')
                        {
                            int qRun = 0;
                            while (pos + qRun < chunk.Length && chunk[pos + qRun] == '\'') qRun++;
                            if (qRun >= 3 && qRun <= 5)
                            {
                                sb.Append('\'', qRun - 3);
                                string trailing = chunk.Substring(pos + qRun);
                                if (!IsTomlTrailingCommentOrEmpty(trailing)) return false;
                                endIdx = idx;
                                decoded = sb.ToString();
                                return true;
                            }
                            sb.Append('\'', qRun);
                            pos += qRun;
                            continue;
                        }
                        sb.Append(chunk[pos]);
                        pos++;
                    }
                    needNewline = true;
                }
                return false;
            }
            if (v[0] == '"')
            {
                int i = 1;
                while (i < v.Length)
                {
                    if (v[i] == '\\') { i += 2; continue; }
                    if (v[i] == '"')
                    {
                        if (!IsTomlTrailingCommentOrEmpty(v.Substring(i + 1))) return false;
                        return TryUnescapeTomlBasicString(v.Substring(1, i - 1), false, out decoded);
                    }
                    i++;
                }
                return false;
            }
            if (v[0] == '\'')
            {
                int close = v.IndexOf('\'', 1);
                if (close < 0 || !IsTomlTrailingCommentOrEmpty(v.Substring(close + 1))) return false;
                decoded = v.Substring(1, close - 1);
                return true;
            }
            return false;
        }

        private static bool TryParseTomlSingleMcpArgs(List<string> lines, int startIdx, string rawValue, out bool isSingleMcp, out int endIdx)
        {
            isSingleMcp = false;
            endIdx = startIdx;
            string v = (rawValue ?? "").TrimStart(' ', '\t');
            if (!v.StartsWith("[", StringComparison.Ordinal)) return false;
            int depth = 0;
            bool inDq = false, inSq = false, esc = false;
            var buf = new StringBuilder();
            bool closed = false;
            for (int idx = startIdx; idx < lines.Count && !closed; idx++)
            {
                string chunk = idx == startIdx ? v : lines[idx];
                if (idx > startIdx) buf.Append('\n');
                for (int ci = 0; ci < chunk.Length; ci++)
                {
                    char ch = chunk[ci];
                    if (esc) { buf.Append(ch); esc = false; continue; }
                    if (inDq) { buf.Append(ch); if (ch == '\\') esc = true; else if (ch == '"') inDq = false; continue; }
                    if (inSq) { buf.Append(ch); if (ch == '\'') inSq = false; continue; }
                    if (ch == '#') break;
                    if (ch == '"') { inDq = true; buf.Append(ch); continue; }
                    if (ch == '\'') { inSq = true; buf.Append(ch); continue; }
                    if (ch == '[') { depth++; if (depth > 1) buf.Append(ch); continue; }
                    if (ch == ']')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            if (!IsTomlTrailingCommentOrEmpty(chunk.Substring(ci + 1))) return false;
                            endIdx = idx;
                            closed = true;
                            break;
                        }
                        buf.Append(ch);
                        continue;
                    }
                    buf.Append(ch);
                }
            }
            if (!closed) return false;
            string inner = buf.ToString();
            var items = new List<string>();
            int p = 0;
            while (p < inner.Length)
            {
                while (p < inner.Length && (inner[p] == ' ' || inner[p] == '\t' || inner[p] == '\r' || inner[p] == '\n')) p++;
                if (p >= inner.Length) break;
                if (inner[p] == '"')
                {
                    p++;
                    int st = p;
                    bool ok = false;
                    while (p < inner.Length) { if (inner[p] == '\\') { p += 2; continue; } if (inner[p] == '"') { ok = true; break; } p++; }
                    if (!ok) return false;
                    string dec;
                    if (!TryUnescapeTomlBasicString(inner.Substring(st, p - st), false, out dec)) return false;
                    items.Add(dec);
                    p++;
                }
                else if (inner[p] == '\'')
                {
                    p++;
                    int st = p;
                    while (p < inner.Length && inner[p] != '\'') p++;
                    if (p >= inner.Length) return false;
                    items.Add(inner.Substring(st, p - st));
                    p++;
                }
                else return false;
                while (p < inner.Length && (inner[p] == ' ' || inner[p] == '\t' || inner[p] == '\r' || inner[p] == '\n')) p++;
                if (p < inner.Length)
                {
                    if (inner[p] != ',') return false;
                    p++;
                }
            }
            isSingleMcp = items.Count == 1 && string.Equals(items[0], "mcp", StringComparison.Ordinal);
            return true;
        }

        private static bool TryParseTomlTableHeader(string line, out string headerName, out bool isArrayTable)
        {
            headerName = "";
            isArrayTable = false;
            string t = line.TrimStart();
            if (string.IsNullOrEmpty(t) || t[0] != '[') return false;
            int pos = 1;
            if (t.Length > 1 && t[1] == '[') { isArrayTable = true; pos = 2; }
            bool inDq = false, inSq = false, esc = false;
            int closeIdx = -1;
            for (int i = pos; i < t.Length; i++)
            {
                char ch = t[i];
                if (esc) { esc = false; continue; }
                if (inDq) { if (ch == '\\') esc = true; else if (ch == '"') inDq = false; continue; }
                if (inSq) { if (ch == '\'') inSq = false; continue; }
                if (ch == '"') { inDq = true; continue; }
                if (ch == '\'') { inSq = true; continue; }
                if (ch == '#') return false;
                if (ch == ']')
                {
                    if (isArrayTable)
                    {
                        if (i + 1 < t.Length && t[i + 1] == ']') { closeIdx = i; break; }
                        return false;
                    }
                    closeIdx = i;
                    break;
                }
            }
            if (closeIdx < pos) return false;
            string after = t.Substring(closeIdx + (isArrayTable ? 2 : 1)).Trim();
            if (!string.IsNullOrEmpty(after) && !after.StartsWith("#", StringComparison.Ordinal)) return false;
            headerName = t.Substring(pos, closeIdx - pos).Trim();
            return !string.IsNullOrEmpty(headerName);
        }

        private static List<List<string>> ExtractTomlSectionLines(string raw, string[] targetSegments, out bool hasUnclosedMultiline, out bool hasConflictingInlineDef)
        {
            var result = new List<List<string>>();
            hasUnclosedMultiline = false;
            hasConflictingInlineDef = false;
            string[] lines = raw.Replace("\r\n", "\n").Split('\n');
            bool inDq3 = false, inSq3 = false;
            List<string> current = null;
            List<string> curHeaderSegs = new List<string>();
            bool curIsArray = false;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (!inDq3 && !inSq3)
                {
                    string hName; bool isArr;
                    if (TryParseTomlTableHeader(line, out hName, out isArr))
                    {
                        if (current != null) { result.Add(current); current = null; }
                        curIsArray = isArr;
                        List<string> parsedSegs;
                        curHeaderSegs = TryParseTomlKeySegments(hName, out parsedSegs) ? parsedSegs : new List<string>();
                        if (!isArr && IsTomlKeyPath(hName, targetSegments))
                            current = new List<string>();
                        continue;
                    }
                    if (current == null && !curIsArray)
                    {
                        List<string> kvSegs; string kvVal;
                        if (TryParseTomlKeyValue(line, out kvSegs, out kvVal))
                        {
                            // A value assigned to the parent itself also seals its entire inline table.
                            if (curHeaderSegs.Count == 0 && kvSegs.Count > 0)
                            {
                                bool prefMatch = true;
                                for (int k = 0; k < Math.Min(kvSegs.Count, targetSegments.Length); k++)
                                    if (!string.Equals(kvSegs[k], targetSegments[k], StringComparison.Ordinal)) { prefMatch = false; break; }
                                if (prefMatch) hasConflictingInlineDef = true;
                            }
                            else if (curHeaderSegs.Count == 1 && targetSegments.Length == 2 &&
                                     string.Equals(curHeaderSegs[0], targetSegments[0], StringComparison.Ordinal) &&
                                     kvSegs.Count >= 1 && string.Equals(kvSegs[0], targetSegments[1], StringComparison.Ordinal))
                            {
                                hasConflictingInlineDef = true;
                            }
                        }
                    }
                }
                if (current != null) current.Add(line);
                UpdateTomlMultilineFlags(line, ref inDq3, ref inSq3);
            }
            if (current != null) result.Add(current);
            hasUnclosedMultiline = inDq3 || inSq3;
            return result;
        }

        private static string ParseYamlSingleLineScalar(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string t = raw.Trim();
            if (t.StartsWith("'", StringComparison.Ordinal))
            {
                var m = System.Text.RegularExpressions.Regex.Match(t, @"^'((?:''|[^'])*)'\s*(?:#.*)?$");
                return m.Success ? m.Groups[1].Value.Replace("''", "'") : "";
            }
            if (t.StartsWith("\"", StringComparison.Ordinal))
            {
                var m = System.Text.RegularExpressions.Regex.Match(t, @"^""((?:\\.|[^""\\])*)""\s*(?:#.*)?$");
                return m.Success ? m.Groups[1].Value.Replace(@"\\", @"\").Replace(@"\""", "\"") : "";
            }
            int hash = t.IndexOf('#');
            if (hash == 0) return "";
            if (hash > 0 && (t[hash - 1] == ' ' || t[hash - 1] == '\t')) t = t.Substring(0, hash);
            return t.Trim();
        }

        private static int CountYamlIndent(string line)
        {
            int n = 0;
            while (n < line.Length && (line[n] == ' ' || line[n] == '\t')) n++;
            return n;
        }

        private static bool TryParseYamlKeyLine(string line, int expectedIndent, out string key, out string rawVal)
        {
            key = "";
            rawVal = "";
            int ind = CountYamlIndent(line);
            if (ind != expectedIndent) return false;
            string rest = line.Substring(ind);
            if (string.IsNullOrEmpty(rest) || rest[0] == '#' || rest[0] == '-') return false;
            var m = System.Text.RegularExpressions.Regex.Match(rest, @"^([A-Za-z0-9_-]+)\s*:(.*)$");
            if (!m.Success) return false;
            key = m.Groups[1].Value;
            rawVal = m.Groups[2].Value;
            return true;
        }

        private static bool ParseStrictDshConfigBlock(List<string> cfgLines, out string serverName, out string transport, out string command, out bool argsOk, out bool cfgDisabled, out bool hasInvalid)
        {
            // P1-R6-03: Parse ONLY direct children of the exact `config:` mapping block (ignoring sibling or nested sub-objects like metadata).
            serverName = "";
            transport = "";
            command = "";
            argsOk = false;
            cfgDisabled = false;
            hasInvalid = false;
            int cfgKeyIndent = -1;
            for (int i = 0; i < cfgLines.Count; i++)
            {
                string tr = cfgLines[i].Trim();
                if (tr.Length == 0 || tr[0] == '#') continue;
                cfgKeyIndent = CountYamlIndent(cfgLines[i]);
                break;
            }
            if (cfgKeyIndent < 0) return false;
            int srvCount = 0, trCount = 0, cmdCount = 0, argsCount = 0;
            for (int i = 0; i < cfgLines.Count; i++)
            {
                string line = cfgLines[i];
                string tr = line.Trim();
                if (tr.Length == 0 || tr[0] == '#') continue;
                int ind = CountYamlIndent(line);
                if (ind < cfgKeyIndent) { hasInvalid = true; return false; }
                if (ind > cfgKeyIndent) continue; // Nested child of an already-skipped key
                string k, rv;
                if (!TryParseYamlKeyLine(line, cfgKeyIndent, out k, out rv)) { hasInvalid = true; return false; }
                string rvTrim = rv.Trim();
                bool emptyVal = rvTrim.Length == 0 || rvTrim[0] == '#';
                if (string.Equals(k, "serverName", StringComparison.Ordinal))
                {
                    srvCount++;
                    if (srvCount > 1 || emptyVal) hasInvalid = true;
                    serverName = ParseYamlSingleLineScalar(rv);
                }
                else if (string.Equals(k, "transport", StringComparison.Ordinal))
                {
                    trCount++;
                    if (trCount > 1 || emptyVal) hasInvalid = true;
                    transport = ParseYamlSingleLineScalar(rv);
                }
                else if (string.Equals(k, "command", StringComparison.Ordinal))
                {
                    cmdCount++;
                    if (cmdCount > 1 || emptyVal) hasInvalid = true;
                    command = ParseYamlSingleLineScalar(rv);
                }
                else if (string.Equals(k, "disabled", StringComparison.Ordinal))
                {
                    if (string.Equals(ParseYamlSingleLineScalar(rv), "true", StringComparison.OrdinalIgnoreCase)) cfgDisabled = true;
                }
                else if (string.Equals(k, "enabled", StringComparison.Ordinal))
                {
                    if (string.Equals(ParseYamlSingleLineScalar(rv), "false", StringComparison.OrdinalIgnoreCase)) cfgDisabled = true;
                }
                else if (string.Equals(k, "args", StringComparison.Ordinal))
                {
                    argsCount++;
                    if (argsCount > 1) { hasInvalid = true; argsOk = false; }
                    else if (!emptyVal)
                    {
                        var inlineM = System.Text.RegularExpressions.Regex.Match(rvTrim, @"^\[([^\]]*)\]\s*(?:#.*)?$");
                        if (inlineM.Success)
                        {
                            string inner = inlineM.Groups[1].Value.Trim();
                            argsOk = System.Text.RegularExpressions.Regex.IsMatch(inner, @"^(['""]?)mcp\1$", System.Text.RegularExpressions.RegexOptions.None);
                        }
                        else argsOk = false;
                    }
                    else
                    {
                        var items = new List<string>();
                        bool badSeq = false;
                        int j = i + 1;
                        for (; j < cfgLines.Count; j++)
                        {
                            string l = cfgLines[j];
                            string ltr = l.Trim();
                            if (ltr.Length == 0 || ltr[0] == '#') continue;
                            int lind = CountYamlIndent(l);
                            if (lind < cfgKeyIndent) break;
                            if (lind == cfgKeyIndent && !ltr.StartsWith("-", StringComparison.Ordinal)) break;
                            var im = System.Text.RegularExpressions.Regex.Match(ltr, @"^-\s+(.+)$");
                            if (!im.Success) { badSeq = true; break; }
                            items.Add(ParseYamlSingleLineScalar(im.Groups[1].Value));
                        }
                        i = j - 1;
                        argsOk = !badSeq && items.Count == 1 && string.Equals(items[0], "mcp", StringComparison.Ordinal);
                    }
                }
                else if (emptyVal)
                {
                    // Skip nested sub-block of unrelated key (e.g. config.env or config.metadata)
                    int j = i + 1;
                    while (j < cfgLines.Count)
                    {
                        string ltr = cfgLines[j].Trim();
                        if (ltr.Length > 0 && ltr[0] != '#' && CountYamlIndent(cfgLines[j]) <= cfgKeyIndent) break;
                        j++;
                    }
                    i = j - 1;
                }
            }
            return !hasInvalid;
        }

        private sealed class DshParsedEntry
        {
            public string PluginName = "";
            public string ServerName = "";
            public string Transport = "";
            public string Command = "";
            public bool ArgsOk;
            public bool Disabled;
            public bool HasConfig;
            public bool Invalid;
        }

        private static DshParsedEntry ParseStrictDshPatchItem(List<string> itemLines, int dashIndent, bool parentDisabled)
        {
            var res = new DshParsedEntry { Disabled = parentDisabled };
            if (itemLines.Count == 0) { res.Invalid = true; return res; }
            // Determine item mapping key indent from line 0 (`<spaces>- <key>: ...`)
            string first = itemLines[0];
            int dashIdx = first.IndexOf('-');
            if (dashIdx < 0) { res.Invalid = true; return res; }
            int afterDash = dashIdx + 1;
            while (afterDash < first.Length && (first[afterDash] == ' ' || first[afterDash] == '\t')) afterDash++;
            int itemKeyIndent = afterDash;
            // Rewrite line 0 virtually to align with itemKeyIndent for uniform parsing
            var normLines = new List<string>(itemLines.Count);
            if (afterDash < first.Length)
                normLines.Add(new string(' ', itemKeyIndent) + first.Substring(afterDash));
            for (int i = 1; i < itemLines.Count; i++)
            {
                if (afterDash >= first.Length && itemKeyIndent == afterDash)
                {
                    string tr = itemLines[i].Trim();
                    if (tr.Length > 0 && tr[0] != '#') itemKeyIndent = CountYamlIndent(itemLines[i]);
                }
                normLines.Add(itemLines[i]);
            }
            if (itemKeyIndent <= dashIndent) { res.Invalid = true; return res; }

            int nameCount = 0, configCount = 0;
            for (int i = 0; i < normLines.Count; i++)
            {
                string line = normLines[i];
                string tr = line.Trim();
                if (tr.Length == 0 || tr[0] == '#') continue;
                int ind = CountYamlIndent(line);
                if (ind < itemKeyIndent) break;
                if (ind > itemKeyIndent) continue; // Nested child of skipped sibling key
                string k, rv;
                if (!TryParseYamlKeyLine(line, itemKeyIndent, out k, out rv)) { res.Invalid = true; continue; }
                string rvTrim = rv.Trim();
                bool emptyVal = rvTrim.Length == 0 || rvTrim[0] == '#';
                if (string.Equals(k, "name", StringComparison.Ordinal))
                {
                    nameCount++;
                    if (nameCount > 1 || emptyVal) res.Invalid = true;
                    res.PluginName = ParseYamlSingleLineScalar(rv);
                }
                else if (string.Equals(k, "disabled", StringComparison.Ordinal))
                {
                    if (string.Equals(ParseYamlSingleLineScalar(rv), "true", StringComparison.OrdinalIgnoreCase)) res.Disabled = true;
                }
                else if (string.Equals(k, "enabled", StringComparison.Ordinal))
                {
                    if (string.Equals(ParseYamlSingleLineScalar(rv), "false", StringComparison.OrdinalIgnoreCase)) res.Disabled = true;
                }
                else if (string.Equals(k, "config", StringComparison.Ordinal))
                {
                    configCount++;
                    if (configCount > 1 || !emptyVal) { res.Invalid = true; continue; }
                    res.HasConfig = true;
                    var cfgBlock = new List<string>();
                    int j = i + 1;
                    while (j < normLines.Count)
                    {
                        string ltr = normLines[j].Trim();
                        if (ltr.Length > 0 && ltr[0] != '#' && CountYamlIndent(normLines[j]) <= itemKeyIndent) break;
                        cfgBlock.Add(normLines[j]);
                        j++;
                    }
                    i = j - 1;
                    bool cfgDis, cfgInv;
                    ParseStrictDshConfigBlock(cfgBlock, out res.ServerName, out res.Transport, out res.Command, out res.ArgsOk, out cfgDis, out cfgInv);
                    if (cfgDis) res.Disabled = true;
                    if (cfgInv) res.Invalid = true;
                }
                else if (emptyVal)
                {
                    // Explicitly skip sibling sub-blocks such as `metadata:` so their children NEVER spoof config/name fields!
                    int j = i + 1;
                    while (j < normLines.Count)
                    {
                        string ltr = normLines[j].Trim();
                        if (ltr.Length > 0 && ltr[0] != '#' && CountYamlIndent(normLines[j]) <= itemKeyIndent) break;
                        j++;
                    }
                    i = j - 1;
                }
            }
            return res;
        }

        private static void AddDshSequenceItem(List<DshParsedEntry> entries, string[] lines, int first, int end, bool disabled)
        {
            if (!Regex.IsMatch(lines[first], @"^ *- +id: *(?:mcp-agy-codex-bridge|'mcp-agy-codex-bridge'|""mcp-agy-codex-bridge"") *(?:#.*)?$")) return;
            entries.Add(ParseStrictDshPatchItem(new List<string>(new ArraySegment<string>(lines, first, end - first)),
                CountYamlIndent(lines[first]), disabled));
        }

        // Accept only a direct insert: key of the document mapping or a root sequence item.
        // Determine its sequence depth from the first child, never from the candidate id.
        private static void AddDshInsertItems(List<DshParsedEntry> entries, string[] lines, int first, int end, bool sequence)
        {
            int keyIndent = CountYamlIndent(lines[first]);
            if (sequence) keyIndent += Regex.Match(lines[first].TrimStart(), @"^- +").Length;
            int insert = -1, stop = end;
            bool disabled = false;
            for (int i = first; i < end; i++)
            {
                string key = lines[i].Trim();
                if (i == first && sequence) key = key.Substring(1).TrimStart();
                else if (CountYamlIndent(lines[i]) != keyIndent || key.StartsWith("- ")) continue;
                if (insert >= 0 && stop == end) stop = i;
                if (Regex.IsMatch(key, @"^(?:disabled:\s*true|enabled:\s*false)\s*(?:#.*)?$", RegexOptions.IgnoreCase)) disabled = true;
                if (Regex.IsMatch(key, @"^insert: *(?:#.*)?$"))
                {
                    if (insert >= 0) return;
                    insert = i;
                }
            }
            if (insert < 0 || insert + 1 >= stop) return;
            int depth = CountYamlIndent(lines[insert + 1]);
            if (depth < keyIndent) return;
            var local = new List<DshParsedEntry>();
            for (int i = insert + 1; i < stop;)
            {
                if (CountYamlIndent(lines[i]) != depth || !lines[i].TrimStart().StartsWith("- ")) return;
                int j = i + 1;
                while (j < stop && CountYamlIndent(lines[j]) > depth) j++;
                AddDshSequenceItem(local, lines, i, j, disabled);
                i = j;
            }
            entries.AddRange(local);
        }

        private static List<DshParsedEntry> ExtractStrictDshPatchEntries(string patchRaw)
        {
            var entries = new List<DshParsedEntry>();
            var content = new List<string>();
            bool ended = false;
            foreach (string line in patchRaw.Replace("\r\n", "\n").Split('\n'))
            {
                string text = line.Trim();
                if (text.Length == 0 || text.StartsWith("#")) continue;
                if (ended || Regex.IsMatch(line, @"^ *\t")) return entries;
                if (text == "---" && content.Count == 0) continue;
                if (text == "...") { ended = true; continue; }
                content.Add(line);
            }
            if (content.Count == 0) return entries;
            string[] lines = content.ToArray();
            int root = CountYamlIndent(lines[0]);
            if (!lines[0].TrimStart().StartsWith("- "))
            {
                AddDshInsertItems(entries, lines, 0, lines.Length, false);
                return entries;
            }
            for (int i = 0; i < lines.Length;)
            {
                if (CountYamlIndent(lines[i]) != root || !lines[i].TrimStart().StartsWith("- "))
                    return new List<DshParsedEntry>();
                int j = i + 1;
                while (j < lines.Length && CountYamlIndent(lines[j]) > root) j++;
                AddDshSequenceItem(entries, lines, i, j, false);
                AddDshInsertItems(entries, lines, i, j, true);
                i = j;
            }
            return entries;
        }

        public static JsonNode InspectHostSyncStatus(string preAgyBin = null, string preCodexBin = null, string preDshBin = null)
        {
            string currentExe = "";
            try { currentExe = ResolveRealPath(System.Reflection.Assembly.GetExecutingAssembly().Location); } catch { }
            var outOfSync = JsonNode.Arr();
            var unknownHosts = JsonNode.Arr();

            // 1. Antigravity plugin status
            var agyNode = JsonNode.Obj();
            try
            {
                string agyBin = preAgyBin ?? ResolveAgyBinary();
                string pluginDir = ResolveAgyPluginDir();
                string mcpFile = Path.Combine(pluginDir, "mcp_config.json");
                string metaFile = Path.Combine(pluginDir, "plugin.json");
                bool detected = !string.IsNullOrEmpty(agyBin);
                string cmd = "";
                string pver = "";
                bool argsOk = false;
                if (File.Exists(mcpFile))
                {
                    JsonNode mcp;
                    if (JsonNode.TryParse(File.ReadAllText(mcpFile, Encoding.UTF8), out mcp) && mcp.Has("mcpServers") && mcp["mcpServers"].Has("agy-codex-bridge"))
                    {
                        var srv = mcp["mcpServers"]["agy-codex-bridge"];
                        cmd = srv.GetString("command", "");
                        if (srv.Has("args") && srv["args"].Kind == JsonKind.Array)
                        {
                            var arr = srv["args"].AsArray();
                            argsOk = arr.Count == 1 && string.Equals(arr[0].AsString(""), "mcp", StringComparison.OrdinalIgnoreCase);
                        }
                    }
                }
                if (File.Exists(metaFile))
                {
                    JsonNode meta;
                    if (JsonNode.TryParse(File.ReadAllText(metaFile, Encoding.UTF8), out meta))
                        pver = meta.GetString("version", "");
                }
                bool registered = !string.IsNullOrEmpty(cmd);
                bool matches = registered && argsOk && !string.IsNullOrEmpty(currentExe) && string.Equals(ResolveRealPath(cmd), currentExe, StringComparison.OrdinalIgnoreCase);
                string status = !detected ? "not_detected" : (matches ? "synced" : "drifted");
                agyNode.Set("status", status).Set("host_detected", detected).Set("plugin_dir", pluginDir).Set("registered", registered).Set("command", cmd).Set("args_ok", argsOk).Set("plugin_version", pver).Set("matches_current_executable", matches);
                if (detected && !matches) outOfSync.Add(JsonNode.Str("antigravity"));
            }
            catch (Exception ex)
            {
                agyNode.Set("status", "unknown").Set("error", ex.Message);
                unknownHosts.Add(JsonNode.Str("antigravity"));
            }

            // 2. Codex MCP status
            var codexNode = JsonNode.Obj();
            try
            {
                string codexBin = preCodexBin ?? ResolveCodexBinary();
                string codexHome = ResolveCodexHome();
                string tomlFile = !string.IsNullOrEmpty(codexHome) ? Path.Combine(codexHome, "config.toml") : "";
                bool detected = !string.IsNullOrEmpty(codexBin);
                string cmd = "";
                bool enabled = true;
                bool argsOk = false;
                bool dupSec = false;
                bool tomlInvalid = false;
                if (!string.IsNullOrEmpty(tomlFile) && File.Exists(tomlFile))
                {
                    string raw = File.ReadAllText(tomlFile, Encoding.UTF8);
                    // P1-R6-01 & P1-R6-02: Segment-aware TOML parser (never conflating ["mcp_servers.agy_codex_bridge"] with [mcp_servers.agy_codex_bridge])
                    // supporting quoted fields ("command"/"args"/"enabled"), multiline command strings, and rejecting duplicate keys/sections.
                    bool hasUnclosed, hasConflictInline;
                    var secs = ExtractTomlSectionLines(raw, new[] { "mcp_servers", "agy_codex_bridge" }, out hasUnclosed, out hasConflictInline);
                    if (secs.Count > 1 || hasConflictInline) dupSec = true;
                    if (hasUnclosed) tomlInvalid = true;
                    if (secs.Count == 1 && !dupSec && !tomlInvalid)
                    {
                        var secLines = secs[0];
                        bool inDq3 = false, inSq3 = false;
                        int cmdCount = 0, argsCount = 0, enCount = 0;
                        for (int si = 0; si < secLines.Count; si++)
                        {
                            string sl = secLines[si];
                            if (!inDq3 && !inSq3)
                            {
                                List<string> kSegs; string rawVal;
                                if (TryParseTomlKeyValue(sl, out kSegs, out rawVal) && kSegs.Count == 1)
                                {
                                    string k0 = kSegs[0];
                                    if (string.Equals(k0, "command", StringComparison.Ordinal))
                                    {
                                        cmdCount++;
                                        string parsedCmd; int endIdx;
                                        if (TryParseTomlStringValue(secLines, si, rawVal, out parsedCmd, out endIdx))
                                        {
                                            cmd = parsedCmd;
                                            si = endIdx;
                                            continue;
                                        }
                                        tomlInvalid = true;
                                    }
                                    else if (string.Equals(k0, "args", StringComparison.Ordinal))
                                    {
                                        argsCount++;
                                        bool okArgs; int endIdx;
                                        if (TryParseTomlSingleMcpArgs(secLines, si, rawVal, out okArgs, out endIdx))
                                        {
                                            argsOk = okArgs;
                                            si = endIdx;
                                            continue;
                                        }
                                        tomlInvalid = true;
                                    }
                                    else if (string.Equals(k0, "enabled", StringComparison.Ordinal))
                                    {
                                        enCount++;
                                        string tv = rawVal.Trim();
                                        int hashIdx = tv.IndexOf('#');
                                        if (hashIdx >= 0) tv = tv.Substring(0, hashIdx).Trim();
                                        if (string.Equals(tv, "false", StringComparison.Ordinal)) enabled = false;
                                        else if (!string.Equals(tv, "true", StringComparison.Ordinal)) tomlInvalid = true;
                                    }
                                }
                            }
                            UpdateTomlMultilineFlags(sl, ref inDq3, ref inSq3);
                        }
                        if (cmdCount > 1 || argsCount > 1 || enCount > 1 || inDq3 || inSq3) tomlInvalid = true;
                    }
                }
                bool registered = !string.IsNullOrEmpty(cmd);
                bool matches = registered && enabled && argsOk && !dupSec && !tomlInvalid && !string.IsNullOrEmpty(currentExe) && string.Equals(ResolveRealPath(cmd), currentExe, StringComparison.OrdinalIgnoreCase);
                string status = !detected ? "not_detected" : ((dupSec || tomlInvalid) ? "drifted" : (matches ? "synced" : "drifted"));
                codexNode.Set("status", status).Set("host_detected", detected).Set("registered", registered).Set("enabled", enabled).Set("args_ok", argsOk).Set("duplicate_section", dupSec).Set("command", cmd).Set("matches_current_executable", matches);
                if (detected && !matches) outOfSync.Add(JsonNode.Str("codex"));
            }
            catch (Exception ex)
            {
                codexNode.Set("status", "unknown").Set("error", ex.Message);
                unknownHosts.Add(JsonNode.Str("codex"));
            }

            // 3. DeepSeek Harness status (supports either Cordis bundle dsh-agy-codex-bridge OR cordis.patch.yml MCP row)
            var dshNode = JsonNode.Obj();
            try
            {
                string dshBin = preDshBin ?? ResolveDshBinary();
                string dshHome = ResolveDshHome();
                bool detected = !string.IsNullOrEmpty(dshBin);
                string mode = "not-registered";
                string cmd = "";
                string bundleVer = "";
                bool enabled = true;
                bool argsOk = true;
                bool duplicateReg = false;
                bool yamlAmbiguous = false;
                if (!string.IsNullOrEmpty(dshHome))
                {
                    string patchFile = Path.Combine(dshHome, @"profiles\desktop\cordis.patch.yml");
                    string patchRaw = File.Exists(patchFile) ? File.ReadAllText(patchFile, Encoding.UTF8) : "";
                    string profPkg = Path.Combine(dshHome, @"profiles\desktop\package.json");
                    if (File.Exists(profPkg))
                    {
                        JsonNode pj;
                        if (JsonNode.TryParse(File.ReadAllText(profPkg, Encoding.UTF8), out pj) && pj.Has("dsh") && pj["dsh"].Has("profile") && pj["dsh"]["profile"].Has("bundles"))
                        {
                            foreach (var b in pj["dsh"]["profile"]["bundles"].AsArray())
                            {
                                if (string.Equals(b.AsString(""), "dsh-agy-codex-bridge", StringComparison.OrdinalIgnoreCase))
                                {
                                    mode = "plugin-bundle";
                                    if (pj.Has("dependencies")) bundleVer = pj["dependencies"].GetString("dsh-agy-codex-bridge", "");
                                    if (!string.IsNullOrEmpty(patchRaw))
                                    {
                                        var cfgMatch = System.Text.RegularExpressions.Regex.Match(patchRaw, @"(?ms)name:\s*['""]?dsh-agy-codex-bridge['""]?.*?(?=^\s*-\s+id:|\z)");
                                        if (cfgMatch.Success)
                                        {
                                            if (System.Text.RegularExpressions.Regex.IsMatch(cfgMatch.Value, @"(?m)^\s*(?:disabled:\s*true|enabled:\s*false)\b"))
                                                enabled = false;
                                            string cfgCmd = ParseYamlScalarValue(cfgMatch.Value, "bridgeExePath");
                                            if (!string.IsNullOrWhiteSpace(cfgCmd)) cmd = cfgCmd;
                                        }
                                    }
                                    if (string.IsNullOrEmpty(cmd))
                                    {
                                        string bundleExe = Path.Combine(dshHome, @"profiles\desktop\node_modules\dsh-agy-codex-bridge\bin\agy-codex-bridge.exe");
                                        if (File.Exists(bundleExe)) cmd = ResolveRealPath(bundleExe);
                                    }
                                    break;
                                }
                            }
                        }
                    }
                    if (!string.IsNullOrEmpty(patchRaw))
                    {
                        var parsedEntries = ExtractStrictDshPatchEntries(patchRaw);
                        var serverNameHits = System.Text.RegularExpressions.Regex.Matches(patchRaw, @"(?m)^\s*(?:serverName|name):\s*['""]?agy_codex_bridge['""]?\s*(?:#.*)?$");
                        if (parsedEntries.Count > 1 || serverNameHits.Count > Math.Max(1, parsedEntries.Count))
                            duplicateReg = true;
                        if (parsedEntries.Count >= 1)
                        {
                            var entry = parsedEntries[0];
                            if (mode == "plugin-bundle")
                            {
                                if (!entry.Disabled) duplicateReg = true;
                            }
                            else
                            {
                                bool pluginOk = string.Equals(entry.PluginName, "@deepseek-ai/dsh-mcp-manager/server", StringComparison.Ordinal);
                                bool transportOk = string.Equals(entry.Transport, "stdio", StringComparison.Ordinal);
                                bool srvNameOk = string.Equals(entry.ServerName, "agy_codex_bridge", StringComparison.Ordinal);
                                if (!string.IsNullOrEmpty(entry.Command)) { cmd = entry.Command; mode = "mcp-config"; }
                                else yamlAmbiguous = true;
                                if (entry.Disabled) enabled = false;
                                argsOk = !entry.Invalid && entry.HasConfig && pluginOk && transportOk && srvNameOk && entry.ArgsOk;
                            }
                        }
                    }
                }
                bool registered = mode != "not-registered";
                bool matches = registered && enabled && argsOk && !duplicateReg && !yamlAmbiguous && !string.IsNullOrEmpty(currentExe) && !string.IsNullOrEmpty(cmd) && string.Equals(ResolveRealPath(cmd), currentExe, StringComparison.OrdinalIgnoreCase);
                string status = !detected ? "not_detected" : (yamlAmbiguous ? "unknown" : (matches ? "synced" : "drifted"));
                dshNode.Set("status", status).Set("host_detected", detected).Set("registered", registered).Set("enabled", enabled).Set("args_ok", argsOk).Set("duplicate_registration", duplicateReg).Set("mode", mode).Set("command", cmd).Set("bundle_version", bundleVer).Set("matches_current_executable", matches);
                if (detected && yamlAmbiguous) unknownHosts.Add(JsonNode.Str("dsh"));
                else if (detected && !matches) outOfSync.Add(JsonNode.Str("dsh"));
            }
            catch (Exception ex)
            {
                dshNode.Set("status", "unknown").Set("error", ex.Message);
                unknownHosts.Add(JsonNode.Str("dsh"));
            }

            return JsonNode.Obj()
                .Set("current_executable", currentExe)
                .Set("current_version", Bridge.Version)
                .Set("all_detected_hosts_synced", outOfSync.AsArray().Count == 0 && unknownHosts.AsArray().Count == 0)
                .Set("out_of_sync_hosts", outOfSync)
                .Set("unknown_hosts", unknownHosts)
                .Set("antigravity", agyNode)
                .Set("codex", codexNode)
                .Set("dsh", dshNode);
        }

        public static JsonNode BuildDoctorReport(bool forceRefresh = false)
        {
            JsonNode hiddenCodex;
            return BuildDoctorReport(forceRefresh, out hiddenCodex, null);
        }

        public static JsonNode BuildDoctorReport(bool forceRefresh, out JsonNode hiddenCodexModels, Func<bool> shouldWriteCache = null)
        {
#if TESTBRIDGE
            string fixBin = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixture.exe");
            string agyBin = IsTestBackendDisabled("agy") ? null : fixBin;
            string codexBin = IsTestBackendDisabled("codex") ? null : fixBin;
            string dshBin = IsTestBackendDisabled("dsh") ? null : fixBin;
            var agyReport = ModelCatalog.ReadAgy(forceRefresh, shouldWriteCache).Report(agyBin, true);
            var codexCat = ModelCatalog.ReadCodex();
            var codexReport = codexCat.Report(codexBin, false).Set("codex_home", ResolveCodexHome());
            hiddenCodexModels = codexCat.HiddenModels;
            var dshReport = ModelCatalog.ReadDsh(forceRefresh, shouldWriteCache).Report(dshBin, false).Set("dsh_home", ResolveDshHome()).Set("discovered", !string.IsNullOrEmpty(dshBin)).Set("trusted", !string.IsNullOrEmpty(dshBin));
#else
            string agyBin = Bridge.IsCatalogShuttingDown() ? null : ResolveAgyBinary();
            string codexBin = Bridge.IsCatalogShuttingDown() ? null : ResolveCodexBinary(forceRefresh);
            string rawDshBin = Bridge.IsCatalogShuttingDown() ? null : TryDiscoverRawDshBinary();
            string dshBin = Bridge.IsCatalogShuttingDown() ? null : ResolveDshBinary();
            var agyReport = (Bridge.IsCatalogShuttingDown() ? new ModelCatalog() : ModelCatalog.ReadAgy(forceRefresh, shouldWriteCache)).Report(agyBin, true);
            var codexCat = Bridge.IsCatalogShuttingDown() ? new ModelCatalog() : ModelCatalog.ReadCodex();
            var codexReport = codexCat.Report(codexBin, false)
                .Set("codex_home", ResolveCodexHome());
            hiddenCodexModels = codexCat.HiddenModels;
            bool dshDiscovered = !string.IsNullOrEmpty(rawDshBin) || !string.IsNullOrEmpty(dshBin);
            bool dshTrusted = !string.IsNullOrEmpty(dshBin) && (!Bridge.Production || IsTrustedProductionDshPath(dshBin));
            var dshReport = (Bridge.IsCatalogShuttingDown() ? new ModelCatalog() : ModelCatalog.ReadDsh(forceRefresh, shouldWriteCache)).Report(dshTrusted ? dshBin : null, false)
                .Set("dsh_home", ResolveDshHome())
                .Set("discovered", dshDiscovered)
                .Set("trusted", dshTrusted);
            if (dshDiscovered && !dshTrusted)
                dshReport.Set("trust_rejected_reason", "DSH binary failed production trust, Authenticode publisher, or ASAR integrity check");
#endif
            var availList = new List<string>();
            var unavailList = new List<string>();
            if (agyReport.GetBool("installed")) availList.Add("agy"); else unavailList.Add("agy");
            if (codexReport.GetBool("installed")) availList.Add("codex"); else unavailList.Add("codex");
            if (dshReport.GetBool("installed")) availList.Add("dsh"); else unavailList.Add("dsh");

            var availJson = JsonNode.Arr();
            foreach (var b in availList) availJson.Add(JsonNode.Str(b));
            var unavailJson = JsonNode.Arr();
            foreach (var b in unavailList) unavailJson.Add(JsonNode.Str(b));
            var bridgesJson = JsonNode.Arr();
            for (int i = 0; i < availList.Count; i++)
                for (int j = i + 1; j < availList.Count; j++)
                    bridgesJson.Add(JsonNode.Str(availList[i] + "<->" + availList[j]));

            return JsonNode.Obj()
                .Set("bridge_version", Bridge.Version)
                .Set("bridge_root", BridgeRootDir)
                .Set("available_backends", availJson)
                .Set("unavailable_backends", unavailJson)
                .Set("active_bridges", bridgesJson)
                .Set("selection_policy", BuildSelectionPolicy())
                .Set("catalog_cache", ModelCatalog.ReadCacheStatsReport())
                .Set("agy", agyReport)
                .Set("codex", codexReport)
                .Set("dsh", dshReport);
        }
    }
}
