using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AgyCodexBridge
{
    internal sealed class ModelCatalog
    {
        public const int DefaultCacheTtlSeconds = 600;
        private const int DshCacheSchemaVersion = 2;
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly string[] AgyEffortOrder = { "none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra" };
        private static readonly string[] CodexEffortOrder = { "none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra", "persistent" };
        private static readonly string[] DshEffortOrder = { "off", "low", "medium", "high", "max" };
        private static readonly string[] DefaultDshEfforts = { "off", "low", "high", "max" };
        private readonly JsonNode models = JsonNode.Arr();
        private readonly JsonNode hiddenModels = JsonNode.Arr();
        private readonly Dictionary<string, List<string>> levels = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> agyTierLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> fixedEffortModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string source = "unavailable";
        private DateTime? observed;
        private double? cacheAgeSeconds;
        private string note;

        public JsonNode HiddenModels { get { return hiddenModels; } }

        private sealed class EffortMeta
        {
            public string Id;
            public string Label;
            public string Description;
        }

        private sealed class CodexCacheItem
        {
            public string Id;
            public string Name;
            public string DefaultEffort;
            public bool Hidden;
            public List<EffortMeta> Efforts;
        }

        public static int GetCacheTtlSeconds()
        {
            string raw = Environment.GetEnvironmentVariable("AGY_BRIDGE_MODEL_CACHE_TTL_SEC");
            int v;
            if (!string.IsNullOrWhiteSpace(raw) && int.TryParse(raw.Trim(), out v) && v >= 0)
            {
                return v;
            }
            return Bridge.Setting("catalog_ttl_seconds", DefaultCacheTtlSeconds);
        }

        private static string GetStatsFilePath()
        {
            return Path.Combine(BinaryLocator.CacheDir, "catalog-stats.json");
        }

        private static void UpdateStats(int addHit, int addMiss, int addSkipped, int addStaleFallback)
        {
            try
            {
                string statsPath = GetStatsFilePath();
                long hits = 0;
                long misses = 0;
                long skipped = 0;
                long stale = 0;

                if (File.Exists(statsPath))
                {
                    using (var fs = new FileStream(statsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                    {
                        JsonNode existing;
                        if (JsonNode.TryParse(sr.ReadToEnd(), out existing) && existing.Kind == JsonKind.Object)
                        {
                            hits = (long)existing.GetInt("hits", 0);
                            misses = (long)existing.GetInt("misses", 0);
                            skipped = (long)existing.GetInt("skipped_agy_probes", 0);
                            stale = (long)existing.GetInt("stale_fallbacks", 0);
                        }
                    }
                }

                hits += addHit;
                misses += addMiss;
                skipped += addSkipped;
                stale += addStaleFallback;

                var updated = BuildStatsObject(hits, misses, skipped, stale);
                string temp = statsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temp, updated.ToJson(true), Utf8NoBom);
                    if (File.Exists(statsPath)) File.Replace(temp, statsPath, null);
                    else File.Move(temp, statsPath);
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                }
            }
            catch
            {
                // 统计写入异常绝不影响主调用
            }
        }

        public static void RecordSkippedAgyProbe()
        {
            UpdateStats(0, 0, 1, 0);
        }

        public static JsonNode ReadCacheStatsReport()
        {
            long hits = 0;
            long misses = 0;
            long skipped = 0;
            long stale = 0;
            try
            {
                string statsPath = GetStatsFilePath();
                if (File.Exists(statsPath))
                {
                    using (var fs = new FileStream(statsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                    {
                        JsonNode existing;
                        if (JsonNode.TryParse(sr.ReadToEnd(), out existing) && existing.Kind == JsonKind.Object)
                        {
                            hits = (long)existing.GetInt("hits", 0);
                            misses = (long)existing.GetInt("misses", 0);
                            skipped = (long)existing.GetInt("skipped_agy_probes", 0);
                            stale = (long)existing.GetInt("stale_fallbacks", 0);
                        }
                    }
                }
            }
            catch { }

            return BuildStatsObject(hits, misses, skipped, stale);
        }

        private static JsonNode BuildStatsObject(long hits, long misses, long skipped, long stale)
        {
            long agyTotal = hits + misses;
            long effectiveHits = hits;
            long effectiveTotal = effectiveHits + misses;

            string hitRate = effectiveTotal > 0
                ? ((effectiveHits * 100.0 / effectiveTotal).ToString("F1", CultureInfo.InvariantCulture) + "%")
                : "n/a";
            string agyTtlHitRate = agyTotal > 0
                ? ((hits * 100.0 / agyTotal).ToString("F1", CultureInfo.InvariantCulture) + "%")
                : "n/a";

            return JsonNode.Obj()
                .Set("ttl_seconds", GetCacheTtlSeconds())
                .Set("cache_hit_rate", hitRate)
                .Set("agy_ttl_hit_rate", agyTtlHitRate)
                .Set("hits", hits)
                .Set("misses", misses)
                .Set("skipped_agy_probes", skipped)
                .Set("stale_fallbacks", stale);
        }

        private static int EffortRank(string effort, string[] canonicalOrder)
        {
            if (string.IsNullOrEmpty(effort) || canonicalOrder == null) return int.MaxValue;
            for (int i = 0; i < canonicalOrder.Length; i++)
            {
                if (string.Equals(canonicalOrder[i], effort, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return canonicalOrder.Length;
        }

        private static List<string> SortEffortIds(IEnumerable<string> raw, string[] canonicalOrder)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var indexed = new List<Tuple<string, int, int>>();
            int idx = 0;
            foreach (string item in raw)
            {
                string clean = (item ?? "").Trim().ToLowerInvariant();
                if (clean.Length == 0 || !seen.Add(clean)) continue;
                indexed.Add(Tuple.Create(clean, EffortRank(clean, canonicalOrder), idx++));
            }
            indexed.Sort(delegate(Tuple<string, int, int> a, Tuple<string, int, int> b)
            {
                int cmp = a.Item2.CompareTo(b.Item2);
                return cmp != 0 ? cmp : a.Item3.CompareTo(b.Item3);
            });
            return indexed.Select(x => x.Item1).ToList();
        }

        private static List<EffortMeta> SortEffortMetas(IEnumerable<EffortMeta> raw, string[] canonicalOrder)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var indexed = new List<Tuple<EffortMeta, int, int>>();
            int idx = 0;
            foreach (EffortMeta item in raw)
            {
                if (item == null) continue;
                string clean = (item.Id ?? "").Trim().ToLowerInvariant();
                if (clean.Length == 0 || !seen.Add(clean)) continue;
                indexed.Add(Tuple.Create(new EffortMeta
                {
                    Id = clean,
                    Label = string.IsNullOrWhiteSpace(item.Label) ? clean : item.Label.Trim(),
                    Description = (item.Description ?? "").Trim()
                }, EffortRank(clean, canonicalOrder), idx++));
            }
            indexed.Sort(delegate(Tuple<EffortMeta, int, int> a, Tuple<EffortMeta, int, int> b)
            {
                int cmp = a.Item2.CompareTo(b.Item2);
                return cmp != 0 ? cmp : a.Item3.CompareTo(b.Item3);
            });
            return indexed.Select(x => x.Item1).ToList();
        }

        private static string TitleFallback(string effort)
        {
            if (string.IsNullOrEmpty(effort)) return "";
            if (effort.Length == 1) return effort.ToUpperInvariant();
            return char.ToUpperInvariant(effort[0]) + effort.Substring(1);
        }

        private static string CodexNativeLabel(string effort)
        {
            switch ((effort ?? "").Trim().ToLowerInvariant())
            {
                case "none": return "None";
                case "minimal": return "Minimal";
                case "low": return "Light";
                case "medium": return "Medium";
                case "high": return "High";
                case "xhigh": return "Extra High";
                case "max": return "Max";
                case "ultra": return "Ultra";
                case "persistent": return "Persistent";
                default: return TitleFallback(effort);
            }
        }

        private static string AgyNativeLabel(string effort)
        {
            switch ((effort ?? "").Trim().ToLowerInvariant())
            {
                case "none": return "None";
                case "minimal": return "Minimal";
                case "low": return "Low";
                case "medium": return "Medium";
                case "high": return "High";
                case "xhigh": return "XHigh";
                case "max": return "Max";
                case "ultra": return "Ultra";
                default: return TitleFallback(effort);
            }
        }

        private static string DshNativeLabel(string effort)
        {
            switch ((effort ?? "").Trim().ToLowerInvariant())
            {
                case "off": return "Off";
                case "low": return "Low";
                case "medium": return "Medium";
                case "high": return "High";
                case "max": return "Max";
                default: return TitleFallback(effort);
            }
        }

        private static string ExtractParenLabel(string displayName)
        {
            if (string.IsNullOrWhiteSpace(displayName)) return null;
            int open = displayName.LastIndexOf(" (", StringComparison.Ordinal);
            if (open > 0 && displayName.EndsWith(")", StringComparison.Ordinal))
            {
                string inner = displayName.Substring(open + 2, displayName.Length - open - 3).Trim();
                if (inner.Length > 0) return inner;
            }
            return null;
        }

        private static string ModelTier(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            string best = null;
            for (int i = 0; i < AgyEffortOrder.Length; i++)
            {
                string tier = AgyEffortOrder[i];
                if (id.EndsWith("-" + tier, StringComparison.OrdinalIgnoreCase))
                {
                    if (best == null || tier.Length > best.Length) best = tier;
                }
            }
            return best;
        }

        public static bool HasEmbeddedTier(string id)
        {
            return ModelTier(id) != null;
        }

        private static JsonNode BuildEffortOptions(List<EffortMeta> metas, string defaultEffort)
        {
            var arr = JsonNode.Arr();
            for (int i = 0; i < metas.Count; i++)
            {
                var meta = metas[i];
                var item = JsonNode.Obj()
                    .Set("id", meta.Id)
                    .Set("label", meta.Label);
                if (!string.IsNullOrEmpty(meta.Description))
                    item.Set("description", meta.Description);
                if (!string.IsNullOrEmpty(defaultEffort))
                    item.Set("is_default", string.Equals(meta.Id, defaultEffort, StringComparison.OrdinalIgnoreCase));
                arr.Add(item);
            }
            return arr;
        }

        private void Add(string id, string name, List<string> efforts, bool isFixedEffort = false, List<EffortMeta> effortMetas = null, string defaultEffort = null, bool hidden = false)
        {
            if (string.IsNullOrWhiteSpace(id) || !Ids.Add(id)) return;
            var model = JsonNode.Obj().Set("id", id).Set("display_name", name);
            if (isFixedEffort)
            {
                fixedEffortModels.Add(id);
                model.Set("effort_configurable", false)
                    .Set("supported_efforts", JsonNode.Arr("default"));
                levels[id] = new List<string> { "default" };
            }
            else if (efforts.Count > 0)
            {
                model.Set("effort_configurable", true);
                var array = JsonNode.Arr();
                foreach (string effort in efforts) array.Add(effort);
                model.Set("supported_efforts", array);
                if (!string.IsNullOrWhiteSpace(defaultEffort) && efforts.Contains(defaultEffort, StringComparer.OrdinalIgnoreCase))
                    model.Set("default_effort", defaultEffort.Trim().ToLowerInvariant());
                if (effortMetas != null && effortMetas.Count > 0)
                    model.Set("effort_options", BuildEffortOptions(effortMetas, model.GetString("default_effort", "")));
                levels[id] = efforts;
            }
            else
            {
                model.Set("effort_support", "unknown");
                levels[id] = efforts;
            }
            if (hidden)
            {
                model.Set("hidden", true);
                hiddenModels.Add(model);
            }
            else
            {
                models.Add(model);
            }
        }

        public JsonNode Report(string binary, bool includeFamilies = false)
        {
            var report = JsonNode.Obj()
                .Set("installed", !string.IsNullOrEmpty(binary))
                .Set("binary_path", binary ?? "")
                .Set("models_source", source);
            if (cacheAgeSeconds.HasValue)
            {
                report.Set("cache_age_seconds", Math.Round(cacheAgeSeconds.Value, 1));
            }
            if (includeFamilies)
            {
                report.Set("model_families", BuildFamilies());
                report.Set("models", BuildSortedAgyModels());
            }
            else
            {
                report.Set("models", models);
            }
            if (hiddenModels.AsArray().Count > 0)
            {
                report.Set("hidden_models_count", hiddenModels.AsArray().Count);
            }
            if (observed.HasValue) report.Set("models_as_of_utc", observed.Value.ToString("o"));
            if (note != null) report.Set("catalog_note", note);
            return report;
        }

        private JsonNode BuildSortedAgyModels()
        {
            var famOrder = new List<string>();
            var famItems = new Dictionary<string, List<Tuple<JsonNode, int, int>>>(StringComparer.OrdinalIgnoreCase);
            int seq = 0;
            foreach (var item in models.AsArray())
            {
                string id = item.GetString("id", "");
                string tier = ModelTier(id);
                string famId = tier != null ? id.Substring(0, id.Length - tier.Length - 1) : id;
                if (!famItems.ContainsKey(famId))
                {
                    famOrder.Add(famId);
                    famItems[famId] = new List<Tuple<JsonNode, int, int>>();
                }
                int rank = tier != null ? EffortRank(tier, AgyEffortOrder) : -1;
                famItems[famId].Add(Tuple.Create(item, rank, seq++));
            }
            var sorted = JsonNode.Arr();
            foreach (string fid in famOrder)
            {
                var group = famItems[fid];
                group.Sort(delegate(Tuple<JsonNode, int, int> a, Tuple<JsonNode, int, int> b)
                {
                    int cmp = a.Item2.CompareTo(b.Item2);
                    return cmp != 0 ? cmp : a.Item3.CompareTo(b.Item3);
                });
                foreach (var entry in group) sorted.Add(entry.Item1);
            }
            return sorted;
        }

        private JsonNode BuildFamilies()
        {
            var famOrder = new List<string>();
            var famEfforts = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var famNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in models.AsArray())
            {
                string id = item.GetString("id", "");
                string dn = item.GetString("display_name", id);
                string tier = ModelTier(id);
                string famId = tier != null ? id.Substring(0, id.Length - tier.Length - 1) : id;
                int paren = dn.LastIndexOf(" (", StringComparison.Ordinal);
                string famName = (tier != null && paren > 0) ? dn.Substring(0, paren) : dn;

                if (!famEfforts.ContainsKey(famId))
                {
                    famOrder.Add(famId);
                    famEfforts[famId] = new List<string>();
                    famNames[famId] = famName;
                }
                if (tier != null && !famEfforts[famId].Contains(tier, StringComparer.OrdinalIgnoreCase))
                {
                    famEfforts[famId].Add(tier);
                }
            }

            var arr = JsonNode.Arr();
            foreach (string fid in famOrder)
            {
                var obj = JsonNode.Obj().Set("id", fid).Set("display_name", famNames[fid]);
                List<string> effs = SortEffortIds(famEfforts[fid], AgyEffortOrder);
                if (effs.Count > 0)
                {
                    obj.Set("effort_configurable", true);
                    var ea = JsonNode.Arr();
                    var metas = new List<EffortMeta>();
                    foreach (string k in effs)
                    {
                        ea.Add(k);
                        string lbl;
                        if (!agyTierLabels.TryGetValue(fid + "-" + k, out lbl) || string.IsNullOrWhiteSpace(lbl))
                            lbl = AgyNativeLabel(k);
                        metas.Add(new EffortMeta { Id = k, Label = lbl, Description = "" });
                    }
                    obj.Set("supported_efforts", ea);
                    obj.Set("effort_options", BuildEffortOptions(metas, ""));
                }
                else
                {
                    obj.Set("effort_configurable", false);
                    obj.Set("supported_efforts", JsonNode.Arr("default"));
                }
                arr.Add(obj);
            }
            return arr;
        }

        private List<string> ObservedAgyEffortsForFamily(string baseFamily)
        {
            var found = new List<string>();
            string prefix = baseFamily + "-";
            foreach (string id in Ids)
            {
                if (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    string suffix = id.Substring(prefix.Length).ToLowerInvariant();
                    if (Array.IndexOf(AgyEffortOrder, suffix) >= 0 && !found.Contains(suffix, StringComparer.OrdinalIgnoreCase))
                        found.Add(suffix);
                }
            }
            return SortEffortIds(found, AgyEffortOrder);
        }

        public bool IsEffortRequired(string model, BackendKind backend)
        {
            if (string.IsNullOrWhiteSpace(model)) return true;
            string m = model.Trim();
            if (backend == BackendKind.Agy)
            {
                if (fixedEffortModels.Contains(m)) return false;
                if (Ids.Contains(m) && ModelTier(m) == null && ObservedAgyEffortsForFamily(m).Count == 0)
                    return false;
            }
            return true;
        }

        public string Resolve(string model, string effort, BackendKind backend)
        {
            string normEffort = (effort ?? "").Trim().ToLowerInvariant();
            bool isDefaultEffort = string.IsNullOrEmpty(normEffort) || normEffort == "default" || normEffort == "auto" || normEffort == "none";

            if (backend == BackendKind.Codex || backend == BackendKind.Dsh)
            {
                if (isDefaultEffort) return model;
                List<string> supported;
                if (model != null && levels.TryGetValue(model, out supported) && supported.Count > 0 && !supported.Contains(normEffort, StringComparer.OrdinalIgnoreCase))
                    throw new ArgumentException(model + " 的已列出档位为 " + string.Join(", ", supported) + "（来源 " + source + "）。");
                return model;
            }

            if (model == null)
            {
                if (!isDefaultEffort && Array.IndexOf(AgyEffortOrder, normEffort) < 0)
                    throw new ArgumentException("Antigravity CLI 不支持档位 " + normEffort + "。");
                return null;
            }

            string tier = ModelTier(model);
            string baseFamily = tier != null ? model.Substring(0, model.Length - tier.Length - 1) : model;
            var familyEfforts = ObservedAgyEffortsForFamily(baseFamily);

            if (fixedEffortModels.Contains(baseFamily) ||
                (Ids.Contains(baseFamily) && tier == null && familyEfforts.Count == 0))
            {
                return baseFamily;
            }

            if (isDefaultEffort)
            {
                if (tier != null && Ids.Contains(model)) return model;
                throw new ArgumentException("模型 " + baseFamily + " 支持多个思考强度档位，请让用户明确选择档位后再调用。");
            }

            string targetId = baseFamily + "-" + normEffort;
            if (Ids.Contains(targetId))
            {
                return targetId;
            }

            if (familyEfforts.Count > 0)
                throw new ArgumentException(baseFamily + " 的已列出档位为 " + string.Join(", ", familyEfforts) + "（来源 " + source + "）。");

            return model;
        }

        private void AddAgy(string id, string name)
        {
            string tier = ModelTier(id);
            if (tier == null)
            {
                Add(id, name, new List<string>(), true);
            }
            else
            {
                string lbl = ExtractParenLabel(name) ?? AgyNativeLabel(tier);
                agyTierLabels[id] = lbl;
                Add(id, name, new List<string> { tier }, false, new List<EffortMeta> { new EffortMeta { Id = tier, Label = lbl, Description = "" } });
            }
        }

        private static readonly object DiskCacheWriteLock = new object();

        public static ModelCatalog ReadAgy(bool forceRefresh = false, Func<bool> shouldWriteCache = null)
        {
            var catalog = new ModelCatalog();
#if TESTBRIDGE
            if (BinaryLocator.IsTestBackendDisabled("agy"))
            {
                catalog.source = "unavailable";
                catalog.note = "未检测到本机安装 Antigravity (agy.exe)";
                return catalog;
            }
#else
            string binary = BinaryLocator.ResolveAgyBinary();
            if (string.IsNullOrEmpty(binary))
            {
                catalog.source = "unavailable";
                catalog.note = "未检测到本机安装 Antigravity (agy.exe)";
                return catalog;
            }
            string expectedStamp = CurrentAgyStamp();
#endif
            string path = Path.Combine(BinaryLocator.CacheDir, "agy-models-cache.json");
            int ttlSeconds = GetCacheTtlSeconds();

            // 1. 若未强制刷新且缓存处于 TTL 有效期内，直接毫秒级命中返回
            if (!forceRefresh && ttlSeconds > 0 && File.Exists(path))
            {
                try
                {
                    DateTime mtimeUtc = File.GetLastWriteTimeUtc(path);
                    double ageSec = (DateTime.UtcNow - mtimeUtc).TotalSeconds;
                    if (ageSec >= -5 && ageSec <= ttlSeconds)
                    {
#if TESTBRIDGE
                        catalog.ReadCache(path, true, null);
                        if (catalog.Ids.Count > 0)
                        {
                            catalog.source = catalog.legacyUnstampedCache ? "cache_stale" : "cache_fresh";
                            catalog.cacheAgeSeconds = Math.Max(0.0, ageSec);
                            UpdateStats(1, 0, 0, 0);
                            return catalog;
                        }
#else
                        catalog.ReadCache(path, true, expectedStamp);
                        // P1-R2-05 / P1-R3-05: Never treat an unstamped legacy array cache as a fresh disk-TTL hit;
                        // allow live probe to run and upgrade to schema=2, keeping legacy cache strictly as failure fallback.
                        if (catalog.Ids.Count > 0 && !catalog.legacyUnstampedCache)
                        {
                            catalog.source = "cache_fresh";
                            catalog.cacheAgeSeconds = Math.Max(0.0, ageSec);
                            UpdateStats(1, 0, 0, 0);
                            return catalog;
                        }
                        catalog = new ModelCatalog();
#endif
                    }
                }
                catch { }
            }

            // 2. 缓存过期、不存在或显式强制刷新 -> 调用 agy models 实时探测
#if TESTBRIDGE
            string delayRaw = Environment.GetEnvironmentVariable("BRIDGE_TEST_CATALOG_DELAY_MS");
            int delayMs;
            if (!string.IsNullOrEmpty(delayRaw) && int.TryParse(delayRaw, out delayMs) && delayMs > 0)
                System.Threading.Thread.Sleep(Math.Min(5000, delayMs));
            catalog.note = null;
            catalog.AddAgy("test-agy-low", "Test AGY (Low)");
            catalog.source = "fixture";
            catalog.observed = DateTime.UtcNow;
            return catalog;
#else
            try
            {
                if (binary == null) throw new IOException("未找到 Antigravity CLI");
                var start = new ProcessStartInfo(binary, "models")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                BinaryLocator.EnsureStandardUserEnv(start);
                using (var process = Bridge.StartProcessLocked(start))
                {
                    process.StandardInput.Close();
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(8000))
                    {
                        process.Kill();
                        throw new IOException("模型查询超过 8 秒");
                    }
                    if (process.ExitCode != 0 || !Task.WaitAll(new Task[] { stdout, stderr }, 1000))
                        throw new IOException("模型查询失败");
                    foreach (string line in stdout.Result.Split('\n'))
                    {
                        string[] pair = line.Trim().Split(new[] { '\t' }, 2);
                        if (pair.Length == 2) catalog.AddAgy(pair[0].Trim(), pair[1].Trim());
                    }
                }
                if (catalog.Ids.Count == 0) throw new IOException("CLI 未返回模型");
                catalog.source = "live";
                catalog.observed = DateTime.UtcNow;
                catalog.cacheAgeSeconds = 0.0;
                UpdateStats(0, 1, 0, 0);
            }
            catch (Exception ex)
            {
                catalog.note = ex.Message;
                catalog.ReadCache(path, true, expectedStamp);
                if (catalog.Ids.Count > 0)
                {
                    catalog.source = "cache_stale";
                    try { catalog.cacheAgeSeconds = Math.Max(0.0, (DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalSeconds); } catch { }
                    UpdateStats(0, 1, 0, 1);
                }
                else
                {
                    catalog.source = "error";
                    UpdateStats(0, 1, 0, 0);
                }
                return catalog;
            }

            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var wrapper = JsonNode.Obj()
                    .Set("schema", 2)
                    .Set("stamp", expectedStamp)
                    .Set("models", catalog.BuildSortedAgyModels());
                File.WriteAllText(temp, wrapper.ToJson(), Utf8NoBom);
                lock (DiskCacheWriteLock)
                {
                    if (shouldWriteCache != null && !shouldWriteCache()) return catalog;
                    if (File.Exists(path)) File.Replace(temp, path, null);
                    else File.Move(temp, path);
                }
            }
            catch (Exception)
            {
                catalog.note = "当前清单来自实时查询，缓存未更新。";
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            return catalog;
#endif
        }

        private static string ResolveCodexCachePath()
        {
            string codexHome = BinaryLocator.ResolveCodexHome();
            if (string.IsNullOrEmpty(codexHome)) return "";
            string path = Path.Combine(codexHome, "models_cache.json");
            if (!File.Exists(path) && !BinaryLocator.HasExplicitCodexHome())
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "models_cache.json");
            return path;
        }

        public static string CurrentCodexStamp()
        {
#if TESTBRIDGE
            return (BinaryLocator.IsTestBackendDisabled("codex") ? "disabled" : "fixture-codex-stamp") + "|" + Bridge.SettingsStamp();
#else
            try
            {
                string bin = BinaryLocator.ResolveCodexBinary(false) ?? "";
                string path = ResolveCodexCachePath();
                JsonNode filter = Bridge.SettingNode("codex_effort_filter");
                string filterSig = filter != null ? filter.ToJson() : "";
                if (string.IsNullOrEmpty(bin)) return "uninstalled|" + filterSig + "|" + Bridge.SettingsStamp();
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return bin + "|missing|" + filterSig + "|" + Bridge.SettingsStamp();
                var fi = new FileInfo(path);
                return bin + "|" + fi.FullName + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks + "|" + filterSig + "|" + Bridge.SettingsStamp();
            }
            catch { return ""; }
#endif
        }

        public static string CurrentAgyStamp()
        {
#if TESTBRIDGE
            return BinaryLocator.IsTestBackendDisabled("agy") ? "disabled" : "fixture-agy-stamp";
#else
            try
            {
                string bin = BinaryLocator.ResolveAgyBinary();
                if (string.IsNullOrEmpty(bin) || !File.Exists(bin)) return "uninstalled";
                var fi = new FileInfo(bin);
                return bin + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
            }
            catch { return ""; }
#endif
        }

        private static List<EffortMeta> ApplyCodexEffortFilter(List<EffortMeta> raw, JsonNode filterSnapshot, out bool fellBack)
        {
            fellBack = false;
            JsonNode filter = filterSnapshot;
            if (filter == null || filter.Kind == JsonKind.Null) return raw;

            HashSet<string> include = null;
            HashSet<string> exclude = null;
            if (filter.Kind == JsonKind.Array)
            {
                var arr = filter.AsArray();
                if (arr.Count == 0) return raw;
                include = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var n in arr)
                {
                    string s = n.AsString("").Trim().ToLowerInvariant();
                    if (s.Length > 0) include.Add(s);
                }
                if (include.Count == 0) include = null;
            }
            else if (filter.Kind == JsonKind.Object)
            {
                if (filter.Has("include") && filter["include"].Kind == JsonKind.Array && filter["include"].AsArray().Count > 0)
                {
                    include = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var n in filter["include"].AsArray())
                    {
                        string s = n.AsString("").Trim().ToLowerInvariant();
                        if (s.Length > 0) include.Add(s);
                    }
                    if (include.Count == 0) include = null;
                }
                if (filter.Has("exclude") && filter["exclude"].Kind == JsonKind.Array && filter["exclude"].AsArray().Count > 0)
                {
                    exclude = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var n in filter["exclude"].AsArray())
                    {
                        string s = n.AsString("").Trim().ToLowerInvariant();
                        if (s.Length > 0) exclude.Add(s);
                    }
                    if (exclude.Count == 0) exclude = null;
                }
            }

            if (include == null && exclude == null) return raw;

            var filtered = new List<EffortMeta>();
            for (int i = 0; i < raw.Count; i++)
            {
                string id = raw[i].Id;
                if (include != null && !include.Contains(id)) continue;
                if (exclude != null && exclude.Contains(id)) continue;
                filtered.Add(raw[i]);
            }
            if (filtered.Count == 0 && raw.Count > 0)
            {
                fellBack = true;
                return raw;
            }
            return filtered;
        }

        public static ModelCatalog ReadCodex()
        {
#if TESTBRIDGE
            var testCatalog = new ModelCatalog();
            if (BinaryLocator.IsTestBackendDisabled("codex"))
            {
                testCatalog.source = "unavailable";
                testCatalog.note = "未检测到本机安装 OpenAI Codex (codex.exe)";
                return testCatalog;
            }
            testCatalog.Add("test-codex", "Test Codex", new List<string> { "low" }, false,
                new List<EffortMeta> { new EffortMeta { Id = "low", Label = CodexNativeLabel("low"), Description = "" } }, "low");
            testCatalog.source = "fixture";
            testCatalog.observed = DateTime.UtcNow;
            return testCatalog;
#else
            var catalog = new ModelCatalog();
            string codexBin = BinaryLocator.ResolveCodexBinary();
            if (string.IsNullOrEmpty(codexBin))
            {
                catalog.source = "unavailable";
                catalog.note = "未检测到本机安装 OpenAI Codex (codex.exe)";
                return catalog;
            }
            string path = ResolveCodexCachePath();
            catalog.ReadCache(path, false);
            return catalog;
#endif
        }

        public static string CurrentDshStamp()
        {
#if TESTBRIDGE
            return BinaryLocator.IsTestBackendDisabled("dsh") ? "disabled" : "fixture-dsh-stamp";
#else
            string bin = BinaryLocator.ResolveDshBinary();
            return GetDshInstallStamp(bin, BinaryLocator.ResolveDshLlmEntry(bin));
#endif
        }

        private static string GetDshInstallStamp(string binary, string llmEntry)
        {
            if (string.IsNullOrEmpty(binary) || string.IsNullOrEmpty(llmEntry) || !File.Exists(binary)) return "";
            try
            {
                var bf = new FileInfo(binary);
                string asarOrEntry = File.Exists(llmEntry) ? llmEntry : Path.Combine(Path.GetDirectoryName(binary), @"resources\app.asar");
                var af = new FileInfo(asarOrEntry);
                if (!af.Exists) return "";
                return bf.FullName + "|" + bf.Length + "|" + bf.LastWriteTimeUtc.Ticks + "|" + af.Length + "|" + af.LastWriteTimeUtc.Ticks;
            }
            catch { return ""; }
        }

        private static List<EffortMeta> DefaultDshEffortMetas(bool offOnly = false)
        {
            if (offOnly)
                return new List<EffortMeta> { new EffortMeta { Id = "off", Label = "Off", Description = "" } };
            return new List<EffortMeta>
            {
                new EffortMeta { Id = "off", Label = "Off", Description = "" },
                new EffortMeta { Id = "low", Label = "Low", Description = "" },
                new EffortMeta { Id = "high", Label = "High", Description = "" },
                new EffortMeta { Id = "max", Label = "Max", Description = "" }
            };
        }

        public static ModelCatalog ReadDsh(bool forceRefresh = false, Func<bool> shouldWriteCache = null)
        {
            var catalog = new ModelCatalog();
#if TESTBRIDGE
            if (BinaryLocator.IsTestBackendDisabled("dsh"))
            {
                catalog.source = "unavailable";
                catalog.note = "未找到 DeepSeek Harness";
                return catalog;
            }
            var testMetas = new List<EffortMeta>
            {
                new EffortMeta { Id = "low", Label = "Low", Description = "" },
                new EffortMeta { Id = "high", Label = "High", Description = "" },
                new EffortMeta { Id = "max", Label = "Max", Description = "" }
            };
            catalog.Add("test-dsh", "Test DSH", new List<string> { "low", "high", "max" }, false, testMetas, "high");
            catalog.source = "fixture";
            catalog.observed = DateTime.UtcNow;
            return catalog;
#else
            if (BinaryLocator.InvalidConfiguredDshHome)
            {
                catalog.note = "INVALID_DSH_HOME";
                return catalog;
            }
            string binary = BinaryLocator.ResolveDshBinary();
            string llmEntry = BinaryLocator.ResolveDshLlmEntry(binary);
            string stamp = GetDshInstallStamp(binary, llmEntry);
            if (string.IsNullOrEmpty(binary) || string.IsNullOrEmpty(llmEntry) || string.IsNullOrEmpty(stamp))
            {
                catalog.note = "未找到 DeepSeek Harness";
                return catalog;
            }

            string path = Path.Combine(BinaryLocator.CacheDir, "dsh-models-cache.json");
            int ttlSeconds = GetCacheTtlSeconds();

            if (!forceRefresh && ttlSeconds > 0 && File.Exists(path))
            {
                try
                {
                    DateTime mtimeUtc = File.GetLastWriteTimeUtc(path);
                    double ageSec = (DateTime.UtcNow - mtimeUtc).TotalSeconds;
                    if (ageSec >= -5 && ageSec <= ttlSeconds)
                    {
                        catalog.ReadDshCache(path, stamp);
                        if (catalog.Ids.Count > 0)
                        {
                            catalog.source = "cache_fresh";
                            catalog.cacheAgeSeconds = Math.Max(0.0, ageSec);
                            return catalog;
                        }
                    }
                }
                catch { }
            }

            bool dshDegradedFallback = false;
            try
            {
                string output = Bridge.RunManagedDshProbe(binary, llmEntry, 6000).Trim();
                JsonNode probed;
                if (output.StartsWith("{", StringComparison.Ordinal) && JsonNode.TryParse(output, out probed) &&
                    probed.Kind == JsonKind.Object && probed.Has("models") && probed["models"].Kind == JsonKind.Array)
                {
                    if (!probed.GetBool("parsed_complete", false) || !string.Equals(probed.GetString("efforts_source", ""), "parsed", StringComparison.OrdinalIgnoreCase))
                        dshDegradedFallback = true;
                    foreach (var item in probed["models"].AsArray())
                    {
                        string id = item.GetString("id", "").Trim();
                        string name = item.GetString("display_name", id).Trim();
                        string defEff = item.GetString("default_effort", "high").Trim().ToLowerInvariant();
                        if (!string.Equals(item.GetString("efforts_source", "parsed"), "parsed", StringComparison.OrdinalIgnoreCase))
                            dshDegradedFallback = true;
                        var rawMetas = new List<EffortMeta>();
                        if (item.Has("efforts") && item["efforts"].Kind == JsonKind.Array)
                        {
                            foreach (var e in item["efforts"].AsArray())
                            {
                                string eid = e.GetString("id", "").Trim().ToLowerInvariant();
                                if (eid.Length == 0) continue;
                                string elbl = e.GetString("label", "").Trim();
                                string edesc = e.GetString("description", "").Trim();
                                rawMetas.Add(new EffortMeta
                                {
                                    Id = eid,
                                    Label = elbl.Length > 0 ? elbl : DshNativeLabel(eid),
                                    Description = edesc
                                });
                            }
                        }
                        if (rawMetas.Count == 0)
                        {
                            dshDegradedFallback = true;
                            rawMetas = DefaultDshEffortMetas(defEff == "off");
                        }
                        var sortedMetas = SortEffortMetas(rawMetas, DshEffortOrder);
                        var effIds = sortedMetas.Select(x => x.Id).ToList();
                        if (!effIds.Contains(defEff, StringComparer.OrdinalIgnoreCase))
                            defEff = effIds.Contains("high", StringComparer.OrdinalIgnoreCase) ? "high" : effIds[0];
                        catalog.Add(id, name, effIds, false, sortedMetas, defEff);
                    }
                }
                else
                {
                    dshDegradedFallback = true;
                    foreach (string line in output.Split('\n'))
                    {
                        string[] parts = line.Trim().Split('\t');
                        if (parts.Length >= 2)
                        {
                            var rawMetas = new List<EffortMeta>();
                            if (parts.Length >= 3)
                            {
                                foreach (string e in parts[2].Split(','))
                                {
                                    string clean = e.Trim().ToLowerInvariant();
                                    if (clean.Length > 0)
                                        rawMetas.Add(new EffortMeta { Id = clean, Label = DshNativeLabel(clean), Description = "" });
                                }
                            }
                            if (rawMetas.Count == 0) rawMetas = DefaultDshEffortMetas(false);
                            var sortedMetas = SortEffortMetas(rawMetas, DshEffortOrder);
                            var effIds = sortedMetas.Select(x => x.Id).ToList();
                            string defEff = effIds.Contains("high", StringComparer.OrdinalIgnoreCase) ? "high" : effIds[0];
                            catalog.Add(parts[0].Trim(), parts[1].Trim(), effIds, false, sortedMetas, defEff);
                        }
                    }
                }
                if (catalog.Ids.Count == 0) throw new IOException("DSH 未返回模型");
                if (dshDegradedFallback)
                {
                    var cached = new ModelCatalog();
                    cached.ReadDshCache(path, stamp);
                    if (cached.Ids.Count > 0)
                    {
                        cached.source = "cache_stale";
                        cached.note = "DSH 档位动态解析未完整命中，已优先沿用匹配安装指纹的已验证缓存。";
                        try { cached.cacheAgeSeconds = Math.Max(0.0, (DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalSeconds); } catch { }
                        return cached;
                    }
                    catalog.source = "builtin_fallback";
                    catalog.note = "DSH 档位动态解析未完整命中，已降级使用内置原生档位，未写入实时缓存。";
                    catalog.observed = DateTime.UtcNow;
                    return catalog;
                }
                catalog.source = "live";
                catalog.observed = DateTime.UtcNow;
                catalog.cacheAgeSeconds = 0.0;
            }
            catch (Exception ex)
            {
                catalog.note = ex.Message;
                catalog.ReadDshCache(path, stamp);
                if (catalog.Ids.Count > 0)
                {
                    catalog.source = "cache_stale";
                    try { catalog.cacheAgeSeconds = Math.Max(0.0, (DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalSeconds); } catch { }
                    return catalog;
                }
                var fbMetas = DefaultDshEffortMetas(false);
                catalog.Add("deepseek-flash", "DeepSeek-V4.1-Flash", new List<string>(DefaultDshEfforts), false, fbMetas, "high");
                catalog.Add("deepseek-v4-pro", "DeepSeek-V4-Pro", new List<string>(DefaultDshEfforts), false, fbMetas, "high");
                catalog.source = "builtin_fallback";
                catalog.note = "实时探测失败，回退内置兜底清单: " + ex.Message;
                catalog.observed = DateTime.UtcNow;
                return catalog;
            }

            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var wrapper = JsonNode.Obj()
                    .Set("schema", DshCacheSchemaVersion)
                    .Set("stamp", stamp)
                    .Set("models", catalog.models);
                File.WriteAllText(temp, wrapper.ToJson(), Utf8NoBom);
                lock (DiskCacheWriteLock)
                {
                    if (shouldWriteCache != null && !shouldWriteCache()) return catalog;
                    if (File.Exists(path)) File.Replace(temp, path, null);
                    else File.Move(temp, path);
                }
            }
            catch (Exception)
            {
                catalog.note = "当前清单来自实时查询，缓存未更新。";
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            return catalog;
#endif
        }

        private void ReadDshCache(string path, string expectedStamp)
        {
            try
            {
                if (!File.Exists(path)) return;
                string raw;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                {
                    raw = sr.ReadToEnd();
                }
                JsonNode parsed;
                if (!JsonNode.TryParse(raw, out parsed) || parsed.Kind != JsonKind.Object) return;
                if (parsed.GetInt("schema", 0) != DshCacheSchemaVersion) return;
                if (parsed.GetString("stamp", "") != expectedStamp) return;
                JsonNode array = parsed["models"];
                if (array == null || array.Kind != JsonKind.Array) return;
                foreach (var item in array.AsArray())
                {
                    string id = item.GetString("id", "");
                    string name = item.GetString("display_name", id);
                    string defEff = item.GetString("default_effort", "");
                    var rawMetas = new List<EffortMeta>();
                    if (item.Has("effort_options") && item["effort_options"].Kind == JsonKind.Array)
                    {
                        foreach (var opt in item["effort_options"].AsArray())
                        {
                            string eid = opt.GetString("id", "").Trim().ToLowerInvariant();
                            if (eid.Length == 0) continue;
                            rawMetas.Add(new EffortMeta
                            {
                                Id = eid,
                                Label = opt.GetString("label", DshNativeLabel(eid)),
                                Description = opt.GetString("description", "")
                            });
                        }
                    }
                    else if (item.Has("supported_efforts") && item["supported_efforts"].Kind == JsonKind.Array)
                    {
                        foreach (var entry in item["supported_efforts"].AsArray())
                        {
                            string e = entry.AsString("").Trim().ToLowerInvariant();
                            if (e.Length > 0) rawMetas.Add(new EffortMeta { Id = e, Label = DshNativeLabel(e), Description = "" });
                        }
                    }
                    bool fixedEffort = item.Has("effort_configurable") && !item.GetBool("effort_configurable") &&
                        rawMetas.Count == 1 && rawMetas[0].Id == "default";
                    if (fixedEffort)
                    {
                        Add(id, name, new List<string>(), true);
                    }
                    else
                    {
                        var sortedMetas = SortEffortMetas(rawMetas, DshEffortOrder);
                        var efforts = sortedMetas.Select(x => x.Id).ToList();
                        if (string.IsNullOrEmpty(defEff) && efforts.Count > 0)
                            defEff = efforts.Contains("high", StringComparer.OrdinalIgnoreCase) ? "high" : efforts[0];
                        Add(id, name, efforts, false, sortedMetas, defEff);
                    }
                }
                if (Ids.Count > 0)
                {
                    source = "cache";
                    observed = File.GetLastWriteTimeUtc(path);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private bool legacyUnstampedCache;

        private void ReadCache(string path, bool agy, string expectedAgyStamp = null)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
                string raw;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                {
                    raw = sr.ReadToEnd();
                }

                JsonNode root;
                if (!JsonNode.TryParse(raw, out root)) return;
                JsonNode array;
                if (agy)
                {
                    if (root.Kind == JsonKind.Object && root.Has("models"))
                    {
                        string cachedStamp = root.GetString("stamp", "");
                        if (string.IsNullOrEmpty(cachedStamp))
                        {
                            legacyUnstampedCache = true;
                        }
                        else if (!string.IsNullOrEmpty(expectedAgyStamp) && cachedStamp != expectedAgyStamp)
                        {
                            return;
                        }
                        array = root["models"];
                    }
                    else
                    {
                        legacyUnstampedCache = true;
                        array = root;
                    }
                }
                else
                {
                    array = root["models"];
                }
                if (array == null || array.Kind != JsonKind.Array) return;

                if (agy)
                {
                    foreach (var item in array.AsArray())
                    {
                        string id = item.GetString("id", "");
                        string name = item.GetString("display_name", id);
                        AddAgy(id, name);
                    }
                }
                else
                {
                    // P1-R2-04: Capture codex_effort_filter ONCE per ReadCache invocation for consistent per-snapshot filtering
                    JsonNode filterSnapshot = Bridge.SettingNode("codex_effort_filter");
                    var items = new List<CodexCacheItem>();
                    bool anyFilterFallback = false;
                    foreach (var item in array.AsArray())
                    {
                        string id = item.GetString("slug", "");
                        string name = item.GetString("display_name", id);
                        string visibility = item.GetString("visibility", "list").Trim().ToLowerInvariant();
                        bool isHidden = visibility == "hide" || visibility == "hidden";
                        string defaultEffort = item.GetString("default_reasoning_level", "").Trim().ToLowerInvariant();

                        var rawMetas = new List<EffortMeta>();
                        var entries = item["supported_reasoning_levels"];
                        if (entries != null && entries.Kind == JsonKind.Array)
                        {
                            foreach (var entry in entries.AsArray())
                            {
                                string effort = entry.GetString("effort", "").Trim().ToLowerInvariant();
                                if (effort.Length == 0) continue;
                                string desc = entry.GetString("description", "").Trim();
                                rawMetas.Add(new EffortMeta
                                {
                                    Id = effort,
                                    Label = CodexNativeLabel(effort),
                                    Description = desc
                                });
                            }
                        }
                        var sorted = SortEffortMetas(rawMetas, CodexEffortOrder);
                        bool fellBack;
                        var filtered = ApplyCodexEffortFilter(sorted, filterSnapshot, out fellBack);
                        if (fellBack) anyFilterFallback = true;

                        items.Add(new CodexCacheItem
                        {
                            Id = id,
                            Name = name,
                            DefaultEffort = defaultEffort,
                            Hidden = isHidden,
                            Efforts = filtered
                        });
                    }

                    foreach (var item in items)
                    {
                        var effIds = item.Efforts.Select(x => x.Id).ToList();
                        Add(item.Id, item.Name, effIds, false, item.Efforts, item.DefaultEffort, item.Hidden);
                    }
                    if (anyFilterFallback)
                    {
                        note = "codex_effort_filter 过滤后部分模型无剩余档位，已对该模型回退原生全量档位。";
                    }
                }
                if (Ids.Count > 0)
                {
                    source = "cache";
                    observed = File.GetLastWriteTimeUtc(path);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
