# `dsh-integration` (v3.4.1) — DeepSeek Harness 侧技能与接入包

本包用于在 **DeepSeek Harness** 中接入 `agy-codex-bridge` v3.4.1，让你在 DeepSeek Harness 对话里按四大铁律精准调用本机 **OpenAI Codex** 或 **Google Antigravity（Gemini / Claude / Orchestrator）**，并与三端共享同一后台桥接服务、任务队列与项目记忆。

## 包含内容

- `SKILL.md`：DeepSeek Harness 技能文档（`ai-bridge`，包含 v3.4.1 四大铁律、完整规则与工具速查）
- `templates/AGENTS.bridge.md`：增量写入 DSH `AGENTS.md` 的 Bridge v3.4.1 规则片段

## 安装方式

推荐使用仓库根目录的一键安装脚本（安全增量合并到 `AGENTS.md` 与 `profiles\desktop\cordis.patch.yml`，自动保留原有规则和配置）：

```powershell
# 若 DeepSeek Harness 数据目录不在 %USERPROFILE%\.dsh，请先设置 $env:DSH_HOME
.\scripts\install.ps1 -Target DSH
```

> 若 DeepSeek Harness 程序本体安装在非默认位置，也可在 `%LOCALAPPDATA%\AgyCodexBridge\v3\config\settings.json` 中配置 `dsh_bin` 与 `dsh_home`。
