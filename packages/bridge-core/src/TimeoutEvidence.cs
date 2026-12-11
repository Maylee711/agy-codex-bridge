using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace AgyCodexBridge
{
    internal static class TimeoutEvidence
    {
        private static readonly Regex Session = new Regex(
            @"(?:\bconversationID\s*=\s*""?|\bcascade_id:)([0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12})\b",
            RegexOptions.IgnoreCase);

        public static void FromAgyLog(string path, InvokeResult result)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (string.IsNullOrEmpty(result.SessionId) &&
                            (line.Contains("Print mode: starting") || line.Contains("SEND_USER_CASCADE_MESSAGE_LATENCY")))
                        {
                            var match = Session.Match(line);
                            if (match.Success) result.SessionId = match.Groups[1].Value;
                        }

                        int error = line.IndexOf("Run: attempt ", StringComparison.OrdinalIgnoreCase);
                        if (error >= 0 && line.IndexOf(" failed", error, StringComparison.OrdinalIgnoreCase) >= 0)
                            result.LastBackendError = Summary(line.Substring(error));
                        else if (line.Length > 0 && (line[0] == 'E' || line[0] == 'F') && line.Contains("] "))
                            result.LastBackendError = Summary(line.Substring(line.IndexOf("] ", StringComparison.Ordinal) + 2));
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static string Summary(string value)
        {
            string text = Regex.Replace(value.Trim(), @"(?i)(Bearer\s+|(?:access_token|api_key|refresh_token|token)\s*[=:]\s*)[^\s&,;]+", "$1[redacted]");
            return text.Length <= 600 ? text : text.Substring(0, 600) + "...";
        }

        public static void Complete(InvokeResult result, int seconds, string fallback)
        {
            result.TimedOut = true;
            result.Success = false;
            if (string.IsNullOrEmpty(result.LastBackendError) && !string.IsNullOrWhiteSpace(fallback))
            {
                string[] lines = fallback.Trim().Split('\n');
                result.LastBackendError = Summary(lines[lines.Length - 1]);
            }
            string backend = result.Agent.Backend == BackendKind.Agy ? "Antigravity" : "Codex";
            result.ErrorMessage = backend + " 执行超时（>" + seconds + "s）。" +
                (string.IsNullOrEmpty(result.LastBackendError)
                 ? "到达时限前没有取得后端错误。"
                 : "最近的后端诊断：" + result.LastBackendError);
        }
    }
}
