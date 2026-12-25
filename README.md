# `agy-codex-bridge` v3.4.1 — Antigravity <-> OpenAI Codex <-> DeepSeek Harness 三端原生协作桥接器

零外部依赖的 **Windows 原生三端跨模型协作桥接器**（纯 C# `.NET Framework 4.x` 编译，无需安装 Node.js / Python / .NET SDK），通过标准 **MCP (Model Context Protocol)** 无缝打通本机官方 **Google Antigravity (`agy.exe`)**、**OpenAI Codex (`codex.exe`)** 与 **DeepSeek Harness (`DeepSeek Harness.exe`)**。

---

## v3.4.1 核心升级（对比 v3.3.1）

| 能力模块 | v3.3.1 | v3.4.1 |
| :--- | :--- | :--- |
| **三端互通覆盖** | Antigravity <-> Codex 双端 | **Antigravity <-> Codex <-> DeepSeek Harness 三端原生互通**，共享同一后台服务、任务队列、项目记忆与 6 方向跨端交接 |
| **原生思考强度精准对齐** | 存在跨端串档或顺序错乱 | **严格按各后端单模型原生真源输出并从低到高排序**：`agy` 仅展示真实观察到的原生档位（`model_families` / `models` 均低→高排序）；`codex` 默认隐藏 `visibility="hide"` 内部模型、按单模型原生档位附原生显示名（`Light` / `Extra High` 等，支持可选 `codex_effort_filter`）；`dsh` 动态解析 `REASONING_EFFORTS` 严格输出原生 4 档（`off → low → high → max`），部分解析失败安全降级不污染缓存 |
| **两步精准选型 & 必问铁律** | 容易跳过询问或推荐项置顶 | **三端规则置顶四大铁律**：新任务必经两步单选弹窗（① 选模型 → ② 仅列出该模型专属的低→高思考强度，固定档跳过第 2 步，推荐项仅原位标注严禁置顶）；同链续聊严禁私自换模型或降档；`bridge_models` 内嵌 `selection_policy` 契约 |
| **单轮审核门禁 & 零后台自修** | 审核与修复可能自主多轮迭代 | **铁律 3 强制单轮独立审核只交结构化报告，严禁自主修改或无限复审**；新增 `max_auto_repair_rounds` 配置（默认示例为 `0`），关闭隔离写校验失败时的后台静默自修，完整保留隔离副本由用户拍板 |
| **彻底移除桌面弹窗与中间进度打扰** | 含 `notify.ps1` 桌面弹窗与过程播报 | **移除 `notify.ps1` 并置空服务端 `Notice()`**，消除任务开始/完成/取消等 Windows 桌面 Toast 与托盘气泡；**铁律 4** 规定异步/附属任务仅汇报「开始」与「完成」，禁止刷屏播报中间进度（必要审批与用户主动查询除外） |
| **有界 RPC 与并发稳定性** | 无超时管道读 | 为 `BRIDGE_NO_AUTOSTART` / `BRIDGE_RPC_TIMEOUT_MS` 增加端到端异步读/写超时控制，保持 11 个 MCP 工具 `inputSchema` 与 12 个核心事务/恢复模块零破坏兼容 |

---

## 仓库分包结构

本项目采用 Monorepo 分包结构，既支持一键全量安装，也支持在 GitHub Releases 按需下载独立分包：

```text
agy-codex-bridge/
├── packages/
│   ├── bridge-core/           # 包 1：核心 C# 原生 MCP/CLI 桥接引擎与编译脚本
│   ├── antigravity-plugin/    # 包 2：Google Antigravity 侧插件（MCP + v3.4.1 四大铁律 + Skill）
│   ├── codex-skill/           # 包 3：OpenAI Codex 侧技能（$agy-bridge + v3.4.1 规则 + config.toml 模板）
│   └── dsh-integration/       # 包 4：DeepSeek Harness 侧技能（ai-bridge + v3.4.1 规则 + cordis.patch.yml 接入）
├── scripts/
│   ├── install.ps1            # 一键全量/分包安装脚本（自动初始化配置与增量合并三端规则）
│   ├── uninstall.ps1          # 一键干净卸载脚本（先优雅停止服务再清理三端配置）
│   └── package-release.ps1    # 本地构建 5 个分包 Release ZIP 与 SHA256SUMS
└── .github/workflows/
    └── release.yml            # GitHub Actions 自动编译、冒烟校验并发布 Release 分包
```

### Release 分包说明

| 分包文件名 | 内容说明 | 适用场景 |
| :--- | :--- | :--- |
| `agy-codex-bridge-*-full-win-x64.zip` | **全量包**（预编译 exe + 4 个分包 + 安装/卸载脚本） | **绝大多数用户推荐**，解压后一行命令装完 |
| `agy-codex-bridge-*-core-win-x64.zip` | **核心引擎包**（预编译 exe + `bridge.cmd` + C# 源码） | 只需要 CLI / 自定义接入其他 MCP 客户端 |
| `agy-codex-bridge-*-antigravity-plugin.zip` | **Antigravity 插件包** | 单独更新或分发 Antigravity 侧插件 |
| `agy-codex-bridge-*-codex-skill.zip` | **Codex 技能与模板包** | 单独更新或分发 Codex 侧技能与规则 |
| `agy-codex-bridge-*-dsh-integration.zip` | **DeepSeek Harness 接入包** | 单独更新或分发 DeepSeek Harness 侧技能与规则 |

---

## 快速开始（Windows）

### 前置条件

- Windows 10 / 11（64 位，系统自带 `.NET Framework 4.x` 与 `winsqlite3.dll`）
- 本机已安装并登录至少其中两个客户端：
  - **Google Antigravity**（`agy.exe`）
  - **OpenAI Codex**（桌面端 / CLI，自动扫描 PATH、`WindowsApps`、`CODEX_BIN`）
  - **DeepSeek Harness**（可选，自动扫描标准安装目录、注册表或通过 `settings.json` 中 `dsh_bin` / `dsh_home` 指定）

### 方式一：下载 Full 全量包一键安装（免编译）

在 [Releases](../../releases) 下载 `agy-codex-bridge-v*-full-win-x64.zip` 并解压，打开 PowerShell 进入解压目录运行：

```powershell
# 全量安装（Core + Antigravity 插件 + Codex 技能 + 若检测到 DSH 则自动安装 DSH 接入）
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

# 仅安装到 Codex 侧（增量写入 config.toml 与 AGENTS.md，保留其他自定义规则）
.\scripts\install.ps1 -Target Codex

# 仅安装到 DeepSeek Harness 侧（增量写入 cordis.patch.yml 与 AGENTS.md，保留自定义规则）
.\scripts\install.ps1 -Target DSH

# 指定自定义安装目录
.\scripts\install.ps1 -InstallDir "D:\Tools\agy-codex-bridge"
```

安装完成后，**重启 Antigravity / Codex / DeepSeek Harness** 即可生效。
数据目录默认位于 `%LOCALAPPDATA%\AgyCodexBridge\v3`（可通过环境变量 `BRIDGE_V3_BASE` 自定义位置）。

---

## 常用配置项（`settings.json`）

位于 `%LOCALAPPDATA%\AgyCodexBridge\v3\config\settings.json`（修改配置后重启服务或等待空闲回收生效）：

- `max_auto_repair_rounds`（默认示例 `0`）：隔离写校验失败时的后台自动修复次数上限；设为 `0` 时完全禁止静默自修并保留隔离副本。
- `notifications`（默认示例 `false`）：v3.4.1 已彻底移除 Windows 桌面弹窗通知，`bridge_system` 恒返回 `notifications_enabled: false`。
- `codex_effort_filter`（可选）：自定义 Codex 可见思考强度过滤（支持数组白名单或 `{ "include": [...], "exclude": [...] }`，若全部被过滤会自动安全回退为完整原生档位）。
- `dsh_home` / `dsh_bin`（可选）：当 DeepSeek Harness 安装在非默认路径时显式指定数据目录与 `DeepSeek Harness.exe` 路径。

---

## 暴露的 11 个 v3 MCP 工具

| MCP 工具 | 说明 |
| :--- | :--- |
| `bridge_models` | 查询三端可用模型、单模型原生低→高 `supported_efforts`、`effort_options`、`selection_policy` 与缓存命中率 |
| `bridge_submit` | 提交任务（支持 `execution=auto\|async\|sync`、`isolation=smart\|shared\|isolated`、`target_file`、`allowed_files`、`require_changes`） |
| `bridge_status` | 按 `job_id` 与 `after_seq` 查询实时状态与增量事件 |
| `bridge_list` | 按工作区、状态或 `task_chain_id` 查询队列与历史任务 |
| `bridge_cancel` | 请求停止指定任务并核验受管进程树退出 |
| `bridge_resume` | 审核检查点后携带明确指示从中断/冲突任务继续执行 |
| `bridge_approval` | 查询待审批任务或转交 `approve` / `reject` 决定 |
| `bridge_context` | 任务链上下文摘要查询、历史、跨端交接 (`handoff`) 与固定 (`pin`/`unpin`) |
| `bridge_artifacts` | 查看差集与预览 (`preview`)、综合稿 (`propose`)、采用/保留 (`resolve`/`keep_current`)、撤销 (`undo`)、范围扩展 (`expand`)、中断恢复核验 (`recovery_preview`/`close_recovery`) |
| `bridge_project` | 多步骤项目协作（`create`、`authorize`、`claim`、`pause`、`continue`、`extend`、`revoke`、`impact`、`replan`、`remember`、`forget`、`share`、`retry` 等） |
| `bridge_system` | 查看 `health`、`verify_runtime`、`usage`、`events`、`diagnostics`、`storage`、确认已读 (`ack`) 与清理 (`prune`) |

> 若需要兼容 v2 客户端，可使用单独入口 `agy-codex-bridge.exe mcp --legacy`（提供 6 个旧版接口）。

---

## 本地构建分包 & 卸载

```powershell
# 生成全部 5 个 Release 分包压缩包与 SHA256SUMS.txt（输出到 dist/）
.\scripts\package-release.ps1 -Version v3.4.1

# 卸载（支持 -Target All | Core | Antigravity | Codex | DSH）
.\scripts\uninstall.ps1
```

## License

[MIT](./LICENSE)
