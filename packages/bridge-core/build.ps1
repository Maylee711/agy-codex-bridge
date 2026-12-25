param(
    [string]$OutDir = ""
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$srcDir = Join-Path $root "src"
$binDir = if ([string]::IsNullOrWhiteSpace($OutDir)) { Join-Path $root "bin" } else { $OutDir }
New-Item -ItemType Directory -Force -Path $binDir | Out-Null

$winDir = if ($env:WINDIR) { $env:WINDIR } else { "C:\Windows" }
$csc = Join-Path $winDir "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "未找到 Windows 内置 C# 编译器: $csc"
}

$outExe = Join-Path $binDir "agy-codex-bridge.exe"
$oldExe = Join-Path $binDir "agy-codex-bridge.old.exe"
$tmpExe = Join-Path $binDir ("candidate-" + [guid]::NewGuid().ToString("N") + ".exe")
$sources = Get-ChildItem -Path $srcDir -Filter "*.cs" | Sort-Object Name | ForEach-Object { $_.FullName }

# 清理上一次遗留的已退出备份文件；若当前 exe 正在被 MCP 宿主占用，使用 Windows 原地重命名实现不断连热更新
Remove-Item -Force $oldExe -ErrorAction SilentlyContinue

Write-Host "[Build] 正在编译 agy-codex-bridge.exe (v3.4.1) ..."
$flags = @(
    '/nologo',
    '/target:exe',
    '/optimize+',
    '/platform:x64',
    '/codepage:65001',
    '/utf8output',
    '/r:System.Security.dll',
    '/r:System.Windows.Forms.dll'
)
& $csc @flags "/out:$tmpExe" $sources
if ($LASTEXITCODE -ne 0) {
    if (Test-Path $tmpExe) { Remove-Item -Force $tmpExe -ErrorAction SilentlyContinue }
    throw "编译失败，退出码: $LASTEXITCODE"
}

$ver = (& $tmpExe version)
if ($ver -notmatch '3\.4\.1') {
    Remove-Item -Force $tmpExe -ErrorAction SilentlyContinue
    throw "编译产物的版本号校验失败: $ver"
}

if (Test-Path $outExe) {
    try {
        [System.IO.File]::Replace($tmpExe, $outExe, [NullString]::Value)
    } catch {
        try {
            Move-Item -Force -Path $outExe -Destination $oldExe -ErrorAction Stop
            Move-Item -Force -Path $tmpExe -Destination $outExe -ErrorAction Stop
        } catch {
            Get-Process -Name "agy-codex-bridge" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            Start-Sleep -Milliseconds 300
            if (Test-Path $outExe) { Remove-Item -Force $outExe -ErrorAction SilentlyContinue }
            Move-Item -Force -Path $tmpExe -Destination $outExe -ErrorAction Stop
        }
    }
} else {
    Move-Item -Force -Path $tmpExe -Destination $outExe -ErrorAction Stop
}

# 移除旧版遗留桌面通知脚本并复制示例配置到输出目录
$oldNotify = Join-Path $binDir "notify.ps1"
if (Test-Path $oldNotify) {
    Remove-Item -Force $oldNotify -ErrorAction SilentlyContinue
}
$settingsSrc = Join-Path $root "settings.example.json"
if (Test-Path $settingsSrc) {
    Copy-Item -Force $settingsSrc (Join-Path $binDir "settings.example.json")
}

# 生成便捷命令行垫片 bridge.cmd
$bridgeCmd = Join-Path $binDir "bridge.cmd"
Set-Content -Path $bridgeCmd -Encoding ASCII -Value "@echo off`r`n`"%~dp0agy-codex-bridge.exe`" %*`r`n"

Write-Host "[Build] 编译成功 -> $outExe ($ver)"
