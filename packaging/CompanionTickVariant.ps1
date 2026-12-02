<#
.SYNOPSIS
    Read a companion's tick variant from the repository layout, for the catalog generator and its verifier.

.DESCRIPTION
    N-shipped-shimeji-tick-01. A catalog companion may carry a tick variant beside its classic file: every app before
    the variant reader installs Companions\<id>\animations.xml as it always has (it ignores the entry's "tick" key), and
    an app at or above the variant's floor installs the variant instead. The layout:

        Companions\<id>\animations.xml          the classic file, unchanged
        Companions\<id>\tick\variant.json       { "minHostVersion": "1.13.0" }
        Companions\<id>\tick\<file>.xml         one pack member document each

    Each member's pack id, member key and role are read from the document's OWN header (<pack id member role>), never
    inferred from its file name, because the app holds every downloaded member to exactly what its header declares.
    The file name is only an address: a safe id (the host's SecureDownload.IsSafeId pattern) plus ".xml", which the
    placement script derives from the member key with Companion Studio's slug rule.

    Shared by New-ContentCatalog.ps1 (which emits the variant) and Test-ContentCatalogIntegrity.ps1 (which checks the
    catalog's variant against this layout), so the generator and its verifier cannot read the layout two ways.
    5.1-compatible, because the verifier runs under powershell.exe and pwsh.
#>

# The host's safe-id pattern (src\dotNet\SecureDownload.cs SafeIdPattern), for a member's file name stem.
$CompanionTickFileStemPattern = '^[a-z0-9](?:[a-z0-9._-]{0,62}[a-z0-9])?$'
# A variant floor as the host's parser reads it (CatalogTickInstall.TryParseFloor): 1 to 4 dot-separated numbers.
$CompanionTickFloorPattern = '^[0-9]+(\.[0-9]+){0,3}$'

# The <pack> facts of one member document's header, read with an XmlReader that stops at </header> (the documents are
# megabytes of base64 sheet after it). Throws when the document declares no pack.
#
# ONE Read per step and nothing else that moves the cursor: a ReadElementContentAsString inside this loop (the first
# version read <features> that way) leaves the reader on the NEXT node, which the loop's own Read then skips, so a <pack>
# written straight after </features> with no whitespace between was never seen (Codex's review, 2026-11-25). The header's
# elements may come in any order (src/Resources/animations.xsd), so compact and indented headers must read alike;
# Test-ContentCatalogIntegrity.ps1 checks both on every run.
function Read-CompanionTickHeader([string]$Path) {
    $settings = New-Object System.Xml.XmlReaderSettings
    $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $settings.IgnoreComments = $true
    $reader = [System.Xml.XmlReader]::Create($Path, $settings)
    try {
        $headerDepth = -1
        $facts = $null
        while ($reader.Read()) {
            if ($reader.NodeType -eq [System.Xml.XmlNodeType]::EndElement -and $reader.LocalName -eq 'header') { break }
            if ($reader.NodeType -ne [System.Xml.XmlNodeType]::Element) { continue }
            if ($reader.LocalName -eq 'header' -and $headerDepth -lt 0) { $headerDepth = $reader.Depth; continue }
            if ($headerDepth -lt 0 -or $reader.Depth -ne $headerDepth + 1) { continue }
            if ($reader.LocalName -eq 'pack') {
                $facts = [pscustomobject]@{
                    PackId = [string]$reader.GetAttribute('id')
                    Member = [string]$reader.GetAttribute('member')
                    Role   = [string]$reader.GetAttribute('role')
                }
            }
        }
    }
    finally { $reader.Dispose() }
    if ($null -eq $facts -or [string]::IsNullOrEmpty($facts.PackId) -or [string]::IsNullOrEmpty($facts.Member)) {
        throw "$Path declares no pack (header/pack with an id and a member), so it cannot be a tick variant member."
    }
    return $facts
}

<#
    The tick variant laid out under one companion folder, or $null when it has no tick folder. Throws, naming the
    folder and the rule, for a layout the catalog must not describe: no variant.json or an unreadable floor, no member
    document, a file that is neither, a file name that is not a safe id, a document with no pack, members of two packs,
    a member key used twice, or not exactly one main member. Members come main first, then by member key (ordinal), the
    order the generator writes them in.
#>
function Get-CompanionTickLayout([string]$CompanionDirectory) {
    $tickDirectory = Join-Path $CompanionDirectory 'tick'
    if (-not (Test-Path -LiteralPath $tickDirectory -PathType Container)) { return $null }
    $id = Split-Path -Leaf $CompanionDirectory
    $variantJson = Join-Path $tickDirectory 'variant.json'
    if (-not (Test-Path -LiteralPath $variantJson -PathType Leaf)) {
        throw "Companions\$id\tick has no variant.json, so its floor (the app version that may install it) is unknown."
    }
    $declared = Get-Content -LiteralPath $variantJson -Raw -Encoding UTF8 | ConvertFrom-Json
    $floor = ''
    if ($declared.PSObject.Properties['minHostVersion']) { $floor = [string]$declared.minHostVersion }
    if ($floor -notmatch $CompanionTickFloorPattern) {
        throw "Companions\$id\tick\variant.json minHostVersion '$floor' is not 1 to 4 dot-separated numbers; the app refuses such a variant."
    }
    $members = New-Object System.Collections.Generic.List[object]
    foreach ($file in @(Get-ChildItem -LiteralPath $tickDirectory -File | Sort-Object Name)) {
        if ($file.Name -ceq 'variant.json') { continue }
        if ($file.Extension -cne '.xml') {
            throw "Companions\$id\tick\$($file.Name) is neither a member document (.xml) nor variant.json; nothing would offer it."
        }
        if ($file.BaseName -notmatch $CompanionTickFileStemPattern) {
            throw "Companions\$id\tick\$($file.Name): the file name is not a safe id, so the app would refuse its address."
        }
        $facts = Read-CompanionTickHeader $file.FullName
        $members.Add([pscustomobject]@{
            File     = $file.Name
            Path     = $file.FullName
            PackId   = $facts.PackId
            Member   = $facts.Member
            Role     = $facts.Role
        })
    }
    if ($members.Count -lt 1) { throw "Companions\$id\tick holds no member document." }
    $packIds = @($members | ForEach-Object { $_.PackId } | Sort-Object -Unique)
    if ($packIds.Count -ne 1) { throw "Companions\$id\tick holds members of $($packIds.Count) packs ($($packIds -join ', ')); a variant is one pack." }
    # ORDINAL, as the app compares member keys: a PowerShell hashtable ignores case, and would call "Egg" and "egg" one
    # key where the app holds two.
    $keys = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([StringComparer]::Ordinal)
    foreach ($m in $members) {
        if ($keys.ContainsKey($m.Member)) { throw "Companions\$id\tick: member key '$($m.Member)' is declared by both $($keys[$m.Member]) and $($m.File)." }
        $keys[$m.Member] = $m.File
    }
    $mains = @($members | Where-Object { $_.Role -ceq 'main' })
    if ($mains.Count -ne 1) { throw "Companions\$id\tick has $($mains.Count) main members; a pack has exactly one." }
    # Ordinal order, not Sort-Object's culture order, so the catalog writes the same bytes on every machine.
    $others = New-Object System.Collections.Generic.List[object]
    foreach ($m in $members) { if ($m.Role -cne 'main') { $others.Add($m) } }
    $others.Sort([Comparison[object]] { param($a, $b) [string]::CompareOrdinal($a.Member, $b.Member) })
    $ordered = @($mains) + @($others.ToArray())
    return [pscustomobject]@{
        Id      = $id
        Floor   = $floor
        PackId  = $packIds[0]
        Main    = $mains[0].Member
        Members = $ordered
    }
}
