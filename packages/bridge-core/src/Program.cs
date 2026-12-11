using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AgyCodexBridge
{
    /// <summary>
    /// agy-codex-bridge v2.0 统一命令行与 MCP Server 入口（去角色化 · 通用自由委派版）。
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);

            if (args == null || args.Length == 0)
            {
                PrintHelp();
                return 0;
            }

            string cmd = args[0].Trim().ToLowerInvariant();
            var opts = ParseOptions(args, 1);

            try
            {
                switch (cmd)
                {
                    case "mcp":
                    case "mcp-server":
                        return new McpServer().Run();

                    case "doctor":
                    case "models":
                        Console.WriteLine(BinaryLocator.BuildDoctorReport().ToJson(true));
                        return 0;

                    case "invoke":
                    case "ask":
                    case "call":
                        return RunInvokeCli(opts);

                    case "status":
                    case "last":
                        {
                            string ws = GetOpt(opts, "workspace", "w", Environment.CurrentDirectory);
                            string invId = GetOpt(opts, "id", null, "");
                            Console.WriteLine(BackendRunner.GetLatestInvocation(ws, invId).ToJson(true));
                            return 0;
                        }

                    case "-h":
                    case "--help":
                    case "help":
                        PrintHelp();
                        return 0;

                    default:
                        Console.Error.WriteLine("未知子命令: " + cmd);
                        PrintHelp();
                        return 1;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("执行出错: " + ex.Message);
                return 1;
            }
        }

        private static int RunInvokeCli(Dictionary<string, string> opts)
        {
            int depth = BackendRunner.GetCurrentBridgeDepth();
            bool allowNested = string.Equals(GetOpt(opts, "allow-nested", null, "false"), "true", StringComparison.OrdinalIgnoreCase);
            if (depth >= 1 && !allowNested)
            {
                Console.Error.WriteLine("执行受阻 (RECURSION_BLOCKED): 当前会话已处于跨模型委托子任务中 (depth=" + depth + ")，禁止再次嵌套调用桥接 CLI。");
                return 3;
            }

            string model = GetOpt(opts, "model", "m", "");
            string effort = GetOpt(opts, "effort", "e", "");
            string modeStr = GetOpt(opts, "mode", null, "write");
            string prompt = LoadTextOrFile(
                GetOpt(opts, "prompt", "p", GetOpt(opts, "task", "t", GetOpt(opts, "_positional", null, ""))),
                GetOpt(opts, "prompt-file", null, ""));

            if (string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(prompt))
            {
                Console.Error.WriteLine("用法错误: invoke 需要显式指定 --model <模型ID> [--effort <思考强度>] --prompt \"<任务内容>\"");
                return 1;
            }

            AgentSpec parsedAgent = AgentSpec.Parse(model, effort);
            if (parsedAgent.Backend == BackendKind.Codex && string.IsNullOrWhiteSpace(effort) && model.IndexOf('@') < 0)
            {
                Console.Error.WriteLine("用法错误: Codex 模型需要指定 --effort <思考强度>");
                return 1;
            }

            var req = new InvokeRequest
            {
                Agent = parsedAgent,
                Mode = ModeHelper.ParseMode(modeStr),
                WorkspaceDir = GetOpt(opts, "workspace", "w", Environment.CurrentDirectory),
                Prompt = prompt,
                SessionId = GetOpt(opts, "session", "s", null),
                TimeoutSeconds = ParseInt(GetOpt(opts, "timeout", null, "900"), 900)
            };

            InvokeResult res = BackendRunner.Invoke(req, delegate(string msg) { Console.Error.WriteLine(msg); });
            Console.WriteLine(res.ToJsonNode().ToJson(true));
            return res.Success ? 0 : 2;
        }

        private static Dictionary<string, string> ParseOptions(string[] args, int startIdx)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var positional = new List<string>();

            for (int i = startIdx; i < args.Length; i++)
            {
                string a = args[i];
                if (a.StartsWith("--"))
                {
                    string key = a.Substring(2);
                    int eq = key.IndexOf('=');
                    if (eq > 0)
                    {
                        dict[key.Substring(0, eq)] = key.Substring(eq + 1);
                    }
                    else if (i + 1 < args.Length && !args[i + 1].StartsWith("-"))
                    {
                        dict[key] = args[++i];
                    }
                    else
                    {
                        dict[key] = "true";
                    }
                }
                else if (a.StartsWith("-") && a.Length == 2)
                {
                    string key = a.Substring(1);
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("-"))
                    {
                        dict[key] = args[++i];
                    }
                    else
                    {
                        dict[key] = "true";
                    }
                }
                else
                {
                    positional.Add(a);
                }
            }

            if (positional.Count > 0)
            {
                dict["_positional"] = string.Join(" ", positional.ToArray());
            }
            return dict;
        }

        private static string GetOpt(Dictionary<string, string> opts, string longKey, string shortKey, string fallback)
        {
            string val;
            if (!string.IsNullOrEmpty(longKey) && opts.TryGetValue(longKey, out val)) return val;
            if (!string.IsNullOrEmpty(shortKey) && opts.TryGetValue(shortKey, out val)) return val;
            return fallback;
        }

        private static string LoadTextOrFile(string inlineText, string filePath)
        {
            if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            {
                return File.ReadAllText(filePath, Encoding.UTF8);
            }
            return inlineText;
        }

        private static int ParseInt(string raw, int fallback)
        {
            int v;
            return int.TryParse(raw, out v) ? v : fallback;
        }

        private static void PrintHelp()
        {
            Console.WriteLine("Antigravity <-> Codex 双向通用桥接器 (v2.0.0)");
            Console.WriteLine();
            Console.WriteLine("用法:");
            Console.WriteLine("  agy-codex-bridge mcp                 启动标准 MCP Stdio Server（供 AGY 与 Codex 双向挂载）");
            Console.WriteLine("  agy-codex-bridge doctor              查询双端 CLI、模型清单来源、更新时间与已知档位");
            Console.WriteLine("  agy-codex-bridge invoke [选项]       直接调用指定模型完成任意任务（write 或 read-only）");
            Console.WriteLine("  agy-codex-bridge status [选项]       查看工作区最近一次调用的 session_id 与返回结果");
            Console.WriteLine();
            Console.WriteLine("invoke 选项:");
            Console.WriteLine("  --model, -m <id>         必填：目标模型 ID（通过 doctor 命令查看双端实时可用模型 ID）");
            Console.WriteLine("  --effort, -e <level>     必填：按 doctor 中具体模型的 supported_efforts 选择");
            Console.WriteLine("  --mode <write|read-only> 权限模式（默认 write 直接完成任务；只读问答/分析传 read-only）");
            Console.WriteLine("  --workspace, -w <dir>    目标工作区路径（默认当前目录）");
            Console.WriteLine("  --prompt, -p \"<text>\"    任务描述（或 --prompt-file <path>）");
            Console.WriteLine("  --session, -s <id>       可选：续接上一次调用返回的 session_id");
        }
    }
}
