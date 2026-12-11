---
name: codex-bridge
description: >-
  Antigravity 与 OpenAI Codex 双向通用调用技能。
  当用户要求调用 Codex 直接完成任务、修改代码、排查问题或只读咨询时激活此技能：
  实时拉取最新模型列表 -> 让用户通过 2 个单选确认「模型 + 思考强度」 -> 调用 bridge_invoke 一步到位完成交付（支持 session_id 多轮续聊）。
---

# Antigravity <-> Codex 双向通用调用指南

本技能配合 `agy-codex-bridge` MCP 服务（及备用原生 CLI `{{BRIDGE_EXE_PATH}}`），提供按需单步直达的跨端模型调用能力。

## 标准调用三步曲

1. **实时获取最新模型列表**：
   调用只读工具 `bridge_list_models`，读取 `codex.models` 中的最新模型 ID 与 `supported_efforts`。
2. **让用户选择「模型 + 思考强度」**：
   若用户尚未在当条消息中同时指定模型与思考强度，调用 `ask_question` 仅弹出 2 个轻量单选（① 本次使用的 Codex 模型，② 思考强度）。
3. **一步调用 `bridge_invoke` 完成交付**：
   - 自动判断 `mode`：需要落地创建/修改文件或执行命令完成任务填 `"write"`；仅提问、分析或查看代码填 `"read-only"`。
   - 调用 MCP 工具 `bridge_invoke(model=..., effort=..., mode=..., workspace=..., prompt=..., session_id=...)`。
   - 若当前会话需走 CLI 兜底，等价命令为：
     ```powershell
     & "{{BRIDGE_EXE_PATH}}" invoke `
       --model <model_id> --effort <effort> --mode <write|read-only> `
       --workspace "<工作区绝对路径>" --prompt "<完整任务说明>"
     ```
   - 拿到返回结果后直接向用户交付。如需基于原上下文继续追问或微调，传入返回的 `session_id`（或通过 `bridge_last_session` 查询最近一次 `session_id`）。
