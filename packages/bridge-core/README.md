# `bridge-core` v3.3.1 — 核心原生桥接引擎

零外部依赖的 Windows 原生双向跨模型协作引擎（纯 C# `.NET Framework 4.x` 编译，无需安装 .NET SDK、Node.js 或 Python），负责打通本机 **Google Antigravity (`agy.exe`)** 与 **OpenAI Codex (`codex.exe`)**。

## 核心能力

- **独立常驻服务与 MCP Stdio Server (`service` / `mcp`)**：支持 Content-Length 与 NDJSON 两种 JSON-RPC 帧格式，暴露 **11 个 v3 协作工具**（并通过 `mcp --legacy` 保留 6 个旧版兼容接口）。
- **SQLite WAL 持久化与并发队列**：内置基于 `winsqlite3.dll` 的任务索引、事件流、项目协作状态与断点恢复机制，短轮询/长轮询互不阻塞。
- **默认 `smart` 隔离写入与原子交付**：自动利用 Git Worktree 或 SHA-256 增量副本进行写任务隔离，支持同卷原子替换、竞争编辑冲突检测、冲突预览与综合稿、`undo` 撤销与中断恢复核验。
- **动态模型探测 (`doctor` / `models`)**：实时调用 `agy models` 并读取 Codex `models_cache.json`，自动识别多档位模型与固定档位模型，支持目录 TTL 缓存与推理缓存命中率统计。
- **Windows 工程级加固**：
  - `GetFinalPathNameByHandleW` 解析真实物理路径，消除 NTFS Junction/ReparsePoint 导致的路径偏差；
  - Windows Job Object 受管子进程树隔离、递归深度检测与高敏环境变量/密钥自动脱敏；
  - 后台转接提醒支持 Windows Toast / 托盘气泡通知（`notify.ps1`）。

## 编译方式

在 Windows PowerShell 中直接运行：

```powershell
.\build.ps1
```

默认输出至 `.\bin\agy-codex-bridge.exe`、`.\bin\bridge.cmd`、`.\bin\notify.ps1` 与 `.\bin\settings.example.json`；也可指定输出目录：

```powershell
.\build.ps1 -OutDir "$env:LOCALAPPDATA\agy-codex-bridge\bin"
```

## CLI 命令行用法

```powershell
# 1. 查询版本与常驻服务健康状态
.\bin\bridge.cmd version
.\bin\bridge.cmd system --action health

# 2. 查询双端 CLI 路径、实时可用模型与思考强度档位
.\bin\bridge.cmd doctor

# 3. 提交隔离写入或只读分析任务
.\bin\bridge.cmd submit -m <model_id> -e high --mode write -w "D:\MyProject" -p "帮我实现用户导出 CSV 接口并跑通单测"
.\bin\bridge.cmd submit -m <model_id> -e high --mode read-only -w "D:\MyProject" -p "分析连接池在高并发下是否存在泄漏风险"

# 4. 查询任务状态与最近会话
.\bin\bridge.cmd status -j <job_id> -w "D:\MyProject"
.\bin\bridge.cmd list -w "D:\MyProject"
```
