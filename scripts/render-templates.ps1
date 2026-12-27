param(
    [string]$RepoRoot = ""
)

$ErrorActionPreference = "Stop"
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
}

$sharedDir = Join-Path $RepoRoot "packages\shared"
$rulesTpl = [System.IO.File]::ReadAllText((Join-Path $sharedDir "rules.md"), [System.Text.Encoding]::UTF8)
$skillTpl = [System.IO.File]::ReadAllText((Join-Path $sharedDir "skill.md"), [System.Text.Encoding]::UTF8)

function Expand-BridgeRules([string]$Target, [string]$Catalog, [string]$Ask) {
    return $rulesTpl.Replace("{{TARGET}}", $Target).Replace("{{CATALOG}}", $Catalog).Replace("{{ASK}}", $Ask)
}

function Write-Utf8NoBom([string]$Path, [string]$Content) {
    $parent = Split-Path -Parent $Path
    if (-not [string]::IsNullOrEmpty($parent)) {
        New-Item -ItemType Directory -Force -Path $parent | Out-Null
    }
    [System.IO.File]::WriteAllText($Path, $Content, $utf8NoBom)
}

$agyRules   = Expand-BridgeRules "Codex 或 DeepSeek" "codex.models 或 dsh.models" "ask_question"
$codexRules = Expand-BridgeRules "Antigravity（Gemini / Claude / Orchestrator）或 DeepSeek" "agy.model_families 或 dsh.models" "宿主选项卡"
$dshRules   = Expand-BridgeRules "Codex 或 Antigravity（Gemini / Claude / Orchestrator）" "codex.models 或 agy.model_families" "单选提问"

$agySkill   = $skillTpl.Replace("{{SKILL}}", "codex-bridge").Replace("{{TARGET}}", "Codex 或 DeepSeek").Replace("{{RULES}}", $agyRules)
$codexSkill = $skillTpl.Replace("{{SKILL}}", "agy-bridge").Replace("{{TARGET}}", "Antigravity（Gemini / Claude / Orchestrator）或 DeepSeek").Replace("{{RULES}}", $codexRules)
$dshSkill   = $skillTpl.Replace("{{SKILL}}", "ai-bridge").Replace("{{TARGET}}", "Codex 或 Antigravity（Gemini / Claude / Orchestrator）").Replace("{{RULES}}", $dshRules)

Write-Utf8NoBom (Join-Path $RepoRoot "packages\antigravity-plugin\rules\AGENTS.md") $agyRules
Write-Utf8NoBom (Join-Path $RepoRoot "packages\antigravity-plugin\skills\codex-bridge\SKILL.md") $agySkill

Write-Utf8NoBom (Join-Path $RepoRoot "packages\codex-skill\templates\AGENTS.bridge.md") $codexRules
Write-Utf8NoBom (Join-Path $RepoRoot "packages\codex-skill\SKILL.md") $codexSkill

Write-Utf8NoBom (Join-Path $RepoRoot "packages\dsh-plugin\templates\AGENTS.bridge.md") $dshRules
Write-Utf8NoBom (Join-Path $RepoRoot "packages\dsh-plugin\skill\SKILL.md") $dshSkill

Write-Host "[Render] 已从 packages/shared/ 单一模板真源同步渲染 Antigravity / Codex / DSH 三端规则与技能。"
