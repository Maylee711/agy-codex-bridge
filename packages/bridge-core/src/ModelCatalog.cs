using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace AgyCodexBridge
{
    internal sealed class ModelCatalog
    {
        public const int DefaultCacheTtlSeconds = 600;
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly string[] AgyEfforts = { "low", "medium", "high", "xhigh", "max" };
        private static readonly string[] KnownEfforts = { "low", "medium", "high", "xhigh", "max", "ultra" };
        private readonly JsonNode models = JsonNode.Arr();
        private readonly Dictionary<string, List<string>> levels = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> fixedEffortModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string source = "unavailable";
        private DateTime? observed;
        private double? cacheAgeSeconds;
        private string note;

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

        private static string ModelTier(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            return Array.Find(KnownEfforts, delegate(string tier) { return id.EndsWith("-" + tier, StringComparison.OrdinalIgnoreCase); });
        }

        public static bool HasEmbeddedTier(string id)
        {
            return ModelTier(id) != null;
        }

        private void Add(string id, string name, List<string> efforts, bool isFixedEffort = false)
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
                levels[id] = efforts;
            }
            else
            {
                model.Set("effort_support", "unknown");
                levels[id] = efforts;
            }
            models.Add(model);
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
            }
            report.Set("models", models);
            if (observed.HasValue) report.Set("models_as_of_utc", observed.Value.ToString("o"));
            if (note != null) report.Set("catalog_note", note);
            return report;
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
                if (tier != null && !famEfforts[famId].Contains(tier))
                {
                    famEfforts[famId].Add(tier);
                }
            }

            var arr = JsonNode.Arr();
            foreach (string fid in famOrder)
            {
                var obj = JsonNode.Obj().Set("id", fid).Set("display_name", famNames[fid]);
                List<string> effs = famEfforts[fid];
                if (effs.Count > 0)
                {
                    obj.Set("effort_configurable", true);
                    var ea = JsonNode.Arr();
                    foreach (string k in AgyEfforts)
                        if (effs.Contains(k)) ea.Add(k);
                    obj.Set("supported_efforts", ea);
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

        public bool IsEffortRequired(string model, BackendKind backend)
        {
            if (string.IsNullOrWhiteSpace(model)) return true;
            string m = model.Trim();
            if (backend == BackendKind.Agy)
            {
                if (fixedEffortModels.Contains(m)) return false;
                if (Ids.Contains(m) && ModelTier(m) == null &&
                    Array.FindAll(AgyEfforts, delegate(string e) { return Ids.Contains(m + "-" + e); }).Length == 0)
                    return false;
            }
            return true;
        }

        public string Resolve(string model, string effort, BackendKind backend)
        {
            string normEffort = (effort ?? "").Trim().ToLowerInvariant();
            bool isDefaultEffort = string.IsNullOrEmpty(normEffort) || normEffort == "default" || normEffort == "auto" || normEffort == "none";

            if (backend == BackendKind.Codex)
            {
                if (isDefaultEffort) return model;
                List<string> supported;
                if (model != null && levels.TryGetValue(model, out supported) && supported.Count > 0 && !supported.Contains(normEffort))
                    throw new ArgumentException(model + " 的已列出档位为 " + string.Join(", ", supported) + "（来源 " + source + "）。");
                return model;
            }

            if (model == null)
            {
                if (!isDefaultEffort && Array.IndexOf(AgyEfforts, normEffort) < 0)
                    throw new ArgumentException("Antigravity CLI 不支持档位 " + normEffort + "。可选 " + string.Join(", ", AgyEfforts));
                return null;
            }

            string tier = ModelTier(model);
            string baseFamily = tier != null ? model.Substring(0, model.Length - tier.Length - 1) : model;

            if (fixedEffortModels.Contains(baseFamily) ||
                (Ids.Contains(baseFamily) && tier == null &&
                 Array.FindAll(AgyEfforts, delegate(string e) { return Ids.Contains(baseFamily + "-" + e); }).Length == 0))
            {
                return baseFamily;
            }

            if (isDefaultEffort)
            {
                if (tier != null && Ids.Contains(model)) return model;
                throw new ArgumentException("模型 " + baseFamily + " 支持多个思考强度档位，请让用户明确选择档位后再调用。");
            }

            if (Array.IndexOf(AgyEfforts, normEffort) < 0)
                throw new ArgumentException("Antigravity CLI 不支持档位 " + normEffort + "。可选 " + string.Join(", ", AgyEfforts));

            string targetId = baseFamily + "-" + normEffort;
            if (Ids.Contains(targetId))
            {
                return targetId;
            }

            var family = Array.FindAll(AgyEfforts, delegate(string e) { return Ids.Contains(baseFamily + "-" + e); });
            if (family.Length > 0)
                throw new ArgumentException(baseFamily + " 的已列出档位为 " + string.Join(", ", family) + "（来源 " + source + "）。");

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
                Add(id, name, new List<string> { tier }, false);
            }
        }

        public static ModelCatalog ReadAgy(bool forceRefresh = false)
        {
            var catalog = new ModelCatalog();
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
                        catalog.ReadCache(path, true);
                        if (catalog.Ids.Count > 0)
                        {
                            catalog.source = "cache_fresh";
                            catalog.cacheAgeSeconds = Math.Max(0.0, ageSec);
                            UpdateStats(1, 0, 0, 0);
                            return catalog;
                        }
                    }
                }
                catch { }
            }

            // 2. 缓存过期、不存在或显式强制刷新 -> 调用 agy models 实时探测
            string binary = BinaryLocator.ResolveAgyBinary();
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
                using (var process = Process.Start(start))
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
                catalog.ReadCache(path, true);
                if (catalog.Ids.Count > 0)
                {
                    catalog.source = "cache_stale";
                    try { catalog.cacheAgeSeconds = Math.Max(0.0, (DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalSeconds); } catch { }
                    UpdateStats(0, 1, 0, 1);
                }
                else
                {
                    UpdateStats(0, 1, 0, 0);
                }
                return catalog;
            }

            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(temp, catalog.models.ToJson(), Utf8NoBom);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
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
        }

        public static ModelCatalog ReadCodex()
        {
            string path = Path.Combine(BinaryLocator.ResolveCodexHome(), "models_cache.json");
            if (!File.Exists(path))
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "models_cache.json");
            var catalog = new ModelCatalog();
            catalog.ReadCache(path, false);
            return catalog;
        }

        private void ReadCache(string path, bool agy)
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

                JsonNode root;
                if (!JsonNode.TryParse(raw, out root)) return;
                JsonNode array = agy ? root : root["models"];
                if (array == null || array.Kind != JsonKind.Array) return;
                foreach (var item in array.AsArray())
                {
                    string id = item.GetString(agy ? "id" : "slug", "");
                    string name = item.GetString("display_name", id);
                    if (agy) AddAgy(id, name);
                    else
                    {
                        var efforts = new List<string>();
                        var entries = item["supported_reasoning_levels"];
                        if (entries != null)
                            foreach (var entry in entries.AsArray())
                            {
                                string effort = entry.GetString("effort", "");
                                if (effort.Length > 0 && !efforts.Contains(effort)) efforts.Add(effort);
                            }
                        Add(id, name, efforts);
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
