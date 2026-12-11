using System;
using System.Collections.Generic;

namespace AgyCodexBridge
{
    /// <summary>
    /// 底层执行引擎类型：Antigravity (agy) 或 OpenAI Codex (codex)。
    /// </summary>
    public enum BackendKind
    {
        Agy,
        Codex
    }

    /// <summary>
    /// 任务执行权限模式：由主对话模型根据用户自然语言意图自动映射，无需固定角色。
    /// </summary>
    public enum AccessMode
    {
        Write,
        ReadOnly
    }

    /// <summary>
    /// 解析后的模型与思考强度规格（全动态匹配本机最新模型清单）。
    /// </summary>
    public sealed class AgentSpec
    {
        public BackendKind Backend { get; set; }
        public string Model { get; set; }
        public string Effort { get; set; }
        public string RawSpec { get; set; }

        public string DisplayLabel
        {
            get
            {
                string b = Backend == BackendKind.Agy ? "Antigravity" : "Codex";
                string m = string.IsNullOrEmpty(Model) ? "default" : Model;
                string e = string.IsNullOrEmpty(Effort) ? "" : ("@" + Effort);
                return b + "(" + m + e + ")";
            }
        }

        public static AgentSpec Parse(string spec, string explicitEffort = null, BackendKind fallbackBackend = BackendKind.Agy)
        {
            var result = new AgentSpec
            {
                RawSpec = spec ?? "",
                Backend = fallbackBackend
            };

            string s = (spec ?? "").Trim();
            if (!string.IsNullOrEmpty(explicitEffort))
            {
                result.Effort = explicitEffort.Trim().ToLowerInvariant();
            }

            if (string.IsNullOrEmpty(s))
            {
                return result;
            }

            // 提取可选 @effort 后缀（例如 <model_id>@high）
            int atIdx = s.LastIndexOf('@');
            if (atIdx > 0 && atIdx < s.Length - 1)
            {
                string suffix = s.Substring(atIdx + 1).Trim().ToLowerInvariant();
                s = s.Substring(0, atIdx).Trim();
                if (string.IsNullOrEmpty(result.Effort))
                {
                    result.Effort = suffix;
                }
            }

            ModelCatalog agyCatalog = ModelCatalog.ReadAgy();
            ModelCatalog codexCatalog = ModelCatalog.ReadCodex();
            HashSet<string> agySet = agyCatalog.Ids;
            HashSet<string> codexSet = codexCatalog.Ids;

            string modelId = s;
            int colon = s.IndexOf(':');
            string prefix = colon < 0 ? "" : s.Substring(0, colon).ToLowerInvariant();
            string lower = s.ToLowerInvariant();
            if (prefix == "agy" || prefix == "antigravity" || prefix == "gemini" ||
                prefix == "codex" || prefix == "openai" || prefix == "gpt")
            {
                result.Backend = prefix == "codex" || prefix == "openai" || prefix == "gpt"
                    ? BackendKind.Codex : BackendKind.Agy;
                modelId = s.Substring(colon + 1).Trim();
                if (IsDefaultKeyword(modelId)) modelId = null;
            }
            else if (lower == "codex" || lower == "gpt" || lower == "openai" ||
                     lower == "agy" || lower == "gemini" || lower == "antigravity")
            {
                result.Backend = lower == "codex" || lower == "gpt" || lower == "openai"
                    ? BackendKind.Codex : BackendKind.Agy;
                modelId = null;
            }
            else if (codexSet.Contains(lower) || (!agySet.Contains(lower) &&
                     (lower.StartsWith("gpt-") || lower.StartsWith("codex-") ||
                     (lower.Length >= 2 && lower[0] == 'o' && char.IsDigit(lower[1])))))
            {
                result.Backend = BackendKind.Codex;
            }

            ModelCatalog catalog = result.Backend == BackendKind.Agy ? agyCatalog : codexCatalog;
            result.Model = catalog.Resolve(modelId, result.Effort, result.Backend);
            // 对不支持调节思考强度的固定配置模型（如 Orchestrator 系列），清空 Effort 避免传给 CLI 报错
            if (!catalog.IsEffortRequired(result.Model ?? modelId, result.Backend))
            {
                result.Effort = null;
            }
            else if (string.Equals(result.Effort, "default", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(result.Effort, "auto", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(result.Effort, "none", StringComparison.OrdinalIgnoreCase))
            {
                result.Effort = null;
            }
            return result;
        }

        private static bool IsDefaultKeyword(string val)
        {
            if (string.IsNullOrWhiteSpace(val)) return true;
            string v = val.Trim().ToLowerInvariant();
            return v == "default" || v == "auto";
        }
    }

    public static class ModeHelper
    {
        public static AccessMode ParseMode(string raw)
        {
            string m = (raw ?? "write").Trim().ToLowerInvariant();
            switch (m)
            {
                case "read":
                case "readonly":
                case "read-only":
                case "read_only":
                case "plan":
                case "ask":
                    return AccessMode.ReadOnly;
                case "write":
                case "edit":
                case "execute":
                case "auto":
                case "":
                default:
                    return AccessMode.Write;
            }
        }

        public static string ToLowerName(AccessMode mode)
        {
            return mode == AccessMode.ReadOnly ? "read-only" : "write";
        }
    }

    public sealed class InvokeRequest
    {
        public AgentSpec Agent { get; set; }
        public AccessMode Mode { get; set; }
        public string WorkspaceDir { get; set; }
        public string Prompt { get; set; }
        public string SessionId { get; set; }
        public int TimeoutSeconds { get; set; }

        public InvokeRequest()
        {
            Mode = AccessMode.Write;
            TimeoutSeconds = 900;
        }
    }

    public sealed class InvokeResult
    {
        public bool Success { get; set; }
        public AgentSpec Agent { get; set; }
        public AccessMode Mode { get; set; }
        public string WorkspaceDir { get; set; }
        public string SessionId { get; set; }
        public string ResponseText { get; set; }
        public string InvocationDir { get; set; }
        public string ErrorMessage { get; set; }
        public double DurationSeconds { get; set; }
        public string LastBackendError { get; set; }
        public bool TimedOut { get; set; }

        public JsonNode ToJsonNode()
        {
            var obj = JsonNode.Obj()
                .Set("success", Success)
                .Set("backend", Agent.Backend == BackendKind.Agy ? "agy" : "codex")
                .Set("agent", Agent.DisplayLabel)
                .Set("mode", ModeHelper.ToLowerName(Mode))
                .Set("workspace", WorkspaceDir ?? "")
                .Set("session_id", SessionId ?? "")
                .Set("duration_seconds", Math.Round(DurationSeconds, 2))
                .Set("invocation_dir", InvocationDir ?? "")
                .Set("response", ResponseText ?? "");

            if (TimedOut) obj.Set("timed_out", true);
            if (!string.IsNullOrEmpty(LastBackendError)) obj.Set("last_backend_error", LastBackendError);
            if (!string.IsNullOrEmpty(ErrorMessage))
            {
                obj.Set("error", ErrorMessage);
            }
            return obj;
        }
    }
}
