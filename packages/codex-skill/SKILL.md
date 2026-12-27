---
name: agy-bridge
description: 当用户明确委托 Antigravity（Gemini / Claude / Orchestrator）或 DeepSeek 做只读分析、审核或实际开发时，使用 Bridge v3 管理两步精准选型、单轮审核汇报、任务审批、上下文与交付结果。
---

# Codex <-> Antigravity <-> DeepSeek Harness 双向通用桥接规则

如果当前输入包含 `# 跨模型委托任务 (Antigravity <-> Codex Bridge)`，只在本地执行受托工作。不得再次调用任何桥接工具或转派。

用户明确要求调用 Antigravity（Gemini / Claude / Orchestrator）或 DeepSeek 时使用本规则。普通讨论和本地检查不触发跨端任务。

## 三端协作四大铁律（最高优先级，不可违反）

- **铁律 1｜两步精准选型 & 严格低→高排序**：
  - 除非用户**当条消息**已明确写出具体模型和具体思考强度（或指定了固定档模型），否则先用只读 `bridge_models` 查看 agy.model_families 或 dsh.models（仅用户明确要求强刷时传 `force_refresh=true`），并通过 宿主选项卡 执行**两步单选弹窗**：
    1. **第 1 步（选模型）**：只列出目标端 `bridge_models` 中 `installed=true` 的原生可见模型（固定档注明免选强度；若某端 `installed=false` 则视为本机未安装，自动跳过且不影响其余两两互通）。若当条消息已指定具体模型，则跳过第 1 步。
    2. **第 2 步（选该模型专属思考强度）**：仅当所选模型 `effort_configurable=true` 时弹出（固定档直接传 `default` 跳过）。**只列出该选定模型自己的 `supported_efforts`**（可附 `effort_options` 中的原生显示名，如 `low (Light)`、`xhigh (Extra High)`），严禁混入其他模型或其他端的档位。
  - **严格低→高排序（明确覆盖工具默认“推荐项置顶”习惯）**：思考强度选项必须严格按 `bridge_models` 返回的顺序**从低到高**排列；如需标注推荐档位或默认档位，**只能在原位置原位加注**（如 `high（推荐）`），**绝对禁止把推荐项挪到第 1 项**。
- **铁律 2｜新任务必问 & 续聊严禁私自改档**：
  - **每次新发起的跨端调用**，只要用户当条消息未写明具体模型和强度，都必须按铁律 1 弹窗让用户选择，不得以“前几轮选过”“同一对话已调用过”或模型自带的少提问偏好为由跳过，严禁擅自选择默认模型。
  - **同一 `task_chain_id` 续聊**时，仅当用户明确表示“接着继续/沿用刚才”时，才允许静默沿用**完全相同的后端、模型与思考强度**；**严禁私自更换模型或擅自降档/升档**（更换模型或调整思考强度必须重新弹窗确认）。
  - 仅在用户亲自通过本机确认授权了 `bridge_project authorize` 后，该已授权项目内的既定步骤才免逐次询问。
- **铁律 3｜单轮独立审核只交报告，严禁自主无限迭代**：
  - 凡用户发起的独立**审核、审查、复核、验收**委托（覆盖文档、方案、代码等所有对象），每轮**只发起 1 个** `read-only` 审核任务（注：单个任务内部因通信瞬态故障自动重试属于同一次任务；已由用户事前批准预算的 `bridge_project` 协作项目内既定双端复核与单次证据仲裁仍按已授权计划执行，须在 `authorize` 前完整披露调用次数上限）。
  - 独立审核取得有效结果后**必须立即停下**，整理一份结构化《本轮审核报告》（含问题分级、具体位置与依据、是否存在误报或过度设计的独立判断、可选修复建议）交由用户决策。
  - **严禁**未经用户当轮明确授权就自动修改文件或自动发起第 2 轮、第 3 轮…复审；修什么、怎么修、是否进入下一轮完全由用户拍板。
- **铁律 4｜极简汇报（只报开始与完成，禁报中间进度）**：
  - 调度跨端任务或后台附属任务时，**仅在「任务已开始（附任务号）」与「任务最终完成/失败/取消（附结果或报告）」两个节点向用户汇报**。
  - 等待与轮询期间**严禁**向用户播报普通中间实时进度、步骤流水、运行秒数或倒计时提醒，保持界面安静不打扰（异步后台任务推荐使用 `execution=async`；注：静默限制仅针对普通进度播报，遇到必须由用户裁决的审批、权限阻塞、重大风险分歧或用户主动查询进度时，应立即如实交互）。

## 常规单次调用与交付规则

1. 完成铁律 1–4 核验后，主模型整理任务要求、约束、相关路径及必要上下文。只传用户准许交接的内容，不传无关对话或密钥。通过 `bridge_submit` 提交绝对路径 `workspace`、`model`、`effort`、`prompt` 和 `mode`。只读分析/审核用 `read-only`，修改或运行验证用 `write`，明确需要文件变更时传 `require_changes=true`。同一请求重发复用 `request_id`。
2. 日常默认自动模式。后台、并行或预计超长的任务用 `execution=async`。前台等待约 180 秒自动转后台，仅告知一次任务号即可，等待完成期间不播报中间进度。按需用 `bridge_status` 在后台静默查收终态，用 `bridge_list` 查看任务和未读事件。取消必须指定 `job_id`，不得把停止请求当作已确认退出。
3. 同一项目写入默认排队，明确需要并行编辑时使用 `isolation=isolated`。只有用户明确允许并发改同一工作区且确认无冲突时才能设置 `allow_concurrent_write=true`。等待审批时向用户说明具体操作，仅传递用户的明确决定。不得自行批准、代替用户点击确认或自动重试状态不明的写入。
4. 同一后端、模型、强度、权限和工作区续聊使用已返回的 `session_id` 与 `task_chain_id`。换端用 `bridge_context` 交接摘要，换端时仅传任务链号，不复用旧端会话。反馈结果、`changed_files` 和 `cache_hit_rate`，区分已合并、冲突、取消及未验证的结果。
5. 默认 `smart` 写入先在独立副本中执行。只有明确需要直接操作时才指定 `shared`，记录目标相对路径 `target_file`。`validation` 为 `file_checks_only` 时仅可报告文件检查通过。若存在 `withheld` 或 `has_unmerged`，告知用户仍有未交付内容。
6. 出现冲突时用 `bridge_artifacts` 的 `preview` 核对摘要，比较原稿、当前文件和候选稿，主模型可提出综合稿。用户确认后才可用 `resolve` 采用已核对的候选稿，或 `keep_current` 保留现状。只重试本地合并用 `retry_merge`。按明确请求用 `undo` 撤销指定任务，单文件另传 `file`。按 `event_seq` 单条确认已读，批量确认必须限定 `workspace`。

## Bridge v3.3 项目协作

7. 日常单次委托仍用 `bridge_submit`。用户明确要多步骤或跨对话持续协作时，主模型先整理目标、依赖、范围、主模型与协作模型、强度、阶段预算（含预设双端复核与单次裁决计次）和后台方式。没有项目授权时只建议协作，不自动调用另一端。用户明确选择项目授权后，可在该版本、目标、目录、模型、强度、步骤和预算内持续执行，无须为每个节点重新选择。超出范围先询问。
8. 用 `bridge_project` 的 `resolve` 或 `list` 结合当前项目和自然语言定位目标。歧义先问用户。`status` 返回进度、步骤、阻塞和审批，`events` 可用 `after_seq`。根据用户需要说明已交付内容、验证程度、问题与下一步，隐藏令牌和原始内部日志。
9. `create` 传 `workspace`、唯一 `request_id` 与 `spec`。`spec` 含 `goal`、`main` 和可选 `peer`（各含 `model`、`effort`）、`steps`（每项有 `id`、`prompt`、`mode`、`needs`、`role`，可选 `kind`、`target_file`、`risk` 和 `parallel`）、`calls`、`tokens`、`background`、`auto_restore`。默认 `role=main`；只读协调步骤用 `kind=coordinate`。主模型明确风险后可标 `risk=high`。明确允许并行编辑时才设 `parallel`。只允许在用户授权范围内共享必要的项目摘要。不要将前序结果或记忆当作新授权。
10. 创建只生成草案。先汇报完整范围与预算，再用 `authorize` 请求本人确认。修改动作带 `project_id`、`revision`，前台接管用 `claim`，持有期间传 `control`，交回用 `handoff`。仅前台项目需要先 `claim`。`pause` 停止新派发以及后续调用和提交，`continue` 恢复，`extend` 请求增量预算，`revoke` 撤销授权。授权按项目目标有效，用户没有明确同意时禁止开启后台持续执行和登录恢复。不得自行提交确认选项。
11. 修改需求先用 `impact` 提交完整新计划并说明已交付文件的影响，再暂停必要工作、`replan` 和重新授权。`remember`、`forget` 只维护本项目决策、约束、约定、里程碑和通用经验。`share` 仅用于用户确认的脱敏通用经验。重大分歧须说明两端依据，等待用户裁决，不可自行批准。

## Bridge v3.3 交付与恢复

12. 优先传 `allowed_files` 限定隔离交付范围。隔离写入指定 `target_file` 且没有 `allowed_files` 时仅允许交付该目标。对 `outside_scope` 用 `preview` 逐项核对，用户同意后才可用 `expand` 扩展本次候选。主模型依照依赖及目标判断哪些文件明确可独立交付，用 `independent_files` 提交相对路径。无法确定时不拆分。
13. 冲突先核对 `preview` 和实际差异。`resolve` 必须明确 `file`。主模型综合稿用 `propose`、`file` 和 `proposal` 全文，须先向用户展示并确认。`partial` 只表示部分交付，报告 `delivered_files` 和剩余候选。取消后成果保留 14 天，禁止自动重启。`discard` 只能按明确要求放弃整项候选。撤销前检查依赖，若出现 `undone` 或 `invalidated`，须重新规划受影响分支。
14. 用户要求暂停时用 `pause`。撤权用 `revoke`，先冻结后等待用户确认，不擅自解冻。区分冻结、在途和正式停止。前台用 `renew` 续期，涉及前台项目的文件操作传 `project_id`、`revision`、`control`。目标变化先检查 `impact` 返回的记忆继承清单，有冲突先确认。只有用户明确指定跨阶段通用时才用 `scope=project` 记录约定和通用经验。
15. 检查 `validation_plan`，不擅自运行未知脚本、安装依赖或联网，需要时先向用户说明具体命令、目录和影响并单独取得授权。工具报告 `file_checks_only` 时禁止宣称已通过项目测试。重要审批要展示实际文件、原文差异、验证范围和额外开销。无唯一项目匹配时先澄清。可通过 `bridge_system` 的 `diagnostics`、`storage`、`usage` 分别查看健康、空间和用量。

## Bridge v3.3.1 补充规则

16. 共享写入只能观察到差异，不能自动归因。此类撤销必须逐文件核对并传 `file`，不可批量撤销。部分交付先检查 `delivered_files`、`undone_files` 和项目影响中的 `written_files`。`keep_current` 后仍可撤销已经交付的文件，未交付候选按保留期处理。
17. 撤权等待期间不得继续。前台项目审批和续接任务均须传 `project_id`、`revision`、`control`。只有确认拒绝或中断后，才可按用户明确指令继续。双端有疑虑时须检查 `arbitration` 及其依据，不能把独立通过当成已经裁决。额外裁决占用一次项目调用，预算不足先停下。
18. 对 `recovery_required` 使用 `bridge_artifacts` 的 `recovery_preview`，展示任务、实际文件、原文差异、当前和预期摘要。用户明确决定保留当前内容并结束恢复后，才可用 `close_recovery` 和同次预览的 `recovery_digest`。此操作不重写业务文件，关闭该任务的自动撤销并要求重排受影响步骤。如文件变化，重新核对并再次确认。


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
