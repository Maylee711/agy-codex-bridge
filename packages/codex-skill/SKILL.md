---
name: agy-bridge
description: >-
  OpenAI Codex 与 Google Antigravity (Gemini / Claude / Orchestrator) 双向通用调用技能。
  当用户要求调用 Antigravity / Gemini / Claude / Orchestrator 直接完成任务、修改代码、排查问题或只读咨询时使用此技能：
  实时拉取最新模型列表 -> 让用户确认「模型 + 思考强度（固定模型免选强度）」 -> 调用 bridge_invoke 一步到位完成交付（支持 session_id 多轮续聊）。
---

# Codex <-> Antigravity 双向通用调用指南

本技能配合全局 MCP 服务 `agy_codex_bridge`（底层 CLI：`{{BRIDGE_EXE_PATH}}`），提供按需一步直达的跨端模型调用能力。

## 标准调用三步曲

1. **实时获取最新模型列表**：
   调用只读工具 `bridge_list_models`，读取 `agy.model_families` 中的最新可用模型及各自支持的 `supported_efforts`、`effort_configurable`。
2. **让用户选择「模型 + 思考强度」**：
   - 若用户尚未指定模型，向用户询问模型与思考强度（2 个轻量单选）。
   - 注意：对于 `effort_configurable: false`（`supported_efforts: ["default"]`，如 Orchestrator 等固定配置系列），该模型自带固定思考配置，无需询问思考强度，调用时传 `effort="default"`（或省略 `effort`）即可。
3. **一步调用 `bridge_invoke` 完成交付**：
   - 自动判断 `mode`：需创建/修改文件或执行命令完成任务填 `"write"`；仅提问、分析或查看代码填 `"read-only"`。
   - 调用 `bridge_invoke(model=..., effort=..., mode=..., workspace=..., prompt=..., session_id=...)`（或 CLI `agy-codex-bridge.exe invoke ...`）。
   - 执行完毕后直接向用户汇报结果；后续基于原上下文追问或微调可传入 `session_id` 续聊。
