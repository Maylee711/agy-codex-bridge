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
$syncScript = Join-Path $scriptDir "sync-hosts.ps1"

function Assert-NoReparsePointAncestors([string]$TargetPath) {
    $full = [System.IO.Path]::GetFullPath($TargetPath)
    if ($full.StartsWith("\\")) { throw "拒绝网络路径: $full" }
    $cur = $full
    # P1-R2-02: Walk ALL the way to the drive root checking EVERY existing ancestor directory for ReparsePoint!
    while (-not [string]::IsNullOrEmpty($cur)) {
        if (Test-Path -LiteralPath $cur) {
            $attr = [System.IO.File]::GetAttributes($cur)
            if (($attr -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "UNSAFE_REPARSE_POINT 检测到符号链接或重解析点目录，已拒绝写入: $cur"
            }
        }
        $parent = Split-Path -Parent $cur
        if ([string]::IsNullOrEmpty($parent) -or [string]::Equals($parent, $cur, [System.StringComparison]::OrdinalIgnoreCase)) { break }
        $cur = $parent
    }
}

if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $InstallDir = Join-Path $env:LOCALAPPDATA "agy-codex-bridge"
}
$InstallDir = [System.IO.Path]::GetFullPath($InstallDir)
$rootPath = [System.IO.Path]::GetPathRoot($InstallDir)
if ([string]::Equals($InstallDir.TrimEnd('\'), $rootPath.TrimEnd('\'), [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "拒绝将磁盘根目录作为 InstallDir: $InstallDir"
}
Assert-NoReparsePointAncestors $InstallDir

$binDir = Join-Path $InstallDir "bin"
$exePath = Join-Path $binDir "agy-codex-bridge.exe"
$manifestPath = Join-Path $InstallDir ".bridge-install-manifest.json"

function Resolve-BridgeBaseDir {
    $envBase = $env:BRIDGE_V3_BASE
    if ([string]::IsNullOrWhiteSpace($envBase)) {
        try { $envBase = [Environment]::GetEnvironmentVariable("BRIDGE_V3_BASE", "User") } catch {}
    }
    if (-not [string]::IsNullOrWhiteSpace($envBase)) {
        return [System.IO.Path]::GetFullPath($envBase.Trim())
    }
    return (Join-Path $env:LOCALAPPDATA "AgyCodexBridge\v3")
}

function Copy-CoreSupportFiles([string]$SourceBaseDir) {
    $src = Join-Path $SourceBaseDir "settings.example.json"
    if (Test-Path -LiteralPath $src -PathType Leaf) {
        $dst = Join-Path $binDir "settings.example.json"
        Assert-NoReparsePointAncestors $dst
        Copy-Item -Force $src $dst
    }
}

function Ensure-BridgeDataConfig {
    $baseDir = Resolve-BridgeBaseDir
    $baseRoot = [System.IO.Path]::GetPathRoot($baseDir)
    # P1-R2-02: Explicitly reject bare drive roots (e.g. C:\ or D:\) BEFORE creating any config subdir!
    if ([string]::IsNullOrWhiteSpace($baseRoot) -or [string]::Equals($baseDir.TrimEnd('\'), $baseRoot.TrimEnd('\'), [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "INVALID_BASE_ROOT 拒绝将磁盘根目录作为 BRIDGE_V3_BASE 数据目录: $baseDir"
    }
    Assert-NoReparsePointAncestors $baseDir
    $cfgDir = Join-Path $baseDir "config"
    Assert-NoReparsePointAncestors $cfgDir
    $cfgFile = Join-Path $cfgDir "settings.json"
    Assert-NoReparsePointAncestors $cfgFile
    New-Item -ItemType Directory -Force -Path $cfgDir | Out-Null

    if (Test-Path -LiteralPath $cfgFile -PathType Leaf) {
        $attr = [System.IO.File]::GetAttributes($cfgFile)
        if (($attr -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "拒绝向符号链接配置文件写入: $cfgFile"
        }
    } else {
        $example = Join-Path $binDir "settings.example.json"
        if (Test-Path -LiteralPath $example -PathType Leaf) {
            Copy-Item -Force $example $cfgFile
            Write-Host "      已初始化默认 Bridge 配置 -> $cfgFile"
        }
    }
}

function Assert-CoreLayout($Record) {
    $self = ".bridge-install-manifest.json"
    $exe = "bin\agy-codex-bridge.exe"
    $optional = "bin\settings.example.json"
    $required = @($exe, "bin\bridge.cmd", $self)
    $allowed = $required + $optional
    if ($Record.managed_files -isnot [array] -or $Record.managed_file_hashes -isnot [PSCustomObject]) {
        throw "INVALID_CORE_LAYOUT managed_files / managed_file_hashes"
    }
    $listed = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($rel in $Record.managed_files) {
        if ($rel -isnot [string] -or $allowed -cnotcontains $rel -or -not $listed.Add($rel)) {
            throw "INVALID_CORE_LAYOUT managed_files: $rel"
        }
    }
    foreach ($rel in $allowed) {
        $path = Join-Path $InstallDir $rel
        Assert-NoReparsePointAncestors $path
        $exists = ($rel -ceq $self) -or (Test-Path -LiteralPath $path -PathType Leaf)
        if (($rel -ne $optional -and -not $exists) -or $exists -ne $listed.Contains($rel) -or
            (-not $exists -and (Test-Path -LiteralPath $path))) {
            throw "INVALID_CORE_LAYOUT managed_files: $rel"
        }
    }
    # The manifest lists itself, but cannot hash itself.
    [void]$listed.Remove($self)
    foreach ($prop in $Record.managed_file_hashes.PSObject.Properties) {
        if (-not $listed.Remove($prop.Name) -or $prop.Value -isnot [string] -or $prop.Value -cnotmatch '\A[0-9A-Fa-f]{64}\z') {
            throw "INVALID_CORE_LAYOUT managed_file_hashes: $($prop.Name)"
        }
    }
    if ($listed.Count -ne 0 -or $Record.exe_sha256 -isnot [string] -or $Record.managed_file_hashes.$exe -ine $Record.exe_sha256) {
        throw "INVALID_CORE_LAYOUT managed_file_hashes / exe_sha256"
    }
}

function Get-VerifiedPipeName([string]$Program, $Record = $null) {
    $pipe = (& $Program pipe-name | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $pipe -cnotmatch '\AAgyV3-[a-fA-F0-9]{24}\z') {
        throw "INVALID_PIPE_NAME pipe-name 获取失败，拒绝继续。"
    }
    if ($null -ne $Record -and (($Record.schema -isnot [int] -and $Record.schema -isnot [long]) -or
        $Record.schema -ne 2 -or $Record.pipe_name -isnot [string] -or -not [string]::Equals($Record.pipe_name, $pipe, [StringComparison]::Ordinal))) {
        throw "INVALID_PIPE_BINDING schema 2 pipe_name 缺失、格式错误或与实时实例不一致。请核对环境与安装目录后通过 Core 修复。"
    }
    return $pipe
}

function Get-HostInventory([string]$Name) {
    switch ($Name) {
        "antigravity" {
            return @{ Files = @("plugin.json", "mcp_config.json", "README.md", "assets\logo.svg", "rules\AGENTS.md", "skills\codex-bridge\SKILL.md"); Blocks = @{} }
        }
        "codex" {
            return @{ Files = @("skills\agy-bridge\SKILL.md", "skills\agy-bridge\agents\openai.yaml", "skills\agy-bridge\assets\logo.svg")
                      Blocks = @{ codex_config = "config.toml"; codex_agents = "AGENTS.md" } }
        }
        "dsh" {
            return @{ Files = @("skills\ai-bridge\SKILL.md")
                      Blocks = @{ dsh_patch = "profiles\desktop\cordis.patch.yml"; dsh_agents = "AGENTS.md" } }
        }
        default { throw "UNKNOWN_HOST $Name" }
    }
}

function Assert-ValidCoreManifestForHostSync {
    # P0-R2-02 Residual B: When running host-only sync against an existing core EXE, REQUIRE a valid existing manifest
    # with core managed_file_hashes & matching exe_sha256; NEVER silently re-claim pre-existing or user-modified core files!
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "未在 $InstallDir 找到有效的核心安装清单 (.bridge-install-manifest.json)。为防止宿主同步重新认领已有或用户修改过的核心文件，已中止操作；请先执行 -Target Core 或 -Target All 建立核心归属记录。"
    }
    Assert-NoReparsePointAncestors $manifestPath
    $prev = $null
    try { $prev = ([System.IO.File]::ReadAllText($manifestPath, [System.Text.Encoding]::UTF8)) | ConvertFrom-Json } catch {}
    $valid = ($prev -is [PSCustomObject]) -and
        ($prev.product -ceq "agy-codex-bridge") -and
        ($prev.install_dir -and [string]::Equals([System.IO.Path]::GetFullPath([string]$prev.install_dir), $InstallDir, [System.StringComparison]::OrdinalIgnoreCase)) -and
        ($prev.exe_path -and [string]::Equals([System.IO.Path]::GetFullPath([string]$prev.exe_path), $exePath, [System.StringComparison]::OrdinalIgnoreCase)) -and
        ($prev.instance_id -and ([string]$prev.instance_id) -cmatch '^[0-9a-f]{32}$') -and
        ($prev.exe_sha256 -and ([string]$prev.exe_sha256) -cmatch '^[0-9A-Fa-f]{64}$') -and
        ($prev.managed_file_hashes -is [PSCustomObject]) -and
        (@($prev.managed_file_hashes.PSObject.Properties).Count -gt 0) -and
        ($null -ne ($prev.managed_file_hashes.PSObject.Properties | Where-Object { $_.Name -ceq 'bin\agy-codex-bridge.exe' }))
    if (-not $valid) {
        throw "核心安装清单 (.bridge-install-manifest.json) 缺失核心文件归属记录或校验无效，宿主同步拒绝重新认领核心文件；请先执行 -Target Core 或 -Target All 修复安装。"
    }
    $actualExeSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $exePath).Hash
    if (-not [string]::Equals($actualExeSha, [string]$prev.exe_sha256, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "当前核心可执行文件 ($exePath) 哈希与安装清单 exe_sha256 不一致，宿主同步拒绝继续；请核对后重新执行 -Target Core 或 -Target All。"
    }
    Assert-CoreLayout $prev
    [void](Get-VerifiedPipeName $exePath $prev)
}

function Write-InstallManifest([string]$Version, [bool]$RefreshCoreHashes = $false, $DeliveredHostFiles = $null, $DeliveredHostRoots = $null, $DeliveredSharedBlocks = $null) {
    Assert-NoReparsePointAncestors $manifestPath
    $instanceId = [guid]::NewGuid().ToString("N")
    $existingHostHashes = [ordered]@{}
    $existingHostRoots = [ordered]@{}
    $existingSharedBlocks = [ordered]@{}
    $managedHashes = [ordered]@{}
    $existingManagedFiles = New-Object System.Collections.Generic.List[string]
    $prevValid = $false
    if (Test-Path -LiteralPath $manifestPath -PathType Leaf) {
        try {
            $prev = ([System.IO.File]::ReadAllText($manifestPath, [System.Text.Encoding]::UTF8)) | ConvertFrom-Json
            # P0-R2-02 Residual B: Only inherit existing manifest entries when product, install_dir, exe_path, and instance_id strictly match THIS instance!
            $prevValid = ($prev -is [PSCustomObject]) -and
                ($prev.product -ceq "agy-codex-bridge") -and
                ($prev.install_dir -and [string]::Equals([System.IO.Path]::GetFullPath([string]$prev.install_dir), $InstallDir, [System.StringComparison]::OrdinalIgnoreCase)) -and
                ($prev.exe_path -and [string]::Equals([System.IO.Path]::GetFullPath([string]$prev.exe_path), $exePath, [System.StringComparison]::OrdinalIgnoreCase)) -and
                ($prev.instance_id -and ([string]$prev.instance_id) -cmatch '^[0-9a-f]{32}$')
            if ($prevValid) {
                $instanceId = [string]$prev.instance_id
                if ($prev.host_files) {
                    foreach ($prop in $prev.host_files.PSObject.Properties) { $existingHostHashes[$prop.Name] = [string]$prop.Value }
                }
                if ($prev.host_roots) {
                    foreach ($prop in $prev.host_roots.PSObject.Properties) { $existingHostRoots[$prop.Name] = [string]$prop.Value }
                }
                if ($prev.shared_blocks) {
                    foreach ($prop in $prev.shared_blocks.PSObject.Properties) { $existingSharedBlocks[$prop.Name] = $prop.Value }
                }
                if (-not $RefreshCoreHashes -and ($prev.managed_file_hashes -is [PSCustomObject])) {
                    foreach ($prop in $prev.managed_file_hashes.PSObject.Properties) { $managedHashes[$prop.Name] = [string]$prop.Value }
                    foreach ($mf in @($prev.managed_files)) { $existingManagedFiles.Add([string]$mf) }
                }
            }
        } catch {}
    }

    $managed = New-Object System.Collections.Generic.List[string]
    if ($RefreshCoreHashes) {
        $managedHashes = [ordered]@{}
        foreach ($rel in @("bin\agy-codex-bridge.exe", "bin\bridge.cmd", "bin\settings.example.json", ".bridge-install-manifest.json")) {
            $full = Join-Path $InstallDir $rel
            if ($rel -eq ".bridge-install-manifest.json") {
                $managed.Add($rel)
            } elseif (Test-Path -LiteralPath $full -PathType Leaf) {
                $managed.Add($rel)
                $managedHashes[$rel] = (Get-FileHash -Algorithm SHA256 -LiteralPath $full).Hash
            }
        }
    } else {
        if (-not $prevValid -or $managedHashes.Count -eq 0 -or -not $managedHashes.Contains("bin\agy-codex-bridge.exe")) {
            throw "缺少既有核心归属记录，拒绝在宿主同步阶段重新认领核心文件；请先执行 -Target Core 或 -Target All。"
        }
        foreach ($mf in $existingManagedFiles) { $managed.Add($mf) }
        Assert-CoreLayout $prev
    }

    # Retire stale ownership before registering new deliveries. A skipped block at the
    # same root stays owned, but a skipped block from a previous root cannot revive.
    if ($null -ne $DeliveredHostRoots) {
        foreach ($prop in $DeliveredHostRoots.PSObject.Properties) {
            $inventory = Get-HostInventory $prop.Name
            $old = $existingHostRoots[$prop.Name]
            $new = [IO.Path]::GetFullPath($prop.Value).TrimEnd('\')
            if ($old -and [IO.Path]::GetFullPath($old).TrimEnd('\') -ine $new) {
                foreach ($rel in $inventory.Files) { $existingHostHashes.Remove([IO.Path]::GetFullPath((Join-Path $old $rel))) }
            }
            foreach ($key in $inventory.Blocks.Keys) {
                $entry = $existingSharedBlocks[$key]
                if (-not $old -or [IO.Path]::GetFullPath($old).TrimEnd('\') -ine $new -or
                    -not $entry.path -or [IO.Path]::GetFullPath($entry.path) -ine (Join-Path $new $inventory.Blocks[$key])) {
                    $existingSharedBlocks.Remove($key)
                }
            }
            $existingHostRoots[$prop.Name] = $new
        }
    }
    if ($null -ne $DeliveredHostFiles) {
        if ($DeliveredHostFiles -is [System.Collections.IDictionary]) {
            foreach ($k in $DeliveredHostFiles.Keys) { $existingHostHashes[[string]$k] = [string]$DeliveredHostFiles[$k] }
        } else {
            foreach ($prop in $DeliveredHostFiles.PSObject.Properties) { $existingHostHashes[$prop.Name] = [string]$prop.Value }
        }
    }
    if ($null -ne $DeliveredSharedBlocks) {
        foreach ($prop in $DeliveredSharedBlocks.PSObject.Properties) { $existingSharedBlocks[$prop.Name] = $prop.Value }
    }

    $pipeName = if ($RefreshCoreHashes) { Get-VerifiedPipeName $exePath } else { Get-VerifiedPipeName $exePath $prev }
    $exeSha = if ($managedHashes.Contains("bin\agy-codex-bridge.exe")) { [string]$managedHashes["bin\agy-codex-bridge.exe"] } else { (Get-FileHash -Algorithm SHA256 -LiteralPath $exePath).Hash }

    $manifest = [ordered]@{
        schema = 2
        product = "agy-codex-bridge"
        instance_id = $instanceId
        version = $Version
        base_dir = (Resolve-BridgeBaseDir)
        pipe_name = $pipeName
        install_dir = $InstallDir
        exe_path = $exePath
        exe_sha256 = $exeSha
        managed_files = @($managed)
        managed_file_hashes = $managedHashes
        host_files = $existingHostHashes
        host_roots = $existingHostRoots
        shared_blocks = $existingSharedBlocks
        installed_at_utc = [DateTime]::UtcNow.ToString("o")
    }
    $serialized = $manifest | ConvertTo-Json -Depth 8
    Assert-CoreLayout ($serialized | ConvertFrom-Json)
    $tmp = $manifestPath + "." + [guid]::NewGuid().ToString("N") + ".tmp"
    try {
        [System.IO.File]::WriteAllText($tmp, $serialized, $utf8NoBom)
        if (Test-Path -LiteralPath $manifestPath -PathType Leaf) {
            [System.IO.File]::Replace($tmp, $manifestPath, [NullString]::Value)
        } else {
            [System.IO.File]::Move($tmp, $manifestPath)
        }
    } finally {
        if (Test-Path -LiteralPath $tmp -PathType Leaf) { Remove-Item -Force -LiteralPath $tmp -ErrorAction SilentlyContinue }
    }
}

function Assert-InstalledBridgeHealthy {
    Write-Host ""
    Write-Host "[Verify] 正在执行版本、服务实例身份与健康检查..."
    $ver = (& $exePath version).Trim()
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($ver)) { throw "版本检查失败" }
    Write-Host "      Bridge 版本: $ver"

    $healthRaw = (& $exePath system --action health) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "健康检查失败 (exit=$LASTEXITCODE): $healthRaw" }
    $healthObj = $healthRaw | ConvertFrom-Json
    $expectedBase = Resolve-BridgeBaseDir
    $isBootCorrupt = ($healthObj.settings_boot_corrupt -isnot [bool]) -or $healthObj.settings_boot_corrupt
    $isRestartReq = ($healthObj.restart_required -isnot [bool]) -or $healthObj.restart_required
    if ($healthObj.database -cne "ok" -or $healthObj.bridge_version -cne $ver -or $isBootCorrupt -or $isRestartReq) {
        throw "健康检查状态异常 (database=$($healthObj.database), version=$($healthObj.bridge_version), boot_corrupt=$($healthObj.settings_boot_corrupt), restart_required=$($healthObj.restart_required)): $healthRaw"
    }
    # P2-R2-08 / P1-R3-06: Strictly verify running service executable & base_dir match THIS installation BEFORE touching any host configs!
    if ([string]::IsNullOrWhiteSpace([string]$healthObj.executable) -or -not [string]::Equals([System.IO.Path]::GetFullPath([string]$healthObj.executable), $exePath, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "运行中的桥接服务可执行文件 ($($healthObj.executable)) 与当前安装目标 ($exePath) 不匹配 (INSTANCE_EXE_MISMATCH)，已中止宿主同步。"
    }
    if ([string]::IsNullOrWhiteSpace([string]$healthObj.base_dir) -or -not [string]::Equals([System.IO.Path]::GetFullPath([string]$healthObj.base_dir), $expectedBase, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "运行中的桥接服务数据根目录 ($($healthObj.base_dir)) 与预期 ($expectedBase) 不匹配 (BASE_DIR_MISMATCH)，已中止宿主同步。"
    }
    Write-Host "      健康与实例身份检查通过 (database=$($healthObj.database), version=$($healthObj.bridge_version), exe=$($healthObj.executable), base_dir=$($healthObj.base_dir))"

    Write-Host ""
    Write-Host "[Verify] 正在执行 doctor 探测（显示本机可用后端与两两互通状态）..."
    $docRaw = (& $exePath doctor) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "doctor 探测失败 (exit=$LASTEXITCODE): $docRaw" }
    $docObj = $docRaw | ConvertFrom-Json
    if ($null -eq $docObj.available_backends -or $null -eq $docObj.unavailable_backends -or $null -eq $docObj.active_bridges -or $null -eq $docObj.selection_policy -or $null -eq $docObj.agy -or $null -eq $docObj.codex -or $null -eq $docObj.dsh) {
        throw "doctor 返回结构缺少关键字段: $docRaw"
    }
    if (($docObj.agy.installed -isnot [bool]) -or ($docObj.codex.installed -isnot [bool]) -or ($docObj.dsh.installed -isnot [bool])) {
        throw "doctor 后端 installed 字段类型非法: $docRaw"
    }
    Write-Host ("      可用后端: {0} | 生效互通对: {1}" -f (($docObj.available_backends -join ", ")), (($docObj.active_bridges -join ", ")))
}

function Install-Core {
    Write-Host "[1/2] 正在安装核心桥接引擎 (v3.5.0) -> $InstallDir"
    # P1-R2-02: Validate data root BEFORE mutating anything, and check every exact core target file for ReparsePoint!
    $checkBase = Resolve-BridgeBaseDir
    $checkBaseRoot = [System.IO.Path]::GetPathRoot($checkBase)
    if ([string]::IsNullOrWhiteSpace($checkBaseRoot) -or [string]::Equals($checkBase.TrimEnd('\'), $checkBaseRoot.TrimEnd('\'), [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "INVALID_BASE_ROOT 拒绝将磁盘根目录作为 BRIDGE_V3_BASE 数据目录: $checkBase"
    }
    Assert-NoReparsePointAncestors $checkBase
    Assert-NoReparsePointAncestors $binDir
    Assert-NoReparsePointAncestors $exePath
    $cmdPath = Join-Path $binDir "bridge.cmd"
    Assert-NoReparsePointAncestors $cmdPath
    Assert-NoReparsePointAncestors (Join-Path $binDir "settings.example.json")
    New-Item -ItemType Directory -Force -Path $binDir | Out-Null

    $prebuiltExe = Join-Path $repoRoot "bin\agy-codex-bridge.exe"
    $coreRoot = Join-Path $repoRoot "packages\bridge-core"
    $buildScript = Join-Path $coreRoot "build.ps1"

    if ($NoBuild -and (Test-Path -LiteralPath $prebuiltExe -PathType Leaf)) {
        Copy-Item -Force $prebuiltExe $exePath
        $prebuiltCmd = Join-Path $repoRoot "bin\bridge.cmd"
        if (Test-Path -LiteralPath $prebuiltCmd -PathType Leaf) {
            Copy-Item -Force $prebuiltCmd $cmdPath
        } else {
            Set-Content -Path $cmdPath -Encoding ASCII -Value "@echo off`r`n`"%~dp0agy-codex-bridge.exe`" %*`r`n"
        }
        Copy-CoreSupportFiles (Join-Path $repoRoot "bin")
        Copy-CoreSupportFiles $coreRoot
        Write-Host "      已复制预编译二进制 -> $exePath"
    }
    elseif (Test-Path -LiteralPath $buildScript -PathType Leaf) {
        & $buildScript -OutDir $binDir
    }
    elseif (Test-Path -LiteralPath $prebuiltExe -PathType Leaf) {
        Copy-Item -Force $prebuiltExe $exePath
        Set-Content -Path $cmdPath -Encoding ASCII -Value "@echo off`r`n`"%~dp0agy-codex-bridge.exe`" %*`r`n"
        Copy-CoreSupportFiles (Join-Path $repoRoot "bin")
        Write-Host "      已复制预编译二进制 -> $exePath"
    }
    else {
        throw "未找到源码编译脚本 ($buildScript) 或预编译二进制 ($prebuiltExe)。"
    }

    $ver = (& $exePath version).Trim()
    if ($LASTEXITCODE -ne 0) { throw "无法验证已安装的桥接程序版本: $exePath" }
    Write-InstallManifest $ver $true
    Ensure-BridgeDataConfig
}

function Invoke-HostSync([string]$SyncTarget) {
    if (-not (Test-Path -LiteralPath $syncScript -PathType Leaf)) {
        throw "未找到宿主同步脚本: $syncScript"
    }
    # P2-R2-08: Always verify running bridge service identity & health BEFORE modifying any host config!
    Assert-InstalledBridgeHealthy
    Write-Host "[2/2] 正在同步已检测到的本机客户端 (Target=$SyncTarget)..."
    $deliveryTmp = Join-Path $InstallDir (".sync-delivery-" + [guid]::NewGuid().ToString("N") + ".json")
    try {
        $syncArgs = @{
            BridgeExe         = $exePath
            Target            = $SyncTarget
            DeliveryReportOut = $deliveryTmp
        }
        if ($SkipCodexConfig) { $syncArgs.SkipCodexConfig = $true }
        if ($SkipCodexAgents) { $syncArgs.SkipCodexAgents = $true }
        if ($SkipDshConfig)   { $syncArgs.SkipDshConfig   = $true }
        & $syncScript @syncArgs
        $deliveredFiles = $null
        $deliveredRoots = $null
        $deliveredShared = $null
        if (Test-Path -LiteralPath $deliveryTmp -PathType Leaf) {
            $rep = ([System.IO.File]::ReadAllText($deliveryTmp, [System.Text.Encoding]::UTF8)) | ConvertFrom-Json
            $deliveredFiles = $rep.host_files
            $deliveredRoots = $rep.host_roots
            $deliveredShared = $rep.shared_blocks
        }
        $syncVer = (& $exePath version).Trim()
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($syncVer)) {
            # Pass RefreshCoreHashes=$false so host sync NEVER re-claims user-modified core files!
            Write-InstallManifest $syncVer $false $deliveredFiles $deliveredRoots $deliveredShared
        }
    } finally {
        if (Test-Path -LiteralPath $deliveryTmp -PathType Leaf) {
            Remove-Item -Force -LiteralPath $deliveryTmp -ErrorAction SilentlyContinue
        }
    }
}

switch ($Target) {
    "All" {
        Install-Core
        Invoke-HostSync "Auto"
    }
    "Core" {
        Install-Core
        Assert-InstalledBridgeHealthy
    }
    "Antigravity" {
        if (-not (Test-Path -LiteralPath $exePath) -and -not (Test-Path -LiteralPath $manifestPath)) { Install-Core }
        else { Assert-ValidCoreManifestForHostSync }
        Invoke-HostSync "Antigravity"
    }
    "Codex" {
        if (-not (Test-Path -LiteralPath $exePath) -and -not (Test-Path -LiteralPath $manifestPath)) { Install-Core }
        else { Assert-ValidCoreManifestForHostSync }
        Invoke-HostSync "Codex"
    }
    "DSH" {
        if (-not (Test-Path -LiteralPath $exePath) -and -not (Test-Path -LiteralPath $manifestPath)) { Install-Core }
        else { Assert-ValidCoreManifestForHostSync }
        Invoke-HostSync "DSH"
    }
}

Write-Host ""
Write-Host "[Done] 安装完成！可执行文件路径: $exePath"
