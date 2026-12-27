# `agy-codex-bridge` v3.5.0 — Antigravity <-> OpenAI Codex <-> DeepSeek Harness 三端原生协作桥接器

零外部依赖的 **Windows 原生三端跨模型协作桥接器**（核心引擎纯 C# `.NET Framework 4.x` 编译，无需安装 Python / .NET SDK），通过标准 **MCP (Model Context Protocol)** 打通本机 **Google Antigravity (`agy.exe`)**、**OpenAI Codex (`codex.exe`)** 与 **DeepSeek Harness (`DeepSeek Harness.exe`)**。

- **任意缺端自动两两互通**：本机若只安装了其中任意两款客户端（缺少 Antigravity、Codex 或 DeepSeek Harness 任一端），缺失端自动优雅失效（`installed: false`），其余两款已安装且完成登录认证的客户端保持双向互通（`AGY<->Codex`、`AGY<->DSH` 或 `Codex<->DSH`）。
- **面向 DeepSeek Harness 插件市场的原生 Cordis 插件包**：内置标准 Cordis 插件 `packages/dsh-plugin`（`dsh-agy-codex-bridge`），支持 DSH 本地或市场包安装/卸载，无 `postinstall` 脚本、启动时不改动外部宿主配置。

---

## v3.5.0 核心升级（对比 v3.4.1）

| 能力模块 | v3.4.1 | v3.5.0 |
| :--- | :--- | :--- |
| **缺端自动降级与两两互通** | 仅 DSH 未装时降级，安装脚本默认写入全端 | **三端统一可执行态探测与自动降级**：任意缺失 AGY / Codex / DSH 其一时自动标记 `installed: false`、清空目录并在调用时返回结构化 `BACKEND_NOT_INSTALLED`；缺失 Codex 或 `codex_home` 失效时不再阻断服务启动，剩余两款已安装客户端照常双向互通；`install.ps1` / `sync-hosts.ps1` 自动跳过未安装宿主（含仅残留配置目录的情况） |
| **安全白名单配置热重载** | 修改 `settings.json` 需重启服务生效 | **白名单运行期配置自动热重载**（读取前后指纹+内容 SHA-256 复核）：修改 `max_auto_repair_rounds`、`codex_effort_filter` 等运行期开关立即生效；运行期文件缺失或损坏时保留上一份有效配置（默认配置下保持 `0`），**启动期配置损坏时安全兜底为 `0`、标记 `restart_required: true`、将排队任务（含普通与项目 `local_merge` 任务）置为 `held` 并拦截调度直至修复后重启（历史普通独立排队任务可经 `bridge_resume` 恢复，排队 `local_merge` 任务可经 `bridge_artifacts(action="retry_merge")` 或项目续跑实现零模型调用纯本地恢复，失败重试保留恢复标记）**；`validation`、二进制路径、宿主目录、信任哈希与沙箱策略保持启动期固定 |
| **非阻塞单飞目录探测** | 探测 CLI 期间持有目录锁 | **非阻塞 Singleflight 刷新** + TTL 过期后台续期（stale-while-revalidate），外部 CLI 探测移出 `CatalogLock`，带代次与磁盘替换顺序提交保护（最终 SQLite 代次复核与落库在同一锁序下原子执行）及退出有界收敛等待（最长 9.5 秒）；探测失败或陈旧缓存降级（含 `cache_stale`）自动采用短重试窗口（≤30s），缺失 Codex 带并发合并与 15s 负缓存 |
| **核心便携化与 EXE+ASAR 全块信任** | 部分路径需手工维护，无三端漂移视图 | 清除源码中个人路径硬编码，支持 `BRIDGE_V3_BASE` 回退 `%LOCALAPPDATA%\AgyCodexBridge\v3` 并全链校验祖先重解析点；注册表发现的自定义 DSH 路径须通过 **WinTrust 验证链直接提取证书（严格 `CN`+`O`）+ 内容哈希绑定缓存 + Electron PE `ElectronAsar/INTEGRITY` 头部与全归档文件分块 SHA-256 校验**（标准 OS 安装目录与显式 `dsh_bin` 沿用既有路径信任边界，可额外配置 `dsh_asar_sha256` 固定）；`bridge_system` 健康/运行校验返回 4 态 `sync_status` 与 `selection_policy`；三端宿主发现目录统一按 `settings.json > 环境变量 > 当前安装清单 manifest.host_roots > 默认路径` 解析 |
| **DSH 插件包、单真源模板与预检优先卸载** | 手工注册，按目录清理 | Cordis 插件支持延迟注入与服务替换。三端模板从 `packages/shared/` 渲染。安装先核验服务身份再同步，卸载按交付记录预检。仅 `All` 和 `Core` 执行完整核心清单校验与停服确认，单宿主卸载保留服务。 |

> v3.5.0 完整保留 v3.4.1 全部交互体验与 11 个 MCP 工具 `inputSchema`：原生思考强度严格从低到高排列、两步精准选型、新任务必问与同链禁私自改档、单轮独立审核门禁、默认零后台静默自修（`max_auto_repair_rounds: 0`）、零 Windows 桌面弹窗、安静免打扰调度。

---

## 仓库分包结构

```text
agy-codex-bridge/
├── packages/
│   ├── shared/                # 单一真源：三端通用四大铁律与技能模板
│   ├── bridge-core/           # 包 1：核心 C# 原生 MCP/CLI 桥接引擎与编译脚本
│   ├── antigravity-plugin/    # 包 2：Google Antigravity 侧插件（MCP + v3.5.0 四大铁律 + Skill）
│   ├── codex-skill/           # 包 3：OpenAI Codex 侧技能（$agy-bridge + v3.5.0 规则 + config.toml 模板）
│   └── dsh-plugin/            # 包 4：DeepSeek Harness 标准 Cordis 插件（dsh-agy-codex-bridge）
├── scripts/
│   ├── render-templates.ps1   # 从 packages/shared/ 渲染同步三端规则与技能
│   ├── sync-hosts.ps1         # 自动检测已安装客户端并无损同步同一二进制与规则（跳过未安装端）
│   ├── install.ps1            # 一键全量/分包安装脚本（生成安装清单并自动跳过未安装宿主）
│   ├── uninstall.ps1          # 清单级安全卸载脚本（仅清理受管文件，严禁强杀无关进程）
│   └── package-release.ps1    # 本地构建 5 ZIP + 1 DSH .tgz + SHA256SUMS.txt
└── .github/workflows/
    └── release.yml            # GitHub Actions 读写分离构建、全量校验并生成待验收 Draft Release
```

### Release 产物说明

| 产物文件名 | 内容说明 | 适用场景 |
| :--- | :--- | :--- |
| `dsh-agy-codex-bridge-*.tgz` | **DSH 标准插件包**（Cordis ESM 插件 + 预编译 exe + 同步助手） | **DeepSeek Harness 插件安装 / 市场分发** |
| `agy-codex-bridge-*-full-win-x64.zip` | **全量包**（预编译 exe + 全部分包 + 安装/同步/卸载脚本） | **Windows 多端用户推荐**，解压后一行命令自动检测安装 |
| `agy-codex-bridge-*-core-win-x64.zip` | **核心引擎包**（预编译 exe + `bridge.cmd` + C# 源码） | 只需要 CLI / 自定义接入其他 MCP 客户端 |
| `agy-codex-bridge-*-antigravity-plugin.zip` | **Antigravity 插件包** | 单独更新或分发 Antigravity 侧插件 |
| `agy-codex-bridge-*-codex-skill.zip` | **Codex 技能与模板包** | 单独更新或分发 Codex 侧技能与规则 |
| `agy-codex-bridge-*-dsh-plugin.zip` | **DSH 插件目录压缩包** | 手动解压查阅或二次集成 |

---

## 快速开始（Windows）

### 前置条件

- Windows 10 / 11（64 位，系统自带 `.NET Framework 4.x` 与 `winsqlite3.dll`）
- 本机已安装并完成登录认证 **至少两款** 以下客户端（缺少任意一款不影响另外两款互通）：
  - **Google Antigravity**（`agy.exe`）
  - **OpenAI Codex**（桌面端 / CLI，自动扫描 PATH、`WindowsApps`、`CODEX_BIN`）
  - **DeepSeek Harness**（自动扫描标准安装目录、经 Authenticode 签名校验的卸载注册表路径或 `dsh_bin` / `dsh_home`）

### 方式一：通过 DeepSeek Harness 插件安装（DSH 用户推荐）

在 DeepSeek Harness 中安装 `dsh-agy-codex-bridge`（或直接从 [Releases](../../releases) 导入 `dsh-agy-codex-bridge-3.5.0.tgz`）：
- DSH 侧自动注册 `agy_codex_bridge` MCP Server 与 `ai-bridge` 技能，卸载时通过 Cordis `ctx.effect` 与注册返回的 disposer 释放托管注册（实际桌面端 Cordis 生命周期需以真机验收为准）；
- 如需让本机已安装的 Antigravity / Codex 共用同一个桥接器，按需执行一次插件内置的同步助手（自动跳过未安装宿主）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "<dsh-plugin-dir>\scripts\sync-hosts.ps1"
```

### 方式二：下载 Full 全量包一键自动安装（免编译）

在 [Releases](../../releases) 下载 `agy-codex-bridge-v3.5.0-full-win-x64.zip` 并解压，运行：

```powershell
# 自动安装核心引擎，并仅同步本机已检测到可执行程序的 Antigravity / Codex / DSH（自动跳过未安装端）
.\scripts\install.ps1 -NoBuild
```

### 方式三：从源码直接编译安装

```powershell
git clone https://github.com/Maylee711/agy-codex-bridge.git
cd agy-codex-bridge
.\scripts\install.ps1
```

### 按需显式指定宿主与自定义目录

> 注意：`-Target All` 默认自动跳过未安装可执行程序的客户端；显式传入 `-Target Antigravity | Codex | DSH` 时会强制写入该宿主配置目录（适用于预部署或自定义路径场景）。

```powershell
.\scripts\install.ps1 -Target Core
.\scripts\install.ps1 -Target Antigravity
.\scripts\install.ps1 -Target Codex
.\scripts\install.ps1 -Target DSH
.\scripts\install.ps1 -InstallDir "D:\Tools\agy-codex-bridge"
```

安装完成后，**重启已更新的客户端** 即可生效。数据目录默认位于 `%LOCALAPPDATA%\AgyCodexBridge\v3`（可通过进程或用户级环境变量 `BRIDGE_V3_BASE` 自定义位置）。

---

## 常用配置项（`settings.json`：热重载与启动期边界）

位于 `%LOCALAPPDATA%\AgyCodexBridge\v3\config\settings.json`：

### 1. 运行期自动热重载（修改后即时生效，无需重启服务）
- `max_auto_repair_rounds`（安全默认 `0`）：隔离写校验失败时的后台自动修复次数上限。缺省或设为 `0` 时禁止后台静默自修并保留隔离副本；运行期若 `settings.json` 临时损坏或缺失，会保留上一份有效配置（默认配置下保持 `0`；若此前显式调高过正整数则会沿用上一有效值）并在 `bridge_system` 中报告 `settings_status`。若**启动时** `settings.json` 已损坏，则强制按 `0` 兜底、标记 `settings_boot_corrupt: true` / `restart_required: true`，并阻止模型调度直至修复并重启服务。
- `codex_effort_filter`（可选）：自定义 Codex 可见思考强度过滤（支持数组白名单或 `{ "include": [...], "exclude": [...] }`）。
- 其他策略/超时参数：`catalog_ttl_seconds`、`timeout_seconds`、`foreground_seconds`、`read_retries`、`parallelism`、`idle_seconds`、`process_idle_seconds`、`launch_seconds`、`health_seconds`、`process_reuse` 等（可在 `bridge_system` 返回的 `hot_reload_keys` 中实时查看）。

### 2. 启动期固定配置（修改后需重启桥接服务生效，保证事务与安全边界不中途漂移）
- `validation`：工作区自定义验证命令表（启动期锁定，防止校验与交付阶段中途漂移）。
- `agy_bin` / `codex_bin` / `dsh_bin` / `codex_home` / `dsh_home` / `dsh_provider` / `dsh_sha256` / `dsh_asar_sha256` / `use_configured_windows_sandbox`：客户端二进制、目录、哈希固定与沙箱策略。
- `notifications`（恒为 `false`）：v3.4.1 起已彻底移除 Windows 桌面弹窗通知，`bridge_system` 恒返回 `notifications_enabled: false`。

---

## 暴露的 11 个 v3 MCP 工具

| MCP 工具 | 说明 |
| :--- | :--- |
| `bridge_models` | 查询三端安装态、可用互通对、单模型原生低→高 `supported_efforts`、`effort_options` 与 `selection_policy` |
| `bridge_submit` | 提交任务（支持 `execution=auto\|async\|sync`、`isolation=smart\|shared\|isolated`、`target_file`、`allowed_files`、`require_changes`） |
| `bridge_status` | 按 `job_id` 与 `after_seq` 查询实时状态与增量事件 |
| `bridge_list` | 按工作区、状态或 `task_chain_id` 查询队列与历史任务 |
| `bridge_cancel` | 请求停止指定任务并核验受管进程树退出 |
| `bridge_resume` | 审核检查点后携带明确指示从中断/冲突任务继续执行 |
| `bridge_approval` | 查询待审批任务或转交 `approve` / `reject` 决定 |
| `bridge_context` | 任务链上下文摘要查询、历史、跨端交接 (`handoff`) 与固定 (`pin`/`unpin`) |
| `bridge_artifacts` | 差集预览 (`preview`)、综合稿 (`propose`)、采用/保留 (`resolve`/`keep_current`)、撤销 (`undo`)、范围扩展 (`expand`)、中断恢复核验 (`recovery_preview`/`close_recovery`) |
| `bridge_project` | 多步骤项目协作（`create`、`authorize`、`claim`、`pause`、`continue`、`extend`、`revoke`、`impact`、`replan`、`remember`、`forget`、`share`、`retry` 等） |
| `bridge_system` | 各 `action` 返回结构：`health` / `verify_runtime` / `prune` 返回运行态摘要（含 `executable`、`base_dir`、`available_backends`、`unavailable_backends`、`active_bridges`、`selection_policy`、`sync_status` 及配置诊断 `settings_status`/`settings_boot_corrupt`/`restart_required`；其中 `prune` 先执行留存清理再返回最新健康态，`verify_runtime` 在启用沙箱配置时额外执行 Codex 沙箱校验）；`usage` 返回模型用量统计；`events` 返回未读事件列表；`ack` 返回 `{success:true}`；`storage` 返回存储容量统计；`diagnostics` 返回延迟与诊断指标 |

### 工程信任与兼容边界声明

- **Windows 用户态执行与 DSH 信任边界**：非标准注册表发现的 DSH 路径执行 WinTrust 证书链提取 + 内容 SHA-256 签名缓存 + Electron PE `ElectronAsar/INTEGRITY` 头部与全归档内文件分块 SHA-256 校验；标准 OS 安装目录与显式 `dsh_bin` 沿用路径信任（若同时配置 `dsh_sha256` / `dsh_asar_sha256` 则以显式摘要固定为最高优先级）。受 Windows 用户态 `CreateProcessW` 与 Electron 按路径加载 `resources\app.asar` 机制所限，验证与进程启动之间不存在内核态文件句柄锁定，且 ASAR 归档外的 `unpacked` / `link` 资源属于操作系统目录权限信任边界。
- **平滑升级与旧版客户端兼容边界**：生产命名管道保持向后兼容以便 `v3.4.1` 已有 IDE 普通/只读会话平滑过渡；`v3.5.0` 客户端在生产请求与所有 `shutdown` 请求中统一携带 `client_base_dir`、`client_exe` 与 `client_version`。服务端对所有 `--strict-instance` `shutdown`（含 `BRIDGE_V3_HOME` 隔离实例）及无有效活跃 `migration.lock` 令牌的生产 `shutdown` 强制要求三项身份齐全且匹配；迁移兼容例外严格绑定真实存在的活跃 `migration.lock` 及其匹配令牌。安装脚本在同步前核验服务身份。卸载范围及停服条件见下文。
- **配置、存储 ACL、目录解析与发布验收绑定边界**：`BRIDGE_V3_BASE` 拒绝指向磁盘根目录；服务不会覆盖已存在父级 `BaseDir` 的既有 ACL，仅对桥接专属目录（新建 `BaseDir` 及专用 `config/`、`data/`、`jobs/` 子目录）尝试设置当前用户私有 ACL（若对已存在目录设置 ACL 失败会记录 `HealthError` 告警而非静默忽略，同时始终强制执行重解析点与真实路径校验）。宿主目录发现统一按 `settings.json > 环境变量 > 当前安装清单 manifest.host_roots > 默认路径` 解析，而卸载清理严格绑定安装清单记录的实际交付路径与唯一性/内容摘要（共享配置不满足路径一致、唯一匹配、摘要一致或新建归属时保守保留原文）。Codex `config.toml` 同步采用键分段与字符级词法处理（区分 `[mcp_servers.agy_codex_bridge]` 与 `["mcp_servers.agy_codex_bridge"]`，大小写敏感识别裸键与引号键名、单/双引号多行字符串与合法表结构），遇到重复节、重复键、冲突内联/点分定义或未闭合多行字符串时按 fail-closed 原则中止写入而不强行改写；DSH `cordis.patch.yml` 支持空序列变体（`[]`、`[ ]`、`[] # comment`）替换并保留注释，巡检严格验证 `config:` 真实直接子层级字段。因 `.NET Framework 4.x csc.exe` 跨机编译存在 PE 元数据非确定性，GitHub Actions 标签工作流默认产出 **Draft Release (`draft: true`)**，须对同一份产物（或本地已验收发布包）核验 `SHA256SUMS.txt` 后再正式对外发布。

> 若需要兼容 v2 客户端，可使用单独入口 `agy-codex-bridge.exe mcp --legacy`（提供 6 个旧版接口）。

---

### 卸载与路径边界

所有卸载目标都核对安装目录、实例标识、规范化的本地非根 `base_dir`、EXE 路径和摘要，并要求 schema 2 清单的 `pipe_name` 与当前 EXE 的 `pipe-name` 严格相同。管道名只允许 `AgyV3-` 加 24 位十六进制。旧版、损坏或缺少绑定的清单须先核对目录、环境和文件归属，再用可信安装包显式执行 `-Target Core` 修复。单宿主同步不会补认核心文件。

- 只有 `All` 和 `Core` 会核验完整的核心文件列表与摘要映射，并执行服务空闲、实例身份和停服检查。EXE、`bridge.cmd` 和清单本身必列，清单不自哈希。`settings.example.json` 可选，存在时须登记。用户修改过的支持文件保留。运行中的服务须确认 PID 退出且互斥量不存在。服务不可达时只在收到明确的 `BRIDGE_SERVICE_UNREACHABLE` 且互斥量不存在时继续，超时或状态未知均中止。`Core` 不清理宿主。
- 单宿主卸载保留核心服务，注销目标宿主的历史记录，包括已缺失的受管文件和原目录遗留的共享交付。迁移同步时撤销原目录归属，同一目录跳过的既有区块保留登记。共享删除要求历史宿主根和交付文件路径同时吻合，且匹配唯一、摘要一致。Codex 节还须由本实例新建，配置命令须指向本实例。对同一路径的多项共享编辑会中止，可按宿主分别卸载。共享文件按原始字节快照复核，全部备份成功后逐文件替换，不保证跨文件事务回滚。
- 三端对可用目录依次采用 `settings.json`、环境变量、当前实例的 `host_roots`、默认路径。AGY 优先使用 `BRIDGE_AGY_PLUGIN_DIR`，仅设置了非空 `BRIDGE_V3_HOME` 的隔离实例可回退至 `AGY_PLUGIN_DIR`。发现顺序与可用性检查分开。核心要求配置指定的 Codex、DSH 目录及环境变量指定的 DSH 目录已存在且可解析真实路径，失败会停用相应发现。同步允许创建缺失的本地目标，写入和删除前检查重解析点。目录发现本身不授予删除权。
- 同步在写入宿主前拒绝重复、嵌套和不对称标记，以及 TOML 顶层 `mcp_servers` 赋值和父表内已有的目标键。DSH 手工注册巡检只接受根序列或根映射、根序列项的直接 `insert:` 序列，并检查 `config:` 直属字段。这些检查仅覆盖受支持的结构。
- 迁移例外只适用于匹配结构化 JSON 锁令牌且 PID 存活、UTC 启动时间精确相同的进程。纯文本锁和信息不全的锁返回 `MIGRATION_RECOVERY_REQUIRED`。显式 `--strict-instance` 停服始终要求三项身份。

## 本地构建分包 & 安全卸载

```powershell
# 同步渲染三端模板（修改 packages/shared/ 后执行）
.\scripts\render-templates.ps1

# 生成全部 6 个 Release 产物（5 ZIP + 1 DSH .tgz）与 SHA256SUMS.txt
.\scripts\package-release.ps1 -Version v3.5.0

# 安全卸载（核验安装清单、仅移除受管文件且不强杀无关进程；支持 -Target All | Core | Antigravity | Codex | DSH）
.\scripts\uninstall.ps1
```

## License

[MIT](./LICENSE)
