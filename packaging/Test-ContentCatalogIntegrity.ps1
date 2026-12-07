#requires -Version 5
<#
.SYNOPSIS
    Every asset catalog.json offers must still hash to what the catalog says.

.DESCRIPTION
    The gap this closes, found by an audit on 2026-09-17: nothing verified catalog.json's asset
    hashes or its membership. Test-ModulePublishFreshness.ps1 checks app.version and the six module
    VERSIONS, and that is all. So editing any `Companions\<id>\animations.xml` or `packs\<id>.txt`
    and committing without re-running New-ContentCatalog.ps1 left a recorded sha256 that no longer
    matches the blob raw.githubusercontent.com serves -- and then every user's download of that asset
    is REFUSED by the app's own hash check, while every gate stays green.

    That is the worst shape a failure can have here: the app is right to refuse, the catalog is
    wrong, and the only signal is a user reporting that a companion will not download.

    Three properties, all against the COMMITTED blob rather than the working tree, because that is
    what raw serves and a checkout has CRLF where git stores LF (see ContentCatalogAssets.ps1):

      1. every catalog entry's sha256 and byte count match the asset
      2. every catalog entry's asset exists at all
      3. the catalog's MEMBERSHIP matches what is on disk, in both directions -- an asset added and
         never catalogued is invisible to users, and an asset removed while still catalogued is a
         download that 404s

    Property 3 is why this counts rather than iterating: a per-entry loop over a catalog that lost
    half its entries passes every assertion it runs.

    And a fourth since 2026-10-06 (feature/catalog-insight, BUG-014): the APP'S OWN PARSER reads the
    catalog whole, refusing no entry. The three above were green on the commit that published a
    1049-character module description, which every installed app refused, and with it the whole catalog.
    It runs the built exe (packaging\AppCatalogParser.ps1), so this needs the build the gate and CI have
    just made, and it proves on every run that it can fail: a copy of the catalog with a 1025-character
    description must be refused naming the entry and the rule, and the same copy at 1024 must not be.

.PARAMETER RepoRoot
    Defaults to the parent of this script's directory.
#>
[CmdletBinding()]
param(
    [string]$RepoRoot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
}
. (Join-Path $PSScriptRoot 'ContentCatalogAssets.ps1')
. (Join-Path $PSScriptRoot 'AppCatalogParser.ps1')
# A companion's tick variant as the repository lays it out: the generator reads it with the same helper.
. (Join-Path $PSScriptRoot 'CompanionTickVariant.ps1')

# EXECUTE THE TIMEOUT PATH, once, before anything depends on it.
#
# Get-CatalogAsset's $TimeoutMs exists, in its own words, "so the timeout path below is REACHABLE in
# a test. A 60-second default cannot be provoked in a gate, and an error path nobody has ever
# executed is a guess, not a safeguard." No caller or test ever passed it, so the kill and the
# refusal had never run.
#
# THIS USED TO PROVOKE IT WITH -TimeoutMs 1 AND THE COMMENT "git cat-file cannot finish that fast".
# That was a timing assumption about somebody else's binary, and it was not even the right one:
# Process.Start runs BEFORE $stdout.Wait($TimeoutMs), so a child finishing inside that gap leaves the
# async copy already complete and Wait returns true however small the budget. git lost that race on
# the dev box and won it once in CI, turning a docs-only commit red. A flaky gate is worse than no
# gate: it trains people to re-run.
#
# So the child is now SUBSTITUTED rather than out-run. $StallChild points at a sleep that outlasts
# the budget by 20x, and the Wait-timeout, the Kill and the refusal all run for real with nothing
# racing. The assertion is on the MESSAGE, not merely that something threw -- a wrong path or an
# unreadable repo also throws, and would have made this look like a pass. The negative control
# matters as much: the same call at the real default, against real git, must SUCCEED, or this would
# pass on a file that simply cannot be read.
$timeoutProbeRel = 'packs/collections.json'
# From $RepoRoot, so a -RepoRoot run probes the repository it was asked about rather than the one
# this script happens to live in.
$timeoutProbeFull = Join-Path $RepoRoot 'packs\collections.json'
# A MISSING PROBE FILE IS A THROW, NOT A SKIP. The whole probe used to sit behind `if (Test-Path)` with
# no else, so a renamed collections.json turned the only execution of the timeout path into a silent
# pass, in a file that refuses on every other narrowed run (F221). The throw is the only gate now: the
# `if (Test-Path)` that F221 left standing beneath it could no longer be false, and a wrapper that reads
# like a skip is the shape a later "tidy" would restore the skip into (R-051).
if (-not (Test-Path -LiteralPath $timeoutProbeFull -PathType Leaf)) {
    throw "packs\collections.json is missing at $timeoutProbeFull, so the catalog-asset timeout path cannot be exercised."
}
$repoRootForProbe = $RepoRoot
$probeThrew = ''
$stallSeconds = 10
$stallBudgetMs = 500
$stall = @((Get-Process -Id $PID).Path, '-NoProfile', '-Command', "Start-Sleep -Seconds $stallSeconds")
$stallWatch = [Diagnostics.Stopwatch]::StartNew()
try {
    $null = Get-CatalogAsset $repoRootForProbe $timeoutProbeRel $timeoutProbeFull $stallBudgetMs $stall
    $probeThrew = '(did not throw)'
}
catch { $probeThrew = $_.Exception.Message }
$stallWatch.Stop()
# It must have GIVEN UP, not waited the child out. Without this the check would still pass if the
# timeout were removed and the call simply blocked for the full sleep.
if ($stallWatch.Elapsed.TotalSeconds -ge $stallSeconds) {
    throw ("Get-CatalogAsset waited {0:N1}s for a child told to sleep {1}s at a {2}ms budget. " -f
               $stallWatch.Elapsed.TotalSeconds, $stallSeconds, $stallBudgetMs) +
          'It rode the child out instead of timing out, so the bound is not doing anything.'
}
# BOTH halves of the message. The refusal ("Refusing to fall back") is the load-bearing half, and it was
# the only one asserted; since F209 EVERY failure kind ends in that sentence, so a stall child that died
# at once, answered garbage or never started satisfied the probe while the ReadAsync wait, the Kill and
# the timeout branch never ran (RA-194). The timeout branch alone says "did not return within <n>ms", so
# that clause proves WHICH path fired. The word "timeout" is still not matched: a detector looking for it
# once reported a correctly-firing path as broken, because the message never contained it.
if ($probeThrew -notmatch 'did not return within' -or $probeThrew -notmatch 'Refusing to fall back') {
    throw ("Get-CatalogAsset's timeout path did not report a timeout at -TimeoutMs $stallBudgetMs; it said: " +
           $probeThrew + ". That path is the only thing standing between a hung git and a silent " +
           "fallback to the worktree, so it must not be left unexecuted.")
}
# WITNESS for the clause above: a child that exits before answering is a DIFFERENT failure, refused
# through the generic branch, and must not read as the timeout. Drives the EOF path for real.
$deadThrew = ''
try {
    # Allow the one-off child time to start and exit, even on a busy runner.
    $deadChildBudgetMs = 10000
    $null = Get-CatalogAsset $repoRootForProbe $timeoutProbeRel $timeoutProbeFull $deadChildBudgetMs @('cmd.exe', '/c', 'exit 1')
    $deadThrew = '(did not throw)'
}
catch { $deadThrew = $_.Exception.Message }
# EITHER PIPE. This child races the request: when it exits first, pwsh's Flush throws and the failure names the
# INPUT; when the write lands first, the read meets EOF and it names the OUTPUT. Matching only the output made this
# witness fail CI whenever cmd.exe won (N-audit-1106-265); the leg below forces the losing order every run.
if ($deadThrew -notmatch 'exited or closed its (?:input|output) before answering' -or
    $deadThrew -match 'did not return within' -or $deadThrew -notmatch 'Refusing to fall back') {
    throw ("Get-CatalogAsset did not refuse a child that exited before answering as a dead child; it said: " +
           $deadThrew + ". If this reads as a timeout, the two branches are no longer told apart.")
}
# THE ORDER THE RACE ONLY SOMETIMES REACHES, every run (N-audit-1106-265): a child that is already gone when the
# request is written. A one-off is started inside Get-CatalogAsset, so it cannot be waited out from here; a CACHED
# child can, and a cached git that died between two requests is the production shape of the same failure. The
# dead child is put where the cache keeps git's (keyed as Get-CatalogAsset keys it) and waited for, so the write
# meets a closed pipe. Get-CatalogAsset closes a failed child and drops it from the cache, which the last clause
# checks, so the real git child of the run below starts fresh.
$deadKey = [IO.Path]::GetFullPath($repoRootForProbe).TrimEnd('\', '/').ToLowerInvariant()
$deadCached = Start-CatalogAssetBatch $repoRootForProbe @('cmd.exe', '/c', 'exit 1') $stallBudgetMs
if (-not $deadCached.Process.WaitForExit(10000)) {
    Close-CatalogAssetBatch $deadCached -Kill
    throw 'The dead-child probe (cmd.exe /c exit 1) was still running after 10 s, so the closed-pipe order could not be set up.'
}
$script:CatalogAssetBatches[$deadKey] = $deadCached
$deadFirstThrew = ''
try {
    $null = Get-CatalogAsset $repoRootForProbe $timeoutProbeRel $timeoutProbeFull $stallBudgetMs
    $deadFirstThrew = '(did not throw)'
}
catch { $deadFirstThrew = $_.Exception.Message }
finally {
    if ($script:CatalogAssetBatches.ContainsKey($deadKey) -and
        [object]::ReferenceEquals($script:CatalogAssetBatches[$deadKey], $deadCached)) {
        $script:CatalogAssetBatches.Remove($deadKey)
        Close-CatalogAssetBatch $deadCached
        $deadFirstThrew += ' (and the failed child was left in the cache)'
    }
}
if ($deadFirstThrew -notmatch 'exited or closed its (?:input|output) before answering' -or
    $deadFirstThrew -match 'could not talk to the child' -or $deadFirstThrew -match 'left in the cache' -or
    $deadFirstThrew -notmatch 'Refusing to fall back') {
    throw ("Get-CatalogAsset did not refuse a child that had already exited when the request was written as a " +
           "dead child; it said: " + $deadFirstThrew + ". Under pwsh that write throws, and a dead child named " +
           "any other way fails the witness above whenever the child wins its race.")
}

$catalogPath = Join-Path $RepoRoot 'catalog.json'

# The catalog records absolute raw URLs; the repo-relative path is everything after the branch. Taken
# from the URL rather than rebuilt from the id, so a wrong PATH in the catalog is caught too -- which
# a path rebuilt from the id by construction cannot be.
$rawPrefix = 'https://raw.githubusercontent.com/bigfnj/desktop-ai-companion/master/'

function Get-RelativePathFromUrl([string]$Url) {
    if ([string]::IsNullOrWhiteSpace($Url)) { return $null }
    if (-not $Url.StartsWith($rawPrefix, [StringComparison]::Ordinal)) { return $null }
    # FORWARD slashes, unchanged: this string goes to `git cat-file blob HEAD:<path>`. Converting it
    # to a Windows path made cat-file fail on every asset, so Get-CatalogAsset fell back to
    # CR-stripped working-tree bytes and this script reported five of the six module zips as
    # mismatched on its first run. Join-Path handles the separator for the on-disk check below.
    return $Url.Substring($rawPrefix.Length)
}

$checked = 0
$problems = New-Object 'System.Collections.Generic.List[string]'

# One field of a catalog object, or $null when it has none: strict mode makes a missing property a terminating error.
function Get-CatalogField($Object, [string]$Name) {
    if ($null -eq $Object) { return $null }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $null }
    return $property.Value
}

# try/finally from the FIRST cached child to the end of the loop: Get-CatalogAsset keeps one
# `git cat-file --batch` child open across every asset (F208), and a throw anywhere while it is open
# must not leave it holding the pack files for the rest of the gate. The two probe children above are
# one-offs, closed by Get-CatalogAsset itself; the negative control below is the first call that CACHES
# a child, and it sat before this try with the catalog.json read between them, so a missing or
# malformed catalog left an orphaned git child pinning .git\objects\pack until the gate process exited
# (RA-195).
try {
    # Negative control: the same asset at the real default must read fine AND from the committed blob.
    # `$null -eq $control` could never be true (the reader returns an object or throws) and it accepted
    # the worktree fallback, which for a verifier is the wrong answer; the loop below refuses it per
    # asset, so the control refuses it too (RA-194).
    $control = Get-CatalogAsset $repoRootForProbe $timeoutProbeRel $timeoutProbeFull
    if ($control.Source -ne 'blob') {
        throw ("Get-CatalogAsset read packs/collections.json from the '$($control.Source)' source at the default " +
               "timeout; a verifier accepts the committed blob only.")
    }
    Write-Host ("  ok   the catalog-asset timeout path refuses rather than falling back (timeout and dead child " +
                "told apart; the default reads the committed blob)")

    if (-not (Test-Path -LiteralPath $catalogPath -PathType Leaf)) {
        throw "catalog.json is missing: $catalogPath"
    }
    $catalog = Get-Content -LiteralPath $catalogPath -Raw | ConvertFrom-Json

    # Every member a companion's tick variant offers (N-shipped-shimeji-tick-01) is an asset like the classic file, held
    # to its committed blob by the same loop, named "<companion id>/<member key>". Read through Get-CatalogField, because
    # this file runs under Set-StrictMode and a malformed variant must come out as a problem, not as a crash.
    $tickAssets = @(foreach ($pet in @($catalog.companions)) {
        $tick = Get-CatalogField $pet 'tick'
        if ($null -eq $tick) { continue }
        foreach ($member in @(Get-CatalogField $tick 'members')) {
            if ($null -eq $member) { continue }
            [pscustomobject]@{
                id     = [string](Get-CatalogField $pet 'id') + '/' + [string](Get-CatalogField $member 'key')
                url    = [string](Get-CatalogField $member 'url')
                sha256 = [string](Get-CatalogField $member 'sha256')
                bytes  = Get-CatalogField $member 'bytes'
            }
        }
    })

foreach ($group in @(
        @{ Name = 'companion'; Items = @($catalog.companions) },
        @{ Name = 'companion tick member'; Items = $tickAssets },
        @{ Name = 'pack';      Items = @($catalog.packs) },
        @{ Name = 'module';    Items = @($catalog.modules) })) {
    foreach ($item in $group.Items) {
        if ($null -eq $item) { continue }
        $id = [string]$item.id
        $relative = Get-RelativePathFromUrl ([string]$item.url)
        if ($null -eq $relative) {
            $problems.Add("$($group.Name) '$id': url is not a raw.githubusercontent path for this repo ($($item.url))")
            continue
        }
        $full = Join-Path $RepoRoot $relative
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
            $problems.Add("$($group.Name) '$id': catalog offers $relative, which does not exist")
            continue
        }
        $asset = Get-CatalogAsset $RepoRoot $relative $full
        $checked++
        # A verifier must not accept the working-tree fallback. It exists for the generator's sake --
        # a brand-new asset is not committed yet -- and for a binary it yields a wrong hash, so
        # accepting it here would compare the catalog against bytes raw.githubusercontent.com never
        # serves.
        if ($asset.Source -ne 'blob') {
            $problems.Add(
                "$($group.Name) '$id': $relative is not committed, so the catalog's hash cannot be " +
                "verified against what raw.githubusercontent.com would serve. Commit it, then " +
                "re-run packaging\New-ContentCatalog.ps1.")
            continue
        }
        if ($asset.Sha256 -ne ([string]$item.sha256).ToLowerInvariant()) {
            $problems.Add(
                "$($group.Name) '$id': sha256 mismatch on $relative -- catalog says " +
                "$(([string]$item.sha256).Substring(0, 12))..., the committed blob is " +
                "$($asset.Sha256.Substring(0, 12))...")
        }
        elseif ([int]$item.bytes -ne [int]$asset.Bytes) {
            $problems.Add(
                "$($group.Name) '$id': byte count mismatch on $relative -- catalog says " +
                "$($item.bytes), the committed blob is $($asset.Bytes)")
        }
    }
}
}
finally { Stop-CatalogAssetBatch }

# ---- the app's own parser reads it whole (feature/catalog-insight, BUG-014) -------------------
# The app's parser, not a re-statement of its rules: the built exe's --catalog-parse-file, through
# AppCatalogParser.ps1. ANY refused entry is a problem here, although the app now skips such an entry and
# keeps the rest, because every app released before that change refuses the whole catalog for one entry,
# and catalog.json on master is what all of them read.
$appParse = Invoke-AppCatalogParse -RepoRoot $RepoRoot -CatalogPath $catalogPath
if ($appParse.Passed) {
    Write-Host ("  ok   the app's own parser reads catalog.json whole (" +
                ($appParse.Lines[0] -replace '^catalog_parse=PASS\s*', '') + ")")
}
else {
    $problems.Add("the app's own catalog parser refuses catalog.json, and so would every installed app: " +
                  ($appParse.Lines -join '; '))
}

# THE CHECK ABOVE MUST BE ABLE TO FAIL, shown on every run rather than once by hand. Two copies of this
# catalog, its first module's description set to 1025 characters and to 1024: the first must be refused
# naming that module and the rule, the second must not be refused for its description and must come out
# exactly as the real catalog did. A parser, a flag or a helper that stopped refusing would pass a broken
# catalog above in silence; this is where that shows.
$controlModules = @(@($catalog.modules) | Where-Object { $null -ne $_ })
if ($controlModules.Count -lt 1) {
    throw "catalog.json lists no module, so the app-parser check's 1025-character control cannot be built."
}
$controlId = [string]$controlModules[0].id
$controlDirectory = Join-Path ([IO.Path]::GetTempPath()) ('dp-catctl-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
New-Item -ItemType Directory -Path $controlDirectory -Force | Out-Null
try {
    $controlOutcomes = @{}
    foreach ($controlLength in @(1025, 1024)) {
        $copy = Get-Content -LiteralPath $catalogPath -Raw -Encoding UTF8 | ConvertFrom-Json
        @($copy.modules)[0] | Add-Member -NotePropertyName 'desc' -NotePropertyValue ('d' * $controlLength) -Force
        $copyPath = Join-Path $controlDirectory "catalog-desc-$controlLength.json"
        [IO.File]::WriteAllText($copyPath, ($copy | ConvertTo-Json -Depth 10), (New-Object Text.UTF8Encoding($false)))
        $controlOutcomes[$controlLength] = Invoke-AppCatalogParse -RepoRoot $RepoRoot -CatalogPath $copyPath
    }
}
finally { try { [IO.Directory]::Delete($controlDirectory, $true) } catch { } }
$refusedAt1025 = "refused: module ""$controlId"": description is 1025 characters, the limit is 1024"
if ($controlOutcomes[1025].Passed -or @($controlOutcomes[1025].Lines | Where-Object { $_ -eq $refusedAt1025 }).Count -ne 1) {
    throw ("The app-parser check cannot fail: a copy of catalog.json with a 1025-character description on module " +
           "'$controlId' was not refused naming it and the rule. It said: " + ($controlOutcomes[1025].Lines -join ' | '))
}
if (@($controlOutcomes[1024].Lines | Where-Object { $_ -like "refused: module ""$controlId"": description*" }).Count -ne 0 -or
    $controlOutcomes[1024].Passed -ne $appParse.Passed) {
    throw ("The app-parser check refuses what the app accepts: a copy of catalog.json with a 1024-character description " +
           "on module '$controlId' did not come out as the real catalog did. It said: " + ($controlOutcomes[1024].Lines -join ' | '))
}
Write-Host ("  ok   the app-parser check can fail: a 1025-character description on '$controlId' is refused by name " +
            "and rule, and 1024 is not")

# THE VARIANT CHECK MUST BE ABLE TO FAIL TOO (N-shipped-shimeji-tick-01). A refused tick variant keeps its entry, with the
# classic file, so a parser that stopped reading variants would pass a broken one above in silence and the upgrade would
# never arrive. Two copies of this catalog, its first companion carrying a synthetic one-member variant: with a malformed
# member sha256 it must be refused naming the companion and the rule; with a well-formed one it must come out as the real
# catalog did, with one more variant counted (or the same count, when that companion already had one).
$tickControlPets = @(@($catalog.companions) | Where-Object { $null -ne $_ })
if ($tickControlPets.Count -lt 1) {
    throw "catalog.json lists no companion, so the app-parser check's tick-variant control cannot be built."
}
$tickControlId = [string]$tickControlPets[0].id
$tickControlHad = $null -ne (Get-CatalogField $tickControlPets[0] 'tick')
$tickControlDirectory = Join-Path ([IO.Path]::GetTempPath()) ('dp-catctl-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
New-Item -ItemType Directory -Path $tickControlDirectory -Force | Out-Null
try {
    $tickOutcomes = @{}
    foreach ($tickSha in @('zz', ('0' * 64))) {
        $copy = Get-Content -LiteralPath $catalogPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $variant = [pscustomobject]@{
            minHostVersion = '1.13.0'
            pack           = 'control-pack'
            main           = 'Control'
            members        = @([pscustomobject]@{
                key = 'Control'; url = ($rawPrefix + "Companions/$tickControlId/tick/control.xml"); sha256 = $tickSha; bytes = 1 })
        }
        @($copy.companions)[0] | Add-Member -NotePropertyName 'tick' -NotePropertyValue $variant -Force
        $copyPath = Join-Path $tickControlDirectory "catalog-tick-$($tickSha.Length).json"
        [IO.File]::WriteAllText($copyPath, ($copy | ConvertTo-Json -Depth 10), (New-Object Text.UTF8Encoding($false)))
        $tickOutcomes[$tickSha.Length] = Invoke-AppCatalogParse -RepoRoot $RepoRoot -CatalogPath $copyPath
    }
}
finally { try { [IO.Directory]::Delete($tickControlDirectory, $true) } catch { } }
$refusedTick = "refused: companion ""$tickControlId"": tick variant member 1 ""Control"" sha256 is not 64 hex characters, so the classic file is offered"
if ($tickOutcomes[2].Passed -or @($tickOutcomes[2].Lines | Where-Object { $_ -eq $refusedTick }).Count -ne 1) {
    throw ("The app-parser check cannot see a refused tick variant: a copy of catalog.json whose companion '$tickControlId' " +
           "carries one with a malformed member sha256 was not refused naming it and the rule. It said: " + ($tickOutcomes[2].Lines -join ' | '))
}
$tickCountOf = { param($lines) $found = [regex]::Match([string]@($lines)[0], ' tick=(\d+)'); if ($found.Success) { [int]$found.Groups[1].Value } else { -1 } }
$realTicks = & $tickCountOf $appParse.Lines
$controlTicks = & $tickCountOf $tickOutcomes[64].Lines
$expectedTicks = $realTicks + $(if ($tickControlHad) { 0 } else { 1 })
if (@($tickOutcomes[64].Lines | Where-Object { $_ -like "refused: companion ""$tickControlId"": tick variant*" }).Count -ne 0 -or
    $tickOutcomes[64].Passed -ne $appParse.Passed -or $realTicks -lt 0 -or $controlTicks -ne $expectedTicks) {
    throw ("The app-parser check does not read a well-formed tick variant as the app does: a copy of catalog.json whose " +
           "companion '$tickControlId' carries one did not come out as the real catalog did with $expectedTicks variant(s) " +
           "counted (the real catalog counted $realTicks). It said: " + ($tickOutcomes[64].Lines -join ' | '))
}
Write-Host ("  ok   the app-parser check can fail on a tick variant: a malformed member sha256 on '$tickControlId' is refused by " +
            "name and rule, and a well-formed one is read ($controlTicks variant(s) counted)")

# THE LAYOUT'S HEADER READER READS EQUIVALENT HEADERS ALIKE (N-shipped-shimeji-tick-01, Codex's review). The header's
# elements come in any order and with any whitespace (src/Resources/animations.xsd), and the first reader skipped a <pack>
# written straight after another element's end tag, so the generator's answer depended on pretty-printing. Three spellings
# of one header (compact with <pack> right after <features>, the same indented, and <pack> first) must give the same facts.
$headerControlDirectory = Join-Path ([IO.Path]::GetTempPath()) ('dp-hdrctl-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
New-Item -ItemType Directory -Path $headerControlDirectory -Force | Out-Null
$headerSpellings = [ordered]@{
    compact  = '<?xml version="1.0" encoding="utf-8"?><animations xmlns="https://esheep.petrucci.ch/"><header><title>t</title><features>tick packs</features><pack id="control-pack" member="Control Key" role="main" hidden="false" /><clock>tick</clock></header></animations>'
    indented = "<?xml version=""1.0"" encoding=""utf-8""?>`n<animations xmlns=""https://esheep.petrucci.ch/"">`n  <header>`n    <title>t</title>`n    <features>tick packs</features>`n    <pack id=""control-pack"" member=""Control Key"" role=""main"" hidden=""false"" />`n    <clock>tick</clock>`n  </header>`n</animations>`n"
    first    = '<?xml version="1.0" encoding="utf-8"?><animations xmlns="https://esheep.petrucci.ch/"><header><pack id="control-pack" member="Control Key" role="main" hidden="false" /><title>t</title><features>tick packs</features></header></animations>'
}
$headerReads = @{}
try {
    foreach ($spelling in $headerSpellings.Keys) {
        $headerPath = Join-Path $headerControlDirectory "$spelling.xml"
        [IO.File]::WriteAllText($headerPath, $headerSpellings[$spelling], (New-Object Text.UTF8Encoding($false)))
        try { $read = Read-CompanionTickHeader $headerPath; $headerReads[$spelling] = "$($read.PackId)|$($read.Member)|$($read.Role)" }
        catch { $headerReads[$spelling] = 'refused: ' + $_.Exception.Message }
    }
}
finally { try { [IO.Directory]::Delete($headerControlDirectory, $true) } catch { } }
$headerWanted = 'control-pack|Control Key|main'
$headerWrong = @($headerSpellings.Keys | Where-Object { $headerReads[$_] -cne $headerWanted })
if ($headerWrong.Count -gt 0) {
    throw ("The tick layout's header reader reads equivalent headers differently: " +
           (($headerSpellings.Keys | ForEach-Object { "$_ -> $($headerReads[$_])" }) -join '; ') + ". Expected '$headerWanted' for each.")
}
Write-Host ("  ok   the tick layout's header reader reads a compact, an indented and a reordered header alike ($headerWanted)")

# ---- membership, both directions --------------------------------------------------------------
# A catalogued asset that no longer exists is caught above. This is the other half: an asset that
# exists and is NOT catalogued, which is invisible to every user and fails nothing.
$diskCompanions = @(
    Get-ChildItem -LiteralPath (Join-Path $RepoRoot 'Companions') -Directory |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'animations.xml') -PathType Leaf } |
        ForEach-Object { $_.Name.ToLowerInvariant() })
$catalogCompanions = @(@($catalog.companions) | ForEach-Object { ([string]$_.id).ToLowerInvariant() })
$missingCompanions = @($diskCompanions | Where-Object { $catalogCompanions -notcontains $_ })
if ($missingCompanions.Count -gt 0) {
    $problems.Add(
        "$($missingCompanions.Count) companion(s) exist under Companions\ but are absent from " +
        "catalog.json, so no user is offered them: " + (($missingCompanions | Sort-Object) -join ', ') +
        ". Re-run packaging\New-ContentCatalog.ps1.")
}

# TICK VARIANTS, both directions (N-shipped-shimeji-tick-01). A member document under Companions\<id>\tick that the
# catalog does not offer is an upgrade nobody receives, and a variant whose floor, pack, main member or member set differs
# from its layout is a catalog generated from something else. The layout is read by the generator's own helper
# (CompanionTickVariant.ps1), and a layout it refuses is a problem here too. A catalogued member whose file is gone is
# caught by the asset loop above.
$tickLayouts = 0
foreach ($companionDirectory in @(Get-ChildItem -LiteralPath (Join-Path $RepoRoot 'Companions') -Directory | Sort-Object Name)) {
    $layout = $null
    try { $layout = Get-CompanionTickLayout $companionDirectory.FullName }
    catch { $problems.Add($_.Exception.Message); continue }
    if ($null -eq $layout) { continue }
    $tickLayouts++
    $entry = @(@($catalog.companions) | Where-Object { $null -ne $_ -and ([string]$_.id) -ieq $layout.Id }) | Select-Object -First 1
    if ($null -eq $entry) { continue }   # a companion absent from the catalog is reported by the membership check above
    $tick = Get-CatalogField $entry 'tick'
    if ($null -eq $tick) {
        $problems.Add("Companions\$($layout.Id)\tick holds a tick variant that catalog.json does not offer. Re-run packaging\New-ContentCatalog.ps1.")
        continue
    }
    $said = @()
    if ([string](Get-CatalogField $tick 'minHostVersion') -cne $layout.Floor) { $said += "minHostVersion '$(Get-CatalogField $tick 'minHostVersion')' where variant.json says '$($layout.Floor)'" }
    if ([string](Get-CatalogField $tick 'pack') -cne $layout.PackId) { $said += "pack '$(Get-CatalogField $tick 'pack')' where the members declare '$($layout.PackId)'" }
    if ([string](Get-CatalogField $tick 'main') -cne $layout.Main) { $said += "main '$(Get-CatalogField $tick 'main')' where the main member is '$($layout.Main)'" }
    $catalogMembers = @(@(Get-CatalogField $tick 'members') | Where-Object { $null -ne $_ } |
        ForEach-Object { [string](Get-CatalogField $_ 'key') + ' -> ' + ([string](Get-CatalogField $_ 'url') -replace '^.*/', '') })
    $layoutMembers = @($layout.Members | ForEach-Object { $_.Member + ' -> ' + $_.File })
    if (($catalogMembers -join '|') -cne ($layoutMembers -join '|')) {
        $said += "members [" + ($catalogMembers -join ', ') + "] where the layout holds [" + ($layoutMembers -join ', ') + "]"
    }
    if ($said.Count -gt 0) {
        $problems.Add("companion '$($layout.Id)': the catalog's tick variant is not Companions\$($layout.Id)\tick: " +
                      ($said -join '; ') + ". Re-run packaging\New-ContentCatalog.ps1.")
    }
}

$diskPacks = @(
    Get-ChildItem -LiteralPath (Join-Path $RepoRoot 'packs') -Filter '*.txt' -File |
        ForEach-Object { $_.BaseName.ToLowerInvariant() })
$catalogPacks = @(@($catalog.packs) | ForEach-Object { ([string]$_.id).ToLowerInvariant() })
$missingPacks = @($diskPacks | Where-Object { $catalogPacks -notcontains $_ })
if ($missingPacks.Count -gt 0) {
    $problems.Add(
        "$($missingPacks.Count) fortune pack(s) exist under packs\ but are absent from catalog.json: " +
        (($missingPacks | Sort-Object) -join ', ') + ". Re-run packaging\New-ContentCatalog.ps1.")
}

# MODULES, the third direction, which was missing while the .DESCRIPTION above claimed all three.
# A zip sitting in modules-dist\ and absent from catalog.json is offered to nobody and fails nothing:
# the loop higher up catches a catalogued module whose zip has gone, but not the reverse. Note the
# publish path already refuses a modules.json entry with no zip (New-ContentCatalog.ps1:207) and a
# module source dir absent from modules.json (Test-ModulePublishFreshness.ps1:199) -- this closes the
# one remaining corner, a zip in neither manifest.
$diskModuleZips = @(
    Get-ChildItem -LiteralPath (Join-Path $RepoRoot 'modules-dist') -Filter '*.zip' -File `
        -ErrorAction SilentlyContinue |
        ForEach-Object { $_.BaseName.ToLowerInvariant() })
$catalogModules = @(@($catalog.modules) | ForEach-Object { ([string]$_.id).ToLowerInvariant() })
$missingModules = @($diskModuleZips | Where-Object { $catalogModules -notcontains $_ })
if ($missingModules.Count -gt 0) {
    $problems.Add(
        "$($missingModules.Count) module zip(s) exist under modules-dist\ but are absent from " +
        "catalog.json, so no user is offered them: " + (($missingModules | Sort-Object) -join ', ') +
        ". Re-run packaging\New-ContentCatalog.ps1, or delete the stray zip.")
}

# The count floor. Without it, a catalog that lost every entry would pass every loop above by
# iterating nothing -- the failure this file exists to make impossible.
if ($checked -lt 1) {
    throw ("catalog.json produced no verifiable assets at all, so nothing above ran. " +
           "That is a broken catalog, not a clean run.")
}

if ($problems.Count -gt 0) {
    throw ("catalog.json does not describe the committed content:" + [Environment]::NewLine +
           ($problems -join [Environment]::NewLine))
}

Write-Host ("Catalog integrity OK: $checked asset(s) hash to their catalog entry, " +
            "$($diskCompanions.Count) companions ($tickLayouts with a tick variant) and $($diskPacks.Count) packs all catalogued.") `
    -ForegroundColor DarkGray
