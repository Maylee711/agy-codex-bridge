---
name: {{SKILL}}
description: 当用户明确委托 {{TARGET}} 做只读分析、审核或实际开发时，使用 Bridge v3 管理两步精准选型、单轮审核汇报、任务审批、上下文与交付结果。
---

{{RULES}}

## v3.5.0 操作速查

- `bridge_models` 返回三端原生可见目录（`agy` / `codex` / `dsh`）、各端安装状态（`installed`）、可用互通对（`available_backends` / `active_bridges`）、各模型专属 `supported_efforts`（严格从低到高）与 `effort_options`（含原生显示名与默认标记），以及 `selection_policy` 两步选型契约。本机未安装的后端自动标记 `installed=false` 并跳过，其余已安装后端保持两两互通。
- `bridge_submit` 允许 `execution=auto|async|sync`，超过前台等待时间后原任务继续执行。新任务使用唯一请求 ID；传入不属于所选模型原生档位的 `effort` 或指向未安装后端的 `model` 会被服务端直接拒绝。
- `bridge_status` 支持 `job_id`、`after_seq`、`wait_seconds`。以最后一个事件序号续取。轮询终止不会取消后台任务。
- `bridge_cancel` 用于终止指定任务。确认 `cancelled` 后再报告。不要自动撤销已写入文件。
- `bridge_list` 按工作区、状态或任务链查找。下次交互补充未读的重要事件。
- `bridge_resume` 需要任务号和明确的恢复指示，先审查已交付的差异。
- `bridge_approval` 支持 `list`、`approve`、`reject`。授权不扩大系统权限，恢复需明确指示。出现需交互的系统审批时交给用户。
- `bridge_context` 支持 `history`、`handoff`、`pin`、`unpin`。以 `context` 传递更新的授权摘要。
- `bridge_artifacts` 按任务号查询文件差异与成果。合并冲突时保留副本，通知用户。
- `bridge_system` 支持 `health`、`verify_runtime`、`usage`、`events`、`ack`、`prune`、`storage`、`diagnostics`，返回 `available_backends`、`active_bridges`、`sync_status` 与 `settings_hot_reload: true`（修改 `settings.json` 中 `max_auto_repair_rounds` / `codex_effort_filter` 等运行期配置后自动热生效，无需重启服务）。只在已汇报后确认对应事件。
- `bridge_project` 的 `spec` 中，`needs` 为步骤标识数组。`mode` 为 `read-only` 或 `write`，`role` 为 `main` 或 `peer`，`risk` 为 `auto` 或 `high`。记忆字段为 `key`、`value`、`category`（`decision`、`constraint`、`convention`、`milestone`、`lesson`）和可选 `tags` 数组。只读失败重试用 `retry` 并指定 `spec.step`。`share` 使用 `spec.key` 和 `spec.to`。`extend` 的 `calls` 和 `tokens` 均为正增量。预算次数涵盖重试、复核与修复，令牌按后端已报告的用量在下次启动前判断。
- 旧接口可通过单独的 `mcp --legacy` 入口调用，禁止将新旧接口同时向同一模型注册。
