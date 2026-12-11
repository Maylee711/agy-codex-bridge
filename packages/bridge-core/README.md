# `bridge-core` — 核心原生桥接引擎

零外部依赖的 Windows 原生双向跨模型调用引擎（纯 C# `.NET Framework 4.x` 编译，无需安装 .NET SDK、Node.js 或 Python），负责打通本机 **Google Antigravity (`agy.exe`)** 与 **OpenAI Codex (`codex.exe`)**。

## 核心能力

- **MCP Stdio Server (`mcp`)**：原生支持 Content-Length 与 NDJSON 两种 JSON-RPC 帧格式，暴露 `bridge_list_models`、`bridge_invoke`、`bridge_last_session` 三个工具。
- **动态模型探测 (`doctor` / `models`)**：实时调用 `agy models` 并读取 Codex `models_cache.json`，自动识别多档位模型与固定档位模型，实时查询失败时平滑回退本地缓存。
- **精细权限与续聊**：支持 `write` 与 `read-only` 权限切换，支持 `session_id` 跨轮次续聊（底层自动对接 `agy --resume` 与 `codex exec resume`）。
- **Windows 工程级加固**：
  - `GetFinalPathNameByHandleW` 解析真实物理路径，消除 NTFS Junction/ReparsePoint 导致的 Codex 路径报错；
  - 超过 6000 字符的超长 Prompt 自动落盘为 `prompt.md` 交对端读取，彻底规避 Windows 命令行长度限制；
  - `AGY_CODEX_BRIDGE_DEPTH` 深度拦截 + 调用 Codex 时动态禁用自身 MCP，防止双向递归套娃；
  - 超时自动调用 `taskkill /T /F` 清理子进程树，并从后端日志中提取脱敏诊断与未完成会话 ID。

## 编译方式

在 Windows PowerShell 中直接运行：

```powershell
.\build.ps1
```

默认输出至 `.\bin\agy-codex-bridge.exe` 与 `.\bin\bridge.cmd`；也可指定输出目录：

```powershell
.\build.ps1 -OutDir "$env:LOCALAPPDATA\agy-codex-bridge\bin"
```

## CLI 命令行用法

```powershell
# 1. 查询双端 CLI 路径、实时可用模型与思考强度档位
.\bin\bridge.cmd doctor

# 2. 直接调用对端完成任务（write 模式，改代码并验证）
.\bin\bridge.cmd invoke -m <model_id> -e high --mode write -w "D:\MyProject" -p "帮我实现用户导出 CSV 接口并跑通单测"

# 3. 只读咨询或代码审查（read-only 模式，不修改业务文件）
.\bin\bridge.cmd invoke -m <model_id> -e high --mode read-only -w "D:\MyProject" -p "分析连接池在高并发下是否存在泄漏风险"

# 4. 携带 session_id 继续多轮对话
.\bin\bridge.cmd invoke -m <model_id> -e medium --mode write -w "D:\MyProject" -s "<session_id>" -p "把表头改成中文"

# 5. 查询最近一次调用记录
.\bin\bridge.cmd status -w "D:\MyProject"
```
