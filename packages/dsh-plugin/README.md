# `dsh-agy-codex-bridge` (v3.5.0) — DeepSeek Harness 三端跨模型桥接插件

[![Platform: Windows](https://img.shields.io/badge/platform-Windows%20x64-0078D6)](#)
[![DSH Plugin](https://img.shields.io/badge/DSH-Cordis%20Plugin-38BDF8)](#)

面向 DeepSeek Harness（DSH）的社区标准 Cordis 插件包，通过标准 **MCP (`agy_codex_bridge`，11 个工具)** 与内置 **`ai-bridge` 技能**，将 **DeepSeek Harness**、**OpenAI Codex** 与 **Google Antigravity** 三端打通，并支持**任意缺端自动降级与余下两两互通**。

## 核心亮点

- **DSH 原生插件生命周期**：通过 `ctx.mcpManager.register()` 与 `ctx.skills.register()` 注册（含 Agent 延迟注入技能服务与服务替换重挂载支持），无 `postinstall` 脚本、启动时不改动外部软件配置；禁用或卸载插件时通过 Cordis `ctx.effect` 与注册返回的 disposer 释放托管注册（当 `skills.register` 未返回 disposer 函数时按未确认处理并告警；真实桌面端 Cordis 生命周期以实机验收为准）。
- **任意缺端自动两两互通**：如果本机只安装了 DeepSeek Harness + Codex（未装 Antigravity）或 DeepSeek Harness + Antigravity（未装 Codex），缺失端会自动标记 `installed: false` 并跳过，已安装且完成登录认证的两端可双向互通。
- **原生思考强度精准对齐 & 四大铁律**：
  - 每个模型仅展示自身原生思考强度并严格从低到高排序（推荐项仅原位加注，严禁置顶）；
  - 新任务必经两步单选确认，同链续聊严禁私自改模型或降档；
  - 独立审核严格单轮只读并输出结构化报告由你拍板，默认关闭后台静默自修（`max_auto_repair_rounds: 0`）；
  - 零 Windows 桌面弹窗、异步任务仅报开始与完成。
- **白名单配置热重载 & 非阻塞单飞探测**：修改 `settings.json` 运行期策略即时生效，模型目录探测不阻塞并发任务。

## 安装方式

### 方式一：通过 DSH 插件安装（推荐）

在 DeepSeek Harness 中导入 [GitHub Releases](https://github.com/Maylee711/agy-codex-bridge/releases) 中的 `dsh-agy-codex-bridge-3.5.0.tgz`（待市场索引合并后也可在插件市场搜索安装）。预编译包已内置 Windows x64 原生 `bin/agy-codex-bridge.exe`，安装即可在 DSH 内使用。

### 方式二：同步到本机 Antigravity / Codex 实现双向与三端互通（可选）

为保护用户环境，本插件启动时**不会**擅自写入外部软件目录。如果你希望从 Antigravity 或 Codex 反向调用 DeepSeek Harness，并让已安装的客户端共用同一份 `agy-codex-bridge.exe` 与 v3.5.0 规则，只需按需运行一次内置同步助手（仅更新检测到可执行程序的宿主，自动跳过未安装端）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "<本插件目录>\scripts\sync-hosts.ps1"
```

## 插件配置项（DSH Settings）

| 配置项 | 默认值 | 说明 |
| :--- | :--- | :--- |
| `bridgeExePath` | `""` | 可选自定义 `agy-codex-bridge.exe` 路径；留空时自动使用插件内置预编译二进制或 `%LOCALAPPDATA%\agy-codex-bridge\bin\agy-codex-bridge.exe` |
| `serverName` | `"agy_codex_bridge"` | 注册到 DSH `mcpManager` 的 MCP Server 名称 |
| `enableSkill` | `true` | 是否注册内置 `ai-bridge` 技能（含 v3.5.0 四大铁律与操作速查） |
| `startupTimeoutMs` | `30000` | MCP stdio 启动超时（毫秒） |
| `toolCallTimeoutMs` | `960000` | MCP 工具调用超时（毫秒） |

> 提示：若此前曾通过手工方式在 `profiles\desktop\cordis.patch.yml` 中写入过 `mcp-agy-codex-bridge` 区块，建议移除手工配置或禁用其中之一，避免重复注册（插件检测到注册失败时会记录提示日志而非崩溃）。

## 源码与完整三端安装包

完整 C# 核心源码、Antigravity 插件、Codex 技能与一键安装脚本位于同一仓库：[Maylee711/agy-codex-bridge](https://github.com/Maylee711/agy-codex-bridge)。

## License

[MIT](./LICENSE)
