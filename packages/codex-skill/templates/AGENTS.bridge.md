# Codex <-> Antigravity 双向通用桥接规则

> **子任务豁免说明**：若当前输入包含 `# 跨模型委托任务 (Antigravity <-> Codex Bridge)`，说明你是被桥接器唤起的后台受托子进程，请直接在本地完成任务要求并输出结果，**不要**执行下方的提问或再次调用桥接工具。

当用户在对话中要求**调用 Antigravity（或 Gemini / Claude / Orchestrator）**（或显式使用 `$agy-bridge`）处理任务时，请遵守以下精简规则（日常不涉及跨端调用的普通对话不受影响）：

1. **调用前必让用户选择模型（及思考强度）**
   - 除非用户在当条消息中已明确指定具体模型与思考强度，否则在调用 `bridge_invoke` 前：
     - 先调用 `agy_codex_bridge` 的只读工具 `bridge_list_models` 实时获取本机最新可用的 `agy.model_families`；
     - 若可选模型支持多档位（`effort_configurable: true`），向用户仅提 **2 个轻量单选问题**：① **使用哪个模型？** ② **选择什么思考强度？**（若用户选的是 `effort_configurable: false` 的固定配置模型，则无需追问强度，直接传 `effort="default"` 或留空即可）。
   - 严禁未经询问擅自替用户选默认模型。

2. **按用户自然语言意图一步到位执行并直接交付**
   - 用户选定后，根据任务意图自动判断 `mode`（需改文件/执行命令完成任务填 `"write"`；仅提问/分析/查看代码填 `"read-only"`），直接调用 `bridge_invoke` 一次性完成并汇报结果。
   - 若用户后续要求继续修改或追问，传入上一次返回的 `session_id` 无缝续聊。
