param(
    [string]$Version = "v3.5.0",
    [string]$PrebuiltExe = ""
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem

if ($Version -cnotmatch '^v\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
    throw "非法发布版本号格式: $Version（预期形如 v3.5.0）"
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptDir
$distDir = Join-Path $repoRoot "dist"
$stageRoot = Join-Path $distDir "_stage"
$plainVersion = $Version.Substring(1)

# 0. 验证 packages/dsh-plugin/package.json 版本号以及三端规则模板是否已从 packages/shared/ 严格逐字节同步
$dshPkgPath = Join-Path $repoRoot "packages\dsh-plugin\package.json"
$dshPkg = (Get-Content -Raw -Encoding UTF8 $dshPkgPath) | ConvertFrom-Json
if ($dshPkg.version -cne $plainVersion) {
    throw "packages/dsh-plugin/package.json version ($($dshPkg.version)) 与发布版本 ($plainVersion) 不一致。"
}

$renderCheckDir = Join-Path ([System.IO.Path]::GetTempPath()) ("agy-bridge-render-check-" + [guid]::NewGuid().ToString("N"))
try {
    New-Item -ItemType Directory -Force -Path (Join-Path $renderCheckDir "packages\shared") | Out-Null
    Copy-Item -Force (Join-Path $repoRoot "packages\shared\rules.md") (Join-Path $renderCheckDir "packages\shared\rules.md")
    Copy-Item -Force (Join-Path $repoRoot "packages\shared\skill.md") (Join-Path $renderCheckDir "packages\shared\skill.md")
    & (Join-Path $scriptDir "render-templates.ps1") -RepoRoot $renderCheckDir | Out-Null
    $renderedPairs = @(
        "packages\antigravity-plugin\rules\AGENTS.md",
        "packages\antigravity-plugin\skills\codex-bridge\SKILL.md",
        "packages\codex-skill\templates\AGENTS.bridge.md",
        "packages\codex-skill\SKILL.md",
        "packages\dsh-plugin\templates\AGENTS.bridge.md",
        "packages\dsh-plugin\skill\SKILL.md"
    )
    foreach ($rel in $renderedPairs) {
        $actual = [System.IO.File]::ReadAllText((Join-Path $repoRoot $rel), [System.Text.Encoding]::UTF8)
        $expect = [System.IO.File]::ReadAllText((Join-Path $renderCheckDir $rel), [System.Text.Encoding]::UTF8)
        if (-not [string]::Equals($actual, $expect, [System.StringComparison]::Ordinal)) {
            throw "模板漂移：$rel 与 packages/shared/ 渲染结果不一致，请先运行 .\scripts\render-templates.ps1。"
        }
    }
    foreach ($pair in @(
        @("packages\shared\rules.md", "packages\dsh-plugin\templates\rules.template.md"),
        @("packages\shared\skill.md", "packages\dsh-plugin\templates\skill.template.md"),
        @("scripts\sync-hosts.ps1", "packages\dsh-plugin\scripts\sync-hosts.ps1")
    )) {
        $a = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $repoRoot $pair[0])).Hash
        $b = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $repoRoot $pair[1])).Hash
        if ($a -cne $b) {
            throw "同步漂移：$($pair[1]) 与 $($pair[0]) SHA-256 不一致。"
        }
    }
} finally {
    if (Test-Path $renderCheckDir) { Remove-Item -Recurse -Force $renderCheckDir -ErrorAction SilentlyContinue }
}

if (Test-Path $distDir) {
    Remove-Item -Recurse -Force $distDir
}
New-Item -ItemType Directory -Force -Path $stageRoot | Out-Null

# 显式受管发布文件白名单（彻底杜绝排除法漏掉本地临时/敏感文件）
$coreSrcAllowlist = @(
    "Api.cs", "BinaryLocator.cs", "Coordinator.cs", "Delivery.cs", "DispatchPolicy.cs",
    "Host.cs", "JsonLite.cs", "Lifecycle.cs", "Meter.cs", "Metrics.cs",
    "ModelCatalog.cs", "Process.cs", "Projects.cs", "RecoveryReview.cs", "Scheduler.cs",
    "Snapshots.cs", "Store.cs", "Transactions.cs", "Workspace.cs"
)
$coreMetaAllowlist = @("build.ps1", "settings.example.json", "README.md")
$binAllowlist      = @("agy-codex-bridge.exe", "bridge.cmd")
$sharedAllowlist   = @("rules.md", "skill.md")
$agyAllowlist      = @(
    "assets\logo.svg", "mcp_config.template.json", "plugin.json",
    "README.md", "rules\AGENTS.md", "skills\codex-bridge\SKILL.md"
)
$codexAllowlist    = @(
    "agents\openai.yaml", "assets\logo.svg", "README.md",
    "SKILL.md", "templates\AGENTS.bridge.md", "templates\config.mcp.toml"
)
$dshAllowlist      = @(
    "assets\icon-180.png", "cordis.patch.yml", "lib\index.mjs", "LICENSE",
    "package.json", "README.md", "scripts\sync-hosts.ps1", "skill\SKILL.md",
    "templates\AGENTS.bridge.md", "templates\rules.template.md", "templates\skill.template.md"
)
$scriptAllowlist   = @("install.ps1", "uninstall.ps1", "sync-hosts.ps1", "render-templates.ps1")

function Copy-AllowlistFiles([string]$SourceRoot, [string]$DestRoot, [string[]]$RelFiles) {
    New-Item -ItemType Directory -Force -Path $DestRoot | Out-Null
    foreach ($rel in $RelFiles) {
        $src = Join-Path $SourceRoot $rel
        if (-not (Test-Path -LiteralPath $src -PathType Leaf)) {
            throw "发布白名单缺少必需文件: $src"
        }
        $fi = Get-Item -LiteralPath $src -Force
        if ($fi.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
            throw "拒绝打包重解析点文件: $src"
        }
        $dst = Join-Path $DestRoot $rel
        $parent = Split-Path -Parent $dst
        if (-not (Test-Path -LiteralPath $parent)) {
            New-Item -ItemType Directory -Force -Path $parent | Out-Null
        }
        Copy-Item -Force -LiteralPath $src -Destination $dst
    }
}

function New-ZipFromDir([string]$SourceDir, [string]$ZipPath, [int]$ExpectedCount) {
    $stagedFiles = @(Get-ChildItem -LiteralPath $SourceDir -Recurse -File -Force)
    if ($stagedFiles.Count -ne $ExpectedCount) {
        throw "归档暂存文件数异常 ($ZipPath): 预期 $ExpectedCount，实际 $($stagedFiles.Count)"
    }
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
    $zip = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        $entries = @($zip.Entries | Where-Object { -not $_.FullName.EndsWith("/") })
        if ($entries.Count -ne $ExpectedCount) {
            throw "归档条目校验失败 ($ZipPath): 预期 $ExpectedCount，实际 $($entries.Count)"
        }
        foreach ($e in $entries) {
            if ($e.FullName -match '(^|[/\\])(mcp_config\.json|notify\.ps1)$' -or $e.FullName -match '\.(bak|tmp)$') {
                throw "归档中出现受禁文件: $($e.FullName) ($ZipPath)"
            }
        }
    } finally {
        $zip.Dispose()
    }
    Write-Host "[Package] 生成并校验分包 ($ExpectedCount 文件) -> $ZipPath"
}

# 1. 准备核心二进制：传入 -PrebuiltExe 时直接复用已验收的唯一候选 EXE（保证候选与全部发布归档 SHA-256 严格一致）
$buildOut = Join-Path $stageRoot "bin"
New-Item -ItemType Directory -Force -Path $buildOut | Out-Null
if (-not [string]::IsNullOrWhiteSpace($PrebuiltExe)) {
    $resolvedPre = [System.IO.Path]::GetFullPath($PrebuiltExe)
    if (-not (Test-Path -LiteralPath $resolvedPre -PathType Leaf)) {
        throw "指定的 -PrebuiltExe 不存在: $resolvedPre"
    }
    $preAttr = [System.IO.File]::GetAttributes($resolvedPre)
    if (($preAttr -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "拒绝复用符号链接/重解析点作为 -PrebuiltExe: $resolvedPre"
    }
    $preVer = (& $resolvedPre version).Trim()
    if ($LASTEXITCODE -ne 0 -or $preVer -cne $plainVersion) {
        throw "-PrebuiltExe 版本号不匹配: 实际=$preVer，预期=$plainVersion"
    }
    Copy-Item -Force -LiteralPath $resolvedPre -Destination (Join-Path $buildOut "agy-codex-bridge.exe")
    Set-Content -Path (Join-Path $buildOut "bridge.cmd") -Encoding ASCII -Value "@echo off`r`n`"%~dp0agy-codex-bridge.exe`" %*`r`n"
    Write-Host "[Package] 复用已验收预编译二进制 -> $resolvedPre"
} else {
    & (Join-Path $repoRoot "packages\bridge-core\build.ps1") -OutDir $buildOut
}
$expectedExeSha = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $buildOut "agy-codex-bridge.exe")).Hash
Write-Host "[Package] 绑定唯一核心二进制 SHA-256: $expectedExeSha"

# 2. 分包 1: bridge-core (2 bin + 19 src + 3 meta + 1 LICENSE = 25)
$coreStage = Join-Path $stageRoot "core"
Copy-AllowlistFiles $buildOut (Join-Path $coreStage "bin") $binAllowlist
Copy-AllowlistFiles (Join-Path $repoRoot "packages\bridge-core\src") (Join-Path $coreStage "src") $coreSrcAllowlist
Copy-AllowlistFiles (Join-Path $repoRoot "packages\bridge-core") $coreStage $coreMetaAllowlist
Copy-AllowlistFiles $repoRoot $coreStage @("LICENSE")
$coreExpected = $binAllowlist.Count + $coreSrcAllowlist.Count + $coreMetaAllowlist.Count + 1
New-ZipFromDir $coreStage (Join-Path $distDir "agy-codex-bridge-$Version-core-win-x64.zip") $coreExpected

# 3. 分包 2: antigravity-plugin (6 files + 1 LICENSE = 7)
$agyStage = Join-Path $stageRoot "antigravity-plugin"
Copy-AllowlistFiles (Join-Path $repoRoot "packages\antigravity-plugin") $agyStage $agyAllowlist
Copy-AllowlistFiles $repoRoot $agyStage @("LICENSE")
New-ZipFromDir $agyStage (Join-Path $distDir "agy-codex-bridge-$Version-antigravity-plugin.zip") ($agyAllowlist.Count + 1)

# 4. 分包 3: codex-skill (6 files + 1 LICENSE = 7)
$codexStage = Join-Path $stageRoot "codex-skill"
Copy-AllowlistFiles (Join-Path $repoRoot "packages\codex-skill") $codexStage $codexAllowlist
Copy-AllowlistFiles $repoRoot $codexStage @("LICENSE")
New-ZipFromDir $codexStage (Join-Path $distDir "agy-codex-bridge-$Version-codex-skill.zip") ($codexAllowlist.Count + 1)

# 5. 分包 4: dsh-plugin (11 files + 2 bin = 13; 同时产出 DSH 插件市场标准 .tgz 与 .zip)
$dshStage = Join-Path $stageRoot "dsh-plugin"
Copy-AllowlistFiles (Join-Path $repoRoot "packages\dsh-plugin") $dshStage $dshAllowlist
Copy-AllowlistFiles $buildOut (Join-Path $dshStage "bin") $binAllowlist
$dshExpected = $dshAllowlist.Count + $binAllowlist.Count
New-ZipFromDir $dshStage (Join-Path $distDir "agy-codex-bridge-$Version-dsh-plugin.zip") $dshExpected

$npmCmd = Get-Command "npm.cmd" -ErrorAction SilentlyContinue
if (-not $npmCmd) { $npmCmd = Get-Command "npm" -ErrorAction SilentlyContinue }
if (-not $npmCmd) {
    throw "打包 DSH 插件市场 .tgz 需要 npm（请确保 Node.js / npm 在 PATH 中）。"
}
Push-Location $dshStage
try {
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $packOut = & $npmCmd.Source pack --pack-destination $distDir 2>&1
        $packExit = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prevEap
    }
    if ($packExit -ne 0) {
        $packOut | ForEach-Object { Write-Host $_ }
        throw "npm pack 失败，退出码: $packExit"
    }
} finally {
    Pop-Location
}
$expectedTgz = Join-Path $distDir "dsh-agy-codex-bridge-$plainVersion.tgz"
if (-not (Test-Path -LiteralPath $expectedTgz -PathType Leaf)) {
    throw "未生成预期的 DSH 插件市场包: $expectedTgz"
}
Write-Host "[Package] 生成 DSH 插件市场包 -> $expectedTgz"

# 6. 分包 5: full all-in-one (显式白名单组合)
$fullStage = Join-Path $stageRoot "full"
Copy-AllowlistFiles $buildOut (Join-Path $fullStage "bin") $binAllowlist
Copy-AllowlistFiles (Join-Path $repoRoot "packages\shared") (Join-Path $fullStage "packages\shared") $sharedAllowlist
Copy-AllowlistFiles (Join-Path $repoRoot "packages\bridge-core\src") (Join-Path $fullStage "packages\bridge-core\src") $coreSrcAllowlist
Copy-AllowlistFiles (Join-Path $repoRoot "packages\bridge-core") (Join-Path $fullStage "packages\bridge-core") $coreMetaAllowlist
Copy-AllowlistFiles (Join-Path $repoRoot "packages\antigravity-plugin") (Join-Path $fullStage "packages\antigravity-plugin") $agyAllowlist
Copy-AllowlistFiles (Join-Path $repoRoot "packages\codex-skill") (Join-Path $fullStage "packages\codex-skill") $codexAllowlist
Copy-AllowlistFiles (Join-Path $repoRoot "packages\dsh-plugin") (Join-Path $fullStage "packages\dsh-plugin") $dshAllowlist
Copy-AllowlistFiles (Join-Path $repoRoot "scripts") (Join-Path $fullStage "scripts") $scriptAllowlist
Copy-AllowlistFiles $repoRoot $fullStage @("README.md", "LICENSE")
$fullExpected = $binAllowlist.Count + $sharedAllowlist.Count + $coreSrcAllowlist.Count + $coreMetaAllowlist.Count + $agyAllowlist.Count + $codexAllowlist.Count + $dshAllowlist.Count + $scriptAllowlist.Count + 2
New-ZipFromDir $fullStage (Join-Path $distDir "agy-codex-bridge-$Version-full-win-x64.zip") $fullExpected

# 校验全部 3 个含 EXE 的 ZIP 归档 + DSH .tgz 内部 agy-codex-bridge.exe SHA-256 与绑定候选严格一致
foreach ($exeZip in @(
    "agy-codex-bridge-$Version-core-win-x64.zip",
    "agy-codex-bridge-$Version-dsh-plugin.zip",
    "agy-codex-bridge-$Version-full-win-x64.zip"
)) {
    $zf = [System.IO.Compression.ZipFile]::OpenRead((Join-Path $distDir $exeZip))
    try {
        $entry = $zf.Entries | Where-Object { ($_.FullName -replace '\\', '/') -ceq 'bin/agy-codex-bridge.exe' } | Select-Object -First 1
        if ($null -eq $entry) { throw "归档缺少 bin/agy-codex-bridge.exe: $exeZip" }
        $st = $entry.Open()
        try {
            $shaAlg = [System.Security.Cryptography.SHA256]::Create()
            try { $entryHash = [System.BitConverter]::ToString($shaAlg.ComputeHash($st)).Replace('-', '') } finally { $shaAlg.Dispose() }
        } finally { $st.Dispose() }
        if ($entryHash -cne $expectedExeSha) {
            throw "归档内 EXE SHA-256 与候选不一致 ($exeZip): actual=$entryHash expected=$expectedExeSha"
        }
    } finally { $zf.Dispose() }
}
# 同步实算校验 DSH .tgz 内部 package/bin/agy-codex-bridge.exe SHA-256
$tgzVerifyDir = Join-Path $stageRoot "tgz-verify"
New-Item -ItemType Directory -Force -Path $tgzVerifyDir | Out-Null
$prevEapTgz = $ErrorActionPreference
$ErrorActionPreference = "Continue"
try {
    & tar -xzf $expectedTgz -C $tgzVerifyDir "package/bin/agy-codex-bridge.exe" 2>&1 | Out-Null
    $tarCode = $LASTEXITCODE
} finally {
    $ErrorActionPreference = $prevEapTgz
}
$tgzExePath = Join-Path $tgzVerifyDir "package\bin\agy-codex-bridge.exe"
if ($tarCode -ne 0 -or -not (Test-Path -LiteralPath $tgzExePath -PathType Leaf)) {
    throw "归档缺少 package/bin/agy-codex-bridge.exe 或解压校验失败: $expectedTgz"
}
$tgzExeHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $tgzExePath).Hash
if ($tgzExeHash -cne $expectedExeSha) {
    throw "归档内 EXE SHA-256 与候选不一致 ($expectedTgz): actual=$tgzExeHash expected=$expectedExeSha"
}
Write-Host "[Package] 已确认 core/dsh-plugin/full/tgz 全部 4 个含 EXE 归档内嵌 EXE SHA-256 严格一致: $expectedExeSha"

# 清理临时 staging 目录并生成 SHA256SUMS.txt
Remove-Item -Recurse -Force $stageRoot

$artifacts = Get-ChildItem -Path $distDir -File | Where-Object { $_.Extension -in @('.zip', '.tgz') } | Sort-Object Name
if ($artifacts.Count -ne 6) {
    throw "预期生成 6 个发布包（5 ZIP + 1 DSH .tgz），实际仅生成 $($artifacts.Count) 个。"
}

$checksumLines = foreach ($a in $artifacts) {
    $hash = (Get-FileHash -Algorithm SHA256 -Path $a.FullName).Hash.ToLowerInvariant()
    "$hash  $($a.Name)"
}
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText((Join-Path $distDir "SHA256SUMS.txt"), (($checksumLines -join "`n") + "`n"), $utf8NoBom)

Write-Host ""
Write-Host "[Done] 全部 6 个 Release 产物（5 ZIP + 1 DSH .tgz）与 SHA256SUMS.txt 生成完成 -> $distDir"
Get-ChildItem -Path $distDir | Format-Table Name, Length -AutoSize
