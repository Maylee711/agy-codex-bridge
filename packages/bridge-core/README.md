# `bridge-core` v3.5.0 — 核心原生桥接引擎

零外部依赖的 Windows 原生三端跨模型协作引擎（纯 C# `.NET Framework 4.x` 编译，无需安装 .NET SDK、Node.js 或 Python），负责打通本机 **Google Antigravity (`agy.exe`)**、**OpenAI Codex (`codex.exe`)** 与 **DeepSeek Harness (`DeepSeek Harness.exe`)**。

## 核心能力（v3.5.0）

- **独立常驻服务与 MCP Stdio Server (`service` / `mcp`)**：支持 Content-Length 与 NDJSON 两种 JSON-RPC 帧格式，暴露 **11 个 v3 协作工具**（并通过 `mcp --legacy` 保留 6 个旧版兼容接口），RPC 握手校验 `BaseDir` 实例一致性。
- **任意缺端自动降级与余下两两互通**：统一基于真实二进制可用性检测三端安装状态；任一后端未安装或专属目录失效时自动标记 `installed: false`、清空目录并快速返回结构化 `BACKEND_NOT_INSTALLED`，其余两款已安装客户端照常双向互通（`doctor` 与 `bridge_system` 实时输出 `available_backends`、`unavailable_backends` 与 `active_bridges`）。
- **三端原生目录、低→高严格排序与非阻塞单飞刷新 (`doctor` / `models`)**：
  - `agy` / `codex` / `dsh` 均按单模型原生真源严格低→高排序，内嵌 `selection_policy`（含 `skip_uninstalled_backends: true`）；
  - 目录刷新采用带代次顺序提交保护的非阻塞 singleflight + stale-while-revalidate 机制，外部 CLI 探测移出 `CatalogLock`，最终 SQLite 代次复核与落库在同一锁序下原子执行，缺失 Codex 启用短负缓存，服务退出前有界等待在途探测收敛（最长 9.5 秒）。
- **白名单配置热重载、EXE+ASAR 密码学信任与便携化**：
  - 仅对安全白名单运行期键（`max_auto_repair_rounds`、`codex_effort_filter`、`catalog_ttl_seconds` 等）启用内容校验热重载：运行期缺失/损坏时保留上一份有效配置（默认配置下保持 `0`），启动期损坏时强制兜底为 `0`、冻结排队任务（普通独立任务可修复重启后经 `bridge_resume` 恢复，独立或项目排队 `local_merge` 任务可经 `bridge_artifacts(action="retry_merge")` 或项目续跑实现零模型调用纯本地恢复，且 `QueueMerge` 失败时回滚保留恢复标记）并拦截调度直至修复重启（`restart_required: true`）；`validation`、二进制路径、目录与哈希策略锁定在启动期，防止事务中途漂移；
  - 支持 `BRIDGE_V3_BASE` 回退 `%LOCALAPPDATA%\AgyCodexBridge\v3`（拒绝磁盘根目录），全链校验祖先与 `jobs/` 重解析点，且仅对桥接专属子目录尝试施加私有 ACL（既有目录 ACL 失败时记录 `HealthError` 告警）而不改写既有父目录 ACL；三端宿主发现目录统一遵循 `settings.json > 环境变量 > 当前安装清单 manifest.host_roots > 默认路径`；注册表发现的自定义 DSH 安装路径须同时通过 WinTrust 验证链直接提取的发布者签名（严格 `CN`+`O`，缓存绑定 EXE SHA-256）与 Electron PE 内嵌 `ElectronAsar/INTEGRITY` 的头部及全归档文件分块 SHA-256 校验（标准 OS 安装路径与显式 `dsh_bin` 沿用路径信任，配置 `dsh_sha256` / `dsh_asar_sha256` 时优先执行显式摘要固定；ASAR 外部 `unpacked`/`link` 及验证至启动间窗口属于 Windows 用户态目录权限边界）。
  - `bridge_system` 动作字段边界：`health` / `verify_runtime` / `prune` 返回完整健康、三端严格结构 `sync_status`（TOML 按键分段与引号键解析，DSH 严格检验 `config:` 直接子层级）与 `selection_policy`；`usage`、`events`、`ack`、`storage`、`diagnostics` 各自返回专有响应；所有 `--strict-instance` `shutdown`（含隔离实例）与无有效活跃 `migration.lock` 令牌的生产 `shutdown` 强制核验 `client_exe`、`client_base_dir` 与 `client_version`，普通/只读生产请求保留 `v3.4.1` 平滑过渡兼容窗口。
- **SQLite WAL 持久化、隔离交付与免打扰加固**：核心事务/项目/恢复模块保持完整稳定；彻底移除 Windows 桌面弹窗通知；`GetFinalPathNameByHandleW` 真实路径校验、Windows Job Object 进程树隔离、密钥脱敏与有界异步 RPC 超时。

## 编译方式

```powershell
.\build.ps1
# 或指定输出目录：
.\build.ps1 -OutDir "$env:LOCALAPPDATA\agy-codex-bridge\bin"
```

## CLI 命令行用法

```powershell
.\bin\bridge.cmd version
.\bin\bridge.cmd system --action verify_runtime
.\bin\bridge.cmd doctor
.\bin\bridge.cmd submit -m <model_id> -e high --mode read-only -w "D:\MyProject" -p "分析连接池在高并发下是否存在泄漏风险"
.\bin\bridge.cmd status -j <job_id> -w "D:\MyProject"
.\bin\bridge.cmd list -w "D:\MyProject"
```

### 卸载与路径边界

所有卸载目标都核对安装目录、实例标识、规范化的本地非根 `base_dir`、EXE 路径和摘要，并要求 schema 2 清单的 `pipe_name` 与当前 EXE 的 `pipe-name` 严格相同。管道名只允许 `AgyV3-` 加 24 位十六进制。旧版、损坏或缺少绑定的清单须先核对目录、环境和文件归属，再用可信安装包显式执行 `-Target Core` 修复。单宿主同步不会补认核心文件。

- 只有 `All` 和 `Core` 会核验完整的核心文件列表与摘要映射，并执行服务空闲、实例身份和停服检查。EXE、`bridge.cmd` 和清单本身必列，清单不自哈希。`settings.example.json` 可选，存在时须登记。用户修改过的支持文件保留。运行中的服务须确认 PID 退出且互斥量不存在。服务不可达时只在收到明确的 `BRIDGE_SERVICE_UNREACHABLE` 且互斥量不存在时继续，超时或状态未知均中止。`Core` 不清理宿主。
- 单宿主卸载保留核心服务，注销目标宿主的历史记录，包括已缺失的受管文件和原目录遗留的共享交付。迁移同步时撤销原目录归属，同一目录跳过的既有区块保留登记。共享删除要求历史宿主根和交付文件路径同时吻合，且匹配唯一、摘要一致。Codex 节还须由本实例新建，配置命令须指向本实例。对同一路径的多项共享编辑会中止，可按宿主分别卸载。共享文件按原始字节快照复核，全部备份成功后逐文件替换，不保证跨文件事务回滚。
- 三端对可用目录依次采用 `settings.json`、环境变量、当前实例的 `host_roots`、默认路径。AGY 优先使用 `BRIDGE_AGY_PLUGIN_DIR`，仅设置了非空 `BRIDGE_V3_HOME` 的隔离实例可回退至 `AGY_PLUGIN_DIR`。发现顺序与可用性检查分开。核心要求配置指定的 Codex、DSH 目录及环境变量指定的 DSH 目录已存在且可解析真实路径，失败会停用相应发现。同步允许创建缺失的本地目标，写入和删除前检查重解析点。目录发现本身不授予删除权。
- 同步在写入宿主前拒绝重复、嵌套和不对称标记，以及 TOML 顶层 `mcp_servers` 赋值和父表内已有的目标键。DSH 手工注册巡检只接受根序列或根映射、根序列项的直接 `insert:` 序列，并检查 `config:` 直属字段。这些检查仅覆盖受支持的结构。
- 迁移例外只适用于匹配结构化 JSON 锁令牌且 PID 存活、UTC 启动时间精确相同的进程。纯文本锁和信息不全的锁返回 `MIGRATION_RECOVERY_REQUIRED`。显式 `--strict-instance` 停服始终要求三项身份。
