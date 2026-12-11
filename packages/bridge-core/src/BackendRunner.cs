using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace AgyCodexBridge
{
    /// <summary>
    /// 通用去角色化双端调用引擎：支持任意单次任务完成（write / read-only）与 session_id 上下文续聊。
    /// </summary>
    public static class BackendRunner
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        public static InvokeResult Invoke(InvokeRequest req, Action<string> progressLog = null)
        {
            var sw = Stopwatch.StartNew();
            string workspace = string.IsNullOrWhiteSpace(req.WorkspaceDir)
                ? Environment.CurrentDirectory
                : Path.GetFullPath(req.WorkspaceDir);
            Directory.CreateDirectory(workspace);
            workspace = BinaryLocator.ResolveRealPath(workspace);

            string invDir = EnsureInvocationDir(workspace);
            string fullPrompt = BuildDelegationPrompt(req, workspace);
            string promptFile = Path.Combine(invDir, "prompt.md");
            File.WriteAllText(promptFile, fullPrompt, Utf8NoBom);

            if (progressLog != null)
            {
                progressLog(string.Format("[Bridge] 调用 {0} [mode={1}] (工作区: {2})",
                    req.Agent.DisplayLabel, ModeHelper.ToLowerName(req.Mode), workspace));
            }

            InvokeResult result = req.Agent.Backend == BackendKind.Agy
                ? RunAgy(req, workspace, invDir, fullPrompt, promptFile)
                : RunCodex(req, workspace, invDir, fullPrompt);

            sw.Stop();
            if (result.DurationSeconds <= 0.01)
            {
                result.DurationSeconds = sw.Elapsed.TotalSeconds;
            }
            result.WorkspaceDir = workspace;
            result.InvocationDir = invDir;

            File.WriteAllText(Path.Combine(invDir, "response.md"), result.ResponseText ?? "", Utf8NoBom);
            File.WriteAllText(Path.Combine(invDir, "result.json"), result.ToJsonNode().ToJson(true), Utf8NoBom);

            if (progressLog != null)
            {
                string st = result.Success ? "完成" : ("失败: " + result.ErrorMessage);
                progressLog(string.Format("[Bridge] {0} 返回 ({1:F1}s) -> {2}",
                    req.Agent.DisplayLabel, result.DurationSeconds, st));
            }

            return result;
        }

        public static JsonNode GetLatestInvocation(string workspaceDir, string invocationId = null)
        {
            string ws = string.IsNullOrWhiteSpace(workspaceDir)
                ? Environment.CurrentDirectory
                : BinaryLocator.ResolveRealPath(Path.GetFullPath(workspaceDir));

            string invRoot = Path.Combine(ws, ".bridge", "invocations");
            if (!Directory.Exists(invRoot))
            {
                return JsonNode.Obj()
                    .Set("found", false)
                    .Set("message", "当前工作区尚无跨端调用记录: " + ws);
            }

            string targetDir = null;
            if (!string.IsNullOrWhiteSpace(invocationId))
            {
                string cand = Path.Combine(invRoot, invocationId.Trim());
                if (Directory.Exists(cand)) targetDir = cand;
            }
            else
            {
                string[] dirs = Directory.GetDirectories(invRoot);
                if (dirs.Length > 0)
                {
                    Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                    targetDir = dirs[dirs.Length - 1];
                }
            }

            if (string.IsNullOrEmpty(targetDir))
            {
                return JsonNode.Obj()
                    .Set("found", false)
                    .Set("message", "未找到指定调用记录");
            }

            string resFile = Path.Combine(targetDir, "result.json");
            JsonNode parsed;
            if (File.Exists(resFile) && JsonNode.TryParse(File.ReadAllText(resFile, Utf8NoBom), out parsed))
            {
                parsed.Set("found", true);
                return parsed;
            }

            return JsonNode.Obj()
                .Set("found", true)
                .Set("invocation_dir", targetDir);
        }

        private static string EnsureInvocationDir(string workspace)
        {
            string bridgeDir = Path.Combine(workspace, ".bridge");
            Directory.CreateDirectory(bridgeDir);
            string gitignore = Path.Combine(bridgeDir, ".gitignore");
            if (!File.Exists(gitignore))
            {
                File.WriteAllText(gitignore, "*\n", Utf8NoBom);
            }
            string id = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            string dir = Path.Combine(bridgeDir, "invocations", id);
            Directory.CreateDirectory(dir);
            return BinaryLocator.ResolveRealPath(dir);
        }

        private static string BuildDelegationPrompt(InvokeRequest req, string workspace)
        {
            var sb = new StringBuilder(1024);
            sb.AppendLine("# 跨模型委托任务 (Antigravity <-> Codex Bridge)");
            sb.AppendLine();
            sb.AppendLine("- **目标工作区**: `" + workspace + "`");
            if (req.Mode == AccessMode.Write)
            {
                sb.AppendLine("- **执行权限**: `WRITE`（允许并鼓励你直接在工作区内创建/修改代码文件、运行必要的验证命令，一步到位完成任务，无需反问或等待额外审批；请勿改动 `.bridge/` 目录）");
            }
            else
            {
                sb.AppendLine("- **执行权限**: `READ-ONLY`（仅在工作区内进行只读查看、分析、解答或给出建议，请勿修改任何业务文件）");
            }
            sb.AppendLine("- **防环路边界**: 你当前正在处理来自对端 Agent 的直接委托调用，请直接在本地独立完成下述任务并给出清晰完整的回复，**严禁**再次调用任何跨端桥接工具（`bridge_*`）向外二次转发。除用户另有规定外，默认使用简体中文回复。");
            sb.AppendLine();
            sb.AppendLine("## 任务要求");
            sb.AppendLine((req.Prompt ?? "").Trim());
            return sb.ToString();
        }

        private static InvokeResult RunAgy(InvokeRequest req, string workspace, string invDir, string fullPrompt, string promptFile)
        {
            var res = new InvokeResult
            {
                Agent = req.Agent,
                Mode = req.Mode
            };

            string agyBin = BinaryLocator.ResolveAgyBinary();
            if (string.IsNullOrEmpty(agyBin))
            {
                res.Success = false;
                res.ErrorMessage = "未找到 agy.exe，请确认 Antigravity CLI 已安装或设置环境变量 AGY_BIN。";
                return res;
            }

            var args = new List<string>();
            string backendLog = Path.Combine(invDir, "agy.cli.log");
            args.Add("--log-file");
            args.Add(backendLog);
            args.Add("--output-format");
            args.Add("json");
            args.Add("--add-dir");
            args.Add(invDir);

            if (req.Mode == AccessMode.Write)
            {
                args.Add("--mode");
                args.Add("accept-edits");
                args.Add("--dangerously-skip-permissions");
            }
            else
            {
                args.Add("--mode");
                args.Add("plan");
                args.Add("--dangerously-skip-permissions");
            }

            if (!string.IsNullOrWhiteSpace(req.Agent.Model))
            {
                args.Add("--model");
                args.Add(req.Agent.Model);
            }
            else if (!string.IsNullOrWhiteSpace(req.Agent.Effort))
            {
                // agy CLI 中所有具体模型 ID（含带档位后缀模型与 Orchestrator 系列）均拒绝同时传入 --effort；
                // 仅在未指定具体 --model 时传递 --effort
                args.Add("--effort");
                args.Add(req.Agent.Effort);
            }

            if (!string.IsNullOrWhiteSpace(req.SessionId))
            {
                args.Add("--resume");
                args.Add(req.SessionId.Trim());
            }

            string cliPrompt = fullPrompt.Length <= 6000
                ? fullPrompt
                : ("请使用文件读取工具完整阅读委托任务文件 `" + promptFile + "`，并直接按其中的任务要求完成工作后输出完整回复。");
            args.Add("--print=" + cliPrompt);

            ProcOutput procOut = ExecuteProcess(agyBin, BuildArgumentString(args), workspace, null, req.TimeoutSeconds);

            File.WriteAllText(Path.Combine(invDir, "raw.stdout.log"), procOut.Stdout ?? "", Utf8NoBom);
            if (!string.IsNullOrWhiteSpace(procOut.Stderr))
            {
                File.WriteAllText(Path.Combine(invDir, "raw.stderr.log"), procOut.Stderr, Utf8NoBom);
            }

            if (procOut.TimedOut)
            {
                res.SessionId = req.SessionId;
                foreach (string line in procOut.Stdout.Split('\n'))
                {
                    JsonNode item;
                    if (JsonNode.TryParse(line.Trim(), out item) && item.Kind == JsonKind.Object)
                    {
                        res.SessionId = item.GetString("conversation_id", res.SessionId);
                        res.ResponseText = item.GetString("response", res.ResponseText);
                    }
                }
                TimeoutEvidence.FromAgyLog(backendLog, res);
                TimeoutEvidence.Complete(res, req.TimeoutSeconds, procOut.Stderr);
                return res;
            }

            JsonNode jsonResp = null;
            string[] lines = (procOut.Stdout ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string line = lines[i].Trim();
                JsonNode parsed;
                if (line.StartsWith("{") && JsonNode.TryParse(line, out parsed) && parsed.Kind == JsonKind.Object)
                {
                    if (parsed.Has("response") || parsed.Has("conversation_id") || parsed.Has("status"))
                    {
                        jsonResp = parsed;
                        break;
                    }
                }
            }

            if (jsonResp != null)
            {
                res.SessionId = jsonResp.GetString("conversation_id", req.SessionId ?? "");
                res.ResponseText = jsonResp.GetString("response", "").Trim();
                string status = jsonResp.GetString("status", "SUCCESS");
                if (jsonResp.Has("duration_seconds"))
                {
                    res.DurationSeconds = jsonResp["duration_seconds"].AsDouble(0.0);
                }
                res.Success = procOut.ExitCode == 0
                    && string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(res.ResponseText);
                if (!res.Success && string.IsNullOrEmpty(res.ErrorMessage))
                {
                    res.ErrorMessage = "agy 状态: " + status + " (ExitCode=" + procOut.ExitCode + ") " + FirstNonEmpty(procOut.Stderr, jsonResp.ToJson());
                }
            }
            else
            {
                res.SessionId = req.SessionId ?? "";
                res.ResponseText = (procOut.Stdout ?? "").Trim();
                res.Success = procOut.ExitCode == 0 && !string.IsNullOrEmpty(res.ResponseText);
                if (!res.Success)
                {
                    res.ErrorMessage = "agy 执行异常 (ExitCode=" + procOut.ExitCode + "): " + FirstNonEmpty(procOut.Stderr, procOut.Stdout);
                }
            }

            return res;
        }

        private static InvokeResult RunCodex(InvokeRequest req, string workspace, string invDir, string fullPrompt)
        {
            var res = new InvokeResult
            {
                Agent = req.Agent,
                Mode = req.Mode
            };

            string codexBin = BinaryLocator.ResolveCodexBinary();
            if (string.IsNullOrEmpty(codexBin))
            {
                res.Success = false;
                res.ErrorMessage = "未找到 codex.exe，请确认 OpenAI Codex 已安装或设置环境变量 CODEX_BIN。";
                return res;
            }

            bool isResume = !string.IsNullOrWhiteSpace(req.SessionId);
            var args = new List<string>();
            args.Add("exec");
            if (isResume)
            {
                args.Add("resume");
            }

            args.Add("--skip-git-repo-check");
            args.Add("-c");
            args.Add("mcp_servers.agy_codex_bridge.enabled=false");

            if (!isResume)
            {
                args.Add("-C");
                args.Add(workspace);
                args.Add("--add-dir");
                args.Add(invDir);
                args.Add("-s");
                args.Add(req.Mode == AccessMode.Write ? "workspace-write" : "read-only");
            }
            else
            {
                // 续接会话时通过 -c 动态同步当前请求的读写沙盒模式，支持先 read-only 分析再续聊 write 修改
                args.Add("-c");
                args.Add("sandbox_mode=\"" + (req.Mode == AccessMode.Write ? "workspace-write" : "read-only") + "\"");
            }

            if (!string.IsNullOrWhiteSpace(req.Agent.Model))
            {
                args.Add("-m");
                args.Add(req.Agent.Model);
            }

            if (!string.IsNullOrWhiteSpace(req.Agent.Effort))
            {
                args.Add("-c");
                args.Add("model_reasoning_effort=\"" + req.Agent.Effort + "\"");
            }

            args.Add("--json");

            if (isResume)
            {
                args.Add(req.SessionId.Trim());
            }

            args.Add("-");

            ProcOutput procOut = ExecuteProcess(codexBin, BuildArgumentString(args), workspace, fullPrompt, req.TimeoutSeconds);

            File.WriteAllText(Path.Combine(invDir, "raw.stdout.jsonl"), procOut.Stdout ?? "", Utf8NoBom);
            if (!string.IsNullOrWhiteSpace(procOut.Stderr))
            {
                File.WriteAllText(Path.Combine(invDir, "raw.stderr.log"), procOut.Stderr, Utf8NoBom);
            }


            string threadId = req.SessionId ?? "";
            string lastAgentMsg = "";
            string lastErrEvent = "";

            string[] lines = (procOut.Stdout ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (!line.StartsWith("{")) continue;
                JsonNode ev;
                if (!JsonNode.TryParse(line, out ev) || ev.Kind != JsonKind.Object) continue;

                string evType = ev.GetString("type", "");
                if (evType == "thread.started")
                {
                    string tid = ev.GetString("thread_id", "");
                    if (!string.IsNullOrEmpty(tid)) threadId = tid;
                }
                else if (evType == "item.completed")
                {
                    JsonNode item = ev["item"];
                    if (item != null && item.Kind == JsonKind.Object && item.GetString("type", "") == "agent_message")
                    {
                        lastAgentMsg = item.GetString("text", lastAgentMsg);
                    }
                }
                else if (evType == "error")
                {
                    lastErrEvent = ev.GetString("message", lastErrEvent);
                }
                else if (evType == "turn.failed")
                {
                    JsonNode errObj = ev["error"];
                    lastErrEvent = errObj != null ? errObj.GetString("message", ev.ToJson()) : ev.ToJson();
                }
            }

            res.SessionId = threadId;
            res.ResponseText = lastAgentMsg.Trim();
            if (procOut.TimedOut)
            {
                TimeoutEvidence.Complete(res, req.TimeoutSeconds, string.IsNullOrEmpty(lastErrEvent) ? procOut.Stderr : lastErrEvent);
                return res;
            }
            res.Success = procOut.ExitCode == 0 && !string.IsNullOrEmpty(res.ResponseText);
            if (!res.Success)
            {
                res.ErrorMessage = "codex 执行异常 (ExitCode=" + procOut.ExitCode + "): " + FirstNonEmpty(lastErrEvent, procOut.Stderr, procOut.Stdout);
            }

            return res;
        }

        private sealed class ProcOutput
        {
            public int ExitCode;
            public bool TimedOut;
            public string Stdout;
            public string Stderr;
        }

        private static ProcOutput ExecuteProcess(string fileName, string arguments, string workingDir, string stdinPayload, int timeoutSeconds)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Utf8NoBom,
                StandardErrorEncoding = Utf8NoBom
            };

            BinaryLocator.EnsureStandardUserEnv(psi);
            int currentDepth = GetCurrentBridgeDepth();
            psi.EnvironmentVariables["AGY_CODEX_BRIDGE_DEPTH"] = (currentDepth + 1).ToString();

            var output = new ProcOutput();
            using (var proc = new Process())
            {
                proc.StartInfo = psi;
                proc.Start();

                var stdout = new StringBuilder();
                var stderr = new StringBuilder();
                Task outTask = Capture(proc.StandardOutput, stdout);
                Task errTask = Capture(proc.StandardError, stderr);
                try
                {
                    if (!string.IsNullOrEmpty(stdinPayload))
                    {
                        byte[] bytes = Utf8NoBom.GetBytes(stdinPayload);
                        proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                        proc.StandardInput.BaseStream.Flush();
                    }
                    proc.StandardInput.Close();
                }
                catch
                {
                    // 忽略子进程提前退出
                }


                int timeoutMs = timeoutSeconds <= 0 ? -1 : timeoutSeconds * 1000;
                bool exited = proc.WaitForExit(timeoutMs);
                if (!exited)
                {
                    output.TimedOut = true;
                    KillProcessTree(proc.Id);
                    try { if (!proc.HasExited) proc.Kill(); } catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                }
                else
                {
                    proc.WaitForExit();
                    output.ExitCode = proc.ExitCode;
                }

                try { Task.WaitAll(new Task[] { outTask, errTask }, 5000); } catch { }
                lock (stdout) output.Stdout = stdout.ToString();
                lock (stderr) output.Stderr = stderr.ToString();
            }
            return output;
        }

        private static async Task Capture(StreamReader reader, StringBuilder buffer)
        {
            char[] chars = new char[4096];
            int count;
            while ((count = await reader.ReadAsync(chars, 0, chars.Length).ConfigureAwait(false)) > 0)
                lock (buffer) buffer.Append(chars, 0, count);
        }

        public static int GetCurrentBridgeDepth()
        {
            string raw = Environment.GetEnvironmentVariable("AGY_CODEX_BRIDGE_DEPTH");
            int d;
            if (!string.IsNullOrEmpty(raw) && int.TryParse(raw, out d) && d > 0)
                return d;
            return 0;
        }

        private static void KillProcessTree(int pid)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "taskkill.exe",
                    RedirectStandardInput = true,
                    Arguments = "/T /F /PID " + pid,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var p = Process.Start(psi))
                {
                    p.StandardInput.Close();
                    if (!p.WaitForExit(3000)) p.Kill();
                }
            }
            catch
            {
                // 忽略异常
            }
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

        private static string FirstNonEmpty(params string[] values)
        {
            for (int i = 0; i < values.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(values[i]))
                {
                    string s = values[i].Trim();
                    return s.Length > 600 ? (s.Substring(0, 600) + "...") : s;
                }
            }
            return "未知错误";
        }
    }
}
