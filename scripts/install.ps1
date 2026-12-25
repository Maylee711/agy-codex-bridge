param(
    [ValidateSet("All", "Core", "Antigravity", "Codex", "DSH")]
    [string]$Target = "All",

    [string]$InstallDir = "",

    [switch]$NoBuild,

    [switch]$SkipCodexConfig,

    [switch]$SkipCodexAgents,

    [switch]$SkipDshConfig
)

$ErrorActionPreference = "Stop"

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptDir

if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $InstallDir = Join-Path $env:LOCALAPPDATA "agy-codex-bridge"
}
$InstallDir = [System.IO.Path]::GetFullPath($InstallDir)
$binDir = Join-Path $InstallDir "bin"
$exePath = Join-Path $binDir "agy-codex-bridge.exe"
$exeJsonPath = $exePath.Replace('\', '\\')

function Read-Utf8([string]$Path) {
    return [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8)
}

function Write-Utf8NoBom([string]$Path, [string]$Content) {
    $parent = Split-Path -Parent $Path
    if (-not [string]::IsNullOrEmpty($parent)) {
        New-Item -ItemType Directory -Force -Path $parent | Out-Null
    }
    [System.IO.File]::WriteAllText($Path, $Content, $utf8NoBom)
}

function Render-Template([string]$Text) {
    return $Text.Replace("{{BRIDGE_EXE_JSON_PATH}}", $exeJsonPath).Replace("{{BRIDGE_EXE_PATH}}", $exePath)
}

function Copy-CoreSupportFiles([string]$SourceBaseDir) {
    $oldNotify = Join-Path $binDir "notify.ps1"
    if (Test-Path $oldNotify) { Remove-Item -Force $oldNotify -ErrorAction SilentlyContinue }
    $src = Join-Path $SourceBaseDir "settings.example.json"
    if (Test-Path $src) {
        Copy-Item -Force $src (Join-Path $binDir "settings.example.json")
    }
}

function Ensure-BridgeDataConfig {
    $baseDir = if (-not [string]::IsNullOrWhiteSpace($env:BRIDGE_V3_BASE)) {
        [System.IO.Path]::GetFullPath($env:BRIDGE_V3_BASE)
    } else {
        Join-Path $env:LOCALAPPDATA "AgyCodexBridge\v3"
    }
    $cfgDir = Join-Path $baseDir "config"
    $cfgFile = Join-Path $cfgDir "settings.json"
    New-Item -ItemType Directory -Force -Path $cfgDir | Out-Null

    if (-not (Test-Path $cfgFile)) {
        $example = Join-Path $binDir "settings.example.json"
        if (Test-Path $example) {
            Copy-Item -Force $example $cfgFile
            Write-Host "      已初始化默认 Bridge 配置 -> $cfgFile"
        }
    }
}

function Install-Core {
    Write-Host "[1/4] 正在安装核心桥接引擎 (v3.4.1) -> $InstallDir"
    New-Item -ItemType Directory -Force -Path $binDir | Out-Null

    $prebuiltExe = Join-Path $repoRoot "bin\agy-codex-bridge.exe"
    $coreRoot = Join-Path $repoRoot "packages\bridge-core"
    $buildScript = Join-Path $coreRoot "build.ps1"

    if ($NoBuild -and (Test-Path $prebuiltExe)) {
        Copy-Item -Force $prebuiltExe $exePath
        $prebuiltCmd = Join-Path $repoRoot "bin\bridge.cmd"
        if (Test-Path $prebuiltCmd) {
            Copy-Item -Force $prebuiltCmd (Join-Path $binDir "bridge.cmd")
        } else {
            Set-Content -Path (Join-Path $binDir "bridge.cmd") -Encoding ASCII -Value "@echo off`r`n`"%~dp0agy-codex-bridge.exe`" %*`r`n"
        }
        Copy-CoreSupportFiles (Join-Path $repoRoot "bin")
        Copy-CoreSupportFiles $coreRoot
        Write-Host "      已复制预编译二进制 -> $exePath"
    }
    elseif (Test-Path $buildScript) {
        & $buildScript -OutDir $binDir
    }
    elseif (Test-Path $prebuiltExe) {
        Copy-Item -Force $prebuiltExe $exePath
        Set-Content -Path (Join-Path $binDir "bridge.cmd") -Encoding ASCII -Value "@echo off`r`n`"%~dp0agy-codex-bridge.exe`" %*`r`n"
        Copy-CoreSupportFiles (Join-Path $repoRoot "bin")
        Write-Host "      已复制预编译二进制 -> $exePath"
    }
    else {
        throw "未找到源码编译脚本 ($buildScript) 或预编译二进制 ($prebuiltExe)。"
    }

    Ensure-BridgeDataConfig
}

function Install-AntigravityPlugin {
    $srcPlugin = Join-Path $repoRoot "packages\antigravity-plugin"
    if (-not (Test-Path $srcPlugin)) {
        throw "未找到 Antigravity 插件包目录: $srcPlugin"
    }

    $destPlugin = Join-Path $env:USERPROFILE ".gemini\config\plugins\agy-codex-bridge"
    Write-Host "[2/4] 正在安装 Antigravity 插件包 -> $destPlugin"

    New-Item -ItemType Directory -Force -Path $destPlugin | Out-Null
    Copy-Item -Recurse -Force (Join-Path $srcPlugin "assets") $destPlugin
    Copy-Item -Force (Join-Path $srcPlugin "plugin.json") (Join-Path $destPlugin "plugin.json")
    Copy-Item -Force (Join-Path $srcPlugin "README.md") (Join-Path $destPlugin "README.md")

    # 渲染 mcp_config.json
    $mcpTpl = Read-Utf8 (Join-Path $srcPlugin "mcp_config.template.json")
    Write-Utf8NoBom (Join-Path $destPlugin "mcp_config.json") (Render-Template $mcpTpl)

    # 渲染 rules/AGENTS.md
    $rulesTpl = Read-Utf8 (Join-Path $srcPlugin "rules\AGENTS.md")
    Write-Utf8NoBom (Join-Path $destPlugin "rules\AGENTS.md") (Render-Template $rulesTpl)

    # 渲染 skills/codex-bridge/SKILL.md
    $skillTpl = Read-Utf8 (Join-Path $srcPlugin "skills\codex-bridge\SKILL.md")
    Write-Utf8NoBom (Join-Path $destPlugin "skills\codex-bridge\SKILL.md") (Render-Template $skillTpl)

    Write-Host "      Antigravity 插件安装完成（如已打开 Antigravity，请重启生效）。"
}

function Install-CodexSkill {
    $srcCodex = Join-Path $repoRoot "packages\codex-skill"
    if (-not (Test-Path $srcCodex)) {
        throw "未找到 Codex 技能包目录: $srcCodex"
    }

    $codexHome = if (-not [string]::IsNullOrWhiteSpace($env:CODEX_HOME)) { $env:CODEX_HOME } else { Join-Path $env:USERPROFILE ".codex" }
    $destSkill = Join-Path $codexHome "skills\agy-bridge"
    Write-Host "[3/4] 正在安装 Codex 技能与配置 -> $codexHome"

    New-Item -ItemType Directory -Force -Path $destSkill | Out-Null
    Copy-Item -Recurse -Force (Join-Path $srcCodex "agents") $destSkill
    Copy-Item -Recurse -Force (Join-Path $srcCodex "assets") $destSkill

    $skillTpl = Read-Utf8 (Join-Path $srcCodex "SKILL.md")
    Write-Utf8NoBom (Join-Path $destSkill "SKILL.md") (Render-Template $skillTpl)

    # 增量合并 config.toml
    if (-not $SkipCodexConfig) {
        $configPath = Join-Path $codexHome "config.toml"
        $mcpBlock = (Render-Template (Read-Utf8 (Join-Path $srcCodex "templates\config.mcp.toml"))).Trim()
        if (Test-Path $configPath) {
            Copy-Item -Force $configPath "$configPath.bak"
            $existing = Read-Utf8 $configPath
            $pattern = '(?ms)^\[mcp_servers\.agy_codex_bridge\]\r?\n.*?(?=^\[|\z)'
            if ([regex]::IsMatch($existing, $pattern)) {
                $updated = [regex]::Replace($existing, $pattern, ($mcpBlock + "`r`n`r`n"), 1)
            } else {
                $sep = if ($existing.EndsWith("`n")) { "`r`n" } else { "`r`n`r`n" }
                $updated = $existing + $sep + $mcpBlock + "`r`n"
            }
            Write-Utf8NoBom $configPath $updated
        } else {
            Write-Utf8NoBom $configPath ($mcpBlock + "`r`n")
        }
        Write-Host "      已写入 MCP 配置 -> $configPath"
    }

    # 增量合并 AGENTS.md
    if (-not $SkipCodexAgents) {
        $agentsPath = Join-Path $codexHome "AGENTS.md"
        $startMarker = "<!-- agy-codex-bridge:start -->"
        $endMarker = "<!-- agy-codex-bridge:end -->"
        $rulesBody = (Read-Utf8 (Join-Path $srcCodex "templates\AGENTS.bridge.md")).Trim()
        $wrappedBlock = "$startMarker`r`n$rulesBody`r`n$endMarker"

        if (Test-Path $agentsPath) {
            Copy-Item -Force $agentsPath "$agentsPath.bak"
            $existing = Read-Utf8 $agentsPath
            $markerPattern = '(?s)<!-- agy-codex-bridge:start -->.*?<!-- agy-codex-bridge:end -->'
            $legacyPattern = '(?ms)^# Codex <-> Antigravity(?: <-> DeepSeek Harness)? 双向通用桥接规则.*?(?=^---|\z)'
            if ([regex]::IsMatch($existing, $markerPattern)) {
                $updated = [regex]::Replace($existing, $markerPattern, $wrappedBlock, 1)
            } elseif ([regex]::IsMatch($existing, $legacyPattern)) {
                $updated = [regex]::Replace($existing, $legacyPattern, ($wrappedBlock + "`r`n`r`n"), 1)
                Write-Host "      已自动将旧版桥接规则升级为 v3.4.1（保留其余自定义规则）。"
            } else {
                $sep = if ($existing.EndsWith("`n")) { "`r`n" } else { "`r`n`r`n" }
                $updated = $existing + $sep + $wrappedBlock + "`r`n"
            }
            Write-Utf8NoBom $agentsPath $updated
        } else {
            Write-Utf8NoBom $agentsPath ($wrappedBlock + "`r`n")
        }
        Write-Host "      已写入规则文件 -> $agentsPath"
    }

    Write-Host "      Codex 侧安装完成（请完全退出并重启 Codex 桌面端生效）。"
}

function Install-DshIntegration([bool]$OptionalWhenMissing) {
    $srcDsh = Join-Path $repoRoot "packages\dsh-integration"
    if (-not (Test-Path $srcDsh)) {
        if ($OptionalWhenMissing) { return }
        throw "未找到 DeepSeek Harness 接入包目录: $srcDsh"
    }

    $dshHome = if (-not [string]::IsNullOrWhiteSpace($env:DSH_HOME)) { $env:DSH_HOME } else { Join-Path $env:USERPROFILE ".dsh" }
    if ($OptionalWhenMissing -and -not (Test-Path $dshHome)) {
        Write-Host "[4/4] 未检测到 DeepSeek Harness 目录 ($dshHome)，已跳过 DSH 侧安装（如需安装请设置 DSH_HOME 或使用 -Target DSH）。"
        return
    }

    Write-Host "[4/4] 正在安装 DeepSeek Harness 技能与配置 -> $dshHome"
    $destSkill = Join-Path $dshHome "skills\ai-bridge"
    New-Item -ItemType Directory -Force -Path $destSkill | Out-Null
    Write-Utf8NoBom (Join-Path $destSkill "SKILL.md") (Render-Template (Read-Utf8 (Join-Path $srcDsh "SKILL.md")))

    # 增量合并 AGENTS.md
    $agentsPath = Join-Path $dshHome "AGENTS.md"
    $rulesBody = (Read-Utf8 (Join-Path $srcDsh "templates\AGENTS.bridge.md")).Trim()
    $wrappedRules = "<!-- BEGIN AI-BRIDGE RULES -->`r`n$rulesBody`r`n<!-- END AI-BRIDGE RULES -->`r`n"
    if (Test-Path $agentsPath) {
        Copy-Item -Force $agentsPath "$agentsPath.bak"
        $existing = Read-Utf8 $agentsPath
        $pat = '(?s)<!-- BEGIN AI-BRIDGE RULES -->.*?<!-- END AI-BRIDGE RULES -->\r?\n?'
        if ([regex]::IsMatch($existing, $pat)) {
            $updated = [regex]::Replace($existing, $pat, $wrappedRules, 1)
        } else {
            $updated = $wrappedRules + "`r`n" + $existing
        }
        Write-Utf8NoBom $agentsPath $updated
    } else {
        Write-Utf8NoBom $agentsPath $wrappedRules
    }
    Write-Host "      已写入规则文件 -> $agentsPath"

    # 增量合并 profiles\desktop\cordis.patch.yml
    if (-not $SkipDshConfig) {
        $patchPath = Join-Path $dshHome "profiles\desktop\cordis.patch.yml"
        $yamlExe = $exePath.Replace("'", "''")
        $mcpBlock = @(
            "# BEGIN AI-BRIDGE MCP"
            "- id: mcp-agy-codex-bridge"
            "  name: '@deepseek-ai/dsh-mcp-manager/server'"
            "  config:"
            "    serverName: agy_codex_bridge"
            "    transport: stdio"
            "    command: '$yamlExe'"
            "    args:"
            "      - mcp"
            "# END AI-BRIDGE MCP"
        ) -join "`r`n"
        if (Test-Path $patchPath) {
            Copy-Item -Force $patchPath "$patchPath.bak"
            $existing = Read-Utf8 $patchPath
            $pat = '(?ms)^# BEGIN AI-BRIDGE MCP(?: \(PAD\))?\r?\n.*?^# END AI-BRIDGE MCP\r?\n?'
            if ([regex]::IsMatch($existing, $pat)) {
                $updated = [regex]::Replace($existing, $pat, ($mcpBlock + "`r`n"), 1)
            } else {
                $sep = if ($existing.EndsWith("`n")) { "" } else { "`r`n" }
                $updated = $existing + $sep + $mcpBlock + "`r`n"
            }
            Write-Utf8NoBom $patchPath $updated
        } else {
            Write-Utf8NoBom $patchPath ($mcpBlock + "`r`n")
        }
        Write-Host "      已写入 DSH MCP 配置 -> $patchPath"
    }

    Write-Host "      DeepSeek Harness 侧安装完成（请重启 DeepSeek Harness 生效）。"
}

switch ($Target) {
    "All" {
        Install-Core
        Install-AntigravityPlugin
        Install-CodexSkill
        Install-DshIntegration $true
    }
    "Core" {
        Install-Core
    }
    "Antigravity" {
        if (-not (Test-Path $exePath)) { Install-Core }
        Install-AntigravityPlugin
    }
    "Codex" {
        if (-not (Test-Path $exePath)) { Install-Core }
        Install-CodexSkill
    }
    "DSH" {
        if (-not (Test-Path $exePath)) { Install-Core }
        Install-DshIntegration $false
    }
}

if (Test-Path $exePath) {
    Write-Host ""
    Write-Host "[Verify] 正在执行版本与健康检查..."
    $ver = & $exePath version
    Write-Host "      Bridge 版本: $ver"
    & $exePath system --action health
    Write-Host ""
    Write-Host "[Verify] 正在执行 doctor 模型目录探测..."
    & $exePath doctor
}

Write-Host ""
Write-Host "[Done] 安装完成！可执行文件路径: $exePath"
