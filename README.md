# `agy-codex-bridge` v3.3.1 — Antigravity <-> OpenAI Codex 双向原生协作桥接器

零外部依赖的 **Windows 原生双向跨模型协作桥接器**（纯 C# `.NET Framework 4.x` 编译，无需安装 Node.js / Python / .NET SDK），通过标准 **MCP (Model Context Protocol)** 双向打通本机官方 **Google Antigravity (`agy.exe`)** 与 **OpenAI Codex (`codex.exe`)**。

---

## v3.3.1 相对 v2.0.0 的核心升级

| 能力模块 | v2.0.0 | v3.3.1 |
| :--- | :--- | :--- |
| **服务架构** | 单次进程调用、同步阻塞 | **独立常驻后台服务（Named Pipe + SQLite WAL）**，非阻塞并发派活、长轮询不阻塞 `ping`、空闲自动退出 |
| **MCP 工具数** | 3 个基础工具 | **11 个 v3 协作工具**（保留 `mcp --legacy` 6 个旧版兼容接口） |
| **写入安全与隔离** | 直接修改工作区 | **默认 `smart` 隔离副本写入** + Git Worktree / SHA-256 增量扫描 + 同卷原子替换与回滚 |
| **冲突与交付恢复** | 仅覆盖返回 | **`bridge_artifacts` 支持冲突预览 `preview`、综合稿提案 `propose`、逐文件/部分交付、撤销 `undo` 与中断核验 `recovery_preview` / `close_recovery`** |
| **多步项目协作** | 无状态单次调用 | **`bridge_project` 支持多步骤 DAG 依赖、主/协作双端复核与分歧裁决、阶段调用次数/Token 预算控制、项目记忆与交接** |
| **异步与防阻塞** | 纯同步等待 | `execution=auto` 前台等待约 180 秒自动转后台继续执行；支持 `bridge_status` 增量事件流与 `notify.ps1` Windows Toast/托盘提醒 |
| **审批与确认** | 仅 CLI 返回 | 支持 `bridge_approval` 与本机确认交互（等待审批时若业务文件变动自动重审） |

---

## 仓库分包结构

本项目采用 Monorepo 分包结构，既支持一键全量安装，也支持在 GitHub Releases 按需下载独立分包：

```text
agy-codex-bridge/
├── packages/
│   ├── bridge-core/           # 包 1：核心 C# 原生 MCP/CLI 桥接引擎、通知脚本与编译脚本
│   ├── antigravity-plugin/    # 包 2：Google Antigravity 侧插件（MCP + v3.3.1 Rules + Skill + 图标）
│   └── codex-skill/           # 包 3：OpenAI Codex 侧技能（$agy-bridge + v3.3.1 Rules + config.toml 模板）
├── scripts/
│   ├── install.ps1            # 一键全量/分包安装脚本（自动初始化配置与增量合并规则）
│   ├── uninstall.ps1          # 一键干净卸载脚本（先优雅停止服务再清理配置）
│   └── package-release.ps1    # 本地构建 4 个分包 Release ZIP 与 SHA256SUMS
└── .github/workflows/
    └── release.yml            # GitHub Actions 自动编译、校验并发布 Release 分包
```

### Release 分包说明

| 分包文件名 | 内容说明 | 适用场景 |
| :--- | :--- | :--- |
| `agy-codex-bridge-*-full-win-x64.zip` | **全量包**（预编译 exe + 3 个分包 + 安装/卸载脚本） | **绝大多数用户推荐**，解压后一行命令装完 |
| `agy-codex-bridge-*-core-win-x64.zip` | **核心引擎包**（预编译 exe + `bridge.cmd` + `notify.ps1` + C# 源码） | 只需要 CLI / 自定义接入其他 MCP 客户端 |
| `agy-codex-bridge-*-antigravity-plugin.zip` | **Antigravity 插件包** | 单独更新或分发 Antigravity 侧插件 |
| `agy-codex-bridge-*-codex-skill.zip` | **Codex 技能与模板包** | 单独更新或分发 Codex 侧技能与规则 |

---

## 快速开始（Windows）

### 前置条件

- Windows 10 / 11（64 位，系统自带 `.NET Framework 4.x` 与 `winsqlite3.dll`）
- 本机已安装并登录至少以下两者：
  - **Google Antigravity**（`agy.exe`）
  - **OpenAI Codex**（桌面端 / CLI，自动支持扫描 PATH、`WindowsApps` 与 `CODEX_BIN`）

### 方式一：下载 Full 全量包一键安装（免编译）

在 [Releases](../../releases) 下载 `agy-codex-bridge-v*-full-win-x64.zip` 并解压，打开 PowerShell 进入解压目录运行：

```powershell
# 全量安装（Core + Antigravity 插件 + Codex 技能与 MCP 配置）
.\scripts\install.ps1 -NoBuild
```

### 方式二：从源码直接编译安装

```powershell
git clone https://github.com/Maylee711/agy-codex-bridge.git
cd agy-codex-bridge

# 自动调用 Windows 内置 csc.exe 编译并安装全部组件到 %LOCALAPPDATA%\agy-codex-bridge
.\scripts\install.ps1
```

### 按需分包安装与自定义路径

```powershell
# 仅安装核心引擎
.\scripts\install.ps1 -Target Core

# 仅安装到 Antigravity 侧
.\scripts\install.ps1 -Target Antigravity

# 仅安装到 Codex 侧（自动增量写入 config.toml 与 AGENTS.md，保留其他自定义规则）
.\scripts\install.ps1 -Target Codex

# 指定自定义安装目录
.\scripts\install.ps1 -InstallDir "D:\Tools\agy-codex-bridge"
```

安装完成后，**完全重启 Antigravity 与 Codex 桌面端**即可生效。
数据目录默认位于 `%LOCALAPPDATA%\AgyCodexBridge\v3`（可通过环境变量 `BRIDGE_V3_BASE` 自定义位置）。

---

## 暴露的 11 个 v3 MCP 工具

| MCP 工具 | 说明 |
| :--- | :--- |
| `bridge_models` | 查询双端可用模型、`supported_efforts`、来源与目录/推理缓存命中率 |
| `bridge_submit` | 提交任务（支持 `execution=auto\|async\|sync`、`isolation=smart\|shared\|isolated`、`target_file`、`allowed_files`、`require_changes`） |
| `bridge_status` | 按 `job_id` 与 `after_seq` 查询实时状态与增量进度事件 |
| `bridge_list` | 按工作区、状态或 `task_chain_id` 查询队列与历史任务 |
| `bridge_cancel` | 请求停止指定任务并核验受管进程退出 |
| `bridge_resume` | 审核检查点后携带明确指示从中断/冲突任务继续执行 |
| `bridge_approval` | 查询待审批任务或转交 `approve` / `reject` 决定 |
| `bridge_context` | 任务链上下文摘要查询、历史、交接 (`handoff`) 与固定 (`pin`/`unpin`) |
| `bridge_artifacts` | 查看差集与预览 (`preview`)、综合稿 (`propose`)、采用/保留 (`resolve`/`keep_current`)、撤销 (`undo`)、范围扩展 (`expand`)、中断恢复核验 (`recovery_preview`/`close_recovery`) |
| `bridge_project` | 多步骤项目协作（`create`、`authorize`、`claim`、`pause`、`continue`、`extend`、`revoke`、`impact`、`replan`、`remember`、`forget`、`share`、`retry` 等） |
| `bridge_system` | 查看 `health`、`usage`、`events`、`diagnostics`、`storage`、确认已读 (`ack`) 与清理 (`prune`) |

> 若需要兼容 v2 客户端，可使用单独入口 `agy-codex-bridge.exe mcp --legacy`（提供 6 个旧版接口）。

---

## 本地构建分包 & 卸载

```powershell
# 生成全部 4 个 Release 分包压缩包与 SHA256SUMS.txt（输出到 dist/）
.\scripts\package-release.ps1 -Version v3.3.1

# 卸载（支持 -Target All | Core | Antigravity | Codex）
.\scripts\uninstall.ps1
```

## License

[MIT](./LICENSE)
