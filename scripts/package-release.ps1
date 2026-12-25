param(
    [string]$Version = "v3.4.1"
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptDir
$distDir = Join-Path $repoRoot "dist"
$stageRoot = Join-Path $distDir "_stage"

if (Test-Path $distDir) {
    Remove-Item -Recurse -Force $distDir
}
New-Item -ItemType Directory -Force -Path $stageRoot | Out-Null

# 1. 编译核心二进制
$buildOut = Join-Path $stageRoot "bin"
& (Join-Path $repoRoot "packages\bridge-core\build.ps1") -OutDir $buildOut

function New-ZipFromDir([string]$SourceDir, [string]$ZipPath) {
    if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
    $attempt = 0
    while ($true) {
        $attempt++
        try {
            [System.IO.Compression.ZipFile]::CreateFromDirectory(
                $SourceDir,
                $ZipPath,
                [System.IO.Compression.CompressionLevel]::Optimal,
                $false
            )
            break
        } catch {
            if ($attempt -ge 5) { throw }
            if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath -ErrorAction SilentlyContinue }
            Start-Sleep -Milliseconds (300 * $attempt)
        }
    }
    Write-Host "[Package] 生成分包 -> $ZipPath"
}

# 2. 分包 1: bridge-core (含预编译 exe + 源码与示例配置)
$coreStage = Join-Path $stageRoot "core"
New-Item -ItemType Directory -Force -Path $coreStage | Out-Null
Copy-Item -Recurse -Force $buildOut (Join-Path $coreStage "bin")
Copy-Item -Recurse -Force (Join-Path $repoRoot "packages\bridge-core\src") (Join-Path $coreStage "src")
Copy-Item -Force (Join-Path $repoRoot "packages\bridge-core\build.ps1") (Join-Path $coreStage "build.ps1")
Copy-Item -Force (Join-Path $repoRoot "packages\bridge-core\settings.example.json") (Join-Path $coreStage "settings.example.json")
Copy-Item -Force (Join-Path $repoRoot "packages\bridge-core\README.md") (Join-Path $coreStage "README.md")
Copy-Item -Force (Join-Path $repoRoot "LICENSE") (Join-Path $coreStage "LICENSE")
New-ZipFromDir $coreStage (Join-Path $distDir "agy-codex-bridge-$Version-core-win-x64.zip")

# 3. 分包 2: antigravity-plugin
$agyStage = Join-Path $stageRoot "antigravity-plugin"
Copy-Item -Recurse -Force (Join-Path $repoRoot "packages\antigravity-plugin") $agyStage
Copy-Item -Force (Join-Path $repoRoot "LICENSE") (Join-Path $agyStage "LICENSE")
New-ZipFromDir $agyStage (Join-Path $distDir "agy-codex-bridge-$Version-antigravity-plugin.zip")

# 4. 分包 3: codex-skill
$codexStage = Join-Path $stageRoot "codex-skill"
Copy-Item -Recurse -Force (Join-Path $repoRoot "packages\codex-skill") $codexStage
Copy-Item -Force (Join-Path $repoRoot "LICENSE") (Join-Path $codexStage "LICENSE")
New-ZipFromDir $codexStage (Join-Path $distDir "agy-codex-bridge-$Version-codex-skill.zip")

# 5. 分包 4: dsh-integration
$dshStage = Join-Path $stageRoot "dsh-integration"
Copy-Item -Recurse -Force (Join-Path $repoRoot "packages\dsh-integration") $dshStage
Copy-Item -Force (Join-Path $repoRoot "LICENSE") (Join-Path $dshStage "LICENSE")
New-ZipFromDir $dshStage (Join-Path $distDir "agy-codex-bridge-$Version-dsh-integration.zip")

# 6. 分包 5: full all-in-one (含预编译二进制 + 全部分包 + 安装卸载脚本)
$fullStage = Join-Path $stageRoot "full"
New-Item -ItemType Directory -Force -Path (Join-Path $fullStage "scripts") | Out-Null
Copy-Item -Recurse -Force $buildOut (Join-Path $fullStage "bin")
Copy-Item -Recurse -Force (Join-Path $repoRoot "packages") (Join-Path $fullStage "packages")
Copy-Item -Force (Join-Path $repoRoot "scripts\install.ps1") (Join-Path $fullStage "scripts\install.ps1")
Copy-Item -Force (Join-Path $repoRoot "scripts\uninstall.ps1") (Join-Path $fullStage "scripts\uninstall.ps1")
Copy-Item -Force (Join-Path $repoRoot "README.md") (Join-Path $fullStage "README.md")
Copy-Item -Force (Join-Path $repoRoot "LICENSE") (Join-Path $fullStage "LICENSE")
New-ZipFromDir $fullStage (Join-Path $distDir "agy-codex-bridge-$Version-full-win-x64.zip")

# 清理临时 staging 目录并生成 SHA256SUMS.txt
Remove-Item -Recurse -Force $stageRoot

$zips = Get-ChildItem -Path $distDir -Filter "*.zip" | Sort-Object Name
if ($zips.Count -ne 5) {
    throw "预期生成 5 个分包 ZIP，实际仅生成 $($zips.Count) 个。"
}

$checksumLines = foreach ($z in $zips) {
    $hash = (Get-FileHash -Algorithm SHA256 -Path $z.FullName).Hash.ToLowerInvariant()
    "$hash  $($z.Name)"
}
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText((Join-Path $distDir "SHA256SUMS.txt"), (($checksumLines -join "`n") + "`n"), $utf8NoBom)

Write-Host ""
Write-Host "[Done] 全部 5 个 Release 分包生成完成 -> $distDir"
Get-ChildItem -Path $distDir | Format-Table Name, Length -AutoSize
