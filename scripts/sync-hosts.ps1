<#
.SYNOPSIS
    Smart tri-host synchronization for agy-codex-bridge v3.5.0.
    Detects which of Antigravity, OpenAI Codex, and DeepSeek Harness have actual
    executables installed on this Windows machine and synchronizes the exact same
    bridge executable and v3.5.0 Four Iron Laws rules ONLY to installed hosts.
    Missing hosts (or leftover config-only directories in Auto mode) are skipped
    gracefully so the remaining two hosts interoperate cleanly.
#>
param(
    [string]$BridgeExe = "",

    [ValidateSet("Auto", "All", "Antigravity", "Codex", "DSH")]
    [string]$Target = "Auto",

    [switch]$SkipCodexConfig,
    [switch]$SkipCodexAgents,
    [switch]$SkipDshConfig,
    [switch]$DryRun,
    [string]$DeliveryReportOut = ""
)

$ErrorActionPreference = "Stop"
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$pkgRoot = Split-Path -Parent $scriptDir
$script:DeliveredHostFiles = [ordered]@{}
$script:DeliveredHostRoots = [ordered]@{}
$script:DeliveredSharedBlocks = [ordered]@{}

function Get-TextSha256([string]$Text) {
    $bytes = $utf8NoBom.GetBytes($Text)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return [System.BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') } finally { $sha.Dispose() }
}

function Assert-NoReparsePointAncestors([string]$TargetPath) {
    $full = [System.IO.Path]::GetFullPath($TargetPath)
    if ($full.StartsWith("\\")) { throw "拒绝网络路径: $full" }
    $cur = $full
    while (-not [string]::IsNullOrEmpty($cur)) {
        if (Test-Path -LiteralPath $cur) {
            $attr = [System.IO.File]::GetAttributes($cur)
            if (($attr -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "检测到符号链接或重解析点目录/文件，已拒绝写入: $cur"
            }
        }
        $parent = Split-Path -Parent $cur
        if ([string]::IsNullOrEmpty($parent) -or [string]::Equals($parent, $cur, [System.StringComparison]::OrdinalIgnoreCase)) { break }
        $cur = $parent
    }
}

function Record-DeliveredHostFile([string]$FilePath) {
    if ($DryRun) { return }
    $full = [System.IO.Path]::GetFullPath($FilePath)
    if (Test-Path -LiteralPath $full -PathType Leaf) {
        $script:DeliveredHostFiles[$full] = (Get-FileHash -Algorithm SHA256 -LiteralPath $full).Hash
    }
}

function Read-Utf8([string]$Path) {
    return [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8)
}

function Write-AtomicUtf8NoBom([string]$Path, [string]$Content) {
    Assert-NoReparsePointAncestors $Path
    if ($DryRun) {
        Write-Host "      [DryRun] 将写入 -> $Path"
        return
    }
    $parent = Split-Path -Parent $Path
    if (-not [string]::IsNullOrEmpty($parent)) {
        Assert-NoReparsePointAncestors $parent
        New-Item -ItemType Directory -Force -Path $parent | Out-Null
    }
    $tmp = $Path + "." + [guid]::NewGuid().ToString("N") + ".tmp"
    try {
        [System.IO.File]::WriteAllText($tmp, $Content, $utf8NoBom)
        if (Test-Path -LiteralPath $Path -PathType Leaf) {
            [System.IO.File]::Replace($tmp, $Path, [NullString]::Value)
        } else {
            [System.IO.File]::Move($tmp, $Path)
        }
    } finally {
        if (Test-Path -LiteralPath $tmp -PathType Leaf) {
            Remove-Item -Force -LiteralPath $tmp -ErrorAction SilentlyContinue
        }
    }
}

function Format-TomlBasicString([string]$Value) {
    $escaped = $Value.Replace('\', '\\').Replace('"', '\"')
    return '"' + $escaped + '"'
}

function Update-TomlMultilineState([string]$Line, [ref]$InTripleDouble, [ref]$InTripleSingle) {
    # P1-R5-02: Character-level TOML lexer distinguishing '...' literals (e.g. note = '"""'), "..." strings, escapes, comments, and multiline strings.
    $len = $Line.Length
    $i = 0
    $inDq = $false
    $inSq = $false
    while ($i -lt $len) {
        if ($InTripleDouble.Value) {
            if ($Line[$i] -eq '\') { $i += 2; continue }
            if (($i + 2) -lt $len -and $Line[$i] -eq '"' -and $Line[$i + 1] -eq '"' -and $Line[$i + 2] -eq '"') {
                $InTripleDouble.Value = $false
                $i += 3
                continue
            }
            $i++
            continue
        }
        if ($InTripleSingle.Value) {
            if (($i + 2) -lt $len -and $Line[$i] -eq "'" -and $Line[$i + 1] -eq "'" -and $Line[$i + 2] -eq "'") {
                $InTripleSingle.Value = $false
                $i += 3
                continue
            }
            $i++
            continue
        }
        if ($inDq) {
            if ($Line[$i] -eq '\') { $i += 2; continue }
            if ($Line[$i] -eq '"') { $inDq = $false }
            $i++
            continue
        }
        if ($inSq) {
            if ($Line[$i] -eq "'") { $inSq = $false }
            $i++
            continue
        }
        $ch = $Line[$i]
        if ($ch -eq '#') { break }
        if (($i + 2) -lt $len -and $ch -eq '"' -and $Line[$i + 1] -eq '"' -and $Line[$i + 2] -eq '"') {
            $InTripleDouble.Value = $true
            $i += 3
            continue
        }
        if (($i + 2) -lt $len -and $ch -eq "'" -and $Line[$i + 1] -eq "'" -and $Line[$i + 2] -eq "'") {
            $InTripleSingle.Value = $true
            $i += 3
            continue
        }
        if ($ch -eq '"') { $inDq = $true; $i++; continue }
        if ($ch -eq "'") { $inSq = $true; $i++; continue }
        $i++
    }
}

function Unescape-TomlBasicString([string]$Raw, [bool]$Multiline, [ref]$Decoded) {
    $Decoded.Value = ""
    $sb = New-Object System.Text.StringBuilder ($Raw.Length)
    $i = 0; $len = $Raw.Length
    while ($i -lt $len) {
        $ch = $Raw[$i]
        if ($ch -ne '\') { [void]$sb.Append($ch); $i++; continue }
        $i++
        if ($i -ge $len) { return $false }
        $esc = $Raw[$i]
        if ($Multiline -and ($esc -eq ' ' -or $esc -eq "`t" -or $esc -eq "`r" -or $esc -eq "`n")) {
            $j = $i
            while ($j -lt $len -and ($Raw[$j] -eq ' ' -or $Raw[$j] -eq "`t")) { $j++ }
            if ($j -ge $len -or ($Raw[$j] -ne "`n" -and $Raw[$j] -ne "`r")) { return $false }
            while ($j -lt $len -and ($Raw[$j] -eq ' ' -or $Raw[$j] -eq "`t" -or $Raw[$j] -eq "`r" -or $Raw[$j] -eq "`n")) { $j++ }
            $i = $j
            continue
        }
        switch -CaseSensitive ($esc) {
            '"'  { [void]$sb.Append('"'); $i++ }
            '\'  { [void]$sb.Append('\'); $i++ }
            'b'  { [void]$sb.Append([char]8); $i++ }
            'f'  { [void]$sb.Append([char]12); $i++ }
            'n'  { [void]$sb.Append("`n"); $i++ }
            'r'  { [void]$sb.Append("`r"); $i++ }
            't'  { [void]$sb.Append("`t"); $i++ }
            'u'  {
                if (($i + 5) -gt $len) { return $false }
                $u16 = 0
                if (-not [int]::TryParse($Raw.Substring($i + 1, 4), [System.Globalization.NumberStyles]::HexNumber, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$u16)) { return $false }
                [void]$sb.Append([char]$u16); $i += 5
            }
            'U'  {
                if (($i + 9) -gt $len) { return $false }
                $u32 = 0
                if (-not [int]::TryParse($Raw.Substring($i + 1, 8), [System.Globalization.NumberStyles]::HexNumber, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$u32) -or $u32 -lt 0 -or $u32 -gt 0x10FFFF) { return $false }
                [void]$sb.Append([char]::ConvertFromUtf32($u32)); $i += 9
            }
            default { return $false }
        }
    }
    $Decoded.Value = $sb.ToString()
    return $true
}

function Parse-TomlKeySegments([string]$RawKey) {
    # P1-R6-01: Preserve exact TOML key segment boundaries so ["mcp_servers.agy_codex_bridge"] (1 segment)
    # is NEVER conflated with [mcp_servers.agy_codex_bridge] / [mcp_servers."agy_codex_bridge"] (2 segments).
    if ([string]::IsNullOrWhiteSpace($RawKey)) { return $null }
    $parts = New-Object System.Collections.Generic.List[string]
    $i = 0; $len = $RawKey.Length
    while ($true) {
        while ($i -lt $len -and ($RawKey[$i] -eq ' ' -or $RawKey[$i] -eq "`t")) { $i++ }
        if ($i -ge $len) { return $null }
        if ($RawKey[$i] -eq '"') {
            $i++
            $start = $i; $closed = $false
            while ($i -lt $len) {
                if ($RawKey[$i] -eq '\') { $i += 2; continue }
                if ($RawKey[$i] -eq '"') { $closed = $true; break }
                $i++
            }
            if (-not $closed) { return $null }
            $dec = ""
            if (-not (Unescape-TomlBasicString $RawKey.Substring($start, $i - $start) $false ([ref]$dec))) { return $null }
            $parts.Add($dec)
            $i++
        } elseif ($RawKey[$i] -eq "'") {
            $i++
            $start = $i
            while ($i -lt $len -and $RawKey[$i] -ne "'") { $i++ }
            if ($i -ge $len) { return $null }
            $parts.Add($RawKey.Substring($start, $i - $start))
            $i++
        } else {
            $start = $i
            while ($i -lt $len -and ([char]::IsLetterOrDigit($RawKey[$i]) -or $RawKey[$i] -eq '_' -or $RawKey[$i] -eq '-')) { $i++ }
            if ($i -eq $start) { return $null }
            $parts.Add($RawKey.Substring($start, $i - $start))
        }
        while ($i -lt $len -and ($RawKey[$i] -eq ' ' -or $RawKey[$i] -eq "`t")) { $i++ }
        if ($i -ge $len) {
            if ($parts.Count -eq 0) { return $null }
            return ,($parts.ToArray())
        }
        if ($RawKey[$i] -ne '.') { return $null }
        $i++
    }
}

function Test-TomlKeyPath([string]$RawKey, [string[]]$ExpectedSegments) {
    $segs = Parse-TomlKeySegments $RawKey
    if ($null -eq $segs -or $segs.Length -ne $ExpectedSegments.Length) { return $false }
    for ($k = 0; $k -lt $ExpectedSegments.Length; $k++) {
        if ($segs[$k] -cne $ExpectedSegments[$k]) { return $false }
    }
    return $true
}

function Try-ParseTomlKeyValue([string]$Line, [ref]$KeySegments, [ref]$RawValue) {
    $KeySegments.Value = $null
    $RawValue.Value = ""
    if ([string]::IsNullOrWhiteSpace($Line)) { return $false }
    $inDq = $false; $inSq = $false; $esc = $false; $eqIdx = -1
    for ($ci = 0; $ci -lt $Line.Length; $ci++) {
        $ch = $Line[$ci]
        if ($esc) { $esc = $false; continue }
        if ($inDq) { if ($ch -eq '\') { $esc = $true } elseif ($ch -eq '"') { $inDq = $false }; continue }
        if ($inSq) { if ($ch -eq "'") { $inSq = $false }; continue }
        if ($ch -eq '#') { break }
        if ($ch -eq '"') { $inDq = $true; continue }
        if ($ch -eq "'") { $inSq = $true; continue }
        if ($ch -eq '=') { $eqIdx = $ci; break }
    }
    if ($eqIdx -le 0) { return $false }
    $segs = Parse-TomlKeySegments ($Line.Substring(0, $eqIdx).Trim())
    if ($null -eq $segs) { return $false }
    $KeySegments.Value = $segs
    $RawValue.Value = $Line.Substring($eqIdx + 1)
    return $true
}

function Test-TomlTableHeader([string]$Line, [ref]$HeaderName, [ref]$IsArrayTable) {
    $HeaderName.Value = ""
    $IsArrayTable.Value = $false
    $t = $Line.TrimStart()
    if ([string]::IsNullOrEmpty($t) -or $t[0] -ne '[') { return $false }
    $pos = 1
    if ($t.Length -gt 1 -and $t[1] -eq '[') { $IsArrayTable.Value = $true; $pos = 2 }
    $inDq = $false; $inSq = $false; $esc = $false; $closeIdx = -1
    for ($ci = $pos; $ci -lt $t.Length; $ci++) {
        $ch = $t[$ci]
        if ($esc) { $esc = $false; continue }
        if ($inDq) {
            if ($ch -eq '\') { $esc = $true }
            elseif ($ch -eq '"') { $inDq = $false }
            continue
        }
        if ($inSq) {
            if ($ch -eq "'") { $inSq = $false }
            continue
        }
        if ($ch -eq '"') { $inDq = $true; continue }
        if ($ch -eq "'") { $inSq = $true; continue }
        if ($ch -eq '#') { return $false }
        if ($ch -eq ']') {
            if ($IsArrayTable.Value) {
                if (($ci + 1) -lt $t.Length -and $t[$ci + 1] -eq ']') { $closeIdx = $ci; break }
                return $false
            }
            $closeIdx = $ci
            break
        }
    }
    if ($closeIdx -lt $pos) { return $false }
    $afterLen = if ($IsArrayTable.Value) { 2 } else { 1 }
    $after = $t.Substring($closeIdx + $afterLen).Trim()
    if (-not [string]::IsNullOrEmpty($after) -and -not $after.StartsWith('#')) { return $false }
    $HeaderName.Value = $t.Substring($pos, $closeIdx - $pos).Trim()
    return (-not [string]::IsNullOrEmpty($HeaderName.Value))
}

function Strip-TomlLineComment([string]$Line) {
    $inDq = $false; $inSq = $false; $esc = $false
    for ($ci = 0; $ci -lt $Line.Length; $ci++) {
        $ch = $Line[$ci]
        if ($esc) { $esc = $false; continue }
        if ($inDq) {
            if ($ch -eq '\') { $esc = $true }
            elseif ($ch -eq '"') { $inDq = $false }
            continue
        }
        if ($inSq) {
            if ($ch -eq "'") { $inSq = $false }
            continue
        }
        if ($ch -eq '"') { $inDq = $true; continue }
        if ($ch -eq "'") { $inSq = $true; continue }
        if ($ch -eq '#') { return $Line.Substring(0, $ci) }
    }
    return $Line
}

function Find-TomlSectionBounds([string[]]$Lines, [string[]]$TargetSegments) {
    $inTripleDouble = $false
    $inTripleSingle = $false
    $matchesList = New-Object System.Collections.Generic.List[object]

    $curStart = -1
    $curHeaderSegs = @()
    $curIsArray = $false
    $secDisplay = ($TargetSegments -join '.')
    for ($i = 0; $i -lt $Lines.Length; $i++) {
        $line = $Lines[$i]
        if (-not $inTripleDouble -and -not $inTripleSingle) {
            $hName = ""; $isArr = $false
            if (Test-TomlTableHeader $line ([ref]$hName) ([ref]$isArr)) {
                if ($curStart -ge 0) {
                    $matchesList.Add([pscustomobject]@{ Start = $curStart; End = $i })
                    $curStart = -1
                }
                $curIsArray = $isArr
                $parsedSegs = Parse-TomlKeySegments $hName
                $curHeaderSegs = @($parsedSegs)
                if (-not $isArr -and (Test-TomlKeyPath $hName $TargetSegments)) {
                    $curStart = $i
                }
            } elseif ($curStart -lt 0 -and -not $curIsArray) {
                $kvSegs = $null; $kvVal = ""
                if (Try-ParseTomlKeyValue $line ([ref]$kvSegs) ([ref]$kvVal)) {
                    # Reject inline/dotted conflicting definitions like `mcp_servers.agy_codex_bridge = {...}` or `[mcp_servers]\nagy_codex_bridge = {...}`
                    if ($curHeaderSegs.Length -eq 0 -and $kvSegs.Length -gt 0) {
                        $prefMatch = $true
                        for ($k = 0; $k -lt [Math]::Min($TargetSegments.Length, $kvSegs.Length); $k++) {
                            if ($kvSegs[$k] -cne $TargetSegments[$k]) { $prefMatch = $false; break }
                        }
                        if ($prefMatch) {
                            throw "TOML_INLINE_CONFLICT: config.toml 顶层存在与 [$secDisplay] 冲突的点分/内联表定义，无法安全自动改写，已中止。"
                        }
                    } elseif ($curHeaderSegs.Length -eq 1 -and $TargetSegments.Length -eq 2 -and $curHeaderSegs[0] -ceq $TargetSegments[0] -and $kvSegs.Length -ge 1 -and $kvSegs[0] -ceq $TargetSegments[1]) {
                        throw "TOML_INLINE_CONFLICT: config.toml 在 [$($TargetSegments[0])] 节内存在与 [$secDisplay] 冲突的内联表定义，无法安全自动改写，已中止。"
                    }
                }
            }
        }
        Update-TomlMultilineState $line ([ref]$inTripleDouble) ([ref]$inTripleSingle)
    }
    if ($curStart -ge 0) {
        $matchesList.Add([pscustomobject]@{ Start = $curStart; End = $Lines.Length })
    }
    if ($inTripleDouble -or $inTripleSingle) {
        throw "config.toml 存在未闭合的多行字符串，为避免破坏配置已中止改写。"
    }
    return $matchesList.ToArray()
}

function Get-TomlNormalizedSectionText([string]$Content, [string[]]$TargetSegments) {
    $rawLines = [regex]::Split(($Content -replace "`r`n", "`n"), "`n")
    if ($rawLines.Length -gt 0 -and $rawLines[$rawLines.Length - 1] -eq "") {
        $lines = $rawLines[0..($rawLines.Length - 2)]
    } else {
        $lines = $rawLines
    }
    $bounds = @(Find-TomlSectionBounds $lines $TargetSegments)
    if ($bounds.Count -ne 1) { return "" }
    $b = $bounds[0]
    $endIdx = $b.End - 1
    while ($endIdx -gt $b.Start -and $lines[$endIdx].Trim() -eq "") { $endIdx-- }
    return (($lines[$b.Start..$endIdx]) -join "`n")
}

function Get-TomlBracketDelta([string]$Line) {
    $inDq = $false; $inSq = $false; $esc = $false; $delta = 0
    for ($ci = 0; $ci -lt $Line.Length; $ci++) {
        $ch = $Line[$ci]
        if ($esc) { $esc = $false; continue }
        if ($inDq) {
            if ($ch -eq '\') { $esc = $true }
            elseif ($ch -eq '"') { $inDq = $false }
            continue
        }
        if ($inSq) {
            if ($ch -eq "'") { $inSq = $false }
            continue
        }
        if ($ch -eq '#') { break }
        if ($ch -eq '"') { $inDq = $true }
        elseif ($ch -eq "'") { $inSq = $true }
        elseif ($ch -eq '[') { $delta++ }
        elseif ($ch -eq ']') { $delta-- }
    }
    return $delta
}

function Merge-TomlEnvVars([string]$ExistingRawValue, [string[]]$RequiredVars) {
    $merged = New-Object System.Collections.Generic.List[string]
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
    foreach ($rv in $RequiredVars) {
        if ($seen.Add($rv)) { $merged.Add($rv) }
    }
    # P1-R3-04: Strip unquoted TOML comments line-by-line BEFORE extracting env_vars strings so commented entries like `# "OPT"` are NEVER activated!
    $strippedLines = @([regex]::Split($ExistingRawValue, "\r?\n") | ForEach-Object { Strip-TomlLineComment $_ })
    $cleanRaw = $strippedLines -join "`n"
    foreach ($m in [regex]::Matches($cleanRaw, '"((?:\\.|[^"\\])*)"|''([^'']*)''')) {
        $v = if ($m.Groups[1].Success) { $m.Groups[1].Value.Replace('\"', '"').Replace('\\', '\') } else { $m.Groups[2].Value }
        if (-not [string]::IsNullOrWhiteSpace($v) -and $seen.Add($v)) {
            $merged.Add($v)
        }
    }
    $formatted = @($merged | ForEach-Object { Format-TomlBasicString $_ })
    return 'env_vars = [' + ($formatted -join ', ') + ']'
}

function Update-TomlSection([string]$Existing, [string[]]$TargetSegments, [string]$ExeTomlStr, [string]$DefaultBlock, [ref]$SectionExistedBefore) {
    $SectionExistedBefore.Value = $false
    $secDisplay = ($TargetSegments -join '.')
    $eol = if ($Existing.Contains("`r`n")) { "`r`n" } else { "`n" }
    $hasTrailingNewline = $Existing.EndsWith("`n")
    $rawLines = [regex]::Split($Existing, "\r?\n")
    if ($hasTrailingNewline -and $rawLines.Length -gt 0 -and $rawLines[$rawLines.Length - 1] -eq "") {
        $lines = $rawLines[0..($rawLines.Length - 2)]
    } else {
        $lines = $rawLines
    }

    $bounds = @(Find-TomlSectionBounds $lines $TargetSegments)
    if ($bounds.Count -gt 1) {
        throw "config.toml 中存在重复的 [$secDisplay] 配置节，为避免破坏配置已中止自动改写，请手工清理重复节后重试。"
    }

    $requiredEnvVars = @("CODEX_HOME", "DSH_HOME", "BRIDGE_V3_BASE", "AGY_BIN", "CODEX_BIN", "DSH_BIN", "SSL_CERT_FILE", "SSL_CERT_DIR", "GRPC_DEFAULT_SSL_ROOTS_FILE_PATH", "NODE_EXTRA_CA_CERTS", "GIT_SSL_CAINFO", "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "no_proxy")
    $defaultEnvLine = Merge-TomlEnvVars "" $requiredEnvVars

    $out = New-Object System.Collections.Generic.List[string]
    if ($bounds.Count -eq 1) {
        $SectionExistedBefore.Value = $true
        $b = $bounds[0]
        for ($i = 0; $i -lt $b.Start; $i++) { $out.Add($lines[$i]) }
        # Preserve original header (including any inline comment) and any custom user keys (case-sensitive TOML keys).
        $out.Add($lines[$b.Start])
        $secLines = @()
        for ($i = $b.Start + 1; $i -lt $b.End; $i++) { $secLines += $lines[$i] }
        $sawCmd = $false; $sawArgs = $false; $sawEnv = $false; $sawStartup = $false; $sawTool = $false
        $inSecDq3 = $false; $inSecSq3 = $false
        $trailingBlanks = New-Object System.Collections.Generic.List[string]
        for ($si = 0; $si -lt $secLines.Length; $si++) {
            $sl = $secLines[$si]
            if (-not $inSecDq3 -and -not $inSecSq3 -and $sl.Trim() -eq "") {
                $trailingBlanks.Add($sl)
                continue
            }
            if ($trailingBlanks.Count -gt 0) {
                foreach ($tb in $trailingBlanks) { $out.Add($tb) }
                $trailingBlanks.Clear()
            }
            # P1-R3-04: Never rewrite lines occurring INSIDE a triple-quoted multiline string inside the section!
            if ($inSecDq3 -or $inSecSq3) {
                $out.Add($sl)
                Update-TomlMultilineState $sl ([ref]$inSecDq3) ([ref]$inSecSq3)
                continue
            }
            # P1-R6-02: Parse legal TOML keys (both bare and quoted `"command"`/`'command'`) with strict case-sensitivity!
            $kSegs = $null; $kVal = ""
            if (Try-ParseTomlKeyValue $sl ([ref]$kSegs) ([ref]$kVal)) {
                if ($kSegs.Length -gt 1 -and ($kSegs[0] -ceq 'command' -or $kSegs[0] -ceq 'args' -or $kSegs[0] -ceq 'env_vars')) {
                    throw "TOML_INLINE_CONFLICT: config.toml 中 [$secDisplay] 存在冲突的点分字段 $($kSegs -join '.')，已中止改写。"
                }
                if ($kSegs.Length -eq 1 -and $kSegs[0] -ceq 'command') {
                    if ($sawCmd) { throw "config.toml 中 [$secDisplay] 存在重复的 command 字段，已中止改写。" }
                    $cmdDq3 = $false; $cmdSq3 = $false
                    Update-TomlMultilineState $sl ([ref]$cmdDq3) ([ref]$cmdSq3)
                    while (($cmdDq3 -or $cmdSq3) -and ($si + 1) -lt $secLines.Length) {
                        $si++
                        Update-TomlMultilineState $secLines[$si] ([ref]$cmdDq3) ([ref]$cmdSq3)
                    }
                    if ($cmdDq3 -or $cmdSq3) { throw "config.toml 中 [$secDisplay] 的 command 多行字符串未闭合，已中止改写。" }
                    $out.Add("command = $ExeTomlStr")
                    $sawCmd = $true
                    continue
                }
                if ($kSegs.Length -eq 1 -and $kSegs[0] -ceq 'args') {
                    if ($sawArgs) { throw "config.toml 中 [$secDisplay] 存在重复的 args 字段，已中止改写。" }
                    $depth = Get-TomlBracketDelta $kVal
                    while ($depth -gt 0 -and ($si + 1) -lt $secLines.Length) {
                        $si++
                        $depth += Get-TomlBracketDelta $secLines[$si]
                    }
                    if ($depth -gt 0) { throw "config.toml 中 [$secDisplay] 的 args 数组括号未闭合，已中止改写。" }
                    $out.Add('args = ["mcp"]')
                    $sawArgs = $true
                    continue
                }
                if ($kSegs.Length -eq 1 -and $kSegs[0] -ceq 'env_vars') {
                    if ($sawEnv) { throw "config.toml 中 [$secDisplay] 存在重复的 env_vars 字段，已中止改写。" }
                    $envBuf = New-Object System.Collections.Generic.List[string]
                    $envBuf.Add($kVal)
                    $depth = Get-TomlBracketDelta $kVal
                    while ($depth -gt 0 -and ($si + 1) -lt $secLines.Length) {
                        $si++
                        $envBuf.Add($secLines[$si])
                        $depth += Get-TomlBracketDelta $secLines[$si]
                    }
                    if ($depth -gt 0) { throw "config.toml 中 [$secDisplay] 的 env_vars 数组括号未闭合，已中止改写。" }
                    $out.Add((Merge-TomlEnvVars ($envBuf -join "`n") $requiredEnvVars))
                    $sawEnv = $true
                    continue
                }
                if ($kSegs.Length -eq 1 -and $kSegs[0] -ceq 'startup_timeout_sec') { $sawStartup = $true }
                if ($kSegs.Length -eq 1 -and $kSegs[0] -ceq 'tool_timeout_sec') { $sawTool = $true }
            }
            $out.Add($sl)
            Update-TomlMultilineState $sl ([ref]$inSecDq3) ([ref]$inSecSq3)
        }
        if ($inSecDq3 -or $inSecSq3) { throw "config.toml 中 [$secDisplay] 存在未闭合的多行字符串，已中止改写。" }
        if (-not $sawCmd)     { $out.Add("command = $ExeTomlStr") }
        if (-not $sawArgs)    { $out.Add('args = ["mcp"]') }
        if (-not $sawStartup) { $out.Add('startup_timeout_sec = 30') }
        if (-not $sawTool)    { $out.Add('tool_timeout_sec = 960') }
        if (-not $sawEnv)     { $out.Add($defaultEnvLine) }
        foreach ($tb in $trailingBlanks) { $out.Add($tb) }
        if ($b.End -lt $lines.Length -and $trailingBlanks.Count -eq 0) {
            $out.Add("")
        }
        for ($i = $b.End; $i -lt $lines.Length; $i++) { $out.Add($lines[$i]) }
    } else {
        for ($i = 0; $i -lt $lines.Length; $i++) { $out.Add($lines[$i]) }
        if ($out.Count -gt 0 -and $out[$out.Count - 1] -ne "") { $out.Add("") }
        foreach ($nl in [regex]::Split($DefaultBlock.TrimEnd("`r", "`n"), "\r?\n")) { $out.Add($nl) }
    }

    # Pre-write sanity verification: ensure target section occurs exactly once AND has zero duplicate keys!
    $resultLines = $out.ToArray()
    $postBounds = @(Find-TomlSectionBounds $resultLines $TargetSegments)
    if ($postBounds.Count -ne 1) {
        throw "TOML 写入前校验失败：预期存在 1 个 [$secDisplay] 节，实际为 $($postBounds.Count)。"
    }
    $pb = $postBounds[0]
    $seenKeys = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
    $vDq3 = $false; $vSq3 = $false
    for ($vi = $pb.Start + 1; $vi -lt $pb.End; $vi++) {
        $vl = $resultLines[$vi]
        if (-not $vDq3 -and -not $vSq3) {
            $vkSegs = $null; $vkVal = ""
            if (Try-ParseTomlKeyValue $vl ([ref]$vkSegs) ([ref]$vkVal)) {
                $canonicalKey = ($vkSegs -join "`0")
                if (-not $seenKeys.Add($canonicalKey)) {
                    throw "TOML 写入前校验失败：[$secDisplay] 中检测到重复键 $($vkSegs -join '.')，已中止写入。"
                }
            }
        }
        Update-TomlMultilineState $vl ([ref]$vDq3) ([ref]$vSq3)
    }
    return ($resultLines -join $eol) + $eol
}

function Resolve-BridgeExePath {
    if (-not [string]::IsNullOrWhiteSpace($BridgeExe)) {
        $p = [System.IO.Path]::GetFullPath($BridgeExe)
        if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { throw "未找到指定的桥接程序: $p" }
        return $p
    }
    $candidates = @(
        (Join-Path $pkgRoot "bin\agy-codex-bridge.exe"),
        (Join-Path $env:LOCALAPPDATA "agy-codex-bridge\bin\agy-codex-bridge.exe")
    )
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath $c -PathType Leaf) { return [System.IO.Path]::GetFullPath($c) }
    }
    throw "未自动找到 agy-codex-bridge.exe，请通过 -BridgeExe 指定绝对路径。"
}

$script:CoreDoctor = $null
$script:CoreSettings = $null
$script:InstallManifest = $null

function Initialize-InstallManifest([string]$BridgeExePath) {
    $script:InstallManifest = $null
    try {
        $exeFull = [System.IO.Path]::GetFullPath($BridgeExePath)
        $binDir = Split-Path -Parent $exeFull
        $instDir = Split-Path -Parent $binDir
        if ([string]::IsNullOrEmpty($instDir)) { return }
        $manPath = Join-Path $instDir ".bridge-install-manifest.json"
        if (-not (Test-Path -LiteralPath $manPath -PathType Leaf)) { return }
        Assert-NoReparsePointAncestors $manPath
        $m = (Read-Utf8 $manPath) | ConvertFrom-Json
        if ($m -is [PSCustomObject] -and $m.product -ceq "agy-codex-bridge" -and $m.exe_path -and
            [string]::Equals([System.IO.Path]::GetFullPath([string]$m.exe_path), $exeFull, [System.StringComparison]::OrdinalIgnoreCase)) {
            $script:InstallManifest = $m
        }
    } catch {
        $script:InstallManifest = $null
    }
}

function Get-ManifestHostRoot([string]$HostKey) {
    if ($null -eq $script:InstallManifest -or $null -eq $script:InstallManifest.host_roots) { return "" }
    $p = $script:InstallManifest.host_roots.PSObject.Properties | Where-Object { $_.Name -ceq $HostKey } | Select-Object -First 1
    if ($null -eq $p -or [string]::IsNullOrWhiteSpace([string]$p.Value)) { return "" }
    return [System.IO.Path]::GetFullPath(([string]$p.Value).Trim())
}

function Get-CoreSettings {
    if ($null -ne $script:CoreSettings) { return $script:CoreSettings }
    $base = if (-not [string]::IsNullOrWhiteSpace($env:BRIDGE_V3_BASE)) {
        $env:BRIDGE_V3_BASE.Trim()
    } else {
        $u = [Environment]::GetEnvironmentVariable("BRIDGE_V3_BASE", "User")
        if (-not [string]::IsNullOrWhiteSpace($u)) { $u.Trim() } else { Join-Path $env:LOCALAPPDATA "AgyCodexBridge\v3" }
    }
    $sf = if (-not [string]::IsNullOrWhiteSpace($env:BRIDGE_V3_HOME)) {
        Join-Path $env:BRIDGE_V3_HOME "settings.json"
    } else {
        Join-Path $base "config\settings.json"
    }
    if (Test-Path -LiteralPath $sf -PathType Leaf) {
        try { $script:CoreSettings = (Read-Utf8 $sf) | ConvertFrom-Json } catch { $script:CoreSettings = @{} }
    } else {
        $script:CoreSettings = @{}
    }
    return $script:CoreSettings
}

function Initialize-CoreDoctor([string]$BridgeExePath, [string]$ExpectedVersion = "") {
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $raw = & $BridgeExePath doctor 2>$null
        if ($LASTEXITCODE -eq 0 -and $raw) {
            $parsed = ($raw -join "`n") | ConvertFrom-Json
            # P1-R3-03: Validate actual top-level agy / codex / dsh schema, strict [bool] installed flags, and version match
            $verOk = [string]::IsNullOrEmpty($ExpectedVersion) -or ($parsed.bridge_version -ceq $ExpectedVersion)
            if ($parsed -and $verOk -and $parsed.PSObject.Properties['agy'] -and $parsed.PSObject.Properties['codex'] -and $parsed.PSObject.Properties['dsh'] -and
                ($parsed.agy.installed -is [bool]) -and ($parsed.codex.installed -is [bool]) -and ($parsed.dsh.installed -is [bool])) {
                $script:CoreDoctor = $parsed
            } else {
                $script:CoreDoctor = $null
            }
        }
    } catch {
        $script:CoreDoctor = $null
    } finally {
        $ErrorActionPreference = $prevEap
    }
}

function Test-AntigravityInstalled {
    if ($null -ne $script:CoreDoctor -and ($script:CoreDoctor.agy.installed -is [bool])) {
        return $script:CoreDoctor.agy.installed
    }
    Write-Host "[Sync] 警告：核心 doctor 探测不可用，Auto 模式保守跳过 Antigravity 自动写入（显式传入 -Target Antigravity 可强制写入）。"
    return $false
}

function Get-CodexHome {
    # P1-R3-07: Unified precedence: settings.json > CODEX_HOME > manifest.host_roots.codex > default
    $cfg = Get-CoreSettings
    if ($cfg -and $cfg.PSObject.Properties['codex_home'] -and -not [string]::IsNullOrWhiteSpace([string]$cfg.codex_home)) {
        return ([string]$cfg.codex_home).Trim()
    }
    if (-not [string]::IsNullOrWhiteSpace($env:CODEX_HOME)) { return $env:CODEX_HOME.Trim() }
    $manRoot = Get-ManifestHostRoot "codex"
    if (-not [string]::IsNullOrWhiteSpace($manRoot)) { return $manRoot }
    if ($script:CoreDoctor -and $script:CoreDoctor.codex -and $script:CoreDoctor.codex.PSObject.Properties['codex_home'] -and -not [string]::IsNullOrWhiteSpace([string]$script:CoreDoctor.codex.codex_home)) {
        return ([string]$script:CoreDoctor.codex.codex_home).Trim()
    }
    return (Join-Path $env:USERPROFILE ".codex")
}

function Test-CodexInstalled {
    if ($null -ne $script:CoreDoctor -and ($script:CoreDoctor.codex.installed -is [bool])) {
        return $script:CoreDoctor.codex.installed
    }
    Write-Host "[Sync] 警告：核心 doctor 探测不可用，Auto 模式保守跳过 Codex 自动写入（显式传入 -Target Codex 可强制写入）。"
    return $false
}

function Get-DshHome {
    # P1-R3-07: Unified precedence: settings.json > DSH_HOME > manifest.host_roots.dsh > default
    $cfg = Get-CoreSettings
    if ($cfg -and $cfg.PSObject.Properties['dsh_home'] -and -not [string]::IsNullOrWhiteSpace([string]$cfg.dsh_home)) {
        return ([string]$cfg.dsh_home).Trim()
    }
    if (-not [string]::IsNullOrWhiteSpace($env:DSH_HOME)) { return $env:DSH_HOME.Trim() }
    $manRoot = Get-ManifestHostRoot "dsh"
    if (-not [string]::IsNullOrWhiteSpace($manRoot)) { return $manRoot }
    if ($script:CoreDoctor -and $script:CoreDoctor.dsh -and $script:CoreDoctor.dsh.PSObject.Properties['dsh_home'] -and -not [string]::IsNullOrWhiteSpace([string]$script:CoreDoctor.dsh.dsh_home)) {
        return ([string]$script:CoreDoctor.dsh.dsh_home).Trim()
    }
    return (Join-Path $env:USERPROFILE ".dsh")
}

function Test-DshInstalled {
    if ($null -ne $script:CoreDoctor -and ($script:CoreDoctor.dsh.installed -is [bool])) {
        return $script:CoreDoctor.dsh.installed
    }
    Write-Host "[Sync] 警告：核心 doctor 探测不可用，Auto 模式保守跳过 DSH 自动写入（显式传入 -Target DSH 可强制写入）。"
    return $false
}

function Test-DshBundleAlreadyActive([string]$DshHome) {
    $pkgFile = Join-Path $DshHome "profiles\desktop\package.json"
    if (-not (Test-Path -LiteralPath $pkgFile -PathType Leaf)) { return $false }
    try {
        $pj = (Read-Utf8 $pkgFile) | ConvertFrom-Json
        if ($pj.dsh -and $pj.dsh.profile -and $pj.dsh.profile.bundles) {
            return (@($pj.dsh.profile.bundles) -contains "dsh-agy-codex-bridge")
        }
    } catch {}
    return $false
}

$exePath = Resolve-BridgeExePath
$exeJsonPath = $exePath.Replace('\', '\\')
$exeTomlStr = Format-TomlBasicString $exePath
$bridgeVer = (& $exePath version).Trim()
if ($LASTEXITCODE -ne 0) { throw "无法获取桥接器版本号: $exePath" }
Initialize-InstallManifest $exePath
Initialize-CoreDoctor $exePath $bridgeVer

$monorepoAgy = Join-Path $pkgRoot "packages\antigravity-plugin"
$monorepoCodex = Join-Path $pkgRoot "packages\codex-skill"
$monorepoDsh = Join-Path $pkgRoot "packages\dsh-plugin"
$isMonorepo = (Test-Path -LiteralPath $monorepoAgy) -and (Test-Path -LiteralPath $monorepoCodex)

$sharedRulesPath = if (Test-Path -LiteralPath (Join-Path $pkgRoot "packages\shared\rules.md")) {
    Join-Path $pkgRoot "packages\shared\rules.md"
} elseif (Test-Path -LiteralPath (Join-Path $pkgRoot "templates\rules.template.md")) {
    Join-Path $pkgRoot "templates\rules.template.md"
} else { $null }

$sharedSkillPath = if (Test-Path -LiteralPath (Join-Path $pkgRoot "packages\shared\skill.md")) {
    Join-Path $pkgRoot "packages\shared\skill.md"
} elseif (Test-Path -LiteralPath (Join-Path $pkgRoot "templates\skill.template.md")) {
    Join-Path $pkgRoot "templates\skill.template.md"
} else { $null }

function Get-RenderedRules([string]$HostKind) {
    if ($isMonorepo) {
        if ($HostKind -eq "agy") { return Read-Utf8 (Join-Path $monorepoAgy "rules\AGENTS.md") }
        if ($HostKind -eq "codex") { return Read-Utf8 (Join-Path $monorepoCodex "templates\AGENTS.bridge.md") }
        return Read-Utf8 (Join-Path $monorepoDsh "templates\AGENTS.bridge.md")
    }
    if (-not $sharedRulesPath) { throw "缺少规则模板文件，无法渲染 $HostKind 规则。" }
    $tpl = Read-Utf8 $sharedRulesPath
    if ($HostKind -eq "agy") { return $tpl.Replace("{{TARGET}}", "Codex 或 DeepSeek").Replace("{{CATALOG}}", "codex.models 或 dsh.models").Replace("{{ASK}}", "ask_question") }
    if ($HostKind -eq "codex") { return $tpl.Replace("{{TARGET}}", "Antigravity（Gemini / Claude / Orchestrator）或 DeepSeek").Replace("{{CATALOG}}", "agy.model_families 或 dsh.models").Replace("{{ASK}}", "宿主选项卡") }
    return $tpl.Replace("{{TARGET}}", "Codex 或 Antigravity（Gemini / Claude / Orchestrator）").Replace("{{CATALOG}}", "codex.models 或 agy.model_families").Replace("{{ASK}}", "单选提问")
}

function Get-RenderedSkill([string]$HostKind, [string]$RulesText) {
    if ($isMonorepo) {
        if ($HostKind -eq "agy") { return Read-Utf8 (Join-Path $monorepoAgy "skills\codex-bridge\SKILL.md") }
        if ($HostKind -eq "codex") { return Read-Utf8 (Join-Path $monorepoCodex "SKILL.md") }
        return Read-Utf8 (Join-Path $monorepoDsh "skill\SKILL.md")
    }
    if (-not $sharedSkillPath) { throw "缺少技能模板文件，无法渲染 $HostKind 技能。" }
    $tpl = Read-Utf8 $sharedSkillPath
    if ($HostKind -eq "agy") { return $tpl.Replace("{{SKILL}}", "codex-bridge").Replace("{{TARGET}}", "Codex 或 DeepSeek").Replace("{{RULES}}", $RulesText) }
    if ($HostKind -eq "codex") { return $tpl.Replace("{{SKILL}}", "agy-bridge").Replace("{{TARGET}}", "Antigravity（Gemini / Claude / Orchestrator）或 DeepSeek").Replace("{{RULES}}", $RulesText) }
    return $tpl.Replace("{{SKILL}}", "ai-bridge").Replace("{{TARGET}}", "Codex 或 Antigravity（Gemini / Claude / Orchestrator）").Replace("{{RULES}}", $RulesText)
}

$synced = New-Object System.Collections.Generic.List[string]
$skipped = New-Object System.Collections.Generic.List[string]

function Get-AgyPluginDir {
    # P1-R3-07: Unified directory precedence across BinaryLocator / sync-hosts / install / uninstall: settings.json > env var > manifest.host_roots > default
    $s = Get-CoreSettings
    if ($null -ne $s -and $s.PSObject.Properties['agy_plugin_dir'] -and -not [string]::IsNullOrWhiteSpace([string]$s.agy_plugin_dir)) {
        return [System.IO.Path]::GetFullPath(([string]$s.agy_plugin_dir).Trim())
    }
    if (-not [string]::IsNullOrWhiteSpace($env:BRIDGE_AGY_PLUGIN_DIR)) {
        return [System.IO.Path]::GetFullPath($env:BRIDGE_AGY_PLUGIN_DIR.Trim())
    }
    if (-not [string]::IsNullOrEmpty($env:BRIDGE_V3_HOME) -and -not [string]::IsNullOrWhiteSpace($env:AGY_PLUGIN_DIR)) {
        return [IO.Path]::GetFullPath($env:AGY_PLUGIN_DIR.Trim())
    }
    $manRoot = Get-ManifestHostRoot "antigravity"
    if (-not [string]::IsNullOrWhiteSpace($manRoot)) { return $manRoot }
    return (Join-Path $env:USERPROFILE ".gemini\config\plugins\agy-codex-bridge")
}

function Sync-Antigravity([bool]$Optional) {
    $destPlugin = Get-AgyPluginDir
    if ($Optional -and -not (Test-AntigravityInstalled)) {
        $leftover = Test-Path -LiteralPath (Split-Path -Parent $destPlugin) -PathType Container
        if ($leftover) {
            Write-Host "[Sync] 未检测到 Antigravity 可执行程序（仅见残留配置目录），已跳过（如需强制写入请传 -Target Antigravity）。"
        } else {
            Write-Host "[Sync] 未检测到 Antigravity，已跳过（不影响 Codex <-> DeepSeek 互通）。"
        }
        $skipped.Add("antigravity")
        return
    }
    Write-Host "[Sync] 正在同步 Antigravity 插件 (v$bridgeVer) -> $destPlugin"
    Assert-NoReparsePointAncestors $destPlugin
    $agyRules = Get-RenderedRules "agy"
    $agySkill = Get-RenderedSkill "agy" $agyRules

    if ($isMonorepo -and -not $DryRun) {
        $assetsDir = Join-Path $destPlugin "assets"
        Assert-NoReparsePointAncestors $assetsDir
        New-Item -ItemType Directory -Force -Path $assetsDir | Out-Null
        foreach ($pair in @(
            @((Join-Path $monorepoAgy "assets\logo.svg"), (Join-Path $destPlugin "assets\logo.svg")),
            @((Join-Path $monorepoAgy "plugin.json"), (Join-Path $destPlugin "plugin.json")),
            @((Join-Path $monorepoAgy "README.md"), (Join-Path $destPlugin "README.md"))
        )) {
            Assert-NoReparsePointAncestors $pair[1]
            Copy-Item -Force $pair[0] $pair[1]
            Record-DeliveredHostFile $pair[1]
        }
    } else {
        $metaJson = @{
            name = "agy-codex-bridge"
            displayName = "AGY <-> Codex <-> DSH Bridge"
            version = $bridgeVer
            description = "Antigravity、OpenAI Codex 与 DeepSeek Harness 三端原生互通协作（支持缺端自动降级与余下两两互通）。"
        } | ConvertTo-Json -Depth 5
        $pMeta = Join-Path $destPlugin "plugin.json"
        $pReadme = Join-Path $destPlugin "README.md"
        Write-AtomicUtf8NoBom $pMeta $metaJson
        Write-AtomicUtf8NoBom $pReadme $agyRules
        Record-DeliveredHostFile $pMeta
        Record-DeliveredHostFile $pReadme
    }

    $mcpContent = @"
{
  "mcpServers": {
    "agy-codex-bridge": {
      "command": "$exeJsonPath",
      "args": [
        "mcp"
      ]
    }
  }
}
"@
    $pMcp = Join-Path $destPlugin "mcp_config.json"
    $pRules = Join-Path $destPlugin "rules\AGENTS.md"
    $pSkill = Join-Path $destPlugin "skills\codex-bridge\SKILL.md"
    Write-AtomicUtf8NoBom $pMcp $mcpContent
    Write-AtomicUtf8NoBom $pRules $agyRules
    Write-AtomicUtf8NoBom $pSkill $agySkill
    Record-DeliveredHostFile $pMcp
    Record-DeliveredHostFile $pRules
    Record-DeliveredHostFile $pSkill
    if (-not $DryRun) { $script:DeliveredHostRoots["antigravity"] = [System.IO.Path]::GetFullPath($destPlugin) }
    $synced.Add("antigravity")
}

function Get-VerifiedMarkerBlock([string]$Text, [string]$Start, [string]$End, [string]$Label) {
    $starts = [regex]::Matches($Text, $Start).Count
    $ends = [regex]::Matches($Text, $End).Count
    $blocks = [regex]::Matches($Text, "(?s)$Start.*?$End")
    if ($starts -ne $ends -or $starts -ne $blocks.Count -or $starts -gt 1) {
        throw "INVALID_SHARED_MARKERS $Label (start=$starts end=$ends complete=$($blocks.Count))，已中止同步。"
    }
    return ,$blocks
}

function Sync-Codex([bool]$Optional, [switch]$PreflightOnly) {
    $codexHome = Get-CodexHome
    if ($Optional -and -not (Test-CodexInstalled)) {
        if ($PreflightOnly) { return }
        if (Test-Path -LiteralPath $codexHome -PathType Container) {
            Write-Host "[Sync] 未检测到 OpenAI Codex 可执行程序（仅见配置目录 $codexHome），已跳过（如需强制写入请传 -Target Codex）。"
        } else {
            Write-Host "[Sync] 未检测到 OpenAI Codex，已跳过（不影响 Antigravity <-> DeepSeek 互通）。"
        }
        $skipped.Add("codex")
        return
    }
    $destSkill = Join-Path $codexHome "skills\agy-bridge"
    $configPath = Join-Path $codexHome "config.toml"
    $agentsPath = Join-Path $codexHome "AGENTS.md"
    if (-not $PreflightOnly) { Write-Host "[Sync] 正在同步 OpenAI Codex (v$bridgeVer) -> $codexHome" }

    # Phase 1 (Atomic read-only preflight BEFORE writing ANY Codex files!):
    # Validate ancestors and parse/prepare config.toml first so duplicate sections or malformed TOML abort with ZERO files written!
    Assert-NoReparsePointAncestors $codexHome
    Assert-NoReparsePointAncestors $destSkill
    $preparedToml = $null
    $tomlExisted = $false
    $codexSectionCreated = $false
    $targetTomlSegs = @("mcp_servers", "agy_codex_bridge")
    if (-not $SkipCodexConfig) {
        Assert-NoReparsePointAncestors $configPath
        Assert-NoReparsePointAncestors "$configPath.bak"
        $mcpBlock = @"
[mcp_servers.agy_codex_bridge]
command = $exeTomlStr
args = ["mcp"]
startup_timeout_sec = 30
tool_timeout_sec = 960
env_vars = ["CODEX_HOME", "DSH_HOME", "BRIDGE_V3_BASE", "AGY_BIN", "CODEX_BIN", "DSH_BIN", "SSL_CERT_FILE", "SSL_CERT_DIR", "GRPC_DEFAULT_SSL_ROOTS_FILE_PATH", "NODE_EXTRA_CA_CERTS", "GIT_SSL_CAINFO", "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "no_proxy"]
"@.Trim()
        if (Test-Path -LiteralPath $configPath -PathType Leaf) {
            $tomlExisted = $true
            $existing = Read-Utf8 $configPath
            $secExistedBefore = $false
            $preparedToml = Update-TomlSection $existing $targetTomlSegs $exeTomlStr $mcpBlock ([ref]$secExistedBefore)
            if (-not $secExistedBefore) {
                $codexSectionCreated = $true
            } else {
                # P0-R2-02-A1: Re-sync keeps created_section=$true ONLY if prior manifest proves THIS instance created the exact unmodified section!
                $prevSecNorm = Get-TomlNormalizedSectionText $existing $targetTomlSegs
                $prevSecSha = if (-not [string]::IsNullOrEmpty($prevSecNorm)) { Get-TextSha256 $prevSecNorm } else { "" }
                $prevSb = if ($null -ne $script:InstallManifest -and $null -ne $script:InstallManifest.shared_blocks -and $script:InstallManifest.shared_blocks.PSObject.Properties['codex_config']) { $script:InstallManifest.shared_blocks.codex_config } else { $null }
                if (
                    $null -ne $prevSb -and ($prevSb.created_section -is [bool]) -and $prevSb.created_section -eq $true -and
                    $prevSb.path -and [string]::Equals([System.IO.Path]::GetFullPath([string]$prevSb.path), [System.IO.Path]::GetFullPath($configPath), [System.StringComparison]::OrdinalIgnoreCase) -and
                    -not [string]::IsNullOrEmpty($prevSecSha) -and [string]::Equals($prevSecSha, [string]$prevSb.block_sha256, [System.StringComparison]::OrdinalIgnoreCase)
                ) {
                    $codexSectionCreated = $true
                }
            }
        } else {
            $preparedToml = $mcpBlock + "`r`n"
            $codexSectionCreated = $true
        }
    }
    $codexRules = Get-RenderedRules "codex"
    $codexSkill = Get-RenderedSkill "codex" $codexRules
    $preparedAgents = $null
    $codexAgentsExisted = $false
    $codexAgentsBlockSha = ""
    $insertedSeparator = ""
    if (-not $SkipCodexAgents) {
        Assert-NoReparsePointAncestors $agentsPath
        Assert-NoReparsePointAncestors "$agentsPath.bak"
        $startMarker = "<!-- agy-codex-bridge:start -->"
        $endMarker = "<!-- agy-codex-bridge:end -->"
        $wrappedBlock = "$startMarker`r`n$($codexRules.Trim())`r`n$endMarker"
        $codexAgentsBlockSha = Get-TextSha256 ($wrappedBlock -replace "`r`n", "`n")
        if (Test-Path -LiteralPath $agentsPath -PathType Leaf) {
            $codexAgentsExisted = $true
            $existingAg = Read-Utf8 $agentsPath
            $agMatches = Get-VerifiedMarkerBlock $existingAg $startMarker $endMarker "Codex AGENTS.md"
            if ($agMatches.Count -eq 1) {
                $m = $agMatches[0]
                $preparedAgents = $existingAg.Substring(0, $m.Index) + $wrappedBlock + $existingAg.Substring($m.Index + $m.Length)
            } else {
                if ($existingAg -match '(?m)^# Codex <-> Antigravity') {
                    Write-Host "      [Warn] 检测到未加管理标记的旧版桥接规则，为避免误删自定义规则，已在末尾安全追加新版规则块，请手工清理旧段落。"
                }
                $sep = if ($existingAg.EndsWith("`n")) { "`r`n" } else { "`r`n`r`n" }
                $insertedSeparator = $sep
                $preparedAgents = $existingAg + $sep + $wrappedBlock + "`r`n"
            }
        } else {
            $preparedAgents = $wrappedBlock + "`r`n"
        }
    }

    if ($PreflightOnly) { return }
    # Phase 2: All preflight checks passed -> commit files cleanly and record exact delivered ownership
    if ($isMonorepo -and -not $DryRun) {
        foreach ($sub in @("agents", "assets")) {
            $sd = Join-Path $destSkill $sub
            Assert-NoReparsePointAncestors $sd
            New-Item -ItemType Directory -Force -Path $sd | Out-Null
        }
        foreach ($pair in @(
            @((Join-Path $monorepoCodex "agents\openai.yaml"), (Join-Path $destSkill "agents\openai.yaml")),
            @((Join-Path $monorepoCodex "assets\logo.svg"), (Join-Path $destSkill "assets\logo.svg"))
        )) {
            Assert-NoReparsePointAncestors $pair[1]
            Copy-Item -Force $pair[0] $pair[1]
            Record-DeliveredHostFile $pair[1]
        }
    }
    $pCodexSkill = Join-Path $destSkill "SKILL.md"
    Write-AtomicUtf8NoBom $pCodexSkill $codexSkill
    Record-DeliveredHostFile $pCodexSkill

    if (-not $SkipCodexConfig) {
        if ($tomlExisted -and -not $DryRun) { Copy-Item -Force $configPath "$configPath.bak" }
        Write-AtomicUtf8NoBom $configPath $preparedToml
        if (-not $DryRun) {
            $deliveredSecNorm = Get-TomlNormalizedSectionText $preparedToml $targetTomlSegs
            $deliveredSecSha = Get-TextSha256 $deliveredSecNorm
            $script:DeliveredSharedBlocks["codex_config"] = [ordered]@{
                path = [System.IO.Path]::GetFullPath($configPath)
                section = "mcp_servers.agy_codex_bridge"
                exe_path = $exePath
                created_section = [bool]$codexSectionCreated
                block_sha256 = $deliveredSecSha
            }
        }
    }

    if (-not $SkipCodexAgents) {
        if ($codexAgentsExisted -and -not $DryRun) { Copy-Item -Force $agentsPath "$agentsPath.bak" }
        Write-AtomicUtf8NoBom $agentsPath $preparedAgents
        if (-not $DryRun) {
            $script:DeliveredSharedBlocks["codex_agents"] = [ordered]@{
                path = [System.IO.Path]::GetFullPath($agentsPath)
                block_sha256 = $codexAgentsBlockSha
            }
            if ($insertedSeparator) {
                $script:DeliveredSharedBlocks["codex_agents"].separator = $insertedSeparator
                $script:DeliveredSharedBlocks["codex_agents"].inserted_file_sha256 = Get-TextSha256 $preparedAgents
            }
        }
    }
    if (-not $DryRun) { $script:DeliveredHostRoots["codex"] = [System.IO.Path]::GetFullPath($codexHome) }
    $synced.Add("codex")
}

function Sync-Dsh([bool]$Optional, [switch]$PreflightOnly) {
    $dshHome = Get-DshHome
    if ($Optional -and -not (Test-DshInstalled)) {
        if ($PreflightOnly) { return }
        if (Test-Path -LiteralPath $dshHome -PathType Container) {
            Write-Host "[Sync] 未检测到 DeepSeek Harness 可执行程序（仅见配置目录 $dshHome），已跳过（如需强制写入请传 -Target DSH）。"
        } else {
            Write-Host "[Sync] 未检测到 DeepSeek Harness，已跳过（不影响 Antigravity <-> Codex 互通）。"
        }
        $skipped.Add("dsh")
        return
    }
    $bundleActive = Test-DshBundleAlreadyActive $dshHome
    if ($bundleActive) {
        if ($PreflightOnly) { return }
        Write-Host "[Sync] 检测到 DSH 已通过原生插件 dsh-agy-codex-bridge 接管，跳过手工 cordis.patch.yml 与 skill 写入以避免重复注册。"
        $skipped.Add("dsh(managed-by-plugin)")
        return
    }
    if (-not $PreflightOnly) { Write-Host "[Sync] 正在同步 DeepSeek Harness (v$bridgeVer) -> $dshHome" }
    $pDshSkill = Join-Path $dshHome "skills\ai-bridge\SKILL.md"
    $agentsPath = Join-Path $dshHome "AGENTS.md"
    $patchPath = Join-Path $dshHome "profiles\desktop\cordis.patch.yml"
    Assert-NoReparsePointAncestors $dshHome
    Assert-NoReparsePointAncestors $pDshSkill
    Assert-NoReparsePointAncestors $agentsPath
    Assert-NoReparsePointAncestors "$agentsPath.bak"
    if (-not $SkipDshConfig) {
        Assert-NoReparsePointAncestors $patchPath
        Assert-NoReparsePointAncestors "$patchPath.bak"
    }

    $dshRules = Get-RenderedRules "dsh"
    $dshSkill = Get-RenderedSkill "dsh" $dshRules

    # Phase 1: Preflight DSH AGENTS.md and cordis.patch.yml BEFORE writing any files!
    $wrappedRules = "<!-- BEGIN AI-BRIDGE RULES -->`r`n$($dshRules.Trim())`r`n<!-- END AI-BRIDGE RULES -->`r`n"
    $dshAgentsExisted = $false
    $preparedDshAgents = $wrappedRules
    if (Test-Path -LiteralPath $agentsPath -PathType Leaf) {
        $dshAgentsExisted = $true
        $existingAg = Read-Utf8 $agentsPath
        $agMatches = Get-VerifiedMarkerBlock $existingAg '<!-- BEGIN AI-BRIDGE RULES -->' '<!-- END AI-BRIDGE RULES -->' "DSH AGENTS.md"
        if ($agMatches.Count -eq 1) {
            $m = $agMatches[0]
            $preparedDshAgents = $existingAg.Substring(0, $m.Index) + $wrappedRules.TrimEnd("`r", "`n") + $existingAg.Substring($m.Index + $m.Length)
        } else {
            $preparedDshAgents = $wrappedRules + "`r`n" + $existingAg
        }
    }

    $dshPatchExisted = $false
    $preparedDshPatch = $null
    $mcpBlock = ""
    if (-not $SkipDshConfig) {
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
        if (Test-Path -LiteralPath $patchPath -PathType Leaf) {
            $dshPatchExisted = $true
            $existingPatch = Read-Utf8 $patchPath
            $pMatches = Get-VerifiedMarkerBlock $existingPatch '(?m)^# BEGIN AI-BRIDGE MCP(?: \(PAD\))?(?=\r?$)' '(?m)^# END AI-BRIDGE MCP(?=\r?$)' "DSH cordis.patch.yml"
            if ($pMatches.Count -eq 1) {
                $pm = $pMatches[0]
                $preparedDshPatch = $existingPatch.Substring(0, $pm.Index) + $mcpBlock + $existingPatch.Substring($pm.Index + $pm.Length)
            } else {
                # P1-R5-03: Properly replace empty YAML sequence variants (`[]`, `[ ]`, `[] # comment`, `---\n[]\n...`)
                # while preserving ALL existing comment lines, inline comments, and YAML document markers!
                $eol = if ($existingPatch.Contains("`r`n")) { "`r`n" } else { "`n" }
                $rawPLines = [regex]::Split($existingPatch, "\r?\n")
                if ($existingPatch.EndsWith("`n") -and $rawPLines.Length -gt 0 -and $rawPLines[$rawPLines.Length - 1] -eq "") {
                    $pLines = $rawPLines[0..($rawPLines.Length - 2)]
                } else {
                    $pLines = $rawPLines
                }
                $emptyArrIdx = -1
                $docEndIdx = -1
                $otherContent = $false
                for ($pi = 0; $pi -lt $pLines.Length; $pi++) {
                    $tr = $pLines[$pi].Trim()
                    if ($tr -eq "" -or $tr.StartsWith("#") -or $tr -ceq "---") { continue }
                    if ($tr -ceq "...") {
                        if ($docEndIdx -lt 0) { $docEndIdx = $pi }
                        continue
                    }
                    if ($docEndIdx -lt 0 -and $emptyArrIdx -lt 0 -and $tr -cmatch '^\[\s*\](?:\s*(#.*))?$') {
                        $emptyArrIdx = $pi
                        continue
                    }
                    $otherContent = $true
                    break
                }
                if (-not $otherContent) {
                    $outYaml = New-Object System.Collections.Generic.List[string]
                    $inserted = $false
                    for ($pi = 0; $pi -lt $pLines.Length; $pi++) {
                        if ($pi -eq $emptyArrIdx) {
                            $em = [regex]::Match($pLines[$pi].Trim(), '^\[\s*\](?:\s*(#.*))?$')
                            if ($em.Success -and $em.Groups[1].Success -and -not [string]::IsNullOrWhiteSpace($em.Groups[1].Value)) {
                                $outYaml.Add($em.Groups[1].Value)
                            }
                            foreach ($ml in [regex]::Split($mcpBlock, "\r?\n")) { $outYaml.Add($ml) }
                            $inserted = $true
                        } elseif ($pi -eq $docEndIdx -and -not $inserted) {
                            foreach ($ml in [regex]::Split($mcpBlock, "\r?\n")) { $outYaml.Add($ml) }
                            $inserted = $true
                            $outYaml.Add($pLines[$pi])
                        } else {
                            $outYaml.Add($pLines[$pi])
                        }
                    }
                    if (-not $inserted) {
                        foreach ($ml in [regex]::Split($mcpBlock, "\r?\n")) { $outYaml.Add($ml) }
                    }
                    $preparedDshPatch = ($outYaml -join $eol) + $eol
                } else {
                    $sep = if ($existingPatch.EndsWith("`n")) { "" } else { $eol }
                    $preparedDshPatch = $existingPatch + $sep + ($mcpBlock -replace "`r`n", $eol) + $eol
                }
            }
        } else {
            $preparedDshPatch = $mcpBlock + "`r`n"
        }
    }

    if ($PreflightOnly) { return }
    # Phase 2: Commit DSH files cleanly
    Write-AtomicUtf8NoBom $pDshSkill $dshSkill
    Record-DeliveredHostFile $pDshSkill

    if ($dshAgentsExisted -and -not $DryRun) { Copy-Item -Force $agentsPath "$agentsPath.bak" }
    Write-AtomicUtf8NoBom $agentsPath $preparedDshAgents
    if (-not $DryRun) {
        $script:DeliveredSharedBlocks["dsh_agents"] = [ordered]@{
            path = [System.IO.Path]::GetFullPath($agentsPath)
            block_sha256 = (Get-TextSha256 (($wrappedRules.TrimEnd("`r", "`n")) -replace "`r`n", "`n"))
        }
    }

    if (-not $SkipDshConfig) {
        if ($dshPatchExisted -and -not $DryRun) { Copy-Item -Force $patchPath "$patchPath.bak" }
        Write-AtomicUtf8NoBom $patchPath $preparedDshPatch
        if (-not $DryRun) {
            $script:DeliveredSharedBlocks["dsh_patch"] = [ordered]@{
                path = [System.IO.Path]::GetFullPath($patchPath)
                exe_path = $exePath
                block_sha256 = (Get-TextSha256 ($mcpBlock -replace "`r`n", "`n"))
            }
        }
    }
    if (-not $DryRun) { $script:DeliveredHostRoots["dsh"] = [System.IO.Path]::GetFullPath($dshHome) }
    $synced.Add("dsh")
}

Write-Host "[Sync] 目标桥接二进制: $exePath (v$bridgeVer)"
# Validate every selected host before the first write, including AGY. Re-read at commit
# so Codex and DSH can update different blocks in a common AGENTS.md.
if ($Target -in @("Auto", "All")) {
    Sync-Codex ($Target -eq "Auto") -PreflightOnly
    Sync-Dsh ($Target -eq "Auto") -PreflightOnly
}

switch ($Target) {
    "Auto" {
        Sync-Antigravity $true
        Sync-Codex $true
        Sync-Dsh $true
    }
    "All" {
        Sync-Antigravity $false
        Sync-Codex $false
        Sync-Dsh $false
    }
    "Antigravity" { Sync-Antigravity $false }
    "Codex"       { Sync-Codex $false }
    "DSH"         { Sync-Dsh $false }
}

if (-not [string]::IsNullOrWhiteSpace($DeliveryReportOut) -and -not $DryRun) {
    $deliveryPayload = [ordered]@{
        exe_path = $exePath
        version = $bridgeVer
        synced = @($synced)
        skipped = @($skipped)
        host_roots = $script:DeliveredHostRoots
        host_files = $script:DeliveredHostFiles
        shared_blocks = $script:DeliveredSharedBlocks
    }
    Write-AtomicUtf8NoBom $DeliveryReportOut ($deliveryPayload | ConvertTo-Json -Depth 6)
}

Write-Host ("[Sync] 已同步宿主: {0} | 已跳过宿主: {1}" -f $(if ($synced.Count -gt 0) { $synced -join ", " } else { "(无)" }), $(if ($skipped.Count -gt 0) { $skipped -join ", " } else { "(无)" }))
if ($synced.Count -eq 0 -and $Target -eq "Auto") {
    Write-Host "[Sync] 提示：未自动检测到已安装客户端可执行程序；如需强制写入某一端，请传 -Target Antigravity | Codex | DSH。"
} else {
    Write-Host "[Sync] 同步完成！如需立即生效，请重启已更新的客户端。"
}
