# `agy-codex-bridge` — Antigravity <-> OpenAI Codex 双向原生桥接器

零外部依赖的 **Windows 原生双向跨模型调用桥接器**（纯 C# `.NET Framework 4.x` 编译，无需安装 Node.js / Python / .NET SDK），通过标准 **MCP (Model Context Protocol)** 双向打通本机官方 **Google Antigravity (`agy.exe`)** 与 **OpenAI Codex (`codex.exe`)**。

- **合规安全、零代理风控**：直接调用本机已登录的官方原生 CLI（`agy.exe` / `codex.exe`），**不劫持 OAuth Token、不搭建第三方逆向 API 代理**。
- **动态模型发现与档位选择**：实时拉取双端最新模型列表及各自支持的思考强度档位（`supported_efforts`），自动区分多档位模型与固定配置模型（如 Orchestrator 系列），未来新模型无需改代码即可自动识别。
- **精细权限与多轮续聊**：按意图自动选择 `write`（直接改代码并跑验证）或 `read-only`（只读分析/代码审查），每次调用返回 `session_id` 支持原上下文无缝续聊。
- **Windows 工程级加固**：NTFS Junction 物理路径解析、超过 6000 字符 Prompt 自动落盘避免 Windows 命令行截断、递归深度检测防死循环套娃、超时强杀子进程树并提取脱敏诊断信息。

---

## 仓库分包结构

本项目采用 Monorepo 分包结构，既支持一键全量安装，也支持在 GitHub Releases 按需下载独立分包：

```text
agy-codex-bridge/
├── packages/
│   ├── bridge-core/           # 包 1：核心 C# 原生 MCP/CLI 桥接引擎与编译脚本
│   ├── antigravity-plugin/    # 包 2：Google Antigravity 侧插件（MCP + Rules + Skill + 图标）
│   └── codex-skill/           # 包 3：OpenAI Codex 侧技能（$agy-bridge + Rules + config.toml 模板）
├── scripts/
│   ├── install.ps1            # 一键全量/分包安装脚本（自动注入本机路径与增量合并配置）
│   ├── uninstall.ps1          # 一键干净卸载脚本
│   └── package-release.ps1    # 本地构建 4 个分包 Release ZIP 与 SHA256SUMS
└── .github/workflows/
    └── release.yml            # GitHub Actions 自动编译并发布 Release 分包
```

### Release 分包说明

| 分包文件名 | 内容说明 | 适用场景 |
| :--- | :--- | :--- |
| `agy-codex-bridge-*-full-win-x64.zip` | **全量包**（预编译 exe + 3 个分包 + 安装/卸载脚本） | **绝大多数用户推荐**，解压后一行命令装完 |
| `agy-codex-bridge-*-core-win-x64.zip` | **核心引擎包**（预编译 exe + `bridge.cmd` + C# 源码） | 只需要 CLI / 自定义接入其他 MCP 客户端 |
| `agy-codex-bridge-*-antigravity-plugin.zip` | **Antigravity 插件包** | 单独更新或分发 Antigravity 侧插件 |
| `agy-codex-bridge-*-codex-skill.zip` | **Codex 技能与模板包** | 单独更新或分发 Codex 侧技能与规则 |

---

## 快速开始（Windows）

### 前置条件

- Windows 10 / 11（64 位，系统自带 `.NET Framework 4.x`）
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

# 仅安装到 Codex 侧（自动增量写入 ~/.codex/config.toml 与 ~/.codex/AGENTS.md，不覆盖原有配置）
.\scripts\install.ps1 -Target Codex

# 指定自定义安装目录
.\scripts\install.ps1 -InstallDir "D:\Tools\agy-codex-bridge"
```

安装完成后，**重启 Antigravity 与 Codex 桌面端**即可生效。

---

## 日常使用方式

### 在 Codex 桌面端 / CLI 中调用 Antigravity（Gemini / Claude / Orchestrator）

直接用自然语言说（或使用 `$agy-bridge`）：

- “调用 Antigravity 帮我重构这个模块并跑通测试”
- “调用 Gemini 只读分析一下这个项目的架构和并发风险”
- “基于刚才的会话，继续把导出的表头改成中文”

### 在 Antigravity 中调用 Codex

直接用自然语言说：

- “调用 Codex 帮我实现这个接口并补单测”
- “让 Codex 只读审查一下刚才的改动有没有边界 Bug”

### 暴露的 MCP 工具

| MCP 工具 | 说明 |
| :--- | :--- |
| `bridge_list_models` | 实时查询双端 CLI 安装状态、最新可用模型 ID 列表与 `supported_efforts` 思考档位 |
| `bridge_invoke` | 通用跨端调用（支持 `model`、`effort`、`mode` (`write`/`read-only`)、`workspace`、`prompt`、`session_id`、`timeout_seconds`） |
| `bridge_last_session` | 查询指定工作区最近一次调用的 `session_id` 与返回结果，方便续接上下文 |

---

## 本地构建分包 & 卸载

```powershell
# 生成全部 4 个 Release 分包压缩包与 SHA256SUMS.txt（输出到 dist/）
.\scripts\package-release.ps1 -Version v2.0.0

# 卸载（支持 -Target All | Core | Antigravity | Codex）
.\scripts\uninstall.ps1
```

## License

[MIT](./LICENSE)
