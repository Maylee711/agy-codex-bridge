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
$InstallDir = [System.IO.Path]::GetFullPath($InstallDir)

function Read-Utf8([string]$Path) {
    return [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8)
}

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
                throw "检测到符号链接或重解析点，拒绝越界操作: $cur"
            }
        }
        $parent = Split-Path -Parent $cur
        if ([string]::IsNullOrEmpty($parent) -or [string]::Equals($parent, $cur, [System.StringComparison]::OrdinalIgnoreCase)) { break }
        $cur = $parent
    }
}

function Write-AtomicUtf8NoBom([string]$Path, [string]$Content) {
    Assert-NoReparsePointAncestors $Path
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

function Remove-DirIfEmpty([string]$DirPath) {
    if (-not (Test-Path -LiteralPath $DirPath -PathType Container)) { return }
    $attr = [System.IO.File]::GetAttributes($DirPath)
    if (($attr -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { return }
    if (@(Get-ChildItem -LiteralPath $DirPath -Force).Count -eq 0) {
        Remove-Item -Force -LiteralPath $DirPath
    }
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

function Test-LocalNonRootAbsolutePath([string]$RawPath, [ref]$Normalized) {
    $Normalized.Value = ""
    if ([string]::IsNullOrWhiteSpace($RawPath)) { return $false }
    $trimmed = $RawPath.Trim()
    if ($trimmed.StartsWith("\\")) { return $false }
    if ($trimmed -notmatch '^[A-Za-z]:[\\/]') { return $false }
    try {
        $full = [System.IO.Path]::GetFullPath($trimmed)
        $root = [System.IO.Path]::GetPathRoot($full)
        if ([string]::IsNullOrWhiteSpace($root)) { return $false }
        if ([string]::Equals($full.TrimEnd('\'), $root.TrimEnd('\'), [System.StringComparison]::OrdinalIgnoreCase)) { return $false }
        $Normalized.Value = $full
        return $true
    } catch {
        return $false
    }
}

function Test-PathEqual([string]$PathA, [string]$PathB) {
    if ([string]::IsNullOrWhiteSpace($PathA) -or [string]::IsNullOrWhiteSpace($PathB)) { return $false }
    try {
        $a = [System.IO.Path]::GetFullPath($PathA.Trim()).TrimEnd('\')
        $b = [System.IO.Path]::GetFullPath($PathB.Trim()).TrimEnd('\')
        return [string]::Equals($a, $b, [System.StringComparison]::OrdinalIgnoreCase)
    } catch { return $false }
}

function Remove-SingleVerifiedSpan([string]$Text, [System.Text.RegularExpressions.Match]$Match, $Delivery = $null) {
    # Only a byte-for-byte unchanged insertion with explicitly recorded padding can
    # consume separators. For edited files and older manifests remove the match alone.
    $sep = [string]$Delivery.separator
    if ($sep -cin @("`r`n", "`r`n`r`n") -and $Delivery.inserted_file_sha256 -ceq (Get-TextSha256 $Text) -and
        $Text.Substring(0, $Match.Index).EndsWith($sep, [StringComparison]::Ordinal) -and
        [string]::Equals($Text.Substring($Match.Index + $Match.Length), "`r`n", [StringComparison]::Ordinal)) {
        return $Text.Substring(0, $Match.Index - $sep.Length)
    }
    return $Text.Remove($Match.Index, $Match.Length)
}

function Read-SharedSnapshot([string]$Path) {
    $bytes = [IO.File]::ReadAllBytes($Path)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $digest = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') } finally { $sha.Dispose() }
    $text = [Text.UTF8Encoding]::new($false, $true).GetString($bytes)
    $bom = $text.Length -gt 0 -and $text[0] -eq [char]0xFEFF
    if ($bom) { $text = $text.Substring(1) }
    return [pscustomobject]@{ Text = $text; PreHash = $digest; Bom = $bom }
}

function Add-SharedEdit($Plan, [string]$Path, $Snapshot, [string]$Content, [string]$Label) {
    $full = [IO.Path]::GetFullPath($Path)
    foreach ($prior in $Plan.SharedEdits) {
        if (Test-PathEqual $full $prior.Path) { throw "SHARED_EDIT_CONFLICT $full，请分宿主卸载。" }
    }
    $backup = New-ValidatedBackupPath $full
    if ($Snapshot.Bom) { $Content = [string][char]0xFEFF + $Content }
    $Plan.SharedEdits.Add([pscustomobject]@{
        Path = $full; Backup = $backup; PreHash = $Snapshot.PreHash; NewContent = $Content; Label = $Label
    })
}

function Test-DeliveredPath($Recorded, [string]$Actual) {
    $norm = ""
    return ($Recorded -is [string] -and (Test-LocalNonRootAbsolutePath $Recorded ([ref]$norm)) -and (Test-PathEqual $norm $Actual))
}

function New-ValidatedBackupPath([string]$TargetPath) {
    # P0-R2-02-C: Validate target file & parent directory during preflight and allocate a unique non-clobbering backup name.
    Assert-NoReparsePointAncestors $TargetPath
    if (-not (Test-Path -LiteralPath $TargetPath -PathType Leaf)) {
        throw "共享配置文件不存在或不是常规文件，已中止卸载: $TargetPath"
    }
    $tAttr = [System.IO.File]::GetAttributes($TargetPath)
    if (($tAttr -band [System.IO.FileAttributes]::ReadOnly) -ne 0) {
        throw "共享配置文件为只读状态，无法安全更新，已中止卸载: $TargetPath"
    }
    $parentDir = Split-Path -Parent $TargetPath
    if ([string]::IsNullOrWhiteSpace($parentDir) -or -not (Test-Path -LiteralPath $parentDir -PathType Container)) {
        throw "共享配置文件父目录不可用，已中止卸载: $parentDir"
    }
    Assert-NoReparsePointAncestors $parentDir
    $stamp = [DateTime]::UtcNow.ToString("yyyyMMddHHmmss")
    $nonce = [guid]::NewGuid().ToString("N").Substring(0, 8)
    $bakPath = "$TargetPath.uninstall.$stamp.$nonce.bak"
    if (Test-Path -LiteralPath $bakPath) {
        throw "备份目标已存在，已中止卸载: $bakPath"
    }
    Assert-NoReparsePointAncestors $bakPath
    return $bakPath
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

function Test-TomlTrailingCommentOrEmpty([string]$Text) {
    $t = if ($null -eq $Text) { "" } else { $Text.Trim() }
    return ([string]::IsNullOrEmpty($t) -or $t.StartsWith('#'))
}

function Try-ParseTomlStringValue([string[]]$Lines, [int]$StartIdx, [string]$RawValue, [ref]$Decoded, [ref]$EndIdx) {
    $Decoded.Value = ""
    $EndIdx.Value = $StartIdx
    $v = if ($null -eq $RawValue) { "" } else { $RawValue.TrimStart(' ', "`t") }
    if ($v.Length -eq 0) { return $false }
    if ($v.StartsWith('"""')) {
        $sb = New-Object System.Text.StringBuilder
        $rest = $v.Substring(3)
        $needNewline = $false
        for ($idx = $StartIdx; $idx -lt $Lines.Length; $idx++) {
            $chunk = if ($idx -eq $StartIdx) { $rest } else { $Lines[$idx] }
            if ($idx -eq $StartIdx -and $chunk.Length -eq 0) { continue }
            if ($needNewline) { [void]$sb.Append("`n") }
            $pos = 0
            while ($pos -lt $chunk.Length) {
                if ($chunk[$pos] -eq '\') {
                    if (($pos + 1) -lt $chunk.Length) { [void]$sb.Append($chunk[$pos]); [void]$sb.Append($chunk[$pos + 1]); $pos += 2 }
                    else { [void]$sb.Append($chunk[$pos]); $pos++ }
                    continue
                }
                if ($chunk[$pos] -eq '"') {
                    $qRun = 0
                    while (($pos + $qRun) -lt $chunk.Length -and $chunk[$pos + $qRun] -eq '"') { $qRun++ }
                    if ($qRun -ge 3 -and $qRun -le 5) {
                        if ($qRun -gt 3) { [void]$sb.Append('"', $qRun - 3) }
                        if (-not (Test-TomlTrailingCommentOrEmpty ($chunk.Substring($pos + $qRun)))) { return $false }
                        $EndIdx.Value = $idx
                        return (Unescape-TomlBasicString $sb.ToString() $true $Decoded)
                    }
                    [void]$sb.Append('"', $qRun)
                    $pos += $qRun
                    continue
                }
                [void]$sb.Append($chunk[$pos])
                $pos++
            }
            $needNewline = $true
        }
        return $false
    }
    if ($v.StartsWith("'''")) {
        $sb = New-Object System.Text.StringBuilder
        $rest = $v.Substring(3)
        $needNewline = $false
        for ($idx = $StartIdx; $idx -lt $Lines.Length; $idx++) {
            $chunk = if ($idx -eq $StartIdx) { $rest } else { $Lines[$idx] }
            if ($idx -eq $StartIdx -and $chunk.Length -eq 0) { continue }
            if ($needNewline) { [void]$sb.Append("`n") }
            $pos = 0
            while ($pos -lt $chunk.Length) {
                if ($chunk[$pos] -eq "'") {
                    $qRun = 0
                    while (($pos + $qRun) -lt $chunk.Length -and $chunk[$pos + $qRun] -eq "'") { $qRun++ }
                    if ($qRun -ge 3 -and $qRun -le 5) {
                        if ($qRun -gt 3) { [void]$sb.Append("'", $qRun - 3) }
                        if (-not (Test-TomlTrailingCommentOrEmpty ($chunk.Substring($pos + $qRun)))) { return $false }
                        $EndIdx.Value = $idx
                        $Decoded.Value = $sb.ToString()
                        return $true
                    }
                    [void]$sb.Append("'", $qRun)
                    $pos += $qRun
                    continue
                }
                [void]$sb.Append($chunk[$pos])
                $pos++
            }
            $needNewline = $true
        }
        return $false
    }
    if ($v[0] -eq '"') {
        $i = 1
        while ($i -lt $v.Length) {
            if ($v[$i] -eq '\') { $i += 2; continue }
            if ($v[$i] -eq '"') {
                if (-not (Test-TomlTrailingCommentOrEmpty ($v.Substring($i + 1)))) { return $false }
                return (Unescape-TomlBasicString ($v.Substring(1, $i - 1)) $false $Decoded)
            }
            $i++
        }
        return $false
    }
    if ($v[0] -eq "'") {
        $close = $v.IndexOf("'", 1)
        if ($close -lt 0 -or -not (Test-TomlTrailingCommentOrEmpty ($v.Substring($close + 1)))) { return $false }
        $Decoded.Value = $v.Substring(1, $close - 1)
        return $true
    }
    return $false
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

function Get-TomlSectionLines([string]$Existing, [string[]]$TargetSegments) {
    $secDisplay = ($TargetSegments -join '.')
    $rawLines = [regex]::Split(($Existing -replace "`r`n", "`n"), "`n")
    if ($rawLines.Length -gt 0 -and $rawLines[$rawLines.Length - 1] -eq "") {
        $lines = $rawLines[0..($rawLines.Length - 2)]
    } else {
        $lines = $rawLines
    }
    $inTripleDouble = $false
    $inTripleSingle = $false
    $matches = New-Object System.Collections.Generic.List[object]
    $curStart = -1
    for ($i = 0; $i -lt $lines.Length; $i++) {
        $line = $lines[$i]
        if (-not $inTripleDouble -and -not $inTripleSingle) {
            $hName = ""; $isArr = $false
            if (Test-TomlTableHeader $line ([ref]$hName) ([ref]$isArr)) {
                if ($curStart -ge 0) {
                    $matches.Add([pscustomobject]@{ Start = $curStart; End = $i })
                    $curStart = -1
                }
                if (-not $isArr -and (Test-TomlKeyPath $hName $TargetSegments)) {
                    $curStart = $i
                }
            }
        }
        Update-TomlMultilineState $line ([ref]$inTripleDouble) ([ref]$inTripleSingle)
    }
    if ($inTripleDouble -or $inTripleSingle) {
        throw "config.toml 存在未闭合的多行字符串，为避免破坏用户配置已中止卸载修改。"
    }
    if ($curStart -ge 0) { $matches.Add([pscustomobject]@{ Start = $curStart; End = $lines.Length }) }
    if ($matches.Count -gt 1) {
        throw "config.toml 存在重复的 [$secDisplay] 节，为避免误删已中止卸载修改。"
    }
    if ($matches.Count -eq 0) { return @() }
    return @($lines[$matches[0].Start..($matches[0].End - 1)])
}

function Get-TomlNormalizedSectionText([string]$Existing, [string[]]$TargetSegments) {
    $secLines = @(Get-TomlSectionLines $Existing $TargetSegments)
    if ($secLines.Count -eq 0) { return "" }
    $endIdx = $secLines.Count - 1
    while ($endIdx -gt 0 -and $secLines[$endIdx].Trim() -eq "") { $endIdx-- }
    return (($secLines[0..$endIdx]) -join "`n")
}

function Get-TomlSectionActiveCommand([string]$Existing, [string[]]$TargetSegments) {
    # P1-R6-02: Support quoted `"command"`/`'command'` (case-sensitive) and single-line or multiline `"""`/`'''` command values.
    $secLines = @(Get-TomlSectionLines $Existing $TargetSegments)
    if ($secLines.Count -le 1) { return "" }
    $inDq3 = $false; $inSq3 = $false
    $cmdVal = ""
    $cmdCount = 0
    for ($i = 1; $i -lt $secLines.Count; $i++) {
        $sl = $secLines[$i]
        if (-not $inDq3 -and -not $inSq3) {
            $kSegs = $null; $rawVal = ""
            if (Try-ParseTomlKeyValue $sl ([ref]$kSegs) ([ref]$rawVal)) {
                if ($kSegs.Length -eq 1 -and $kSegs[0] -ceq 'command') {
                    $cmdCount++
                    if ($cmdCount -gt 1) { return "" }
                    $parsed = ""; $endIdx = $i
                    if (-not (Try-ParseTomlStringValue $secLines $i $rawVal ([ref]$parsed) ([ref]$endIdx))) { return "" }
                    $cmdVal = $parsed
                    $i = $endIdx
                    continue
                }
            }
        }
        Update-TomlMultilineState $sl ([ref]$inDq3) ([ref]$inSq3)
    }
    if ($cmdCount -ne 1) { return "" }
    return $cmdVal
}

function Remove-TomlSection([string]$Existing, [string[]]$TargetSegments, [ref]$Removed) {
    $Removed.Value = $false
    $secDisplay = ($TargetSegments -join '.')
    $eol = if ($Existing.Contains("`r`n")) { "`r`n" } else { "`n" }
    $hasTrailingNewline = $Existing.EndsWith("`n")
    $rawLines = [regex]::Split($Existing, "\r?\n")
    if ($hasTrailingNewline -and $rawLines.Length -gt 0 -and $rawLines[$rawLines.Length - 1] -eq "") {
        $lines = $rawLines[0..($rawLines.Length - 2)]
    } else {
        $lines = $rawLines
    }

    $inTripleDouble = $false
    $inTripleSingle = $false
    $matches = New-Object System.Collections.Generic.List[object]
    $curStart = -1

    for ($i = 0; $i -lt $lines.Length; $i++) {
        $line = $lines[$i]
        if (-not $inTripleDouble -and -not $inTripleSingle) {
            $hName = ""; $isArr = $false
            if (Test-TomlTableHeader $line ([ref]$hName) ([ref]$isArr)) {
                if ($curStart -ge 0) {
                    $matches.Add([pscustomobject]@{ Start = $curStart; End = $i })
                    $curStart = -1
                }
                if (-not $isArr -and (Test-TomlKeyPath $hName $TargetSegments)) { $curStart = $i }
            }
        }
        Update-TomlMultilineState $line ([ref]$inTripleDouble) ([ref]$inTripleSingle)
    }
    if ($inTripleDouble -or $inTripleSingle) {
        throw "config.toml 存在未闭合的多行字符串，为避免破坏用户配置已中止卸载修改。"
    }
    if ($curStart -ge 0) { $matches.Add([pscustomobject]@{ Start = $curStart; End = $lines.Length }) }
    if ($matches.Count -gt 1) {
        throw "config.toml 存在重复的 [$secDisplay] 节，为避免误删已中止卸载修改。"
    }
    if ($matches.Count -eq 0) { return $Existing }
    $startIdx = $matches[0].Start
    $endIdx = $matches[0].End
    $Removed.Value = $true
    $out = New-Object System.Collections.Generic.List[string]
    for ($i = 0; $i -lt $startIdx; $i++) { $out.Add($lines[$i]) }
    while ($out.Count -gt 0 -and $out[$out.Count - 1] -eq "" -and $endIdx -lt $lines.Length) {
        $out.RemoveAt($out.Count - 1)
    }
    if ($out.Count -gt 0 -and $endIdx -lt $lines.Length) {
        $out.Add("")
    }
    for ($i = $endIdx; $i -lt $lines.Length; $i++) { $out.Add($lines[$i]) }
    while ($out.Count -gt 0 -and $out[$out.Count - 1] -eq "" -and $endIdx -eq $lines.Length) {
        $out.RemoveAt($out.Count - 1)
    }
    if ($out.Count -eq 0) { return "" }
    return ($out -join $eol) + $eol
}

function Parse-YamlCommandValue([string]$BlockText) {
    $sq = [regex]::Match($BlockText, "(?m)^\s*command:\s*'((?:''|[^'])*)'\s*(?:#.*)?$")
    if ($sq.Success) { return $sq.Groups[1].Value.Replace("''", "'") }
    $dq = [regex]::Match($BlockText, '(?m)^\s*command:\s*"((?:\\.|[^"\\])*)"\s*(?:#.*)?$')
    if ($dq.Success) { return $dq.Groups[1].Value.Replace('\"', '"').Replace('\\', '\') }
    $uq = [regex]::Match($BlockText, '(?m)^\s*command:\s*([^#\r\n]+?)\s*(?:#.*)?$')
    if ($uq.Success) { return $uq.Groups[1].Value.Trim() }
    return ""
}

function Get-CoreSettingsForResolve($Manifest = $null) {
    $sf = if (-not [string]::IsNullOrWhiteSpace($env:BRIDGE_V3_HOME)) {
        Join-Path $env:BRIDGE_V3_HOME "settings.json"
    } elseif ($null -ne $Manifest -and $Manifest.base_dir) {
        Join-Path ([string]$Manifest.base_dir) "config\settings.json"
    } else {
        $base = if (-not [string]::IsNullOrWhiteSpace($env:BRIDGE_V3_BASE)) { $env:BRIDGE_V3_BASE.Trim() } else { Join-Path $env:LOCALAPPDATA "AgyCodexBridge\v3" }
        Join-Path $base "config\settings.json"
    }
    if (Test-Path -LiteralPath $sf -PathType Leaf) {
        try { return ((Read-Utf8 $sf) | ConvertFrom-Json) } catch {}
    }
    return $null
}

function Resolve-HostDirs($Manifest = $null) {
    # P1-R3-07: Unified precedence: settings.json > env var > manifest.host_roots > default
    $cfg = Get-CoreSettingsForResolve $Manifest
    $agyDir = if ($cfg -and $cfg.PSObject.Properties['agy_plugin_dir'] -and -not [string]::IsNullOrWhiteSpace([string]$cfg.agy_plugin_dir)) {
        [System.IO.Path]::GetFullPath(([string]$cfg.agy_plugin_dir).Trim())
    } elseif (-not [string]::IsNullOrWhiteSpace($env:BRIDGE_AGY_PLUGIN_DIR)) {
        [System.IO.Path]::GetFullPath($env:BRIDGE_AGY_PLUGIN_DIR.Trim())
    } elseif (-not [string]::IsNullOrEmpty($env:BRIDGE_V3_HOME) -and -not [string]::IsNullOrWhiteSpace($env:AGY_PLUGIN_DIR)) {
        [IO.Path]::GetFullPath($env:AGY_PLUGIN_DIR.Trim())
    } elseif ($null -ne $Manifest -and $Manifest.host_roots -and $Manifest.host_roots.PSObject.Properties['antigravity'] -and $Manifest.host_roots.antigravity) {
        [System.IO.Path]::GetFullPath([string]$Manifest.host_roots.antigravity)
    } else {
        Join-Path $env:USERPROFILE ".gemini\config\plugins\agy-codex-bridge"
    }
    $codexHome = if ($cfg -and $cfg.PSObject.Properties['codex_home'] -and -not [string]::IsNullOrWhiteSpace([string]$cfg.codex_home)) {
        [System.IO.Path]::GetFullPath(([string]$cfg.codex_home).Trim())
    } elseif (-not [string]::IsNullOrWhiteSpace($env:CODEX_HOME)) {
        [System.IO.Path]::GetFullPath($env:CODEX_HOME.Trim())
    } elseif ($null -ne $Manifest -and $Manifest.host_roots -and $Manifest.host_roots.PSObject.Properties['codex'] -and $Manifest.host_roots.codex) {
        [System.IO.Path]::GetFullPath([string]$Manifest.host_roots.codex)
    } else {
        Join-Path $env:USERPROFILE ".codex"
    }
    $dshHome = if ($cfg -and $cfg.PSObject.Properties['dsh_home'] -and -not [string]::IsNullOrWhiteSpace([string]$cfg.dsh_home)) {
        [System.IO.Path]::GetFullPath(([string]$cfg.dsh_home).Trim())
    } elseif (-not [string]::IsNullOrWhiteSpace($env:DSH_HOME)) {
        [System.IO.Path]::GetFullPath($env:DSH_HOME.Trim())
    } elseif ($null -ne $Manifest -and $Manifest.host_roots -and $Manifest.host_roots.PSObject.Properties['dsh'] -and $Manifest.host_roots.dsh) {
        [System.IO.Path]::GetFullPath([string]$Manifest.host_roots.dsh)
    } else {
        Join-Path $env:USERPROFILE ".dsh"
    }
    return [pscustomobject]@{ Antigravity = $agyDir; Codex = $codexHome; Dsh = $dshHome }
}

function Test-HostMatchesInstance([string]$RegisteredCmd, [string]$ExpectedExe) {
    if ([string]::IsNullOrWhiteSpace($ExpectedExe) -or [string]::IsNullOrWhiteSpace($RegisteredCmd)) { return $false }
    try {
        return [string]::Equals([System.IO.Path]::GetFullPath($RegisteredCmd.Trim().Trim('"')), [System.IO.Path]::GetFullPath($ExpectedExe), [System.StringComparison]::OrdinalIgnoreCase)
    } catch { return $false }
}

function Get-ManifestProp($Obj, [string]$Key) {
    if ($null -eq $Obj) { return $null }
    $p = $Obj.PSObject.Properties | Where-Object { [string]::Equals($_.Name, $Key, [System.StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1
    if ($null -eq $p) { return $null }
    return ,$p.Value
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

function Assert-CoreManifestReadOnly([bool]$RequireCoreIdentity) {
    $normInstall = ""
    if (-not (Test-LocalNonRootAbsolutePath $InstallDir ([ref]$normInstall))) {
        throw "拒绝卸载非法或磁盘根目录路径: $InstallDir"
    }
    if (-not (Test-Path -LiteralPath $InstallDir -PathType Container)) {
        throw "未找到目标安装目录: $InstallDir。为防止误改动其他实例的宿主配置，已中止卸载（未修改任何宿主或文件）。"
    }
    Assert-NoReparsePointAncestors $InstallDir

    $manifestPath = Join-Path $InstallDir ".bridge-install-manifest.json"
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "未在 $InstallDir 中找到安装清单 (.bridge-install-manifest.json)，为防止误删非本实例或用户修改文件，已中止卸载（未修改任何宿主配置）。"
    }
    Assert-NoReparsePointAncestors $manifestPath
    $manifest = (Read-Utf8 $manifestPath) | ConvertFrom-Json
    if ($manifest -isnot [PSCustomObject]) {
        throw "安装清单 JSON 顶层结构非法，已中止卸载（未修改任何宿主或文件）。"
    }
    if ($manifest.product -cne "agy-codex-bridge" -or -not $manifest.install_dir -or -not (Test-PathEqual ([string]$manifest.install_dir) $InstallDir)) {
        throw "安装清单与目标目录不匹配 ($InstallDir)，已中止卸载（未修改任何宿主配置）。"
    }
    if (-not $manifest.instance_id -or ([string]$manifest.instance_id) -cnotmatch '^[0-9a-f]{32}$') {
        throw "安装清单缺少合法的 instance_id 实例标识，已中止卸载（未修改任何宿主配置）。"
    }
    $expectedExe = [System.IO.Path]::GetFullPath((Join-Path $InstallDir "bin\agy-codex-bridge.exe"))
    if (-not $manifest.exe_path -or -not (Test-PathEqual ([string]$manifest.exe_path) $expectedExe)) {
        throw "安装清单 exe_path 与目标目录不匹配，已中止卸载。"
    }
    # P0-R2-02 Residual E: Normalize base_dir BEFORE checking bare drive root (rejecting e.g. C:\foo\..),
    # verify exe_sha256 & real EXE match, and verify core managed_files / managed_file_hashes completeness!
    $normBaseDir = ""
    if (-not (Test-LocalNonRootAbsolutePath ([string]$manifest.base_dir) ([ref]$normBaseDir))) {
        throw "安装清单 base_dir 缺失、非本地绝对路径或折叠为磁盘根目录 ($($manifest.base_dir))，已中止卸载（未修改任何宿主或文件）。"
    }
    if (-not $manifest.exe_sha256 -or ([string]$manifest.exe_sha256) -cnotmatch '^[0-9A-Fa-f]{64}$') {
        throw "安装清单缺少合法的 exe_sha256 哈希绑定，已中止卸载（损坏安装请核对后人工清理）。"
    }
    Assert-NoReparsePointAncestors (Join-Path $InstallDir "bin")
    Assert-NoReparsePointAncestors $expectedExe
    if (-not (Test-Path -LiteralPath $expectedExe -PathType Leaf)) {
        throw "未在安装目录找到核心可执行文件 ($expectedExe)，无法核验服务与实例身份，已中止卸载（损坏安装请核对后人工清理）。"
    }
    $actualExeSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $expectedExe).Hash
    if (-not [string]::Equals($actualExeSha, [string]$manifest.exe_sha256, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "安装目录中的 agy-codex-bridge.exe 哈希与清单 exe_sha256 不一致，疑似被其他版本或程序替换，已中止卸载（未修改任何宿主或文件）。"
    }
    if ($RequireCoreIdentity) { Assert-CoreLayout $manifest }
    [void](Get-VerifiedPipeName $expectedExe $manifest)
    return $manifest
}

function Plan-OwnedFiles([string]$BaseDir, [string[]]$RelFiles, [string[]]$SubDirsBottomUp, $RecordedHashes) {
    $plan = [pscustomobject]@{
        BaseDir        = $BaseDir
        DeleteEntries  = New-Object System.Collections.Generic.List[object]
        PreservedNotes = New-Object System.Collections.Generic.List[string]
        SubDirs        = $SubDirsBottomUp
    }
    if (-not (Test-Path -LiteralPath $BaseDir -PathType Container)) { return $plan }
    $normBase = [System.IO.Path]::GetFullPath($BaseDir)
    Assert-NoReparsePointAncestors $normBase
    foreach ($sd in $SubDirsBottomUp) {
        $subFull = [System.IO.Path]::GetFullPath((Join-Path $normBase $sd))
        if ($subFull.StartsWith($normBase.TrimEnd('\') + '\', [System.StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $subFull)) {
            Assert-NoReparsePointAncestors $subFull
        }
    }
    foreach ($rel in $RelFiles) {
        $p = [System.IO.Path]::GetFullPath((Join-Path $normBase $rel))
        if (-not $p.StartsWith($normBase.TrimEnd('\') + '\', [System.StringComparison]::OrdinalIgnoreCase)) { continue }
        Assert-NoReparsePointAncestors $p
        if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { continue }
        $expectedHash = Get-ManifestProp $RecordedHashes $p
        if ($null -eq $expectedHash) {
            $plan.PreservedNotes.Add("[Uninstall] 跳过无本实例交付记录的文件（已保留未删除）: $p")
            continue
        }
        $actualHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $p).Hash
        if (-not [string]::Equals($actualHash, [string]$expectedHash, [System.StringComparison]::OrdinalIgnoreCase)) {
            $plan.PreservedNotes.Add("[Uninstall] 检测到用户已修改受管文件，已保留未删除: $p")
            continue
        }
        $plan.DeleteEntries.Add([pscustomobject]@{ Path = $p; ExpectedHash = $actualHash })
    }
    return $plan
}

function Build-GlobalUninstallPlan($Manifest, [string[]]$HostTargets, [bool]$IncludeCore) {
    # P0-R2-02 Residuals A/C: Validate ALL paths, reparse points, hashes, delivery path equality,
    # unique shared blocks, backup targets, and ownership BEFORE stopping service or deleting ANY byte!
    $dirs = Resolve-HostDirs $Manifest
    $expectedExe = [System.IO.Path]::GetFullPath([string]$Manifest.exe_path)
    $hostFiles = if ($Manifest.PSObject.Properties['host_files']) { $Manifest.host_files } else { $null }
    $hostRoots = if ($Manifest.PSObject.Properties['host_roots']) { $Manifest.host_roots } else { $null }
    $sharedBlocks = if ($Manifest.PSObject.Properties['shared_blocks']) { $Manifest.shared_blocks } else { $null }
    $targetTomlSegs = @("mcp_servers", "agy_codex_bridge")

    $plan = [pscustomobject]@{
        OwnedPlans           = New-Object System.Collections.Generic.List[object]
        SharedEdits          = New-Object System.Collections.Generic.List[object]
        CoreDeletes          = New-Object System.Collections.Generic.List[object]
        InfoMessages         = New-Object System.Collections.Generic.List[string]
        UnregisterHostFiles  = New-Object System.Collections.Generic.List[string]
        UnregisterSharedKeys = New-Object System.Collections.Generic.List[string]
        UnregisterHostRoots  = New-Object System.Collections.Generic.List[string]
    }

    # Revocation follows the historical inventory, independently of existence or
    # deletion eligibility. Never use a historical path as a deletion target.
    foreach ($name in $HostTargets) {
        $key = $name.ToLowerInvariant()
        $inventory = Get-HostInventory $key
        $plan.UnregisterHostRoots.Add($key)
        $roots = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $recorded = Get-ManifestProp $hostRoots $key
        $norm = ""
        if (Test-LocalNonRootAbsolutePath $recorded ([ref]$norm)) { [void]$roots.Add($norm) }
        foreach ($block in $inventory.Blocks.Keys) {
            $plan.UnregisterSharedKeys.Add($block)
            $delivery = Get-ManifestProp $sharedBlocks $block
            $suffix = '\' + $inventory.Blocks[$block]
            if ((Test-LocalNonRootAbsolutePath $delivery.path ([ref]$norm)) -and $norm.EndsWith($suffix, [StringComparison]::OrdinalIgnoreCase)) {
                [void]$roots.Add($norm.Substring(0, $norm.Length - $suffix.Length))
            }
        }
        foreach ($root in $roots) {
            foreach ($rel in $inventory.Files) { $plan.UnregisterHostFiles.Add([IO.Path]::Combine($root, $rel)) }
        }
    }

    if ($HostTargets -contains "Antigravity") {
        $destPlugin = $dirs.Antigravity
        $recAgyRoot = Get-ManifestProp $hostRoots "antigravity"
        if ($recAgyRoot -and (Test-Path -LiteralPath ([string]$recAgyRoot))) { Assert-NoReparsePointAncestors ([string]$recAgyRoot) }
        if (Test-Path -LiteralPath $destPlugin -PathType Container) {
            Assert-NoReparsePointAncestors $destPlugin
            $agyOwned = @("plugin.json", "mcp_config.json", "README.md", "assets\logo.svg", "rules\AGENTS.md", "skills\codex-bridge\SKILL.md")
            $agySubs  = @("skills\codex-bridge", "skills", "rules", "assets")
            $pAgy = Plan-OwnedFiles $destPlugin $agyOwned $agySubs $hostFiles
            if (-not (Test-DeliveredPath $recAgyRoot $destPlugin)) {
                $plan.InfoMessages.Add("[Uninstall] 当前解析的 Antigravity 目录 ($destPlugin) 与清单交付路径 ($recAgyRoot) 不一致，已保守跳过未修改。")
            } else {
                $metaFile = Join-Path $destPlugin "plugin.json"
                $isBridgePlugin = $false
                if (Test-Path -LiteralPath $metaFile -PathType Leaf) {
                    try { $m = (Read-Utf8 $metaFile) | ConvertFrom-Json; if ($m.name -ceq "agy-codex-bridge") { $isBridgePlugin = $true } } catch {}
                }
                $belongs = $isBridgePlugin
                if ($belongs) {
                    $mcpFile = Join-Path $destPlugin "mcp_config.json"
                    if (Test-Path -LiteralPath $mcpFile -PathType Leaf) {
                        try {
                            $mcp = (Read-Utf8 $mcpFile) | ConvertFrom-Json
                            $regCmd = [string]$mcp.mcpServers.'agy-codex-bridge'.command
                            if (-not (Test-HostMatchesInstance $regCmd $expectedExe)) {
                                $plan.InfoMessages.Add("[Uninstall] Antigravity 当前指向其他桥接实例 ($regCmd)，已跳过以避免影响其他安装。")
                                $belongs = $false
                            }
                        } catch {
                            $plan.InfoMessages.Add("[Uninstall] 无法验证 Antigravity mcp_config.json 实例归属，已保守跳过。")
                            $belongs = $false
                        }
                    }
                } else {
                    $plan.InfoMessages.Add("[Uninstall] 跳过非桥接插件目录（plugin.json 不匹配 agy-codex-bridge）: $destPlugin")
                }
                if ($belongs) {
                    $plan.OwnedPlans.Add($pAgy)
                }
            }
        }
    }

    if ($HostTargets -contains "Codex") {
        $codexHome = $dirs.Codex
        $recCodexRoot = Get-ManifestProp $hostRoots "codex"
        if ($recCodexRoot -and (Test-Path -LiteralPath ([string]$recCodexRoot))) { Assert-NoReparsePointAncestors ([string]$recCodexRoot) }
        $codexSkill = Join-Path $codexHome "skills\agy-bridge"
        $configPath = Join-Path $codexHome "config.toml"
        $agentsPath = Join-Path $codexHome "AGENTS.md"

        if (Test-Path -LiteralPath $codexHome) { Assert-NoReparsePointAncestors $codexHome }
        if (Test-Path -LiteralPath $codexSkill -PathType Container) {
            $pCodexSkill = Plan-OwnedFiles $codexSkill @("SKILL.md", "agents\openai.yaml", "assets\logo.svg") @("agents", "assets") $hostFiles
        } else { $pCodexSkill = $null }

        foreach ($f in @($configPath, $agentsPath)) {
            if (Test-Path -LiteralPath $f) { Assert-NoReparsePointAncestors $f }
        }
        $sbCfg = Get-ManifestProp $sharedBlocks "codex_config"
        $sbAgents = Get-ManifestProp $sharedBlocks "codex_agents"
        if ($null -ne $sbCfg -and $sbCfg.path -and (Test-Path -LiteralPath ([string]$sbCfg.path))) { Assert-NoReparsePointAncestors ([string]$sbCfg.path) }
        if ($null -ne $sbAgents -and $sbAgents.path -and (Test-Path -LiteralPath ([string]$sbAgents.path))) { Assert-NoReparsePointAncestors ([string]$sbAgents.path) }

        if (-not (Test-DeliveredPath $recCodexRoot $codexHome)) {
            $plan.InfoMessages.Add("[Uninstall] 当前解析的 Codex 目录 ($codexHome) 与清单交付路径 ($recCodexRoot) 不一致，已保守跳过未修改。")
        } else {
            $codexBelongs = $true
            $cfgSnapshot = $null
            if (Test-Path -LiteralPath $configPath -PathType Leaf) {
                $cfgSnapshot = Read-SharedSnapshot $configPath
                $rawCfg = $cfgSnapshot.Text
                $regCmd = Get-TomlSectionActiveCommand $rawCfg $targetTomlSegs
                if (-not [string]::IsNullOrWhiteSpace($regCmd) -and -not (Test-HostMatchesInstance $regCmd $expectedExe)) {
                    $plan.InfoMessages.Add("[Uninstall] Codex config.toml 当前指向其他桥接实例 ($regCmd)，已跳过以避免影响其他安装。")
                    $codexBelongs = $false
                }
            }
            if ($codexBelongs) {
                if ($null -ne $pCodexSkill) {
                    $plan.OwnedPlans.Add($pCodexSkill)
                }

                # P0-R2-02-A1 & A2: Codex config.toml MUST prove:
                # 1) Exact delivered path equality (shared_blocks.codex_config.path == configPath)
                # 2) Section was originally created by THIS instance (created_section === true)
                # 3) Active command & exe_path match THIS instance AND exact section count == 1 (2-segment key)
                # 4) Current normalized section SHA-256 matches delivered block_sha256 (ZERO user modifications!)
                if ($null -ne $sbCfg -and $null -ne $cfgSnapshot) {
                    if (-not (Test-DeliveredPath $sbCfg.path $configPath)) {
                        $plan.InfoMessages.Add("[Uninstall] Codex config.toml 路径 ($configPath) 与本实例交付记录 ($($sbCfg.path)) 不一致，已保守保留未修改。")
                    } else {
                        if (-not (($sbCfg.created_section -is [bool]) -and $sbCfg.created_section -eq $true)) {
                            $plan.InfoMessages.Add("[Uninstall] Codex config.toml 目标配置节在安装前已存在（可能含用户自定义字段），已保守保留未删除。")
                        } elseif (-not $sbCfg.block_sha256 -or ([string]$sbCfg.block_sha256) -cnotmatch '^[0-9A-Fa-f]{64}$') {
                            $plan.InfoMessages.Add("[Uninstall] Codex config.toml 清单缺少合法的 block_sha256 内容摘要，已保守保留未删除。")
                        } elseif (-not (Test-HostMatchesInstance ([string]$sbCfg.exe_path) $expectedExe)) {
                            $plan.InfoMessages.Add("[Uninstall] Codex config.toml 交付记录 exe_path 与本实例不符，已保守保留未删除。")
                        } else {
                            $curSecNorm = Get-TomlNormalizedSectionText $rawCfg $targetTomlSegs
                            $curSecSha = if (-not [string]::IsNullOrEmpty($curSecNorm)) { Get-TextSha256 $curSecNorm } else { "" }
                            if ((Test-HostMatchesInstance $regCmd $expectedExe) -and -not [string]::IsNullOrEmpty($curSecSha) -and [string]::Equals($curSecSha, [string]$sbCfg.block_sha256, [System.StringComparison]::OrdinalIgnoreCase)) {
                                $removed = $false
                                $updated = Remove-TomlSection $rawCfg $targetTomlSegs ([ref]$removed)
                                if ($removed) {
                                    Add-SharedEdit $plan $configPath $cfgSnapshot $updated "config.toml [mcp_servers.agy_codex_bridge]"
                                }
                            } else {
                                $plan.InfoMessages.Add("[Uninstall] 检测到用户已修改 Codex config.toml 目标配置节或归属不符，已保守保留未删除。")
                            }
                        }
                    }
                } elseif (Test-Path -LiteralPath $configPath -PathType Leaf) {
                    $plan.InfoMessages.Add("[Uninstall] Codex config.toml 未由本实例交付配置节，已保留未修改。")
                }

                # P0-R2-02-A2: Codex AGENTS.md MUST satisfy: exact path match + unique match (Count == 1) + marker balance + exact block_sha256!
                if ($null -ne $sbAgents -and (Test-Path -LiteralPath $agentsPath -PathType Leaf)) {
                    if (-not (Test-DeliveredPath $sbAgents.path $agentsPath)) {
                        $plan.InfoMessages.Add("[Uninstall] Codex AGENTS.md 路径 ($agentsPath) 与本实例交付记录 ($($sbAgents.path)) 不一致，已保守保留未修改。")
                    } else {
                        $agSnapshot = Read-SharedSnapshot $agentsPath
                        $rawAg = $agSnapshot.Text
                        $startHits = [regex]::Matches($rawAg, '<!-- agy-codex-bridge:start -->').Count
                        $endHits = [regex]::Matches($rawAg, '<!-- agy-codex-bridge:end -->').Count
                        $agMatches = [regex]::Matches($rawAg, '(?s)<!-- agy-codex-bridge:start -->.*?<!-- agy-codex-bridge:end -->')
                        if ($agMatches.Count -gt 1 -or $startHits -ne $agMatches.Count -or $endHits -ne $agMatches.Count) {
                            $plan.InfoMessages.Add("[Uninstall] Codex AGENTS.md 存在多个或不对称的桥接规则标记区块，无法唯一确认归属，已保守保留原文。")
                        } elseif ($agMatches.Count -eq 1) {
                            $m = $agMatches[0]
                            $curBlkSha = Get-TextSha256 ($m.Value -replace "`r`n", "`n")
                            if ($sbAgents.block_sha256 -and ([string]$sbAgents.block_sha256) -cmatch '^[0-9A-Fa-f]{64}$' -and [string]::Equals($curBlkSha, [string]$sbAgents.block_sha256, [System.StringComparison]::OrdinalIgnoreCase)) {
                                $finalTxt = Remove-SingleVerifiedSpan $rawAg $m $sbAgents
                                Add-SharedEdit $plan $agentsPath $agSnapshot $finalTxt "Codex AGENTS.md 桥接规则块"
                            } else {
                                $plan.InfoMessages.Add("[Uninstall] 检测到用户已修改 Codex AGENTS.md 规则块，已保留未删除。")
                            }
                        }
                    }
                } elseif (Test-Path -LiteralPath $agentsPath -PathType Leaf) {
                    $plan.InfoMessages.Add("[Uninstall] Codex AGENTS.md 未由本实例交付规则块，已保留未修改。")
                }
            }
        }
    }

    if ($HostTargets -contains "DSH") {
        $dshHome = $dirs.Dsh
        $recDshRoot = Get-ManifestProp $hostRoots "dsh"
        if ($recDshRoot -and (Test-Path -LiteralPath ([string]$recDshRoot))) { Assert-NoReparsePointAncestors ([string]$recDshRoot) }
        $dshSkill = Join-Path $dshHome "skills\ai-bridge"
        $patchPath = Join-Path $dshHome "profiles\desktop\cordis.patch.yml"
        $agentsPath = Join-Path $dshHome "AGENTS.md"

        if (Test-Path -LiteralPath $dshHome) { Assert-NoReparsePointAncestors $dshHome }
        if (Test-Path -LiteralPath $dshSkill -PathType Container) {
            $pDshSkill = Plan-OwnedFiles $dshSkill @("SKILL.md") @() $hostFiles
        } else { $pDshSkill = $null }

        foreach ($f in @($patchPath, $agentsPath)) {
            if (Test-Path -LiteralPath $f) { Assert-NoReparsePointAncestors $f }
        }
        $sbPatch = Get-ManifestProp $sharedBlocks "dsh_patch"
        $sbDshAg = Get-ManifestProp $sharedBlocks "dsh_agents"
        if ($null -ne $sbPatch -and $sbPatch.path -and (Test-Path -LiteralPath ([string]$sbPatch.path))) { Assert-NoReparsePointAncestors ([string]$sbPatch.path) }
        if ($null -ne $sbDshAg -and $sbDshAg.path -and (Test-Path -LiteralPath ([string]$sbDshAg.path))) { Assert-NoReparsePointAncestors ([string]$sbDshAg.path) }

        if (-not (Test-DeliveredPath $recDshRoot $dshHome)) {
            $plan.InfoMessages.Add("[Uninstall] 当前解析的 DSH 目录 ($dshHome) 与清单交付路径 ($recDshRoot) 不一致，已保守跳过未修改。")
        } else {
            $dshBelongs = $true
            $patchSnapshot = $null
            if (Test-Path -LiteralPath $patchPath -PathType Leaf) {
                $patchSnapshot = Read-SharedSnapshot $patchPath
                $rawPatch = $patchSnapshot.Text
                $blk = [regex]::Match($rawPatch, '(?ms)-\s+id:\s*mcp-agy-codex-bridge\b.*?(?=^\s*-\s+id:|^#\s*END\s+AI-BRIDGE\s+MCP|\z)')
                if ($blk.Success) {
                    $regCmd = Parse-YamlCommandValue $blk.Value
                    if (-not [string]::IsNullOrWhiteSpace($regCmd) -and -not (Test-HostMatchesInstance $regCmd $expectedExe)) {
                        $plan.InfoMessages.Add("[Uninstall] DSH cordis.patch.yml 当前指向其他桥接实例 ($regCmd)，已跳过以避免影响其他安装。")
                        $dshBelongs = $false
                    }
                }
            }
            if ($dshBelongs) {
                if ($null -ne $pDshSkill) {
                    $plan.OwnedPlans.Add($pDshSkill)
                }

                # P0-R2-02-A2: DSH cordis.patch.yml MUST satisfy: exact path match + unique match + marker balance + exe ownership + exact block_sha256!
                if ($null -ne $sbPatch -and $null -ne $patchSnapshot) {
                    if (-not (Test-DeliveredPath $sbPatch.path $patchPath)) {
                        $plan.InfoMessages.Add("[Uninstall] DSH cordis.patch.yml 路径 ($patchPath) 与本实例交付记录 ($($sbPatch.path)) 不一致，已保守保留未修改。")
                    } else {
                        $pat = '(?ms)^# BEGIN AI-BRIDGE MCP(?: \(PAD\))?\r?\n.*?^# END AI-BRIDGE MCP(?=\r?$)'
                        $bStarts = [regex]::Matches($rawPatch, '(?m)^# BEGIN AI-BRIDGE MCP(?: \(PAD\))?\r?$').Count
                        $bEnds = [regex]::Matches($rawPatch, '(?m)^# END AI-BRIDGE MCP\r?$').Count
                        $pMatches = [regex]::Matches($rawPatch, $pat)
                        if ($pMatches.Count -gt 1 -or $bStarts -ne $pMatches.Count -or $bEnds -ne $pMatches.Count) {
                            $plan.InfoMessages.Add("[Uninstall] DSH cordis.patch.yml 存在多个或不对称的 AI-BRIDGE MCP 区块，无法唯一确认归属，已保守保留原文。")
                        } elseif ($pMatches.Count -eq 1) {
                            $pm = $pMatches[0]
                            $regCmd = Parse-YamlCommandValue $pm.Value
                            $curBlkSha = Get-TextSha256 ($pm.Value -replace "`r`n", "`n")
                            if (
                                (Test-HostMatchesInstance ([string]$sbPatch.exe_path) $expectedExe) -and
                                (Test-HostMatchesInstance $regCmd $expectedExe) -and
                                $sbPatch.block_sha256 -and ([string]$sbPatch.block_sha256) -cmatch '^[0-9A-Fa-f]{64}$' -and
                                [string]::Equals($curBlkSha, [string]$sbPatch.block_sha256, [System.StringComparison]::OrdinalIgnoreCase)
                            ) {
                                $finalTxt = Remove-SingleVerifiedSpan $rawPatch $pm
                                Add-SharedEdit $plan $patchPath $patchSnapshot $finalTxt "DSH cordis.patch.yml AI-BRIDGE MCP 区块"
                            } else {
                                $plan.InfoMessages.Add("[Uninstall] DSH cordis.patch.yml 区块已被用户修改或不属于本实例，已保留未删除。")
                            }
                        }
                    }
                } elseif (Test-Path -LiteralPath $patchPath -PathType Leaf) {
                    $plan.InfoMessages.Add("[Uninstall] DSH cordis.patch.yml 未由本实例交付区块，已保留未修改。")
                }

                # P0-R2-02-A2: DSH AGENTS.md MUST satisfy: exact path match + unique match + marker balance + exact block_sha256!
                if ($null -ne $sbDshAg -and (Test-Path -LiteralPath $agentsPath -PathType Leaf)) {
                    if (-not (Test-DeliveredPath $sbDshAg.path $agentsPath)) {
                        $plan.InfoMessages.Add("[Uninstall] DSH AGENTS.md 路径 ($agentsPath) 与本实例交付记录 ($($sbDshAg.path)) 不一致，已保守保留未修改。")
                    } else {
                        $agSnapshot = Read-SharedSnapshot $agentsPath
                        $rawAg = $agSnapshot.Text
                        $dStarts = [regex]::Matches($rawAg, '<!-- BEGIN AI-BRIDGE RULES -->').Count
                        $dEnds = [regex]::Matches($rawAg, '<!-- END AI-BRIDGE RULES -->').Count
                        $dMatches = [regex]::Matches($rawAg, '(?s)<!-- BEGIN AI-BRIDGE RULES -->.*?<!-- END AI-BRIDGE RULES -->')
                        if ($dMatches.Count -gt 1 -or $dStarts -ne $dMatches.Count -or $dEnds -ne $dMatches.Count) {
                            $plan.InfoMessages.Add("[Uninstall] DSH AGENTS.md 存在多个或不对称的 AI-BRIDGE RULES 标记区块，无法唯一确认归属，已保守保留原文。")
                        } elseif ($dMatches.Count -eq 1) {
                            $m = $dMatches[0]
                            $curBlkSha = Get-TextSha256 ($m.Value -replace "`r`n", "`n")
                            if ($sbDshAg.block_sha256 -and ([string]$sbDshAg.block_sha256) -cmatch '^[0-9A-Fa-f]{64}$' -and [string]::Equals($curBlkSha, [string]$sbDshAg.block_sha256, [System.StringComparison]::OrdinalIgnoreCase)) {
                                $finalTxt = Remove-SingleVerifiedSpan $rawAg $m
                                Add-SharedEdit $plan $agentsPath $agSnapshot $finalTxt "DSH AGENTS.md 桥接规则块"
                            } else {
                                $plan.InfoMessages.Add("[Uninstall] 检测到用户已修改 DSH AGENTS.md 规则块，已保留未删除。")
                            }
                        }
                    }
                } elseif (Test-Path -LiteralPath $agentsPath -PathType Leaf) {
                    $plan.InfoMessages.Add("[Uninstall] DSH AGENTS.md 未由本实例交付规则块，已保留未修改。")
                }
            }
        }
    }

    if ($IncludeCore) {
        $allowedRelFiles = @("bin\agy-codex-bridge.exe", "bin\bridge.cmd", "bin\settings.example.json", ".bridge-install-manifest.json")
        $manifestDeleteEntry = $null
        foreach ($rel in @($Manifest.managed_files)) {
            if ($allowedRelFiles -notcontains $rel) { continue }
            $tf = [System.IO.Path]::GetFullPath((Join-Path $InstallDir $rel))
            if (-not $tf.StartsWith($InstallDir.TrimEnd('\') + '\', [System.StringComparison]::OrdinalIgnoreCase)) { continue }
            Assert-NoReparsePointAncestors $tf
            if (-not (Test-Path -LiteralPath $tf -PathType Leaf)) { continue }
            $actSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $tf).Hash
            if ($rel -cne ".bridge-install-manifest.json") {
                $recHash = Get-ManifestProp $Manifest.managed_file_hashes $rel
                if ($null -eq $recHash) {
                    throw "安装清单 managed_file_hashes 缺少核心文件 ($rel) 的哈希记录，已中止卸载（未修改任何宿主或文件）。"
                }
                if (-not [string]::Equals($actSha, [string]$recHash, [System.StringComparison]::OrdinalIgnoreCase)) {
                    $plan.InfoMessages.Add("[Uninstall] 检测到核心文件已被用户修改，已保留未删除: $tf")
                    continue
                }
                $plan.CoreDeletes.Add([pscustomobject]@{ Path = $tf; ExpectedHash = $actSha })
            } else {
                $manifestDeleteEntry = [pscustomobject]@{ Path = $tf; ExpectedHash = $actSha }
            }
        }
        # Always delete the install manifest LAST so an interrupted core uninstall preserves ownership records!
        if ($null -ne $manifestDeleteEntry) { $plan.CoreDeletes.Add($manifestDeleteEntry) }
    }

    return $plan
}

function Get-KernelMutexState([string]$PipeName) {
    # P0-R2-02 Residual F: Distinguish "NotFound" vs "Exists" vs "Unknown" — NEVER treat empty name or unexpected exception as NotFound!
    if ([string]::IsNullOrWhiteSpace($PipeName)) { return "Unknown" }
    $mtx = $null
    try {
        if ([System.Threading.Mutex]::TryOpenExisting("Local\$PipeName", [ref]$mtx)) {
            if ($null -ne $mtx) { $mtx.Dispose() }
            return "Exists"
        }
        return "NotFound"
    } catch [System.UnauthorizedAccessException] {
        return "Exists"
    } catch {
        return "Unknown"
    }
}

function Get-ProcessRunningState([int]$ProcessId) {
    if ($ProcessId -le 0) { return "Unknown" }
    $proc = $null
    try {
        $proc = [System.Diagnostics.Process]::GetProcessById($ProcessId)
        if ($proc.HasExited) { return "Exited" }
        return "Running"
    } catch [System.ArgumentException] {
        return "Exited"
    } catch {
        return "Unknown"
    } finally {
        if ($null -ne $proc) { $proc.Dispose() }
    }
}

function Assert-ServiceIdleAndStop($Manifest) {
    $expectedExe = [System.IO.Path]::GetFullPath([string]$Manifest.exe_path)
    $prevNoAuto = $env:BRIDGE_NO_AUTOSTART
    $prevEap = $ErrorActionPreference
    $env:BRIDGE_NO_AUTOSTART = "1"
    $ErrorActionPreference = "Continue"
    try {
        $pipeName = Get-VerifiedPipeName $expectedExe $Manifest

        $healthRaw = (& $expectedExe system --action health 2>&1) -join "`n"
        $healthCode = $LASTEXITCODE
        if ($healthCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($healthRaw)) {
            $hObj = $null
            try { $hObj = $healthRaw | ConvertFrom-Json } catch {}
            if ($null -eq $hObj) {
                throw "无法解析运行中服务的状态响应，已中止卸载（未修改任何宿主或文件）: $healthRaw"
            }
            if ([string]::IsNullOrWhiteSpace([string]$hObj.executable) -or -not (Test-PathEqual ([string]$hObj.executable) $expectedExe)) {
                throw "检测到当前运行中的桥接服务属于其他安装实例或缺少 executable ($($hObj.executable))，与待卸载目标 ($expectedExe) 不符 (INSTANCE_EXE_MISMATCH)，已中止卸载。"
            }
            if ([string]::IsNullOrWhiteSpace([string]$hObj.base_dir) -or -not (Test-PathEqual ([string]$hObj.base_dir) ([string]$Manifest.base_dir))) {
                throw "检测到运行中服务的 base_dir ($($hObj.base_dir)) 与安装清单 ($($Manifest.base_dir)) 不符 (BASE_DIR_MISMATCH)，已中止卸载。"
            }
            if ([int]$hObj.active -gt 0 -or [int]$hObj.authorized_projects -gt 0) {
                throw "当前仍有正在执行的桥接任务或已授权项目 (ACTIVE_TASKS: active=$($hObj.active), authorized_projects=$($hObj.authorized_projects))，已中止卸载（未修改任何宿主或文件）。"
            }
            $svcPid = 0
            if ($null -eq $hObj.pid -or -not [int]::TryParse([string]$hObj.pid, [ref]$svcPid) -or $svcPid -le 0) {
                throw "运行中服务返回的 PID 无效 ($($hObj.pid))，无法核验进程退出，已中止卸载。"
            }
            $stopOut = (& $expectedExe stop-service --strict-instance 2>&1) -join "`n"
            $stopCode = $LASTEXITCODE
            if ($stopOut -match 'ACTIVE_TASKS') {
                throw "当前仍有正在执行的桥接任务 (ACTIVE_TASKS)，已中止卸载（未修改任何宿主或文件）。"
            }
            if ($stopOut -match 'BASE_DIR_MISMATCH|INSTANCE_EXE_MISMATCH') {
                throw "检测到运行中的守护进程与待卸载实例不匹配，已中止卸载: $stopOut"
            }
            if ($stopCode -ne 0) {
                throw "无法安全停止桥接服务 (exit=$stopCode): $stopOut。已中止卸载（未修改任何宿主或文件）。"
            }
            # P0-R2-02 Residual F: Deterministically wait (up to 12s) until PID is strictly Exited AND kernel mutex is strictly NotFound!
            $exited = $false
            $lastProcState = "Unknown"
            $lastMtxState = "Unknown"
            for ($w = 0; $w -lt 120; $w++) {
                $lastProcState = Get-ProcessRunningState $svcPid
                $lastMtxState = Get-KernelMutexState $pipeName
                if ($lastProcState -ceq "Exited" -and $lastMtxState -ceq "NotFound") { $exited = $true; break }
                Start-Sleep -Milliseconds 100
            }
            if (-not $exited) {
                throw "已发送停止指令，但目标桥接守护进程 (PID=$svcPid, state=$lastProcState) 或实例互斥量 (Local\$pipeName, state=$lastMtxState) 在 12 秒内未确认退出，已中止卸载（未修改任何宿主或文件）。"
            }
        } else {
            $errObj = $null
            try { $errObj = $healthRaw | ConvertFrom-Json } catch {}
            $errCode = if ($null -ne $errObj -and $errObj.PSObject.Properties['error_code']) { [string]$errObj.error_code } else { "" }
            if ($errCode -cne "BRIDGE_SERVICE_UNREACHABLE") {
                throw "无法确认桥接服务未运行 (exit=$healthCode, error_code=$errCode): $healthRaw。为防止在服务繁忙/超时或跨实例状态下误删文件，已中止卸载（未修改任何宿主或文件）。"
            }
            # Double-check Windows kernel mutex: ONLY proceed when state is strictly "NotFound"!
            $mtxState = Get-KernelMutexState $pipeName
            if ($mtxState -cne "NotFound") {
                throw "管道连接超时 (BRIDGE_SERVICE_UNREACHABLE)，但实例内核互斥量 Local\$pipeName 状态为 $mtxState（存在占用或无法确认），已中止卸载（未修改任何宿主或文件）。"
            }
        }
    } finally {
        $ErrorActionPreference = $prevEap
        if ($null -eq $prevNoAuto) { Remove-Item Env:BRIDGE_NO_AUTOSTART -ErrorAction SilentlyContinue }
        else { $env:BRIDGE_NO_AUTOSTART = $prevNoAuto }
    }
}

function Unregister-HostFromManifest($Manifest, $Plan) {
    # P0-R2-02 Residual B: After single-host uninstall, unregister removed/targeted host entries so stale records never linger!
    $manifestPath = Join-Path $InstallDir ".bridge-install-manifest.json"
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { return }
    Assert-NoReparsePointAncestors $manifestPath

    $removeFileSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($rf in $Plan.UnregisterHostFiles) { [void]$removeFileSet.Add([System.IO.Path]::GetFullPath($rf)) }
    $removeSharedSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($rk in $Plan.UnregisterSharedKeys) { [void]$removeSharedSet.Add($rk) }
    $removeRootSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($rr in $Plan.UnregisterHostRoots) { [void]$removeRootSet.Add($rr) }

    $newHostFiles = [ordered]@{}
    if ($Manifest.PSObject.Properties['host_files'] -and $null -ne $Manifest.host_files) {
        foreach ($prop in $Manifest.host_files.PSObject.Properties) {
            if (-not $removeFileSet.Contains([System.IO.Path]::GetFullPath($prop.Name))) {
                $newHostFiles[$prop.Name] = $prop.Value
            }
        }
    }
    $newSharedBlocks = [ordered]@{}
    if ($Manifest.PSObject.Properties['shared_blocks'] -and $null -ne $Manifest.shared_blocks) {
        foreach ($prop in $Manifest.shared_blocks.PSObject.Properties) {
            if (-not $removeSharedSet.Contains($prop.Name)) {
                $newSharedBlocks[$prop.Name] = $prop.Value
            }
        }
    }
    $newHostRoots = [ordered]@{}
    if ($Manifest.PSObject.Properties['host_roots'] -and $null -ne $Manifest.host_roots) {
        foreach ($prop in $Manifest.host_roots.PSObject.Properties) {
            if (-not $removeRootSet.Contains($prop.Name)) {
                $newHostRoots[$prop.Name] = $prop.Value
            }
        }
    }

    $updated = [ordered]@{}
    foreach ($prop in $Manifest.PSObject.Properties) {
        if ($prop.Name -ceq "host_files") { $updated["host_files"] = $newHostFiles }
        elseif ($prop.Name -ceq "shared_blocks") { $updated["shared_blocks"] = $newSharedBlocks }
        elseif ($prop.Name -ceq "host_roots") { $updated["host_roots"] = $newHostRoots }
        else { $updated[$prop.Name] = $prop.Value }
    }
    Write-AtomicUtf8NoBom $manifestPath ($updated | ConvertTo-Json -Depth 8)
}

function Execute-UninstallPlan($Plan, [bool]$IncludeCore, $Manifest) {
    # Phase 4a (P0-R2-02 Residual C): Re-verify EVERY planned shared edit, owned file, and core file digest
    # AFTER stop-service wait and BEFORE modifying or deleting ANY single byte!
    foreach ($se in $Plan.SharedEdits) {
        Assert-NoReparsePointAncestors $se.Path
        Assert-NoReparsePointAncestors $se.Backup
        if (Test-Path -LiteralPath $se.Backup) {
            throw "执行前复核失败：备份路径已被占用 ($($se.Backup))，已中止卸载（未修改任何文件）。"
        }
        if (-not (Test-Path -LiteralPath $se.Path -PathType Leaf)) {
            throw "执行前复核失败：共享配置文件在停服期间消失 ($($se.Path))，已中止卸载（未修改任何文件）。"
        }
        $curSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $se.Path).Hash
        if (-not [string]::Equals($curSha, [string]$se.PreHash, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "执行前复核失败：共享配置文件在预检/停服期间被修改 ($($se.Path))，为防止覆盖用户新内容已中止卸载（未修改任何文件）。"
        }
    }
    foreach ($op in $Plan.OwnedPlans) {
        foreach ($de in $op.DeleteEntries) {
            Assert-NoReparsePointAncestors $de.Path
            if (-not (Test-Path -LiteralPath $de.Path -PathType Leaf)) {
                throw "执行前复核失败：受管宿主文件在预检后消失 ($($de.Path))，已中止卸载。"
            }
            $curSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $de.Path).Hash
            if (-not [string]::Equals($curSha, [string]$de.ExpectedHash, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "执行前复核失败：受管宿主文件在预检后发生变化 ($($de.Path))，为防止误删已中止卸载。"
            }
        }
    }
    if ($IncludeCore) {
        foreach ($ce in $Plan.CoreDeletes) {
            Assert-NoReparsePointAncestors $ce.Path
            if (-not (Test-Path -LiteralPath $ce.Path -PathType Leaf)) {
                throw "执行前复核失败：受管核心文件在预检后消失 ($($ce.Path))，已中止卸载。"
            }
            $curSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $ce.Path).Hash
            if (-not [string]::Equals($curSha, [string]$ce.ExpectedHash, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "执行前复核失败：受管核心文件在预检后发生变化 ($($ce.Path))，为防止误删已中止卸载。"
            }
        }
    }

    # Phase 4b: Commit shared edits FIRST (non-clobbering backup + atomic write), then owned files, then core files (manifest last)
    foreach ($msg in $Plan.InfoMessages) { Write-Host $msg }

    foreach ($se in $Plan.SharedEdits) {
        [System.IO.File]::Copy($se.Path, $se.Backup, $false)
        if ((Get-FileHash -Algorithm SHA256 -LiteralPath $se.Backup).Hash -cne $se.PreHash) {
            throw "SHARED_BACKUP_CHANGED $($se.Path)"
        }
    }
    # No shared write may precede completion of the entire non-overwriting backup set.
    foreach ($se in $Plan.SharedEdits) {
        if ((Get-FileHash -Algorithm SHA256 -LiteralPath $se.Path).Hash -cne $se.PreHash) {
            throw "SHARED_SOURCE_CHANGED $($se.Path)"
        }
    }
    foreach ($se in $Plan.SharedEdits) {
        if ([string]::IsNullOrEmpty($se.NewContent)) {
            Remove-Item -Force -LiteralPath $se.Path
        } else {
            Write-AtomicUtf8NoBom $se.Path $se.NewContent
        }
        Write-Host "[Uninstall] 已无损移除本实例交付区块: $($se.Label)"
    }

    foreach ($op in $Plan.OwnedPlans) {
        foreach ($note in $op.PreservedNotes) { Write-Host $note }
        $removedAny = $false
        foreach ($de in $op.DeleteEntries) {
            if (Test-Path -LiteralPath $de.Path -PathType Leaf) {
                Remove-Item -Force -LiteralPath $de.Path -ErrorAction Stop
                $removedAny = $true
            }
        }
        foreach ($sd in $op.SubDirs) {
            $subFull = [System.IO.Path]::GetFullPath((Join-Path $op.BaseDir $sd))
            if (Test-Path -LiteralPath $subFull -PathType Container) {
                Remove-DirIfEmpty $subFull
            }
        }
        Remove-DirIfEmpty $op.BaseDir
        if ($removedAny) { Write-Host "[Uninstall] 已移除已验证的受管文件（已保留非托管、无记录及用户修改文件）: $($op.BaseDir)" }
    }

    if ($IncludeCore) {
        foreach ($ce in $Plan.CoreDeletes) {
            if (Test-Path -LiteralPath $ce.Path -PathType Leaf) {
                try {
                    Remove-Item -Force -LiteralPath $ce.Path -ErrorAction Stop
                } catch {
                    throw "无法删除受管文件 $($ce.Path)（可能仍被本实例客户端占用）。请关闭引用该路径的客户端后重试。"
                }
            }
        }
        Remove-DirIfEmpty (Join-Path $InstallDir "bin")
        Remove-DirIfEmpty $InstallDir
        if (-not (Test-Path -LiteralPath $InstallDir -PathType Container)) {
            Write-Host "[Uninstall] 已移除空安装目录: $InstallDir"
        } else {
            Write-Host "[Uninstall] 已移除本工具受管文件，并完整保留了目录中其余用户文件: $InstallDir"
        }
        Write-Host "[Note] 若需清理历史任务与项目状态库，请手动检查: %LOCALAPPDATA%\AgyCodexBridge\v3"
    } else {
        Unregister-HostFromManifest $Manifest $Plan
    }
}

switch ($Target) {
    "All" {
        $manifest = Assert-CoreManifestReadOnly $true
        $plan = Build-GlobalUninstallPlan $manifest @("Antigravity", "Codex", "DSH") $true
        Assert-ServiceIdleAndStop $manifest
        Execute-UninstallPlan $plan $true $manifest
    }
    "Core" {
        $manifest = Assert-CoreManifestReadOnly $true
        $plan = Build-GlobalUninstallPlan $manifest @() $true
        Assert-ServiceIdleAndStop $manifest
        Execute-UninstallPlan $plan $true $manifest
    }
    "Antigravity" {
        $manifest = Assert-CoreManifestReadOnly $false
        $plan = Build-GlobalUninstallPlan $manifest @("Antigravity") $false
        Execute-UninstallPlan $plan $false $manifest
    }
    "Codex" {
        $manifest = Assert-CoreManifestReadOnly $false
        $plan = Build-GlobalUninstallPlan $manifest @("Codex") $false
        Execute-UninstallPlan $plan $false $manifest
    }
    "DSH" {
        $manifest = Assert-CoreManifestReadOnly $false
        $plan = Build-GlobalUninstallPlan $manifest @("DSH") $false
        Execute-UninstallPlan $plan $false $manifest
    }
}

Write-Host "[Done] 卸载完成。"
