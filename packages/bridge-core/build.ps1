param(
    [string]$OutDir = ""
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$srcDir = Join-Path $root "src"
$binDir = if ([string]::IsNullOrWhiteSpace($OutDir)) { Join-Path $root "bin" } else { [System.IO.Path]::GetFullPath($OutDir) }
New-Item -ItemType Directory -Force -Path $binDir | Out-Null

$winDir = if ($env:WINDIR) { $env:WINDIR } else { "C:\Windows" }
$csc = Join-Path $winDir "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "未找到 Windows 内置 C# 编译器: $csc"
}

$outExe = Join-Path $binDir "agy-codex-bridge.exe"
$backupExe = Join-Path $binDir ("agy-codex-bridge.exe.bak." + [guid]::NewGuid().ToString("N"))
$tmpExe = Join-Path $binDir ("candidate-" + [guid]::NewGuid().ToString("N") + ".exe")
$sources = Get-ChildItem -Path $srcDir -Filter "*.cs" | Sort-Object Name | ForEach-Object { $_.FullName }

Write-Host "[Build] 正在编译 agy-codex-bridge.exe (v3.5.0) ..."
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

$ver = (& $tmpExe version).Trim()
if ($ver -notmatch '^3\.5\.0$') {
    Remove-Item -Force $tmpExe -ErrorAction SilentlyContinue
    throw "编译产物的版本号校验失败: $ver"
}

# 替换策略：先 File.Replace，再唯一备份名重命名并支持失败显式回滚（严禁按进程名强杀或盲删旧文件）
if (Test-Path -LiteralPath $outExe -PathType Leaf) {
    try {
        [System.IO.File]::Replace($tmpExe, $outExe, [NullString]::Value)
    } catch {
        $movedOld = $false
        $restoreErr = $null
        try {
            Move-Item -Force -Path $outExe -Destination $backupExe -ErrorAction Stop
            $movedOld = $true
            Move-Item -Force -Path $tmpExe -Destination $outExe -ErrorAction Stop
            Remove-Item -Force -LiteralPath $backupExe -ErrorAction SilentlyContinue
        } catch {
            $primaryErr = $_.Exception.Message
            if ($movedOld -and (Test-Path -LiteralPath $backupExe -PathType Leaf) -and -not (Test-Path -LiteralPath $outExe -PathType Leaf)) {
                try {
                    Move-Item -Force -Path $backupExe -Destination $outExe -ErrorAction Stop
                } catch {
                    $restoreErr = $_.Exception.Message
                }
            }
            if (Test-Path -LiteralPath $tmpExe -PathType Leaf) { Remove-Item -Force -LiteralPath $tmpExe -ErrorAction SilentlyContinue }
            if ($null -ne $restoreErr) {
                throw "热替换失败 ($primaryErr)，且回滚原文件失败 ($restoreErr)。原二进制完整保留在: $backupExe，请手动移回 $outExe。"
            }
            throw "目标可执行文件正在被占用且无法热替换 ($primaryErr): $outExe（已自动恢复原二进制）。请先运行 `"$outExe`" stop-service 或关闭引用该路径的客户端后重试。"
        }
    }
} else {
    Move-Item -Force -Path $tmpExe -Destination $outExe -ErrorAction Stop
}

$settingsSrc = Join-Path $root "settings.example.json"
if (Test-Path -LiteralPath $settingsSrc -PathType Leaf) {
    Copy-Item -Force $settingsSrc (Join-Path $binDir "settings.example.json")
}

# 生成便捷命令行垫片 bridge.cmd
$bridgeCmd = Join-Path $binDir "bridge.cmd"
Set-Content -Path $bridgeCmd -Encoding ASCII -Value "@echo off`r`n`"%~dp0agy-codex-bridge.exe`" %*`r`n"

Write-Host "[Build] 编译成功 -> $outExe ($ver)"
