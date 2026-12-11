# `codex-skill` — Codex 侧技能与规则包

本包用于在 **OpenAI Codex（桌面端 / CLI / IDE 扩展）** 中接入 `agy-codex-bridge`，让你在 Codex 对话里直接调用本机 Google Antigravity（Gemini / Claude / Orchestrator）完成任务或只读分析。

## 包含内容

- `SKILL.md`：Codex 技能文档（`$agy-bridge`）
- `agents/openai.yaml`：Codex 桌面端技能展示元数据（名称、简介、图标、默认提示词）
- `assets/logo.svg`：技能图标
- `templates/AGENTS.bridge.md`：写入 `%USERPROFILE%\.codex\AGENTS.md` 的桥接规则片段
- `templates/config.mcp.toml`：写入 `%USERPROFILE%\.codex\config.toml` 的 `[mcp_servers.agy_codex_bridge]` 片段

## 安装方式

推荐使用仓库根目录的一键安装脚本（安全增量合并到 `~/.codex/config.toml` 与 `~/.codex/AGENTS.md`，不会覆盖你原有的其他配置）：

```powershell
.\scripts\install.ps1 -Target Codex
```

### 手动安装

1. 将 `SKILL.md`、`agents/`、`assets/` 复制到 `%USERPROFILE%\.codex\skills\agy-bridge\`，并将 `SKILL.md` 中的 `{{BRIDGE_EXE_PATH}}` 替换为本机 `agy-codex-bridge.exe` 的绝对路径；
2. 将 `templates/config.mcp.toml` 追加到 `%USERPROFILE%\.codex\config.toml`（替换 `{{BRIDGE_EXE_PATH}}`）；
3. 将 `templates/AGENTS.bridge.md` 追加到 `%USERPROFILE%\.codex\AGENTS.md`；
4. 完全退出并重启 Codex 桌面端。
