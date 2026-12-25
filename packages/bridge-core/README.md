# `bridge-core` v3.4.1 — 核心原生桥接引擎

零外部依赖的 Windows 原生三端跨模型协作引擎（纯 C# `.NET Framework 4.x` 编译，无需安装 .NET SDK、Node.js 或 Python），负责打通本机 **Google Antigravity (`agy.exe`)**、**OpenAI Codex (`codex.exe`)** 与 **DeepSeek Harness (`DeepSeek Harness.exe`)**。

## 核心能力

- **独立常驻服务与 MCP Stdio Server (`service` / `mcp`)**：支持 Content-Length 与 NDJSON 两种 JSON-RPC 帧格式，暴露 **11 个 v3 协作工具**（并通过 `mcp --legacy` 保留 6 个旧版兼容接口）。
- **三端原生目录与低→高严格排序 (`doctor` / `models`)**：
  - `agy`：实时调用 `agy models`，仅输出真实观察到的原生档位，`model_families` 与 `models` 均严格低→高排序；
  - `codex`：监听 `models_cache.json` 指纹，默认过滤 `visibility="hide"` 隐藏模型（显式指定仍兼容），按单模型原生档位附原生显示名输出，支持可选 `codex_effort_filter`；
  - `dsh`：动态解析 `REASONING_EFFORTS` 与 `DEFAULT_MODELS`，严格按对象块完整性校验输出原生 4 档（`off → low → high → max`），部分解析失败时显式降级不污染缓存；
  - 内嵌 `selection_policy` 契约，配合三端四大铁律实现两步精准选型与严禁私自改档。
- **SQLite WAL 持久化与隔离交付**：基于 `winsqlite3.dll` 的任务队列、事件流、项目协作与断点恢复；默认 `smart` 隔离副本写入，支持 `max_auto_repair_rounds`（默认示例 `0`，彻底关闭后台静默自修并保留隔离副本）。
- **免打扰与工程加固**：
  - 彻底移除 Windows 桌面弹窗通知（`Notice()` 空实现、删除 `notify.ps1`、`bridge_system` 恒报 `notifications_enabled: false`）；
  - `GetFinalPathNameByHandleW` 真实路径解析、Windows Job Object 进程树隔离、密钥脱敏以及有界异步管道 RPC 超时（`BRIDGE_RPC_TIMEOUT_MS`）。

## 编译方式

在 Windows PowerShell 中直接运行：

```powershell
.\build.ps1
```

默认输出至 `.\bin\agy-codex-bridge.exe`、`.\bin\bridge.cmd` 与 `.\bin\settings.example.json`；也可指定输出目录：

```powershell
.\build.ps1 -OutDir "$env:LOCALAPPDATA\agy-codex-bridge\bin"
```

## CLI 命令行用法

```powershell
# 1. 查询版本与常驻服务健康状态
.\bin\bridge.cmd version
.\bin\bridge.cmd system --action verify_runtime

# 2. 查询三端 CLI 路径、实时可用模型与原生思考强度档位
.\bin\bridge.cmd doctor

# 3. 提交隔离写入或只读审核任务
.\bin\bridge.cmd submit -m <model_id> -e high --mode write -w "D:\MyProject" -p "帮我实现用户导出 CSV 接口并跑通单测"
.\bin\bridge.cmd submit -m <model_id> -e high --mode read-only -w "D:\MyProject" -p "分析连接池在高并发下是否存在泄漏风险"

# 4. 查询任务状态与最近会话
.\bin\bridge.cmd status -j <job_id> -w "D:\MyProject"
.\bin\bridge.cmd list -w "D:\MyProject"
```
