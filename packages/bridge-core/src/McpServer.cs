using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AgyCodexBridge
{
    /// <summary>
    /// 极简去角色化 MCP Stdio 服务端：提供 bridge_list_models、bridge_invoke 与 bridge_last_session。
    /// </summary>
    public sealed class McpServer
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        private bool _useContentLengthFraming = false;

        public int Run()
        {
            Stream stdin = Console.OpenStandardInput();
            Stream stdout = Console.OpenStandardOutput();

            while (true)
            {
                bool usedHeader;
                string rawMessage = ReadFrame(stdin, out usedHeader);
                if (rawMessage == null) break;
                if (string.IsNullOrWhiteSpace(rawMessage)) continue;

                _useContentLengthFraming = usedHeader;

                JsonNode req;
                if (!JsonNode.TryParse(rawMessage, out req) || req.Kind != JsonKind.Object)
                {
                    WriteError(stdout, JsonNode.Null(), -32700, "JSON 解析错误");
                    continue;
                }

                string method = req.GetString("method", "");
                JsonNode idNode = req["id"];

                try
                {
                    HandleMessage(stdout, method, idNode, req["params"]);
                }
                catch (Exception ex)
                {
                    LogStderr("MCP 内部异常: " + ex.Message);
                    if (idNode != null)
                    {
                        WriteError(stdout, idNode, -32603, "内部执行错误: " + ex.Message);
                    }
                }
            }
            return 0;
        }

        private void HandleMessage(Stream stdout, string method, JsonNode idNode, JsonNode paramNode)
        {
            if (idNode == null) return;

            switch (method)
            {
                case "initialize":
                    string clientProto = paramNode != null ? paramNode.GetString("protocolVersion", "2024-11-05") : "2024-11-05";
                    string negotiatedProto = (clientProto == "2025-03-26" || clientProto == "2025-06-18" || clientProto == "2024-11-05")
                        ? clientProto
                        : "2024-11-05";

                    var initResult = JsonNode.Obj()
                        .Set("protocolVersion", negotiatedProto)
                        .Set("capabilities", JsonNode.Obj()
                            .Set("tools", JsonNode.Obj().Set("listChanged", false)))
                        .Set("serverInfo", JsonNode.Obj()
                            .Set("name", "agy-codex-bridge")
                            .Set("version", "2.0.0"));
                    WriteResult(stdout, idNode, initResult);
                    break;

                case "ping":
                    WriteResult(stdout, idNode, JsonNode.Obj());
                    break;

                case "resources/list":
                    WriteResult(stdout, idNode, JsonNode.Obj().Set("resources", JsonNode.Arr()));
                    break;

                case "prompts/list":
                    WriteResult(stdout, idNode, JsonNode.Obj().Set("prompts", JsonNode.Arr()));
                    break;

                case "tools/list":
                    WriteResult(stdout, idNode, JsonNode.Obj().Set("tools", BuildToolsList()));
                    break;

                case "tools/call":
                    HandleToolCall(stdout, idNode, paramNode ?? JsonNode.Obj());
                    break;

                default:
                    WriteError(stdout, idNode, -32601, "未支持的 MCP 方法: " + method);
                    break;
            }
        }

        private JsonNode BuildToolsList()
        {
            var tools = JsonNode.Arr();

            // 工具 1: bridge_list_models
            tools.Add(JsonNode.Obj()
                .Set("name", "bridge_list_models")
                .Set("description", "查询双端模型清单。models_source 标明 live、cache 或 unavailable，models_as_of_utc 为查询或缓存更新时间。清单不代表实时容量；仅列出已知 supported_efforts，未知时标为 unknown。")
                .Set("annotations", JsonNode.Obj()
                    .Set("readOnlyHint", true)
                    .Set("destructiveHint", false)
                    .Set("idempotentHint", true)
                    .Set("openWorldHint", false))
                .Set("inputSchema", JsonNode.Obj()
                    .Set("type", "object")
                    .Set("properties", JsonNode.Obj())));

            // 工具 2: bridge_invoke
            tools.Add(JsonNode.Obj()
                .Set("name", "bridge_invoke")
                .Set("description", "直接调用对端模型（Antigravity/Gemini/Claude/Orchestrator 或 Codex/GPT）完成任意指定任务或解答问题。调用前必须先向用户确认模型（model）与思考强度（effort；若目标模型 effort_configurable=false 如 Orchestrator 系列，无需询问强度，直接传 'default' 或留空）。支持传入 session_id 与上一次会话无缝续聊。")
                .Set("inputSchema", JsonNode.Obj()
                    .Set("type", "object")
                    .Set("required", JsonNode.Arr("model", "mode", "workspace", "prompt"))
                    .Set("properties", JsonNode.Obj()
                        .Set("model", Prop("string", "经用户确认的具体模型 ID（以 bridge_list_models 实时返回的最新模型 ID 为准，严禁未询问用户擅自填默认值）"))
                        .Set("effort", Prop("string", "经用户确认的思考强度档位（按模型的 supported_efforts 传入；若模型 effort_configurable=false 如 Orchestrator 系列，传 'default' 或省略）"))
                        .Set("mode", PropEnum("由主模型根据任务意图自动决定：需写代码/改文件/执行命令完成任务填 'write'；仅只读分析/解答/查看代码不改文件填 'read-only'", "write", "read-only"))
                        .Set("workspace", Prop("string", "目标项目工作区的绝对路径"))
                        .Set("prompt", Prop("string", "交给对端模型执行的完整任务说明与必要上下文"))
                        .Set("session_id", Prop("string", "可选：传入上一次调用返回的 session_id 可在原上下文基础上继续追问或微调"))
                        .Set("timeout_seconds", Prop("integer", "超时时间（秒，默认 900）")))));

            // 工具 3: bridge_last_session
            tools.Add(JsonNode.Obj()
                .Set("name", "bridge_last_session")
                .Set("description", "读取指定工作区最近一次跨端调用的 session_id、模型信息与返回结果，便于续接上下文。")
                .Set("annotations", JsonNode.Obj()
                    .Set("readOnlyHint", true)
                    .Set("destructiveHint", false)
                    .Set("idempotentHint", true)
                    .Set("openWorldHint", false))
                .Set("inputSchema", JsonNode.Obj()
                    .Set("type", "object")
                    .Set("required", JsonNode.Arr("workspace"))
                    .Set("properties", JsonNode.Obj()
                        .Set("workspace", Prop("string", "目标工作区绝对路径"))
                        .Set("invocation_id", Prop("string", "可选：指定调用记录目录名；留空返回最近一次")))));

            return tools;
        }

        private void HandleToolCall(Stream stdout, JsonNode idNode, JsonNode paramNode)
        {
            string toolName = paramNode.GetString("name", "");
            JsonNode args = paramNode["arguments"] ?? JsonNode.Obj();

            int depth = BackendRunner.GetCurrentBridgeDepth();
            if (toolName == "bridge_invoke" && depth >= 1 && !args.GetBool("allow_nested", false))
            {
                SendToolResult(stdout, idNode, JsonNode.Obj()
                    .Set("error", "RECURSION_BLOCKED")
                    .Set("message", "当前已处于跨模型委托子任务中（depth=" + depth + "），禁止再次嵌套向外调用桥接工具。请直接在本地完成任务。")
                    .ToJson(true), true);
                return;
            }

            switch (toolName)
            {
                case "bridge_list_models":
                    {
                        JsonNode report = BinaryLocator.BuildDoctorReport();
                        SendToolResult(stdout, idNode, report.ToJson(true), false);
                        break;
                    }

                case "bridge_last_session":
                    {
                        string ws = args.GetString("workspace", Environment.CurrentDirectory);
                        string invId = args.GetString("invocation_id", "");
                        JsonNode info = BackendRunner.GetLatestInvocation(ws, invId);
                        SendToolResult(stdout, idNode, info.ToJson(true), false);
                        break;
                    }

                case "bridge_invoke":
                    {
                        string modelStr = args.GetString("model", "").Trim();
                        string effortStr = args.GetString("effort", "").Trim();
                        string promptStr = args.GetString("prompt", "").Trim();

                        if (string.IsNullOrEmpty(modelStr))
                        {
                            SendToolResult(stdout, idNode, JsonNode.Obj()
                                .Set("error", "MISSING_MODEL")
                                .Set("message", "调用对端前必须先让用户选定具体模型（model）！")
                                .ToJson(true), true);
                            break;
                        }

                        if (string.IsNullOrEmpty(promptStr))
                        {
                            SendToolResult(stdout, idNode, JsonNode.Obj()
                                .Set("error", "EMPTY_PROMPT")
                                .Set("message", "prompt 不能为空。")
                                .ToJson(true), true);
                            break;
                        }

                        AgentSpec agent;
                        try { agent = AgentSpec.Parse(modelStr, effortStr); }
                        catch (ArgumentException ex)
                        {
                            SendToolResult(stdout, idNode, JsonNode.Obj()
                                .Set("error", "INVALID_MODEL_EFFORT")
                                .Set("message", ex.Message).ToJson(true), true);
                            break;
                        }

                        // 对 Codex 多档位模型，若仍未提供 effort 则提示先确认思考强度
                        if (agent.Backend == BackendKind.Codex && string.IsNullOrEmpty(effortStr) && modelStr.IndexOf('@') < 0)
                        {
                            SendToolResult(stdout, idNode, JsonNode.Obj()
                                .Set("error", "MISSING_EFFORT")
                                .Set("message", "该模型支持多档思考强度，请先让用户确认思考强度（effort）后再调用。")
                                .ToJson(true), true);
                            break;
                        }

                        var req = new InvokeRequest
                        {
                            Agent = agent,
                            Mode = ModeHelper.ParseMode(args.GetString("mode", "write")),
                            WorkspaceDir = args.GetString("workspace", Environment.CurrentDirectory),
                            Prompt = promptStr,
                            SessionId = args.GetString("session_id", null),
                            TimeoutSeconds = args.GetInt("timeout_seconds", 900)
                        };

                        InvokeResult res = BackendRunner.Invoke(req, LogStderr);
                        SendToolResult(stdout, idNode, res.ToJsonNode().ToJson(true), !res.Success);
                        break;
                    }

                default:
                    WriteError(stdout, idNode, -32602, "未知工具名称: " + toolName);
                    break;
            }
        }

        private static JsonNode Prop(string type, string desc)
        {
            return JsonNode.Obj()
                .Set("type", type)
                .Set("description", desc);
        }

        private static JsonNode PropEnum(string desc, params string[] values)
        {
            var arr = JsonNode.Arr();
            for (int i = 0; i < values.Length; i++) arr.Add(values[i]);
            return JsonNode.Obj()
                .Set("type", "string")
                .Set("enum", arr)
                .Set("description", desc);
        }

        private void SendToolResult(Stream stdout, JsonNode idNode, string textPayload, bool isError)
        {
            var result = JsonNode.Obj()
                .Set("content", JsonNode.Arr(
                    JsonNode.Obj()
                        .Set("type", "text")
                        .Set("text", textPayload ?? "")))
                .Set("isError", isError);
            WriteResult(stdout, idNode, result);
        }

        private void WriteResult(Stream stdout, JsonNode idNode, JsonNode resultNode)
        {
            var msg = JsonNode.Obj()
                .Set("jsonrpc", "2.0")
                .Set("id", idNode)
                .Set("result", resultNode);
            WriteFrame(stdout, msg.ToJson(false));
        }

        private void WriteError(Stream stdout, JsonNode idNode, int code, string message)
        {
            var msg = JsonNode.Obj()
                .Set("jsonrpc", "2.0")
                .Set("id", idNode ?? JsonNode.Null())
                .Set("error", JsonNode.Obj()
                    .Set("code", code)
                    .Set("message", message));
            WriteFrame(stdout, msg.ToJson(false));
        }

        private void WriteFrame(Stream stdout, string jsonLine)
        {
            byte[] body = Utf8NoBom.GetBytes(jsonLine);
            if (_useContentLengthFraming)
            {
                byte[] header = Encoding.ASCII.GetBytes("Content-Length: " + body.Length + "\r\n\r\n");
                stdout.Write(header, 0, header.Length);
                stdout.Write(body, 0, body.Length);
            }
            else
            {
                stdout.Write(body, 0, body.Length);
                stdout.WriteByte((byte)'\n');
            }
            stdout.Flush();
        }

        private static string ReadFrame(Stream stdin, out bool usedHeader)
        {
            usedHeader = false;
            var lineBuf = new List<byte>(256);

            while (true)
            {
                int b = stdin.ReadByte();
                if (b == -1)
                {
                    if (lineBuf.Count == 0) return null;
                    return Utf8NoBom.GetString(lineBuf.ToArray()).Trim();
                }

                if (b == '\n')
                {
                    string firstLine = Utf8NoBom.GetString(lineBuf.ToArray()).Trim('\r', ' ', '\t', '\uFEFF');
                    lineBuf.Clear();
                    if (string.IsNullOrEmpty(firstLine)) continue;

                    if (firstLine.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        usedHeader = true;
                        int contentLength = int.Parse(firstLine.Substring("Content-Length:".Length).Trim());
                        while (true)
                        {
                            string headerLine = ReadAsciiLine(stdin);
                            if (headerLine == null || headerLine.Length == 0) break;
                        }
                        byte[] payload = new byte[contentLength];
                        int readTotal = 0;
                        while (readTotal < contentLength)
                        {
                            int n = stdin.Read(payload, readTotal, contentLength - readTotal);
                            if (n <= 0) break;
                            readTotal += n;
                        }
                        return Utf8NoBom.GetString(payload, 0, readTotal);
                    }

                    return firstLine;
                }
                else
                {
                    lineBuf.Add((byte)b);
                }
            }
        }

        private static string ReadAsciiLine(Stream s)
        {
            var buf = new List<byte>(64);
            while (true)
            {
                int b = s.ReadByte();
                if (b == -1) return buf.Count == 0 ? null : Encoding.ASCII.GetString(buf.ToArray()).Trim('\r');
                if (b == '\n') return Encoding.ASCII.GetString(buf.ToArray()).Trim('\r');
                buf.Add((byte)b);
            }
        }

        private static void LogStderr(string msg)
        {
            try
            {
                Console.Error.WriteLine(msg);
                Console.Error.Flush();
            }
            catch { }
        }
    }
}
