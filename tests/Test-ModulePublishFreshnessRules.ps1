#requires -Version 5
<#
.SYNOPSIS
    Synthetic-fixture controls for the 2026-11-10 rules in packaging\Test-ModulePublishFreshness.ps1 and
    packaging\EmbeddedPortablePdb.ps1.

.DESCRIPTION
    Three rules, each fed the input it exists to refuse beside a healthy baseline:
      G1  an agentbroker.zip at 1.10.4 or later (compared as a version, not as text), or one whose bytes are not
          the exact legacy blob, must carry exactly one well-formed source-content and parent-commit stamp, each
          inside a well-formed attribute blob, in AgentBroker.dll and in worker/AgentBroker.Worker.dll, equal
          across both, and no +<hex> version suffix; the bytes judged are HEAD's committed blob.
      G2  the STALE remedy sends agentbroker to the bound provenance route and keeps every other module's
          text byte for byte.
      G3  every module zip's embedded PDBs are judged for SourceLink and absolute document names, as counts
          only (an embedded PDB that reads as zero documents is refused, and build paths are summed, not
          counted by line); a zip whose name and exact SHA-256 match a legacy baseline is LEGACY_PRESERVED,
          which exempts the SourceLink refusal and nothing else; the success line counts a zip clean only when
          an embedded PDB in it was judged, and says when no legacy witness is left.
      G4, G5  the actual main-body decisions add their sentences to the run's one verdict list and the
          script's last statement throws that list once (N-bd-w14-review-06): each refusal is run through
          its actual decision and then that final throw, and a throw restored early, a cleared list or a
          removed final throw fails the wiring.

    tests\run-gate.ps1 and .github\workflows\build.yml run this file beside the freshness check. Once every
    LEGACY_PRESERVED zip is republished it is the SourceLink reader's only control.

    Every fixture is built from scratch in memory -- a minimal PE image, a minimal portable PDB, attribute
    blobs, ZIPs -- with synthetic names. No real ZIP, payload or build output is read, and no line printed
    here names a path. The functions under test come from the packaging scripts themselves: the library is
    dot-sourced and the freshness script's helpers are extracted by AST (the Test-ModulePublishCommit.ps1
    form), so a mutation in either file is exactly what a run judges. Both files' SHA-256 are printed first,
    as the witness that the run loaded the bytes under test. G1_COMMITTED_* create one throwaway git
    repository under TEMP and remove it.

    Windows PowerShell 5.1 and PowerShell 7. One PASS line per check and a SUMMARY. The first failure throws
    'FRESHNESS_RULES_<case>: <description>', with ' -- threw: <message>' when the code under test threw
    instead of answering, so every failure names its case. Fixture IO and cleanup failures report a fixed
    code and the exception's type only: the fixture sits under TEMP, inside the user profile on Windows, and
    an IO message names its path.
#>
[CmdletBinding()]
param([string]$RepoRoot)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
# Windows PowerShell 5.1 has not populated PSScriptRoot during parameter defaults.
if (-not $PSBoundParameters.ContainsKey('RepoRoot')) { $RepoRoot = Split-Path -Parent $PSScriptRoot }
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$freshnessPath = Join-Path $RepoRoot 'packaging\Test-ModulePublishFreshness.ps1'
$libraryPath = Join-Path $RepoRoot 'packaging\EmbeddedPortablePdb.ps1'
# Fixed messages: a missing file or a parse error raised by PowerShell itself would name the full path.
foreach ($sourcePath in @($freshnessPath, $libraryPath)) {
    if (-not [IO.File]::Exists($sourcePath)) {
        throw ('FRESHNESS_RULES_SOURCE: packaging\' + [IO.Path]::GetFileName($sourcePath) + ' is missing under -RepoRoot.')
    }
}
$tokens = $null
$parseErrors = $null
[void][Management.Automation.Language.Parser]::ParseFile($libraryPath, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count -ne 0) { throw 'FRESHNESS_RULES_SOURCE: packaging\EmbeddedPortablePdb.ps1 does not parse.' }
. $libraryPath
$tokens = $null
$parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($freshnessPath, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count -ne 0) { throw 'FRESHNESS_RULES_SOURCE: packaging\Test-ModulePublishFreshness.ps1 does not parse.' }
$extracted = @('Read-ZipEntryBytes', 'Get-Sha256Hex', 'Invoke-GitBytes', 'Read-CommittedBlobBytes',
               'Find-AgentBrokerStampValues', 'Get-GitSuffixVersionBlobCount', 'Get-AgentBrokerStampFacts',
               'Test-AgentBrokerPayloadStamps', 'Test-AgentBrokerStampRequired', 'Get-AgentBrokerBoundRouteText',
               'Get-StalePayloadRemedy', 'Get-LegacyModuleZipBaselines', 'Test-LegacyModuleZip',
               'Test-AgentBrokerPayloadExempt', 'Get-ModuleZipPrivacyVerdict', 'Get-SourceLinkTallyLine',
               'Select-BuildIdentityFindings')
foreach ($functionName in $extracted) {
    $definitions = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $functionName }, $true))
    if ($definitions.Count -ne 1) {
        throw "FRESHNESS_RULES_SOURCE: expected exactly one function $functionName in the freshness script, found $($definitions.Count)."
    }
    . ([scriptblock]::Create($definitions[0].Extent.Text))
}
Write-Host ('LOADED packaging/Test-ModulePublishFreshness.ps1 sha256 ' + (Get-Sha256Hex ([IO.File]::ReadAllBytes($freshnessPath))))
Write-Host ('LOADED packaging/EmbeddedPortablePdb.ps1 sha256 ' + (Get-Sha256Hex ([IO.File]::ReadAllBytes($libraryPath))))

$script:checks = 0
# One check: $Check's LAST output must be $true. Its own variables stay inside it.
function Invoke-Case([string]$Case, [string]$Description, [scriptblock]$Check) {
    $ok = $false
    try { $ok = [bool](@(& $Check) | Select-Object -Last 1) }
    catch { throw ('FRESHNESS_RULES_' + $Case + ': ' + $Description + ' -- threw: ' + $_.Exception.Message) }
    if (-not $ok) { throw ('FRESHNESS_RULES_' + $Case + ': ' + $Description) }
    $script:checks++
    Write-Host ('PASS ' + $Case + ' -- ' + $Description)
}
function Get-ThrownMessage([scriptblock]$Action) {
    try { $null = & $Action }
    catch { return $_.Exception.Message }
    return $null
}
# A failed IO call names the path it failed on, and the fixture repository sits under TEMP, which on Windows is
# inside the user profile. Fixture IO therefore reports a fixed code, the step and the innermost exception's
# TYPE, never its message.
function Get-InnermostExceptionTypeName($ErrorRecord) {
    $exception = $ErrorRecord.Exception
    while ($null -ne $exception.InnerException) { $exception = $exception.InnerException }
    return $exception.GetType().Name
}
function Invoke-FixtureIo([string]$Step, [scriptblock]$Action) {
    try { $null = & $Action }
    catch { throw ('FRESHNESS_RULES_FIXTURE_IO: ' + $Step + ' failed (' + (Get-InnermostExceptionTypeName $_) + ').') }
}

# A Windows sharing violation (HRESULT 0x80070020) was observed during synthetic Git cleanup.
# Retry only that error, with up to ten seconds of waits. Recheck the exact owned root and its links each time.
# Authorization and other errors refuse immediately; final absence remains required. Never print a path.
function Remove-FixtureRepository([string]$Path, [string]$Parent) {
    $firstHResult = $null
    $maxAttempts = 21
    for ($attempt = 1; $attempt -le $maxAttempts; $attempt++) {
        $resolved = [IO.Path]::GetFullPath($Path)
        if ([IO.Path]::GetDirectoryName($resolved) -cne $Parent -or
            [IO.Path]::GetFileName($resolved) -cnotmatch '^dac-freshness-rules-[0-9a-f]{32}\z') {
            throw 'FRESHNESS_RULES_CLEANUP: synthetic repository scope mismatch.'
        }
        $fixturePresent = $false
        $fixtureLinks = 0
        try {
            $fixturePresent = Test-Path -LiteralPath $resolved
            if ($fixturePresent) {
                foreach ($root in @($Parent, $resolved)) {
                    if (((Get-Item -LiteralPath $root -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { $fixtureLinks++ }
                }
                $fixtureLinks += @(Get-ChildItem -LiteralPath $resolved -Force -Recurse | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count
            }
        }
        catch { throw ('FRESHNESS_RULES_CLEANUP: inspecting the synthetic repository failed (' + (Get-InnermostExceptionTypeName $_) + ').') }
        if ($fixtureLinks -ne 0) { throw 'FRESHNESS_RULES_CLEANUP: refused to remove a tree holding a link.' }
        if (-not $fixturePresent) { return }
        try { Remove-Item -LiteralPath $resolved -Recurse -Force }
        catch {
            $exception = $_.Exception
            while ($null -ne $exception.InnerException) { $exception = $exception.InnerException }
            if ($exception -isnot [IO.IOException] -or $exception.HResult -ne -2147024864) {
                throw ('FRESHNESS_RULES_CLEANUP: remove failed (' + $exception.GetType().Name + '; HRESULT ' + $exception.HResult + ').')
            }
            if ($null -eq $firstHResult) { $firstHResult = $exception.HResult }
            if ($attempt -eq $maxAttempts) {
                throw ('FRESHNESS_RULES_CLEANUP: remove failed (IOException; first HRESULT ' + $firstHResult +
                       '; last HRESULT ' + $exception.HResult + '; attempts ' + $maxAttempts + ').')
            }
            Start-Sleep -Milliseconds 500
            continue
        }
        if (Test-Path -LiteralPath $resolved) { throw 'FRESHNESS_RULES_CLEANUP: the synthetic repository remains.' }
        return
    }
}

# A real sharing violation on one file. Release it only after six completed waits:
# a scheduling delay cannot turn the original five waits into a passing control.
Invoke-Case 'CLEANUP_LONG_SHARE' 'removes an owned fixture after a sharing violation lasts beyond the original retry budget' {
    $parent = Join-Path ([IO.Path]::GetFullPath([IO.Path]::GetTempPath())) ('dac-cleanup-witness-' + [guid]::NewGuid().ToString('N'))
    $fixture = Join-Path $parent ('dac-freshness-rules-' + [guid]::NewGuid().ToString('N'))
    $sibling = Join-Path $parent 'untouched'
    $state = @{ ParentOwned = $false; Held = $null; WaitedMs = 0; Entries = @() }
    $completed = $false
    function Start-Sleep([int]$Milliseconds) {
        Microsoft.PowerShell.Utility\Start-Sleep -Milliseconds $Milliseconds
        $state.WaitedMs += $Milliseconds
        if ($state.WaitedMs -ge 3000 -and $null -ne $state.Held) {
            $state.Held.Dispose()
            $state.Held = $null
        }
    }
    try {
        Invoke-FixtureIo 'create the locked cleanup witness' {
            $null = New-Item -Path $parent -ItemType Directory
            $state.ParentOwned = $true
            $null = [IO.Directory]::CreateDirectory($fixture)
            $null = [IO.Directory]::CreateDirectory($sibling)
            $state.Held = [IO.File]::Open((Join-Path $fixture 'held'), 'CreateNew', 'Write', 'None')
        }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        Remove-FixtureRepository -Path $fixture -Parent $parent
        $clock.Stop()
        Invoke-FixtureIo 'list the cleanup witness parent' { $state.Entries = [IO.Directory]::GetFileSystemEntries($parent) }
        $passed = $state.WaitedMs -ge 3000 -and $clock.ElapsedMilliseconds -gt 2500 -and
            $state.Entries.Count -eq 1 -and $state.Entries[0] -ceq $sibling -and [IO.Directory]::Exists($sibling)
        $completed = $true
        $passed
    }
    finally {
        try {
            if ($null -ne $state.Held) { $state.Held.Dispose() }
            if ($state.ParentOwned) {
                # A failed case may leave its fixture. Use the same scope and reparse checks for recovery.
                if ([IO.Directory]::Exists($fixture)) { Remove-FixtureRepository -Path $fixture -Parent $parent }
                Invoke-FixtureIo 'remove the empty cleanup witness parent' {
                    if ([IO.Directory]::Exists($sibling)) { [IO.Directory]::Delete($sibling, $false) }
                    [IO.Directory]::Delete($parent, $false)
                }
            }
        } catch {
            if ($completed) { throw }
            Write-Warning -WarningAction Continue ('FRESHNESS_RULES_CLEANUP: witness teardown also failed (' + (Get-InnermostExceptionTypeName $_) + ').')
        }
    }
}

# ---- byte builders ----
$latin1 = [Text.Encoding]::GetEncoding(28591)
$utf8 = New-Object Text.UTF8Encoding($false)

function Join-Bytes {
    $all = New-Object 'Collections.Generic.List[byte]'
    foreach ($part in $args) { if ($null -ne $part) { $all.AddRange([byte[]]$part) } }
    return ,$all.ToArray()
}

# ECMA-335 compressed unsigned integer: blob lengths, SerString lengths, document-name part indices.
function ConvertTo-CompressedUInt([int]$Value) {
    if ($Value -lt 0x80) { return ,([byte[]]@($Value)) }
    if ($Value -lt 0x4000) { return ,([byte[]]@((0x80 -bor ($Value -shr 8)), ($Value -band 0xFF))) }
    throw 'fixture value too large for this builder'
}

function Write-UInt16([byte[]]$Buffer, [int]$At, [int]$Value) {
    [Array]::Copy([BitConverter]::GetBytes([uint16]$Value), 0, $Buffer, $At, 2)
}
function Write-UInt32([byte[]]$Buffer, [int]$At, [long]$Value) {
    [Array]::Copy([BitConverter]::GetBytes([uint32]$Value), 0, $Buffer, $At, 4)
}

function Complete-Alignment([byte[]]$Bytes) {
    $aligned = New-Object byte[] ([int]([Math]::Ceiling($Bytes.Length / 4.0) * 4))
    [Array]::Copy($Bytes, $aligned, $Bytes.Length)
    return ,$aligned
}

# A custom-attribute value as the compiler stores it in #Blob: compressed blob length, prolog 01 00, one
# SerString per fixed argument, NumNamed 00 00.
function New-AttributeBlob([string[]]$Arguments) {
    $body = New-Object 'Collections.Generic.List[byte]'
    $body.AddRange([byte[]]@(1, 0))
    foreach ($argument in $Arguments) {
        $text = $utf8.GetBytes($argument)
        $body.AddRange((ConvertTo-CompressedUInt $text.Length))
        $body.AddRange($text)
    }
    $body.AddRange([byte[]]@(0, 0))
    return ,(Join-Bytes (ConvertTo-CompressedUInt $body.Count) ($body.ToArray()))
}

function Add-HeapBlob($Heap, [byte[]]$Bytes) {
    $index = $Heap.Count
    $Heap.AddRange((ConvertTo-CompressedUInt $Bytes.Length))
    $Heap.AddRange($Bytes)
    return $index
}

# A minimal portable PDB: metadata root at 0; streams #~, #Blob and (unless -OmitGuidHeap) #GUID; a Document
# table with 2-byte heap indices; and, for -SourceLink, one CustomDebugInformation row of the SourceLink kind
# whose value blob is '{}'. GUID slots: 1 SHA-256 (HashAlgorithm), 2 the -Language GUID, 3 SourceLink when
# asked, so a reader that resolves an index one slot off lands on the wrong GUID.
function New-SyntheticPortablePdb {
    param(
        [string[]]$DocumentNames,
        [switch]$SourceLink,
        [Guid]$Language = [Guid]'3F5162F8-07C6-11D3-9053-00C04FA302A1',
        [switch]$OmitGuidHeap
    )
    $blob = New-Object 'Collections.Generic.List[byte]'
    $blob.Add(0)
    $rows = New-Object 'Collections.Generic.List[byte]'
    foreach ($documentName in $DocumentNames) {
        $nameBlob = New-Object 'Collections.Generic.List[byte]'
        $separator = ''
        if ($documentName.Contains('\')) { $separator = '\' }
        elseif ($documentName.Contains('/')) { $separator = '/' }
        if ($separator.Length -gt 0) {
            $nameBlob.AddRange($utf8.GetBytes($separator))
            $parts = $documentName.Split([char]$separator)
        }
        else {
            $nameBlob.Add(0)
            $parts = @($documentName)
        }
        foreach ($part in $parts) {
            if ($part.Length -eq 0) { $nameBlob.Add(0) }
            else { $nameBlob.AddRange((ConvertTo-CompressedUInt (Add-HeapBlob $blob ($utf8.GetBytes($part))))) }
        }
        $nameIndex = Add-HeapBlob $blob ($nameBlob.ToArray())
        # Name, HashAlgorithm (slot 1), Hash (empty blob), Language (slot 2).
        foreach ($column in @($nameIndex, 1, 0, 2)) { $rows.AddRange([BitConverter]::GetBytes([uint16]$column)) }
    }
    $sourceLinkValue = 0
    if ($SourceLink) { $sourceLinkValue = Add-HeapBlob $blob ($utf8.GetBytes('{}')) }
    $guids = New-Object 'Collections.Generic.List[byte]'
    $guids.AddRange(([Guid]'8829D00F-11B8-4213-878B-770E8597AC16').ToByteArray())
    $guids.AddRange($Language.ToByteArray())
    if ($SourceLink) { $guids.AddRange(([Guid]'CC110556-A091-4D38-9FEC-25AB9A351A6A').ToByteArray()) }

    $tables = New-Object 'Collections.Generic.List[byte]'
    # Reserved, MajorVersion 2, MinorVersion 0, HeapSizes 0 (2-byte indices), Reserved 1.
    $tables.AddRange([byte[]]@(0, 0, 0, 0, 2, 0, 0, 1))
    $validHigh = 0x10000                                        # Document, table 0x30
    if ($SourceLink) { $validHigh = $validHigh -bor 0x800000 }  # CustomDebugInformation, table 0x37
    $tables.AddRange([BitConverter]::GetBytes([uint32]0))
    $tables.AddRange([BitConverter]::GetBytes([uint32]$validHigh))
    $tables.AddRange((New-Object byte[] 8))                     # Sorted
    $tables.AddRange([BitConverter]::GetBytes([uint32]$DocumentNames.Count))
    if ($SourceLink) { $tables.AddRange([BitConverter]::GetBytes([uint32]1)) }
    $tables.AddRange($rows.ToArray())
    if ($SourceLink) {
        # Parent: HasCustomDebugInformation coded index of Module row 1 (tag 7, 5 tag bits); Kind: GUID slot 3.
        foreach ($column in @(((1 -shl 5) -bor 7), 3, $sourceLinkValue)) { $tables.AddRange([BitConverter]::GetBytes([uint16]$column)) }
    }

    $streams = New-Object 'Collections.Generic.List[object]'
    $streams.Add([pscustomobject]@{ Name = '#~'; Bytes = (Complete-Alignment ($tables.ToArray())) })
    $streams.Add([pscustomobject]@{ Name = '#Blob'; Bytes = (Complete-Alignment ($blob.ToArray())) })
    if (-not $OmitGuidHeap) { $streams.Add([pscustomobject]@{ Name = '#GUID'; Bytes = $guids.ToArray() }) }

    # Root: signature, major, minor, reserved, version length 12, 'PDB v1.0' padded, flags, stream count.
    $headerLength = 32
    foreach ($stream in $streams) { $headerLength += 8 + [int]([Math]::Ceiling(($stream.Name.Length + 1) / 4.0) * 4) }
    $pdb = New-Object 'Collections.Generic.List[byte]'
    $pdb.AddRange([BitConverter]::GetBytes([uint32]0x424A5342))
    $pdb.AddRange([BitConverter]::GetBytes([uint16]1))
    $pdb.AddRange([BitConverter]::GetBytes([uint16]1))
    $pdb.AddRange([BitConverter]::GetBytes([uint32]0))
    $pdb.AddRange([BitConverter]::GetBytes([uint32]12))
    $version = New-Object byte[] 12
    $versionText = $latin1.GetBytes('PDB v1.0')
    [Array]::Copy($versionText, $version, $versionText.Length)
    $pdb.AddRange($version)
    $pdb.AddRange([BitConverter]::GetBytes([uint16]0))
    $pdb.AddRange([BitConverter]::GetBytes([uint16]$streams.Count))
    $offset = $headerLength
    foreach ($stream in $streams) {
        $pdb.AddRange([BitConverter]::GetBytes([uint32]$offset))
        $pdb.AddRange([BitConverter]::GetBytes([uint32]$stream.Bytes.Length))
        $nameField = New-Object byte[] ([int]([Math]::Ceiling(($stream.Name.Length + 1) / 4.0) * 4))
        $nameText = $latin1.GetBytes($stream.Name)
        [Array]::Copy($nameText, $nameField, $nameText.Length)
        $pdb.AddRange($nameField)
        $offset += $stream.Bytes.Length
    }
    foreach ($stream in $streams) { $pdb.AddRange([byte[]]$stream.Bytes) }
    return ,$pdb.ToArray()
}

# A minimal PE32 image with one section holding, in order: the debug directory (one EmbeddedPortablePdb entry
# when -EmbeddedPdb is given), the 'MPDB' record with the deflated PDB, then -Payload verbatim.
function New-SyntheticPeImage {
    param([byte[]]$EmbeddedPdb, [byte[]]$Payload)
    $sectionFileOffset = 0x200
    $sectionRva = 0x2000
    $debugSize = 0
    $recordLength = 0
    $compressed = $null
    if ($null -ne $EmbeddedPdb) {
        $memory = New-Object IO.MemoryStream
        $deflate = New-Object IO.Compression.DeflateStream($memory, [IO.Compression.CompressionMode]::Compress, $true)
        $deflate.Write($EmbeddedPdb, 0, $EmbeddedPdb.Length)
        $deflate.Dispose()
        $compressed = $memory.ToArray()
        $memory.Dispose()
        $debugSize = 28
        $recordLength = 8 + $compressed.Length
    }
    $payloadLength = 0
    if ($null -ne $Payload) { $payloadLength = $Payload.Length }
    $sectionLength = $debugSize + $recordLength + $payloadLength + 16
    $image = New-Object byte[] ($sectionFileOffset + $sectionLength)
    $image[0] = 0x4D
    $image[1] = 0x5A
    Write-UInt32 $image 0x3C 0x80
    $image[0x80] = 0x50
    $image[0x81] = 0x45
    $coff = 0x84
    Write-UInt16 $image $coff 0x14C            # Machine
    Write-UInt16 $image ($coff + 2) 1          # NumberOfSections
    Write-UInt16 $image ($coff + 16) 224       # SizeOfOptionalHeader: PE32, 96 + 16 directories
    $optional = $coff + 20
    Write-UInt16 $image $optional 0x10B        # PE32
    Write-UInt32 $image ($optional + 92) 16    # NumberOfRvaAndSizes
    if ($debugSize -gt 0) {
        Write-UInt32 $image ($optional + 96 + 6 * 8) $sectionRva
        Write-UInt32 $image ($optional + 96 + 6 * 8 + 4) $debugSize
    }
    $section = $optional + 224
    Write-UInt32 $image ($section + 8) $sectionLength
    Write-UInt32 $image ($section + 12) $sectionRva
    Write-UInt32 $image ($section + 16) $sectionLength
    Write-UInt32 $image ($section + 20) $sectionFileOffset
    if ($debugSize -gt 0) {
        $record = $sectionFileOffset + $debugSize
        Write-UInt32 $image ($sectionFileOffset + 12) 17                  # IMAGE_DEBUG_TYPE_EMBEDDED_PORTABLE_PDB
        Write-UInt32 $image ($sectionFileOffset + 16) $recordLength
        Write-UInt32 $image ($sectionFileOffset + 20) ($sectionRva + $debugSize)
        Write-UInt32 $image ($sectionFileOffset + 24) $record
        Write-UInt32 $image $record 0x4244504D                            # 'MPDB'
        Write-UInt32 $image ($record + 4) $EmbeddedPdb.Length
        [Array]::Copy($compressed, 0, $image, $record + 8, $compressed.Length)
    }
    if ($payloadLength -gt 0) {
        [Array]::Copy($Payload, 0, $image, $sectionFileOffset + $debugSize + $recordLength, $payloadLength)
    }
    return ,$image
}

function New-SyntheticZip($Entries) {
    $memory = New-Object IO.MemoryStream
    $archive = New-Object IO.Compression.ZipArchive($memory, [IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        foreach ($entryName in @($Entries.Keys)) {
            $entry = $archive.CreateEntry($entryName)
            $stream = $entry.Open()
            try {
                $bytes = [byte[]]$Entries[$entryName]
                $stream.Write($bytes, 0, $bytes.Length)
            }
            finally { $stream.Dispose() }
        }
    }
    finally { $archive.Dispose() }
    $zip = $memory.ToArray()
    $memory.Dispose()
    return ,$zip
}

# An image whose section carries the attribute blobs a build would emit: AssemblyFileVersion- and
# InformationalVersion-shaped single strings, the provenance pairs asked for, an optional extra pair, and
# -RawBlob verbatim (a hand-damaged blob).
function New-StampedImage {
    param([string[]]$SourceValues = @(), [string[]]$ParentValues = @(), [string]$InformationalVersion = '1.10.4',
          [string[]]$ExtraPair = @(), [byte[]]$RawBlob)
    $payload = New-Object 'Collections.Generic.List[byte]'
    $filler = [byte[]]@(0x2A, 0x2A, 0x2A, 0x2A)
    $payload.AddRange((New-AttributeBlob @('1.10.4.0')))
    $payload.AddRange($filler)
    $payload.AddRange((New-AttributeBlob @($InformationalVersion)))
    $payload.AddRange($filler)
    foreach ($value in $SourceValues) {
        $payload.AddRange((New-AttributeBlob @('AgentBroker.SourceContentSha256', $value)))
        $payload.AddRange($filler)
    }
    foreach ($value in $ParentValues) {
        $payload.AddRange((New-AttributeBlob @('AgentBroker.SourceParentCommit', $value)))
        $payload.AddRange($filler)
    }
    if ($ExtraPair.Count -eq 2) {
        $payload.AddRange((New-AttributeBlob $ExtraPair))
        $payload.AddRange($filler)
    }
    if ($null -ne $RawBlob) {
        $payload.AddRange($RawBlob)
        $payload.AddRange($filler)
    }
    return ,(New-SyntheticPeImage -Payload ($payload.ToArray()))
}

function New-AgentBrokerZip([byte[]]$Module, [byte[]]$Worker, [string]$WorkerEntry = 'worker/AgentBroker.Worker.dll') {
    $entries = [ordered]@{}
    $entries['AgentBroker.dll'] = $Module
    $entries['DesktopAICompanion.ModuleKit.dll'] = (New-SyntheticPeImage)
    $entries[$WorkerEntry] = $Worker
    return ,(New-SyntheticZip $entries)
}

# 'CODE subject' for every problem, in order, joined by '|'.
function Get-ProblemCodes($Verdict) {
    $codes = New-Object 'Collections.Generic.List[string]'
    foreach ($problem in $Verdict.Problems) {
        $words = $problem.Split(' ')
        $codes.Add($words[0] + ' ' + $words[1])
    }
    return ($codes.ToArray() -join '|')
}

# ===================================================================================================
# G1: AgentBroker provenance stamps
# ===================================================================================================
$goodDigest = '0123456789ABCDEF' * 4
$goodParent = '0123456789abcdef0123' * 2
$otherDigest = 'FEDCBA9876543210' * 4
$otherParent = 'fedcba9876543210fedc' * 2
$gitSuffixVersion = '1.10.4+' + ('89abcdef01' * 4)
$healthyModule = New-StampedImage -SourceValues $goodDigest -ParentValues $goodParent
$healthyWorker = New-StampedImage -SourceValues $goodDigest -ParentValues $goodParent
$healthyZip = New-AgentBrokerZip $healthyModule $healthyWorker
$normalModule = New-StampedImage -InformationalVersion $gitSuffixVersion
$normalWorker = New-StampedImage -InformationalVersion $gitSuffixVersion

Invoke-Case 'G1_HEALTHY' 'a bound payload (one well-formed stamp of each key in both DLLs, equal, no suffix) passes and reports its stamp values' {
    $verdict = Test-AgentBrokerPayloadStamps -ZipBytes $healthyZip
    $verdict.Problems.Count -eq 0 -and $verdict.SourceContentSha256 -ceq $goodDigest -and $verdict.SourceParentCommit -ceq $goodParent
}
Invoke-Case 'G1_ORDINARY_BUILD' 'an ordinary build (no stamps, +<hex> suffix) is refused on all three counts in both DLLs' {
    $verdict = Test-AgentBrokerPayloadStamps -ZipBytes (New-AgentBrokerZip $normalModule $normalWorker)
    (Get-ProblemCodes $verdict) -ceq ('AGENTBROKER_STAMP_SOURCE AgentBroker.dll|AGENTBROKER_STAMP_PARENT AgentBroker.dll|' +
        'AGENTBROKER_STAMP_GIT_SUFFIX AgentBroker.dll|AGENTBROKER_STAMP_SOURCE worker/AgentBroker.Worker.dll|' +
        'AGENTBROKER_STAMP_PARENT worker/AgentBroker.Worker.dll|AGENTBROKER_STAMP_GIT_SUFFIX worker/AgentBroker.Worker.dll')
}
Invoke-Case 'G1_WORKER_SUFFIX' 'a +<hex> InformationalVersion in the Worker alone is exactly one refusal naming the Worker' {
    $worker = New-StampedImage -SourceValues $goodDigest -ParentValues $goodParent -InformationalVersion $gitSuffixVersion
    (Get-ProblemCodes (Test-AgentBrokerPayloadStamps -ZipBytes (New-AgentBrokerZip $healthyModule $worker))) -ceq 'AGENTBROKER_STAMP_GIT_SUFFIX worker/AgentBroker.Worker.dll'
}
Invoke-Case 'G1_DIGEST_MISMATCH' 'a module/Worker source-digest disagreement is exactly one mismatch refusal' {
    $worker = New-StampedImage -SourceValues $otherDigest -ParentValues $goodParent
    (Get-ProblemCodes (Test-AgentBrokerPayloadStamps -ZipBytes (New-AgentBrokerZip $healthyModule $worker))) -ceq 'AGENTBROKER_STAMP_MISMATCH AgentBroker.SourceContentSha256'
}
Invoke-Case 'G1_PARENT_MISMATCH' 'a module/Worker parent-commit disagreement is exactly one mismatch refusal' {
    $worker = New-StampedImage -SourceValues $goodDigest -ParentValues $otherParent
    (Get-ProblemCodes (Test-AgentBrokerPayloadStamps -ZipBytes (New-AgentBrokerZip $healthyModule $worker))) -ceq 'AGENTBROKER_STAMP_MISMATCH AgentBroker.SourceParentCommit'
}
Invoke-Case 'G1_DIGEST_CASE' 'a lowercase source digest is malformed (the format is uppercase, compared case-sensitively)' {
    $module = New-StampedImage -SourceValues $goodDigest.ToLowerInvariant() -ParentValues $goodParent
    $verdict = Test-AgentBrokerPayloadStamps -ZipBytes (New-AgentBrokerZip $module $healthyWorker)
    (Get-ProblemCodes $verdict) -ceq 'AGENTBROKER_STAMP_SOURCE AgentBroker.dll' -and $verdict.Problems[0].Contains('found 1 time(s), 0 with a well-formed')
}
Invoke-Case 'G1_PARENT_CASE' 'an uppercase parent commit is malformed (the format is lowercase)' {
    $module = New-StampedImage -SourceValues $goodDigest -ParentValues $goodParent.ToUpperInvariant()
    (Get-ProblemCodes (Test-AgentBrokerPayloadStamps -ZipBytes (New-AgentBrokerZip $module $healthyWorker))) -ceq 'AGENTBROKER_STAMP_PARENT AgentBroker.dll'
}
Invoke-Case 'G1_TWO_DIGESTS' 'two different source digests in one DLL are refused, not resolved by picking one' {
    $module = New-StampedImage -SourceValues @($goodDigest, $otherDigest) -ParentValues $goodParent
    $verdict = Test-AgentBrokerPayloadStamps -ZipBytes (New-AgentBrokerZip $module $healthyWorker)
    (Get-ProblemCodes $verdict) -ceq 'AGENTBROKER_STAMP_SOURCE AgentBroker.dll' -and $verdict.Problems[0].Contains('found 2 time(s), 2 with')
}
Invoke-Case 'G1_STAMP_SHAPE' 'the key and a well-formed 64-hex value are no stamp when any byte of the attribute blob around them is wrong (blob length, prolog, key length, value length, NumNamed)' {
    $control = New-AttributeBlob @('AgentBroker.SourceContentSha256', $goodDigest)
    $controlVerdict = Test-AgentBrokerPayloadStamps -ZipBytes (New-AgentBrokerZip (New-StampedImage -ParentValues $goodParent -RawBlob $control) $healthyWorker)
    $refused = 0
    # Offsets in the 102-byte blob: 0 blob length, 1-2 prolog 01 00, 3 key length, 35 value length, 100-101 NumNamed.
    foreach ($position in @(0, 1, 2, 3, 35, 100, 101)) {
        $damaged = New-AttributeBlob @('AgentBroker.SourceContentSha256', $goodDigest)
        $damaged[$position] = [byte]($damaged[$position] -bxor 1)
        $verdict = Test-AgentBrokerPayloadStamps -ZipBytes (New-AgentBrokerZip (New-StampedImage -ParentValues $goodParent -RawBlob $damaged) $healthyWorker)
        if ((Get-ProblemCodes $verdict) -ceq 'AGENTBROKER_STAMP_SOURCE AgentBroker.dll' -and
            $verdict.Problems[0].Contains('found 1 time(s), 0 with a well-formed')) { $refused++ }
    }
    $control.Length -eq 102 -and $controlVerdict.Problems.Count -eq 0 -and $refused -eq 7
}
Invoke-Case 'G1_WORKER_ENTRY' 'a Worker outside worker/ is a missing-entry refusal, not a pass on the root copy' {
    (Get-ProblemCodes (Test-AgentBrokerPayloadStamps -ZipBytes (New-AgentBrokerZip $healthyModule $healthyWorker 'AgentBroker.Worker.dll'))) -ceq 'AGENTBROKER_STAMP_ENTRY worker/AgentBroker.Worker.dll'
}
Invoke-Case 'G1_LONG_SUFFIX' 'a +<hex> suffix on a version string of 128+ bytes (two-byte length prefix) is still found' {
    $module = New-StampedImage -SourceValues $goodDigest -ParentValues $goodParent -InformationalVersion ('1.10.4-' + ('x' * 150) + '+0123abcd')
    (Get-ProblemCodes (Test-AgentBrokerPayloadStamps -ZipBytes (New-AgentBrokerZip $module $healthyWorker))) -ceq 'AGENTBROKER_STAMP_GIT_SUFFIX AgentBroker.dll'
}
Invoke-Case 'G1_PAIR_NOT_VERSION' 'a two-string AssemblyMetadata value ending in +<hex> is not mistaken for a version suffix' {
    $module = New-StampedImage -SourceValues $goodDigest -ParentValues $goodParent -ExtraPair @('RepositoryCommit', '1.0+0123abcd')
    (Test-AgentBrokerPayloadStamps -ZipBytes (New-AgentBrokerZip $module $healthyWorker)).Problems.Count -eq 0
}
Invoke-Case 'G1_GATE_HISTORY' 'version 1.10.3 is published history and exempt' {
    (Test-AgentBrokerStampRequired '1.10.3') -eq $false
}
Invoke-Case 'G1_GATE_FUTURE' 'versions 1.10.4, 1.11.0 and 2.0 require the stamps' {
    (Test-AgentBrokerStampRequired '1.10.4') -eq $true -and (Test-AgentBrokerStampRequired '1.11.0') -eq $true -and (Test-AgentBrokerStampRequired '2.0') -eq $true
}
Invoke-Case 'G1_GATE_NUMERIC' 'the version gate compares numbers, not text: 1.10.10 and 1.10.4.0 require the stamps, 1.9.9 does not' {
    (Test-AgentBrokerStampRequired '1.10.10') -eq $true -and (Test-AgentBrokerStampRequired '1.10.4.0') -eq $true -and
        (Test-AgentBrokerStampRequired '1.9.9') -eq $false
}
Invoke-Case 'G1_GATE_UNPARSED' 'an unparseable or empty version is refused, never exempted' {
    $beta = Get-ThrownMessage { Test-AgentBrokerStampRequired '1.10.4-beta' }
    $empty = Get-ThrownMessage { Test-AgentBrokerStampRequired '' }
    $null -ne $beta -and $beta -like 'AGENTBROKER_STAMP_VERSION:*' -and $null -ne $empty -and $empty -like 'AGENTBROKER_STAMP_VERSION:*'
}
Invoke-Case 'G1_EXEMPT_HISTORY_ONLY' 'only the exact legacy agentbroker.zip below 1.10.4 is exempt: new bytes at 1.10.3, another legacy hash, and the legacy bytes declared 1.10.4 are not' {
    $baselines = Get-LegacyModuleZipBaselines
    $legacySha = [string]$baselines['modules-dist/agentbroker.zip']
    (Test-AgentBrokerPayloadExempt '1.10.3' $legacySha $baselines) -eq $true -and
        (Test-AgentBrokerPayloadExempt '1.10.3' (Get-Sha256Hex $healthyZip) $baselines) -eq $false -and
        (Test-AgentBrokerPayloadExempt '1.10.3' ([string]$baselines['modules-dist/fortunes.zip']) $baselines) -eq $false -and
        (Test-AgentBrokerPayloadExempt '1.10.4' $legacySha $baselines) -eq $false
}

# The committed blob, not the working tree: a throwaway repository whose HEAD holds the healthy zip while the
# working tree holds the ordinary build.
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$fixtureRepo = Join-Path $tempRoot ('dac-freshness-rules-' + [guid]::NewGuid().ToString('N'))
function Invoke-FixtureGit([string[]]$GitArgs) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $null = @(& git -C $fixtureRepo @GitArgs 2>&1)
        if ($LASTEXITCODE -ne 0) { throw ('FRESHNESS_RULES_FIXTURE_GIT: git ' + $GitArgs[0] + ' failed (exit ' + $LASTEXITCODE + ').') }
    }
    finally { $ErrorActionPreference = $previous }
}
try {
    Invoke-FixtureIo 'create the synthetic repository' { [void][IO.Directory]::CreateDirectory((Join-Path $fixtureRepo 'modules-dist')) }
    Invoke-FixtureGit @('init', '-q')
    Invoke-FixtureGit @('config', 'user.name', 'bigfnj')
    Invoke-FixtureGit @('config', 'user.email', 'bigfnj@users.noreply.github.com')
    Invoke-FixtureIo 'write .gitattributes' { [IO.File]::WriteAllText((Join-Path $fixtureRepo '.gitattributes'), "*.zip -text`n", $utf8) }
    $workingZip = New-AgentBrokerZip $normalModule $normalWorker
    Invoke-FixtureIo 'write the committed zip' { [IO.File]::WriteAllBytes((Join-Path $fixtureRepo 'modules-dist\agentbroker.zip'), $healthyZip) }
    Invoke-FixtureGit @('add', '--', '.gitattributes', 'modules-dist/agentbroker.zip')
    Invoke-FixtureGit @('commit', '-q', '-m', 'synthetic payload')
    Invoke-FixtureIo 'write the working-tree zip' { [IO.File]::WriteAllBytes((Join-Path $fixtureRepo 'modules-dist\agentbroker.zip'), $workingZip) }
    Invoke-Case 'G1_COMMITTED_BLOB' 'the stamp check judges HEAD''s committed blob byte for byte, not the differing working-tree file' {
        $read = Read-CommittedBlobBytes -Repository $fixtureRepo -Spec 'HEAD:modules-dist/agentbroker.zip'
        $readSha = Get-Sha256Hex $read
        $readSha -ceq (Get-Sha256Hex $healthyZip) -and $readSha -cne (Get-Sha256Hex $workingZip) -and (Test-AgentBrokerPayloadStamps -ZipBytes $read).Problems.Count -eq 0
    }
    Invoke-Case 'G1_COMMITTED_MISSING' 'a path absent from HEAD is refused by name, not read as empty' {
        $message = Get-ThrownMessage { Read-CommittedBlobBytes -Repository $fixtureRepo -Spec 'HEAD:modules-dist/absent.zip' }
        $null -ne $message -and $message -like 'COMMITTED_BLOB_MISSING:*'
    }
    Invoke-Case 'G1_COMMITTED_SPEC' 'a backslash spec is refused before git sees it' {
        $message = Get-ThrownMessage { Read-CommittedBlobBytes -Repository $fixtureRepo -Spec 'HEAD:modules-dist\agentbroker.zip' }
        $null -ne $message -and $message -like 'COMMITTED_BLOB_SPEC:*'
    }
    Invoke-Case 'G1_COMMITTED_SPEC_END' 'a spec with a trailing newline is refused by the exact end anchor before git sees it' {
        $message = Get-ThrownMessage { Read-CommittedBlobBytes -Repository $fixtureRepo -Spec ("HEAD:modules-dist/agentbroker.zip" + [char]10) }
        $null -ne $message -and $message -like 'COMMITTED_BLOB_SPEC:*'
    }
}
finally {
    Remove-FixtureRepository -Path $fixtureRepo -Parent $tempRoot
}

# ===================================================================================================
# G2: the STALE remedy
# ===================================================================================================
# The 50d666ad text, copied as the oracle.
function Get-BaseRemedy([string]$Ids) {
    return ("Published module payload(s) are behind their source: " +
            $Ids +
            ". Rebuild (build.ps1 -Release), re-zip (packaging\New-ModuleDistZip.ps1), COMMIT the zip, " +
            "then regenerate the catalog (packaging\New-ContentCatalog.ps1) -- in that order, because " +
            "the catalog hashes the committed blob.")
}
Invoke-Case 'G2_OTHERS_UNCHANGED' 'every other module keeps the 50d666ad STALE remedy byte for byte' {
    (Get-StalePayloadRemedy -StaleIds @('fortunes', 'aibrain')) -ceq (Get-BaseRemedy 'fortunes, aibrain')
}
Invoke-Case 'G2_AGENTBROKER_BOUND' 'the agentbroker remedy names every step of the bound route and never the plain rebuild' {
    $bound = Get-StalePayloadRemedy -StaleIds @('agentbroker')
    $routeTokens = @('docs\agentbroker-release-provenance.md', 'AgentBrokerReleaseProvenance.ps1 -Mode Prepare', '-Mode Build',
                     '-ManifestPath', '-ExpectedSha256', '-ExpectedParent', '-Mode VerifyOutput', '-OutputReceipt',
                     'New-ModuleDistZip.ps1 -ModuleId agentbroker', '-AgentBrokerOutputReceipt', '-AgentBrokerOutputReceiptSha256',
                     'installed acceptance', 'New-ModulePublish.ps1', '-SkipBuild', '-ExpectedAgentBrokerZipSha256', '-Commit')
    $missingTokens = @($routeTokens | Where-Object { -not $bound.Contains($_) })
    $missingTokens.Count -eq 0 -and -not $bound.Contains('build.ps1 -Release')
}
Invoke-Case 'G2_MIXED' 'with both stale, the others get the old text without agentbroker and agentbroker gets the bound route' {
    $mixed = Get-StalePayloadRemedy -StaleIds @('fortunes', 'agentbroker')
    $mixed.StartsWith((Get-BaseRemedy 'fortunes'), [StringComparison]::Ordinal) -and $mixed.Contains((Get-AgentBrokerBoundRouteText))
}
Invoke-Case 'G2_CASING' 'an -ModuleId spelled AgentBroker still gets the bound route' {
    $cased = Get-StalePayloadRemedy -StaleIds @('AgentBroker')
    $cased.Contains('-SkipBuild') -and -not $cased.Contains('build.ps1 -Release')
}

# ===================================================================================================
# G3: embedded-PDB privacy and LEGACY_PRESERVED
# ===================================================================================================
$mappedNames = @('/_/src/Kit/A.cs', '/_/src/Kit/B.cs')
$absoluteNames = @('C:\fixtureabs\A.cs', 'C:/fixtureabs/B.cs', '\\fixturehost\share\C.cs', '//fixturehost/share/D.cs', 'C:fixturerel.cs', '/_/src/Kit/F.cs')
$unknownLanguage = [Guid]'00000000-0000-0000-0000-0000000000AB'

Invoke-Case 'G3_CLEAN_PDB' 'a mapped embedded PDB without SourceLink reads as 1 PDB, 2 documents, 0 absolute, 0 SourceLink' {
    $summary = Get-EmbeddedPortablePdbPrivacySummary -Image (New-SyntheticPeImage -EmbeddedPdb (New-SyntheticPortablePdb -DocumentNames $mappedNames))
    $summary.EmbeddedPdbCount -eq 1 -and $summary.DocumentCount -eq 2 -and $summary.AbsoluteDocumentCount -eq 0 -and $summary.SourceLinkPdbCount -eq 0
}
Invoke-Case 'G3_SOURCELINK_PDB' 'a SourceLink CustomDebugInformation row is detected by its kind GUID' {
    $summary = Get-EmbeddedPortablePdbPrivacySummary -Image (New-SyntheticPeImage -EmbeddedPdb (New-SyntheticPortablePdb -DocumentNames $mappedNames -SourceLink))
    $summary.SourceLinkPdbCount -eq 1 -and $summary.AbsoluteDocumentCount -eq 0
}
Invoke-Case 'G3_ABSOLUTE_COUNT' 'drive-rooted (both slashes), UNC (both slashes) and drive-relative names count as absolute; /_/ does not' {
    $summary = Get-EmbeddedPortablePdbPrivacySummary -Image (New-SyntheticPeImage -EmbeddedPdb (New-SyntheticPortablePdb -DocumentNames $absoluteNames))
    $summary.DocumentCount -eq 6 -and $summary.AbsoluteDocumentCount -eq 5
}
Invoke-Case 'G3_READER_PARITY' 'the refactored layout still returns every document name exactly, in order (compared, never printed)' {
    $info = Get-EmbeddedPortablePdbDocumentNames -Image (New-SyntheticPeImage -EmbeddedPdb (New-SyntheticPortablePdb -DocumentNames $absoluteNames))
    $info.EmbeddedPdbCount -eq 1 -and (@($info.DocumentNames) -join '|') -ceq ($absoluteNames -join '|')
}
Invoke-Case 'G3_NO_PDB' 'an image without an embedded PDB is a fact (0 PDBs), not a failure' {
    $summary = Get-EmbeddedPortablePdbPrivacySummary -Image (New-SyntheticPeImage)
    $summary.EmbeddedPdbCount -eq 0 -and $summary.DocumentCount -eq 0 -and $summary.SourceLinkPdbCount -eq 0
}
Invoke-Case 'G3_LANGUAGE_WITNESS' 'a #GUID heap whose Document languages resolve to no known language GUID is refused as a misread' {
    $message = Get-ThrownMessage { Get-EmbeddedPortablePdbPrivacySummary -Image (New-SyntheticPeImage -EmbeddedPdb (New-SyntheticPortablePdb -DocumentNames $mappedNames -Language $unknownLanguage)) }
    $null -ne $message -and $message -like 'WITNESS failed: no Document row*'
}
Invoke-Case 'G3_GUID_HEAP_REQUIRED' 'an embedded PDB without a #GUID heap is refused rather than read as SourceLink-free' {
    $message = Get-ThrownMessage { Get-EmbeddedPortablePdbPrivacySummary -Image (New-SyntheticPeImage -EmbeddedPdb (New-SyntheticPortablePdb -DocumentNames $mappedNames -OmitGuidHeap)) }
    $null -ne $message -and $message -like '*no #GUID stream*'
}
Invoke-Case 'G3_ZERO_DOCUMENTS' 'an embedded PDB whose Document table reads as zero rows is refused, not scored as free of build paths' {
    $message = Get-ThrownMessage { Get-EmbeddedPortablePdbPrivacySummary -Image (New-SyntheticPeImage -EmbeddedPdb (New-SyntheticPortablePdb -DocumentNames @())) }
    $null -ne $message -and $message -like '*parsed to ZERO documents*'
}
Invoke-Case 'G3_ABSOLUTE_PATTERN' 'the absolute-name rule holds on every table case' {
    $cases = [ordered]@{
        'D:\x.cs' = $true; 'D:/x.cs' = $true; 'D:x.cs' = $true; '\\h\x.cs' = $true; '//h/x.cs' = $true; '\/h/x.cs' = $true
        '/_/x.cs' = $false; 'x/y.cs' = $false; '' = $false; '/x.cs' = $false
    }
    $wrong = @($cases.Keys | Where-Object { (Test-AbsoluteDocumentName $_) -ne $cases[$_] })
    $cases.Count -eq 10 -and $wrong.Count -eq 0
}
Invoke-Case 'G3_LEGACY_LITERAL' 'the legacy list is exactly the eight 50d666ad zip hashes' {
    $expected = @{
        'modules-dist/agentbroker.zip' = '5e2d0f5079c5b7883fb6fab9b028b7704e7e5c8cbbd8be6aeae4796446b16b1c'
        'modules-dist/agentflow.zip'   = '018a034f48ce95b78396ad2ddf5af0307dc17679c23b46a3917fcaa02125e861'
        'modules-dist/aibrain.zip'     = 'cc8409bba239b5bad5e83763225c603f65979ebe1bbb90eedb7efc74716ee968'
        'modules-dist/blinkingled.zip' = '92d2b5adf35a080500b2f5397699005bacd1a20d5a9e1c380e53a8262e56b3c1'
        'modules-dist/fortunes.zip'    = 'df99f7f06f79d115134be8ef10103739bfa41f34c6846d091f665e0ac7ff7fcb'
        'modules-dist/petstudio.zip'   = '2e9c9f8f2cd875f359c80f83ef6c82994ab957cd753eee01c2fd67f8edfadd86'
        'modules-dist/remembrance.zip' = 'adc1dcd2cb02f4469ea9a6f4e13ca3d8baea30ff4a294f6c76203f8d1991b3c2'
        'modules-dist/reminder.zip'    = 'b9740a606f06a4847d14d022f036d39b18fec87bc5a9f18332eade523e0a75f6'
    }
    $actual = Get-LegacyModuleZipBaselines
    $differs = @($expected.Keys | Where-Object { -not $actual.ContainsKey($_) -or ([string]$actual[$_]) -cne $expected[$_] })
    $actual.Count -eq 8 -and $differs.Count -eq 0
}

# Per-zip verdicts on synthetic zips. ModuleKit carries the embedded PDB; Fixture.dll stands for a module DLL.
$ourAssemblies = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
[void]$ourAssemblies.Add('DesktopAICompanion.ModuleKit.dll')
[void]$ourAssemblies.Add('Fixture.dll')
$codeViewPattern = [regex] '[A-Za-z]:\\[^\x00<>|]{0,200}?\.pdb'
$unrelated = @{ 'modules-dist/unrelated.zip' = ('0' * 64) }
function New-ModuleZip([byte[]]$Kit, [byte[]]$Module) {
    $entries = [ordered]@{}
    $entries['DesktopAICompanion.ModuleKit.dll'] = $Kit
    $entries['Fixture.dll'] = $Module
    return ,(New-SyntheticZip $entries)
}
function Get-Verdict([string]$Name, [byte[]]$Zip, $Baselines) {
    return (Get-ModuleZipPrivacyVerdict -Name $Name -ZipBytes $Zip -OurAssemblies $ourAssemblies -Baselines $Baselines -CodeViewPattern $codeViewPattern)
}
function Get-Baseline([string]$Name, [byte[]]$Zip) { return @{ ('modules-dist/' + $Name) = (Get-Sha256Hex $Zip) } }
$plainModule = New-SyntheticPeImage
$kitSourceLink = New-SyntheticPeImage -EmbeddedPdb (New-SyntheticPortablePdb -DocumentNames $mappedNames -SourceLink)
$kitClean = New-SyntheticPeImage -EmbeddedPdb (New-SyntheticPortablePdb -DocumentNames $mappedNames)
$kitAbsolute = New-SyntheticPeImage -EmbeddedPdb (New-SyntheticPortablePdb -DocumentNames @('C:\fixtureabs\Hidden.cs', '/_/src/Kit/B.cs'))
$kitBlind = New-SyntheticPeImage -EmbeddedPdb (New-SyntheticPortablePdb -DocumentNames $mappedNames -Language $unknownLanguage)
$codeViewModule = New-SyntheticPeImage -Payload (Join-Bytes ($latin1.GetBytes('C:\fixturecv\obj\Fixture.pdb')) ([byte[]]@(0)))
$sourceLinkZip = New-ModuleZip $kitSourceLink $plainModule
$cleanZip = New-ModuleZip $kitClean $plainModule
$absoluteZip = New-ModuleZip $kitAbsolute $plainModule

Invoke-Case 'G3_SOURCELINK_REFUSED' 'a zip outside the legacy set with a SourceLink record is one SourceLink offender' {
    $v = Get-Verdict 'fixture.zip' $sourceLinkZip $unrelated
    -not $v.Legacy -and $v.SourceLinkOffenders.Count -eq 1 -and $v.BuildPathOffenders.Count -eq 0 -and $v.SourceLinkPdbCount -eq 1 -and $v.DllCount -eq 2 -and -not $v.LegacyWitnessFailed
}
Invoke-Case 'G3_LEGACY_PRESERVED' 'the same bytes under a matching name and hash are LEGACY_PRESERVED, their SourceLink counted, not refused' {
    $v = Get-Verdict 'fixture.zip' $sourceLinkZip (Get-Baseline 'fixture.zip' $sourceLinkZip)
    $v.Legacy -and $v.SourceLinkOffenders.Count -eq 0 -and $v.SourceLinkPdbCount -eq 1 -and -not $v.LegacyWitnessFailed -and $v.Sha256 -ceq (Get-Sha256Hex $sourceLinkZip)
}
Invoke-Case 'G3_LEGACY_NAME' 'legacy bytes under another name are not history' {
    $v = Get-Verdict 'other.zip' $sourceLinkZip (Get-Baseline 'fixture.zip' $sourceLinkZip)
    -not $v.Legacy -and $v.SourceLinkOffenders.Count -eq 1
}
Invoke-Case 'G3_LEGACY_HASH_EXACT' 'the legacy hash is compared exactly (case-sensitive lowercase hex)' {
    $v = Get-Verdict 'fixture.zip' $sourceLinkZip @{ 'modules-dist/fixture.zip' = (Get-Sha256Hex $sourceLinkZip).ToUpperInvariant() }
    -not $v.Legacy -and $v.SourceLinkOffenders.Count -eq 1
}
Invoke-Case 'G3_LEGACY_WITNESS' 'a legacy-matched zip that reads as SourceLink-free trips the reader witness' {
    $v = Get-Verdict 'fixture.zip' $cleanZip (Get-Baseline 'fixture.zip' $cleanZip)
    $v.Legacy -and $v.LegacyWitnessFailed
}
Invoke-Case 'G3_CLEAN_ZIP' 'a mapped, SourceLink-free ModuleKit beside a symbol-free module DLL is clean' {
    $v = Get-Verdict 'fixture.zip' $cleanZip $unrelated
    -not $v.Legacy -and $v.BuildPathOffenders.Count -eq 0 -and $v.SourceLinkOffenders.Count -eq 0 -and -not $v.ModuleKitWithoutEmbeddedPdb -and $v.EmbeddedPdbCount -eq 1 -and $v.DocumentCount -eq 2
}
Invoke-Case 'G3_ABSOLUTE_COUNTED' 'an absolute document name is one offender that carries its count and never the name' {
    $v = Get-Verdict 'fixture.zip' $absoluteZip $unrelated
    $offender = ''
    if ($v.BuildPathOffenders.Count -eq 1) { $offender = [string]$v.BuildPathOffenders[0] }
    $v.BuildPathOffenders.Count -eq 1 -and $offender.Contains(': 1 absolute embedded PDB document name(s)') -and
        -not $offender.Contains('fixtureabs') -and -not $offender.Contains('Hidden') -and -not [regex]::IsMatch($offender, '[A-Za-z]:[\\/]')
}
Invoke-Case 'G3_LEGACY_SOURCELINK_ONLY' 'LEGACY_PRESERVED exempts the SourceLink refusal only: an absolute document name in legacy bytes is still an offender' {
    $v = Get-Verdict 'fixture.zip' $absoluteZip (Get-Baseline 'fixture.zip' $absoluteZip)
    $v.Legacy -and $v.BuildPathOffenders.Count -eq 1
}
Invoke-Case 'G3_CODEVIEW_COUNTED' 'a CodeView build path is one offender that carries its count and never the path' {
    $v = Get-Verdict 'fixture.zip' (New-ModuleZip $kitClean $codeViewModule) $unrelated
    $offender = ''
    if ($v.BuildPathOffenders.Count -eq 1) { $offender = [string]$v.BuildPathOffenders[0] }
    $v.BuildPathOffenders.Count -eq 1 -and $offender.Contains('Fixture.dll : 1 CodeView build path(s)') -and -not $offender.Contains('fixturecv')
}
Invoke-Case 'G3_BUILD_PATH_SUM' 'the build-path total sums every path, not every offender line: 2 absolute names and 1 CodeView path in two DLLs are 3' {
    $kitTwoAbsolute = New-SyntheticPeImage -EmbeddedPdb (New-SyntheticPortablePdb -DocumentNames @('C:\fixtureabs\One.cs', '\\fixturehost\share\Two.cs', '/_/src/Kit/B.cs'))
    $v = Get-Verdict 'fixture.zip' (New-ModuleZip $kitTwoAbsolute $codeViewModule) $unrelated
    $v.BuildPathOffenders.Count -eq 2 -and $v.BuildPathCount -eq 3
}
Invoke-Case 'G3_MODULEKIT_WITNESS' 'a ModuleKit without an embedded PDB still trips the existing WITNESS' {
    (Get-Verdict 'fixture.zip' (New-ModuleZip $plainModule $plainModule) $unrelated).ModuleKitWithoutEmbeddedPdb
}
Invoke-Case 'G3_READER_FAILURE_NAMED' 'a reader refusal names the zip and DLL it happened in, and nothing from inside them' {
    $message = Get-ThrownMessage { Get-Verdict 'fixture.zip' (New-ModuleZip $kitBlind $plainModule) $unrelated }
    $null -ne $message -and $message -like 'fixture.zip -> DesktopAICompanion.ModuleKit.dll : WITNESS failed*'
}
Invoke-Case 'G3_SOURCELINK_TALLY' 'the success line calls a zip clean only when an embedded PDB in it was judged, and says when no legacy witness is left' {
    $clean = Get-Verdict 'fixture.zip' $cleanZip $unrelated
    $legacy = Get-Verdict 'fixture.zip' $sourceLinkZip (Get-Baseline 'fixture.zip' $sourceLinkZip)
    $nothing = Get-Verdict 'fixture.zip' (New-ModuleZip $plainModule $plainModule) $unrelated
    $mixed = Get-SourceLinkTallyLine -Verdicts @($clean, $legacy, $nothing)
    $noLegacy = Get-SourceLinkTallyLine -Verdicts @($clean, $nothing)
    $mixed.StartsWith('SourceLink: 1 zip(s) clean (embedded PDB judged), 1 zip(s) with no embedded PDB to judge, 1 zip(s) LEGACY_PRESERVED', [StringComparison]::Ordinal) -and
        $mixed.Contains('witnessed live by the 1 LEGACY_PRESERVED') -and -not $mixed.Contains('no live witness') -and
        $noLegacy.Contains('0 zip(s) LEGACY_PRESERVED') -and
        $noLegacy.Contains('no live witness; synthetic control tests\Test-ModulePublishFreshnessRules.ps1')
}

# Execute the actual main-body decision statements, not a second implementation of their decisions.
# The wiring assertion also rejects moving a guarded statement under an optional/false branch.
# This intentionally does not replay discovery, Git recency, Fortunes content or the complete main script.
# COLLECTED, NOT IMMEDIATE (N-bd-w14-review-06; RULINGS R-6, widened by R-9). Each decision adds its sentence to the
# run's one verdict list and the script's LAST statement throws that list once, so a refusal is judged by running the
# actual decision and then the actual final throw. That throw is wired only while it is the one root-level
# `if ($verdicts.Count -gt 0)` that throws the list, it is the last statement of the file, the list is created once at
# root before it, and nothing in the file reassigns or shrinks the list. A decision is wired only between the two.
function Get-FreshnessFinalThrow([string]$Source) {
    $tokens = $null; $errors = $null
    $root = [Management.Automation.Language.Parser]::ParseInput($Source, [ref]$tokens, [ref]$errors)
    if ($errors.Count -ne 0) { throw 'FRESHNESS_RULES_MAIN_SOURCE_PARSE' }
    $throws = @($root.FindAll({ param($n)
        $n -is [Management.Automation.Language.IfStatementAst] -and $n.Clauses.Count -eq 1 -and $null -eq $n.ElseClause -and
        ($n.Clauses[0].Item1.Extent.Text -replace '\s', '') -ceq '$verdicts.Count-gt0' -and
        @($n.Clauses[0].Item2.FindAll({ param($t) $t -is [Management.Automation.Language.ThrowStatementAst] -and
            $null -ne $t.Pipeline -and ($t.Pipeline.Extent.Text -replace '\s', '') -ceq '($verdicts-join'''')' }, $true)).Count -eq 1
    }, $true))
    $assignments = @($root.FindAll({ param($n)
        $n -is [Management.Automation.Language.AssignmentStatementAst] -and ($n.Left.Extent.Text -replace '\s', '') -imatch '\$\{?verdicts\}?$'
    }, $true))
    $shrinks = @($root.FindAll({ param($n)
        $n -is [Management.Automation.Language.InvokeMemberExpressionAst] -and
        ($n.Expression.Extent.Text -replace '\s', '') -imatch '^\$\{?verdicts\}?$' -and $n.Member.Extent.Text -ine 'Add'
    }, $true))
    $statements = $root.EndBlock.Statements
    $last = $null
    if ($statements.Count -gt 0) { $last = $statements[$statements.Count - 1] }
    $declaration = $null
    if ($assignments.Count -eq 1 -and [object]::ReferenceEquals($assignments[0].Parent, $root.EndBlock) -and
        ($assignments[0].Right.Extent.Text -replace '\s', '') -ceq 'New-Object''Collections.Generic.List[string]''') {
        $declaration = $assignments[0]
    }
    $statement = $null
    if ($throws.Count -eq 1) { $statement = $throws[0] }
    $wired = $null -ne $statement -and [object]::ReferenceEquals($statement, $last) -and $null -ne $declaration -and
        $declaration.Extent.EndOffset -lt $statement.Extent.StartOffset -and $shrinks.Count -eq 0
    return [pscustomobject]@{ Wired = [bool]$wired; Statement = $statement; Declaration = $declaration }
}
function Get-FreshnessMainDecision([string]$Source, [string]$Kind) {
    $tokens = $null; $errors = $null
    $root = [Management.Automation.Language.Parser]::ParseInput($Source, [ref]$tokens, [ref]$errors)
    if ($errors.Count -ne 0) { throw 'FRESHNESS_RULES_MAIN_SOURCE_PARSE' }
    $conditions = @{
        'PAYLOAD' = '$stampVerdict.Problems.Count-gt0'
        'SOURCELINK' = '$sourceLinkOffenders.Count-gt0'
        'LEGACY' = '$legacyWithoutSourceLink.Count-gt0'
    }
    $wanted = $conditions[$Kind]
    $final = Get-FreshnessFinalThrow $Source
    $matches = @($root.FindAll({ param($n)
        $n -is [Management.Automation.Language.IfStatementAst] -and $n.Clauses.Count -eq 1 -and
        ($n.Clauses[0].Item1.Extent.Text -replace '\s', '') -ceq $wanted
    }, $true))
    if ($matches.Count -ne 1) { return [pscustomobject]@{ Wired = $false; Statement = $null; Final = $final.Statement } }
    $statement = $matches[0]
    $wired = [object]::ReferenceEquals($statement.Parent, $root.EndBlock)
    if ($Kind -eq 'PAYLOAD') {
        $outer = $statement.Parent.Parent
        $wired = $outer -is [Management.Automation.Language.IfStatementAst] -and
            [object]::ReferenceEquals($outer.ElseClause, $statement.Parent) -and
            [object]::ReferenceEquals($outer.Parent, $root.EndBlock) -and
            $outer.Clauses.Count -eq 1 -and
            ($outer.Clauses[0].Item1.Extent.Text -replace '\s', '') -ceq 'Test-AgentBrokerPayloadExempt-DeclaredVersion$agentBrokerDeclared-CommittedSha256$committedAgentBrokerSha256-Baselines(Get-LegacyModuleZipBaselines)'
    }
    # Offsets are compared on the same source text, so the decision sits after the list is created and before the one throw.
    $wired = $wired -and $final.Wired -and $final.Declaration.Extent.EndOffset -lt $statement.Extent.StartOffset -and
        $statement.Extent.EndOffset -lt $final.Statement.Extent.StartOffset
    return [pscustomobject]@{ Wired = [bool]$wired; Statement = $statement; Final = $final.Statement }
}
# The decision, then the actual final throw, in one child scope over a fresh verdict list.
function Invoke-FreshnessMainDecision($Decision, [int]$Count) {
    $problems = @(); if ($Count) { $problems = @('synthetic refusal') }
    $stampVerdict = [pscustomobject]@{ Problems = $problems }
    $agentBrokerVersionRequiresStamps = $true; $agentBrokerDeclared = '1.10.4'; $committedAgentBrokerSha256 = '0' * 64
    $sourceLinkOffenders = $problems; $legacyWithoutSourceLink = $problems
    $verdicts = New-Object 'Collections.Generic.List[string]'
    $text = $Decision.Statement.Extent.Text
    if ($null -ne $Decision.Final) { $text += "`n" + $Decision.Final.Extent.Text }
    return (Get-ThrownMessage { & ([scriptblock]::Create($text)) 6>$null })
}
$mainSource = [IO.File]::ReadAllText($freshnessPath)
$mainPrefixes = @{
    'PAYLOAD' = 'AGENTBROKER_PAYLOAD_UNBOUND:'
    'SOURCELINK' = '1 published DLL(s) outside the LEGACY_PRESERVED set carry a SourceLink record'
    'LEGACY' = 'WITNESS failed: LEGACY_PRESERVED '
}
foreach ($mainKind in @('PAYLOAD', 'SOURCELINK', 'LEGACY')) {
    $decision = Get-FreshnessMainDecision $mainSource $mainKind
    Invoke-Case ('G4_MAIN_' + $mainKind + '_WIRED') 'the actual refusal is in its unconditional main-body position, before the one final throw' {
        $decision.Wired
    }
    Invoke-Case ('G4_MAIN_' + $mainKind + '_HEALTHY') 'zero findings add no verdict, so the actual final throw does not throw' {
        $null -eq (Invoke-FreshnessMainDecision $decision 0)
    }
    Invoke-Case ('G4_MAIN_' + $mainKind + '_REFUSES') 'a real finding reaches the actual named refusal, carried by the actual final throw' {
        $message = Invoke-FreshnessMainDecision $decision 1
        $null -ne $message -and $message.StartsWith($mainPrefixes[$mainKind], [StringComparison]::Ordinal)
    }
    Invoke-Case ('G4_MAIN_' + $mainKind + '_VERDICT_CONTROL') 'dropping the actual verdict loses the refusal and would fail the preceding check' {
        $before = $decision.Statement.Extent.Text
        if ([regex]::Matches($before, [regex]::Escape('$verdicts.Add(')).Count -ne 1) { return $false }
        $variant = $mainSource.Replace($before, $before.Replace('$verdicts.Add(', '$null = ('))
        $changed = Get-FreshnessMainDecision $variant $mainKind
        $changed.Wired -and $null -eq (Invoke-FreshnessMainDecision $changed 1)
    }
    Invoke-Case ('G4_MAIN_' + $mainKind + '_CONDITIONAL_CONTROL') 'wrapping the refusal in if(false) fails the main-body wiring assertion' {
        $before = $decision.Statement.Extent.Text
        $variant = $mainSource.Replace($before, ('if ($false) { ' + $before + ' }'))
        -not (Get-FreshnessMainDecision $variant $mainKind).Wired
    }
}
Invoke-Case 'G4_MAIN_PAYLOAD_EXEMPTION_CONTROL' 'an always-true exemption condition cannot hide the refusal behind an unreachable else' {
    $decision = Get-FreshnessMainDecision $mainSource 'PAYLOAD'
    $condition = $decision.Statement.Parent.Parent.Clauses[0].Item1.Extent.Text
    $variant = $mainSource.Replace($condition, ('$true -or (' + $condition + ')'))
    -not (Get-FreshnessMainDecision $variant 'PAYLOAD').Wired
}
# The one final throw itself, and the three ways to lose a collected refusal after its decision: a throw of the list
# restored EARLY (the shape before N-bd-w14-review-06, which hid every later section), the list cleared before the
# throw, and the throw removed. Each must fail the wiring, and the cleared and removed ones must also lose the
# actual SourceLink refusal.
$finalThrow = Get-FreshnessFinalThrow $mainSource
Invoke-Case 'G4_FINAL_THROW_WIRED' 'the one final throw of the verdict list is the last statement, after the list is created once and never shrunk' {
    $finalThrow.Wired
}
Invoke-Case 'G4_FINAL_THROW_EARLY_CONTROL' 'a throw of the verdict list restored after the freshness verdicts fails the final-throw wiring' {
    $anchor = 'Write-Host "All $($ids.Count) published module payload(s) are current with their source."'
    if ($mainSource.IndexOf($anchor, [StringComparison]::Ordinal) -lt 0) { return $false }
    $variant = $mainSource.Replace($anchor, ($anchor + "`n}`nif (`$verdicts.Count -gt 0) {`n    throw (`$verdicts -join ' ')"))
    $changed = Get-FreshnessFinalThrow $variant
    -not $changed.Wired -and -not (Get-FreshnessMainDecision $variant 'SOURCELINK').Wired
}
Invoke-Case 'G4_FINAL_THROW_CLEARED_CONTROL' 'clearing the verdict list before the final throw fails the final-throw and the decision wiring' {
    $variant = $mainSource.Insert($finalThrow.Statement.Extent.StartOffset, ('$verdicts.Clear()' + "`n"))
    -not (Get-FreshnessFinalThrow $variant).Wired -and -not (Get-FreshnessMainDecision $variant 'SOURCELINK').Wired
}
Invoke-Case 'G4_FINAL_THROW_REMOVED_CONTROL' 'removing the final throw fails the wiring and loses the actual SourceLink refusal' {
    $node = $finalThrow.Statement
    $variant = $mainSource.Remove($node.Extent.StartOffset, $node.Extent.EndOffset - $node.Extent.StartOffset)
    $changed = Get-FreshnessMainDecision $variant 'SOURCELINK'
    -not $changed.Wired -and $null -eq (Invoke-FreshnessMainDecision $changed 1)
}

# Feed actual ZIP bytes through the actual aggregation loop and all intervening main statements,
# rather than supplying the decisions with already-populated finding lists. Discovery and the
# unrelated recency/Fortunes sections remain outside this focused pipeline. The span ends at the legacy
# WITNESS and is followed by the actual final throw (N-bd-w14-review-06), over a fresh verdict list.
function Get-FreshnessPrivacyPipeline([string]$Source) {
    $tokens = $null; $errors = $null
    $root = [Management.Automation.Language.Parser]::ParseInput($Source, [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw 'FRESHNESS_RULES_PIPELINE_SOURCE_PARSE' }
    $loops = @($root.FindAll({ param($n)
        $n -is [Management.Automation.Language.ForEachStatementAst] -and $n.Variable.VariablePath.UserPath -ceq 'bpZip' -and
        $n.Condition.Extent.Text -ceq '$buildPathZips'
    }, $true))
    $sourceLink = Get-FreshnessMainDecision $Source 'SOURCELINK'
    $legacy = Get-FreshnessMainDecision $Source 'LEGACY'
    if ($loops.Count -ne 1 -or $null -eq $sourceLink.Statement -or $null -eq $legacy.Statement -or $null -eq $legacy.Final) {
        return [pscustomobject]@{ Wired=$false; Span=''; Final=''; Loop=$null; SourceLinkAdd=$null; LegacyAdd=$null }
    }
    $loop = $loops[0]
    $slAdds = @($loop.Body.Statements | Where-Object {
        $_ -is [Management.Automation.Language.ForEachStatementAst] -and $_.Variable.VariablePath.UserPath -ceq 'slO' -and
        $_.Condition.Extent.Text -ceq '$bpVerdict.SourceLinkOffenders' -and $_.Body.Statements.Count -eq 1 -and
        ($_.Body.Statements[0].Extent.Text -replace '\s', '') -ceq '$sourceLinkOffenders.Add($slO)'
    })
    $legacyBranches = @($loop.Body.Statements | Where-Object {
        $_ -is [Management.Automation.Language.IfStatementAst] -and $_.Clauses.Count -eq 1 -and
        $_.Clauses[0].Item1.Extent.Text -ceq '$bpVerdict.Legacy' -and $null -eq $_.ElseClause
    })
    $legacyAdds = @()
    if ($legacyBranches.Count -eq 1) {
        $legacyAdds = @($legacyBranches[0].Clauses[0].Item2.Statements | Where-Object {
            $_ -is [Management.Automation.Language.IfStatementAst] -and $_.Clauses.Count -eq 1 -and $null -eq $_.ElseClause -and
            $_.Clauses[0].Item1.Extent.Text -ceq '$bpVerdict.LegacyWitnessFailed' -and $_.Clauses[0].Item2.Statements.Count -eq 1 -and
            ($_.Clauses[0].Item2.Statements[0].Extent.Text -replace '\s', '') -ceq '$legacyWithoutSourceLink.Add($bpVerdict.Name)'
        })
    }
    $ordered = $loop.Extent.EndOffset -lt $sourceLink.Statement.Extent.StartOffset -and
        $sourceLink.Statement.Extent.EndOffset -lt $legacy.Statement.Extent.StartOffset
    $wired = [object]::ReferenceEquals($loop.Parent, $root.EndBlock) -and $sourceLink.Wired -and $legacy.Wired -and
        $ordered -and $slAdds.Count -eq 1 -and $legacyAdds.Count -eq 1
    $span = if ($ordered) { $Source.Substring($loop.Extent.StartOffset, $legacy.Statement.Extent.EndOffset - $loop.Extent.StartOffset) } else { '' }
    return [pscustomobject]@{ Wired=[bool]$wired; Span=$span; Final=$legacy.Final.Extent.Text; Loop=$loop; SourceLinkAdd=if ($slAdds.Count -eq 1) { $slAdds[0] } else { $null }; LegacyAdd=if ($legacyAdds.Count -eq 1) { $legacyAdds[0] } else { $null } }
}
function Invoke-FreshnessPrivacyPipeline($Pipeline, [string]$Kind) {
    if ([string]::IsNullOrEmpty($Pipeline.Span)) { throw 'FRESHNESS_RULES_PIPELINE_SPAN_REQUIRED' }
    $parent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
    $directory = Join-Path $parent ('dac-freshness-rules-' + [Guid]::NewGuid().ToString('N'))
    try {
        Invoke-FixtureIo 'create the privacy pipeline fixture' { [void][IO.Directory]::CreateDirectory($directory) }
        $chosen = if ($Kind -in @('SOURCELINK', 'LEGACY_SOURCELINK')) { $sourceLinkZip } else { $cleanZip }
        $path = Join-Path $directory 'fixture.zip'
        Invoke-FixtureIo 'write the privacy pipeline zip' { [IO.File]::WriteAllBytes($path, $chosen) }
        $buildPathZips = @((Get-Item -LiteralPath $path))
        $legacyBaselines = if ($Kind -in @('LEGACY', 'LEGACY_SOURCELINK')) { Get-Baseline 'fixture.zip' $chosen } else { $unrelated }
        $buildPathPattern = $codeViewPattern
        $zipVerdicts = New-Object 'Collections.Generic.List[object]'
        $legacyPreserved = New-Object 'Collections.Generic.List[object]'
        $sourceLinkOffenders = New-Object 'Collections.Generic.List[string]'
        $legacyWithoutSourceLink = New-Object 'Collections.Generic.List[string]'
        $buildPathOffenders = New-Object 'Collections.Generic.List[string]'
        $moduleKitWithoutEmbeddedPdb = New-Object 'Collections.Generic.List[string]'
        $verdicts = New-Object 'Collections.Generic.List[string]'
        $buildPathCount = 0; $buildPathDlls = 0; $embeddedPdbCount = 0; $embeddedDocumentCount = 0
        $text = $Pipeline.Span
        if (-not [string]::IsNullOrEmpty($Pipeline.Final)) { $text += "`n" + $Pipeline.Final }
        return (Get-ThrownMessage { & ([scriptblock]::Create($text)) 6>$null })
    } finally { Remove-FixtureRepository -Path $directory -Parent $parent }
}
$pipeline = Get-FreshnessPrivacyPipeline $mainSource
Invoke-Case 'G5_AGGREGATION_WIRED' 'the real main loop directly aggregates SourceLink and legacy witness verdicts before their decisions' { $pipeline.Wired }
foreach ($kind in @('CLEAN', 'SOURCELINK', 'LEGACY', 'LEGACY_SOURCELINK')) {
    Invoke-Case ('G5_AGGREGATION_' + $kind) 'actual synthetic ZIP verdicts reach the actual main aggregation, decisions and final throw' {
        $message = Invoke-FreshnessPrivacyPipeline $pipeline $kind
        if ($kind -eq 'SOURCELINK') { return $null -ne $message -and $message.StartsWith($mainPrefixes['SOURCELINK'], [StringComparison]::Ordinal) }
        if ($kind -eq 'LEGACY') { return $null -ne $message -and $message.StartsWith($mainPrefixes['LEGACY'], [StringComparison]::Ordinal) }
        return $null -eq $message
    }
}
foreach ($kind in @('SOURCELINK', 'LEGACY')) {
    Invoke-Case ('G5_AGGREGATION_' + $kind + '_OMITTED_CONTROL') 'omitting the real aggregation loses its actual ZIP-driven refusal and its direct wiring' {
        $node = if ($kind -eq 'SOURCELINK') { $pipeline.SourceLinkAdd } else { $pipeline.LegacyAdd }
        $variant = $mainSource.Remove($node.Extent.StartOffset, $node.Extent.EndOffset - $node.Extent.StartOffset)
        $changed = Get-FreshnessPrivacyPipeline $variant
        -not $changed.Wired -and $null -eq (Invoke-FreshnessPrivacyPipeline $changed $kind)
    }
    Invoke-Case ('G5_AGGREGATION_' + $kind + '_CLEARED_CONTROL') 'clearing a finding list between the loop and its decision loses the actual ZIP-driven refusal' {
        $decision = Get-FreshnessMainDecision $mainSource $kind
        $clear = if ($kind -eq 'SOURCELINK') { '$sourceLinkOffenders.Clear()' } else { '$legacyWithoutSourceLink.Clear()' }
        $variant = $mainSource.Insert($decision.Statement.Extent.StartOffset, ($clear + "`n"))
        $changed = Get-FreshnessPrivacyPipeline $variant
        $changed.Wired -and $null -eq (Invoke-FreshnessPrivacyPipeline $changed $kind)
    }
}
Invoke-Case 'G5_AGGREGATION_CONDITIONAL_CONTROL' 'an optional or false main loop cannot supply the unconditional decisions' {
    $node = $pipeline.Loop
    $variant = $mainSource.Remove($node.Extent.StartOffset, $node.Extent.EndOffset - $node.Extent.StartOffset).Insert($node.Extent.StartOffset, ('if ($false) { ' + $node.Extent.Text + ' }'))
    -not (Get-FreshnessPrivacyPipeline $variant).Wired
}

# ===================================================================================================
# G6: step 11 merge rulings
# ===================================================================================================
# PKG-1: LEGACY_PRESERVED exempts the build-identity Source Link finding only, keyed on the freshness script's own
# verdict (name AND exact SHA-256). PKG-2: the CustomDebugInformation reader refuses a PDB without #Pdb instead of
# sizing its rows from zero type-system counts. Seven legs (RESOLUTION-packaging.md, "Proposed mutation cases"), then
# their killing controls in the G4/G5 form: each control applies one mutation to the source text IN MEMORY, defines the
# mutated function or source in its own scope, and requires the leg it names to fail there. Nothing is written.
$g6SourceLinkKind = 'a Source Link record in the embedded PDB'
$g6ProfileKind = 'a user-profile path in the DLL bytes (ASCII)'
$g6Baselines = Get-Baseline 'fixture.zip' $sourceLinkZip
# Each leg is kept in a variable so its control runs the same block. PowerShell scopes are dynamic, so a function or
# a $mainSource defined in the control's scope is what the leg sees.
$g6LegacyExemptsSourceLink = {
    $legacy = (Get-Verdict 'fixture.zip' $sourceLinkZip $g6Baselines).Legacy
    $kept = @(Select-BuildIdentityFindings -Findings @($g6SourceLinkKind) -Legacy $legacy)
    $legacy -and $kept.Count -eq 0
}
$g6LegacyKeepsOtherKinds = {
    $kept = @(Select-BuildIdentityFindings -Findings @($g6SourceLinkKind, $g6ProfileKind) -Legacy $true)
    $kept.Count -eq 1 -and $kept[0] -ceq $g6ProfileKind
}
$g6OneByteChanged = {
    $changed = [byte[]]$sourceLinkZip.Clone()
    $changed[0] = $changed[0] -bxor 1
    $legacy = Test-LegacyModuleZip $g6Baselines 'fixture.zip' (Get-Sha256Hex $changed)
    $kept = @(Select-BuildIdentityFindings -Findings @($g6SourceLinkKind) -Legacy $legacy)
    -not $legacy -and $kept.Count -eq 1
}
$g6OtherName = {
    $legacy = (Get-Verdict 'other.zip' $sourceLinkZip $g6Baselines).Legacy
    $kept = @(Select-BuildIdentityFindings -Findings @($g6SourceLinkKind) -Legacy $legacy)
    -not $legacy -and $kept.Count -eq 1
}
$g6ExemptionWired = {
    $tokens = $null; $errors = $null
    $root = [Management.Automation.Language.Parser]::ParseInput($mainSource, [ref]$tokens, [ref]$errors)
    $wanted = '$identity.Findings=@(Select-BuildIdentityFindings-Findings$identity.Findings-Legacy$bpVerdict.Legacy)'
    $filters = @($root.FindAll({ param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and
        ($n.Extent.Text -replace '\s', '') -ceq $wanted }, $true))
    $adds = @($root.FindAll({ param($n) $n -is [Management.Automation.Language.ForEachStatementAst] -and
        $n.Variable.VariablePath.UserPath -ceq 'kind' -and $n.Condition.Extent.Text -ceq '$identity.Findings' }, $true))
    $errors.Count -eq 0 -and $filters.Count -eq 1 -and $adds.Count -eq 1 -and
        [object]::ReferenceEquals($filters[0].Parent, $adds[0].Parent) -and
        $filters[0].Extent.EndOffset -lt $adds[0].Extent.StartOffset -and
        [object]::ReferenceEquals($filters[0].Parent.Parent.Parent.Parent.Parent, $root.EndBlock)
}
$g6CdiNeedsPdbStream = {
    $message = Get-ThrownMessage { $null = @(Read-PortablePdbCustomDebugInformation -Pdb (New-SyntheticPortablePdb -DocumentNames $mappedNames -SourceLink)) }
    $null -ne $message -and $message -like '*no #Pdb stream*'
}
$g6NoPdbStreamNoRows = {
    $pdb = New-SyntheticPortablePdb -DocumentNames $mappedNames
    @(Read-PortablePdbCustomDebugInformation -Pdb $pdb).Count -eq 0 -and
        (@(Read-PortablePdbDocumentNames -Pdb $pdb) -join '|') -ceq ($mappedNames -join '|')
}
Invoke-Case 'G6_LEGACY_EXEMPTS_SOURCELINK' 'a legacy zip (exact name and hash) has its Source Link finding exempted' $g6LegacyExemptsSourceLink
Invoke-Case 'G6_LEGACY_KEEPS_OTHER_KINDS' 'a legacy zip still fails on every finding other than the Source Link record' $g6LegacyKeepsOtherKinds
Invoke-Case 'G6_ONE_BYTE_CHANGED' 'the legacy bytes with one byte changed are not history, so the Source Link finding stands' $g6OneByteChanged
Invoke-Case 'G6_OTHER_NAME' 'the legacy bytes under another module name are not history, so the Source Link finding stands' $g6OtherName
Invoke-Case 'G6_EXEMPTION_WIRED' 'the identity pass filters each DLL by its own zip verdict before any finding is added' $g6ExemptionWired
Invoke-Case 'G6_CDI_NEEDS_PDB_STREAM' 'custom debug information rows in a PDB without #Pdb are refused, not sized from zero counts' $g6CdiNeedsPdbStream
Invoke-Case 'G6_NO_PDB_STREAM_NO_ROWS' 'a PDB without #Pdb and without custom debug information still reads (0 records, documents intact)' $g6NoPdbStreamNoRows

# The controls. A mutation's anchor must occur exactly once in the text it edits, so a control cannot pass on text that
# is no longer there; a leg that throws under a mutation has failed, as Invoke-Case reads it.
function Get-G6FunctionText([string]$Source, [string]$Name) {
    $tokens = $null; $errors = $null
    $root = [Management.Automation.Language.Parser]::ParseInput($Source, [ref]$tokens, [ref]$errors)
    if ($errors.Count -ne 0) { throw 'FRESHNESS_RULES_G6_SOURCE_PARSE' }
    $definitions = @($root.FindAll({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $Name }, $true))
    if ($definitions.Count -ne 1) { throw ('FRESHNESS_RULES_G6_FUNCTION: expected exactly one function ' + $Name) }
    return $definitions[0].Extent.Text
}
function Get-G6Variant([string]$Text, [string]$Before, [string]$After) {
    $at = $Text.IndexOf($Before, [StringComparison]::Ordinal)
    if ($at -lt 0 -or $Text.IndexOf($Before, $at + 1, [StringComparison]::Ordinal) -ge 0) {
        throw 'FRESHNESS_RULES_G6_CONTROL_ANCHOR: a control''s mutation anchor does not occur exactly once'
    }
    return $Text.Replace($Before, $After)
}
function Test-G6Leg([scriptblock]$Leg) {
    try { return [bool](@(& $Leg) | Select-Object -Last 1) }
    catch { return $false }
}
$g6SelectText = Get-G6FunctionText $mainSource 'Select-BuildIdentityFindings'
$g6CdiText = Get-G6FunctionText ([IO.File]::ReadAllText($libraryPath)) 'Read-PortablePdbCustomDebugInformation'
$g6IdentityFilter = '        $identity.Findings = @(Select-BuildIdentityFindings -Findings $identity.Findings -Legacy $bpVerdict.Legacy)'
Invoke-Case 'G6_CONTROL_LEGACY_IGNORED' 'Select-BuildIdentityFindings returning every finding whatever -Legacy says fails G6_LEGACY_EXEMPTS_SOURCELINK' {
    . ([scriptblock]::Create((Get-G6Variant $g6SelectText 'if (-not $Legacy) { return @($Findings) }' 'return @($Findings)')))
    -not (Test-G6Leg $g6LegacyExemptsSourceLink)
}
Invoke-Case 'G6_CONTROL_LEGACY_EXEMPTS_ALL' 'Select-BuildIdentityFindings dropping every finding of a legacy zip fails G6_LEGACY_KEEPS_OTHER_KINDS' {
    . ([scriptblock]::Create((Get-G6Variant $g6SelectText 'return @(@($Findings) | Where-Object { $_ -cne ''a Source Link record in the embedded PDB'' })' 'return @()')))
    -not (Test-G6Leg $g6LegacyKeepsOtherKinds)
}
Invoke-Case 'G6_CONTROL_VERDICT_IGNORED' 'an identity pass that passes -Legacy $true for every zip fails G6_EXEMPTION_WIRED' {
    $mainSource = Get-G6Variant $mainSource '-Findings $identity.Findings -Legacy $bpVerdict.Legacy)' '-Findings $identity.Findings -Legacy $true)'
    -not (Test-G6Leg $g6ExemptionWired)
}
Invoke-Case 'G6_CONTROL_FILTER_REMOVED' 'an identity pass with the exemption filter deleted fails G6_EXEMPTION_WIRED' {
    $mainSource = Get-G6Variant $mainSource $g6IdentityFilter ''
    -not (Test-G6Leg $g6ExemptionWired)
}
Invoke-Case 'G6_CONTROL_CDI_SIZED_WITHOUT_PDB' 'a CustomDebugInformation reader without the #Pdb refusal fails G6_CDI_NEEDS_PDB_STREAM' {
    . ([scriptblock]::Create((Get-G6Variant $g6CdiText 'if ($table.Rows -gt 0 -and -not $layout.TypeSystemRowsKnown) {' 'if ($false) {')))
    -not (Test-G6Leg $g6CdiNeedsPdbStream)
}
# Two more than the five RESOLUTION-packaging.md proposes, so every G6 leg has a control: its "one byte changed" and
# "another name" legs are not killed by any of the five (each reads Select-BuildIdentityFindings with -Legacy false,
# which the five leave alone), nor is the no-rows leg.
Invoke-Case 'G6_CONTROL_EVERY_ZIP_EXEMPTED' 'Select-BuildIdentityFindings exempting the Source Link finding of every zip fails G6_ONE_BYTE_CHANGED and G6_OTHER_NAME' {
    . ([scriptblock]::Create((Get-G6Variant $g6SelectText 'if (-not $Legacy) { return @($Findings) }' 'if ($false) { return @($Findings) }')))
    -not (Test-G6Leg $g6OneByteChanged) -and -not (Test-G6Leg $g6OtherName)
}
Invoke-Case 'G6_CONTROL_REFUSED_WITHOUT_ROWS' 'a #Pdb refusal that ignores the row count fails G6_NO_PDB_STREAM_NO_ROWS' {
    . ([scriptblock]::Create((Get-G6Variant $g6CdiText 'if ($table.Rows -gt 0 -and -not $layout.TypeSystemRowsKnown) {' 'if (-not $layout.TypeSystemRowsKnown) {')))
    -not (Test-G6Leg $g6NoPdbStreamNoRows)
}

# ---- lane bl/e ----
# RV: THE NEWEST PUBLISHED RELEASE (N-bd-w2-packaging-ci-1-01, decision 189 option (a)). packaging\ReleaseVersions.ps1,
# dot-sourced as the two packaging scripts load it, fed synthetic release and tag lists: the published list wins over a
# newer tag whose release failed; a local run whose gh cannot answer is DEGRADED and falls back to the newest tag, saying
# so; CI refuses an unreadable list; and neither source readable refuses. No gh or git runs here.
# Codex's review of lane E (14ca9b52): a list gh DID return with no published app release is an answer, not an outage, so
# it is refused in CI and locally alike, with usable local tags beside it; and the repository read is the one the
# catalog's release link names, whatever GITHUB_REPOSITORY says.
$releaseLibraryPath = Join-Path $RepoRoot 'packaging\ReleaseVersions.ps1'
. $releaseLibraryPath
Write-Host ('LOADED packaging/ReleaseVersions.ps1 sha256 ' + (Get-Sha256Hex ([IO.File]::ReadAllBytes($releaseLibraryPath))))
$rvTags = { param($root) [pscustomobject]@{ Ok = $true; Tags = @('v1.11.2', 'v1.13.0', 'v1.12.0', 'vnext') } }
$rvPublished = { param($repo) [pscustomobject]@{ Ok = $true; Complete = $true; Reason = ''; Tags = @('v1.11.2', 'v1.12.0') } }
$rvNoGh = { param($repo) [pscustomobject]@{ Ok = $false; Complete = $false; Reason = 'gh is not on PATH'; Tags = @() } }
$rvEmpty = { param($repo) [pscustomobject]@{ Ok = $true; Complete = $true; Reason = ''; Tags = @() } }
$rvNoTags = { param($root) [pscustomobject]@{ Ok = $true; Tags = @() } }
Invoke-Case 'RV_PUBLISHED_WINS' 'a v1.13.0 tag whose release failed loses to the newest published release, v1.12.0' {
    $r = Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $true -ListReleases $rvPublished -ListTags $rvTags
    $r.Version -eq [version]'1.12.0' -and -not $r.Degraded -and $r.Source -clike '*published release of bigfnj/desktop-ai-companion*'
}
Invoke-Case 'RV_LOCAL_DEGRADES_TO_TAGS' 'a local run whose gh cannot answer says DEGRADED and takes the newest local v* tag' {
    $r = Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $false -ListReleases $rvNoGh -ListTags $rvTags 3>$null
    $r.Version -eq [version]'1.13.0' -and $r.Degraded -and $r.Source -ceq 'the newest local v* tag, DEGRADED: gh is not on PATH'
}
Invoke-Case 'RV_CI_REFUSES_UNREADABLE' 'CI refuses when the published releases cannot be read, rather than trusting tags' {
    $m = Get-ThrownMessage { Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $true -ListReleases $rvNoGh -ListTags $rvTags }
    $null -ne $m -and $m.StartsWith('PUBLISHED_RELEASES_UNREADABLE: ', [StringComparison]::Ordinal) -and $m.Contains('gh is not on PATH')
}
Invoke-Case 'RV_EMPTY_ANSWER_REFUSED' 'an empty Releases list gh answered is refused in CI and locally, though usable local tags stand beside it' {
    $ci = Get-ThrownMessage { Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $true -ListReleases $rvEmpty -ListTags $rvTags }
    $local = Get-ThrownMessage { Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $false -ListReleases $rvEmpty -ListTags $rvTags 3>$null }
    $null -ne $ci -and $ci.StartsWith('NO_PUBLISHED_APP_RELEASE: ', [StringComparison]::Ordinal) -and
        $null -ne $local -and $local.StartsWith('NO_PUBLISHED_APP_RELEASE: ', [StringComparison]::Ordinal)
}
Invoke-Case 'RV_NON_APP_ANSWER_REFUSED' 'a Releases list holding only non-app tags is refused locally, though usable local tags stand beside it' {
    $rvNonApp = { param($repo) [pscustomobject]@{ Ok = $true; Complete = $true; Reason = ''; Tags = @('agentbroker-1.9.0', 'vnext', 'notes') } }
    $m = Get-ThrownMessage { Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $false -ListReleases $rvNonApp -ListTags $rvTags 3>$null }
    $null -ne $m -and $m.StartsWith('NO_PUBLISHED_APP_RELEASE: ', [StringComparison]::Ordinal)
}
Invoke-Case 'RV_ONE_REPOSITORY' 'the Releases list is read from the repository the catalog''s release link names, even with GITHUB_REPOSITORY naming a fork' {
    $saved = $env:GITHUB_REPOSITORY
    $script:rvAsked = $null
    try {
        $env:GITHUB_REPOSITORY = 'synthetic/fork'
        $r = Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $true -ListTags $rvTags -ListReleases {
            param($repo) $script:rvAsked = $repo; [pscustomobject]@{ Ok = $true; Complete = $true; Reason = ''; Tags = @('v1.12.0') } }
    }
    finally { if ($null -eq $saved) { Remove-Item Env:GITHUB_REPOSITORY -ErrorAction SilentlyContinue } else { $env:GITHUB_REPOSITORY = $saved } }
    $script:rvAsked -ceq 'bigfnj/desktop-ai-companion' -and (Get-ReleasePageUrl) -ceq ('https://github.com/' + $script:rvAsked + '/releases') -and
        $r.Source -clike ('*' + $script:rvAsked + '*')
}
Invoke-Case 'RV_NOTHING_READABLE_REFUSES' 'a local run with no readable releases and no v* tag refuses instead of guessing' {
    $m = Get-ThrownMessage { Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $false -ListReleases $rvNoGh -ListTags $rvNoTags 3>$null }
    $null -ne $m -and $m.StartsWith('Coverage narrowed silently: ', [StringComparison]::Ordinal)
}
Invoke-Case 'RV_GH_LINES_READ_PER_TAG' 'gh''s paged answer reads as one page per [count] line and one tag per other line under this PowerShell, blank lines and CRLF dropped' {
    $read = ConvertFrom-ReleasePageLines "[2]`r`nv1.12.0`r`nv1.11.2`n`n[1]`nv1.11.1`n"
    $one = ConvertFrom-ReleasePageLines 'v1.12.0'
    $read.Pages -eq 2 -and (@($read.Tags) -join '|') -ceq 'v1.12.0|v1.11.2|v1.11.1' -and $one.Pages -eq 0 -and
        (@($one.Tags) -join '|') -ceq 'v1.12.0' -and (Select-NewestVersionTag @($read.Tags)) -eq [version]'1.12.0'
}
# Codex's round-2 review (c85e1e74): the list is read to exhaustion, and a list a reader says is INCOMPLETE is said to be so,
# never answered with "publish a release" (an older app release may sit past the part that was read) nor trusted for the
# newest (a later page can hold a higher version), in CI and locally alike.
Invoke-Case 'RV_INCOMPLETE_SAID_NOT_PUBLISH' 'an incomplete list holding no app release is refused as incomplete, not with "publish a release"' {
    $rvPartial = { param($repo) [pscustomobject]@{ Ok = $true; Complete = $false; Reason = 'stopped after 100 releases'; Tags = @('notes') } }
    $m = Get-ThrownMessage { Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $false -ListReleases $rvPartial -ListTags $rvTags 3>$null }
    $null -ne $m -and $m.StartsWith('RELEASE_LIST_INCOMPLETE: ', [StringComparison]::Ordinal) -and -not $m.Contains('Publish the release')
}
Invoke-Case 'RV_INCOMPLETE_NOT_TRUSTED_FOR_NEWEST' 'an incomplete list holding an app release is refused too, since a later page can hold a higher version' {
    $rvPartialApp = { param($repo) [pscustomobject]@{ Ok = $true; Complete = $false; Reason = 'stopped after 100 releases'; Tags = @('v1.12.0') } }
    $m = Get-ThrownMessage { Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $true -ListReleases $rvPartialApp -ListTags $rvTags }
    $null -ne $m -and $m.StartsWith('RELEASE_LIST_INCOMPLETE: ', [StringComparison]::Ordinal)
}
Invoke-Case 'RV_UNSAID_COMPLETENESS_IS_INCOMPLETE' 'a reader that does not say whether its list is complete is taken as incomplete' {
    $rvSilent = { param($repo) [pscustomobject]@{ Ok = $true; Reason = ''; Tags = @('v1.12.0') } }
    $m = Get-ThrownMessage { Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $false -ListReleases $rvSilent -ListTags $rvTags 3>$null }
    $null -ne $m -and $m.StartsWith('RELEASE_LIST_INCOMPLETE: ', [StringComparison]::Ordinal)
}
Invoke-Case 'RV_CI_DECIDED_BY_ENVIRONMENT' 'with no explicit choice, GITHUB_ACTIONS=true makes the unreadable list a refusal (WITNESS: unset, it degrades)' {
    $saved = $env:GITHUB_ACTIONS
    try {
        $env:GITHUB_ACTIONS = 'true'
        $ci = Get-ThrownMessage { Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -ListReleases $rvNoGh -ListTags $rvTags }
        Remove-Item Env:GITHUB_ACTIONS -ErrorAction SilentlyContinue
        $local = Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -ListReleases $rvNoGh -ListTags $rvTags 3>$null
    }
    finally { if ($null -eq $saved) { Remove-Item Env:GITHUB_ACTIONS -ErrorAction SilentlyContinue } else { $env:GITHUB_ACTIONS = $saved } }
    $null -ne $ci -and $ci.StartsWith('PUBLISHED_RELEASES_UNREADABLE: ', [StringComparison]::Ordinal) -and $local.Degraded
}
# THE NATIVE READER, PAGE BY PAGE (Codex's round-3 review, 4ff79e4a). Read-PublishedReleaseTags runs its own native call
# against a stand-in gh, a .cmd under TEMP that prints what gh's paged jq answer prints ([<items>] per page, then that page's
# published tags) and exits with a chosen code. Page 1 read and page 2 failed was taken as "unreadable" and, locally, a
# local tag stood in; it is a partly read list, RELEASE_LIST_INCOMPLETE in CI and locally. A page whose releases are all
# drafts or pre-releases still counts as read. Only a gh that reads no page at all keeps the documented local fallback.
$script:rvFakeRoot = Join-Path ([IO.Path]::GetTempPath()) ('dai-rv-gh-' + [guid]::NewGuid().ToString('N'))
function New-RvFakeGh([string]$Name, [string[]]$Lines, [int]$Exit) {
    $dir = Join-Path $script:rvFakeRoot $Name
    [void][IO.Directory]::CreateDirectory($dir)
    $path = Join-Path $dir 'gh.cmd'
    $body = @('@echo off') + @($Lines | ForEach-Object { 'echo ' + $_ }) + @('exit /b ' + $Exit)
    [IO.File]::WriteAllText($path, (($body -join "`r`n") + "`r`n"), (New-Object Text.ASCIIEncoding))
    return $path
}
try {
    $rvLaterFails = New-RvFakeGh 'later-page-fails' @('[100]', 'v1.12.0', 'notes') 1
    $rvFilteredThenFails = New-RvFakeGh 'filtered-page-then-fails' @('[100]') 1
    $rvFilteredThenEnds = New-RvFakeGh 'filtered-page-then-ends' @('[100]', '[3]', 'v1.12.0') 0
    $rvNoPage = New-RvFakeGh 'no-page' @() 1
    Invoke-Case 'RV_NATIVE_LATER_PAGE_FAILS' 'gh that read page 1 and failed on page 2 is a partly read list: RELEASE_LIST_INCOMPLETE in CI and locally, no local tag standing in' {
        $read = Read-PublishedReleaseTags 'synthetic/repo' -GhPath $rvLaterFails
        $reader = { param($repo) Read-PublishedReleaseTags $repo -GhPath $rvLaterFails }
        $local = Get-ThrownMessage { Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $false -ListReleases $reader -ListTags $rvTags 3>$null }
        $ci = Get-ThrownMessage { Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $true -ListReleases $reader -ListTags $rvTags }
        $read.Ok -and -not $read.Complete -and $read.Pages -eq 1 -and (@($read.Tags) -join '|') -ceq 'v1.12.0|notes' -and
            $null -ne $local -and $local.StartsWith('RELEASE_LIST_INCOMPLETE: ', [StringComparison]::Ordinal) -and $local.Contains('after 1 page(s) (exit 1)') -and
            $null -ne $ci -and $ci.StartsWith('RELEASE_LIST_INCOMPLETE: ', [StringComparison]::Ordinal)
    }
    Invoke-Case 'RV_NATIVE_FILTERED_PAGE_COUNTS' 'a page whose releases were all filtered out still counts as read: then a failure is incomplete, and a full read names the newest' {
        $partial = Read-PublishedReleaseTags 'synthetic/repo' -GhPath $rvFilteredThenFails
        $local = Get-ThrownMessage { Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $false -ListTags $rvTags -ListReleases {
            param($repo) Read-PublishedReleaseTags $repo -GhPath $rvFilteredThenFails } 3>$null }
        $whole = Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $true -ListTags $rvTags -ListReleases {
            param($repo) Read-PublishedReleaseTags $repo -GhPath $rvFilteredThenEnds }
        $partial.Ok -and -not $partial.Complete -and $partial.Pages -eq 1 -and @($partial.Tags).Count -eq 0 -and
            $null -ne $local -and $local.StartsWith('RELEASE_LIST_INCOMPLETE: ', [StringComparison]::Ordinal) -and
            $whole.Version -eq [version]'1.12.0' -and -not $whole.Degraded
    }
    Invoke-Case 'RV_NATIVE_NO_PAGE_IS_UNREADABLE' 'gh that read no page keeps the documented fallback: DEGRADED to the newest local tag locally, PUBLISHED_RELEASES_UNREADABLE in CI' {
        $reader = { param($repo) Read-PublishedReleaseTags $repo -GhPath $rvNoPage }
        $local = Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $false -ListReleases $reader -ListTags $rvTags 3>$null
        $ci = Get-ThrownMessage { Get-NewestPublishedRelease -RepoRoot 'C:\synthetic' -RequireReleases $true -ListReleases $reader -ListTags $rvTags }
        $local.Degraded -and $local.Version -eq [version]'1.13.0' -and $local.Source.Contains('before any page (exit 1)') -and
            $null -ne $ci -and $ci.StartsWith('PUBLISHED_RELEASES_UNREADABLE: ', [StringComparison]::Ordinal)
    }
}
finally {
    if ([IO.Directory]::Exists($script:rvFakeRoot)) { [IO.Directory]::Delete($script:rvFakeRoot, $true) }
}

function Test-ModuleReaderManagedFailure([string]$Directory, [string]$ReaderPath, $Sample, [string]$ExpectedVersion, $Unsupported, [object[]]$VersionFixtures) {
    # Malformed input goes ONLY to this host. Even a reader with its production catch removed is
    # invoked as a managed method inside an independent catch, never as the process entry point.
    $hostSource = @'
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// The final catch never writes to a potentially closed stream, including on capture/forwarding failures.
try { return Run(args); }
catch (Exception) { return 95; }

static int Run(string[] args)
{
    if (args[0] == "send")
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false)
        };
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location); // The child is always this guarded host.
        start.ArgumentList.Add(args[1]);
        start.ArgumentList.Add(args[2]);
        byte[] bytes = File.ReadAllBytes(args[3]);
        using var child = Process.Start(start) ?? throw new InvalidOperationException();
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        var input = Task.Run(async () => {
            try { await child.StandardInput.BaseStream.WriteAsync(bytes); }
            finally { child.StandardInput.Close(); }
        });
        if (!child.WaitForExit(60000))
        {
            child.Kill(entireProcessTree: true);
            child.WaitForExit(5000);
            return 95;
        }
        if (!Task.WaitAll(new Task[] { stdout, stderr, input }, 5000)) return 95;
        Console.WriteLine(JsonSerializer.Serialize(new { Exit = child.ExitCode, Output = stdout.Result, Error = stderr.Result }));
        return 0;
    }
    if (args[0] == "capture")
    {
        using var bytes = new MemoryStream();
        Console.OpenStandardInput().CopyTo(bytes);
        byte[] data = bytes.ToArray();
        var starts = new List<string>();
        for (int i = 0; i < data.Length; i++)
            if (i == 0 || data[i - 1] == 10)
                starts.Add(Convert.ToHexString(data.AsSpan(i, Math.Min(7, data.Length - i))));
        Console.WriteLine(JsonSerializer.Serialize(new { Starts = starts, Sha256 = Convert.ToHexString(SHA256.HashData(data)) }));
        return 0;
    }
    if (args[0] != "read" && args[0] != "broken-output") return 95;
    TextWriter output = args[0] == "broken-output" ? new BrokenWriter() : Console.Out;
    var capturedOutput = new StringWriter();
    var capturedError = new StringWriter();
    int exitCode;
    try
    {
        Console.SetOut(capturedOutput);
        Console.SetError(capturedError);
        var entry = Assembly.LoadFrom(args[1]).EntryPoint ?? throw new MissingMethodException();
        var result = entry.Invoke(null, entry.GetParameters().Length == 0 ? null : new object[] { Array.Empty<string>() });
        exitCode = result is int code ? code : Environment.ExitCode;
    }
    catch (Exception ex)
    {
        capturedError.WriteLine("TEST_HOST_CAUGHT " + ex.GetBaseException().GetType().Name);
        exitCode = 93;
    }
    try { output.WriteLine(JsonSerializer.Serialize(new { Stdout = capturedOutput.ToString(), Stderr = capturedError.ToString() })); }
    catch (Exception) { return 94; }
    return exitCode;
}

sealed class BrokenWriter : StringWriter
{
    public override void WriteLine(string? value) => throw new IOException("synthetic closed output");
}
'@
    # Normal SDK projects supply the file app's implicit usings. Only its file-app build directives
    # are stripped. The second assembly changes one diagnostic literal and retains its real handler.
    $source = [regex]::Replace([IO.File]::ReadAllText($ReaderPath), '(?m)^#:property [^\r\n]*\r?\n', '')
    $literal = '"MODULE_VERSION_READER_FAILED '
    $changed = $source.Replace($literal, '"CONTROL_WRONG_DIAGNOSTIC ')
    $sources = [ordered]@{ Reader=$source; ChangedReader=$changed; BoundaryHost=$hostSource }
    foreach ($name in $sources.Keys) {
        $folder = [IO.Directory]::CreateDirectory((Join-Path $Directory $name)).FullName
        $references = if ($name -eq 'BoundaryHost') {
            '<ItemGroup><ProjectReference Include="../Reader/Reader.csproj" ReferenceOutputAssembly="false" /><ProjectReference Include="../ChangedReader/ChangedReader.csproj" ReferenceOutputAssembly="false" /></ItemGroup>'
        } else { '' }
        $xml = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>' + $references + '</Project>'
        [IO.File]::WriteAllText((Join-Path $folder ($name + '.csproj')), $xml)
        [IO.File]::WriteAllText((Join-Path $folder 'Program.cs'), $sources[$name])
    }
    [IO.File]::WriteAllText((Join-Path $Directory 'NuGet.Config'), '<configuration><packageSources><clear /></packageSources></configuration>')
    $build = @(& dotnet build (Join-Path $Directory 'BoundaryHost/BoundaryHost.csproj') -c Release --disable-build-servers '-p:UseSharedCompilation=false' '-p:NuGetAudit=false' --nologo)
    if ($LASTEXITCODE -ne 0) { throw ('FRESHNESS_RULES_MODULE_READER_BOUNDARY_BUILD: ' + ($build -join ' ')) }

    $hostDll = Join-Path $Directory 'BoundaryHost/bin/Release/net10.0/BoundaryHost.dll'
    $dotnetExe = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    function New-ReaderInputFile([string]$Name, [string[]]$Lines) {
        $path = Join-Path $Directory $Name
        $text = if ($Lines.Count) { ($Lines -join "`n") + "`n" } else { '' }
        [IO.File]::WriteAllBytes($path, ([Text.UTF8Encoding]::new($false)).GetBytes($text))
        return $path
    }
    function Invoke-ProtectedReader([string]$AssemblyName, [string]$InputPath, [string]$Mode = 'read') {
        $assembly = Join-Path $Directory "$AssemblyName/bin/Release/net10.0/$AssemblyName.dll"
        $output = @(& $dotnetExe $hostDll send $Mode $assembly $InputPath)
        if ($LASTEXITCODE -ne 0 -or $output.Count -ne 1) { throw 'The binary sender did not return its result.' }
        $transfer = $output[0] | ConvertFrom-Json
        if ($transfer.Error -cne '') { throw 'The guarded child wrote outside its captured streams.' }
        $data = if ($transfer.Output.Length) { $transfer.Output | ConvertFrom-Json } else { $null }
        [pscustomobject]@{ Exit=$transfer.Exit; Data=$data }
    }
    function Test-ReaderFailureResult($Result) {
        if ($Result.Exit -ne 1 -or $Result.Data.Stderr -cne ("MODULE_VERSION_READER_FAILED JsonException" + [Environment]::NewLine)) { return $false }
        $lines = @($Result.Data.Stdout -split '\r?\n')
        if ($lines.Count -ne 2 -or $lines[1] -ne '' -or -not $lines[0].StartsWith('MODULE_VERSION ', [StringComparison]::Ordinal)) { return $false }
        $row = $lines[0].Substring(15) | ConvertFrom-Json
        return $row.Id -ceq 'boundary-sample' -and $row.Version -ceq $ExpectedVersion -and $null -eq $row.Error
    }
    $record = [ordered]@{ Id='boundary-sample'; Image=$Sample.Image } | ConvertTo-Json -Compress
    $malformed = New-ReaderInputFile 'malformed.bin' @($record, '{')
    $results = @{}
    Invoke-Case 'MODULE_READER_MANAGED_FAILURE' 'one valid version precedes a single typed diagnostic and an exit of one for malformed JSON' {
        $results.Baseline = Invoke-ProtectedReader 'Reader' $malformed
        Test-ReaderFailureResult $results.Baseline
    }
    Invoke-Case 'MODULE_READER_MANAGED_FAILURE_CONTROL' 'changing only the protected diagnostic fails the same check and preserves the valid record' {
        $wrong = Invoke-ProtectedReader 'ChangedReader' $malformed
        [regex]::Matches($source, [regex]::Escape($literal)).Count -eq 1 -and $wrong.Exit -eq 1 -and $wrong.Data.Stdout -ceq $results.Baseline.Data.Stdout -and
            $wrong.Data.Stderr -ceq ('CONTROL_WRONG_DIAGNOSTIC JsonException' + [Environment]::NewLine) -and -not (Test-ReaderFailureResult $wrong)
    }
    $empty = New-ReaderInputFile 'empty.bin' @()
    Invoke-Case 'MODULE_READER_HOST_ESCAPE' 'the independent guard contains a missing assembly and marks the unexpected exception' {
        $missing = Invoke-ProtectedReader 'MissingReader' $empty
        $missing.Exit -eq 93 -and $missing.Data.Stdout -ceq '' -and $missing.Data.Stderr -ceq ('TEST_HOST_CAUGHT FileNotFoundException' + [Environment]::NewLine)
    }
    Invoke-Case 'MODULE_READER_HOST_OUTPUT_FAILURE' 'a failed envelope write returns a distinct status with no further output' {
        $broken = Invoke-ProtectedReader 'Reader' $empty 'broken-output'
        $broken.Exit -eq 94 -and $null -eq $broken.Data
    }

    $doubleBom = ([string][char]0xFEFF) * 2
    $plain = [ordered]@{ Id='plain'; Image=$Sample.Image } | ConvertTo-Json -Compress
    $later = [ordered]@{ Id='later'; Image=$Sample.Image } | ConvertTo-Json -Compress
    $wire = New-ReaderInputFile 'double-bom.bin' @(($doubleBom + $record), $plain, ($doubleBom + $later))
    Invoke-Case 'MODULE_ZIP_UTF8_BOM' 'the binary receiver sees two UTF-8 BOMs on the first and third records, and all three versions survive' {
        $capture = Invoke-ProtectedReader 'Reader' $wire 'capture'
        $starts = @($capture.Data.Starts)
        if ($capture.Exit -ne 0 -or $capture.Data.Sha256 -cne (Get-FileHash -LiteralPath $wire -Algorithm SHA256).Hash -or
            $starts.Count -ne 3 -or $starts[0] -cne 'EFBBBFEFBBBF7B' -or $starts[1] -cne '7B224964223A22' -or $starts[2] -cne 'EFBBBFEFBBBF7B') { return $false }
        Write-Host ('WITNESS MODULE_ZIP_UTF8_BOM received=' + ($starts -join ',') + ' sha256=' + $capture.Data.Sha256)
        $read = Invoke-ProtectedReader 'Reader' $wire
        if ($read.Exit -ne 0 -or $read.Data.Stderr -cne '') { return $false }
        $rows = @($read.Data.Stdout -split '\r?\n' | Where-Object { $_ } | ForEach-Object {
            if (-not $_.StartsWith('MODULE_VERSION ', [StringComparison]::Ordinal)) { throw 'Unexpected module output' }
            $_.Substring(15) | ConvertFrom-Json
        })
        ($rows.Id -join ',') -ceq 'boundary-sample,plain,later' -and @($rows | Where-Object { $_.Version -cne $ExpectedVersion -or $null -ne $_.Error }).Count -eq 0
    }

    # Exercise the real request serialization, output parser and completeness checks. Only the native
    # dispatch is redirected. No fixture request (including an ordinary one) can launch the raw reader.
    $bad = [pscustomobject]@{ Id='bad-base64'; Image='not-valid-base64!' }
    $after = [pscustomobject]@{ Id='after-errors'; Image=$Sample.Image }
    $dispatch = @{ Calls=0 }
    # Refuse an unreviewed alternate launch command before giving the production batch helper any input.
    $helper = (Get-Command Read-ModulePayloadVersions -CommandType Function).ScriptBlock.Ast
    $native = @($helper.FindAll({ param($n)
        $n -is [Management.Automation.Language.CommandAst] -and
            ($n.GetCommandName() -match '(?:^|[\\/])dotnet(?:\.exe)?$' -or $n.CommandElements.Extent.Text -ccontains '--file')
    }, $true))
    if ($native.Count -ne 1 -or $native[0].GetCommandName() -cne 'dotnet') {
        throw 'Review the test transport for the changed native reader dispatch.'
    }
    Invoke-Case 'MODULE_READER_PER_ID_ERRORS' 'invalid Base64 and unsupported metadata each name their ID and keep the following valid result' {
        function dotnet {
            if ($args.Count -ne 6 -or $args[0] -cne 'run' -or $args[1] -cne '--file' -or
                [IO.Path]::GetFullPath($args[2]) -cne [IO.Path]::GetFullPath($ReaderPath) -or
                ($args[3..5] -join ' ') -cne '--no-launch-profile --disable-build-servers -p:UseSharedCompilation=false') { throw 'Unexpected module reader dispatch' }
            $dispatch.Calls++
            $path = New-ReaderInputFile 'normal-batch.bin' @($input)
            $read = Invoke-ProtectedReader 'Reader' $path
            if ($read.Exit -ne 0 -or $read.Data.Stderr -cne '') { throw 'Guarded per-item batch failed' }
            $read.Data.Stdout -split '\r?\n' | Where-Object { $_ }
        }
        $batch = @($Sample, $bad, $Unsupported) + $VersionFixtures + @($after)
        $facts = Read-ModulePayloadVersions $batch
        $results.Facts = $facts
        $dispatch.Calls -eq 1 -and $facts.Count -eq $batch.Count -and $facts[$Sample.Id].Version -ceq $ExpectedVersion -and
            $null -eq $facts[$bad.Id].Version -and $facts[$bad.Id].Error -ceq 'Unrecognized module version metadata (FormatException).' -and
            $null -eq $facts[$Unsupported.Id].Version -and $facts[$Unsupported.Id].Error -ceq 'Unrecognized module version metadata (InvalidDataException).' -and
            $facts[$after.Id].Version -ceq $ExpectedVersion -and $null -eq $facts[$after.Id].Error
    }
    return $results.Facts
}

# A real compiled initializer supplies two different literals for Version and MinHostVersion.
# Run the production module loop and verdict forwarding together. The fixture supplies the source and ZIP.
# Git history is empty, and the reader double returns the fact already decoded from that same assembly.
function Invoke-ModuleContractMain([string]$Body, [string]$SourceVersion, [string]$ManifestFlags) {
    $RepoRoot = $contractRoot
    $ids = @('sample')
    $declaredVersions = @{ sample = $SourceVersion }; $catalogVersions = @{ sample = $SourceVersion }
    $manifestPermissions = @{ sample = $ManifestFlags }; $catalogPermissions = @{ sample = 'Storage, Network' }
    $source = "Version = `"$SourceVersion`",`nPermissions = ModulePermissions.Network | ModulePermissions.Storage,"
    [IO.File]::WriteAllText((Join-Path $RepoRoot 'modules/sample/SampleModule.cs'), $source)
    function Get-LastCommit { 'HEAD' }
    function Read-CommittedBlobBytes([string]$Repository, [string]$Spec) {
        if ($Spec -cne 'HEAD:modules-dist/sample.zip') { throw 'Unexpected fixture blob' }
        return ,([IO.File]::ReadAllBytes((Join-Path $Repository 'modules-dist/sample.zip')))
    }
    function Get-ModuleWatchPathspecs {
        @{ SourceRelative='modules/sample'; ModulePathspec='modules/sample'; Pathspecs=@('modules/sample'); External=@(); Degraded=@() }
    }
    function git { if ($args -notcontains 'log') { throw 'Unexpected fixture git command' } }
    $LASTEXITCODE = 0
    function Read-ModulePayloadVersions([object[]]$Inputs) {
        if ($Inputs.Count -ne 1 -or $Inputs[0].Id -cne 'sample' -or $Inputs[0].Image -cne [Convert]::ToBase64String($moduleDll)) {
            throw 'Unexpected fixture reader input'
        }
        @{ sample = $fact }
    }
    . ([scriptblock]::Create($Body)) 6>$null
    $refusal = Get-ThrownMessage { & $moduleFinalThrow 6>$null }
    [pscustomobject]@{ Inputs = $versionInputs.Count; Findings = $contractFindings; Refusal = $refusal }
}
. (Join-Path $RepoRoot 'packaging\ModulePublishContract.ps1')
Invoke-Case 'MODULE_READER_NO_BUILD_SERVERS' 'the reader disables build servers and shared compilation in its dotnet invocation' {
    function dotnet {
        $options = @($args)
        if ($options -notcontains '--disable-build-servers' -or $options -notcontains '-p:UseSharedCompilation=false' -or $options -contains '--') {
            throw 'The reader lost its isolated build options.'
        }
        foreach ($line in $input) { 'MODULE_VERSION ' + $line }
    }
    $LASTEXITCODE = 0
    (Read-ModulePayloadVersions @([pscustomobject]@{ Id='sample' })).ContainsKey('sample')
}
$contractRoot = Join-Path $tempRoot ('dac-freshness-rules-' + [guid]::NewGuid().ToString('N'))
try {
    $abi = [IO.Directory]::CreateDirectory((Join-Path $contractRoot 'abi')).FullName
    $module = [IO.Directory]::CreateDirectory((Join-Path $contractRoot 'module')).FullName
    $cached = [IO.Directory]::CreateDirectory((Join-Path $contractRoot 'cached')).FullName
    $project = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>{0}</Project>'
    [IO.File]::WriteAllText((Join-Path $abi 'DesktopAICompanion.Contracts.csproj'), ($project -f ''))
    [IO.File]::WriteAllText((Join-Path $abi 'Api.cs'), @'
namespace DesktopAICompanion.Modules {
    public interface IModule { ModuleInfo Info { get; } }
    public sealed class ModuleInfo { public string Version { get; set; } public string MinHostVersion { get; set; } }
}
'@)
    $csproj = Join-Path $module 'sample.csproj'
    $reference = '<ItemGroup><ProjectReference Include="../abi/DesktopAICompanion.Contracts.csproj" /></ItemGroup>'
    [IO.File]::WriteAllText((Join-Path $cached 'cached.csproj'), ($project -f $reference))
    $sampleSource = @'
using DesktopAICompanion.Modules;
public sealed partial class Sample : IModule {
    public ModuleInfo Info { get; } = new ModuleInfo { Version = "1.1.9", MinHostVersion = "1.2.0" };
}
'@
    [IO.File]::WriteAllText((Join-Path $module 'Sample.cs'), $sampleSource)
    $fixtureMembers = [ordered]@{
        multictor = 'partial class Sample { public Sample() { } public Sample(int value) { } }'
        constructor = 'partial class Sample { public Sample() { Info.Version = "2.0.0"; } }'
        method = 'partial class Sample { public void Initialize() { Info.Version = "2.0.0"; } }'
        helper = @'
partial class Sample { public void Initialize() { Other.Change(this); } }
static class Other { public static void Change(Sample module) { module.Info.Version = "2.0.0"; } }
'@
        unrelated = 'partial class Sample { public ModuleInfo CreateOther() { return new ModuleInfo { Version = "2.0.0" }; } }'
    }
    $buildReferences = '<ProjectReference Include="../cached/cached.csproj" ReferenceOutputAssembly="false" />'
    foreach ($id in $fixtureMembers.Keys) {
        $fixture = [IO.Directory]::CreateDirectory((Join-Path $contractRoot $id)).FullName
        [IO.File]::WriteAllText((Join-Path $fixture "$id.csproj"), ($project -f $reference))
        [IO.File]::WriteAllText((Join-Path $fixture 'Sample.cs'), ($sampleSource + [Environment]::NewLine + $fixtureMembers[$id]))
        $buildReferences += '<ProjectReference Include="../{0}/{0}.csproj" ReferenceOutputAssembly="false" />' -f $id
    }
    [IO.File]::WriteAllText($csproj, ($project -f ($reference + '<ItemGroup>' + $buildReferences + '</ItemGroup>')))
    [IO.File]::WriteAllText((Join-Path $cached 'Cached.cs'), @'
using DesktopAICompanion.Modules;
public sealed class Cached : IModule {
    private readonly ModuleInfo current = new ModuleInfo { Version = "1.1.9" };
    public ModuleInfo Info {
        get { System.GC.KeepAlive(new ModuleInfo { Version = "1.2.0" }); return current; }
    }
}
'@)
    # The SDK reference packs are local. The fixture has no packages or network sources.
    [IO.File]::WriteAllText((Join-Path $contractRoot 'NuGet.Config'), '<configuration><packageSources><clear /></packageSources></configuration>')
    $buildLog = @(& dotnet build $csproj -c Release --disable-build-servers -p:UseSharedCompilation=false -p:NuGetAudit=false --nologo)
    if ($LASTEXITCODE -ne 0) { throw ('FRESHNESS_MODULE_FIXTURE_BUILD: ' + ($buildLog -join ' ')) }
    $moduleDll = [IO.File]::ReadAllBytes((Join-Path $module 'bin/Release/net10.0/sample.dll'))
    $sampleZip = New-SyntheticZip @{ 'sample.dll' = $moduleDll }
    $cachedDll = [IO.File]::ReadAllBytes((Join-Path $cached 'bin/Release/net10.0/cached.dll'))
    $cachedZip = New-SyntheticZip @{ 'cached.dll' = $cachedDll }
    $sampleInput = Get-ModuleZipVersionInput 'sample' $sampleZip
    $unsupportedInput = Get-ModuleZipVersionInput 'cached' $cachedZip
    $versionFixtures = @(foreach ($id in $fixtureMembers.Keys) {
        $entries = @{}
        $entries["$id.dll"] = [IO.File]::ReadAllBytes((Join-Path $contractRoot "$id/bin/Release/net10.0/$id.dll"))
        Get-ModuleZipVersionInput $id (New-SyntheticZip $entries)
    })
    $readerBoundary = Join-Path $contractRoot 'reader-boundary'
    $builtReader = Join-Path $readerBoundary 'Reader/bin/Release/net10.0/Reader.dll'
    if ([IO.File]::Exists($builtReader)) { throw 'FRESHNESS_RULES_MODULE_READER_BUILD: expected a fresh reader build directory.' }
    $beforeBuild = [DateTime]::UtcNow
    $facts = Test-ModuleReaderManagedFailure $readerBoundary (Join-Path $RepoRoot 'packaging/ModulePayloadVersion.cs') $sampleInput '1.1.9' $unsupportedInput $versionFixtures
    $readerStamp = [IO.File]::GetLastWriteTimeUtc($builtReader)
    if ($readerStamp -lt $beforeBuild) { throw 'FRESHNESS_RULES_MODULE_READER_BUILD: reader DLL predates its build.' }
    $readerEvidence = 'ticks={0} sha256={1}' -f $readerStamp.Ticks, (Get-Sha256Hex ([IO.File]::ReadAllBytes($builtReader)))
    Write-Host ('WITNESS MODULE_ZIP_VERSION_REASSIGN Reader.dll ' + $readerEvidence)
    $fact = $facts['sample']
    $zipHealthy = { $fact.Version -ceq '1.1.9' -and -not (Get-ModuleZipVersionProblem 'sample' $fact '1.1.9' '1.1.9' '1.1.9') }
    $zipStale = { (Get-ModuleZipVersionProblem 'sample' $fact '1.2.0' '1.2.0' '1.2.0') -clike "modules-dist/sample.zip DLL declares '1.1.9'*" }
    Invoke-Case 'MODULE_ZIP_VERSION_AGREES' 'the source, both indexes and the actual setter literal agree' $zipHealthy
    Invoke-Case 'MODULE_ZIP_VERSION_MULTIPLE_CONSTRUCTORS' 'matching initializer writes in both constructors certify the literal' {
        $multi = $facts['multictor']
        $multi.Version -ceq '1.1.9' -and $null -eq $multi.Error -and
            -not (Get-ModuleZipVersionProblem 'multictor' $multi '1.1.9' '1.1.9' '1.1.9')
    }
    Invoke-Case 'MODULE_ZIP_VERSION_REASSIGN' 'a later setter rejects its ZIP' {
        $wrong = @(foreach ($id in @('constructor', 'method', 'helper', 'unrelated')) {
            $changed = $facts[$id]
            $errorText = 'Unrecognized module version metadata (InvalidDataException).'
            if ($null -ne $changed.Version -or $changed.Error -cne $errorText -or
                (Get-ModuleZipVersionProblem $id $changed '1.1.9' '1.1.9' '1.1.9') -cne "modules-dist/$id.zip could not be checked: $errorText") {
                "$id=$($changed.Version)"
            }
        })
        if ($wrong.Count) {
            throw ($readerEvidence + ' ' + ($wrong -join ', '))
        }
        $true
    }
    Invoke-Case 'MODULE_ZIP_VERSION_STALE' 'the zip is named when its DLL is older than all three declarations, even when its minimum host version matches them' $zipStale
    Invoke-Case 'MODULE_ZIP_UNSUPPORTED_GETTER' 'a temporary ModuleInfo does not certify the different value returned by the getter' {
        $null -eq $facts['cached'].Version -and (Get-ModuleZipVersionProblem 'cached' $facts['cached'] '1.2.0' '1.2.0' '1.2.0') -clike 'modules-dist/cached.zip could not be checked:*'
    }

    $contractLib = [IO.File]::ReadAllText((Join-Path $RepoRoot 'packaging\ModulePublishContract.ps1'))
    $zipComparison = Get-G6FunctionText $contractLib 'Get-ModuleZipVersionProblem'
    Invoke-Case 'MODULE_ZIP_VERSION_CONTROL' 'substituting the source version loses only the stale-zip verdict' {
        . ([scriptblock]::Create((Get-G6Variant $zipComparison '$version = [string]$Fact.Version' '$version = $Source')))
        (Test-G6Leg $zipHealthy) -and -not (Test-G6Leg $zipStale)
    }

    # Use the entire root-level span, including the module loop's conditions and the one verdict list.
    $start = @($ast.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.AssignmentStatementAst] -and $_.Left.Extent.Text -ceq '$contractFindings' })
    $end = @($ast.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.IfStatementAst] -and $_.Clauses[0].Item1.Extent.Text -ceq '$mismatched.Count -gt 0' })
    if ($start.Count -ne 1 -or $end.Count -ne 1) { throw 'FRESHNESS_RULES_MODULE_MAIN_SPAN' }
    $body = $mainSource.Substring($start[0].Extent.StartOffset, $end[0].Extent.StartOffset - $start[0].Extent.StartOffset)
    $moduleFinalThrow = [scriptblock]::Create((Get-FreshnessFinalThrow $mainSource).Statement.Extent.Text)
    $permissionEnumSource = [IO.File]::ReadAllText((Join-Path $RepoRoot 'src\DesktopAICompanion.Contracts\PluginApi.cs'))
    [void][IO.Directory]::CreateDirectory((Join-Path $contractRoot 'modules/sample'))
    [void][IO.Directory]::CreateDirectory((Join-Path $contractRoot 'modules-dist'))
    [IO.File]::WriteAllBytes((Join-Path $contractRoot 'modules-dist/sample.zip'), $sampleZip)
    $healthy = Invoke-ModuleContractMain $body '1.1.9' 'Storage, Network'
    Invoke-Case 'MODULE_MAIN_HEALTHY' 'the matching compiled ZIP and permission sets reach the final throw with an empty list' {
        $healthy.Findings.Count -eq 0 -and $null -eq $healthy.Refusal
    }
    $permissionIssue = "sample permissions differ in modules.json: 'Storage', source 'Network, Storage'."
    $versionIssue = "modules-dist/sample.zip DLL declares '1.1.9'; source '1.2.0', modules.json '1.2.0', catalog.json '1.2.0'."
    $actual = Invoke-ModuleContractMain $body '1.2.0' 'Storage'
    $witnesses = [ordered]@{
        ZIP_INPUT = { $actual.Inputs -eq 1 }
        PERMISSIONS = { $actual.Findings -ccontains $permissionIssue }
        ZIP_FINDING = { $actual.Findings -ccontains $versionIssue }
        VERDICT = { $actual.Refusal -ceq ($permissionIssue + ' ' + $versionIssue) }
    }
    foreach ($wire in $witnesses.Keys) {
        Invoke-Case ('MODULE_MAIN_' + $wire) 'the actual module loop carries the compiled ZIP and both named discrepancies to the final refusal' $witnesses[$wire]
    }
    $remove = @{
        ZIP_INPUT = '$versionInputs.Add((Get-ModuleZipVersionInput $id $zip))'
        PERMISSIONS = '                $contractFindings.Add($issue)'
        ZIP_FINDING = 'if ($issue) { $contractFindings.Add($issue) }'
        VERDICT = '$verdicts.Add($issue)'
    }
    foreach ($wire in $witnesses.Keys) {
        Invoke-Case ('MODULE_MAIN_' + $wire + '_CONTROL') 'omitting this production wire first fails its own witness' {
            $variant = Get-G6Variant $body $remove[$wire] ''
            $actual = Invoke-ModuleContractMain $variant '1.2.0' 'Storage'
            $firstFailed = $witnesses.Keys | Where-Object { -not (Test-G6Leg $witnesses[$_]) } | Select-Object -First 1
            $firstFailed -ceq $wire
        }
    }
} finally {
    if ([IO.Directory]::Exists($contractRoot)) { Remove-FixtureRepository -Path $contractRoot -Parent $tempRoot }
}

$contractEnum = [IO.File]::ReadAllText((Join-Path $RepoRoot 'src\DesktopAICompanion.Contracts\PluginApi.cs'))
$fixtureDeclaration = "Permissions = ModulePermissions.Network | // declared flags, in source order`n ModulePermissions.Storage,"
$sourceFlags = @(Get-ModuleSourcePermissionNames $fixtureDeclaration 'SampleModule.cs' $contractEnum)
$permissionsHealthy = { ($sourceFlags -join ',') -ceq 'Network,Storage' -and @(Get-ModulePermissionProblems 'sample' $sourceFlags 'Storage, Network' 'Network, Storage').Count -eq 0 }
$manifestUnderstates = {
    $rows = @(Get-ModulePermissionProblems 'sample' $sourceFlags 'Storage' 'Storage, Network')
    $rows.Count -eq 1 -and $rows[0] -clike 'sample permissions differ in modules.json:*'
}
$catalogUnderstates = {
    $rows = @(Get-ModulePermissionProblems 'sample' $sourceFlags 'Storage, Network' 'Storage')
    $rows.Count -eq 1 -and $rows[0] -clike 'sample permissions differ in catalog.json:*'
}
Invoke-Case 'MODULE_PERMISSIONS_SET' 'a differently ordered declaration matches both indexes' $permissionsHealthy
Invoke-Case 'MODULE_PERMISSIONS_MANIFEST' 'the module and its understated manifest are named' $manifestUnderstates
Invoke-Case 'MODULE_PERMISSIONS_CATALOG' 'a separate catalog discrepancy names the module and catalog' $catalogUnderstates
$permissionComparison = Get-G6FunctionText $contractLib 'Get-ModulePermissionProblems'
Invoke-Case 'MODULE_PERMISSIONS_CONTROL' 'omitting the manifest comparison loses only the manifest discrepancy' {
    . ([scriptblock]::Create((Get-G6Variant $permissionComparison 'if (-not $declared.SetEquals($names))' 'if ($entry.Key -ne ''modules.json'' -and -not $declared.SetEquals($names))')))
    (Test-G6Leg $permissionsHealthy) -and -not (Test-G6Leg $manifestUnderstates) -and (Test-G6Leg $catalogUnderstates)
}

Write-Output ('SUMMARY: Test-ModulePublishFreshnessRules passed ' + $script:checks + ' checks under PowerShell ' + $PSVersionTable.PSVersion + '; synthetic repository removed.')
