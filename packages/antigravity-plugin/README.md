# `antigravity-plugin` — Antigravity 侧桥接插件包

本包用于将 `agy-codex-bridge` 以原生插件形式安装到 **Google Antigravity**（`%USERPROFILE%\.gemini\config\plugins\agy-codex-bridge`），让你在 Antigravity 对话中随时按需调用 OpenAI Codex。

## 包含内容

- `plugin.json`：Antigravity 插件元数据与快捷推荐提示词
- `mcp_config.template.json`：MCP Server 配置模板（安装时自动渲染为 `mcp_config.json`）
- `rules/AGENTS.md`：Antigravity 侧触发与交互规则（先拉取模型并询问「模型 + 思考强度」，再一步交付）
- `skills/codex-bridge/SKILL.md`：Codex 跨端调用技能文档
- `assets/logo.svg`：插件图标

## 安装方式

推荐使用仓库根目录的一键安装脚本（会自动替换本机真实路径并生成 `mcp_config.json`）：

```powershell
.\scripts\install.ps1 -Target Antigravity
```

### 手动安装

1. 将本目录复制到 `%USERPROFILE%\.gemini\config\plugins\agy-codex-bridge`；
2. 将 `mcp_config.template.json` 复制为 `mcp_config.json`，把 `{{BRIDGE_EXE_JSON_PATH}}` 替换为本机 `agy-codex-bridge.exe` 的双反斜杠转义路径；
3. 将 `rules/AGENTS.md` 与 `skills/codex-bridge/SKILL.md` 中的 `{{BRIDGE_EXE_PATH}}` 替换为实际 exe 路径；
4. 重启 Antigravity 并在 Plugins Manager 中确认启用。
