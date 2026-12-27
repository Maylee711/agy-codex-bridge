# `antigravity-plugin` (v3.5.0) — Antigravity 侧桥接插件包

本包用于将 `agy-codex-bridge` v3.5.0 以原生插件形式安装到 **Google Antigravity**（`%USERPROFILE%\.gemini\config\plugins\agy-codex-bridge`），让你在 Antigravity 对话中按四大铁律精准调用 **OpenAI Codex** 或 **DeepSeek Harness** 完成只读审核、实现任务或三端项目协作（任一目标端未安装时自动跳过，另一端照常互通）。

## 包含内容

- `plugin.json`：Antigravity 插件元数据（v3.5.0）与快捷推荐提示词
- `mcp_config.template.json`：MCP Server 配置模板（安装时自动渲染为 `mcp_config.json`）
- `rules/AGENTS.md`：Antigravity 侧 Bridge v3.5.0 四大铁律与完整协作规则（由 `packages/shared/rules.md` 自动渲染）
- `skills/codex-bridge/SKILL.md`：Codex / DeepSeek 跨端调用技能文档
- `assets/logo.svg`：插件图标

## 安装方式

推荐使用仓库根目录的一键安装脚本：

```powershell
.\scripts\install.ps1 -Target Antigravity
```

### 手动安装

1. 将本目录复制到 `%USERPROFILE%\.gemini\config\plugins\agy-codex-bridge`；
2. 将 `mcp_config.template.json` 复制为 `mcp_config.json`，把 `{{BRIDGE_EXE_JSON_PATH}}` 替换为本机 `agy-codex-bridge.exe` 的双反斜杠转义路径；
3. 重启 Antigravity 并在 Plugins Manager 中确认启用。
