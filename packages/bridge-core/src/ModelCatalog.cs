using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace AgyCodexBridge
{
    internal sealed class ModelCatalog
    {
        private static readonly string[] AgyEfforts = { "low", "medium", "high", "xhigh", "max" };
        private static readonly string[] KnownEfforts = { "low", "medium", "high", "xhigh", "max", "ultra" };
        private readonly JsonNode models = JsonNode.Arr();
        private readonly Dictionary<string, List<string>> levels = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> fixedEffortModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string source = "unavailable";
        private DateTime? observed;
        private string note;

        private static string ModelTier(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            return Array.Find(KnownEfforts, tier => id.EndsWith("-" + tier, StringComparison.OrdinalIgnoreCase));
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
            var report = JsonNode.Obj().Set("installed", !string.IsNullOrEmpty(binary))
                .Set("binary_path", binary ?? "").Set("models_source", source);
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
                    // 无档位后缀的独立固定配置模型（如 Orchestrator 系列）：agy CLI 不允许对其传 --effort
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
                if (Ids.Contains(m) && ModelTier(m) == null && Array.FindAll(AgyEfforts, e => Ids.Contains(m + "-" + e)).Length == 0)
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

            // Antigravity 分支
            if (model == null)
            {
                if (!isDefaultEffort && Array.IndexOf(AgyEfforts, normEffort) < 0)
                    throw new ArgumentException("Antigravity CLI 不支持档位 " + normEffort + "。可选 " + string.Join(", ", AgyEfforts));
                return null;
            }

            string tier = ModelTier(model);
            string baseFamily = tier != null ? model.Substring(0, model.Length - tier.Length - 1) : model;

            // 1. 独立固定配置模型（如 Orchestrator 系列）：本身不支持 --effort，直接返回模型 ID
            if (fixedEffortModels.Contains(baseFamily) ||
                (Ids.Contains(baseFamily) && tier == null && Array.FindAll(AgyEfforts, e => Ids.Contains(baseFamily + "-" + e)).Length == 0))
            {
                return baseFamily;
            }

            // 2. 多档位模型家族（带 -low / -medium / -high / -xhigh / -max 后缀的模型）
            if (isDefaultEffort)
            {
                if (tier != null && Ids.Contains(model)) return model; // 已传入带具体档位的完整 ID（如 <family>-high）
                throw new ArgumentException("模型 " + baseFamily + " 支持多个思考强度档位，请让用户明确选择档位后再调用。");
            }

            if (Array.IndexOf(AgyEfforts, normEffort) < 0)
                throw new ArgumentException("Antigravity CLI 不支持档位 " + normEffort + "。可选 " + string.Join(", ", AgyEfforts));

            string targetId = baseFamily + "-" + normEffort;
            if (Ids.Contains(targetId))
            {
                return targetId;
            }

            var family = Array.FindAll(AgyEfforts, e => Ids.Contains(baseFamily + "-" + e));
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

        public static ModelCatalog ReadAgy()
        {
            var catalog = new ModelCatalog();
            string path = Path.Combine(BinaryLocator.BridgeRootDir, "cache", "agy-models-cache.json");
            string binary = BinaryLocator.ResolveAgyBinary();
            try
            {
                if (binary == null) throw new IOException("未找到 Antigravity CLI");
                var start = new ProcessStartInfo(binary, "models") {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                    RedirectStandardError = true, RedirectStandardInput = true, StandardOutputEncoding = Encoding.UTF8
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
            }
            catch (Exception ex)
            {
                catalog.note = ex.Message;
                catalog.ReadCache(path, true);
                return catalog;
            }

            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(temp, catalog.models.ToJson(), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch (Exception) { catalog.note = "当前清单来自实时查询，缓存未更新。"; }
            finally { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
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
                JsonNode root;
                if (!File.Exists(path) || !JsonNode.TryParse(File.ReadAllText(path, Encoding.UTF8), out root)) return;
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
