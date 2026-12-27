# `codex-skill` (v3.5.0) — Codex 侧技能与规则包

本包用于在 **OpenAI Codex（桌面端 / CLI / IDE 扩展）** 中接入 `agy-codex-bridge` v3.5.0，让你在 Codex 对话里按四大铁律精准调用本机 **Google Antigravity（Gemini / Claude / Orchestrator）** 或 **DeepSeek Harness** 完成只读审核、开发实现或三端项目协作（任一目标端未安装时自动跳过，另一端照常互通）。

## 包含内容

- `SKILL.md`：Codex 技能文档（`$agy-bridge`，由 `packages/shared/` 渲染，包含 v3.5.0 四大铁律、完整规则与工具速查）
- `agents/openai.yaml`：Codex 桌面端技能展示元数据（名称、简介、图标、默认提示词）
- `assets/logo.svg`：技能图标
- `templates/AGENTS.bridge.md`：写入 Codex `AGENTS.md` 的 Bridge v3.5.0 规则片段
- `templates/config.mcp.toml`：写入 Codex `config.toml` 的 `[mcp_servers.agy_codex_bridge]` 片段（透传 `BRIDGE_V3_BASE` / `DSH_HOME` / 自定义二进制路径）

## 安装方式

推荐使用仓库根目录的一键安装脚本（安全增量合并到 `config.toml` 与 `AGENTS.md`，不会覆盖原有规则或配置）：

```powershell
.\scripts\install.ps1 -Target Codex
```

### 手动安装

1. 将 `SKILL.md`、`agents/`、`assets/` 复制到 `%USERPROFILE%\.codex\skills\agy-bridge\`（若已设置 `CODEX_HOME` 则复制到 `%CODEX_HOME%\skills\agy-bridge\`）；
2. 将 `templates/config.mcp.toml` 追加到 `config.toml`（把 `{{BRIDGE_EXE_PATH}}` 替换为本机 `agy-codex-bridge.exe` 的绝对路径）；
3. 将 `templates/AGENTS.bridge.md` 追加到 `AGENTS.md`；
4. 完全退出并重启 Codex 桌面端。
