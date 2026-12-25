using System; using System.Text; using System.Collections.Generic; using System.Globalization; namespace AgyCodexBridge { public enum BackendKind { Agy, Codex, Dsh } internal static partial class Bridge {        private static string TryComputeAgyCacheHitRate(JsonNode root)
        {
            if (root == null || root.Kind != JsonKind.Object) return null;
            string[] containerKeys = new[] { "usage", "usageMetadata", "usage_metadata", "token_usage", "metrics" };
            for (int i = 0; i < containerKeys.Length; i++)
            {
                JsonNode u = root[containerKeys[i]];
                if (u != null && u.Kind == JsonKind.Object)
                {
                    string rate = ComputeHitRateFromUsageNode(u);
                    if (!string.IsNullOrEmpty(rate)) return rate;
                }
            }
            return ComputeHitRateFromUsageNode(root);
        }

        private static string ComputeHitRateFromUsageNode(JsonNode u)
        {
            if (u == null || u.Kind != JsonKind.Object) return null;

            // Anthropic / DeepSeek Harness 风格：input_tokens (inputTokens) 为未命中部分，总输入 = uncached + cache_read + cache_write
            if (u.Has("cache_read_input_tokens") || u.Has("cacheReadTokens"))
            {
                double cacheRead = u.Has("cache_read_input_tokens") ? u["cache_read_input_tokens"].AsDouble(-1) : u["cacheReadTokens"].AsDouble(-1);
                double uncached = u.Has("input_tokens") ? u["input_tokens"].AsDouble(0) : (u.Has("inputTokens") ? u["inputTokens"].AsDouble(0) : 0);
                double cacheCreate = u.Has("cache_creation_input_tokens") ? u["cache_creation_input_tokens"].AsDouble(0) : (u.Has("cacheWriteTokens") ? u["cacheWriteTokens"].AsDouble(0) : 0);
                double total = uncached + Math.Max(0, cacheRead) + Math.Max(0, cacheCreate);
                if (cacheRead >= 0 && total > 0)
                {
                    return FormatPercent(cacheRead, total);
                }
            }

            // OpenAI / Gemini 风格：input_tokens / promptTokenCount 已包含 cached_input_tokens / cachedContentTokenCount
            double input = -1;
            string[] inputKeys = new[] { "input_tokens", "inputTokens", "promptTokenCount", "prompt_token_count", "prompt_tokens" };
            for (int i = 0; i < inputKeys.Length; i++)
            {
                if (u.Has(inputKeys[i]))
                {
                    input = u[inputKeys[i]].AsDouble(-1);
                    if (input >= 0) break;
                }
            }

            double cached = -1;
            string[] cachedKeys = new[] { "cache_read_tokens", "cached_input_tokens", "cachedContentTokenCount", "cached_content_token_count", "cached_tokens" };
            for (int i = 0; i < cachedKeys.Length; i++)
            {
                if (u.Has(cachedKeys[i]))
                {
                    cached = u[cachedKeys[i]].AsDouble(-1);
                    if (cached >= 0) break;
                }
            }
            if (cached < 0 && u["input_tokens_details"] != null && u["input_tokens_details"].Has("cached_tokens"))
            {
                cached = u["input_tokens_details"]["cached_tokens"].AsDouble(-1);
            }

            if (input > 0 && cached >= 0)
            {
                double denom = cached > input ? (input + cached) : input;
                return FormatPercent(cached, denom);
            }
            return null;
        }

        private static string FormatPercent(double part, double total)
        {
            if (total <= 0) return null;
            double pct = Math.Max(0.0, Math.Min(100.0, (part * 100.0) / total));
            return pct.ToString("F1", CultureInfo.InvariantCulture) + "%";
        }

        public static string BuildArgumentString(IList<string> args)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(QuoteWindowsArg(args[i] ?? ""));
            }
            return sb.ToString();
        }

        public static string QuoteWindowsArg(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0)
            {
                return arg;
            }

            var sb = new StringBuilder();
            sb.Append('"');
            for (int i = 0; i < arg.Length; i++)
            {
                int backslashes = 0;
                while (i < arg.Length && arg[i] == '\\')
                {
                    backslashes++;
                    i++;
                }

                if (i == arg.Length)
                {
                    sb.Append('\\', backslashes * 2);
                    break;
                }
                else if (arg[i] == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                }
                else
                {
                    sb.Append('\\', backslashes);
                    sb.Append(arg[i]);
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

}}