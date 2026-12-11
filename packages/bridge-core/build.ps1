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
$sources = Get-ChildItem -Path $srcDir -Filter "*.cs" | Sort-Object Name | ForEach-Object { $_.FullName }

# 清理上一次遗留的已退出备份文件；若当前 exe 正在被 MCP 宿主占用，使用 Windows 原地重命名实现不断连热更新
Remove-Item -Force $oldExe -ErrorAction SilentlyContinue
if (Test-Path $outExe) {
    try {
        Move-Item -Force -Path $outExe -Destination $oldExe -ErrorAction Stop
    } catch {
        Get-Process -Name "agy-codex-bridge" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 300
    }
}

Write-Host "[Build] 正在编译 agy-codex-bridge.exe ..."
& $csc /nologo /target:exe /optimize+ /utf8output "/out:$outExe" $sources
if ($LASTEXITCODE -ne 0) {
    throw "编译失败，退出码: $LASTEXITCODE"
}

# 生成便捷命令行垫片 bridge.cmd
$bridgeCmd = Join-Path $binDir "bridge.cmd"
Set-Content -Path $bridgeCmd -Encoding ASCII -Value "@echo off`r`n`"%~dp0agy-codex-bridge.exe`" %*`r`n"

Write-Host "[Build] 编译成功 -> $outExe"
