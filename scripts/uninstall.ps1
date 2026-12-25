param(
    [ValidateSet("All", "Core", "Antigravity", "Codex", "DSH")]
    [string]$Target = "All",

    [string]$InstallDir = ""
)

$ErrorActionPreference = "Stop"
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $InstallDir = Join-Path $env:LOCALAPPDATA "agy-codex-bridge"
}

function Read-Utf8([string]$Path) {
    return [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8)
}

function Write-Utf8NoBom([string]$Path, [string]$Content) {
    [System.IO.File]::WriteAllText($Path, $Content, $utf8NoBom)
}

function Uninstall-Antigravity {
    $destPlugin = Join-Path $env:USERPROFILE ".gemini\config\plugins\agy-codex-bridge"
    if (Test-Path $destPlugin) {
        Remove-Item -Recurse -Force $destPlugin
        Write-Host "[Uninstall] 已移除 Antigravity 插件目录: $destPlugin"
    }
}

function Uninstall-Codex {
    $codexHome = if (-not [string]::IsNullOrWhiteSpace($env:CODEX_HOME)) { $env:CODEX_HOME } else { Join-Path $env:USERPROFILE ".codex" }
    $destSkill = Join-Path $codexHome "skills\agy-bridge"
    if (Test-Path $destSkill) {
        Remove-Item -Recurse -Force $destSkill
        Write-Host "[Uninstall] 已移除 Codex 技能目录: $destSkill"
    }

    $configPath = Join-Path $codexHome "config.toml"
    if (Test-Path $configPath) {
        $content = Read-Utf8 $configPath
        $pattern = '(?ms)\r?\n?^\[mcp_servers\.agy_codex_bridge\]\r?\n.*?(?=^\[|\z)'
        if ([regex]::IsMatch($content, $pattern)) {
            Copy-Item -Force $configPath "$configPath.uninstall.bak"
            $updated = [regex]::Replace($content, $pattern, "").TrimEnd() + "`r`n"
            Write-Utf8NoBom $configPath $updated
            Write-Host "[Uninstall] 已从 config.toml 移除 [mcp_servers.agy_codex_bridge]"
        }
    }

    $agentsPath = Join-Path $codexHome "AGENTS.md"
    if (Test-Path $agentsPath) {
        $content = Read-Utf8 $agentsPath
        $markerPattern = '(?s)\r?\n?<!-- agy-codex-bridge:start -->.*?<!-- agy-codex-bridge:end -->\r?\n?'
        if ([regex]::IsMatch($content, $markerPattern)) {
            Copy-Item -Force $agentsPath "$agentsPath.uninstall.bak"
            $updated = [regex]::Replace($content, $markerPattern, "").Trim()
            if ([string]::IsNullOrEmpty($updated)) {
                Remove-Item -Force $agentsPath
            } else {
                Write-Utf8NoBom $agentsPath ($updated + "`r`n")
            }
            Write-Host "[Uninstall] 已从 AGENTS.md 移除桥接规则块"
        }
    }
}

function Uninstall-Dsh {
    $dshHome = if (-not [string]::IsNullOrWhiteSpace($env:DSH_HOME)) { $env:DSH_HOME } else { Join-Path $env:USERPROFILE ".dsh" }
    $destSkill = Join-Path $dshHome "skills\ai-bridge"
    if (Test-Path $destSkill) {
        Remove-Item -Recurse -Force $destSkill
        Write-Host "[Uninstall] 已移除 DeepSeek Harness 技能目录: $destSkill"
    }

    $patchPath = Join-Path $dshHome "profiles\desktop\cordis.patch.yml"
    if (Test-Path $patchPath) {
        $content = Read-Utf8 $patchPath
        $pat = '(?ms)\r?\n?^# BEGIN AI-BRIDGE MCP(?: \(PAD\))?\r?\n.*?^# END AI-BRIDGE MCP\r?\n?'
        if ([regex]::IsMatch($content, $pat)) {
            Copy-Item -Force $patchPath "$patchPath.uninstall.bak"
            $updated = [regex]::Replace($content, $pat, "").TrimEnd()
            if ([string]::IsNullOrEmpty($updated)) { Remove-Item -Force $patchPath }
            else { Write-Utf8NoBom $patchPath ($updated + "`r`n") }
            Write-Host "[Uninstall] 已从 cordis.patch.yml 移除 AI-BRIDGE MCP 区块"
        }
    }

    $agentsPath = Join-Path $dshHome "AGENTS.md"
    if (Test-Path $agentsPath) {
        $content = Read-Utf8 $agentsPath
        $pat = '(?s)\r?\n?<!-- BEGIN AI-BRIDGE RULES -->.*?<!-- END AI-BRIDGE RULES -->\r?\n?'
        if ([regex]::IsMatch($content, $pat)) {
            Copy-Item -Force $agentsPath "$agentsPath.uninstall.bak"
            $updated = [regex]::Replace($content, $pat, "").Trim()
            if ([string]::IsNullOrEmpty($updated)) { Remove-Item -Force $agentsPath }
            else { Write-Utf8NoBom $agentsPath ($updated + "`r`n") }
            Write-Host "[Uninstall] 已从 DSH AGENTS.md 移除桥接规则块"
        }
    }
}

function Uninstall-Core {
    $exePath = Join-Path $InstallDir "bin\agy-codex-bridge.exe"
    if (Test-Path $exePath) {
        try { & $exePath stop-service | Out-Null } catch {}
        Start-Sleep -Milliseconds 300
    }
    Get-Process -Name "agy-codex-bridge" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 300
    if (Test-Path $InstallDir) {
        Remove-Item -Recurse -Force $InstallDir
        Write-Host "[Uninstall] 已移除核心安装目录: $InstallDir"
    }
    Write-Host "[Note] 若需清理历史任务与项目状态库，请手动检查: %LOCALAPPDATA%\AgyCodexBridge\v3"
}

switch ($Target) {
    "All" {
        Uninstall-Antigravity
        Uninstall-Codex
        Uninstall-Dsh
        Uninstall-Core
    }
    "Antigravity" { Uninstall-Antigravity }
    "Codex" { Uninstall-Codex }
    "DSH" { Uninstall-Dsh }
    "Core" { Uninstall-Core }
}

Write-Host "[Done] 卸载完成。"
