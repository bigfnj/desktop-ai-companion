[CmdletBinding()]
param()
# No parameters. This script performs only source-text invariant checks (it reads .cs files, no assembly
# load); the reflection/runtime half is the app's --hardening-selftest flag, driven by tests\Invoke-SelfTests.ps1.
# An -ExecutablePath parameter sat here "for CI compatibility" long after every caller (run-gate.ps1, build.yml,
# two mutation harnesses) had stopped passing one (F408).

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# WINDOWS POWERSHELL MUST NOT AUTOLOAD PWSH'S MODULES. A powershell.exe descended from a pwsh 7 process
# inherits pwsh's PSModulePath with the PowerShell 7 module folders FIRST, and the 5.1 engine then autoloads
# Get-FileHash from the 7-only Microsoft.PowerShell.Utility manifest it cannot run: this script died with
# `The term 'Get-FileHash' is not recognized` inside the gate when the gate was launched through a shell
# pwsh had started (2026-09-30; the N-fortunes-01 trap, which the mutation harnesses already fence off for
# their powershell.exe children). Under the Desktop edition the process keeps only the WindowsPowerShell
# entries it inherited and is guaranteed the two system defaults; under pwsh this does nothing. The same
# block sits at the top of tests/run-gate.ps1, which runs this file in-process.
#
# AND PUT BACK ON EVERY EXIT (RA-358). `$env:` is the process environment, so a Windows PowerShell console
# that ran this script in-process kept the stripped path -- a developer's own module folder gone -- for the
# rest of its session. This file signals failure by throw and has no try/finally around its 3,000 lines,
# so the restore is a script-scope `trap`, which runs on the terminating error an Assert-True throw is and
# then rethrows it (`break`), plus the ordinary restore on the last line for the passing run. Measured
# under 5.1.26100 and 7.6.5 with a scratch child script: the caller's `catch` still receives the
# assertion's own message, and the variable reads its original value after both the passing and the
# failing run. Inside the gate this restores the gate's already-stripped value, so the gate's later steps
# keep the guard until the gate's own finally puts the caller's path back.
$originalModulePath = $env:PSModulePath
if ($PSVersionTable.PSEdition -eq 'Desktop') {
    $windowsModulePaths = @(($env:PSModulePath -split ';') | Where-Object { $_ -and $_ -match '(?i)windowspowershell' })
    foreach ($defaultModulePath in @((Join-Path $env:ProgramFiles 'WindowsPowerShell\Modules'),
                                     (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\Modules'))) {
        if (-not @($windowsModulePaths | Where-Object { $_ -ieq $defaultModulePath }).Count) {
            $windowsModulePaths += $defaultModulePath
        }
    }
    $env:PSModulePath = ($windowsModulePaths -join ';')
}
trap { $env:PSModulePath = $originalModulePath; break }

function Assert-True {
    param([bool] $Condition, [string] $Name)
    if (-not $Condition) { throw "$Name failed." }
    Write-Host "PASS: $Name"
}

# DEFINED HERE, above every check, because PowerShell only makes a function callable
# BELOW its definition. This sat further down the file and the first check needing it
# then died with CommandNotFoundException -- which reads exactly like a broken check.
#
# STRING-AWARE, since 2026-09-30. This was `-replace '//.*$'` per line, which also stripped from the `//`
# of every URL and of every string literal containing one -- 4 of the 17 files it is applied to carry
# `://` today (AboutWindow.cs, WhisperInstaller.cs, AgentFlowModule.cs, the .wxs's xmlns lines) -- so a
# token an assertion needed after a URL on the same line vanished (a false red) and a forbidden token
# after one was hidden (a false green). No assertion reads such a line today; every new call site
# re-rolled that die (F409). The prefix before the `//` is now matched as a sequence of ordinary
# characters, complete double-quoted strings (with backslash escapes), char literals and lone slashes,
# so a `//` inside a string is not a comment. Fail-safe by construction: a line whose quotes do not
# balance (the body of a multi-line verbatim string, say) matches nothing and is left whole, which
# keeps text rather than cutting it. Per line, as before.
function Remove-LineComments {
    param([string] $Text)
    return ($Text -replace '(?m)^((?:[^"''/\n]|"(?:[^"\\\n]|\\.)*"|''(?:[^''\\\n]|\\.)*''|/(?!/))*)//.*$', '$1')
}

# S-016 (marathon-1106 lane G round 2): Windows PowerShell 5.1 turns each line a native command writes to a REDIRECTED stderr
# into an ErrorRecord, and under $ErrorActionPreference Stop the first one is a terminating error before 2>$null discards it,
# so one git warning (exit 0, stdout complete) aborted this whole file under 5.1 while pwsh 7 passed the same bytes. The
# listing runs under Continue for git's own lines only, and a failing git is loud under both engines through its exit code.
function Get-TrackedFiles {
    param([string[]] $GitArguments)
    $savedPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $listed = @(& git -C $repoRoot @GitArguments 2>$null | ForEach-Object { "$_" })
        $gitExit = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $savedPreference }
    if ($gitExit -ne 0) { throw "git $($GitArguments -join ' ') exited $gitExit." }
    return $listed
}

# Every object-initialiser body that follows `new ProcessStartInfo`, sliced on BRACE BALANCE.
#
# The slicer this replaced was the regex `new ProcessStartInfo(.*?)\}\s*;`. It was right for every
# site in the tree -- all of them close with `};` -- and wrong for the shape
# `Process.Start(new ProcessStartInfo { ... }))`, which closes with `}))`: the lazy match then ran on
# to the next `};` anywhere later in the file and judged that span instead, so a later, pinned
# initialiser's `StandardOutputEncoding =` would have cleared an unpinned site and its redirects would
# have kept the declared-vs-covered count square (F412). Counting braces from the initialiser's `{` to
# its match ends each slice where the initialiser ends, whatever follows it. Constructor arguments
# before the brace (`new ProcessStartInfo("cmd.exe", "/c") { ... }`) are skipped over; a bare
# `new ProcessStartInfo(...)` with no initialiser yields no slice, and its later property assignments
# then surface in the declared-vs-covered count exactly as before. Braces inside string literals are
# not tracked: no initialiser in the repo carries one, and the WITNESS beside the redirect check is
# where a slicer regression shows first. Takes COMMENT-STRIPPED code.
function Get-ProcessStartInfoInitialisers {
    param([string] $Code)
    $slices = @()
    $from = 0
    while ($from -lt $Code.Length) {
        $m = [regex]::Match($Code.Substring($from), 'new\s+(?:[\w.]+\.)?ProcessStartInfo\b')
        if (-not $m.Success) { break }
        $pos = $from + $m.Index + $m.Length
        while ($pos -lt $Code.Length -and [char]::IsWhiteSpace($Code[$pos])) { $pos++ }
        if ($pos -lt $Code.Length -and $Code[$pos] -eq '(') {
            $parens = 0
            do {
                if ($Code[$pos] -eq '(') { $parens++ } elseif ($Code[$pos] -eq ')') { $parens-- }
                $pos++
            } while ($pos -lt $Code.Length -and $parens -gt 0)
            while ($pos -lt $Code.Length -and [char]::IsWhiteSpace($Code[$pos])) { $pos++ }
        }
        if ($pos -ge $Code.Length -or $Code[$pos] -ne '{') { $from = $from + $m.Index + $m.Length; continue }
        $open = $pos
        $braces = 0
        do {
            if ($Code[$pos] -eq '{') { $braces++ } elseif ($Code[$pos] -eq '}') { $braces-- }
            $pos++
        } while ($pos -lt $Code.Length -and $braces -gt 0)
        $slices += $Code.Substring($open, $pos - $open)
        $from = $pos
    }
    # Enumerated on the way out; every caller wraps the call in @(), which is what keeps one slice
    # and zero slices both arrays. (`return ,$slices` double-wrapped under that @() and the first
    # run of this iterated over the array itself.)
    return $slices
}

# Synchronous reads of a redirected stream, in CODE. Strips line comments first: until 2026-09-29 the
# scan ran on the raw text, so a comment saying "never call StandardOutput.ReadToEnd()" would have
# redded the gate -- the prose-versus-code failure this file records fixing four times (F412). Two
# forms, because those are the two the repo actually uses; a sync ReadLine loop would slip through and
# is worth adding the day someone writes one.
function Get-SynchronousReadSites {
    param([string] $Text)
    $code = Remove-LineComments $Text
    return @([regex]::Matches($code,
        'Standard(?:Output|Error)\s*\.\s*(?:BaseStream\s*\.\s*CopyTo\(|ReadToEnd\(\))'))
}


$testsRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $testsRoot

# S-016 WITNESS (marathon-1106 lane G round 2; X3's F1): runs before any ordinary listing, so a git stderr line with exit 0 (a
# warning from the launching environment, or trace output) is met first inside this protected path. A plain listing and one
# with GIT_TRACE=1 (git writes trace lines to stderr, exit 0) must both succeed and return the same sequence. PowerShell 7.2 and
# later never turns redirected native stderr into an error, so there it is vacuous and says so on every run.
$savedTrace = [Environment]::GetEnvironmentVariable('GIT_TRACE', 'Process')
$plainListing = $null
$tracedListing = $null
$witnessStage = 'plain'
$witnessError = ''
try {
    try {
        $plainListing = @(Get-TrackedFiles -GitArguments 'ls-files', '-co', '--exclude-standard', '--', '*.cs')
        $witnessStage = 'traced'
        [Environment]::SetEnvironmentVariable('GIT_TRACE', '1', 'Process')
        $tracedListing = @(Get-TrackedFiles -GitArguments 'ls-files', '-co', '--exclude-standard', '--', '*.cs')
    }
    catch { $witnessError = " [$witnessStage listing threw $($_.Exception.GetType().Name)]" }
}
finally {
    # Absent comes back absent: under pwsh SetEnvironmentVariable(name, $null) leaves GIT_TRACE empty (N-tools-pwsh-null-env-restore-01).
    if ($null -eq $savedTrace) { Remove-Item -LiteralPath 'Env:GIT_TRACE' -ErrorAction SilentlyContinue }
    else { [Environment]::SetEnvironmentVariable('GIT_TRACE', $savedTrace, 'Process') }
}
$engineVacuous = $PSVersionTable.PSEdition -eq 'Core' -and $PSVersionTable.PSVersion -ge [version]'7.2'
$engineNote = if ($engineVacuous) { ' [engine-vacuous: PowerShell 7.2 and later never convert redirected native stderr]' } else { '' }
Assert-True ($null -ne $plainListing -and $null -ne $tracedListing -and $plainListing.Count -gt 0 -and
    [string]::Join([char]10, $plainListing) -ceq [string]::Join([char]10, $tracedListing)) (
    "WITNESS (S-016)$($witnessError): a git stderr line neither aborts nor changes the tracked-file listing (plain and " +
    "GIT_TRACE=1) under $($PSVersionTable.PSEdition) $($PSVersionTable.PSVersion)$engineNote")

$formPetSource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\FormCompanion.cs') -Raw
$formSpeechSource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\FormSpeech.cs') -Raw
$contextMenuSource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\ContextMenus.cs') -Raw
$startUpSource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\StartUp.cs') -Raw
$petHostSource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Plugins\CompanionHost.cs') -Raw

Assert-True (
    $formPetSource -match
        '(?s)Timer1_Tick\(.*?CheckFullScreen\(\);\s*NextStep\(\);' -and
    $formPetSource.Contains('_speech.SetFullscreenSuppressed(') -and
    $formSpeechSource.Contains(
        'internal void SetFullscreenSuppressed(bool suppressed)') -and
    -not $formSpeechSource.Contains(
        'cp.ExStyle |= 0x00000008')
) 'stationary fullscreen polling and speech z-order propagation'
Assert-True (
    $formPetSource.Contains('rctO.Right <= rctO.Left') -and
    $formPetSource.Contains('rctO.Bottom <= rctO.Top') -and
    $formPetSource.Contains('DesktopGeometry.TryScaleWindowRelativeX(')
) 'window following rejects collapsed rectangles and uses safe relative scaling'

Assert-True (
    # S4b: the AI-brain tray items (Ask / Enable-Disable) moved out of the base with the AI-brain module,
    # so the base context menu no longer carries any AI tray label. The Test Speech item stays.
    -not $contextMenuSource.Contains('&Enable AI') -and
    -not $contextMenuSource.Contains('&Disable AI') -and
    -not $contextMenuSource.Contains('As&k about my screen') -and
    -not $contextMenuSource.Contains('Unload AI (free VRAM)') -and
    -not $contextMenuSource.Contains('Load AI (uses GPU)') -and
    $contextMenuSource.Contains('Right-click the tray icon for options.')
) 'AI tray items removed from the base (moved to the AiBrain module); test-speech intact'

# Any redirected child-process output must pin its own encoding. Leaving StandardOutputEncoding unset
# decodes the stream via GetConsoleOutputCP(), which is 0 in a GUI process with no console, and .NET reads
# codepage 0 as CP_ACP (the system ANSI codepage). That silently mojibake'd every non-ASCII glyph tesseract
# read off the screen before it ever reached the model. Repo-wide because the next redirect will be written
# by someone who never met this bug.
#
# PER SITE, BOTH STREAMS, AND A FLOOR. All three of those were missing and each hid a real hole:
#
#   Per FILE meant one pin anywhere cleared a file however many redirect sites it had.
#   tools\ShimejiConvert.Engine\Engine.cs has TWO ProcessStartInfo blocks; deleting the pin from the
#   second left this check green with the live CP_ACP bug it exists to prevent.
#
#   Stdout ONLY meant RedirectStandardError with no StandardErrorEncoding was never checked at all,
#   and stderr is where child processes put the diagnostics you read when something has gone wrong.
#
#   No floor meant a moved or renamed tree yields zero files and the check passes on no evidence --
#   the same defect this file already guards against for the .wxs loop and the CI script set.
#
# Asserts that AN encoding is pinned, not that it is UTF-8: WebPLoader.cs pins Latin1 on stdout
# deliberately, and a UTF-8 assertion would fail correct code.
# The per-file judgement, as a FUNCTION so each offender branch has a positive control of its own
# (R-067). The WITNESS trio below the check exercised the two helpers -- the slicer and the
# synchronous-read finder -- while the decision that turns their output into an offender was inline in
# the file loop and nothing in the gate ever fed it a positive case: `-notmatch 'StandardOutputEncoding'`
# becoming `-match` would have kept every witness green and been caught only by
# tests/mutate-hardening-guards.py, which is not part of the gate. Takes COMMENT-STRIPPED code and the
# file's display name; answers with the offenders and the number of initialiser sites it judged (site
# numbers in the offender text are per file), because the floor after the loop counts sites across
# files. ONE object back (a hashtable), not two values: a function that returns an array enumerates it
# on the way out, which is how the slicer's `return ,$slices` once double-wrapped.
function Get-RedirectOffenders {
    param([string] $Code, [string] $Relative)
    $offenders = @()
    $sites = 0

    # DRAIN ORDER, REPO-WIDE -- and judged BEFORE the redirect admission below, for every file handed in
    # (RA-360). A SYNCHRONOUS read of a redirected stream blocks until that stream hits EOF, which for a
    # child process means it exited -- so any WaitForExit(timeout) after one is unreachable until the
    # thing it was meant to bound has already resolved itself. WebPLoader.cs did
    # `StandardOutput.BaseStream.CopyTo(...)` before `WaitForExit(30000)`, so a dwebp that hung without
    # closing stdout hung the converter forever and the 30 seconds never applied. Async reads
    # (ReadToEndAsync, CopyToAsync) do not have the problem, and every other site in the repo already
    # used them. Three named files had this pinned individually; nothing asserted it for the rest, and
    # the fourth site was exactly where the defect was. Until 2026-09-30 this scan sat AFTER the
    # admission test, so a file that drains a stream whose ProcessStartInfo (and redirect assignment)
    # lives in another file -- a shared runner helper -- was never scanned at all, under a heading that
    # said repo-wide; the WITNESS below feeds it exactly that fixture.
    foreach ($syncRead in @(Get-SynchronousReadSites $Code)) {
        $line = ($Code.Substring(0, $syncRead.Index) -split "`n").Count
        $offenders += ("$Relative`:$line reads a redirected stream SYNCHRONOUSLY " +
            "($($syncRead.Value.Trim())), which blocks until the child exits and makes any " +
            'WaitForExit timeout after it unreachable -- use ReadToEndAsync/CopyToAsync')
    }

    # Admission for the ENCODING half: only a file that assigns a redirect has initialiser sites to judge.
    if ($Code -notmatch 'RedirectStandard(Output|Error)\s*=\s*true') {
        return @{ Offenders = $offenders; Sites = $sites }
    }
    $coveredRedirects = 0
    # One ProcessStartInfo initialiser at a time, each sliced from its opening brace to the brace
    # that closes it (see Get-ProcessStartInfoInitialisers for why not the next `};`). Slicing per
    # initialiser is what makes this per-SITE: two sites in one file are judged separately.
    foreach ($body in @(Get-ProcessStartInfoInitialisers $Code)) {
        $redirectsOut = $body -match 'RedirectStandardOutput\s*=\s*true'
        $redirectsErr = $body -match 'RedirectStandardError\s*=\s*true'
        if (-not ($redirectsOut -or $redirectsErr)) { continue }
        $coveredRedirects += [regex]::Matches($body, 'RedirectStandard(Output|Error)\s*=\s*true').Count
        $sites++
        if ($redirectsOut -and ($body -notmatch 'StandardOutputEncoding\s*=')) {
            $offenders += "$Relative (site $sites): stdout redirected, encoding unpinned"
        }
        if ($redirectsErr -and ($body -notmatch 'StandardErrorEncoding\s*=')) {
            $offenders += "$Relative (site $sites): stderr redirected, encoding unpinned"
        }
    }

    # COVERAGE, not just correctness -- the same hole as the per-FILE one above, one level further
    # out. The slice only understands the object-initialiser form `new ProcessStartInfo { ... };`. A
    # file that instead writes `psi.RedirectStandardOutput = true;` after construction still PASSES
    # the admission test above, then yields no blocks, so it contributes zero sites and zero
    # offenders and is silently never judged. Counting what was admitted against what was actually
    # sliced turns that blind spot into a named failure.
    #
    # Latent in the tree and deliberately left that way: every redirect assignment in the repo sits in
    # an initialiser, so this adds no work now. It stops being latent the first time anyone writes the
    # other form -- which is the form ContentCatalogAssets.ps1 uses, in PowerShell, where nothing
    # scans it at all. Its positive control is the WITNESS below, not a file in the tree.
    $declaredRedirects = [regex]::Matches($Code, 'RedirectStandard(Output|Error)\s*=\s*true').Count
    if ($declaredRedirects -gt $coveredRedirects) {
        $offenders += ("$Relative`: $($declaredRedirects - $coveredRedirects) redirect " +
            'assignment(s) sit outside a ProcessStartInfo initialiser, so this scan cannot judge ' +
            'their encoding -- move them into the initialiser, or teach this check that form')
    }
    return @{ Offenders = $offenders; Sites = $sites }
}

$redirectOffenders = @()
$redirectSiteCount = 0
# THE BRANCH'S files, from git, not everything under the checkout. Get-ChildItem -Recurse descended
# into `.claude\worktrees\` (not hidden), where a git worktree of ANOTHER branch is a full second copy
# of the tree, so an unpinned site on that branch failed this gate on master and a stale copy of a
# pinned site kept the floor below satisfied (F411); the shell-parity block further down already
# scopes itself with `git ls-files` for the same reason. `-co --exclude-standard` is tracked PLUS
# untracked-not-ignored, so a brand-new .cs with a fresh redirect is judged before it is staged, while
# `.claude/`, bin\ and obj\ are ignored and drop out. Measured 2026-09-30: 213 files either way on
# this tree, with no file on one side only.
$redirectScanFiles = @(Get-TrackedFiles -GitArguments 'ls-files', '-co', '--exclude-standard', '--', '*.cs' | ForEach-Object {
    $p = Join-Path $repoRoot ($_ -replace '/', '\')
    if (Test-Path -LiteralPath $p -PathType Leaf) { Get-Item -LiteralPath $p }
})
foreach ($file in $redirectScanFiles |
        Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' }) {
    # Comment-stripped throughout, so a redirect mentioned in prose neither admits a file nor counts
    # as a declared assignment the slicer then fails to cover. Every file is judged, admitted or not:
    # the synchronous-read half has no admission (RA-360).
    $judged = Get-RedirectOffenders (Remove-LineComments (Get-Content -LiteralPath $file.FullName -Raw)) (
        $file.FullName.Substring($repoRoot.Length + 1))
    $redirectOffenders += @($judged.Offenders)
    $redirectSiteCount += $judged.Sites
}
Assert-True ($redirectSiteCount -ge 6) (
    "there are redirect sites to check at all (found $redirectSiteCount, floor 6)")
Assert-True ($redirectOffenders.Count -eq 0) (
    'every redirected child stream pins its own encoding, per SITE' +
    $(if ($redirectOffenders.Count -gt 0) { " (offenders: $($redirectOffenders -join '; '))" } else { '' }))

# WITNESSES FOR THE JUDGEMENT ITSELF (R-067, RA-360): one fixture per offender branch, each expected to
# name exactly one offender and to count the sites the fixture really has, then a pinned fixture that
# must name none. Fed to the same function the loop above calls, so a branch deleted or inverted there
# fails HERE, in the gate, rather than only under the mutation harness. The fourth fixture is the RA-360
# shape: a synchronous read in a file that assigns no redirect of its own, which the loop's old
# admission test used to skip before the scan ran.
$redirectJudgementWitnesses = @(
    @{ Name = 'stdout unpinned'; Sites = 1; Offender = 'stdout redirected, encoding unpinned'
       Code = 'var psi = new ProcessStartInfo { FileName = "x", RedirectStandardOutput = true };' },
    @{ Name = 'stderr unpinned'; Sites = 1; Offender = 'stderr redirected, encoding unpinned'
       Code = 'var psi = new ProcessStartInfo { FileName = "x", RedirectStandardError = true };' },
    @{ Name = 'redirect outside an initialiser'; Sites = 0; Offender = 'sit outside a ProcessStartInfo initialiser'
       Code = 'var psi = new ProcessStartInfo("x"); psi.RedirectStandardOutput = true;' },
    @{ Name = 'synchronous read in a file that declares no redirect'; Sites = 0; Offender = 'reads a redirected stream SYNCHRONOUSLY'
       Code = 'string all = process.StandardOutput.ReadToEnd();' }
)
foreach ($witness in $redirectJudgementWitnesses) {
    $judgedWitness = Get-RedirectOffenders $witness.Code 'witness.cs'
    Assert-True (@($judgedWitness.Offenders).Count -eq 1 -and $judgedWitness.Sites -eq $witness.Sites -and
        @($judgedWitness.Offenders)[0] -cmatch [regex]::Escape($witness.Offender)) (
        "WITNESS: the redirect judgement reports $($witness.Name) as exactly one offender" +
        " (got $(@($judgedWitness.Offenders).Count) offender(s), $($judgedWitness.Sites) site(s))")
}
$judgedPinned = Get-RedirectOffenders (
    'var psi = new ProcessStartInfo { FileName = "x", RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };') 'witness.cs'
Assert-True (@($judgedPinned.Offenders).Count -eq 0 -and $judgedPinned.Sites -eq 1) (
    'WITNESS: the redirect judgement names no offender for a pinned initialiser and counts its one site' +
    " (got $(@($judgedPinned.Offenders).Count) offender(s), $($judgedPinned.Sites) site(s))")

# WITNESS for the slicer: the exact shape the regex slicer got wrong. Two initialisers, the first an
# unpinned site closed by `}))`, the second pinned and closed by `};`, then a bare constructor. The
# old slicer returned ONE span running from the first `new` to the second `};`, in which the pin
# cleared the unpinned site. The brace walk must return two slices, and only the second may carry the
# pin. Fed through the same function the loop above uses, so a slicer regression fails here by name.
$slicerProbe = @'
using (Process p = Process.Start(new ProcessStartInfo { FileName = "a", RedirectStandardOutput = true })) { }
var psi = new ProcessStartInfo("cmd.exe", "/c dir") { RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
var bare = new ProcessStartInfo();
'@
$slicerSites = @(Get-ProcessStartInfoInitialisers $slicerProbe)
Assert-True ($slicerSites.Count -eq 2) (
    'WITNESS the initialiser slicer separates a site closed by }))' + ' from the site closed by };' +
    ' after it (found ' + $slicerSites.Count + ' slices, expected 2)')
Assert-True (
    $slicerSites.Count -eq 2 -and
    ($slicerSites[0] -notmatch 'StandardOutputEncoding') -and
    ($slicerSites[1] -match 'StandardOutputEncoding\s*=')
) 'WITNESS the pin in the second initialiser does not leak into the unpinned first one'
# WITNESS for the synchronous-read scan: the same call as a comment must not count, and as code must.
Assert-True (
    @(Get-SynchronousReadSites '    // never call proc.StandardOutput.ReadToEnd() here').Count -eq 0 -and
    @(Get-SynchronousReadSites '    string all = proc.StandardOutput.ReadToEnd();').Count -eq 1
) 'WITNESS the synchronous-read scan sees code and ignores comments'

# Module payloads must be unpacked OFF the UI thread. fortunes.zip is ~31 MB, and unpacking it
# synchronously froze the settings window for seconds during an install or update. Nothing else catches
# this: there is no .editorconfig and CA1849 is not surfaced at warning severity, which is how the
# synchronous version shipped in the first place.
$modulesPaneSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'src\Portable\Wpf\ModulesPaneControl.cs') -Raw
Assert-True (
    $modulesPaneSource.Contains('ZipFile.ExtractToDirectoryAsync(') -and
    $modulesPaneSource -notmatch '(?<!Async)\bExtractToDirectory\('
) 'module payloads are extracted asynchronously, never on the UI thread'

# THE SAME RULE, AT THE OTHER SITE. The check above names ModulesPaneControl.cs only, so Companion
# Studio's import sat outside every check while doing strictly MORE work on the UI thread: a skin zip
# extracted inline, then SpriteSheetBuilder.Build (up to 8 full composite + PNG-encode + base64 passes
# over a sheet as large as 4096x4096) and SoundBaker (one ffmpeg per unique clip, 30s cap, up to 64),
# all from a click handler.
#
# PetStudio WRAPS rather than calling an Async overload, because ShimejiEngine.ConvertSkin and
# BundleConverter.ConvertBundle have none -- so what is asserted here is the wrapping itself.
# Asserting merely that Task.Run appears somewhere in the file would pass on a version that wrapped
# something else and still converted inline.
$petStudioWindowSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\PetStudio\PetStudioWindow.cs') -Raw
$petStudioFlat = ($petStudioWindowSource -replace '\s+', ' ')
Assert-True (
    # SkinZip since 2026-11-04: ZipFile.ExtractToDirectory refused every Dropbox folder download (an entry
    # named "/"). The name changed; the rule asserted here, extraction off the UI thread, did not.
    $petStudioFlat.Contains('await Task.Run(delegate { SkinZip.ExtractToDirectory(') -and
    $petStudioFlat.Contains('await Task.Run(delegate { string e; ConversionResult r = ShimejiEngine.ConvertSkin(') -and
    $petStudioFlat.Contains('await Task.Run(delegate { string e; ConversionResult r = BundleConverter.ConvertBundle(')
) 'Companion Studio extracts and converts off the UI thread, not inline from the click handler'

# A pet's speech preference must NEVER be keyed by the raw pet-mix id. The mix writes the active/default pet
# as "", but "" in triggerSpeech already means the ALL-PETS entry -- so keying a real pet as "" silently
# rewrites the global preference, and it LOOKS correct because the lookup falls back to global. Every pet type
# other than the active one would test fine. Exactly the class of bug this file exists to catch.
Assert-True (
    $contextMenuSource.Contains('SpeechRoutingKey(') -and
    $contextMenuSource -notmatch 'SetTriggerSpeechModule\(\s*(entry\.Id|mixId)\b' -and
    $petHostSource.Contains('SpeechRoutingKey(')
) 'a pet speech preference is keyed by the routing key, never by the raw mix id'

# The module tray section anchors after Pet Speech. Anchoring on Test Speech (as it did before Pet Speech was
# inserted between them) drops module items into the middle of the base's own speech block.
Assert-True (
    $contextMenuSource.Contains('petSpeechMenuItem ?? testSpeechMenuItem')
) 'module tray items are anchored after the Pet Speech item'

# A reaction belongs to ONE pet. The base's poke sass used to go through SayAll, which is the reported bug:
# poke one pet and every pet on screen says the same line at the same moment.
Assert-True (
    $startUpSource -notmatch 'RandomSass\(\)[\s\S]{0,200}SayAll\('
) 'the poke sass is spoken by the poked pet, not broadcast'

# SayAll and PlayAnimationOnAll must skip authoring previews. They walked sheeps[] directly, so a preview pet
# spoke and emoted -- contradicting the documented "previews are invisible to modules" invariant, which
# otherwise rests solely on DeriveOnScreenMix.
Assert-True (
    # SayAll delegates to ShowBubbleOnAll, which is the one place an unaddressed message is spoken, so that is
    # where the preview filter has to live. It no longer fans out -- it picks ONE speaker -- so the filter now
    # sits one hop deeper, in DefaultSpeaker. Both hops are asserted: ShowBubbleOnAll must resolve its target
    # through DefaultSpeaker, and DefaultSpeaker must enumerate PersistentPets rather than walking sheeps[].
    $startUpSource -match '(?s)internal void ShowBubbleOnAll\([\s\S]{0,400}?DefaultSpeaker\(\)' -and
    $startUpSource -match '(?s)internal FormCompanion DefaultSpeaker\([\s\S]{0,600}?PersistentPets\(\)' -and
    $startUpSource -match '(?s)public void SayAll\(string text\)[\s\S]{0,600}?ShowBubbleOnAll\(' -and
    $startUpSource -match '(?s)internal void PlayAnimationOnAll\([\s\S]{0,600}?PersistentPets\(\)'
) 'broadcast speech and animation skip preview pets'

# An unaddressed message must reach exactly ONE pet. Every pet saying the same line at the same instant is the
# reported bug, and the ABI comment on SayAll called it out long before it was fixed. Asserting the absence of
# the fan-out, because the presence of DefaultSpeaker above does not prove the loop is gone.
Assert-True (
    $startUpSource -notmatch '(?s)internal void ShowBubbleOnAll\([\s\S]{0,400}?foreach[\s\S]{0,80}?PersistentPets\(\)'
) 'an unaddressed message is spoken by one pet, not broadcast to every pet'

# A module can hold an ICompanion across a slow await and there is no CompanionRemoved event, so Say must tolerate a pet
# that has closed rather than throwing out of the module's call.
Assert-True (
    $petHostSource -match '(?s)public void Say\(ICompanion pet, string text\)[\s\S]{0,300}?IsDisposed'
) 'IHost.Say guards a disposed pet'

# Module audio must NEVER enter AudioOutput._cache. That table is keyed by byte[] REFERENCE identity and
# holds each decode for as long as its SOURCE array lives, so caching synthesized speech would pin every line
# the pet is still holding -- plus a mixer-format buffer roughly 7x larger than the input -- for no reuse at
# all, because no two spoken lines share bytes. The engine path caches on purpose (a pet has a fixed
# set of animation sounds); the module path must not. Nothing else can catch this: it leaks slowly, only with
# a voice module installed, and never fails a test.
$audioSource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\AudioOutput.cs') -Raw
# Sliced by POSITION rather than brace-matched. A regex counting braces cannot see past PlayOwned's inner
# lock block, so it silently passed even with `_cache[audio] = samples` injected -- found by negative-testing
# the check itself, which is the only way that class of dud assertion ever surfaces.
$playOwnedStart = $audioSource.IndexOf('public bool PlayOwned(')
$playOwnedEnd = $audioSource.IndexOf('public bool StopOwned(')
Assert-True (
    $playOwnedStart -gt 0 -and $playOwnedEnd -gt $playOwnedStart -and
    -not $audioSource.Substring($playOwnedStart, $playOwnedEnd - $playOwnedStart).Contains('_cache')
) 'module audio is never entered into the decode cache'

# The shared notification sound's three layers -- the notificationSounds switch, the master volume, the
# output device -- live in NotificationSound.Play, and --audio-selftest asserts all three (and their ORDER)
# with no device. What nothing there can see is whether StartUp's seam still routes through it. That method
# shipped as a literal `return false;` while the ABI already advertised IHost.PlayNotificationSound, so
# reverting it -- by a bad merge, or by someone "inlining" the gates -- restores a build where every gate is
# green and every module is silent, which is exactly the state this feature was added to end.
#
# The CALL with both of its real arguments, not merely the name: a body that passed null for either would
# gate on nothing (null settings answers NoSettings, null output answers NoDevice) and still compile, still
# return a bool, and still look right in a diff.
#
# MATCHED ON COMMENT-STRIPPED SOURCE, because it used to match the raw text with a 120-character
# window between the signature and the call -- so adding a comment that EXPLAINED the call broke the
# assertion while satisfying everything it is about. A source check whose verdict depends on how much
# prose sits beside the code is measuring the wrong thing.
Assert-True (
    (Remove-LineComments $startUpSource) -match '(?s)internal bool PlayNotificationSound\(string moduleId\)[\s\S]{0,160}?NotificationSound\.Play\(Program\.MyData, audioOutput,[\s\S]{0,120}?== NotificationOutcome\.Played'
) 'the notification-sound seam routes through the gated policy, with the live settings and output'

# The faceCursor DISPATCH. Converted gaze animations carry <action>faceCursor</action>, the validator accepts
# it, and the pure facing rule is asserted in --hardening-selftest -- but none of that reaches a pet unless
# SetNewAnimationCore actually calls FaceTheCursor when the tag is present. Delete the call and every other
# check in the project still passes: the animation plays, just never aimed. A source-text check because the
# real thing needs a live form, a real cursor and a loaded pet.
Assert-True (
    $formPetSource -match '(?s)"faceCursor"[\s\S]{0,200}?FaceTheCursor\(\);' -and
    # ...and it must SET facing, not toggle it. FlipOrientation here would be wrong half the time, which is
    # exactly the bug that looks like "the gaze works, sometimes".
    $formPetSource -match '(?s)private void FaceTheCursor\(\)[\s\S]{0,600}?IsMovingLeft = ShouldFaceLeft\('
) 'a faceCursor animation aims the pet at the pointer on entry'

# All THREE window borders must raise their discriminator. The flag algebra is asserted in
# --hardening-selftest, but nothing there can see whether the detection sites actually pass the new value:
# revert any one of them to a bare WINDOW and every other check stays green while that edge silently stops
# being distinguishable. Anchored on the three distinct comparisons so the checks cannot pass by matching
# the same line three times.
# Anchored on each site's own comment rather than on its comparison: the comparisons sit several hundred
# characters from the call once the reasoning above them is written down, and a distance-based anchor that
# has to be widened every time a comment grows is a check that will eventually be widened into uselessness.
Assert-True (
    $formPetSource -match '(?s)// left window border![\s\S]{0,600}?TOnly\.WINDOW \| TNextAnimation\.TOnly\.WINDOW_LEFT' -and
    $formPetSource -match '(?s)// right window border![\s\S]{0,600}?TOnly\.WINDOW \| TNextAnimation\.TOnly\.WINDOW_RIGHT' -and
    $formPetSource -match '(?s)FallDetect\(y\)[\s\S]{0,600}?TOnly\.WINDOW \| TNextAnimation\.TOnly\.WINDOW_TOP'
) 'each window border raises which edge it is'

# Window-side grip: the parts that need a real window on screen and so cannot be asserted anywhere else.
#
# 1. The rect is RE-READ every tick. Caching it at grip time leaves a pet pinned to where a window used to
#    be after you drag, resize or close it, which is the most obviously broken thing this can do.
# 2. A degenerate rect releases. Minimised windows report one, and pinning to it teleports the pet.
# 3. hwndWindow is a PROPERTY that clears the grip. Nine sites drop that handle for their own reasons and a
#    grip surviving one of them pins the pet to a window it is no longer tracking.
# Since lane bl/d the re-read and the release test are one method, GripWindowLost (N-bd-int-w3-13 added the cloak to
# it, N-audit-1106-228 the visible frame), called by the grip branch with the live handle: 1 is the call, 2 its body.
Assert-True (
    $formPetSource -match '(?s)windowGrip != WindowGrip\.None[\s\S]{0,600}?if \(GripWindowLost\(hwndWindow, out gripRect\)\)' -and
    $formPetSource -match '(?s)static bool GripWindowLost\(IntPtr window, out NativeMethods\.RECT rect\)[\s\S]{0,400}?!SurfaceRect\(window, out rect\) \|\|\s*rect\.Right <= rect\.Left \|\| rect\.Bottom <= rect\.Top;' -and
    # The CONDITION, not just the assignment. Asserting only that the property body mentions
    # `windowGrip = WindowGrip.None` passes a setter whose guard has been disabled -- the statement is
    # still there, just unreachable. Negative-tested: this is the version that fails when the guard goes.
    $formPetSource -match '(?s)IntPtr hwndWindow\s*\{[\s\S]{0,900}?if \(value == \(IntPtr\)0\)[\s\S]{0,300}?windowGrip = WindowGrip\.None;'
) 'a window grip re-reads the window every tick and is dropped with the handle'

# The vertical limits of a grip are the WINDOW's, and they must be tested BEFORE the screen ones. Reorder
# them and a gripping pet climbs straight past the frame it is holding, up to the top of the screen.
#
# By POSITION rather than by a bounded regex, because the property is an ordering and a distance-based
# pattern only approximates it: the branch is nearly two thousand characters long, so any regex wide enough
# to span it would also match the two branches in the wrong order.
$gripBranch = $formPetSource.IndexOf('else if (gripping)')
$downBranch = $formPetSource.IndexOf('else if(y > 0)')
Assert-True (
    $gripBranch -gt 0 -and $downBranch -gt $gripBranch -and
    $formPetSource.Substring($gripBranch, $downBranch - $gripBranch).Contains('gripRect.Bottom') -and
    $formPetSource.Substring($gripBranch, $downBranch - $gripBranch).Contains('gripRect.Top')
) 'a gripping pet is bounded by the window, checked before the screen'

# Letting go must work in both directions. ReleaseWindowGrip implements "let go" by playing the fall
# animation; nothing did the inverse, so a graph that transitioned INTO fall by its own <next> edge kept the
# grip. Under a window that is permanent: the underside branch above pins y to 0 and both of its release
# conditions test y, so neither can ever fire again.
#
# GripMustRelease is a pure static with its own assertions in --hardening-selftest, so what is checked HERE is
# the thing a unit test cannot see: that SetNewAnimationCore actually calls it, and that the call is wired to
# the fall animation and to clearing hwndWindow. A correct predicate nobody invokes is the exact failure mode
# the standing rule about source-text checks warns about.
$setNewCore = $formPetSource.IndexOf('private void SetNewAnimationCore(int id)')
$coreEnd    = $formPetSource.IndexOf('private void NextStep()', $setNewCore)
$coreBody   = if ($setNewCore -gt 0 -and $coreEnd -gt $setNewCore) { $formPetSource.Substring($setNewCore, $coreEnd - $setNewCore) } else { '' }
Assert-True (
    $coreBody -match 'GripMustRelease\(' -and
    # ...told which animation it is entering, or it can never answer the fall case.
    $coreBody -match '(?s)GripMustRelease\([\s\S]{0,200}?id == Animations\.AnimationFall' -and
    # ...and the release it guards is the one that clears the handle. Clearing windowGrip alone leaves the
    # pet "on" a window it is no longer pinned to, which is why ReleaseWindowGrip exists as one place.
    $coreBody -match '(?s)GripMustRelease\([\s\S]{0,400}?hwndWindow = \(IntPtr\)0'
) 'entering an animation that cannot hold a grip drops the window handle'

# The Pets pane diffed the catalog by ID alone, so a pet already installed was filtered out of "available to
# download" however much its CONTENT had changed. A corrected pet reached new downloads only, and the pane said
# "you already have every available pet" while an update sat there. CompanionProvenance now answers it by hash.
#
# Asserted HERE rather than only in the unit table because the classifier is useless unless the pane calls it,
# and because the shipped bug was precisely a missing comparison rather than a wrong one.
$petsPane = Get-Content -Raw (Join-Path $repoRoot 'src\Portable\Wpf\CompanionsPaneControl.cs')
Assert-True (
    # A third list exists and is rendered from a STALENESS diff, not from the id diff. Asserted
    # against the SHARED classifier rather than against the pane's own expression: the first form of
    # this clause pinned the literal `IsStale(FreshnessOf(pet))`, which is an implementation and not
    # the property -- so collapsing the pane's duplicate hashing onto CompanionProvenance.StaleInstalled
    # broke the check while strictly improving what it was protecting. Re-pointed by marathon-1201 lane w2-catalog
    # (round 11 closing fix, F1): the pane takes the same set with each card's line, StaleInstalledDescribed, which
    # StaleInstalled now reads its freshness from.
    $petsPane -match '(?s)private static List<StalePet> DiffStale\([\s\S]{0,900}?CompanionProvenance\.StaleInstalledDescribed\(' -and
    # Follow the description from the lookup result into the returned row and the actual card's text block.
    $petsPane -match '(?ms)^\s*if\s*\(!stale\.TryGetValue\(pet\.Id, out seen\)\) continue;\s*result\.Add\(new StalePet\s*\{[^}]*\bText\s*=\s*seen\.Text\s*\}\);' -and
    $petsPane -match '(?m)^\s*_updatesGrid\.Children\.Add\(BuildUpdateCard\(entry\)\);' -and
    $petsPane -match '(?ms)^\s*private FrameworkElement BuildUpdateCard\(StalePet entry\)[^}]*\}\);\s*sp\.Children\.Add\(new TextBlock\s*\{\s*Text\s*=\s*entry\.Text\s*,' -and
    # ...and it is actually wired to the button that checks the catalog, or nothing ever populates it.
    $petsPane -match '(?s)CheckButton_Click[\s\S]{0,1600}?DiffStale\(' -and
    $petsPane -match '(?s)CheckButton_Click[\s\S]{0,1800}?RenderUpdates\(' -and
    # The freshness verdict must come from the shared classifier, not from a second opinion in the UI.
    # It used to call Classify directly; it now calls FreshnessOfInstalled, which wraps Classify and is
    # shared with the weekly background check, so the pane and the notification cannot disagree.
    $petsPane -match 'CompanionProvenance\.FreshnessOfInstalled\(' -and
    # Installing must stamp provenance from the DOWNLOADED BYTES. Stamping from a re-read file would still
    # work today, but hashing what was verified is what makes the comparison exact. Re-pointed by marathon-1201's tick
    # lane (round two): the pane writes nothing itself; CatalogTickInstall.Execute writes the stamp, from the hash of the
    # downloaded main member's bytes, as a recorded write.
    (Get-Content -Raw (Join-Path $repoRoot 'src\dotNet\CatalogTickInstall.cs')) -match 'StampBytes\(CompanionProvenance\.HashBytes\(bytesByKey\[plan\.MainKey\]\)\)' -and
    # And the confirm prompt must be driven by the classifier, so the prompt cannot disagree with the badge.
    $petsPane -match 'CompanionProvenance\.UpdateWouldDiscardChanges\(' -and
    # The status line has to be derived from the STALE count too. The old one read "you already have every
    # available pet", which was true by the ID diff and false in the only sense that mattered, and a pane that
    # renders the update cards while still saying that is the shipped bug with extra steps.
    #
    # Deliberately NOT a ban on that sentence: the comments in there explain the bug and quote it, and a check
    # that forbids describing a bug is a check that gets deleted. Assert the derivation instead.
    $petsPane -match '(?s)stalePets\.Count[\s\S]{0,600}?_status\.Text'
) 'the Pets pane offers a content update, stamps what it installed, and says so'

# Hashing every installed catalog companion must happen OFF the UI thread, on every path that does it.
#
# RefreshCatalogOnOpen has said so in a comment since it was written, and the button did it
# synchronously anyway -- so the pane froze for the duration of a SHA-256 over the whole installed
# library precisely when the user had just asked it to do something. A comment on one path is not a
# property of the pane.
#
# Counted rather than pattern-ordered: every DiffStale CALL must be the body of a Task.Run, so a
# fourth call site added later cannot quietly be synchronous.
$diffStaleTotal = ([regex]::Matches($petsPane, 'DiffStale\(')).Count
$diffStaleDeclared = ([regex]::Matches($petsPane, 'private static List<StalePet> DiffStale\(')).Count
$diffStaleOffThread = ([regex]::Matches($petsPane, 'Run\(delegate \{ return DiffStale\(')).Count
Assert-True (($diffStaleTotal - $diffStaleDeclared) -gt 0) (
    "the Pets pane calls DiffStale somewhere (found $($diffStaleTotal - $diffStaleDeclared) calls)")
Assert-True (($diffStaleTotal - $diffStaleDeclared) -eq $diffStaleOffThread) (
    'every Pets-pane staleness diff runs off the UI thread' +
    " ($($diffStaleTotal - $diffStaleDeclared) calls, $diffStaleOffThread of them inside a Task.Run)")

# The classification must TRAVEL to the card. Recovering it from the id costs another SHA-256 of the
# same file, which is what BuildUpdateCard did: DiffStale classified every installed catalog pet, then
# each card re-hashed the one it was rendering, on the UI thread, for a string it had already computed.
Assert-True (
    $petsPane -match '(?s)private FrameworkElement BuildUpdateCard\(StalePet entry\)[\s\S]{0,600}?CompanionFreshness freshness = entry\.Freshness;'
) 'a stale companion card reads the freshness the diff already computed instead of re-hashing'

# The window UNDERSIDE, checked before the screen's top border for the same reason the window top is
# checked before the taskbar: a window is inside the screen, so testing the screen first lets a jumping pet
# pass straight through one on its way to the top of the display.
#
# Ordering alone is not the property, and asserting only that was negative-tested away: a RiseDetect call
# that appears first but is gated behind something unreachable still satisfies it. The load-bearing part is
# that the screen-top test is CHAINED off the underside result (`else if`), so the two cannot both fire on
# one tick -- a pet that just grabbed an overhang must not also be snapped to the top of the display.
$upBranch    = $formPetSource.IndexOf('else if(y < 0)')
$screenTop   = $formPetSource.IndexOf('else if (PositionY + y < workArea.Y)', $upBranch)
$riseCall    = $formPetSource.IndexOf('RiseDetect(y, ins)', $upBranch)
Assert-True (
    $upBranch -gt 0 -and $riseCall -gt $upBranch -and $screenTop -gt $riseCall -and
    # ...and nothing re-tests the screen top unconditionally alongside it.
    $formPetSource.IndexOf('if (PositionY + y < workArea.Y)', $upBranch) -eq ($screenTop + 5)
) 'a window underside is checked before the top of the screen, and the screen top is chained off it'

# RiseDetect claims hwndWindow on the way in. If nothing wants to hang there it MUST give it back, or the
# pet believes it is standing on a window it is merely underneath and the gravity branch starts following
# that window around.
Assert-True (
    $formPetSource -match '(?s)RiseDetect\(y, ins\)[\s\S]{0,1600}?else\s*\{[\s\S]{0,400}?hwndWindow = \(IntPtr\)0;'
) 'a refused window underside gives the window handle back'

# A maximised window's bottom edge sits on the work area, directly over a pet standing on the taskbar.
# Without the clearance test the pet grabs the underside on the first tick of every jump it ever makes.
Assert-True (
    $formPetSource -match '(?s)private WindowTopHit RiseDetect\([\s\S]{0,3000}?rct\.Bottom >= ScreenArea\.Y \+ ScreenArea\.Height'
) 'the underside test ignores a window whose bottom is the work area'

# A pane's Load() MUST run before its Schema is read. Two dynamic dropdowns now depend on it -- the
# Preferences "pet that speaks for the app" and Reminder's per-calendar "Reminder pet" -- because both
# repopulate their Options from the pets currently on screen inside Load(). Reverse the two lines and nothing
# throws, nothing fails a build, and both dropdowns silently freeze at whatever list existed when the pane was
# constructed: the pets you added since simply never appear. Asserting the ORDER, not the presence of either
# statement, because both statements survive the reordering that breaks this.
# Strip line comments so an invariant cannot be satisfied -- or an ordering check inverted -- by prose. This
# repo has been bitten four times by a source check that a comment alone was enough to pass.
$optionsWindowSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'src\Portable\Wpf\OptionsWindow.cs') -Raw
# Comments stripped FIRST. This check previously read raw source, and a comment saying
# 'runs BEFORE _pane.Schema is read below' landed earlier in the file than the read it was
# describing -- so the order assertion inverted and failed on correct code. A source check
# that cannot tell code from prose is measuring the wrong thing in either direction.
$optionsWindowCode = Remove-LineComments $optionsWindowSource
$buildStart  = $optionsWindowCode.IndexOf('public FrameworkElement Build()')
$loadCall    = [Math]::Max($optionsWindowCode.IndexOf('_pane.Load()', $buildStart),
                           $optionsWindowCode.IndexOf('_pane.LoadPending(', $buildStart))
$schemaRead  = $optionsWindowCode.IndexOf('_pane.Schema', $buildStart)
Assert-True (
    $buildStart -gt 0 -and $loadCall -gt $buildStart -and $schemaRead -gt $loadCall
) 'a pane Load() runs before its Schema is read, so a dropdown can offer live options'

# ...and that the two panes actually USE that window, rather than merely declaring a field. A dropdown whose
# Options are only set at construction is the frozen case above.
$optionsShellSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'src\Portable\Wpf\OptionsShell.cs') -Raw
# CONTAINMENT, not distance. This was a regex with a 4000-character budget between "Load = delegate" and
# "speakerField.Options =", which is a proxy for "inside the Load body" that stops being true the moment
# anything else is added to that body -- as adding the diagnostic-log fields did. It then fails against
# correct code, which is the worst kind of check: it trains you to widen the number rather than read it.
# Load runs before Save in this initializer, so "between the two" is the real relationship.
$loadAt    = $optionsShellSource.IndexOf('Load = delegate')
$saveAt    = $optionsShellSource.IndexOf('Save = delegate', [Math]::Max($loadAt, 0))
$optionsAt = $optionsShellSource.IndexOf('speakerField.Options =', [Math]::Max($loadAt, 0))
Assert-True (
    $loadAt -ge 0 -and $saveAt -gt $loadAt -and $optionsAt -gt $loadAt -and $optionsAt -lt $saveAt
) 'the speaker dropdown refreshes its options inside Load, not only at construction'

# There is ONE fullscreen detector and every scan lands in NoteFullscreenScan. Two implementations of
# "is a game running" would drift, and only one of them has --fullscreen-selftest behind it. The
# spawn-time check in FormCompanion deliberately scans for itself (a companion appearing on a blocked
# monitor cannot wait for the next cycle) and so it has to hand the whole blocked-monitor array up,
# before narrowing to its own monitor -- a module asking the question means ANY monitor, and an
# alt-tabbed game still owns its VRAM.
Assert-True (
    $formPetSource -match '(?s)FullscreenScan\.BlockedMonitors\([\s\S]{0,600}?NoteFullscreenScan\(blocked\)' -and
    $startUpSource -match '(?s)internal void NoteFullscreenScan\([\s\S]{0,900}?RaiseFullscreenChanged\('
) 'the module-facing fullscreen state comes from a companion scan, and raises on change'

# ...and that asking with no pets on screen still scans rather than answering from a stale cache. With no
# pets nobody is polling, so a cached "no game running" could be arbitrarily old -- and the module would
# happily load a model into a running game.
Assert-True (
    $startUpSource -match '(?s)internal bool IsFullscreenActive[\s\S]{0,700}?FullscreenCacheLife[\s\S]{0,300}?FullscreenScan\.BlockedMonitors\('
) 'a stale fullscreen answer is refreshed on demand rather than trusted'

# The stand-down guard, asserted where a unit test cannot reach: the module's drop responder must CONSULT it,
# and the transition handler must RELEASE the model. Mutation testing found both of these silent -- the
# settings default and the subscription were covered, but nothing proved the check was wired into the decision
# or that detection actually evicted anything. A guard nobody calls is the failure this file exists to catch.
$aiBrainSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\AiBrain\AiBrainModule.cs') -Raw
function Get-MethodBody {
    param(
        [string] $Source,
        [string] $Signature,
        # Defaults to the original single terminator, so every existing caller slices exactly as before.
        # Public members and doc-commented members need their own terminators (see the ProcessIcon checks).
        [string[]] $StopAt = @("`n        private ")
    )
    $start = $Source.IndexOf($Signature)
    if ($start -lt 0) { return '' }
    # The next member declaration at method indentation ends the body. Anything else (a comment, a nested
    # block) stays inside it, which is what makes this a body and not a window.
    $next = $Source.Length
    foreach ($stop in $StopAt) {
        $at = $Source.IndexOf($stop, $start + $Signature.Length)
        if ($at -ge 0 -and $at -lt $next) { $next = $at }
    }
    return $Source.Substring($start, $next - $start)
}

# A host that records a hotkey and then falls through would still register it on the user's desktop.
$fa89Registrar = Get-MethodBody (Remove-LineComments $petHostSource) 'internal IDisposable RegisterHotkey(string combo, Action onPressed, out int win32Error, out string refusal)'
$fa89ParseRefusal = 'if\s*\(!HotkeyListener\.TryParse\(combo, out modifiers, out key\)\)\s*\{[^{}]*?return new RefusedHotkey\(refusal\);\s*\}'
$fa89RecordReturn = 'if\s*\(RecordHotkeyForSelfTest != null\)\s*return TrackHotkey\(RecordHotkeyForSelfTest\(_initialisingModuleId, combo\)\);'
$fa89Dispatch = [regex]::Match($fa89Registrar, $fa89ParseRefusal + '\s*' + $fa89RecordReturn)
$fa89FirstListener = [regex]::Match($fa89Registrar, '\bnew\s+HotkeyListener\s*\(')
Assert-True ($fa89Dispatch.Success -and $fa89FirstListener.Success -and
    $fa89Dispatch.Index + $fa89Dispatch.Length -le $fa89FirstListener.Index) (
    'F-A89 hotkey recorder returns before native registration')

# A RevealsPath action is scoped to the OWNING MODULE's storage, and the lookup's answer is what
# gets used. The decision (RevealRootFor) and the attribution (CompanionHost.ModuleOwningPane) are
# both covered by real assertions in --wpf-options-selftest and --module-host-selftest; the three
# lines BETWEEN them are not, because they need a live Program.Mainthread that a headless self-test
# does not have. Mutation-tested 2026-09-24: rewriting the call as RevealRootFor(null) -- which
# silently restores the old data-root-wide rule -- was the ONE mutation of seven that survived the
# runtime suites. This is what catches it.
#
# It asserts the ARGUMENT, not that the call is present. A check for "RevealRootFor(" alone would
# pass against the surviving mutation, which is the failure mode this whole file exists to avoid.
$revealRootBody = Get-MethodBody $optionsWindowCode 'private string PermittedRevealRoot()'
Assert-True ($revealRootBody.Length -gt 0) 'PermittedRevealRoot exists and could be sliced out for inspection'
Assert-True (
    $revealRootBody -match 'RevealRootFor\(owner\)' -and
    $revealRootBody -notmatch 'RevealRootFor\(null\)'
) 'a reveal is scoped by the owner the host resolved, not by a discarded lookup'

# Whisper: the REASON reaches the caller, and both pipes drain before the wait.
#
# Two things the runtime suites cannot see. DescribeExit is asserted directly as a pure function in
# --module-selftest=remembrance, but a mutation that swaps the CALL SITE back to the configuration
# message compiled clean and every one of those assertions still passed -- the defect stepped around
# the question they ask. And the pipe-drain order needs a real child process that blocks, which a
# self-test has no business spawning.
#
# So these assert the ARGUMENT and the ORDER in the source, not that some call is present: a check
# for "DescribeExit(" alone would pass the mutation that deleted its use.
$transcriberSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\Remembrance\Transcriber.cs') -Raw
$runWhisperBody = Get-MethodBody (Remove-LineComments $transcriberSource) `
    'private static string RunWhisper('
Assert-True ($runWhisperBody.Length -gt 0) 'RunWhisper exists and could be sliced out for inspection'
Assert-True (
    $runWhisperBody -match 'DescribeExit\(proc\.ExitCode, err\)'
) 'a non-zero whisper exit is described from its OWN stderr, not from the setup message'
Assert-True (
    # Both readers started before the wait, and neither is the blocking overload. ReadToEnd() on
    # stdout only returns at EOF, which is exit -- so the 30-minute cap below it could never fire,
    # and a child whose stderr crossed the 4 KB pipe default stopped forever.
    ([regex]::Matches($runWhisperBody, 'ReadToEndAsync\(\)').Count -eq 2) -and
    ($runWhisperBody -notmatch 'Standard(Output|Error)\.ReadToEnd\(\)')
) 'whisper''s stdout and stderr are drained CONCURRENTLY, so its timeout can actually fire'

$whisperInstallerSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\Remembrance\WhisperInstaller.cs') -Raw
$installerCode = Remove-LineComments $whisperInstallerSource
Assert-True (
    ([regex]::Matches($installerCode, 'ReadToEndAsync\(\)').Count -ge 2) -and
    ($installerCode -notmatch 'Standard(Output|Error)\.ReadToEnd\(\)')
) 'the whisper verify probe drains both pipes the same way, so its five-minute cap can fire too'

# The converter's two ffmpeg drains, same defect and same fix as the whisper pair above. Kept in the
# same shape deliberately: four call sites across three files had the identical bug, so the check that
# catches a regression in one has to catch it in all of them.
$engineSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'tools\ShimejiConvert.Engine\Engine.cs') -Raw
$engineCode = Remove-LineComments $engineSource
Assert-True (
    ([regex]::Matches($engineCode, 'ReadToEndAsync\(\)').Count -ge 4) -and
    ($engineCode -notmatch 'Standard(Output|Error)\.ReadToEnd\(\)')
) 'the converter drains ffmpeg''s stdout and stderr CONCURRENTLY, so its timeouts can fire'
Assert-True (
    # ProbeFfmpeg used to return WaitForExit(5000) ANDed with the exit code, which leaves ffmpeg
    # running
    # for the life of the converter whenever the wait returns false.
    [regex]::Matches($engineCode, 'Kill\(true\)').Count -ge 2
) 'a converter child that outlives its timeout is killed, not abandoned'

# The per-companion size slider writes ONCE per drag.
#
# settings.json embeds the active pet's animations.xml, so it is ~1.17 MB here, and
# SetPetScalePercent persists it synchronously on the UI thread through AtomicFile. The slider snaps
# every 25 from 25 to 400, so a drag across the range used to cost 15 durable writes: about two
# seconds of frozen UI for one gesture.
#
# A real drag cannot be staged from a self-test (no UI Automation assemblies are referenced here), so
# this asserts the CONDITION rather than the behaviour: the persist inside ValueChanged must be gated
# on the drag flag, and both exits from a drag must flush. Checking merely that persistPending is
# CALLED would pass the revert, because the reverted code calls it on every tick.
$companionsPaneSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'src\Portable\Wpf\CompanionsPaneControl.cs') -Raw
$companionsPaneCode = Remove-LineComments $companionsPaneSource
Assert-True (
    $companionsPaneCode -match 'if \(!dragging\) persistPending\(\);'
) 'the size slider persists from ValueChanged only when no drag is in progress'
Assert-True (
    ($companionsPaneCode -match 'Thumb\.DragCompletedEvent') -and
    ($companionsPaneCode -match 'Thumb\.DragStartedEvent')
) 'the size slider tracks both ends of a drag, so the deferral has a beginning and an end'
Assert-True (
    # A pane rebuilt mid-drag never sees DragCompleted, and the pane IS rebuilt on every selection.
    $companionsPaneCode -match 'Unloaded \+= delegate \{ if \(dragging\)'
) 'a drag interrupted by a pane rebuild still flushes the value the user chose'

# A backgrounded smart-picker build publishes only if it is still the CURRENT one.
#
# RebuildEngine is reachable from Init, SavePaneValues, RescanAsync, ImportPacksAsync,
# DownloadPacksAsync, the fortunes-folder watcher and the automatic retry, so two builds can overlap. Without the generation
# check an earlier, slower build lands last and replaces a current picker with a stale one -- a race
# that needs two overlapping rebuilds to show, which is why it is asserted here rather than left to a
# timing-dependent test. Asserts the ORDER: the guard must come BEFORE the publish.
$fortunesModuleSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\Fortunes\FortunesModule.cs') -Raw
$fortunesModuleCode = Remove-LineComments $fortunesModuleSource
$generationCheck = $fortunesModuleCode.IndexOf('Volatile.Read(ref _smartGeneration) != generation')
$publish = $fortunesModuleCode.IndexOf('_smart = built;')
Assert-True (
    $generationCheck -gt 0 -and $publish -gt $generationCheck
) 'a superseded smart-picker build is dropped BEFORE it can replace a newer one'

$dropBody = Get-MethodBody $aiBrainSource 'private bool OnDrop(ICompanion pet)'
$pokeBody = Get-MethodBody $aiBrainSource 'private bool OnPokeReaction(ICompanion pet)'
# Re-pointed 2026-10-07 by lane feature/fullscreen-per-monitor (aibrain 1.4.0): the guard is GpuGuardBlocks, the
# graphics-card half of what FullscreenBlocked did, and it reads the host predicate through FullscreenNow, which also
# records the reading the cloud slot's fallback consults.
$guardBody = Get-MethodBody $aiBrainSource 'private bool GpuGuardBlocks()'
$fullscreenNowBody = Get-MethodBody $aiBrainSource 'private bool FullscreenNow()'
$transitionBody = Get-MethodBody $aiBrainSource 'private void OnFullscreenChanged(bool active)'
Assert-True (
    $dropBody.Length -gt 0 -and $pokeBody.Length -gt 0 -and
    $guardBody.Length -gt 0 -and $fullscreenNowBody.Length -gt 0 -and $transitionBody.Length -gt 0
) 'the AI fullscreen guard, its callers and its transition handler were all found'
Assert-True (
    # the automatic paths ask before loading a model. Sliced to each method's OWN BODY rather than matched
    # by proximity: the guard was DEFINED immediately after OnDrop, so a distance-bounded regex matched
    # the definition and passed even with the call deleted -- caught by mutation testing, and exactly the
    # "asserts the statement exists, not that it is reached" trap.
    $dropBody -match 'GpuGuardBlocks\(\)' -and
    $pokeBody -match 'GpuGuardBlocks\(\)' -and
    # ...the guard reads the HOST predicate rather than guessing...
    $guardBody -match 'FullscreenNow\(\)' -and $fullscreenNowBody -match 'IsFullscreenActive' -and
    # ...and BOTH the guard and the transition release what is already resident, which is the half that
    # actually protects a game: declining to load does nothing about a model loaded before it started. The
    # guard's copy is not redundant with the transition's -- if the app starts while a game is ALREADY
    # fullscreen, no transition ever fires and the first drop is the only chance to hand the VRAM back.
    # Body-sliced for the same reason as above: ReleaseModelForFullscreen is defined next to both callers.
    $guardBody -match 'ReleaseModelForFullscreen\(\)' -and
    $transitionBody -match 'ReleaseModelForFullscreen\(\)' -and
    $aiBrainSource -match '(?s)private void ReleaseModelForFullscreen\([\s\S]{0,600}?ReleaseModelAsync\('
) 'a fullscreen app both blocks a model load and releases one already held'

# A pet must touch a screen edge with its CHARACTER, not its window. Converted pets make this load-bearing:
# the compositor sizes one cell to fit the largest pose, so a narrow walk frame floats inside it. Measured on
# the shipped corpus -- hand-authored pets are cropped tight (0px both sides) while Hornet's walk sits 175px
# from the left of its 256px cell and 22px from the right. Without the inset the pet would rest a sixth of a
# screen inland on one side and near-flush on the other, which is how it was reported ("looks inland").
#
# BOTH branches are asserted because the insets are ASYMMETRIC: correcting only one side looks fine on one
# wall and wrong on the other, and a pet that never walks left would never show it.
Assert-True (
    $formPetSource -match '(?s)left screen border[\s\S]{0,400}?PositionX = workArea\.X - ins\.Left' -and
    $formPetSource -match '(?s)right screen border[\s\S]{0,400}?PositionX = workRight - Width \+ ins\.Right' -and
    # ...and the DETECTION uses it too, not just the resting position: testing the cell edge would trigger
    # the border early on the left and late on the right.
    $formPetSource -match 'PositionX \+ ins\.Left \+ x < workArea\.X' -and
    $formPetSource -match 'PositionX \+ x \+ Width - ins\.Right > workRight'
) 'a pet meets a screen edge with its character, not its sprite cell'

# Hiding for a fullscreen app must be ENFORCED every scan, never latched. A hidden pet KEEPS TICKING, so its
# animation runs on invisibly and can reach a respawn (`spawn_ship` in the sheep). Play() then showed the form
# unconditionally while `_fullscreenHidden` stayed true, so the hide branch believed it had already hidden the
# pet and never hid it again -- a UFO permanently over a fullscreen borderless game, kept there by the very
# flag meant to prevent it. Reported from smoke testing; no existing test could see it.
#
# Asserting the ABSENCE of the latch, because the presence of the hide call proves nothing: the bug was a
# correct hide sitting behind a condition that could never become true again.
$checkFsStart = $formPetSource.IndexOf('private void CheckFullScreen()')
$checkFsEnd   = $formPetSource.IndexOf("`n        private ", $checkFsStart + 40)
if ($checkFsEnd -lt 0) { $checkFsEnd = $formPetSource.Length }
$checkFsBody  = $formPetSource.Substring($checkFsStart, $checkFsEnd - $checkFsStart)
# The POSITIVE half reads the comment-stripped body; the two NEGATIVE halves read the raw body.
# That asymmetry is deliberate and is the whole correction. A comment containing
# `if (Visible) Visible = false;` would satisfy the positive half over code that no longer hides at
# all, so it must not see comments. But a comment merely MENTIONING `_fullscreenHidden` must not fail
# a -notmatch, because prose about a latch is not a latch -- stripping there would fail correct code,
# which is how this file's OptionsWindow check false-red four times in one session.
$checkFsStripped = Remove-LineComments $checkFsBody
Assert-True (
    $checkFsStart -gt 0 -and
    $checkFsBody -notmatch 'else if \(!_fullscreenHidden\)' -and
    $checkFsStripped -match 'if \(Visible\) Visible = false;'
) 'hiding for a fullscreen app is enforced every scan, not latched behind a flag'

# The z-order walk is shared. It used to be throttled PER COMPANION, so one desktop-wide answer was
# recomputed once per companion per cycle -- 16 walks at MAX_SHEEPS, and whenever no window covers some
# monitor's centre the early exit cannot fire and a walk reads every top-level window on the desktop (796
# user32/dwmapi calls over 670 windows, counted on 2026-11-08; see FormCompanion.CheckFullScreen).
# Asserted in both directions, because either half alone is satisfiable by broken code: the tick path
# must READ the shared answer, and it must not keep its own walk beside it.
#
# The cache has to hold the PER-MONITOR ARRAY. Collapsing it to "a game is running somewhere" would
# hide a companion on monitor 2 because monitor 1 has a game -- and "anything visible over a
# fullscreen game" is already on SMOKETEST.md's regression watchlist in the other direction, so this
# is the half where a plausible optimisation re-ships a shipped bug. `_fullscreenBlocked = blocked`
# is what keeps per-monitor per-monitor; drop it and the field stays null for ever, which reads as
# "no scan has succeeded" and skips the stand-down on every tick.
Assert-True (
    $checkFsStart -gt 0 -and
    $checkFsBody -match 'BlockedMonitorsForStandDown\(' -and
    $checkFsBody -notmatch 'FullscreenScan\.BlockedMonitors\(' -and
    $startUpSource -match '(?s)internal void NoteFullscreenScan\([\s\S]{0,400}?_fullscreenBlocked = blocked;' -and
    $startUpSource -match '(?s)internal bool\[\] BlockedMonitorsForStandDown\([\s\S]{0,400}?FullscreenScanInterval[\s\S]{0,200}?FullscreenScan\.BlockedMonitors\('
) 'the fullscreen z-order walk is shared per cycle, and what it caches is per MONITOR'

# ...and the half that pays for that: the ENFORCEMENT must still run on every tick. The scan may be
# throttled; the correction may not. A hidden companion keeps ticking and can reach a respawn that
# shows its window again, which is the bug above -- so re-introducing a per-instance time gate here
# would resurrect it with a timestamp in place of the bool, and would also push the stand-down out to
# two cycles (the companion's own gate plus the shared one) rather than the one it has always been.
#
# An ORDER assertion, not a presence one: the relocation rate-limit legitimately compares elapsed
# milliseconds, so what is forbidden is any such comparison BEFORE the scan is consulted. Comments are
# stripped first, or the paragraph explaining the rule would satisfy it.
$checkFsCode     = Remove-LineComments $checkFsBody
$standDownScanAt = $checkFsCode.IndexOf('BlockedMonitorsForStandDown(')
$firstElapsedAt  = $checkFsCode.IndexOf('TotalMilliseconds')
Assert-True (
    $standDownScanAt -ge 0 -and
    ($firstElapsedAt -lt 0 -or $firstElapsedAt -gt $standDownScanAt) -and
    $formPetSource -notmatch '_lastFullscreenScanUtc'
) 'the fullscreen stand-down is enforced every tick, not re-throttled per companion'

# ...and a RESPAWN must not walk back onto a blocked monitor at all. Correcting it one tick later is a visible
# flash; before the enforcement fix it was permanent. Play() has to decide at spawn time.
# Every clause is matched in its OWN method's comment-stripped body (N-audit-20261029-16). On the raw file,
# `ApplyTopMost(true); // ApplyTopMost(hwndFullscreenWindow == IntPtr.Zero);`, which IS the regression the
# label names, passed: the old text was still there, in the comment. Each body ends at its method's closing
# brace, eight spaces in, because PlayChild is tab-indented and a member-keyword stop would run Play's body
# on through it.
$respawnPet = Remove-LineComments $formPetSource
$respawnStops = @("`n        }")
$respawnPlay = Get-MethodBody $respawnPet 'public void Play(int forceSpawn = -1)' $respawnStops
$respawnChild = Get-MethodBody $respawnPet 'public void PlayChild(int aniID, TChild child)' $respawnStops
$respawnGrab = Get-MethodBody $respawnPet 'private void PictureBox1_MouseDown(object sender, MouseEventArgs e)' $respawnStops
Assert-True ($respawnPlay.Length -gt 0 -and $respawnChild.Length -gt 0 -and $respawnGrab.Length -gt 0) (
    'respawn: Play, PlayChild and PictureBox1_MouseDown were located in comment-stripped FormCompanion.cs')
$respawnRaise = 'ApplyTopMost\(true\)'
Assert-True ($respawnPet -cmatch $respawnRaise -and 'ApplyTopMost(true);' -cmatch $respawnRaise) (
    'respawn: WITNESS the unconditional-raise pattern finds the per-animation raise in comment-stripped FormCompanion.cs')
Assert-True (
    $respawnPet -cmatch '(?s)private bool MonitorIsBlockedNow\([\s\S]{0,900}?FullscreenScan\.BlockedMonitors\(' -and
    $respawnPlay -cmatch 'bool spawningOntoBlockedMonitor = MonitorIsBlockedNow\(\);' -and
    $respawnPlay -cmatch 'Visible = !spawningOntoBlockedMonitor;' -and
    # Through ApplyTopMost since N-followups-01 (lane feature/followups2): the pet never writes Form.TopMost.
    $respawnPlay -cmatch 'ApplyTopMost\(!spawningOntoBlockedMonitor\);' -and
    $respawnPlay -cnotmatch $respawnRaise -and
    $respawnPlay -cmatch '_fullscreenHidden = spawningOntoBlockedMonitor;' -and
    # A CHILD is a separate window shown by its own code path and inherits nothing from a hidden parent --
    # the UFO ship is one. It has to ask the same question.
    $respawnChild -cmatch 'bool childOntoBlockedMonitor = MonitorIsBlockedNow\(\);' -and
    $respawnChild -cmatch 'Visible = !childOntoBlockedMonitor;' -and
    # ...and grabbing a pet must not be a way to force it back over a game. Asserting the CONDITION is
    # present, not the absence of the old adjacent pair: a comment between the two lines defeats an
    # adjacency pattern, which is exactly how this assertion first came back silent under mutation. The
    # absence of an unconditional raise beside it is asserted too, against the WITNESS above.
    $respawnGrab -cmatch 'ApplyTopMost\(hwndFullscreenWindow == IntPtr\.Zero\);' -and
    $respawnGrab -cnotmatch $respawnRaise
) 'a respawning pet, a child, or a grabbed pet cannot appear over a fullscreen app'

# A pet pinned to a monitor must (a) spawn there rather than on a random screen, and (b) HIDE rather than
# relocate when a fullscreen app takes that screen -- "Hornet on monitor 2" is an instruction, not a
# preference to override the first time a game starts. An UNPINNED pet keeps the old behaviour and moves to a
# free monitor instead of vanishing. Neither half had any coverage when first written.
Assert-True (
    # the spawn consults the pin, and the pin outranks both the random pick and a pending relocation
    $formPetSource -match '(?s)int pinned = PinnedDisplay;[\s\S]{0,300}?if \(pinned >= 0\)[\s\S]{0,120}?DisplayIndex = pinned;' -and
    # ...and a pinned pet is excluded from relocation, so it hides instead
    $formPetSource -match 'int target = \(isChild \|\| PinnedDisplay >= 0\)' -and
    # ...and the pin is read per TYPE from settings, not invented locally
    $formPetSource -match '(?s)private int PinnedDisplay[\s\S]{0,1400}?GetPetMonitor\(' -and
    # ...via PetTypeId, NOT the petEntries registry. AddSheepCore calls Play() inside its initialize callback
    # and registers the pet in petEntries only AFTERWARDS, so a registry lookup at spawn time misses and
    # falls back to the ACTIVE pet's id. That shipped: a pet pinned to screen 2 spawned on screen 1.
    $formPetSource -match '(?s)private int PinnedDisplay[\s\S]{0,1400}?string typeId = PetTypeId;' -and
    $formPetSource -notmatch '(?s)private int PinnedDisplay[\s\S]{0,1400}?PetTypeIdOf\('
) 'a pinned pet reads its type from PetTypeId, which is set before Play, not from the registry'
# The VELOCITY fields must go through ScaleVelocity, not ScaleD. ScaleVelocity is unit-tested and correct, but
# a correct function nobody calls is exactly the failure this file exists to catch -- mutation testing found
# the wiring unguarded while the maths was covered. OffsetY deliberately stays on ScaleD: it is a position
# offset, and scaling it to zero is right.
$animationsSource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Animations.cs') -Raw
Assert-True (
    $animationsSource -match 'ScaleVelocity\(Start\.X\.GetRawValue' -and
    $animationsSource -match 'ScaleVelocity\(Start\.Y\.GetRawValue' -and
    $animationsSource -match 'ScaleVelocity\(End\.X\.GetRawValue' -and
    $animationsSource -match 'ScaleVelocity\(End\.Y\.GetRawValue' -and
    # ...and no velocity field slipped back onto the rounding-to-zero path
    $animationsSource -notmatch 'ScaleD\((Start|End)\.(X|Y)\.GetRawValue' -and
    # ...while NEITHER position offset drifts onto the velocity path. Asserting the absence, because matching
    # just one ScaleD(...UnscaledOffsetY) passed while the other had already been switched -- mutation
    # testing caught exactly that.
    $animationsSource -notmatch 'ScaleVelocity\((Start|End)\.UnscaledOffsetY' -and
    $animationsSource -match 'ScaleD\(Start\.UnscaledOffsetY' -and
    $animationsSource -match 'ScaleD\(End\.UnscaledOffsetY'
) 'velocities scale through ScaleVelocity so a moving animation never freezes at small sizes'
# SHA256SUMS.txt must name files the way a DOWNLOADER sees them. Release assets are flat, so a build-tree
# path in the checksum file makes `sha256sum -c` report a missing file on a release whose own notes tell you
# to verify against it. Asserting the absence of the raw path too: printing $file is the exact regression.
$releaseWorkflow = Get-Content -LiteralPath (Join-Path $repoRoot '.github\workflows\release.yml') -Raw
Assert-True (
    $releaseWorkflow -match '\$name = \[System\.IO\.Path\]::GetFileName\(\$file\)' -and
    $releaseWorkflow -match 'ToLowerInvariant\(\)\)  \$name"' -and
    $releaseWorkflow -notmatch 'ToLowerInvariant\(\)\)  \$file"'
) 'SHA256SUMS.txt lists bare download filenames, so verifying a downloaded release actually works'
Assert-True (
    # ...and is written with LF. Set-Content on Windows writes CRLF, which GNU `sha256sum -c` reads as part
    # of the filename, so every line fails to verify even though every hash is correct. Asserting the WRITE
    # CALL and the absence of the Set-Content form, because a comment about line endings guards nothing.
    $releaseWorkflow -match '\[System\.IO\.File\]::WriteAllText\(' -and
    $releaseWorkflow -match '\$lines -join "`n"' -and
    $releaseWorkflow -notmatch '\$lines \| Set-Content'
) 'SHA256SUMS.txt is written with LF endings, so sha256sum -c can actually read the filenames'

# The installer must NOT carry MsiLogging. It reads like a helpful default and is the opposite: it makes
# Windows Installer open a log file on every install, uninstall and repair, so on any machine where %TEMP%
# is not writable the user gets "Error opening installation log file" instead of a working install. That
# dialog was reported once already, from a management agent holding a transaction, and the package was
# clean -- adding this property is exactly the change that would make it ours and make it permanent.
# Opt-in logging is documented in SUPPORT.md instead.
$installerWxs = Get-Content -LiteralPath (
    Join-Path $repoRoot 'installer\DesktopAICompanion.wxs') -Raw
# Asserted on the parsed XML, not the text. Remove-LineComments is a C# `//` stripper: it did nothing
# for an XML `<!-- -->` comment (so a commented-out MsiLogging element failed this) and mangled the
# xmlns URLs for nothing (F409). No element may carry MsiLogging as its Id or Name; a comment may say
# whatever it likes.
[xml]$installerWxsDocument = $installerWxs
Assert-True (
    @($installerWxsDocument.SelectNodes("//*[@Id='MsiLogging' or @Name='MsiLogging']")).Count -eq 0
) 'the installer does not force Windows Installer logging on every run'
Assert-True (
    # ...and the escape hatch is actually written down, so "no logging" is a documented choice rather than
    # an omission someone later fixes by adding the property.
    (Get-Content -LiteralPath (Join-Path $repoRoot 'SUPPORT.md') -Raw) -match '/l\*v'
) 'SUPPORT.md tells a user how to produce an installer log on demand'

# The debug stream must reach a FILE, not only the debug window. AddDebugInfo returns early when that
# window is closed, so on an ordinary run all 57 call sites were discarded -- which is why an intermittent
# missing tray icon left no evidence at all and cost a whole investigation. The window is the live view;
# the log is the record, and the record is the half that exists when nobody predicted the fault.
$startUpText = Remove-LineComments $startUpSource
$diagSource = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'src\dotNet\DiagnosticLog.cs') -Raw)
$addDebugBody = Get-MethodBody $startUpText 'public static void AddDebugInfo(' @(
    "`n        private ", "`n        public ", "`n        internal ")
$writeAt  = $addDebugBody.IndexOf('DiagnosticLog.Write(')
$windowAt = $addDebugBody.IndexOf('ShowInDebugWindow(')
$returnAt = $addDebugBody.IndexOf('return')
Assert-True (
    # ORDER and UNREACHABILITY, not presence. The window half returns early when no debug window is open, so
    # a DiagnosticLog.Write placed after it is dead on exactly the runs that need it -- while still reading
    # as correctly wired. Asserting three things: the write happens, it happens before the window hand-off,
    # and no return precedes it. The third is what stops a future guard clause quietly re-creating the bug.
    $writeAt -ge 0 -and $windowAt -gt $writeAt -and ($returnAt -lt 0 -or $returnAt -gt $writeAt)
) 'AddDebugInfo writes to the log first, with nothing able to return before it'
$settingsSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'src\Portable\AppSettingsStore.cs') -Raw
Assert-True (
    # The property that matters is "the previous run survives a restart", because a missing tray icon leaves
    # the app unreachable and the first reaction is to restart it -- destroying the only record. That is now
    # expressed as N-file rotation with a default of 2, so BOTH halves are asserted: the rotation shifts
    # files rather than truncating, and the shipped default keeps more than just the current one.
    $diagSource -match 'File\.Move\(Current\(i - 1\), Current\(i\)\)' -and
    $settingsSource -match 'DiagnosticLogKeep = ([2-9]|[1-9][0-9])\s*,'
) 'the diagnostic log rotates and keeps at least the previous run by default'
$diagWriteBody = Get-MethodBody $diagSource 'internal static void Write(' @(
    "`n        private ", "`n        public ", "`n        internal ")
Assert-True (
    # Write must DELEGATE its filtering to IsEnabled rather than repeat it. Both once carried the same three
    # checks, and because the self-tests can only reach IsEnabled, deleting the per-module check inside Write
    # left every assertion green while muted modules kept writing -- a mutation proved exactly that. So this
    # asserts the delegation exists AND that no private copy of the state has grown back beside it. The
    # directory check is the one thing Write is allowed to decide alone: it is about the file, not the policy.
    $diagWriteBody -match 'IsEnabled\(category, moduleId\)' -and
    $diagWriteBody -notmatch '_mutedCategories' -and
    $diagWriteBody -notmatch '_mutedModules' -and
    $diagWriteBody -notmatch '_enabled'
) 'DiagnosticLog.Write filters through IsEnabled and keeps no second copy of the rules'
$levelEnumBody = [regex]::Match($startUpText, 'enum DEBUG_TYPE\s*\{(?<b>[^}]*)\}').Groups['b'].Value
$longestLevel = ([regex]::Matches($levelEnumBody, '(?m)^\s*(\w+)\s*=\s*\d+') |
    ForEach-Object { $_.Groups[1].Value.Length } | Measure-Object -Maximum).Maximum
$levelPadWidth = [int] [regex]::Match(
    $diagSource, 'level \?\? "info"\)\.PadRight\((?<n>\d+)\)').Groups['n'].Value
Assert-True (
    # Derived from the enum, not hard-coded: the level column has to be WIDER than the longest level name,
    # not equal to it. It was PadRight(7) against a 7-character "warning", so every warning in a real log
    # came out as "warningApp" with the level welded to the category. Comparing the two numbers is the only
    # form of this check that survives someone adding a longer DEBUG_TYPE later.
    $longestLevel -gt 0 -and $levelPadWidth -gt $longestLevel
) 'the diagnostic log level column is wider than the longest level name'
# Read once, above the assertion: an assignment inside an Assert-True (...) expression is a parser
# error, and $processIconSource is defined further down the file (a forward reference throws under
# Set-StrictMode).
$processIconLogLine = (Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'src\dotNet\ProcessIcon.cs') -Raw))
Assert-True (
    # The tray path must say what happened on EVERY run, not only when it fails.
    #
    # Strengthened in 1.1.1, because the previous form of this check asserted only that a log line
    # EXISTED and was itself satisfied by the line that hid BUG-001 for two sessions. That line read
    # "success=True" whenever SetIcon's try block did not throw, which is not the same as the shell
    # having accepted the icon -- so a dropped NIM_ADD and a working one logged identically. The
    # invariant's own comment already described that exact failure while the regex it used could not
    # detect it.
    #
    # What is required now is the SHELL's verdict, which is the only thing that distinguishes the two:
    # 'shellHasIt=' carries Shell_NotifyIcon(NIM_MODIFY)'s answer (True/False/unknown).
    # Read inline rather than reusing $processIconSource: that is defined further down the file, and under
    # Set-StrictMode a forward reference throws rather than evaluating to empty.
    ($processIconLogLine -match 'tray icon set: noThrow=') -and
    ($processIconLogLine -match 'shellHasIt=')
) 'SetIcon records the SHELL''s verdict, not merely that the call did not throw'

# The converted-author string is DUPLICATED across two assemblies that cannot reference each other: the
# converter stamps it (PetEmitter.ConvertedAuthor) and the app reads it back to decide whether a pet's
# <version> is the author's own or the converter's format number. If the two ever drift, nothing throws --
# IsConvertedAuthor just quietly returns false for every pet and the About dialog goes back to calling a
# migration gate "Version:". Compare the LITERALS, extracted from both files, rather than trusting that
# whoever edits one remembers the other.
$emitterAuthor = ([regex]::Match(
    (Get-Content -LiteralPath (Join-Path $repoRoot 'tools\ShimejiConvert.Engine\Emit\PetEmitter.cs') -Raw),
    'ConvertedAuthor\s*=\s*"([^"]+)"')).Groups[1].Value
$appAuthor = ([regex]::Match(
    (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\CompanionCatalog.cs') -Raw),
    'ConvertedAuthor\s*=\s*"([^"]+)"')).Groups[1].Value
Assert-True (
    $emitterAuthor.Length -gt 0 -and $appAuthor.Length -gt 0 -and $emitterAuthor -ceq $appAuthor
) 'the app and the converter agree on the converted-author string, character for character'

$aboutSource = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'src\Portable\Wpf\AboutWindow.cs') -Raw)
Assert-True (
    # CONDITION, not presence: the row has to be chosen by provenance. Asserting only that the string
    # "Converter format:" appears would still pass if someone hard-coded it for every pet, which would
    # mislabel the hand-authored sheep whose <version> really is the author's own.
    $aboutSource -match 'IsConvertedAuthor\(author\)\s*\?\s*"Converter format:"\s*:\s*"Version:"'
) 'the About card labels the version row by provenance, not unconditionally'

# Every tray surface that holds only a pet ID must resolve it through DisplayNameForId, which reads the
# pet's own header. DisplayName(id, null) has no catalog name to consult and falls through to the prettified
# folder id, so "Remove a pet" and "Pet Speech" read "Shimeji 3x56f4pl" while "Add a pet" -- which enumerates
# and therefore HAS the header -- read "Monkey D. Luffy" for the same pet. Asserting the absence too, because
# reintroducing the null argument is the exact regression and the resolver would still be sitting there.
$contextMenusSource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\ContextMenus.cs') -Raw
Assert-True (
    $contextMenusSource -match 'CompanionCatalog\.DisplayNameForId\(id\)' -and
    $contextMenusSource -notmatch 'CompanionCatalog\.DisplayName\(\s*id\s*,\s*null\s*\)'
) 'the tray resolves a pet id to its friendly name, not to a prettified folder id'

# Windows 11 hides a tray icon whose HKCU NotifyIconSettings entry has no IsPromoted value, so a fresh
# install reads as "the pet is on screen but there is no tray icon" -- the icon is registered and working,
# just behind the chevron among thirty others. Two things have to hold in SetIcon, and both are ORDER or
# CALL-SITE facts that a passing "the code is present" check would miss entirely.
$processIconSource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\ProcessIcon.cs') -Raw
$setIconBody = Remove-LineComments (Get-MethodBody $processIconSource 'public void SetIcon(' @(
    "`n            /// <summary>", "`n        public ", "`n        private "))
$textAssign = $setIconBody.IndexOf('ni.Text =')
$iconAssign = $setIconBody.IndexOf('ni.Icon = replacement')
Assert-True (
    $setIconBody.Length -gt 0 -and $textAssign -ge 0 -and $iconAssign -ge 0
) 'SetIcon was sliced and assigns both the tray text and the tray icon'
Assert-True (
    # THE ORDER IS THE INVARIANT. WinForms only issues the Shell_NotifyIcon NIM_ADD once an icon exists --
    # Display() sets Visible with a null Icon, which adds nothing -- and Windows 11 permanently caches the
    # tooltip carried by that first ADD. Assigning the icon first burns whatever the text happened to be in
    # as the label forever, which is what the user reads when hunting the flyout. Both statements are
    # present either way, so only their relative position can catch a regression here.
    $textAssign -lt $iconAssign
) 'SetIcon sets the tray text BEFORE the icon, so the first NIM_ADD carries the right label'
Assert-True (
    # The label must be the CONSTANT app name, not a per-pet string. Windows keys the entry on the
    # executable and caches one label per path, so a pet name there describes whichever pet happened to be
    # the default and misdescribes every other type on screen. Asserting the absence of the old
    # concatenation too, because reintroducing it is the exact regression and a constant would still be
    # sitting there next to it.
    $setIconBody -match 'ni\.Text = TrayDisplayName;' -and
    $setIconBody -notmatch 'petName \+ " Desktop Pet"'
) 'the tray label is the constant app name, not the active pet name'
Assert-True (
    # Matched as a CALL, on comment-stripped source: a bare identifier match is satisfied by the prose above,
    # which is how four earlier absence checks in this repo passed against deliberately broken code.
    $setIconBody -match 'TrayPromotion\.PromoteOnce\('
) 'SetIcon asks for the tray icon to be promoted out of the hidden-icons flyout'
$trayPromotionSource = Remove-LineComments (
    Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\TrayPromotion.cs') -Raw)
Assert-True (
    # Promotion must be conditional on the value being ABSENT. Windows writes 0 when the user drags the icon
    # back into the flyout, so treating 0 as "promote" would have the pet overrule the user on every launch.
    $trayPromotionSource -match 'if\s*\(storedIsPromoted == null\) return true;' -and
    $trayPromotionSource -notmatch 'Registry\.LocalMachine'
) 'promotion is gated on an absent preference and never leaves HKCU'

# ...and the resolver must actually READ the header. Asserting the call site, not just the function, because
# a build output ships no bundled pets, so a runtime assertion over installed pets passes vacuously on a
# clean runner -- the same "a correct function nobody wires up" hole that let ScaleVelocity ship unguarded.
$petCatalogSource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\CompanionCatalog.cs') -Raw
# Re-pointed by lane 1201-pfhost (F-A41): the resolver takes its roots and reports an unreadable header, so a failed read
# is not cached by id.
Assert-True (
    $petCatalogSource -match 'string resolved = DisplayName\(id, ReadHeaderNameForId\(id, libraryRoot, bundledRoot, out unavailable\)\);' -and
    $petCatalogSource -match 'private static string ReadHeaderNameForId\(string id, string libraryRoot, string bundledRoot, out bool unavailable\)' -and
    $petCatalogSource -match 'return ReadHeaderName\(path, out unavailable\);'
) 'the id-only resolver reads the pet header rather than falling straight to the folder id'

# Replacing a pet's animations.xml must drop every per-id cache keyed off it.
#
# Two caches are process-lifetime and neither expires: CompanionCatalog's header-name cache (which feeds every tray
# menu) and the Pets pane's animation/sound counts. Both were written when a pet could only be replaced by a
# download that restarted the app. Once an update is applied in-process, a stale entry means the tray keeps
# showing the OLD pet's name and the card keeps showing the OLD counts, with nothing to make it expire.
#
# Asserted at the WRITE site rather than by the existence of the two Forget methods: a cache-clearing method
# nobody calls is the failure this file exists to catch, and it has already happened twice in this repo.
#
# Re-pointed 2026-09-30 by lane burn/host-shell (RA-314): since F249/F336 the pane's static constructor
# subscribes ForgetStats to CompanionCatalog.Forgotten (asserted further down), so the ONE call every writer
# makes reaches all three caches, and the explicit ForgetStats this used to require beside it was a second
# copy of the rule that this pin made the correct cleanup fail the gate for. Comment-stripped, so the
# comment that names the retired call cannot satisfy or trip the absence half.
$petsPaneSource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\Portable\Wpf\CompanionsPaneControl.cs') -Raw
$petsPaneCode = Remove-LineComments $petsPaneSource
# Re-pointed by marathon-1201's tick lane (round two): the pane writes nothing itself; the one write is
# CatalogTickInstall.Execute, for the classic file and a tick pack alike.
$fetchIndex = $petsPaneCode.IndexOf('installed = CatalogTickInstall.Execute(plan, memberBytes, consent, libraryRoot, bundledRoot,')
# 1800 since lane bl/c (N-shipped-shimeji-tick-01): the catalog entry's transaction around the classic write (its
# record's open, finish and failure paths) now sits between the write and the Forget and reload calls, in the same
# method; 1200 no longer reached the reload. The ReloadOnScreen( call is the only one in FetchPetAsync.
$afterWrite = if ($fetchIndex -ge 0) { $petsPaneCode.Substring($fetchIndex, [Math]::Min(1800, $petsPaneCode.Length - $fetchIndex)) } else { '' }
Assert-True (
    $fetchIndex -ge 0 -and
    # Re-pointed by lane bl/c (N-shipped-shimeji-tick-01): the download now writes inside the catalog entry's
    # transaction and forgets every id it wrote, the classic file's included, in one loop after it; same property.
    $afterWrite -cmatch 'foreach \(string id in installed\.Written\) CompanionCatalog\.Forget\(id\);' -and
    $afterWrite -cnotmatch 'ForgetStats\('
) 'replacing a pet file drops its cached display name and stats through the one Forget call, whose Forgotten listeners reach the pane caches'

# Reloading a pet type must DISPLACE the cached parse, not re-add and hope.
#
# The obvious implementation is what the tray already does, RemoveOnePet then AddSheep, and it silently does
# nothing: KillSheep frees the sheeps[] slot immediately but registry.Decrement waits for FormClosed behind
# the kill animation, so an immediate re-add still finds RefCount > 0, ResolveExtraType hits the CACHED parse
# and the OLD skin comes back. The user sees no change and no error. Only registry.Add displaces it safely.
#
# Every claim here is about call ORDER inside one method, which no unit test can observe; the registry
# primitive itself is already covered by --pettyperegistry-selftest.
$reloadStart = $startUpSource.IndexOf('internal CompanionReloadOutcome ReloadPetType(')
$reloadEnd = $startUpSource.IndexOf('/// <summary>Remove one specific pet instance', [Math]::Max(0, $reloadStart))
$reloadBody = if ($reloadStart -ge 0 -and $reloadEnd -gt $reloadStart) {
    $startUpSource.Substring($reloadStart, $reloadEnd - $reloadStart)
} else { '' }

Assert-True ($reloadBody.Length -gt 0) 'ReloadPetType exists and could be sliced out for inspection'
Assert-True ($reloadBody -match 'registry\.Add\(target, stagedXml, stagedAnimations\)') (
    'a reload displaces the cached parse, instead of respawning the old skin from it')
Assert-True ($reloadBody -match 'AnyPetBusy\(\)') (
    'a reload refuses while a pet is being dragged, which RemoveOnePet does not check for itself')
# Kill before spawn, or a reload at MAX_SHEEPS spawns nothing and quietly loses pets.
# Re-pointed by burndown/w2-host-1: the removals go through RemoveOneChosenPet since N-audit-1106-028.
Assert-True (
    $reloadBody.IndexOf('RemoveOneChosenPet(target)') -gt 0 -and
    $reloadBody.IndexOf('AddSheepCore(fresh.Xml') -gt $reloadBody.IndexOf('RemoveOneChosenPet(target)')
) 'a reload kills before it spawns, so it cannot exceed the pet cap half way through'
# Staging must precede any teardown, so a bad file leaves the pets alone.
Assert-True (
    $reloadBody.IndexOf('TryStageRuntime(') -gt 0 -and
    $reloadBody.IndexOf('TryStageRuntime(') -lt $reloadBody.IndexOf('RemoveOneChosenPet(target)')
) 'a reload validates the new definition before closing anything'

# Every respawn would otherwise re-announce the pet to modules, so four copies of an updated skin would
# fire four welcomes for pets the user never saw leave.
Assert-True (
    $startUpSource -match 'reloadInProgress = true;' -and
    $startUpSource -match '!reloadInProgress\)'
) 'a reload does not announce its respawns to modules as new arrivals'

# The ACTIVE pet's live definition is in settings.json, not the library folder, so a swap cannot work and
# the in-process alternative tears down the whole desktop. It must ask for a restart instead.
# The absence half matches the CALL form with its parenthesis. The method's own doc comment names
# LoadNewXMLFromString to explain why it is not used, and matching the bare identifier made this guard fail
# against correct code -- the third time in this file that an absence check has been defeated by prose that
# describes the very thing it forbids.
Assert-True (
    $reloadBody -match 'CompanionReloadOutcome\.NeedsRestart' -and
    $reloadBody -notmatch 'LoadNewXMLFromString\('
) 'the active pet asks for a restart rather than triggering a whole-desktop reload'

# ...and the pane has to actually call it, right where the file was replaced.
Assert-True ($afterWrite -match 'ReloadOnScreen\(') (
    'replacing a pet file reloads any copies of it that are on screen')

# The weekly content checks must be ARMED and their results must be SURFACED.
#
# Every part of this is a wiring claim that a unit test cannot see. The rule itself (ShouldCheck) is pure and
# tested in --module-host-selftest; what breaks silently is the plumbing around it.
$startUpSource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\StartUp.cs') -Raw

# ArmModuleUpdateCheck used to live INSIDE the module try/catch and behind `loadedModules > 0`, so a
# module-host failure took the update check with it, and a pets check could never have run at all with zero
# modules installed. Assert all three sit together, after the catch.
$armBlock = [regex]::Match(
    $startUpSource,
    'catch \(Exception moduleEx\).*?ArmAppUpdateCheck\(\);\s*ArmModuleUpdateCheck\(\);\s*ArmPetUpdateCheck\(\);',
    'Singleline')
Assert-True ($armBlock.Success) 'all three update checks are armed outside the module try/catch, not gated on modules loading'
Assert-True ($startUpSource -notmatch 'if \(loadedModules > 0\) ArmModuleUpdateCheck\(\)') (
    'the module check is no longer skipped when no modules are installed')

# The seed-without-checking branch is the bug AppUpdateCheck documents: it stamped "I looked" on a
# fresh install without looking, so a new install stayed blind for a whole interval.
#
# This used to assert that the source did NOT CONTAIN THE ENGLISH PHRASE 'seed the month WITHOUT
# checking'. The only input that failed it was someone re-adding a comment with that exact wording;
# re-introducing the actual defect under any other comment, or none, passed. This file warns about
# precisely that class four separate times, and this was the one place the warning was not applied.
#
# Now it asserts the ORDER of the real statements, in the file that actually does the work:
# AppUpdateCheck.MaybeCheckAsync must FETCH before it STAMPS. Reorder those two and this fails;
# reword every comment in the repo and it does not. Both subjects are asserted present first, so
# renaming either cannot turn this into a pass on an absent pair.
#
# ON COMMENT-STRIPPED CODE, SLICED TO THE METHOD (RA-362). The paragraph above was true of the
# statements and false of the check: it read the raw file and took file-wide IndexOf pairs, so a
# comment naming FetchAppVersionAsync above a stamp moved ahead of the fetch -- "FetchAppVersionAsync
# can throw, so stamp the attempt first" -- would have put $fetchIndex first and passed the very
# regression it exists to catch, exactly what this file records happening to its poke-sass check.
# Judged inside MaybeCheckAsync (the interval overload, where both statements live) so a second use of
# either name elsewhere in the file cannot decide the order either.
$appUpdateCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\AppUpdateCheck.cs') -Raw)
$maybeCheckBody = Get-MethodBody $appUpdateCode 'internal static async Task<bool> MaybeCheckAsync(' @(
    "`n        internal ", "`n        private ", "`n        public ", "`n    }")
Assert-True ($maybeCheckBody.Length -gt 0) 'AppUpdateCheck.MaybeCheckAsync (the interval overload) was located'
$fetchIndex = $maybeCheckBody.IndexOf('FetchAppVersionAsync')
$stampIndex = $maybeCheckBody.IndexOf('SetAppUpdateResult')
Assert-True ($fetchIndex -ge 0) (
    'AppUpdateCheck still fetches the catalog version, so this ordering invariant has a subject')
Assert-True ($stampIndex -ge 0) (
    'AppUpdateCheck still stamps a result, so this ordering invariant has an object')
Assert-True ($fetchIndex -lt $stampIndex) (
    'the app update check FETCHES before it stamps that it checked' +
    " (fetch at $fetchIndex, stamp at $stampIndex)")

# Discarding the result is what made the previous module check useless to the pane: it raised a balloon and
# threw the offers away, so opening Modules still knew nothing.
Assert-True (
    $startUpSource -match 'SetModuleUpdateResult\(' -and
    $startUpSource -match 'SetPetUpdateResult\('
) 'both content checks write their result down, so a pane can render it without a network call'

# A pane is rebuilt on every selection, so its constructor IS "on open". Without these the panes fetch
# nothing and no update can appear until the user presses a button, which is the whole complaint.
foreach ($pane in @('CompanionsPaneControl', 'ModulesPaneControl')) {
    $paneSource = Get-Content -LiteralPath (Join-Path $repoRoot "src\Portable\Wpf\$pane.cs") -Raw
    Assert-True (
        $paneSource -match 'RefreshCatalogOnOpen\(\);' -and
        $paneSource -match 'private async void RefreshCatalogOnOpen\(\)'
    ) "$pane refreshes itself when it opens rather than waiting for a button"
    # A user-initiated check must not be served the shared copy, or the button appears to do nothing.
    # Since F286 the pane calls RefreshSharedAsync, which drops the copy and REFILLS it with what the
    # check finds; the lane's own invariant below asserts the refill, this one keeps asserting the drop.
    Assert-True ($paneSource -match 'RemoteCatalogClient\.(InvalidateShared\(\);|RefreshSharedAsync\()') (
        "$pane drops the shared catalog when the user asks to check now")
}

# The message loop must run WITH a main form.
#
# Application.Run() with no argument runs a loop nothing can end: closing every window leaves the process
# alive. Measured against the installed build with modules loaded, that meant Restart Manager asked the app
# to close, got no result 32 seconds later, and the installer stopped on "unable to automatically close all
# requested applications" -- after closing the windows it could reach, which took the tray icon with them and
# left pets on screen with no way to quit. With AppLifetime as the main form the same probe exits in ~316ms.
#
# Asserting the absence of the bare call as well as the presence of the form: adding a second bare
# Application.Run() somewhere else would reintroduce exactly this, and the guard would otherwise still pass.
$programSource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Program.cs') -Raw
# The absence half matches the STATEMENT form, with its semicolon. A bare `Application.Run()` also appears
# in a comment a few lines up, and matching the bare call alone made this guard fail against correct code.
Assert-True (
    $programSource -match 'Application\.Run\(lifetime\)\s*;' -and
    $programSource -notmatch 'Application\.Run\(\s*\)\s*;'
) 'the message loop runs with a main form, so a close request can actually end the process'

# The welcome/exit sidebar must keep a LIGHT content panel where WixUI puts its controls.
#
# WixUI lays every control of those dialogs over one full-bleed bitmap. Title, description and the optional
# text are Transparent so they sit over artwork happily, but ExitDialog's OptionalCheckBox is not (attrs=2):
# it paints its own 220x40 rectangle in the dialog background colour. Against WiX's own pale default bitmap
# that is invisible. Against full-bleed pasture art it was reported as "a large white box around the text".
#
# So the art carries the constraint, and only the art can. Sampling the region the checkbox occupies is the
# cheapest way to stop a future redesign quietly reintroducing the slab.
$dialogBmpPath = Join-Path $repoRoot 'installer\dialog.bmp'
Add-Type -AssemblyName System.Drawing
$dialogBmp = [System.Drawing.Bitmap]::FromFile($dialogBmpPath)
try {
    # x=136..355 of 370 dialog units, y=190..230 of 234: where OptionalCheckBox lands.
    $sampleX0 = [int](136.0 / 370.0 * $dialogBmp.Width)
    $sampleX1 = [int](355.0 / 370.0 * $dialogBmp.Width)
    $sampleY0 = [int](190.0 / 234.0 * $dialogBmp.Height)
    $sampleY1 = [int](230.0 / 234.0 * $dialogBmp.Height)
    # The sample window must be non-empty BEFORE the loop, because $darkest is seeded to 255 and the
    # assertion below is '-ge 216' -- so the seed IS the pass value. Any bitmap narrower than about
    # 3px in either axis makes the loop body never run and the check pass on no evidence at all.
    # Counting the samples is what turns that from a silent pass into a failure.
    Assert-True (($sampleX1 -gt $sampleX0) -and ($sampleY1 -gt $sampleY0)) (
        "the sidebar sample window is non-empty (x $sampleX0..$sampleX1, y $sampleY0..$sampleY1)")
    $darkest = 255
    $sampled = 0
    for ($sx = $sampleX0; $sx -lt $sampleX1; $sx += 3) {
        for ($sy = $sampleY0; $sy -lt $sampleY1; $sy += 3) {
            $pixel = $dialogBmp.GetPixel($sx, $sy)
            $sampled++
            foreach ($channel in @($pixel.R, $pixel.G, $pixel.B)) {
                if ($channel -lt $darkest) { $darkest = $channel }
            }
        }
    }
    Assert-True ($sampled -gt 0) (
        "the sidebar check actually read pixels rather than passing on its seed ($sampled sampled)")
    # COLOR_BTNFACE is 240,240,240. 24 allows a whisper of background tint without letting real art back in.
    Assert-True ($darkest -ge 216) (
        "the installer sidebar keeps a light panel behind the non-transparent checkbox (darkest channel $darkest, needs >= 216)")
}
finally { $dialogBmp.Dispose() }

# Signing must stay OPT-IN, and must sign in the one position the pipeline allows.
#
# All of this is scaffolding for a certificate that does not exist yet, which is exactly when it can rot
# unnoticed: nothing exercises the signed path on a normal build, so a mistake here surfaces on the first
# release that tries to use it.
$buildScript = Get-Content -LiteralPath (Join-Path $repoRoot 'build.ps1') -Raw
$installerScript = Get-Content -LiteralPath (Join-Path $repoRoot 'installer\build-installer.ps1') -Raw
$signtoolScript = Get-Content -LiteralPath (Join-Path $repoRoot 'packaging\Invoke-Signtool.ps1') -Raw

# Opt-in on BOTH scripts. build.yml runs both on every pull request with no certificate, so an unguarded
# call would fail every PR.
# THE CONDITION, not the presence of the words. This asserted only that the two strings appeared
# somewhere in the file, which survives dropping the `-not` -- `IsNullOrWhiteSpace($x)` still matches
# `if (IsNullOrWhiteSpace($x))`, so every PR build would call signtool with an EMPTY thumbprint while
# this check stayed green. It also survives moving the signtool call out of the guarded block and
# leaving the block behind. Found by an audit 2026-09-17; nothing is mis-signed today only because no
# certificate exists, which is the same reason the rot was invisible.
#
# What is required now: EVERY signtool invocation must sit inside the then-block of a guard on
# `-not [string]::IsNullOrWhiteSpace($SigningCertThumbprint)` -- proven by the AST, not by comparing
# two string offsets.
#
# Position was not enough, twice over. The old form asserted only `guard.Index -lt callAt`, so
# nothing located the guard's CLOSING brace: close the block early, move the call below it, and the
# guard still opened first. All three assertions passed over a script that signed unconditionally.
# And `$callAt` was an IndexOf, so a SECOND unguarded call added later was invisible behind the
# first. The AST answers both: a then-block has an extent with an end offset, and every CommandAst
# can be enumerated rather than just the first.
#
# It also lets the comment-stripping go. This file's own note at the old site recorded that prose
# describing a check had defeated that check five times; the AST cannot see a comment at all, so the
# class of failure disappears rather than being worked around.
foreach ($pair in @(
        @{ Name = 'build.ps1'; Path = (Join-Path $repoRoot 'build.ps1') },
        @{ Name = 'installer\build-installer.ps1'; Path = (Join-Path $repoRoot 'installer\build-installer.ps1') })) {
    $parseErrors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($pair.Path, [ref]$null, [ref]$parseErrors)
    Assert-True ($parseErrors.Count -eq 0) "$($pair.Name) parses, so its signing guard can be read from the AST"

    $guardBlocks = @($ast.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.IfStatementAst] -and
        $node.Clauses[0].Item1.Extent.Text -match 'IsNullOrWhiteSpace\(\$SigningCertThumbprint\)' -and
        $node.Clauses[0].Item1.Extent.Text -match '-not'
    }, $true) | ForEach-Object { $_.Clauses[0].Item2.Extent })
    Assert-True ($guardBlocks.Count -ge 1) (
        "$($pair.Name) guards signing on a NON-EMPTY thumbprint (the -not is the whole check)")

    $signtoolCalls = @($ast.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.CommandAst] -and
        $node.Extent.Text -match 'Invoke-Signtool\.ps1'
    }, $true))
    Assert-True ($signtoolCalls.Count -ge 1) "$($pair.Name) still invokes packaging\Invoke-Signtool.ps1"

    # EVERY call, not the first one IndexOf happened to find.
    $unguarded = @($signtoolCalls | Where-Object {
        $call = $_
        -not ($guardBlocks | Where-Object {
            $call.Extent.StartOffset -ge $_.StartOffset -and $call.Extent.EndOffset -le $_.EndOffset
        })
    })
    Assert-True ($unguarded.Count -eq 0) (
        "$($pair.Name) invokes signtool only from INSIDE the thumbprint guard's block" +
        " ($($signtoolCalls.Count) call(s), $($unguarded.Count) outside" +
        $(if ($unguarded.Count) { ", first at line $($unguarded[0].Extent.StartLineNumber)" } else { '' }) + ")")
}

# The MSI signature has exactly one legal position: after Normalize-MsiDeterminism (which rewrites the whole
# file and REFUSES to run on a signed one) and before the seal (which takes the hash every later check and
# the atomic publish are compared against).
# Anchored on the CALL text, not the script names: both names also appear in comments explaining the
# ordering, and IndexOf finds the first occurrence, so matching the bare name compared a comment's position
# against a call's. Fourth time in this file that a check has been defeated by prose describing its subject.
$normalizeAt = $installerScript.IndexOf("Join-Path `$repoRoot 'packaging\Normalize-MsiDeterminism.ps1'")
$signAt = $installerScript.IndexOf("Join-Path `$repoRoot 'packaging\Invoke-Signtool.ps1'")
$sealAt = $installerScript.IndexOf('$sealedStagedMsi = Open-DesktopAICompanionSealedStagedFile')
Assert-True (
    $normalizeAt -gt 0 -and $signAt -gt $normalizeAt -and $sealAt -gt $signAt
) 'the MSI is signed after determinism normalisation and before the hash seal'

# Signing without verifying can produce a signature that does not validate (an untrusted chain being the
# obvious case), and shipping that is worse than shipping nothing.
Assert-True ($signtoolScript -match "'verify', '/pa'") 'a signature is verified against the Authenticode policy after being written'
# Re-signing a Microsoft-signed dependency would replace their attestation with ours on a binary we did not
# build. System.Numerics.Tensors.dll ships signed today, so this is a live case, not a hypothetical.
Assert-True (
    $signtoolScript -match 'SignatureStatus\]::Valid' -and
    $signtoolScript -match 'already signed by'
) 'a file already validly signed by someone else is skipped rather than re-signed'

# The release workflow must tolerate a missing secret, or adding the scaffolding breaks releases today.
$releaseWorkflow = Get-Content -LiteralPath (Join-Path $repoRoot '.github\workflows\release.yml') -Raw
Assert-True (
    $releaseWorkflow -match 'SIGNING_PFX_BASE64' -and
    $releaseWorkflow -match '::warning::No signing certificate configured'
) 'a release with no signing secret warns and continues unsigned rather than failing'
# And the key must not be left behind on a runner that outlives the job.
#
# BOUND TO ITS OWN STEP. The old form matched the step's name anywhere in the file and `if: always()`
# anywhere in the file, with nothing associating the two. release.yml happens to contain exactly one
# `if: always()` today, so it passed by luck: move that line onto the artifact-upload step -- the
# natural place for it -- and both assertions still passed while a failed build left the imported PFX
# sitting on the runner, which is the property the assertion's own text claims.
#
# The slice runs from the step's `- name:` to the next `- name:` at the same indentation, which is the
# same shape this file already uses to slice a C# method before asserting an ORDER inside it.
$scrubStep = [regex]::Match(
    $releaseWorkflow,
    '(?s)^[ \t]*- name: Remove the signing certificate from the runner\r?\n(.*?)(?=^[ \t]*- name: |\z)',
    [System.Text.RegularExpressions.RegexOptions]::Multiline)
Assert-True ($scrubStep.Success) (
    'the signing-certificate scrub step exists and could be sliced out for inspection')
Assert-True ($scrubStep.Success -and $scrubStep.Groups[1].Value -match 'if:\s*always\(\)') (
    'the signing certificate is scrubbed even when a build step fails (if: always() is on THAT step)')

# Every WiX source must be well-formed XML.
#
# The specific trap this exists for is WIX0104: "--" cannot appear inside an XML comment. It is easy to
# write (a dash used as punctuation, or naming a command-line flag) and it is invisible until the installer
# is compiled -- which locally is a separate slow step and in CI happens only on a v* tag. It has already
# broken a release tag once and three local builds since. Parsing costs milliseconds and turns a
# release-time failure into a gate failure.
#
# XmlDocument rejects exactly what the WiX compiler rejects here, so this needs no bespoke dash-hunting
# regex: a regex would also have to understand where comments start and end, and would drift.
# A floor first. This loop asserts nothing at all if the set empties, and there is exactly ONE .wxs
# today -- so renaming it, moving it, or generating it elsewhere would silently reduce this to zero
# assertions and a pass. The shell-parity block further down already asserts a floor for its own
# derived set; this is the same discipline applied here.
$wxsFiles = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'installer') -Filter '*.wxs' -File)
Assert-True ($wxsFiles.Count -ge 1) (
    "installer\ still holds at least one .wxs to validate (found $($wxsFiles.Count))")
foreach ($wxs in $wxsFiles) {
    $wxsError = $null
    try { [void]([xml](Get-Content -LiteralPath $wxs.FullName -Raw)) }
    catch { $wxsError = $_.Exception.Message }
    Assert-True ($null -eq $wxsError) (
        "installer\$($wxs.Name) is well-formed XML" +
        $(if ($wxsError) { " -- $wxsError (a '--' inside a comment is WIX0104)" } else { '' }))
}

# --- shell parity: every script CI runs must work under pwsh 7 AND Windows PowerShell 5.1 -------------
#
# CI runs every step with `shell: pwsh`. A developer box may only have Windows PowerShell 5.1, so the two
# can silently diverge: PS7-only syntax passes CI and fails locally, and 5.1-only syntax does the reverse,
# which is the dangerous direction because CI is what publishes a release.
#
# Parsed with PowerShell's own parser rather than grepped, for the same reason the .wxs guard above parses
# XML: a regex for `&&` or `??` matches them inside comments and string literals, and this file itself
# asserts on C# source text containing `??`. Tokens and AST nodes cannot be faked by prose.
$parityHost = "$($PSVersionTable.PSEdition) $($PSVersionTable.PSVersion)"
# EVERY tracked .ps1, not the ones a workflow happens to name in its text.
#
# The set used to be regexed out of build.yml and release.yml AS TEXT, which had two consequences and
# both were live. It covered 11 of the 28 tracked scripts, missing installer\New-RuntimeWixFragment.ps1
# (invoked on every CI MSI build), packaging\StagingPathSafety.ps1 and packaging\WixToolchainPolicy.ps1
# (dot-sourced by build.ps1 and build-installer.ps1, so a parse error in them breaks the build that
# sources them), and seven other packaging scripts. And run-gate.ps1 was in the set only because
# build.yml mentions it inside four COMMENTS -- so tidying a comment would have silently dropped the
# repo's own gate script from its own parity coverage.
#
# `git ls-files` is the house pattern already used for the .csproj count below, and it gives obj/bin
# exclusion for free. `-co --exclude-standard`, tracked PLUS untracked-not-ignored, the way the redirect
# scan enumerates its .cs files (F411): tracked-only meant a brand-new script with a `??` or a
# Set-Content write passed the local gate until `git add` and failed on the run after (RA-363). CI
# under pwsh caught a committed `??` regardless; what was late was the local answer.
$ciScripts = @(Get-TrackedFiles -GitArguments 'ls-files', '-co', '--exclude-standard', '--', '*.ps1' | ForEach-Object {
    $p = Join-Path $repoRoot ($_ -replace '/', '\')
    if (Test-Path -LiteralPath $p -PathType Leaf) { $p }
})
Assert-True ($ciScripts.Count -ge 25) (
    "every tracked or untracked-not-ignored PowerShell script is checked for shell parity (found $($ciScripts.Count), floor 25, " +
    "running under $parityHost)")

# Removed in PowerShell 7: present in 5.1, so they pass a local run and break CI.
$goneInPwsh = @('Get-WmiObject', 'Invoke-WmiMethod', 'New-WebServiceProxy', 'Add-PSSnapin', 'Get-EventLog')
# PS7-only operators. Under 5.1 these are parse errors, caught by the parse assertion; under pwsh they
# tokenize, so they are caught here. Between the two, the gate catches them whichever host it runs on --
# which was NOT true until QuestionMark and QuestionQuestionEquals were added. Measured under the real
# 7.6.5 parser: a ternary `$c ? 'a' : 'b'` emits QuestionMark, and `$x ??= 1` emits
# QuestionQuestionEquals, so the two most likely PS7-only spellings in this repo were both invisible.
# QuestionDot and QuestionLBracket are kept as belt-and-braces but do NOT fire for the usual
# `$var?.Prop` form: that parser folds the `?` into the Variable token, so `$var?` arrives as one
# token. And `?` as the Where-Object alias tokenizes as Generic, not QuestionMark, so adding it is
# false-positive-free -- verified, and there are no uses of that alias in the repo anyway.
$pwshOnlyTokens = @('AndAnd', 'OrOr', 'QuestionQuestion', 'QuestionQuestionEquals', 'QuestionMark',
                    'QuestionDot', 'QuestionLBracket')
# NOT "call these with -Encoding" -- DO NOT CALL THESE AT ALL. Set-Content defaults to ANSI under 5.1 and
# UTF-8-no-BOM under pwsh, and Out-File differs too, so the same script emits different BYTES on each.
# That is not academic: it is the shape of the CRLF SHA256SUMS bug.
#
# The trap is that -Encoding does NOT fix it, which is why this check used to be wrong in two ways at once.
# `-Encoding UTF8` writes a BOM under 5.1 and no BOM under pwsh, so it is still not byte parity; and the
# unambiguous spellings that would be (utf8NoBOM, utf8BOM) are PowerShell 7 NAMES, so a script using one
# PARSES cleanly under 5.1 and then dies at RUNTIME on the ValidateSet -- the same family as
# `ConvertFrom-Json -AsHashtable`. No spelling of -Encoding means the same bytes in both shells.
#
# So the rule is a ban, and it codifies what this repo already does: every tracked script writes files
# through [IO.File]::WriteAllText/WriteAllBytes with an explicit encoding object, unambiguous by
# construction. Measured at the time of writing: 0 calls and 0 file redirections across all 32 scripts.
#
# What was here before REQUIRED an -Encoding parameter and could not fail -- nothing in the repo calls any
# of the three, so the filter never matched and it was 32 guaranteed passes per gate -- while its message
# claimed to establish that "both shells emit the same bytes", which the presence of a parameter does not
# establish even when it does match.
#
# Aliases are hardcoded rather than resolved with Get-Alias, because that would ask the RUNNING host: `sc`
# is Set-Content under 5.1 but was dropped in 7 (it collides with sc.exe), so a gate running under pwsh
# would silently stop catching the 5.1-only spelling -- a check whose coverage depends on where it runs.
$bannedWriters = @('Set-Content', 'Add-Content', 'Out-File', 'sc', 'ac')

foreach ($script in $ciScripts) {
    $rel = $script.Substring($repoRoot.Length).TrimStart('\')
    $tokens = $null
    $parseErrors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($script, [ref]$tokens, [ref]$parseErrors)
    Assert-True ($parseErrors.Count -eq 0) (
        "$rel parses under $parityHost" +
        $(if ($parseErrors.Count) { " -- $($parseErrors[0].Message)" } else { '' }))

    $badToken = @($tokens | Where-Object { $pwshOnlyTokens -contains $_.Kind.ToString() })
    Assert-True ($badToken.Count -eq 0) (
        "$rel uses no PowerShell-7-only operator" +
        $(if ($badToken.Count) { " -- $($badToken[0].Kind) at line $($badToken[0].Extent.StartLineNumber)" } else { '' }))

    $commands = @($ast.FindAll({ $args[0] -is [System.Management.Automation.Language.CommandAst] }, $true))

    $removed = @($commands | Where-Object { $goneInPwsh -contains $_.GetCommandName() })
    Assert-True ($removed.Count -eq 0) (
        "$rel calls nothing removed in PowerShell 7" +
        $(if ($removed.Count) { " -- $($removed[0].GetCommandName()) at line $($removed[0].Extent.StartLineNumber)" } else { '' }))

    # Both spellings of the same divergence: the cmdlets, and the `>` / `>>` operators, which are
    # Out-File underneath and carry exactly the same 5.1-vs-pwsh byte difference. `2>$null` and friends
    # are discards rather than file writes, so they are excluded by Location rather than by stream number
    # -- `2>errors.log` IS a file write and must still be caught.
    $divergent = @()
    $divergent += @($commands | Where-Object {
        $name = $_.GetCommandName()
        $null -ne $name -and $bannedWriters -contains $name
    } | ForEach-Object { "$($_.GetCommandName()) at line $($_.Extent.StartLineNumber)" })
    $divergent += @($ast.FindAll({
        $args[0] -is [System.Management.Automation.Language.FileRedirectionAst] }, $true) |
        Where-Object { $_.Location.Extent.Text -ne '$null' } |
        ForEach-Object { "redirection $($_.Extent.Text) at line $($_.Extent.StartLineNumber)" })
    Assert-True ($divergent.Count -eq 0) (
        "$rel writes no file through a cmdlet or redirection whose bytes differ between 5.1 and pwsh" +
        $(if ($divergent.Count) { " -- $($divergent[0]); use [IO.File]::WriteAllText with an explicit encoding object" } else { '' }))
}

# ---- the two animations.xsd copies must stay byte-identical ----
# BOTH are live, which is why neither can simply be deleted: src\Resources\animations.xsd is embedded by
# three csproj files (it is what the running app validates against), and Resources\animations.xsd is the
# one the grimoire docs link as the authoritative schema. handoff.md has recorded that they must stay in
# sync for a long time, and nothing asserted it -- so the failure mode was a companion the app rejects for
# a rule the published schema does not contain, or the reverse, with the docs confidently wrong.
# Hash the bytes rather than diffing text: a line-ending difference between the two would be a real drift
# for an embedded resource, so it must not be normalized away by the comparison.
$xsdPaths = @('Resources\animations.xsd', 'src\Resources\animations.xsd')
$xsdHashes = @()
foreach ($xsdRelative in $xsdPaths) {
    $xsdFull = Join-Path $repoRoot $xsdRelative
    Assert-True (Test-Path -LiteralPath $xsdFull) "$xsdRelative exists"
    $xsdHashes += (Get-FileHash -LiteralPath $xsdFull -Algorithm SHA256).Hash
}
Assert-True ($xsdHashes[0] -eq $xsdHashes[1]) (
    "the two animations.xsd copies are byte-identical (embedded $($xsdPaths[1]) vs documented $($xsdPaths[0]))" +
    $(if ($xsdHashes[0] -ne $xsdHashes[1]) { " -- $($xsdHashes[0].Substring(0,12)) vs $($xsdHashes[1].Substring(0,12)); copy the one you edited over the other" } else { '' }))

# ---- every user-facing line in the BASE must be offered to the speech responders ----
# RegisterSpeechResponder's ABI comment promises the chain is "offered every utterance BEFORE any
# bubble is drawn". The poke sass broke that: it called FormCompanion.Say directly, which draws a
# bubble and raises nothing, so a voice module would have spoken fortunes, reminders and AI answers
# and then gone silent on the sass -- with a bubble appearing anyway. Found by an ABI audit
# 2026-09-17; no module registers a responder yet, so nothing was visibly wrong.
#
# An ORDER check inside the sliced sass branch, not a presence one: a RaiseSpeechRequest somewhere
# else in the file says nothing about this call site, and the bubble must be the fallback rather than
# the first thing that happens.
$pokeSass = [regex]::Match(
    $startUpSource,
    '(?s)PokeReactions\.RandomSass\(\).*?return;')
Assert-True ($pokeSass.Success) 'the poke-sass branch exists and could be sliced out for inspection'
# LINE COMMENTS STRIPPED FIRST, and this is not defensive tidying -- it is the mutation result. The
# first version of this check SURVIVED reverting the fix, because the comment explaining the fix
# contains the word RaiseSpeechRequest and sits above the call: the index found the COMMENT, the
# order held, and the check passed over code that had gone back to calling Say directly. A
# source-text check that a comment can satisfy is a check that measures its own documentation.
#
# Through Remove-LineComments, not the whole-line regex that sat here (RA-362; the register's F410
# entry named this stripper as the one to retire first). `(?m)^\s*//.*$` removed only lines that
# BEGIN with a comment, so a trailing one -- `string sass = s; // RaiseSpeechRequest ...` on the line
# above a bare Say -- kept the word in the judged text, ahead of `.Say(`, and the order held again.
$pokeSassCode = Remove-LineComments $pokeSass.Value
$sassOfferIndex = $pokeSassCode.IndexOf('RaiseSpeechRequest')
$sassSayIndex = $pokeSassCode.IndexOf('.Say(')
Assert-True ($sassOfferIndex -ge 0) (
    'the poke sass is offered to the speech responders, not spoken straight into a bubble')
Assert-True ($sassSayIndex -ge 0) (
    'the poke sass still falls back to a bubble (the anchor for the order below)')
Assert-True ($sassOfferIndex -lt $sassSayIndex) (
    'the poke sass reaches the speech responders BEFORE the bubble' +
    " (offer at $sassOfferIndex, bubble at $sassSayIndex)")

# ---- an update that WIDENS a module's permissions must reach the consent prompt ----
# ModulePermissionConsent is pure and its table is asserted in --hardening-selftest. What a table
# cannot reach is whether the PANE consults it, and that half is the whole feature: the promise in
# ModulePermissions' doc block ("a module that later widens its set re-prompts rather than widening
# silently") went years with a helper's worth of nothing behind it.
#
# An ORDER check, not a presence one. A consult that happens after the bytes are downloaded and
# staged is not consent, it is a notification -- and asserting merely that the call APPEARS in the
# file is satisfied by a call sitting unreachable below a return.
$modulesPaneSource = Get-Content -Raw (Join-Path $repoRoot 'src\Portable\Wpf\ModulesPaneControl.cs')
$updateBody = [regex]::Match(
    $modulesPaneSource,
    '(?s)private async Task UpdateModuleAsync\(.*?
        \}')
Assert-True ($updateBody.Success) 'UpdateModuleAsync exists and could be sliced out for inspection'
# COMMENTS STRIPPED, like the structurally identical poke-sass order check thirty lines above, whose
# note records that an unstripped version survived a revert. Without this, moving the consent block
# below the download and writing "// ModulePermissionConsent.NewlyRequested is consulted here" above
# the download satisfies the order assertion while consent happens after the bytes are on disk.
# Verified safe for this file specifically: ModulesPaneControl.cs contains no `://`, so the line-comment
# strip cannot eat a URL.
#
# Re-pointed 2026-10-02 by lane feature/modules-update-all. The consent and the download moved into
# ConfirmUpdatePermissions and StageUpdateAsync, which Update all takes for every module as well, so
# the ORDER is still read inside UpdateModuleAsync (the consent call before the stage call) and each
# helper is held to the half it now carries: the consent helper consults ModulePermissionConsent, and
# the stage helper downloads through the seam whose shipped wiring is DownloadVerifiedAsync with the
# catalog's hash. Update all's own order (every consent before its first download) is a runtime check
# in --wpf-options-selftest, which records how many downloads had begun at each question.
$updateCode = Remove-LineComments $updateBody.Value
$modulesPaneHelpersCode = Remove-LineComments $modulesPaneSource
$modulesPaneMemberStops = @("`n        private ", "`n        internal ", "`n        public ")
$confirmUpdateCode = Get-MethodBody $modulesPaneHelpersCode 'private bool ConfirmUpdatePermissions(' $modulesPaneMemberStops
$stageUpdateCode = Get-MethodBody $modulesPaneHelpersCode 'private async Task<string> StageUpdateAsync(' $modulesPaneMemberStops
$liveSeamsCode = Get-MethodBody $modulesPaneHelpersCode 'internal static ModulesPaneSeams Live()' $modulesPaneMemberStops
# Re-pointed by marathon-1201 lane w2-hostmods round 2 (N-audit-1201-F-C01): the question's baseline is the folder's
# admission, so the consent takes the folder, never the module's Info.
$consentIndex = $updateCode.IndexOf('ConfirmUpdatePermissions(module, folder, out added)')
$downloadIndex = $updateCode.IndexOf('StageUpdateAsync(module, folder, _netCts.Token)')
Assert-True ($consentIndex -ge 0 -and $confirmUpdateCode -cmatch 'ModulePermissionConsent\.NewlyRequested\(') (
    'the module update path consults ModulePermissionConsent at all')
Assert-True ($downloadIndex -ge 0 -and $stageUpdateCode -cmatch '_seams\.DownloadVerified\(module, token\)' -and
    $liveSeamsCode -cmatch 'RemoteCatalogClient\.DownloadVerifiedAsync\(m\.Url, m\.Sha256, ') (
    'the module update path still downloads through DownloadVerifiedAsync (the anchor for the order below)')
Assert-True ($consentIndex -lt $downloadIndex) (
    'a widened permission set is put to the user BEFORE the update is downloaded' +
    " (consent at $consentIndex, download at $downloadIndex)")

# ---- a module the host cannot run must not be offered for install ----
# ModuleHostRequirement's rule table is asserted in --module-host-selftest. What a table cannot reach
# is whether the PANE asks it, and that half is the whole feature: the catalog dropped minHostVersion
# entirely until 2026-09-27, so the pane offered agentflow (needs host 1.2.0) to every user still on
# 1.1.x, downloaded the payload, installed it, and the LOADER refused it -- with nothing in the pane
# to explain why.
#
# Asserts the BINDING, not the presence of a call. `install.IsEnabled = runnable` is what makes the
# answer matter; a file that calls IsSatisfied, ignores the result, and sets IsEnabled = true would
# satisfy any presence check while behaving exactly as it did before the fix.
$availableBody = [regex]::Match(
    $modulesPaneSource,
    '(?s)private FrameworkElement BuildAvailableRow\(.*?
        \}')
Assert-True ($availableBody.Success) 'BuildAvailableRow exists and could be sliced out for inspection'
$availableCode = Remove-LineComments $availableBody.Value
$requirementIndex = $availableCode.IndexOf('ModuleHostRequirement.IsSatisfied')
$enabledIndex = $availableCode.IndexOf('install.IsEnabled = runnable')
Assert-True ($requirementIndex -ge 0) (
    'the install row asks ModuleHostRequirement whether this host can run the module')
Assert-True ($enabledIndex -ge 0) (
    'the Install button''s enabled state is BOUND to that answer, not merely computed beside it')
Assert-True ($requirementIndex -lt $enabledIndex) (
    'the requirement is resolved before the Install button is enabled' +
    " (requirement at $requirementIndex, binding at $enabledIndex)")

# ---- the behaviour-timeline Run button is wired, and a chain that will not build never spawns ----
# The chain COMPILER is covered by BehaviourChainSelfCheck. What was not covered is the button:
# whether pressing it reaches the compiler at all, and whether a build FAILURE stops before a pet is
# spawned. Driving the real button was tried three times and abandoned for reasons recorded in the
# backlog -- no way to drive the tray from a test, previews auto-hide under a fullscreen foreground
# window, and an isolated data root kept falling back to eSheep -- so this asserts the two
# properties that actually regress, by ORDER, which is deterministic where UI automation was not.
#
# This is NOT the click-through test the entry asked for and does not pretend to be. It catches the
# button being disconnected and the failure path spawning anyway; it cannot catch anything that only
# shows up on screen.
#
# Re-pointed 2026-09-30 by lane burn/petstudio (RA-133): Run is `async void` now, builds the pet on a pool
# thread and holds the result in `built`; the ORDER this asserts is unchanged, and the pool-thread half is
# the lane's own invariant further down.
$timelineSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\PetStudio\TimelinePane.cs') -Raw
$runBody = [regex]::Match($timelineSource, '(?s)private async void Run\(\).*?\n        \}')
Assert-True ($runBody.Success) 'TimelinePane.Run exists and could be sliced out for inspection'
$runCode = Remove-LineComments $runBody.Value
$buildIndex = $runCode.IndexOf('BehaviourChain.BuildDebugXml')
$guardIndex = $runCode.IndexOf('if (built == null)')
$spawnIndex = $runCode.IndexOf('_runDebugPet(')
Assert-True (
    $timelineSource -cmatch '_runButton\.Click \+= delegate \{ Run\(\); \}' -and
    $buildIndex -ge 0 -and $guardIndex -gt $buildIndex -and $spawnIndex -gt $guardIndex
) ('the Run button reaches the chain compiler, and a chain that will not build returns before a ' +
   "pet is spawned (build at $buildIndex, guard at $guardIndex, spawn at $spawnIndex)")

# ---- a monitor pin is honoured at spawn whatever the multiscreen setting says ----
# PinnedDisplay used to be read only INSIDE `if (Program.MyData.GetMultiscreen())`, and that
# setting defaults to false -- so on default settings, pinning a pet to screen 2 did nothing and it
# spawned on the primary. Only the PUNITIVE half of the pin worked, because CheckFullScreen honours
# it unconditionally and refuses to relocate a pinned pet off a monitor a fullscreen app has taken.
#
# Two doc blocks promise the opposite in almost the same words -- PinnedDisplay's own summary and
# CompanionsPaneControl's pin UI: "that setting only decides whether an UNPINNED pet spawns on a
# random screen, whereas naming a monitor is an explicit instruction."
#
# Asserted as STRUCTURE, not presence: what matters is that the RANDOM arm is the gated one. A
# check that merely found `PinnedDisplay` somewhere in Play would pass on the broken version,
# which read it one line inside the gate.
$companionSource = Get-Content -Raw (Join-Path $repoRoot 'src\dotNet\FormCompanion.cs')
$companionFlat = ($companionSource -replace '\s+', ' ')
Assert-True (
    $companionFlat.Contains('int pinned = PinnedDisplay; if (pinned >= 0) DisplayIndex = pinned;') -and
    $companionFlat.Contains('else if (Program.MyData.GetMultiscreen()) DisplayIndex = new Random()')
) ('a pinned monitor is honoured at spawn, with only the RANDOM screen pick gated by ' +
   '"Let companions spawn on any screen"')

# ---- the numbers the docs quote about this suite are re-measured, not trusted ----
# A number nobody re-measures goes stale. SMOKETEST.md and Readme.md both quote how many source
# invariants and how many self-tests exist, and both were wrong again within one session of being
# corrected -- because adding an assertion is exactly the moment nobody thinks about a prose line in
# another file. tests\DesktopAICompanion.CoreTests\Program.cs is the model: it COUNTS its groups.
# These two assertions move the same discipline to a doc claim, so the drift fails the gate that
# caused it instead of being found by a later audit.
# The catalog fetch on pane open must be wired to Loaded, not called from the constructor.
#
# RemoteCatalogClient.FetchSharedAsync returns its cached catalog from inside a lock with no await
# executed, so on a warm cache the task is ALREADY COMPLETE and `await ... ConfigureAwait(true)`
# resumes synchronously on the calling stack. Called from a constructor, that lands on the
# `if (!IsLoaded) return;` guard while still inside the constructor, where IsLoaded is false by
# definition -- so the catalog was dropped and no "Update to vX.Y.Z" button rendered. The first open
# in any 90-second window did a real round trip whose continuation was posted to the dispatcher and
# arrived after Loaded, so the feature worked exactly once per window and then went quiet.
#
# Asserts the WIRING and the ABSENCE of the old shape, not merely that the call exists: the call
# existed throughout the bug.
foreach ($paneFile in @('ModulesPaneControl.cs', 'CompanionsPaneControl.cs')) {
    $paneText = Get-Content -LiteralPath (
        Join-Path $repoRoot (Join-Path 'src\Portable\Wpf' $paneFile)) -Raw
    $paneCode = Remove-LineComments $paneText
    Assert-True (
        # -cmatch, and a boundary before Loaded. -match is CASE-INSENSITIVE in PowerShell, so
        # 'Loaded \+= delegate' was satisfied by the Unloaded += delegate line sitting a few
        # characters above -- this assertion passed against a mutation that put the call back in the
        # constructor, which is the exact shape of check this file exists to forbid.
        $paneCode -cmatch '(?<![A-Za-z])Loaded \+= delegate[\s\S]{0,400}?RefreshCatalogOnOpen\(\)'
    ) "$paneFile fetches the catalog from Loaded, where IsLoaded is true"
    Assert-True (
        $paneCode -notmatch 'Reload\(\);\s*\r?\n\s*RefreshCatalogOnOpen\(\);'
    ) "$paneFile does not call RefreshCatalogOnOpen straight from the constructor"
}

$hardeningOwnSource = Get-Content -LiteralPath $MyInvocation.MyCommand.Path -Raw
# Line-start calls only, which excludes this file's own `function Assert-True` definition and the one
# comment that names it. The pattern is written mid-line on purpose so it cannot match itself.
$assertSiteCount = ([regex]::Matches($hardeningOwnSource, '(?m)^[ \t]*Assert-True')).Count
# Doc-count drift is tolerated only because it is the final assertion. Read command nodes so
# quoted examples and comments cannot stand in for the check, or hide a later call.
$hardeningAssertions = @($MyInvocation.MyCommand.ScriptBlock.Ast.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Assert-True'
}, $true))
$docCountAssertions = @($hardeningAssertions | Where-Object {
    $_.CommandElements.Count -gt 1 -and
        $_.CommandElements[1].Extent.Text -ceq '([int] $documentedInvariants.Groups[1].Value -eq $assertSiteCount)'
})
Assert-True ($docCountAssertions.Count -eq 1 -and $docCountAssertions[0] -eq $hardeningAssertions[-1]) (
    'runtime-hardening-selftest.ps1 checks the documented source-invariant count after every other assertion')
$selfTestsSource = Get-Content -LiteralPath (Join-Path $testsRoot 'Invoke-SelfTests.ps1') -Raw
# The separate per-flag grading floors can contain the same keys. Count only the executable manifest.
$flagTokens = $null
$flagErrors = $null
$runnerSyntax = [Management.Automation.Language.Parser]::ParseInput($selfTestsSource, [ref]$flagTokens, [ref]$flagErrors)
$declaredFlags = @($runnerSyntax.EndBlock.Statements | Where-Object {
    $_ -is [Management.Automation.Language.AssignmentStatementAst] -and $_.Left.Extent.Text -ceq '$SelfTestFlags'
})
if ($flagErrors.Count -or $declaredFlags.Count -ne 1) { throw 'Expected one top-level self-test flag manifest.' }
$flagTables = @($declaredFlags[0].Right.FindAll({ param($node) $node -is [Management.Automation.Language.HashtableAst] }, $false))
if ($flagTables.Count -ne 1) { throw 'Expected one literal self-test flag table.' }
$selfTestFlagCount = $flagTables[0].KeyValuePairs.Count

# Every host selector needs an aggregate entry, a registered parent, or a named reason to run separately.
# Inline switches live in Program.cs. Other src files can declare their selector with a string constant.
# Read actual tokens so comments, examples and argument fixtures (such as --module-selftest=fixture) do not enroll a mode.
$hostSelectors = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$selectorTokens = [regex]@'
(?xs)
    // [^\r\n]* | /\* .*? (?: \*/ | \z )
  | (?<quotes>"{3,})(?!").*?\k<quotes>
  | (?:(?<declaration>\bconst\s+string\s+\w+\s*=\s*)|(?<argument>\b(?:Array\.IndexOf\(\s*args\s*,\s*|arg\.StartsWith\(\s*)))?@?"(?<selector>--[a-zA-Z0-9_-]+(?:=[a-zA-Z0-9_-]*)?)"
  | @\$?"(?:""|[^"])*" | "(?:\\.|[^"\\\r\n])*" | '(?:\\.|[^'\\\r\n])*'
'@
foreach ($file in @(Get-TrackedFiles -GitArguments 'ls-files','-co','--exclude-standard','--','src/*.cs')) {
    $isProgram = $file -ceq 'src/dotNet/Program.cs'
    $text = [IO.File]::ReadAllText((Join-Path $repoRoot $file))
    if (!$text.Contains('"--') -or (!$isProgram -and $text -notmatch '\bconst\s+string\b')) { continue }
    if ($isProgram) {
        $known = [regex]::Matches($text, '(?ms)^[ \t]*string\[\]\s+known\s*=\s*\{.*?^[ \t]*\};')
        if ($known.Count -ne 1) { throw 'Expected one fixed known-switch list in Program.cs.' }
    }
    foreach ($token in $selectorTokens.Matches($text)) {
        if (!$token.Groups['selector'].Success) { continue }
        $fromKnown = $isProgram -and $token.Index -ge $known[0].Index -and $token.Index -lt ($known[0].Index + $known[0].Length)
        if ($token.Groups['declaration'].Success -or $fromKnown -or ($isProgram -and $token.Groups['argument'].Success)) {
            [void]$hostSelectors.Add($token.Groups['selector'].Value)
        }
    }
}
$registeredSelectors = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
foreach ($pair in $flagTables[0].KeyValuePairs) {
    $registeredSelectors.Add($pair.Item1.Value, $pair.Item2.Extent.Text)
}
$nestedHostSelectors = @{
    '--preferences-selection-selftest' = '--wpf-options-selftest'       # PreferencesSelectionChecks
    '--companion-result-dialog-selftest' = '--wpf-options-selftest'    # ResultDialogHasSettingsOwner
    '--module-host-selftest=classic-input' = '--module-host-selftest'  # CheckClassicInput
}
$separateHostSelectors = @{
    '--petstudio-files-selftest' = 'Studio mutation rows run its isolated module file and permission checks.'
    '--last-chance-selftest'     = 'The hardening self-test grades its fatal child and exit 70.'
    '--catalog-peer'             = 'The catalog self-test supplies the peer operation, library, argument and output.'
    '--catalog-gallery-selftest' = 'Gallery mutation rows run this strict mode; the catalog self-test runs its checks without a file link.'
    '--module-selftest='         = 'Test-ModuleSelfTests.ps1 supplies a module ID and grades the loaded module.'
    '--online-selftest'          = 'An explicit live catalog fetch and download.'
    '--resource-churn-selftest'  = 'runtime-resource-soak.ps1 configures and grades the normal host during the soak.'
    '--factory-reset'            = 'Installer operation that clears product data.'
    '--shimeji-parity-run'       = 'Scenario tool requiring input paths, trace output and converter.'
    '--catalog-parse-file='      = 'AppCatalogParser.ps1 supplies an explicit input file.'
    '--keep-scratch'             = 'Modifier accepted only alongside the Shimeji window test.'
    '--reopen-options='          = 'Normal restart argument carrying an options pane.'
    '--replaces-process='        = 'Normal restart argument carrying the preceding process identity.'
}
foreach ($selector in $hostSelectors | Sort-Object) {
    if ($nestedHostSelectors.Keys -ccontains $selector -or $separateHostSelectors.Keys -ccontains $selector) { continue }
    Assert-True ($registeredSelectors.ContainsKey($selector)) "Invoke-SelfTests.ps1 registers host selector $selector"
}
# The preferences guard below already proves its narrow mode and its stock WPF suite call the same checks.
# For the other two nested checks, look for a verdict-accumulating call inside the method that holds the registered
# parent's cases. The WPF suite's Run claims the startup redirect and runs its cases in RunCases (setref-1207 R7);
# the assertion after this loop proves Run reaches RunCases only through that guard.
$nestedCheckCalls = @{
    '--companion-result-dialog-selftest' = @('src/dotNet/WpfOptionsSelfTest.cs', 'ResultDialogHasSettingsOwner', 'private static bool RunCases(StringBuilder sb, string startupRunKey)')
    '--module-host-selftest=classic-input' = @('src/dotNet/Plugins/ModuleHostSelfTest.cs', 'CheckClassicInput', 'public static bool Run()')
}
foreach ($selector in $nestedHostSelectors.Keys) {
    $parentSelector = $nestedHostSelectors[$selector]
    $owned = $registeredSelectors.ContainsKey($parentSelector)
    if ($nestedCheckCalls.ContainsKey($selector)) {
        $file, $method, $casesMethod = $nestedCheckCalls[$selector]
        $parentCode = $selectorTokens.Replace([IO.File]::ReadAllText((Join-Path $repoRoot $file)), ' ')
        $parentBody = Get-MethodBody $parentCode $casesMethod
        $calls = [regex]::Matches($parentBody, '(?m)^[ \t]*ok\s*&=\s*' + $method + '\(sb\);')
        $owned = $owned -and $calls.Count -eq 1
        if ($owned) {
            # The cases' try block is one level inside the method. An extra conditional block is not its normal route.
            $beforeCall = $parentBody.Substring(0, $calls[0].Index)
            $depth = [regex]::Matches($beforeCall, '\{').Count - [regex]::Matches($beforeCall, '\}').Count
            $owned = $depth -eq 2 -and $beforeCall -cmatch '(?:;|\btry\s*\{)\s*$'
        }
    }
    Assert-True ($owned) "$selector is covered by registered parent $parentSelector"
}
# setref-1207 R7: the stock WPF Run reaches RunCases only through the startup guard and reports that verdict.
# The WHOLE body is pinned, not a substring of it: the same two statements inside an optional conditional followed
# by an unconditional success contain the substring and still skip the cases (the setref merge review, 2026-12-08).
# Comments and string literals are already blanked by $selectorTokens, so only code is compared.
$wpfRunCode = $selectorTokens.Replace([IO.File]::ReadAllText((Join-Path $repoRoot 'src/dotNet/WpfOptionsSelfTest.cs')), ' ')
$wpfRunBody = Get-MethodBody $wpfRunCode 'public static bool Run()'
Assert-True ($wpfRunBody -cmatch ('\Apublic static bool Run\(\)\s*\{\s*var\s+sb\s*=\s*new\s+StringBuilder\(\);\s*' +
    'bool\s+ok\s*=\s*RunWithStartupRedirect\(sb,\s*StartupGuardLabel,\s*startupRunKey\s*=>\s*' +
    'RunCases\(sb,\s*startupRunKey\)\);\s*return\s+WriteOptionsResult\(sb,\s*ok\);\s*\}\s*\z')) (
    'the stock WPF suite runs its cases through the startup guard and reports their verdict')

# Check the actual table used by Get-HostSelfTestFloorFailure, independently of selector occurrences elsewhere.
$floorFunction = $runnerSyntax.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and
    $n.Name -ceq 'Get-HostSelfTestFloorFailure'}, $false)
$floorAssignment = @($floorFunction.Body.EndBlock.Statements | Where-Object {
    $_ -is [Management.Automation.Language.AssignmentStatementAst] -and $_.Left.Extent.Text -ceq '$floors'
})
if ($floorAssignment.Count -ne 1) { throw 'Expected one host assertion-floor assignment.' }
$floorTable = @($floorAssignment[0].Right.FindAll({param($n) $n -is [Management.Automation.Language.HashtableAst]}, $false))
if ($floorTable.Count -ne 1) { throw 'Expected one host assertion-floor table.' }
$hostFloorValues = @{}
foreach ($pair in $floorTable[0].KeyValuePairs) { $hostFloorValues[$pair.Item1.Value] = $pair.Item2.Extent.Text }
$requiredHostFloors = @{ '--pet-roster-selftest' = 5; '--startup-exit-selftest' = 16; '--fatal-exit-selftest' = 16 }
foreach ($selector in $requiredHostFloors.Keys) {
    $marker = 'dp-' + $selector.Substring(2) + '.txt'
    $floor = $requiredHostFloors[$selector]
    Assert-True ($registeredSelectors[$selector] -ceq "'$marker'" -and $hostFloorValues[$selector] -ceq "$floor") (
        "Invoke-SelfTests.ps1 grades $selector using $marker and a floor of $floor")
}

# These directly registered fixtures must leave the user's desktop alone even when a check fails.
# ProcessIcon.Display makes the tray icon visible. The startup fixture exercises its exit behavior without it.
$hostFixtureSources = [ordered]@{
    '--pet-roster-selftest' = 'src/dotNet/StartUp.PetRosterSelfTest.cs'
    '--startup-exit-selftest' = 'src/dotNet/ProcessIcon.StartupExitSelfTest.cs'
    '--fatal-exit-selftest' = 'src/dotNet/FatalExitSelfTest.cs'
}
$showOrActivate = '\b(?:Show|ShowDialog|Display|Activate|Focus|BringToFront|SetForegroundWindow)\s*\('
$makeVisible = '\b(?:Visible|ShowInTaskbar|ShowActivated)\s*=(?!=)\s*(?!false\b)\S'
foreach ($selector in $hostFixtureSources.Keys) {
    $source = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $repoRoot $hostFixtureSources[$selector])))
    $code = $source -replace '(?s)/\*.*?\*/', ' '
    Assert-True ($code -cnotmatch $showOrActivate -and $code -cnotmatch $makeVisible) (
        "host self-test $selector avoids window display, tray visibility and focus changes")
}

$startupFixture = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $repoRoot $hostFixtureSources['--startup-exit-selftest'])))
$aboutHook = 'Wpf\.OptionsShell\.ShowAboutForSelfTest'
$aboutSetup = 'var\s+(?<previous>\w+)\s*=\s*' + $aboutHook + '\s*;\s*try\s*\{\s*' + $aboutHook + '\s*=\s*delegate\b'
$aboutCall = '\}\s*;\s*Wpf\.OptionsShell\.OpenAbout\s*\([^;]*\)\s*;\s*\}\s*finally\s*\{\s*'
$aboutRestore = $aboutHook + '\s*=\s*\k<previous>\s*;'
Assert-True ([regex]::Matches($startupFixture, $aboutHook + '\s*=(?!=)').Count -eq 2 -and
    [regex]::Matches($startupFixture, 'Wpf\.OptionsShell\.OpenAbout\s*\(').Count -eq 1 -and
    $startupFixture -cmatch ('(?s)' + $aboutSetup + '.*?' + $aboutCall + $aboutRestore)) (
    'host self-test --startup-exit-selftest intercepts OpenAbout before the call and restores the saved hook in finally')

# The production watcher is a discoverable top-level HWND. The fixture only needs direct messages to its WndProc.
$watcherCode = Remove-LineComments $processIconSource
$watcherStops = @("`n            private ", "`n            internal ", "`n            public ")
$messageWatcher = Get-MethodBody $watcherCode 'internal static TaskbarWatcher CreateMessageOnlyForSelfTest(' $watcherStops
$watcherConstructor = Get-MethodBody $watcherCode 'int messageId, CreateParams fixtureWindow)' $watcherStops
Assert-True ($startupFixture -cnotmatch '\bnew\s+TaskbarWatcher\s*\(' -and
    $startupFixture -cmatch 'using\s*\(var watcher = TaskbarWatcher\.CreateMessageOnlyForSelfTest\(icon\.RequestOrderlyExit,\s*icon\.RequestSessionEndExit\)\)' -and
    $messageWatcher -cmatch 'return new TaskbarWatcher\(null,\s*orderlyExit,\s*sessionEnd,\s*0,\s*new CreateParams\s*\{\s*Parent = new IntPtr\(-3\)\s*\}\s*\);' -and
    $watcherConstructor -cmatch '(?s)var p = fixtureWindow \?\? new CreateParams\b.*?\bCreateHandle\(p\);') (
    'host self-test --startup-exit-selftest delivers direct messages to a message-only watcher')

# The hard deadline belongs to this fixture process. Keep the recorded failure before its one ordinary exit.
$markerLiterals = @('"RESULT="', '"PASS"', '"FAIL"', '"dp-startup-exit-selftest.txt"')
$watchdogCode = $selectorTokens.Replace([IO.File]::ReadAllText((Join-Path $repoRoot $hostFixtureSources['--startup-exit-selftest'])), {
    param($token)
    if ($markerLiterals -ccontains $token.Value) { return $token.Value }
    return ' '
})
$exitCase = Get-MethodBody $watchdogCode 'private static bool ExitCase('
$writeMarker = Get-MethodBody $watchdogCode 'private static void WriteStartupExitMarker('
$markerWrite = '\{\s*report\.AppendLine\s*\(\s*"RESULT="\s*\+\s*\(\s*ok\s*\?\s*"PASS"\s*:\s*"FAIL"\s*\)\s*\)\s*;\s*' +
    'File\.WriteAllText\s*\(\s*Path\.Combine\s*\(\s*Path\.GetTempPath\(\)\s*,\s*"dp-startup-exit-selftest\.txt"\s*\)\s*,\s*report\.ToString\(\)\s*\)\s*;\s*\}\s*$'
$lateBranch = [regex]::Matches($exitCase, '\bbool\s+late\s*=\s*!\s*thread\.Join\(5000\)\s*;\s*if\s*\(late\)\s*\{')
$stallPattern = '\bif\s*\(\s*!\s*thread\.Join\(1500\)\s*\)\s*\{\s*try\s*\{\s*report\.AppendLine\(\s*\)\s*;\s*' +
    'TrayAssert\(report,\s*label,\s*false\)\s*;\s*WriteStartupExitMarker\(report,\s*false\)\s*;\s*\}\s*' +
    'finally\s*\{\s*Environment\.Exit\(1\)\s*;\s*\}\s*return\s+false\s*;\s*\}\s*\}'
$stallBranch = [regex]::Matches($exitCase, $stallPattern)
$inLateBranch = $false
if ($lateBranch.Count -eq 1 -and $stallBranch.Count -eq 1) {
    $sinceLate = $lateBranch[0].Index + $lateBranch[0].Length
    if ($stallBranch[0].Index -ge $sinceLate) {
        $between = $exitCase.Substring($sinceLate, $stallBranch[0].Index - $sinceLate)
        $inLateBranch = [regex]::Matches($between, '\{').Count -eq [regex]::Matches($between, '\}').Count -and
            $between -cmatch ';\s*$' -and $between -cnotmatch '\b(?:return|goto)\b'
    }
}
Assert-True ($inLateBranch -and $writeMarker -cmatch $markerWrite -and
    [regex]::Matches($watchdogCode, '\bEnvironment\s*\.\s*Exit\s*\(').Count -eq 1 -and
    $watchdogCode -cnotmatch '\bEnvironment\s*\.\s*FailFast\b') (
    'host self-test --startup-exit-selftest records the wedged case and failed marker before its only ordinary exit')

$smokeSource = Get-Content -LiteralPath (Join-Path $repoRoot 'SMOKETEST.md') -Raw
$readmeSource = Get-Content -LiteralPath (Join-Path $repoRoot 'Readme.md') -Raw

Assert-True ($assertSiteCount -gt 50) (
    "this file's own assertion sites are countable (found $assertSiteCount)")
Assert-True ($selfTestFlagCount -gt 10) (
    "Invoke-SelfTests.ps1's flag table is countable (found $selfTestFlagCount)")

# The project count in Readme.md, guarded for the same reason the self-test count above is. Added
# 2026-09-22 after an audit found "All sixteen projects target net10.0-windows" had been correct when
# written and wrong ever since a test project was added: `git ls-tree` at that commit returns exactly
# 16. The self-test count next to it had NOT rotted in the same period, and the only difference between
# the two numbers was that one of them was asserted. Spelled-out numerals, because that is how the
# sentence is written and a digit would not match.
$projectCount = @(Get-TrackedFiles -GitArguments 'ls-files', '*.csproj').Count
$numeralNames = @{ 14 = 'fourteen'; 15 = 'fifteen'; 16 = 'sixteen'; 17 = 'seventeen';
                   18 = 'eighteen'; 19 = 'nineteen'; 20 = 'twenty'; 31 = 'thirty-one'; 32 = 'thirty-two';
                   33 = 'thirty-three' }
Assert-True ($projectCount -gt 10) (
    "the tracked project count is countable (found $projectCount)")
Assert-True ($numeralNames.ContainsKey($projectCount)) (
    "the project count $projectCount has a spelled-out name in this check's table -- add it")
$documentedProjects = [regex]::Match($readmeSource, '(?m)^All ([a-z]+(?:-[a-z]+)?) projects target')
Assert-True ($documentedProjects.Success) 'Readme.md states a project count'
Assert-True ($documentedProjects.Groups[1].Value -eq $numeralNames[$projectCount]) (
    "Readme.md's project count matches the tracked .csproj files" +
    $(if ($documentedProjects.Groups[1].Value -ne $numeralNames[$projectCount]) {
        " -- it says '$($documentedProjects.Groups[1].Value)', there are $projectCount" +
        " ('$($numeralNames[$projectCount])')" } else { '' }))

# THE NEXT BUG NUMBER, asserted rather than restated. BACKLOG.md carried "The next one filed is
# BUG-005" for weeks after DESIGN-REGISTER.md had moved on to BUG-009, and four more post-mortems
# were written in between without either line noticing. The number now lives in exactly one place
# (the register) and is derived from the one thing that cannot drift: the post-mortems themselves.
$issuesSource = Get-Content -LiteralPath (Join-Path $repoRoot 'docs\ISSUES-post-1.0.0.md') -Raw -Encoding UTF8
$registerSource = Get-Content -LiteralPath (Join-Path $repoRoot 'docs\DESIGN-REGISTER.md') -Raw -Encoding UTF8
$backlogSource = Get-Content -LiteralPath (Join-Path $repoRoot 'BACKLOG.md') -Raw -Encoding UTF8
$bugHeadings = [regex]::Matches($issuesSource, '(?m)^#{2,4}\s+BUG-(\d+)\b')
Assert-True ($bugHeadings.Count -gt 0) (
    "ISSUES-post-1.0.0.md's bug post-mortems are countable (found $($bugHeadings.Count))")
$highestBug = 0
foreach ($m in $bugHeadings) { $n = [int] $m.Groups[1].Value; if ($n -gt $highestBug) { $highestBug = $n } }
$expectedNextBug = 'BUG-{0:000}' -f ($highestBug + 1)
$declaredNextBug = [regex]::Match($registerSource, 'The next one filed is (BUG-\d+)')
Assert-True ($declaredNextBug.Success) 'DESIGN-REGISTER.md names the next bug number'
Assert-True ($declaredNextBug.Groups[1].Value -eq $expectedNextBug) (
    "DESIGN-REGISTER.md's next bug number follows the highest post-mortem" +
    $(if ($declaredNextBug.Groups[1].Value -ne $expectedNextBug) {
        " -- it says $($declaredNextBug.Groups[1].Value), the highest written up is BUG-{0:000}, so the next is $expectedNextBug" -f $highestBug } else { '' }))
# And BACKLOG.md must not carry a competing copy of that number, which is how the two drifted apart.
Assert-True (-not [regex]::IsMatch($backlogSource, 'next one filed is BUG-\d+')) (
    'BACKLOG.md does not restate the next bug number; it points at the register, which owns it')

foreach ($docPair in @(@{ Name = 'SMOKETEST.md'; Text = $smokeSource },
                       @{ Name = 'Readme.md';    Text = $readmeSource })) {
    $documentedSelfTests = [regex]::Match($docPair.Text, '(\d+) self-tests')
    Assert-True ($documentedSelfTests.Success) "$($docPair.Name) states a self-test count"
    Assert-True ([int] $documentedSelfTests.Groups[1].Value -eq $selfTestFlagCount) (
        "$($docPair.Name)'s self-test count matches Invoke-SelfTests.ps1" +
        $(if ([int] $documentedSelfTests.Groups[1].Value -ne $selfTestFlagCount) {
            " -- it says $($documentedSelfTests.Groups[1].Value), the table has $selfTestFlagCount" } else { '' }))
}

# Check the reverse direction after the documented count, which diagnoses a newly added, undocumented flag.
foreach ($selector in @($registeredSelectors.Keys) + @($nestedHostSelectors.Keys) + @($separateHostSelectors.Keys)) {
    $owners = [int]($registeredSelectors.ContainsKey($selector)) + [int]($nestedHostSelectors.Keys -ccontains $selector) +
        [int]($separateHostSelectors.Keys -ccontains $selector)
    Assert-True ($hostSelectors.Contains($selector) -and $owners -eq 1) "the host declares $selector and gives it one test disposition"
}

# "Reset to default settings" must both WRITE the defaults and APPLY the ones that have a live
# counterpart. Two fields were missing and their absence was invisible, which is the failure mode the
# reset block's own comment was written about: the pane rebuilds underneath the button, so a field
# that did not move looks exactly like a field whose default is what it already held.
#
# SCOPED TO THE METHOD, and that is what makes it able to fail. A file-wide grep for
# 'DiagnosticLog.Configure(' is satisfied by the SAVE path's call one screen away, so it would have
# passed against the shipped defect. Sliced first, then asserted -- from COMMENT-STRIPPED code (RA-362):
# sliced from the raw source, a comment inside the method saying "DiagnosticLog.Configure( is applied
# by the pane" satisfied the Contains below with the call itself gone.
$resetBody = Get-MethodBody (Remove-LineComments $optionsShellSource) 'private static string ResetToDefaultSettings()' @(
    "`n        private ", "`n    }")
Assert-True ($resetBody.Length -gt 0) 'the reset-to-defaults method body was located'
Assert-True ($resetBody.Contains('DiagnosticLog.Configure(')) (
    'the reset re-applies the diagnostic-log settings to the RUNNING logger, not just to the store' +
    ' -- without it, switching logging off and pressing Reset brings the checkbox back ticked while' +
    ' nothing is recorded until the next launch')
Assert-True ($resetBody.Contains('SetDefaultSpeakingPet(')) (
    'the reset restores the global speaking companion, which the confirmation text promises when it' +
    ' says it restores the speech settings shown on this page')

# Lowering "how many logs to keep" has to take effect NOW, not at the next time the cap happens to be
# hit. Start() rotates before Configure has ever run -- it must, because the rotation precedes
# anything worth recording and the settings store is not loaded that early -- so it rotates with the
# field default of 2, and every launch recreated diagnostics.1.log whatever the user had chosen.
#
# --wpf-options-selftest proves TrimArchivesIn behaves (including that it leaves the LIVE file alone,
# which a rotation would not). This asserts the CALL, because the only other thing that proves the
# wiring is a real-app smoke that is not in the gate. Scoped to Configure, so RotateIn's own trim
# loop cannot satisfy it.
$configureBody = Get-MethodBody $diagSource 'internal static void Configure(' @(
    "`n        private ", "`n        internal ", "`n        /// ")
Assert-True ($configureBody.Length -gt 0) 'the diagnostic-log Configure body was located'
Assert-True ($configureBody.Contains('TrimArchivesIn(')) (
    'lowering the diagnostic-log keep count drops the archives it no longer allows immediately' +
    ' -- Start() rotates with the field default before Configure runs, so without this "keep 1"' +
    ' never holds across a launch')

# The two local-enumeration entry points must read the SAME pair of roots. EnumerateLocalIds skips
# the per-pet header read for callers that discard display names, and --catalog-selftest compares the
# two on a synthetic corpus -- but that test passes the roots in, so it cannot see what the public
# entry points pass. Mutation-tested 2026-09-28: pointing EnumerateLocalIds at `null` instead of the
# bundled directory, which would make the tray and the Companions pane disagree about which pets
# exist, still reported PASS.
#
# It asserts the ARGUMENTS, not that a call is present. A check for 'EnumerateIdsFrom(' alone passes
# against that mutation, which is the failure mode this whole file exists to avoid.
$catalogSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'src\dotNet\CompanionCatalog.cs') -Raw
$catalogFlat = (Remove-LineComments $catalogSource) -replace '\s+', ' '
Assert-True ($catalogFlat.Contains(
    'return EnumerateFrom(AppPaths.BundledPetsDirectory, AppPaths.LibraryPetsDirectory, true);')) (
    'EnumerateLocal reads both pet roots, bundled first')
Assert-True ($catalogFlat.Contains(
    'return EnumerateIdsFrom(AppPaths.BundledPetsDirectory, AppPaths.LibraryPetsDirectory);')) (
    'EnumerateLocalIds reads the SAME two roots as EnumerateLocal -- otherwise the tray and the' +
    ' Companions pane disagree about which pets are installed, and the synthetic-corpus check in' +
    ' --catalog-selftest cannot see it because that test passes its own roots in')

# The CONVERTED-pet count, measured rather than quoted. Two comments said "31" against a real 32 --
# harmless on their own, and exactly the drift the Readme project count and the self-test count were
# turned into assertions for, because correcting a number nobody re-measures only resets the clock.
$convertedPets = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'Companions') -Directory |
    Where-Object {
        $x = Join-Path $_.FullName 'animations.xml'
        (Test-Path -LiteralPath $x) -and
        (Select-String -LiteralPath $x -Pattern '<author>Converted from a Shimeji skin</author>' -SimpleMatch -Quiet)
    }).Count
$mappingSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'tools\ShimejiConvert\MAPPING.md') -Raw
$documentedSkins = [regex]::Match($mappingSource, 'occurrences across the (\d+) shipping skins')
Assert-True ($documentedSkins.Success) 'MAPPING.md states a shipping-skin count'
Assert-True ([int] $documentedSkins.Groups[1].Value -eq $convertedPets) (
    "MAPPING.md's shipping-skin count matches the corpus" +
    $(if ([int] $documentedSkins.Groups[1].Value -ne $convertedPets) {
        " -- it says $($documentedSkins.Groups[1].Value), there are $convertedPets" } else { '' }))
$converterSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'tools\ShimejiConvert\Program.cs') -Raw
$documentedConverted = [regex]::Match($converterSource, 'all (\d+) CONVERTED pets')
Assert-True ($documentedConverted.Success) 'Program.cs states a converted-pet count'
Assert-True ([int] $documentedConverted.Groups[1].Value -eq $convertedPets) (
    "Program.cs's converted-pet count matches the corpus" +
    $(if ([int] $documentedConverted.Groups[1].Value -ne $convertedPets) {
        " -- it says $($documentedConverted.Groups[1].Value), there are $convertedPets" } else { '' }))

# AgentFlow must not probe VS Code's setup on the UI thread, and must not fetch a setting for itself
# from a pool thread.
#
# SetupStatusLine runs while the options pane is being built. Inspect is a file read, a JSON parse
# and a bounded TCP connect -- 30.1-30.7 ms with the port listening, 273.3-284.6 ms with it closed,
# by that module's own measurement -- and its doc used to claim the cold path was "only in the window
# between Init and the first tick completing", which is false in Off mode because OnTick returns
# before the probe when not Enabled. Off is the default for a new user.
#
# SCOPED TO EACH METHOD. VsCodeSetup.Inspect is called from three places and ArgvPath from several,
# so a file-wide grep passes against both mutations -- which is the failure mode this file exists for.
$agentFlowSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\AgentFlow\AgentFlowModule.cs') -Raw
$setupLineBody = Get-MethodBody (Remove-LineComments $agentFlowSource) `
    'private string SetupStatusLine()' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($setupLineBody.Length -gt 0) 'the AgentFlow SetupStatusLine body was located'
Assert-True (-not $setupLineBody.Contains('VsCodeSetup.Inspect(')) (
    'SetupStatusLine does not probe VS Code synchronously -- it runs on the UI thread while the' +
    ' options pane is built, and in Off mode the tick never warms the cache, so a cold pane open' +
    ' paid up to 284 ms for it')
Assert-True ($setupLineBody.Contains('BeginSetupProbe()')) (
    'SetupStatusLine asks for the probe in the background instead, so the next pane build has it')

# The tick worker must be handed ArgvPath rather than reading it. CompanionHost.ModuleSettings's Get and Set
# touch its Dictionary<string,string> with no lock (only Load and Save hold one), written on the UI thread on every Apply. The tick's own
# comment says every value on that beat is copied across the boundary; ArgvPath was the exception,
# and it hid behind a property so it did not read as a settings access.
$tickBody = Get-MethodBody (Remove-LineComments $agentFlowSource) `
    'private void OnTick(' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($tickBody.Length -gt 0) 'the AgentFlow OnTick body was located'
Assert-True ($tickBody.Contains('string argvPathNow = ArgvPath;')) (
    'the tick copies ArgvPath across the thread boundary on the UI thread, beside Enabled, rather' +
    ' than letting the pool-thread worker read the unsynchronised settings dictionary')
Assert-True (-not $tickBody.Contains('Inspect(ArgvPath')) (
    'the tick worker inspects the COPIED path, not the live settings property')

# The notification sound's custom-file read and decode must not run on a module's tick, and the
# Preferences preview must still run synchronously.
#
# ReadChosen is File.ReadAllBytes of up to 8 MiB and PlayNotification decodes it into mixer format
# inside lock (_sync). A module's notification arrives on the UI timer, so that pair was stalling the
# interface per notice; the preview's whole job is to report WHICH layer stopped the sound, so an
# optimistic answer there would be no answer. The two callers therefore have to differ, and this
# asserts that they do -- one of them being wrong is invisible at runtime.
#
# SCOPED to each method. NotificationSound.Play is called from four places, so an unscoped grep for
# 'NotificationSound.Play(' passes against either mutation.
$startUpForNotify = Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\StartUp.cs') -Raw
$notifyBody = Get-MethodBody (Remove-LineComments $startUpForNotify) `
    'internal bool PlayNotificationSound(' @("`n        internal ", "`n        public ", "`n        private ", "`n        /// ")
$previewBody = Get-MethodBody (Remove-LineComments $startUpForNotify) `
    'internal NotificationOutcome PreviewNotificationSound()' @("`n        internal ", "`n        public ", "`n        private ", "`n        /// ")
Assert-True ($notifyBody.Length -gt 0 -and $previewBody.Length -gt 0) (
    'both notification-sound entry points were located')
Assert-True ($notifyBody -match 'NotificationSound\.Play\([^)]*,\s*true\s*\)') (
    'a MODULE notification defers the custom-file read off the UI thread -- it arrives on the UI' +
    ' timer and a custom pick is an up-to-8-MiB read plus a decode into mixer format')
Assert-True (-not ($previewBody -match 'NotificationSound\.Play\([^)]*,\s*true\s*\)')) (
    'the Preferences preview does NOT defer, because it reports which layer stopped the sound and' +
    ' the user is waiting for that answer rather than for the chime')

# ---- 2026-09-29 audit campaign: per-lane anchors ----
# Each lane inserts its source invariants directly under its own anchor, so parallel branches do not touch
# the same lines. Anchors are comments and do not change the Assert-True count. They stay after the
# campaign as section markers; an empty one is harmless.

# ---- lane fix/gates ----
# (invariants added by lane fix/gates go directly below this line)

# The fortune-pack FILE cap used to exist twice: the host's FortunePackLoadPolicy.MaximumFiles, read by the
# --catalog-selftest check that compares it with the catalog entry cap, and the Fortunes module's own copy in
# FortuneProvider.cs, which governs LOADING and which the module project did not source-link. The two were
# kept equal by a comment, so the 512-listed-vs-128-loadable regression that check describes would have
# passed it (F287). Since F124 the module COMPILES the host's file (a Compile Include in Fortunes.csproj), so
# there is one definition; what is asserted is that the link is still there and that no second definition
# has grown back in the module tree, then that the one cap covers every pack the catalog may list. Parsed as
# NUMBERS from comment-stripped source and compared as a CONDITION. -cmatch, and a digit group, so a renamed
# or removed constant fails the presence line rather than matching prose.
$hostPolicyCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'src\dotNet\Ai\FortunePackLoadPolicy.cs') -Raw)
$fortunesProject = Get-Content -LiteralPath (Join-Path $repoRoot 'modules\Fortunes\Fortunes.csproj') -Raw
$fortunesPolicyLinked = $fortunesProject -cmatch '<Compile\s+Include="[^"]*src\\dotNet\\Ai\\FortunePackLoadPolicy\.cs"'
$fortunesPolicyCopies = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'modules\Fortunes') -Filter '*.cs' -Recurse -File |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
    Where-Object { (Remove-LineComments (Get-Content -LiteralPath $_.FullName -Raw)) -cmatch 'class\s+FortunePackLoadPolicy\b' })
$catalogCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'src\dotNet\RemoteCatalog.cs') -Raw)
$hostFileCap = [regex]::Match($hostPolicyCode, 'MaximumFiles\s*=\s*(\d+)')
$catalogEntryCap = [regex]::Match($catalogCode, 'MaximumEntries\s*=\s*(\d+)')
Assert-True ($hostFileCap.Success -and $catalogEntryCap.Success) (
    'the pack caps are present to compare (host MaximumFiles ' + $hostFileCap.Success +
    ', catalog MaximumEntries ' + $catalogEntryCap.Success + ')')
Assert-True ($fortunesPolicyLinked -and $fortunesPolicyCopies.Count -eq 0) (
    "the Fortunes module compiles the host's FortunePackLoadPolicy.cs and defines no copy of its own (linked " +
    $fortunesPolicyLinked + ', copies ' + $fortunesPolicyCopies.Count + ')')
Assert-True ([int] $hostFileCap.Groups[1].Value -ge [int] $catalogEntryCap.Groups[1].Value) (
    'the pack file cap that governs LOADING covers every pack the catalog may list (cap ' +
    $hostFileCap.Groups[1].Value + ', catalog entries ' + $catalogEntryCap.Groups[1].Value + ')')

# "Nothing changed" is decided against the folder as it is NOW, never against what was already read. F149's
# question: 'Rebuild smart index' decided "already built" by comparing the indexed pool's signature with
# `provider.PoolEntries()` -- the very list the signature was computed from -- so the equality could never
# be false and a complete index ignored a pack dropped into the folder. RA-364 then pinned the READ, not the
# token: `fresh = provider` restored the self-comparison with both old regexes still matching. The button and
# its guard went in fortunes 1.1.0 (feature/fortunes-index); the unchanged-inputs skip in RebuildEngineAsync
# asks the same question before every folder rebuild, so both shapes are pinned on it. The comparison reads
# the folder's CURRENT fingerprint against the live provider's recorded one, never the recorded one against
# itself; and "current" is a fresh walk of the folder (CustomDirSignature), not a stored snapshot's signature,
# which is the alias that would make the skip skip a real change. The runtime probe sees the outcome too ("a
# Rescan after a pack was added starts exactly one build"); this pins the shape a "skip the folder listing"
# refactor would break.
$fortunesModuleCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\Fortunes\FortunesModule.cs') -Raw)
$fortunesProviderCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\Fortunes\engine\FortuneProvider.cs') -Raw)
$unchangedBody = Get-MethodBody $fortunesModuleCode 'private static bool FolderUnchangedSince(FortuneProvider provider)' `
    @("`n        private ", "`n        internal ", "`n        public ")
$signatureNowBody = Get-MethodBody $fortunesProviderCode 'internal static string CustomFolderSignatureNow()' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($unchangedBody.Length -gt 0 -and $signatureNowBody.Length -gt 0) 'FolderUnchangedSince and CustomFolderSignatureNow exist and could be sliced out for inspection'
Assert-True (
    $unchangedBody -cmatch 'FortuneProvider\.CustomFolderSignatureNow\(\), provider\.CustomSignature' -and
    $unchangedBody -cnotmatch 'provider\.CustomSignature, provider\.CustomSignature' -and
    $signatureNowBody -cmatch 'return CustomDirSignature\(directory\);' -and
    $signatureNowBody -cnotmatch '_custom\b'
) "a rebuild's 'nothing changed' compares the folder's CURRENT fingerprint with the live provider's, never the recorded one with itself"



# ---- lane fix/host ----
# (invariants added by lane fix/host go directly below this line)

# The fullscreen scan's exclusion set is EVERY window a companion owns, not just the root form (F278). A
# TopMost child (the UFO) or a speech bubble that covered a monitor's centre pixel was enumerated ahead of
# the game and decided that monitor as clear, so the whole family stayed visible over it for as long as the
# overlap lasted. The runtime suites cannot see this (a child and a bubble need a live desktop), so the
# two methods are sliced and the DELEGATION is asserted, with the old root-only shape asserted absent.
$formPetCodeHost = Remove-LineComments $formPetSource
$startUpCodeHost = Remove-LineComments $startUpSource
$sheepHandlesBody = Get-MethodBody $startUpCodeHost 'public HashSet<IntPtr> SheepHandles()' `
    @("`n        public ", "`n        internal ", "`n        private ")
$ownedHandlesBody = Get-MethodBody $formPetCodeHost 'internal void CollectOwnedHandles(HashSet<IntPtr> into)' `
    @("`n        internal ", "`n        private ", "`n        public ")
Assert-True ($sheepHandlesBody.Length -gt 0 -and $ownedHandlesBody.Length -gt 0) (
    'SheepHandles and CollectOwnedHandles were both located')
Assert-True (
    $sheepHandlesBody -cmatch 'sheep\.CollectOwnedHandles\(handles\)' -and
    $sheepHandlesBody -cnotmatch 'handles\.Add\(sheep\.Handle\)'
) 'the fullscreen scan excludes every window a companion OWNS, through CollectOwnedHandles, not only the root handle'
Assert-True (
    $ownedHandlesBody -cmatch 'child\.CollectOwnedHandles\(into\)' -and
    $ownedHandlesBody -cmatch 'into\.Add\(bubble\.Handle\)'
) 'CollectOwnedHandles gathers the children recursively AND the speech bubble'

# CheckTopWindow decides "is this window a real occluder" from the title bar's RECT SHAPE, not from its
# screen position (F270). TITLEBARINFO.rcTitleBar is in screen coordinates, so `Bottom >= 0` rejected every
# genuine title bar on a monitor arranged ABOVE the primary and coverage detection was simply off there.
$checkTopBody = Get-MethodBody $formPetCodeHost 'private bool CheckTopWindow(bool bCheck)' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($checkTopBody.Length -gt 0) 'CheckTopWindow was located'
Assert-True (
    $checkTopBody -cmatch 'rcTitleBar\.Bottom >= titleBarInfo\.rcTitleBar\.Top' -and
    $checkTopBody -cnotmatch 'rcTitleBar\.Bottom >= 0'
) 'CheckTopWindow accepts an occluder by its title bar having a shape, not by its title bar lying below screen y=0'

# Leaving the stand-down has ONE implementation (F268). RelocateToDisplay cleared the marker on its own and
# left the bubble suppressed, while the clear branch that would have un-suppressed it was gated on the very
# marker relocation had just cleared. Both exits must reach the bubble, and inside RelocateToDisplay the
# ORDER matters: un-suppress before the Play() that re-shows the pet.
$clearBody = Get-MethodBody $formPetCodeHost 'private void ClearFullscreenStandDown()' `
    @("`n        private ", "`n        internal ", "`n        public ")
$relocateBody = Get-MethodBody $formPetCodeHost 'private void RelocateToDisplay(int target)' `
    @("`n        private ", "`n        internal ", "`n        public ")
$checkFsBodyHost = Get-MethodBody $formPetCodeHost 'private void CheckFullScreen()' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($clearBody.Length -gt 0 -and $relocateBody.Length -gt 0 -and $checkFsBodyHost.Length -gt 0) (
    'the three fullscreen stand-down methods were located')
Assert-True (
    $checkFsBodyHost -cmatch 'ClearFullscreenStandDown\(\)' -and
    $clearBody -cmatch '_speech\.SetFullscreenSuppressed\(false\)' -and
    $relocateBody -cmatch '_speech\.SetFullscreenSuppressed\(false\)'
) 'both exits from the fullscreen stand-down un-suppress the speech bubble'
# Re-pointed 2026-09-30 by lane burn/host-core: Play lost its never-read `first` parameter (RA-233), so the
# respawn reads Play() now.
Assert-True (
    $relocateBody.IndexOf('SetFullscreenSuppressed(false)') -lt $relocateBody.IndexOf('Play()')
) 'RelocateToDisplay un-suppresses the bubble BEFORE the respawn that shows the pet'

# A stood-down companion DEFERS its line rather than opening a bubble over the game (found while fixing
# F278; a bubble is its own window and a new one lands above a borderless game whatever its TopMost). The
# stand-down test sits ahead of the bubble's construction AND ahead of the repeat guard -- recording the
# line as said would make its own replay a duplicate -- and the clear path is what replays it.
$sayBody = Get-MethodBody $formPetCodeHost 'internal void SayWithDwell(' `
    @("`n        internal ", "`n        private ", "`n        public ")
Assert-True ($sayBody.Length -gt 0) 'SayWithDwell was located'
# Re-pointed 2026-10-07 by lane feature/fullscreen-per-monitor (app 1.5.0): the condition moved into
# IsStoodDownForFullscreen, the one definition modules are told through ICompanionStandDown too, so the guard is
# the property and the property's body is the condition, both in this one assertion so a weakened copy of either
# fails the same label.
$standDownTest = $sayBody.IndexOf('if (IsStoodDownForFullscreen)')
$standDownPropHost = Get-MethodBody $formPetCodeHost 'internal bool IsStoodDownForFullscreen' `
    @("`n        internal ", "`n        private ", "`n        public ")
Assert-True (
    $standDownTest -ge 0 -and
    $standDownTest -lt $sayBody.IndexOf('_lastSaid') -and
    $standDownTest -lt $sayBody.IndexOf('new FormSpeech()') -and
    $standDownPropHost -cmatch 'return hwndFullscreenWindow != IntPtr\.Zero \|\| _fullscreenHidden;' -and
    $clearBody -cmatch 'ReplayDeferredSpeech\(\)'
) 'a stood-down companion defers its line before the repeat guard and before any bubble exists, and the clear path replays it'

# Every grip release inside NextStep finishes the tick as a NEW animation (F263). ReleaseWindowGrip swaps
# CurrentAnimation to the fall but renders nothing, so a release without bNewAnimation showed the old
# climbing pose for one more step at the old interval and ran the y-detectors against the fall. Counted
# as a ratio rather than listed, so a fifth site added later is held to the same rule.
$nextStepBody = Get-MethodBody $formPetCodeHost 'private void NextStep()' `
    @("`n        private ", "`n        internal ", "`n        public ")
$gripReleases = ([regex]::Matches($nextStepBody, 'ReleaseWindowGrip\(true\);')).Count
$gripRestarts = ([regex]::Matches($nextStepBody, 'ReleaseWindowGrip\(true\);\s*\}?\s*bNewAnimation = true;')).Count
Assert-True ($nextStepBody.Length -gt 0 -and $gripReleases -ge 4) (
    "NextStep was located and releases the window grip at its sites (found $gripReleases)")
Assert-True ($gripRestarts -eq $gripReleases) (
    "every grip release in NextStep is followed by bNewAnimation = true ($gripRestarts of $gripReleases)")

# A stationary pose rides a moving window (F264). The fork's `Start.X.Value != 0 &&` gate in front of
# FollowWindow sent a sitting or sleeping pet down the "covered" branch whenever its window was dragged.
Assert-True (
    $nextStepBody -cmatch 'if \(FollowWindow\(\)\)' -and
    $nextStepBody -cnotmatch 'Start\.X\.Value != 0 && FollowWindow\(\)'
) 'a stationary pose rides a moving window: FollowWindow is not gated on horizontal velocity'

# The FullscreenChanged raise lands on the UI thread whichever thread scanned (F309, F331). The getter can
# scan from a module's worker; the ORDER is what is asserted -- thread test, then Post, then the inline
# raise -- because a mutation that drops the marshalling leaves the inline raise standing and a presence
# check would still match it.
$noteScanBody = Get-MethodBody $startUpCodeHost 'internal void NoteFullscreenScan(bool[] blocked)' `
    @("`n        internal ", "`n        private ", "`n        public ")
Assert-True ($noteScanBody.Length -gt 0) 'NoteFullscreenScan was located'
$threadTest = $noteScanBody.IndexOf('Thread.CurrentThread.ManagedThreadId != uiThreadId')
$uiPost = $noteScanBody.IndexOf('uiContext.Post(')
$inlineRaise = $noteScanBody.LastIndexOf('Host.RaiseFullscreenChanged(any)')
Assert-True ($threadTest -ge 0 -and $uiPost -gt $threadTest -and $inlineRaise -gt $uiPost) (
    'a fullscreen scan on a worker thread posts its FullscreenChanged raise to the UI thread before the inline raise is reached')

# IsFullscreenActive stamps the ATTEMPT before it scans (F310), the way BlockedMonitorsForStandDown does,
# so the two entry points to the one scan share one design.
$fullscreenGetterBody = Get-MethodBody $startUpCodeHost 'internal bool IsFullscreenActive' `
    @("`n        internal ", "`n        private ", "`n        public ")
Assert-True (
    $fullscreenGetterBody.Length -gt 0 -and
    $fullscreenGetterBody.IndexOf('_fullscreenScanUtc = DateTime.UtcNow;') -ge 0 -and
    $fullscreenGetterBody.IndexOf('_fullscreenScanUtc = DateTime.UtcNow;') -lt $fullscreenGetterBody.IndexOf('FullscreenScan.BlockedMonitors(')
) 'the module-facing fullscreen getter stamps the attempt before it walks the desktop'

# The footer update stamp has ONE click handler (F373). The constructor attached one when the cached check
# offered an update and the interactive refresh attached another when its fresh answer differed, so a user two
# releases behind opened the releases page twice per click. The refresh may only RESTYLE the label; the single
# attach re-reads the cached answer at click time, which is what lets it be unconditional.
$optionsWindowCodeHost = Remove-LineComments $optionsWindowSource
$refreshStampBody = Get-MethodBody $optionsWindowCodeHost 'private static async void RefreshUpdateStampAsync(TextBlock label, string runningVersion)' `
    @("`n        private ", "`n        internal ", "`n        public ", "`n        protected ")
$openReleasesBody = Get-MethodBody $optionsWindowCodeHost 'private static void OpenReleasesPage(string runningVersion)' `
    @("`n        private ", "`n        internal ", "`n        public ", "`n        protected ")
Assert-True ($refreshStampBody.Length -gt 0 -and $openReleasesBody.Length -gt 0) 'RefreshUpdateStampAsync and OpenReleasesPage were located'
# Since F-A40 the link is a Hyperlink inside the stamp, made once per stamp in MarkAsUpdateLink and kept in its Tag: the ONE
# attach must sit inside that creation guard (create, attach, keep, in that order), nothing may attach a mouse-up handler to
# the stamp again, and the refresh attaches nothing.
$markLinkBody = Get-MethodBody $optionsWindowCodeHost 'private static void MarkAsUpdateLink(TextBlock label, string runningVersion, string text)' `
    @("`n        private ", "`n        internal ", "`n        public ", "`n        protected ")
$linkCreated = $markLinkBody.IndexOf('if (link == null)')
$linkAttached = $markLinkBody.IndexOf('link.Click += delegate { OpenReleasesPage(runningVersion); };')
$linkKept = $markLinkBody.IndexOf('label.Tag = link;')
Assert-True (
    $markLinkBody.Length -gt 0 -and
    ([regex]::Matches($optionsWindowCodeHost, 'MouseLeftButtonUp \+=')).Count -eq 0 -and
    ([regex]::Matches($optionsWindowCodeHost, 'Click \+= delegate \{ OpenReleasesPage\(')).Count -eq 1 -and
    $linkCreated -ge 0 -and $linkCreated -lt $linkAttached -and $linkAttached -lt $linkKept -and
    $refreshStampBody -cnotmatch 'Click \+=' -and
    $refreshStampBody -cnotmatch 'Process\.Start'
) 'the footer update stamp attaches exactly one click handler, and the interactive refresh only restyles it'
Assert-True (
    $openReleasesBody.IndexOf('AppUpdateCheck.OffersUpdate(runningVersion, latest)') -ge 0 -and
    $openReleasesBody.IndexOf('AppUpdateCheck.OffersUpdate(runningVersion, latest)') -lt $openReleasesBody.IndexOf('Process.Start(')
) 'the footer click re-reads the cached update answer before it opens anything'

# The window is FITTED to the work area before it is shown (F372). --wpf-options-selftest proves the pure
# InitialSize on displays this box does not have; this pins that the constructor CALLS it with the live work
# area and takes both axes from the answer, with no fixed height left standing beside it. The work area is
# the one StartupWorkArea reads for the monitor under the cursor, where an ownerless CenterScreen opens
# (RA-326, re-pointed by lane burn/host-shell): SystemParameters.WorkArea is the PRIMARY's and let a
# shorter secondary monitor open the caption off-screen, so its presence in the constructor is the old shape.
$optionsCtorBody = Get-MethodBody $optionsWindowCodeHost 'public OptionsWindow(IReadOnlyList<ShellPane> panes, string initialPaneTitle = null)' `
    @("`n        private ", "`n        internal ", "`n        public ", "`n        protected ")
Assert-True ($optionsCtorBody.Length -gt 0) 'the OptionsWindow constructor was located'
Assert-True (
    $optionsCtorBody -cmatch 'InitialSize\(PreferredSize, MinimumSize, StartupWorkArea\(\)\)' -and
    $optionsCtorBody -cnotmatch 'InitialSize\(PreferredSize, MinimumSize, SystemParameters\.WorkArea\)' -and
    $optionsCtorBody -cmatch 'Height = fitted\.Height;' -and
    $optionsCtorBody -cmatch 'Width = fitted\.Width;' -and
    $optionsCtorBody -cnotmatch 'Height = 820;'
) 'the settings window is fitted to the monitor it opens on, not the primary or a fixed 820'

# Every LocalData setter in the Preferences Save folds its durable result into ok (F369). Five diagnostic-log
# setters discarded it, so a failed save of only those fields greyed Apply out without the "could not be
# saved" dialog and handed the running logger the rolled-back values. A RATIO, so a setter added later is
# held to the same rule; the delegate is sliced from its Save = to the Actions = that follows it.
$optionsShellCodeHost = Remove-LineComments $optionsShellSource
$prefsSaveStart = $optionsShellCodeHost.IndexOf('Save = delegate(IReadOnlyDictionary<string, string> values)')
$prefsSaveEnd = $optionsShellCodeHost.IndexOf('Actions = BuildPreferencesActions(),', [Math]::Max($prefsSaveStart, 0))
Assert-True ($prefsSaveStart -ge 0 -and $prefsSaveEnd -gt $prefsSaveStart) 'the Preferences Save delegate was located'
$prefsSaveBody = $optionsShellCodeHost.Substring($prefsSaveStart, $prefsSaveEnd - $prefsSaveStart)
$prefsSetters = ([regex]::Matches($prefsSaveBody, 'data\.Set\w+\(')).Count
$prefsFolded = ([regex]::Matches($prefsSaveBody, 'ok &= data\.Set\w+\(')).Count
Assert-True ($prefsSetters -ge 18) "the Preferences Save writes through LocalData setters (found $prefsSetters)"
Assert-True ($prefsFolded -eq $prefsSetters) (
    "every LocalData setter in the Preferences Save folds its durable result into ok ($prefsFolded of $prefsSetters)")

# Reset to defaults leaves the dormant themeMode alone (F371): the page has had no theme control since the
# dropdown was dropped, so the only non-default value is a hand edit of settings.json, which the reset
# reverted silently. The audio-device reset beside it is the WITNESS that the slice still holds its setters.
$resetBodyHost = Get-MethodBody $optionsShellCodeHost 'private static string ResetToDefaultSettings()' @("`n        private ", "`n    }")
Assert-True ($resetBodyHost.Length -gt 0 -and $resetBodyHost -cmatch 'SetAudioDeviceId\(def\.AudioDeviceId\)') (
    'the reset-to-defaults body was located and still resets the audio device')
Assert-True ($resetBodyHost -cnotmatch 'SetThemeMode\(') 'reset to defaults does not touch the dormant theme mode, which the page does not show'

# The per-companion controls follow the STORE, not the click (F363), and the size row's success line is
# written only when the store took the value (F364). ORDER is what is asserted: in the sound handler the
# read-back precedes the control update; in ValueChanged the persist precedes the verdict test, which
# precedes the success-shaped line that used to overwrite persistPending's failure one statement later.
$companionsPaneCodeHost = Remove-LineComments $companionsPaneSource
$soundClickStart = $companionsPaneCodeHost.IndexOf('soundLink.Click += delegate')
$soundClickEnd = $companionsPaneCodeHost.IndexOf('line.Inlines.Add(soundLink);', [Math]::Max($soundClickStart, 0))
Assert-True ($soundClickStart -ge 0 -and $soundClickEnd -gt $soundClickStart) 'the per-companion sound toggle handler was located'
$soundClick = $companionsPaneCodeHost.Substring($soundClickStart, $soundClickEnd - $soundClickStart)
$soundReadBack = $soundClick.IndexOf('data.IsPetSoundEnabled(addId)')
$soundFollow = $soundClick.IndexOf('enabled = stored;')
$soundText = $soundClick.IndexOf('soundRun.Text = enabled')
Assert-True (
    $companionsPaneCodeHost.Contains('ReadSettings { get; set; } = () => Program.MyData;') -and
    $soundClick.Contains('LocalData data = ReadSettings();') -and $soundReadBack -ge 0 -and
    $soundFollow -gt $soundReadBack -and $soundText -gt $soundFollow -and
    $soundClick -cnotmatch 'enabled = !enabled;'
) 'the sound link reads the store back and then shows what the store holds, never the click that failed'
$sizeRowBody = Get-MethodBody $companionsPaneCodeHost 'private FrameworkElement BuildSizeRow(string addId, string displayName)' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($sizeRowBody.Length -gt 0) 'BuildSizeRow was located'
$sizePersist = $sizeRowBody.IndexOf('if (!dragging) persistPending();')
$sizeVerdict = $sizeRowBody.IndexOf('if (!storeTookIt) return;')
$sizeSuccess = $sizeRowBody.IndexOf('_status.Text = displayName + " size "')
Assert-True ($sizePersist -ge 0 -and $sizeVerdict -gt $sizePersist -and $sizeSuccess -gt $sizeVerdict) (
    'the size row announces a size only when the store took it')
Assert-True (
    $sizeRowBody -cmatch 'storeTookIt = saved && storedPercent == pendingPercent;' -and
    $sizeRowBody -cmatch 'slider\.Value = storedPercent;'
) 'a failed size write moves the thumb back to the stored size'
$monitorRowBody = Get-MethodBody $companionsPaneCodeHost 'private FrameworkElement BuildMonitorRow(string addId, string displayName)' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($monitorRowBody.Length -gt 0) 'BuildMonitorRow was located'
$monitorFailure = $monitorRowBody.IndexOf('_status.Text = UnconfirmedSetting("the screen", displayName, observed);')
$monitorRevert = $monitorRowBody.IndexOf('box.SelectedIndex = storedChoice >= 0 ? storedChoice + 1 : 0;')
Assert-True (
    $monitorFailure -ge 0 -and $monitorRevert -gt $monitorFailure -and $monitorRowBody -cmatch 'if \(syncingBox\) return;'
) 'a failed screen pin puts the combo back on the stored screen, behind a re-entrancy flag'

# The built-in card's icon is made ONCE and the resource Icon behind it is disposed (F365). LoadThumb caches
# its miss for the built-in id, so the fallback ran on every rebuild and left a live HICON per run.
$loadAppIconBody = Get-MethodBody $companionsPaneCodeHost 'private static ImageSource LoadAppIcon()' `
    @("`n        private ", "`n        internal ", "`n        public ")
$loadAppIconCachedBody = Get-MethodBody $companionsPaneCodeHost 'private static ImageSource LoadAppIconCached()' `
    @("`n        private ", "`n        internal ", "`n        public ")
$buildCardBody = Get-MethodBody $companionsPaneCodeHost 'private FrameworkElement BuildCard(CompanionRow row, Dictionary<string, int> mix)' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($loadAppIconBody.Length -gt 0 -and $loadAppIconCachedBody.Length -gt 0 -and $buildCardBody.Length -gt 0) (
    'the built-in icon path was located')
Assert-True (
    $loadAppIconBody -cmatch 'using \(System\.Drawing\.Icon icon = DesktopAICompanion\.Properties\.Resources\.icon\)' -and
    $loadAppIconBody -cnotmatch 'Resources\.icon\.ToBitmap\(\)'
) 'the app icon resource is disposed after it is converted, not left to the finalizer'
Assert-True (
    $buildCardBody -cmatch 'LoadAppIconCached\(\)' -and
    $buildCardBody -cnotmatch 'LoadAppIcon\(\)' -and
    $loadAppIconCachedBody -cmatch '_iconCache\[CompanionCatalog\.BuiltInPetId\] = icon;'
) 'the built-in card takes its icon from the cache, keyed by the built-in id, instead of re-encoding it per rebuild'

# A new module is unpacked into staging and MOVED into place once whole (F367), and every interrupted install
# or update discards its staging folder and says so (F366). ORDER in InstallModuleAsync: extraction into the
# staged folder, then the move; extraction straight into installDir asserted absent.
$modulesPaneCodeHost = Remove-LineComments $modulesPaneSource
# Re-pointed by marathon-1201 lane w2-hostmods round 4: the install flow takes the removal revision its press read; round 5:
# and whether it is a failed row's Reinstall.
$installBody = Get-MethodBody $modulesPaneCodeHost 'private async Task InstallModuleAsync(CatalogModule module, Button install, string reviewedRemoval, bool replacing)' `
    @("`n        private ", "`n        internal ", "`n        public ")
$updateBody = Get-MethodBody $modulesPaneCodeHost 'private async Task UpdateModuleAsync(CatalogModule module, string folder, Button update)' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($installBody.Length -gt 0 -and $updateBody.Length -gt 0) 'InstallModuleAsync and UpdateModuleAsync were located'
$installExtract = $installBody.LastIndexOf('ZipFile.ExtractToDirectoryAsync(zipStream, stagedHere, true, _netCts.Token)')
$installMove = $installBody.IndexOf('Directory.Move(stagedHere, installDir);')
Assert-True (
    $installExtract -ge 0 -and $installMove -gt $installExtract -and
    $installBody -cnotmatch 'ExtractToDirectoryAsync\(zipStream, installDir'
) 'a new module is unpacked into the staging folder and moved into modules/<id> whole, never extracted in place'
# Three catches each since marathon-1201 lane w2-hostmods round 3: a publication refused over an uninstall confirmed since the
# press (PendingModuleRemovals.RemovalConfirmedSinceException) discards the attempt's folder too. Six in the install flow since
# round 5: a reinstall with nothing to replace, a cancel that could not be written and a move whose cancel could not be put
# back place nothing either, and each discards the attempt's folder.
Assert-True (
    ([regex]::Matches($installBody, 'DiscardStaged\(stagedHere\);')).Count -eq 6 -and
    ([regex]::Matches($updateBody, 'DiscardStaged\(stagedHere\);')).Count -eq 3 -and
    $updateBody -cmatch '"Stopped updating "' -and
    $installBody -cmatch '"Stopped installing "'
) 'a cancelled or failed install or update discards its staging folder in both catches and says so'
$fetchPetBody = Get-MethodBody $companionsPaneCodeHost 'private async Task FetchPetAsync(CatalogCompanion pet, Button trigger, bool isUpdate)' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($fetchPetBody.Length -gt 0) 'FetchPetAsync was located'
Assert-True (
    $fetchPetBody -cmatch '"Stopped " \+ \(isUpdate \? "updating " : "downloading "\)' -and
    $fetchPetBody -cnotmatch 'catch \(OperationCanceledException\) \{ \}'
) 'a cancelled companion download says so instead of leaving the status line to the check that cancelled it'

# The responder chains RECORD a throwing responder and treat it as declined (F328), the speech chain walks a
# SNAPSHOT (F332), and a target-less bubble re-shown from a worker is posted to the UI thread (F333). None of
# the three is reachable headless -- Program.MyData is null, so SpeechEnabled is false and the speech chain
# never runs -- so the ARGUMENT and the ORDER are asserted: the catch logs under the responder's module id and
# the bare Safe() wrapper is gone; ToArray() is what the foreach walks; the Post branch precedes the
# targeted-only InvokeRequired one and decides by thread id, not by context instance.
$petHostCodeHost = Remove-LineComments $petHostSource
$raiseChainBody = Get-MethodBody $petHostCodeHost 'private bool RaiseChain(List<Responder> chain, FormCompanion subject, string only, bool shuffle)' `
    @("`n        private ", "`n        internal ", "`n        public ")
# The three-argument overload is the implementation since RA-275 (lane burn/host-shell); the two-argument
# form forwards to it, so slicing from that signature would stop at the next member and see no chain.
$raiseSpeechBody = Get-MethodBody $petHostCodeHost 'internal bool RaiseSpeechRequest(FormCompanion target, string text, SpeechStyle style)' `
    @("`n        private ", "`n        internal ", "`n        public ")
$showBubbleBody = Get-MethodBody $petHostCodeHost 'internal void Show(double seconds)' `
    @("`n            private ", "`n            internal ", "`n            public ", "`n        }")
Assert-True ($raiseChainBody.Length -gt 0 -and $raiseSpeechBody.Length -gt 0 -and $showBubbleBody.Length -gt 0) (
    'RaiseChain, RaiseSpeechRequest and PendingBubble.Show were located')
Assert-True (
    $raiseChainBody -cmatch 'catch \(Exception ex\)' -and
    $raiseChainBody -cmatch 'Log\(r\.ModuleId, "responder threw and was treated as declined' -and
    $raiseChainBody -cnotmatch 'Safe\(' -and
    $raiseSpeechBody -cmatch 'Log\(r\.ModuleId, "speech responder threw and was treated as declined' -and
    $raiseSpeechBody -cnotmatch 'Safe\('
) 'a responder that throws is logged under its module id and treated as declined, in every chain'
Assert-True (
    $raiseSpeechBody -cmatch 'foreach \(SpeechResponder r in _speechResponders\.ToArray\(\)\)'
) 'the speech chain walks a snapshot, so a responder disposing itself in-callback cannot break the walk'
$bubblePost = $showBubbleBody.IndexOf('_host._ui.Post(')
$bubbleInvoke = $showBubbleBody.IndexOf('_target.InvokeRequired')
Assert-True (
    $bubblePost -ge 0 -and $bubbleInvoke -gt $bubblePost -and
    $showBubbleBody -cmatch 'Thread\.CurrentThread\.ManagedThreadId != _host\._uiThreadId'
) 'a bubble re-shown from a worker thread is posted to the UI thread before the targeted-only marshal is consulted'

# CompanionHost keeps no catalog copy of its own (F334): both catalog verbs read RemoteCatalogClient's shared
# copy, the one the panes read and "Check ... online" invalidates. The host's private copy had no TTL, so a pack
# re-published mid-session failed its hash check until the module re-browsed; its volatile publish (F335) went
# with it, and this invariant replaces that one.
$catalogBindings = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Plugins\CompanionHost.CatalogActions.cs') -Raw)
$catalogMemberEnds = @("`n        public ", "`n        private ", "`n        internal ")
$clickDispatch = Get-MethodBody $catalogBindings 'internal CatalogClick CatalogClickFor(' $catalogMemberEnds
# The comparison must participate in the early refusal before a click can be constructed.
Assert-True (
    $clickDispatch -cmatch 'CatalogBinding binding;\s*if \([^;{}]+\|\|\s*!SameCatalogOwner\(binding\.Owner, ModuleOwningPane\(pane\)\)\s*\|\|[^;{}]+\)\s*return null;' -and
    $clickDispatch.IndexOf('return null;') -lt $clickDispatch.IndexOf('return new CatalogClick(')
) 'catalog click dispatch refuses a missing or mismatched owner before granting a click'

$catalogActionRow = Get-MethodBody $optionsWindowCodeHost 'private FrameworkElement BuildActionRow(' $catalogMemberEnds
Assert-True (
    $catalogActionRow.Contains('bool boundCatalogAction = _catalogHost?.IsBoundCatalogAction(action) == true;') -and
    $catalogActionRow -cmatch 'btn\.Click \+= async delegate\s*\{\s*if \(boundCatalogAction && lifetime\.IsCancellationRequested\) return;\s*if \(!btn\.IsEnabled\) return;'
) 'only a bound catalog action consults the view lifetime at the start of a click'

Assert-True (
    $catalogBindings -cmatch '_readCatalog = RemoteCatalogClient\.FetchSharedAsync;' -and
    $petHostCodeHost -cmatch 'FetchCatalogItemsAsync\(string kind\)\s*\{\s*CatalogListing listing = await FetchCatalogListingAsync\(kind\)' -and
    ([regex]::Matches($petHostCodeHost, 'await _readCatalog\(proxySignIn, token\)')).Count -eq 2 -and
    $petHostCodeHost -cnotmatch '_catalogCache|RemoteCatalogClient\s*\.FetchAsync\('
) "both catalog verbs read RemoteCatalogClient's shared copy and the host keeps no catalog cache of its own"

# The foreground process name comes from the snapshot entry that IS the foreground window (F329), and the
# old third GetForegroundWindow read is the FALLBACK, not the answer: ORDER of the capture and the use.
$captureBody = Get-MethodBody $petHostCodeHost 'public ScreenContext CaptureScreenContext(ICompanion pet)' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($captureBody.Length -gt 0) 'CaptureScreenContext was located'
$foregroundCapture = $captureBody.IndexOf('foregroundProcess = w.ProcessName;')
$foregroundUse = $captureBody.IndexOf('ProcessName = !string.IsNullOrEmpty(foregroundProcess) ? foregroundProcess : ActiveWindow.ProcessName(),')
Assert-True (
    $foregroundCapture -ge 0 -and $foregroundUse -gt $foregroundCapture -and
    $captureBody -cnotmatch 'ProcessName = ActiveWindow\.ProcessName\(\),'
) 'the screen context names the foreground process from the window snapshot, falling back to a fresh read only when no entry is flagged'

# --aibrain-selftest switches the brain OFF again before the engine leg (F327). Enabling it for the
# declined-drop check reconfigures the session in the background (up to a 20 s server-start deadline, with
# AutoStartServer on by default) while the engine probe promises no live LLM and swaps the process-global log
# sink. The row's Label is static, so the same press is the off switch: TWO presses, the second before the probe.
# What this pins is the ORDER of the two presses. The protection itself is a TIMING argument (RA-274): the second
# Reconfigure cancels the first well before the first reaches its server start in every run so far, and no
# source-text check can prove the race cannot be lost on a slow box.
$aiBrainSelfTestCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'src\dotNet\Plugins\AiBrainModuleSelfTest.cs') -Raw)
$aiRunBody = Get-MethodBody $aiBrainSelfTestCode 'public static bool Run()' @("`n        private ", "`n        internal ", "`n        public ")
$firstEnablePress = $aiRunBody.IndexOf('host.ClickTray("Enable AI")')
$secondEnablePress = -1
if ($firstEnablePress -ge 0) { $secondEnablePress = $aiRunBody.IndexOf('host.ClickTray("Enable AI")', $firstEnablePress + 1) }
$engineLeg = $aiRunBody.IndexOf('AiEngineProbe')
Assert-True ($aiRunBody.Length -gt 0 -and $firstEnablePress -ge 0 -and $engineLeg -gt 0) (
    'the AiBrain self-test Run body, its Enable press and its engine leg were located')
Assert-True ($secondEnablePress -gt $firstEnablePress -and $secondEnablePress -lt $engineLeg) (
    'the AiBrain self-test presses Enable a second time, switching the brain OFF, before the engine leg runs')

# The convention runner names the loader's reason when it refuses a module (F341), and the commonest reason
# for an out-of-tree module -- this host's null GetStorage/GetSettings, which the shipped host never returns
# -- is named beside it. ORDER: the reasons follow the acceptance check they explain.
$conventionCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'src\dotNet\Plugins\ModuleConventionSelfTest.cs') -Raw)
$conventionRun = Get-MethodBody $conventionCode 'public static bool Run(string moduleId)' @("`n        private ", "`n        internal ", "`n        public ")
$acceptedAt = $conventionRun.IndexOf('"the real loader accepted the module"')
$reasonsAt = $conventionRun.IndexOf('foreach (ModuleLoadFailure f in loader.Failures)')
Assert-True ($conventionRun.Length -gt 0 -and $acceptedAt -ge 0) 'the convention runner and its loader-acceptance check were located'
Assert-True ($reasonsAt -gt $acceptedAt -and $conventionRun -cmatch 'returns null from GetStorage/GetSettings') (
    "a module the convention host refused is reported with the loader's reason, and the null-storage cause is named")

# The loader is fail-closed on a partial type load (F342, register): a module any of whose types fails to load
# is refused whole, so the ReflectionTypeLoadException catch the finder carried was unreachable and is gone.
Assert-True (
    $conventionCode -cmatch 'Type\[\] types = assembly\.GetTypes\(\);' -and
    $conventionCode -cnotmatch 'catch \(ReflectionTypeLoadException'
) 'the self-test finder takes the whole type list the loader already accepted, with no partial-load catch of its own'

# Factory reset wipes the module staging folder too (F353): a staged or half-swapped update beside modules\
# survived both "Clear all settings and modules" and an MSI uninstall, which removes INSTALLFOLDER only when empty.
$factoryResetCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\FactoryReset.cs') -Raw)
$factoryRunBody = Get-MethodBody $factoryResetCode 'internal static int Run()' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True (
    $factoryRunBody.Length -gt 0 -and
    $factoryRunBody -cmatch 'Wipe\(stagingRoot, "staged module updates", log\)' -and
    $factoryRunBody -cmatch 'PendingModuleUpdates\.DefaultStagingRoot'
) 'factory reset wipes the module staging folder beside modules\, at the path the update machinery uses'

# A removal that could not finish is handed to the loader (F352): the ids ProcessPending reports back are what
# LoadFrom is told to skip, so this launch does not lock again the folder the next launch must delete.
# Re-pointed by marathon-1201 lane w2-hostmods (N-audit-1201-F-C29): the removals run inside ApplyPendingModuleChanges,
# after the wait for the process this launch replaces, with the shipped steps; --module-host-selftest asserts that
# method's order and that PendingModuleSteps.Live is the real wait, removals and swaps. Here: the constructor takes
# the shipped steps and hands the removals' answer to LoadFrom.
Assert-True (
    $startUpCodeHost -cmatch 'IReadOnlyList<string> stillRemoving = ApplyPendingModuleChanges\(' -and
    $startUpCodeHost -cmatch 'ApplyPendingModuleChanges\([^;]*PendingModuleSteps\.Live\(\)\);' -and
    $startUpCodeHost -cmatch 'ProcessRemovals = DesktopAICompanion\.Plugins\.PendingModuleRemovals\.ProcessPending,' -and
    $startUpCodeHost -cmatch 'moduleHost\.LoadFrom\(modulesDir, Host, [^;]*, stillRemoving\);'
) 'the launch hands the loader the removals that could not finish, so it skips rather than re-locks them'

# A kill mid-RELOAD does not persist the shrinking transient mix (F308): ReloadPetType closes N pets and
# respawns N, then persists once, so the CONDITION on the KillSheep persist is what is asserted, not the
# presence of PersistMix, which the reverted code also calls.
$killSheepBody = Get-MethodBody $startUpCodeHost 'public bool KillSheep(FormCompanion sheep)' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($killSheepBody.Length -gt 0) 'KillSheep was located'
Assert-True (
    $killSheepBody -cmatch 'if \(bSheepRemoved && !wasTransient && !reloadInProgress\) PersistMix\(\);' -and
    $killSheepBody -cnotmatch 'if \(bSheepRemoved && !wasTransient\) PersistMix\(\);'
) 'a pet closed by a reload does not persist the mix; the reload persists once at its end'

# Nothing spawns, restages or persists behind the exit (F312). KillSheeps sets the flag FIRST -- before the
# tray icon is disposed -- and closes the modal settings window; each entry point declines on it. The tray
# icon's SetIcon is a no-op once disposed, so a restage that raced the exit can no longer throw from inside
# its caller's catch and abandon the pending Application.Exit.
$killSheepsBody = Get-MethodBody $startUpCodeHost 'public void KillSheeps()' @("`n        private ", "`n        internal ", "`n        public ")
$loadNewBody = Get-MethodBody $startUpCodeHost 'public bool LoadNewXMLFromString(string strXml, bool fromPack)' @("`n        private ", "`n        internal ", "`n        public ")
$addCoreBody = Get-MethodBody $startUpCodeHost 'private FormCompanion AddSheepCore(Xml petXml, Animations petAnimations, CompanionTypeRegistry.Entry entry)' @("`n        private ", "`n        internal ", "`n        public ")
$persistMixBody = Get-MethodBody $startUpCodeHost 'private void PersistMix()' @("`n        private ", "`n        internal ", "`n        public ")
$reloadTypeBody = Get-MethodBody $startUpCodeHost 'internal CompanionReloadOutcome ReloadPetType(string id, out int reloaded, out string error)' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True (
    $killSheepsBody.Length -gt 0 -and $loadNewBody.Length -gt 0 -and $addCoreBody.Length -gt 0 -and
    $persistMixBody.Length -gt 0 -and $reloadTypeBody.Length -gt 0
) 'KillSheeps, LoadNewXMLFromString, AddSheepCore, PersistMix and ReloadPetType were located'
$flagSet = $killSheepsBody.IndexOf('shuttingDown = true;')
$iconDisposed = $killSheepsBody.IndexOf('pi.Dispose();')
Assert-True (
    $flagSet -ge 0 -and $iconDisposed -gt $flagSet -and $killSheepsBody -cmatch 'OptionsShell\.CloseOpenWindow\(\)'
) 'KillSheeps raises the shutting-down flag before it disposes the tray icon, and closes the settings window'
# Re-pointed 2026-10-01 by lane burn/host-core: ReloadPetType's guard is the combined first line
# `if (disposed || shuttingDown)` (RA-264), ahead of the staging, which is stronger than the order this pinned.
Assert-True (
    $loadNewBody -cmatch 'if \(disposed \|\| shuttingDown\) return false;' -and
    $addCoreBody.IndexOf('if (shuttingDown)') -ge 0 -and
    $addCoreBody.IndexOf('if (shuttingDown)') -lt $addCoreBody.IndexOf('iSheeps >= MAX_SHEEPS') -and
    $persistMixBody -cmatch 'if \(disposed \|\| shuttingDown\) return;' -and
    $reloadTypeBody.IndexOf('if (disposed || shuttingDown)') -ge 0 -and
    $reloadTypeBody.IndexOf('if (disposed || shuttingDown)') -lt $reloadTypeBody.IndexOf('TryStageRuntime(')
) 'every spawn, restage and persist entry point declines while the app is shutting down'
$processIconCodeHost = Remove-LineComments $processIconSource
$setIconBody = Get-MethodBody $processIconCodeHost 'public void SetIcon(System.IO.MemoryStream icon, string petName, string aboutAuthor, string aboutTitle, string aboutVersion, string aboutInfo)' `
    @("`n        private ", "`n        internal ", "`n        public ", "`n            /// ")
Assert-True (
    $setIconBody.Length -gt 0 -and
    $setIconBody.IndexOf('if (ni == null) return;') -ge 0 -and
    $setIconBody.IndexOf('if (ni == null) return;') -lt $setIconBody.IndexOf('bool success = true;')
) 'SetIcon is a no-op once the tray icon is disposed, before it touches anything'

# The built-in that runs after a rejected configured pet is keyed as the built-in (F305), and the rejected
# XML is left in settings rather than re-persisted under the built-in's key. ORDER: the rekey precedes the
# PetTypeId assignment, and the persist is conditional on not having fallen back.
# Re-pointed 2026-10-14 by lane feature/stale-pet-xml: the persist also writes the xml's source marker
# (ActiveCompanionSource) and is skipped when the copy already in settings is what runs (persistCandidate); since
# the lane's fix round it goes through ActiveCompanionSource.Commit, handed the store's SetXml and the data folder.
$startUpCtorBody = Get-MethodBody $startUpCodeHost 'public StartUp(ProcessIcon processIcon)' @("`n        private ", "`n        internal ", "`n        public ")
$startupSelection = Get-MethodBody $startUpCodeHost 'internal static void LoadActivePet(' @("`n        private ", "`n        internal ", "`n        public ")
$assignTrayIcon = Get-MethodBody $processIconCodeHost 'internal void AssignTrayIcon(Action assign)' @("`n        private ", "`n        internal ", "`n        public ")
$applyTrayIcon = Get-MethodBody $startUpCodeHost 'private void ApplyTrayIcon(Xml source)' @("`n        private ", "`n        internal ", "`n        public ")
$requestBalloon = Get-MethodBody $processIconCodeHost 'private void RequestBalloon(' @("`n        private ", "`n        internal ", "`n        public ")
$trayConstructor = Get-MethodBody $processIconCodeHost 'public ProcessIcon()' @("`n        private ", "`n        internal ", "`n        public ")
$nativeBalloon = Get-MethodBody $processIconCodeHost 'private bool SendNativeBalloon(' @("`n        private ", "`n        internal ", "`n        public ")
# Startup can request a balloon before or after selecting the icon. Both icon-assignment paths flush it after the ADD.
$startupSelectionWired = $startUpCtorBody -cmatch 'LoadActivePet\(\s*pi\.ShowStartupBalloon,' -and
    $startUpCtorBody -cmatch 'ApplyTrayIcon\(xml\);' -and
    $applyTrayIcon -cmatch 'source\.bitmapIcon == null\)\s*\{\s*pi\.EnsureDefaultIcon\(\);\s*return;' -and
    [regex]::Matches($setIconBody, 'AssignTrayIcon\(\(\) => ni\.Icon = replacement\);').Count -eq 2 -and
    $trayConstructor -cmatch 'sendBalloon = SendNativeBalloon;' -and
    $nativeBalloon -cmatch 'ni\.ShowBalloonTip\(10000\);\s*return true;' -and
    $requestBalloon -cmatch 'if \(availability == BalloonAvailability\.WaitingForIcon\)\s*\{\s*pendingBalloon = Submit;\s*pendingStartup = startup;\s*return;' -and
    $assignTrayIcon -cmatch 'assign\(\);\s*FlushPendingBalloon\(\);'
Assert-True ($startupSelectionWired -and $startupSelection.Length -gt 0) 'startup routes a fallback notice through the tray and flushes it after icon assignment'
# The headless tray fixture supplies its own availability delegate. Check the classifier the real constructor selects.
# Mask comments and literals in these two C# member lookups. A previous implementation in a block comment
# can have the same signature as the live member, and a delimiter inside a quoted string is ordinary text.
# Keep the literal forms used by CSHARP_LITERALS_AND_COMMENTS in run_codex_tolerant_note_mutations.py.
$trayNonCode = '(?s:(?<quotes>"{3,})(?!").*?\k<quotes>)|@\$?"(?:""|[^"])*"|"(?:\\[^\r\n]|[^"\\\r\n])*"|''(?:\\[^\r\n]|[^''\\\r\n])*''|//[^\r\n]*|(?s:/\*.*?(?:\*/|\z))'
$trayAvailabilityCode = [regex]::Replace($processIconSource, $trayNonCode, {
    param($match)
    [regex]::Replace($match.Value, '[^\r\n]+', ' ')
})
$trayAvailabilityStops = @("`n        private ", "`n        internal ", "`n        public ")
$trayAvailabilityCtor = Get-MethodBody $trayAvailabilityCode 'public ProcessIcon()' $trayAvailabilityStops
$trayAvailability = Get-MethodBody $trayAvailabilityCode 'private BalloonAvailability GetBalloonAvailability()' $trayAvailabilityStops
# Get-MethodBody selects the first signature. Count member declarations regardless of their modifiers,
# and reject conditional branches that could select different code at compile time.
$trayMembersUnique = [regex]::Matches($trayAvailabilityCode, '\bProcessIcon\s*\(\s*\)\s*(?:\{|:)').Count -eq 1 -and
    [regex]::Matches($trayAvailabilityCode, '\bGetBalloonAvailability\s*\(\s*\)\s*(?:\{|=>)').Count -eq 1 -and
    $trayAvailabilityCode -cnotmatch '(?m)^[^\S\r\n]*#[^\S\r\n]*(?:if|elif|else)\b'
# The default constructor selects the classifier. Only it and the injected constructor assign the field.
$trayUsesAvailability = $trayAvailabilityCtor -cmatch '\Apublic ProcessIcon\(\)\s*\{\s*ni = new NotifyIcon\(\);\s*balloonAvailability = GetBalloonAvailability;' -and
    [regex]::Matches($trayAvailabilityCtor, '\bballoonAvailability\s*=(?!=)').Count -eq 1 -and
    $trayAvailabilityCode -cmatch '\bprivate\s+readonly\s+Func\s*<\s*BalloonAvailability\s*>\s+balloonAvailability\s*;' -and
    [regex]::Matches($trayAvailabilityCode, '\bballoonAvailability\s*=(?!=)').Count -eq 2
$trayAvailabilityBody = '\Aprivate BalloonAvailability GetBalloonAvailability\(\)\s*\{\s*' +
    'if \(ni == null \|\| !ni\.Visible\) return BalloonAvailability\.Hidden;\s*' +
    'return ni\.Icon != null && TrayIconPresence\.TryIsPresent\(ni\) != false\s*' +
    '\? BalloonAvailability\.Ready : BalloonAvailability\.WaitingForIcon;\s*\}\s*\z'
Assert-True ($trayMembersUnique -and $trayUsesAvailability -and $trayAvailability -cmatch $trayAvailabilityBody) 'the production tray reports balloons ready only for a visible assigned icon whose shell presence is not false'
$rekey = $startupSelection.IndexOf('activeId = CompanionCatalog.BuiltInPetId;')
$keyed = $startupSelection.IndexOf('animations.PetTypeId = activeId;')
Assert-True (
    $rekey -ge 0 -and $keyed -gt $rekey -and
    $startupSelection -cmatch 'if \(!fellBackToBuiltIn && persistCandidate\)\s*\{\s*string persistWarning;\s*persisted = ActiveCompanionSource\.Commit\(choice, activeId, Program\.MyData\.SetXml,'
) 'a rejected configured pet leaves the built-in keyed as the built-in and the rejected XML unpersisted'

# The preview registry entry goes on the THROW path too (F307), not only on the null return.
$spawnPreviewBody = Get-MethodBody $startUpCodeHost 'internal FormCompanion SpawnPreviewPet(string animationsXml, out string error)' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($spawnPreviewBody.Length -gt 0) 'SpawnPreviewPet was located'
Assert-True (
    $spawnPreviewBody -cmatch 'catch \{ registry\.DropIfUnused\(entry\); throw; \}'
) 'a preview spawn that throws drops its registry entry on the way out'

# The tray handlers never dereference a Program.Mainthread that is not there yet (F282), and Exit is never a
# silent no-op.
$mouseClickBody = Get-MethodBody $processIconCodeHost 'void Ni_MouseClick(object sender, MouseEventArgs e)' @("`n        void ", "`n        private ", "`n        internal ", "`n        public ", "`n            /// ")
$mouseDoubleBody = Get-MethodBody $processIconCodeHost 'void Ni_MouseDoubleClick(object sender, MouseEventArgs e)' @("`n        void ", "`n        private ", "`n        internal ", "`n        public ", "`n        /// ")
$contextMenusCodeHost = Remove-LineComments $contextMenusSource
$exitClickBody = Get-MethodBody $contextMenusCodeHost 'void Exit_Click(object sender, EventArgs e)' @("`n        void ", "`n        private ", "`n        internal ", "`n        public ")
Assert-True ($mouseClickBody.Length -gt 0 -and $mouseDoubleBody.Length -gt 0 -and $exitClickBody.Length -gt 0) (
    'the tray click, double-click and Exit handlers were located')
Assert-True (
    $mouseClickBody -cmatch 'if \(main == null\) return;' -and $mouseClickBody -cnotmatch 'Program\.Mainthread\.TopMostSheeps' -and
    $mouseDoubleBody -cmatch 'if \(main == null\) return;' -and $mouseDoubleBody -cnotmatch 'Program\.Mainthread\.AddSheep' -and
    $contextMenusCodeHost -cnotmatch 'Program\.Mainthread\.SayAll\('
) 'the tray click, double-click and Test Speech handlers guard the main thread before using it'
Assert-True (
    $exitClickBody -cmatch 'else Application\.Exit\(\);' -and $exitClickBody -cnotmatch 'Program\.Mainthread\.KillSheeps\(\);'
) 'Exit quits outright when there is no StartUp to close the pets, never a silent no-op'

# One catalog.json per launch window (F286): the three due checks share the bytes, the app-version check
# parses only its block from them, and a pane's "check now" refills the shared copy it drops.
$remoteCatalogCodeHost = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\RemoteCatalog.cs') -Raw)
$appVersionBody = Get-MethodBody $remoteCatalogCodeHost 'public static async Task<string> FetchAppVersionAsync(CancellationToken cancellationToken)' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($appVersionBody.Length -gt 0) 'FetchAppVersionAsync was located'
Assert-True (
    $appVersionBody -cmatch 'FetchSharedBytesAsync\(false, cancellationToken\)' -and
    $appVersionBody -cnotmatch 'SecureDownload\.DownloadBytesAsync\(' -and
    $appVersionBody -cmatch 'ParseAppVersion\('
) 'the app-version check reads the shared catalog bytes and still parses only its own block'
$petCheckBody = Get-MethodBody $startUpCodeHost 'private async System.Threading.Tasks.Task RunPetUpdateCheckAsync()' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True (
    $petCheckBody.Length -gt 0 -and
    $petCheckBody -cmatch 'RemoteCatalogClient\s*\.FetchSharedAsync\(' -and
    $startUpCodeHost -cnotmatch 'RemoteCatalogClient\s*\.FetchAsync\('
) 'the launch checks read the shared catalog copy, never a private download'
$companionsCheckBody = Get-MethodBody $companionsPaneCodeHost 'private async void CheckButton_Click(object sender, RoutedEventArgs e)' @("`n        private ", "`n        internal ", "`n        public ")
$modulesCheckBody = Get-MethodBody $modulesPaneCodeHost 'private async void CheckButton_Click(object sender, RoutedEventArgs e)' @("`n        private ", "`n        internal ", "`n        public ")
# The Modules pane's check-now goes through its seam since feature/catalog-insight (the problem panel's Try again is
# pressed by --wpf-options-selftest with no network), so its half is the seam call plus the shipped wiring behind it.
$modulesLiveSeams = Get-MethodBody $modulesPaneCodeHost 'internal static ModulesPaneSeams Live()' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True (
    $companionsCheckBody.Length -gt 0 -and $modulesCheckBody.Length -gt 0 -and $modulesLiveSeams.Length -gt 0 -and
    $companionsCheckBody -cmatch 'RemoteCatalogClient\.RefreshSharedAsync\(' -and $companionsCheckBody -cnotmatch 'InvalidateShared\(\)' -and
    $modulesCheckBody -cmatch '_lastCatalog = await _seams\.RefreshCatalog\(_netCts\.Token\);' -and $modulesCheckBody -cnotmatch 'InvalidateShared\(\)' -and
    $modulesLiveSeams -cmatch 'RefreshCatalog = delegate \(CancellationToken token\)\s*\{\s*return RemoteCatalogClient\.RefreshSharedAsync\(proxySignIn: (?:true|false), cancellationToken: token\);\s*\},' -and
    $modulesLiveSeams -cnotmatch 'InvalidateShared\(\)'
) "both panes' check-now buttons refill the shared catalog copy rather than dropping it for the next pane to fetch again"
# The Companions Check reads Available membership when it paints, AFTER its awaited staleness diff (reconciled at the
# merge, marathon-1201 reconcile-next2): that await yields the dispatcher, and an unfinished card's Cancel or a download
# clicked meanwhile changes which ids are local, so a membership read before it repainted the grid those clicks had just
# corrected. The ORDER in the method, since no headless test reaches its fetch or its IsLoaded guards. Round 2 (lead
# decision 3 on Codex F's cold review of 4e81ed86): bound to the scan's COMPLETION, not its scheduling. The one DiffStale
# is started and awaited in ONE statement (a scan started, stored and awaited later passed the first form of this check
# while DiffNew ran in between), that statement ENDS before the one DiffNew read, and the paint follows the read. What
# it cannot see: membership read some other way than DiffNew (a helper that snapshots the local ids), or DiffNew reached
# through another method called before the await.
# N-companions-check-read-paint-await-01 (lane setpane-1207): "the paint follows the read" accepted anything between them,
# an `await Task.Delay(1000);` included, and that await yields the dispatcher exactly as the scan's did. The paint must now
# be the STATEMENT RIGHT AFTER the read, only whitespace between, and the one paint in the handler. Adjacency rather than
# "no await token", because a pumped wait (.Wait(), Dispatcher.Invoke, DoEvents) yields the dispatcher too. Folded into
# this assertion, not a new one, so the documented invariant count does not move on a lane branch; the last number in the
# label (adjacent read-then-paint matches, then paints in the handler) says which clause failed.
$checkScan = [regex]::Matches($companionsCheckBody, 'List<StalePet>\s+stalePets\s*=\s*await\s+Task\s*\.Run\(\s*delegate\s*\{\s*return\s+DiffStale\(fetched\);\s*\}\s*,\s*_netCts\.Token\s*\)\s*\.ConfigureAwait\(true\)\s*;')
$checkScanEnd = -1
if ($checkScan.Count -eq 1) { $checkScanEnd = $checkScan[0].Index + $checkScan[0].Length }
$checkRead = $companionsCheckBody.IndexOf('List<CatalogCompanion> newPets = DiffNew();')
$checkPaint = $companionsCheckBody.IndexOf('RenderAvailable(newPets);')
$checkReadPaint = [regex]::Matches($companionsCheckBody, 'List<CatalogCompanion> newPets = DiffNew\(\);\s*RenderAvailable\(newPets\);').Count
$checkPaints = [regex]::Matches($companionsCheckBody, 'RenderAvailable\(').Count
Assert-True (
    $checkScan.Count -eq 1 -and $checkScanEnd -gt 0 -and
    [regex]::Matches($companionsCheckBody, 'DiffStale\(').Count -eq 1 -and [regex]::Matches($companionsCheckBody, 'DiffNew\(').Count -eq 1 -and
    $checkRead -gt $checkScanEnd -and $checkPaint -gt $checkRead -and $checkReadPaint -eq 1 -and $checkPaints -eq 1
) "the Companions Check reads Available membership only after its staleness diff has been awaited, when it paints, and paints it as the next statement with nothing awaited between ($($checkScan.Count), $checkScanEnd, $checkRead, $checkPaint, read-then-paint $checkReadPaint, paints $checkPaints)"

# Every writer of a pet file invalidates the per-id caches through the one call (F249, F336): Companion
# Studio's install and uninstall through the host, and the pane's uninstall, beside the download that
# already did. The install also swaps the on-screen copies onto the new definition.
$installTypeBody = Get-MethodBody $petHostCodeHost 'public bool InstallType(string typeId, string animationsXml, out string error)' @("`n        private ", "`n        internal ", "`n        public ")
$uninstallTypeBody = Get-MethodBody $petHostCodeHost 'public bool UninstallType(string typeId, out string error)' @("`n        private ", "`n        internal ", "`n        public ")
$uninstallPetBody = Get-MethodBody $companionsPaneCodeHost 'private void UninstallPet(string id, string name)' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($installTypeBody.Length -gt 0 -and $uninstallTypeBody.Length -gt 0 -and $uninstallPetBody.Length -gt 0) (
    'InstallType, UninstallType and UninstallPet were located')
Assert-True (
    $installTypeBody -cmatch 'CompanionCatalog\.Forget\(typeId\)' -and
    $installTypeBody -cmatch '_startUp\.ReloadPetType\(typeId' -and
    $uninstallTypeBody -cmatch 'CompanionCatalog\.Forget\(typeId\)'
) 'a Companion Studio install forgets the cached name and reloads the on-screen copies, and its uninstall forgets too'
# Editor Install goes through the inspected install route. A partial replacement can invalidate the
# cache, but only a successful install can refresh the live pets. Since Codex F's review of 4bbf4a66 the
# route's decisions live in InstallInspectedBytes (the self-test's seam), which forgets the cached name
# whenever the draft was written, a later failure included, and reloads only after success.
$editorInstallBody = Get-MethodBody $petHostCodeHost 'public bool InstallInspectedType(string typeId, string animationsXml, string expectedSha256, out string keptFile, out string error)' @("`n        private ", "`n        internal ", "`n        public ")
$editorInstallFlow = $editorInstallBody -replace '\s+', ' '
$editorInstallFinish = 'byte[] bytes = TypeBytes(typeId, animationsXml, out error); if (bytes == null) return false; ' +
    'return InstallInspectedBytes(AppPaths.BundledPetsDirectory, AppPaths.LibraryPetsDirectory, typeId, bytes, expectedSha256, ' +
    'id => { if (_startUp == null) return; int reloaded; string reloadError; ' +
    'try { _startUp.ReloadPetType(id, out reloaded, out reloadError); } catch { } }, out keptFile, out error);'
$inspectedBytesBody = Get-MethodBody $petHostCodeHost 'internal static bool InstallInspectedBytes(' @("`n        private ", "`n        internal ", "`n        public ")
$inspectedBytesFlow = $inspectedBytesBody -replace '\s+', ' '
$inspectedBytesFinish = 'if (installed || draftWritten || keptFile != null) CompanionCatalog.Forget(typeId); ' +
    'if (!installed) return false; if (reload != null) reload(typeId); return true;'
Assert-True ($editorInstallFlow.Contains($editorInstallFinish) -and
    ([regex]::Matches($editorInstallFlow, '\bReloadPetType\s*\(')).Count -eq 1 -and
    $inspectedBytesFlow.Contains('out current, out keptFile, out draftWritten, out error, testHooks);') -and
    $inspectedBytesFlow.Contains($inspectedBytesFinish) -and
    ([regex]::Matches($inspectedBytesFlow, '\breload\s*\(')).Count -eq 1) (
    'Studio editor reloads on-screen copies only after the inspected install succeeds')
Assert-True (
    # Re-pointed in marathon-1201's tick round three: the folder goes through the one locked plain-folder delete.
    # Re-pointed in round four: the pane hands RemoveFromScreen to that delete.
    $uninstallPetBody.IndexOf('CompanionManagerBridge.DeletePlainFolder(id, library, RemoveFromScreen, confirmed.Identity)') -ge 0 -and
    $uninstallPetBody.IndexOf('CompanionCatalog.Forget(id)') -gt $uninstallPetBody.IndexOf('CompanionManagerBridge.DeletePlainFolder(id, library, RemoveFromScreen, confirmed.Identity)') -and
    $companionsPaneCodeHost -cmatch 'CompanionCatalog\.Forgotten \+= ForgetStats;'
) "the pane's uninstall forgets the deleted pet's caches, and the pane's own caches follow the catalog's Forget"

# The Preferences Apply and the reset are ONE durable write each (F361): the setters run inside a batch and
# the batch's Commit is the write whose result reaches the user; what reads the store back runs after it.
$prefsSaveBatch = $prefsSaveBody.IndexOf('using (LocalData.Batch batch = data.BeginBatch(reapplyUnchanged: false))')
$prefsFirstSet = $prefsSaveBody.IndexOf('data.Set')
$prefsCommit = $prefsSaveBody.IndexOf('ok &= batch.Commit();')
$prefsConfigure = $prefsSaveBody.IndexOf('DiagnosticLog.Configure(')
Assert-True (
    $prefsSaveBatch -ge 0 -and $prefsFirstSet -gt $prefsSaveBatch -and $prefsCommit -gt $prefsFirstSet -and
    $prefsCommit -gt $prefsSaveBody.LastIndexOf('data.Set') -and $prefsConfigure -gt $prefsCommit
) 'the Preferences Apply opens a batch before its first setter, commits it once after the last, and configures the logger from the committed store'
Assert-True (
    $resetBodyHost -cmatch 'using \(LocalData\.Batch batch = data\.BeginBatch\(reapplyUnchanged: true\)\)' -and
    $resetBodyHost -cmatch 'if \(!ready \|\| !batch\.Commit\(\)\)' -and
    $resetBodyHost -cmatch 'Reset failed: the settings could not be saved'
) 'the reset is one committed batch whose failure is reported instead of a rebuilt pane over unmoved values'

# ---- lane fix/host, groups F to H: loader, ModuleKit, TestModule, tray, debug window, corpus scripts ----
$xmlCodeHost = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Xml.cs') -Raw)
$animationsCodeHost = Remove-LineComments $animationsSource
$formDebugCodeHost = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\FormDebug.cs') -Raw)
$xmlToDotCodeHost = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\Tools\XmlToDot.cs') -Raw)
$formPetDesignerCodeHost = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\FormCompanion.Designer.cs') -Raw)
$factoryResetCodeHost = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\FactoryReset.cs') -Raw)
$embeddedResourcesCodeHost = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\DesktopAICompanion.ModuleKit\EmbeddedResources.cs') -Raw)
$jsonStoreCodeHost = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\DesktopAICompanion.ModuleKit\JsonSettingsStore.cs') -Raw)
$testModuleCodeHost = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'modules\TestModule\TestModule.cs') -Raw)
$sampleModuleCodeHost = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'templates\desktop-ai-companion-module\SampleModule.cs') -Raw)
$classifySource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\Fortunes\classify-corpus.py') -Raw
$stripAuthorsSource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\Fortunes\strip-authors.py') -Raw
$hostMemberStops = @("`n        private ", "`n        internal ", "`n        public ", "`n        void ", "`n        static ")

# The loader reads the bytes the validator already decoded and proved, and decodes no base64 of its own (F318):
# one pass over a multi-megabyte string per staged pet, not two. Asserted as an ABSENCE across the whole file
# beside the argument the loader passes. The no-stage overload F318 added beside it is gone (RA-270, RA-272,
# lane burn/host-shell, 2026-10-01): PetStudio adopts the validator's parse instead (F155), and a loader path
# with no production caller was pinned only by the probe written to prove it. Its absence is asserted too, so a
# second staging path cannot grow back unnoticed.
# Re-pointed 2026-10-01 by lane burn/host-core as well: the surviving call hands back the sound bytes too
# (RA-271), asserted below.
$tryReadBodyHost = Get-MethodBody $xmlCodeHost 'public bool TryReadXml(string xmlText, out string error)' $hostMemberStops
$readImagesBodyHost = Get-MethodBody $xmlCodeHost 'private void ReadImages(' $hostMemberStops
Assert-True ($tryReadBodyHost.Length -gt 0 -and $readImagesBodyHost.Length -gt 0) 'Xml.TryReadXml(xml, out error) and ReadImages were located'
Assert-True (
    $xmlCodeHost -cnotmatch 'FromBase64String' -and
    $tryReadBodyHost -cmatch 'CompanionXmlValidator\.TryParse\(xmlText, out parsed, out sheetBytes, out iconBytes, out soundBytes, out error\)' -and
    $xmlCodeHost -cnotmatch 'bool stageImages' -and
    $xmlCodeHost -cnotmatch 'ReadPngSize\('
) 'the loader takes the sheet, icon and sound bytes the validator decoded, decodes no base64 of its own, and has no second no-stage path'

# The alpha flag is part of the commit block (F317): assigned after DisposeAssets, and ReadImages assigns a
# local, never the field, so a failed re-read cannot leave the old frames with the new pet's flag.
$disposeAssetsAt = $tryReadBodyHost.IndexOf('DisposeAssets();')
$usesAlphaAt = $tryReadBodyHost.IndexOf('usesAlpha = stagedUsesAlpha;')
Assert-True (
    $disposeAssetsAt -ge 0 -and $usesAlphaAt -gt $disposeAssetsAt -and
    $readImagesBodyHost -cnotmatch '(?m)^\s*usesAlpha ='
) 'the alpha flag is committed with the rest of the definition, after DisposeAssets, and ReadImages assigns a local instead of the field'

# The chooser announces the chosen animation and evaluates nothing (F241): the one consumer evaluates its own
# copy for the pet's DisplayIndex right after GetAnimation, and the old evaluate-and-store method is gone.
$announceBodyHost = Get-MethodBody $animationsCodeHost 'private void AnnounceChosenAnimation(int id)' $hostMemberStops
$setNewAnimationCoreBody = Get-MethodBody $formPetCodeHost 'private void SetNewAnimationCore(int id)' $hostMemberStops
Assert-True ($announceBodyHost.Length -gt 0 -and $setNewAnimationCoreBody.Length -gt 0) 'AnnounceChosenAnimation and SetNewAnimationCore were located'
# The anchor is asserted PRESENT before the order is compared (RA-365): IndexOf answers -1 for an absent
# needle and every present first operand is greater than -1, so a reshaped anchor (`TAnimation next =
# Animations.GetAnimation(id); CurrentAnimation = next;`) left "right after GetAnimation" green with
# nothing ordered. This and the debug window's trim-after-add below were the file's only unguarded
# order checks.
Assert-True (
    $announceBodyHost -cnotmatch '\.UpdateValues\(' -and
    $announceBodyHost -cmatch 'AddDebugInfo\(StartUp\.DEBUG_TYPE\.info, "new animation: "' -and
    $animationsCodeHost -cnotmatch 'UpdateAnimationValues' -and
    $setNewAnimationCoreBody.IndexOf('CurrentAnimation = Animations.GetAnimation(id);') -ge 0 -and
    $setNewAnimationCoreBody.IndexOf('CurrentAnimation.UpdateValues(DisplayIndex);') -gt $setNewAnimationCoreBody.IndexOf('CurrentAnimation = Animations.GetAnimation(id);')
) 'the chooser only announces the chosen animation; the one evaluation is the consumer''s, for its own DisplayIndex, right after GetAnimation'

# The drag-drop read is sized from the file (F271): the fixed 12 MiB buffer is gone, the capacity comes from
# BoundedReadCapacity given the stream, and the over-limit test on the bytes actually read stays.
$readBoundedBody = Get-MethodBody $formPetCodeHost 'private static string ReadBoundedPetXml(string file)' $hostMemberStops
$readBoundedBytesBody = Get-MethodBody $formPetCodeHost 'internal static int ReadBoundedBytes(Stream stream, int maximumBytes, out byte[] bytes)' $hostMemberStops
Assert-True ($readBoundedBody.Length -gt 0 -and $readBoundedBytesBody.Length -gt 0) 'ReadBoundedPetXml and ReadBoundedBytes were located'
Assert-True (
    $readBoundedBody -cnotmatch 'new byte\[' -and
    $readBoundedBody -cmatch 'total = ReadBoundedBytes\(stream, maximumBytes, out bytes\);' -and
    $readBoundedBody -cmatch 'if \(total > maximumBytes\)' -and
    $readBoundedBytesBody -cmatch 'bytes = new byte\[\(int\)BoundedReadCapacity\(stream, maximumBytes\)\];' -and
    $readBoundedBytesBody -cnotmatch 'checked\(maximumBytes \+ 1\)'
) 'the drop read allocates from the file''s length through BoundedReadCapacity and keeps the over-limit test on the bytes read'

# The embedded-resource suffix starts at a segment boundary (F229): FindName tries the exact name, then the
# boundary rule, and the bare EndsWith that let "icon.png" find "tray-icon.png" is gone.
$findNameBody = Get-MethodBody $embeddedResourcesCodeHost 'private static string FindName(Assembly assembly, string fileNameSuffix)' $hostMemberStops
$matchesBody = Get-MethodBody $embeddedResourcesCodeHost 'public static bool MatchesResourceName(string manifestName, string fileNameSuffix)' $hostMemberStops
Assert-True ($findNameBody.Length -gt 0 -and $matchesBody.Length -gt 0) 'EmbeddedResources.FindName and MatchesResourceName were located'
Assert-True (
    $findNameBody -cnotmatch 'candidate\.EndsWith\(' -and
    $findNameBody -cmatch 'MatchesResourceName\(candidate, fileNameSuffix\)' -and
    $matchesBody -cmatch "manifestName\[manifestName\.Length - fileNameSuffix\.Length - 1\] == '\.'"
) 'the resource lookup matches an exact name or a suffix that starts after a dot, never a bare EndsWith'

# JsonSettingsStore.Update reads, mutates and writes under ONE lease and refuses an unreadable document
# (F230, F231), and the write keeps the previous document as a backup. ORDER inside Update, not presence.
# Since RA-212 (lane burn/host-shell, 2026-10-01) the lease is taken through TryLease(), which hands the thread
# already holding the lease a nested scope and otherwise takes the cross-session lease; so the ORDER is asserted
# on TryLease() inside Update, Update must not take the cross-session lease directly (that is the bypass that
# would make a nested Save wait 3 s and fail again), and TryLease's own body must check the owner BEFORE it
# acquires and must acquire the cross-session lease, not some other lock.
$jsonUpdateBody = Get-MethodBody $jsonStoreCodeHost 'public bool Update(Action<T> mutate)' $hostMemberStops
$jsonSaveCoreBody = Get-MethodBody $jsonStoreCodeHost 'private bool SaveCore(T value)' $hostMemberStops
$jsonTryLeaseBody = Get-MethodBody $jsonStoreCodeHost 'private IDisposable TryLease()' $hostMemberStops
Assert-True ($jsonUpdateBody.Length -gt 0 -and $jsonSaveCoreBody.Length -gt 0 -and $jsonTryLeaseBody.Length -gt 0) 'JsonSettingsStore.Update, SaveCore and TryLease were located'
$jsonLeaseAt = $jsonUpdateBody.IndexOf('TryLease()')
$jsonReadAt = $jsonUpdateBody.IndexOf('TryRead(out current)')
$jsonRefuseAt = $jsonUpdateBody.IndexOf('if (result == ReadResult.Unreadable) return false;')
$jsonWriteAt = $jsonUpdateBody.IndexOf('SaveCore(current)')
$jsonOwnerCheckAt = $jsonTryLeaseBody.IndexOf('_leaseOwnerThread == me')
$jsonAcquireAt = $jsonTryLeaseBody.IndexOf('CrossSessionLock.TryAcquire(MutexName(), _path, LockTimeoutMilliseconds)')
Assert-True (
    $jsonLeaseAt -ge 0 -and $jsonReadAt -gt $jsonLeaseAt -and $jsonRefuseAt -gt $jsonReadAt -and $jsonWriteAt -gt $jsonRefuseAt -and
    $jsonUpdateBody -cnotmatch 'Load\(\)' -and $jsonUpdateBody -cnotmatch 'return Save\(' -and
    $jsonUpdateBody -cnotmatch 'CrossSessionLock\.TryAcquire\(' -and
    $jsonOwnerCheckAt -ge 0 -and $jsonAcquireAt -gt $jsonOwnerCheckAt -and
    $jsonSaveCoreBody -cmatch 'AtomicFile\.TryWriteAllText\(_path, json, BackupPath_\)'
) 'Update takes its lease first, reads under it, refuses an unreadable document before mutating, writes under the same lease, and the write names the backup path'

# TestModule's preview verb reads the installed pet through the ABI (F207): no hand-rolled walk of the
# installed layout's %LOCALAPPDATA% library, which the portable dev tree never has.
$previewClickedBody = Get-MethodBody $testModuleCodeHost 'private void PreviewClicked()' $hostMemberStops
Assert-True ($previewClickedBody.Length -gt 0) 'TestModule.PreviewClicked was located'
Assert-True (
    $previewClickedBody -cmatch 'pets\.TryReadTypeXml\(type\.TypeId, out xml, out readError\)' -and
    $testModuleCodeHost -cnotmatch 'LocalApplicationData' -and
    $testModuleCodeHost -cnotmatch 'ReadInstalledXml'
) 'the preview verb reads the installed pet through ICompanionManager.TryReadTypeXml, with no hand-rolled path into the installed library'

# The module template holds ONE settings handle (F330 follow-up in the lane's own boundary): each
# IHost.GetSettings call is a file parse, so the sample every module is copied from must not fetch per call.
$templateSettingsBody = Get-MethodBody $sampleModuleCodeHost 'private IModuleSettings Settings()' $hostMemberStops
Assert-True ($templateSettingsBody.Length -gt 0) 'the template''s Settings() accessor was located'
Assert-True (
    $templateSettingsBody -cmatch 'if \(_settings == null && _host != null\) _settings = _host\.GetSettings\(Info\.Id\);' -and
    $sampleModuleCodeHost -cnotmatch 'Settings\(\) \{ return _host\.GetSettings'
) 'the template''s Settings() memoises one handle instead of fetching a fresh parse per call'

# Tray drop-downs are emptied with ClearAndDispose and module items disposed as trees (F255, F256): no
# DropDownItems.Clear() anywhere in the file, and the tree disposal reaches children and Image before the item.
$moduleTrayOpeningBody = Get-MethodBody $contextMenusCodeHost 'private void ModuleTray_Opening(object sender, System.ComponentModel.CancelEventArgs e)' $hostMemberStops
$rebuildSubmenuBody = Get-MethodBody $contextMenusCodeHost 'private static void RebuildModuleSubmenu(ToolStripMenuItem parent, TrayItem ti)' $hostMemberStops
$disposeTreeBody = Get-MethodBody $contextMenusCodeHost 'internal static void DisposeItemTree(ToolStripItem item)' $hostMemberStops
Assert-True ($moduleTrayOpeningBody.Length -gt 0 -and $rebuildSubmenuBody.Length -gt 0 -and $disposeTreeBody.Length -gt 0) 'ModuleTray_Opening, RebuildModuleSubmenu and DisposeItemTree were located'
Assert-True (
    $contextMenusCodeHost -cnotmatch 'DropDownItems\.Clear\(\);' -and
    $moduleTrayOpeningBody -cmatch 'DisposeItemTree\(prior\);' -and
    $rebuildSubmenuBody -cmatch 'ClearAndDispose\(parent\.DropDownItems\);' -and
    $contextMenusCodeHost -cmatch 'ClearAndDispose\(addPetMenuItem\.DropDownItems\);' -and
    $contextMenusCodeHost -cmatch 'ClearAndDispose\(removePetMenuItem\.DropDownItems\);' -and
    $contextMenusCodeHost -cmatch 'ClearAndDispose\(petSpeechMenuItem\.DropDownItems\);'
) 'no tray drop-down is Clear()ed without disposing its rows, and the module items are disposed as trees'
Assert-True (
    $disposeTreeBody.IndexOf('DisposeItemTree(child)') -ge 0 -and $disposeTreeBody.IndexOf('image.Dispose()') -ge 0 -and
    $disposeTreeBody.IndexOf('DisposeItemTree(child)') -lt $disposeTreeBody.IndexOf('item.Dispose()') -and
    $disposeTreeBody.IndexOf('image.Dispose()') -lt $disposeTreeBody.IndexOf('item.Dispose()')
) 'DisposeItemTree disposes the children and the Image before the item itself'

# The companion form deserialises no Icon (F272): no border, ShowIcon false, a tool window off the taskbar, so
# nothing could ever show the HICON the designer created per spawn.
$initComponentBody = Get-MethodBody $formPetDesignerCodeHost 'private void InitializeComponent()' @("`n        private ", "`n        #endregion", "`n        internal ", "`n        public ")
Assert-True ($initComponentBody.Length -gt 0) 'FormCompanion.InitializeComponent was located'
Assert-True (
    $initComponentBody -cnotmatch 'this\.Icon = ' -and
    $initComponentBody -cnotmatch 'ComponentResourceManager' -and
    $initComponentBody -cmatch 'this\.ShowIcon = false;'
) 'the companion form loads no Icon from its resx: ShowIcon is false and nothing could show one'

# The debug window caps its rows and hands text over by file (F273, F274): no P/Invoke, no WM_SETTEXT into a
# window it did not create, and a failed handoff is logged in the window instead of swallowed.
$debugMemberStops = @("`n`t`tprivate ", "`n`t`tinternal ", "`n`t`tpublic ", "`n        private ", "`n        internal ", "`n        public ")
$addDebugInfoBody = Get-MethodBody $formDebugCodeHost 'public void AddDebugInfo(StartUp.DEBUG_TYPE type, string text)' $debugMemberStops
$openTextBody = Get-MethodBody $formDebugCodeHost 'private static void OpenText(string kind, string text)' $debugMemberStops
Assert-True ($addDebugInfoBody.Length -gt 0 -and $openTextBody.Length -gt 0) 'FormDebug.AddDebugInfo and OpenText were located'
Assert-True (
    $formDebugCodeHost -cnotmatch 'DllImport' -and
    $formDebugCodeHost -cnotmatch 'SendMessageTimeout|FindWindowEx|MainWindowHandle' -and
    # Anchor present first, then the order (RA-365): an `Items.Add(row)` rename left the trim "after" -1.
    $addDebugInfoBody.IndexOf('listView1.Items.Add(item);') -ge 0 -and
    $addDebugInfoBody.IndexOf('TrimRows();') -gt $addDebugInfoBody.IndexOf('listView1.Items.Add(item);') -and
    $openTextBody -cmatch 'UseShellExecute = true' -and
    $openTextBody -cmatch 'catch \(Exception ex\)\s*\{\s*StartUp\.AddDebugInfo\(StartUp\.DEBUG_TYPE\.error,'
) 'the debug window trims after every add, opens its text through the shell from a file, and logs a failed handoff instead of swallowing it'

# The DOT export escapes every name it puts inside a label (F325), builds into a StringBuilder and writes no
# Console line a windowed process could read.
$dotMemberStops = @("`n`t`tstatic ", "`n`t`tprivate ", "`n`t`tinternal ", "`n`t`tpublic ")
$processNextBody = Get-MethodBody $xmlToDotCodeHost 'static private void ProcessNext(StringBuilder dot, Next type, int totalProbability, XmlData.AnimationNode anim, XmlData.NextNode[] nexts)' $dotMemberStops
$processAnimationsBody = Get-MethodBody $xmlToDotCodeHost 'static private string ProcessAnimations(string animationTitle, XmlData.AnimationNode[] animations)' $dotMemberStops
Assert-True ($processNextBody.Length -gt 0 -and $processAnimationsBody.Length -gt 0) 'XmlToDot.ProcessAnimations and ProcessNext were located'
Assert-True (
    $xmlToDotCodeHost -cnotmatch 'Console\.WriteLine' -and
    $processAnimationsBody -cmatch 'Append\(EscapeLabel\(anim\.Name\)\)' -and
    $processNextBody -cmatch 'Append\(EscapeLabel\(next\.OnlyFlag\)\)' -and
    $xmlToDotCodeHost -cnotmatch 'returnString \+='
) 'every animation name and only-flag in a DOT label passes through EscapeLabel, into a StringBuilder, with no Console line'

# A root that cannot be listed is a failed wipe (F260): SafeList counts and logs a listing that throws, and both
# of Wipe's listings pass the failure counter in.
$safeListBody = Get-MethodBody $factoryResetCodeHost 'internal static string[] SafeList(Func<string[]> list, string what, List<string> log, ref int failed)' $hostMemberStops
# Re-pointed 2026-09-30 by lane burn/host-core: the body moved to the overload that takes the kept lock-file
# names (RA-245); the three-argument form is a one-line forwarder to it now.
$wipeBody = Get-MethodBody $factoryResetCodeHost 'private static bool Wipe(string root, string what, List<string> log, ISet<string> keepFileNames)' $hostMemberStops
Assert-True ($safeListBody.Length -gt 0 -and $wipeBody.Length -gt 0) 'FactoryReset.SafeList and Wipe were located'
Assert-True (
    $safeListBody -cmatch 'catch \(Exception ex\)\s*\{\s*failed\+\+;' -and
    $safeListBody -cnotmatch 'catch \{ return new string\[0\]; \}' -and
    ([regex]::Matches($wipeBody, 'ref failed\)')).Count -eq 2
) 'a listing that throws counts as a failure in SafeList, and both of Wipe''s listings pass the counter in'

# The corpus classifier decides the field layout ONCE per file (F321) and the byline stripper counts a stripped
# row only after the drop test (F323). Python, so no comment stripping; the bodies are sliced on def boundaries.
$classifyProcessBody = Get-MethodBody $classifySource 'def process(path):' @("`ndef ", "`nif __name__")
$stripProcessBody = Get-MethodBody $stripAuthorsSource 'def process(path):' @("`ndef ", "`nif __name__")
Assert-True ($classifyProcessBody.Length -gt 0 -and $stripProcessBody.Length -gt 0) 'both corpus transforms'' process() bodies were located'
Assert-True (
    $classifyProcessBody -cmatch '(?m)^\s+if layout is None:' -and
    $classifyProcessBody -cmatch '(?m)^\s+elif len\(parts\) != layout:' -and
    $classifyProcessBody -cmatch '(?m)^\s+if layout == 6:' -and
    $classifyProcessBody -cnotmatch 'if len\(parts\) == 6:'
) 'the classifier fixes the field layout from row 1, rejects a later row that differs, and no longer infers the schema per row'
$stripDropAt = $stripProcessBody.IndexOf('dropped += 1')
$stripChangedAt = $stripProcessBody.IndexOf('changed += 1')
$stripContinueAt = if ($stripDropAt -ge 0) { $stripProcessBody.IndexOf('continue', $stripDropAt) } else { -1 }
Assert-True (
    $stripDropAt -ge 0 -and $stripContinueAt -gt $stripDropAt -and $stripChangedAt -gt $stripContinueAt
) 'the stripper counts a byline as stripped only for a row it kept: the count follows the drop test''s continue'

# The fullscreen scan's decision half is MonitorDecider, and the enumeration offers it only what passed its own
# filters (N-host-04): visible, not iconic, not cloaked, not the shell, in that ORDER before Offer. The rule
# itself (the topmost real window at a monitor's centre decides it; a decided monitor stays decided; a
# companion's own window never decides) is pinned at runtime in --fullscreen-selftest against described windows;
# this asserts the order the runtime probe cannot see, and that no decision is made outside the decider.
$fullscreenScanCodeHost = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\FullscreenScan.cs') -Raw)
$blockedMonitorsBody = Get-MethodBody $fullscreenScanCodeHost 'public static bool[] BlockedMonitors(ICollection<IntPtr> petHandles)' $hostMemberStops
Assert-True ($blockedMonitorsBody.Length -gt 0) 'FullscreenScan.BlockedMonitors was located'
$scanVisibleAt = $blockedMonitorsBody.IndexOf('if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;')
$scanCloakAt = $blockedMonitorsBody.IndexOf('if (IsCloaked(hWnd) || IsShell(hWnd)) return true;')
$scanOfferAt = $blockedMonitorsBody.IndexOf('decider.Offer(hWnd, ')
Assert-True (
    $scanVisibleAt -ge 0 -and $scanCloakAt -gt $scanVisibleAt -and $scanOfferAt -gt $scanCloakAt -and
    $blockedMonitorsBody -cmatch 'new MonitorDecider\(monitors, petHandles\)' -and
    $blockedMonitorsBody -cnotmatch 'IsFullscreenOnMonitor'
) 'the enumeration filters hidden, iconic, cloaked and shell windows before it offers a window to the decider, and the decision itself lives in MonitorDecider'



# ---- lane fix/tools ----
# (invariants added by lane fix/tools go directly below this line)



# ---- lane fix/remembrance ----
# (invariants added by lane fix/remembrance go directly below this line)



# ---- lane fix/blinkingled ----
# (invariants added by lane fix/blinkingled go directly below this line)



# ---- lane fix/aibrain ----
# (invariants added by lane fix/aibrain go directly below this line)



# ---- lane fix/fortunes ----
# (invariants added by lane fix/fortunes go directly below this line)

# The smart picker's supersession and its publish take ONE lock (F144). The generation check and the
# publish were two unlocked steps in the build's worker, and the bump and the clear two unlocked steps in
# RebuildEngine, so a build that had just passed its check could publish after the field was cleared and
# the generation moved on: a superseded picker went live and the next build overwrote it without disposing
# it. A two-thread interleaving no self-test can force, so the SHAPE is asserted: each pair sits inside a
# `lock (_smartLock)` block, check before publish and bump before clear. Sliced to the two methods' own
# bodies and matched as a single-depth block, so a statement moved past the block's closing brace fails
# it; -cmatch, so a renamed lock fails rather than matching prose. The ORDER-only line further up (the
# check precedes the publish) stays: it is the half a lock does not give.
$fortunesModuleCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\Fortunes\FortunesModule.cs') -Raw)
$smartBuildBody = Get-MethodBody $fortunesModuleCode `
    'private void BuildSmartPicker(int generation, SmartFortunes old, List<FortuneEntry> pool)' `
    @("`n        private ", "`n        internal ", "`n        public ")
$smartScheduleBody = Get-MethodBody $fortunesModuleCode `
    'private void ScheduleSmartPicker(bool wanted, List<FortuneEntry> pool, IndexChange why)' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($smartBuildBody.Length -gt 0 -and $smartScheduleBody.Length -gt 0) 'BuildSmartPicker and ScheduleSmartPicker exist and could be sliced out for inspection'
Assert-True (
    $smartBuildBody -cmatch 'lock \(_smartLock\)\s*\{[^}]*Volatile\.Read\(ref _smartGeneration\) != generation;[^}]*_smart = built;[^}]*\}'
) "the smart picker's generation check and its publish sit inside one lock (_smartLock), check first"
Assert-True (
    $smartScheduleBody -cmatch 'lock \(_smartLock\)\s*\{[^}]*Interlocked\.Increment\(ref _smartGeneration\);[^}]*_smart = null;[^}]*\}'
) 'a rebuild bumps the smart generation and clears the picker inside the same lock, bump first'



# ---- lane fix/petstudio ----
# (invariants added by lane fix/petstudio go directly below this line)

# BUG-012 (F155): the studio's analysis leaves the UI thread, and a result a newer request overtook is
# dropped before anything renders. The pool-thread half is asserted by --module-selftest=petstudio (the
# staged Xml carries no sprite frame and adopts the validator's parse). WHERE the analysis runs and the
# generation compare ahead of the render are dispatcher ordering no headless self-test can force, so the
# SHAPE is asserted: PetAnalyzer.Analyze is called exactly once in the window and that call sits inside
# the awaited Task.Run, and the continuation compares the generation before RenderAnalysis. -cmatch, so a
# renamed field or method fails rather than matching prose.
$petStudioWindowCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\PetStudio\PetStudioWindow.cs') -Raw)
$beginAnalyzeBody = Get-MethodBody $petStudioWindowCode `
    'private async void BeginAnalyze(string statusPrefix)' `
    @("`n        private ", "`n        internal ")
Assert-True ($beginAnalyzeBody.Length -gt 0) 'BeginAnalyze exists and could be sliced out for inspection'
Assert-True (
    ($beginAnalyzeBody -cmatch 'await Task\.Run\(delegate \{ return PetAnalyzer\.Analyze\(xml\); \}\)') -and
    ([regex]::Matches($petStudioWindowCode, 'PetAnalyzer\.Analyze\(').Count -eq 1)
) 'the studio analyzes on a pool thread: PetAnalyzer.Analyze is called once in the window, inside the awaited Task.Run (BUG-012)'
Assert-True (
    $beginAnalyzeBody -cmatch '(?s)await Task\.Run.*Volatile\.Read\(ref _analyzeGeneration\) == generation && report != null\)\s+RenderAnalysis\('
) 'an analysis a newer request overtook is dropped unrendered: the generation is compared ahead of RenderAnalysis'

# F165: the dropped-step count Resync hands back reaches the ONE status the analysis writes. The note used
# to be written by Resync and overwritten by the verdict a few statements later in the same Analyze, so it
# never rendered; AnalysisStatus is pinned as a pure function in --module-selftest=petstudio, and this is
# the wiring: the count RenderMap returns is the argument, not a literal.
$renderAnalysisBody = Get-MethodBody $petStudioWindowCode `
    'private void RenderAnalysis(PetReport report, string statusPrefix)' `
    @("`n        private ", "`n        internal ")
Assert-True ($renderAnalysisBody.Length -gt 0) 'RenderAnalysis exists and could be sliced out for inspection'
Assert-True (
    ($renderAnalysisBody -cmatch 'int droppedSteps = RenderMap\(report\);') -and
    ($renderAnalysisBody -cmatch 'AnalysisStatus\(report\.IsValid, report\.UnreachableAnimations\.Count, droppedSteps\)')
) 'the dropped-step count Resync returns reaches the one status the analysis writes (F165)'

# The zip-import lifecycle (F158, F163, F159, F160, F162): five dispatcher-ordering and thread-placement
# facts no headless self-test can drive, asserted as shape on the method bodies. Each slice gets its
# non-vacuity line first.
#
# F158: the zip import OWNS _importing through its extraction. The guard tested a flag that was first set
# inside ImportSkinFromRootAsync, after the extraction await, so for the seconds a skin took to extract a
# second click deleted the tree the extractor was writing. ORDER: set before the first await, and never
# after one (a `_importing = true` after an await is the old shape wherever it sits).
$importZipBody = Get-MethodBody $petStudioWindowCode 'private async void ImportShimejiZip()' `
    @("`n        private ", "`n        internal ")
Assert-True ($importZipBody.Length -gt 0) 'ImportShimejiZip exists and could be sliced out for inspection'
Assert-True (
    ($importZipBody -cmatch '(?s)_importing = true;.*await Task\.Run') -and
    ($importZipBody -cnotmatch '(?s)await .*_importing = true;')
) 'the zip import sets _importing before its extraction await, and never after one (F158)'

# F163: Open and the installed picker refuse during an import, as the two imports already did.
$openFileBody = Get-MethodBody $petStudioWindowCode 'private void OpenFile()' `
    @("`n        private ", "`n        internal ")
$pickedBody = Get-MethodBody $petStudioWindowCode 'private void OnInstalledPicked()' `
    @("`n        private ", "`n        internal ")
$importFolderBody = Get-MethodBody $petStudioWindowCode 'private async void ImportShimeji()' `
    @("`n        private ", "`n        internal ")
$ctorBody = Get-MethodBody $petStudioWindowCode 'internal PetStudioWindow(IHost host)' `
    @("`n        private ", "`n        internal ")
$importCoreBody = Get-MethodBody $petStudioWindowCode 'private async Task ImportSkinFromRootCoreAsync(string root)' `
    @("`n        private ", "`n        internal ")
$beginDeleteBody = Get-MethodBody $petStudioWindowCode 'private void BeginDeleteExtracted()' `
    @("`n        private ", "`n        internal ")
$beginSweepBody = Get-MethodBody $petStudioWindowCode 'private static void BeginOrphanSweep()' `
    @("`n        private ", "`n        internal ")
Assert-True (
    $openFileBody.Length -gt 0 -and $pickedBody.Length -gt 0 -and $importFolderBody.Length -gt 0 -and
    $ctorBody.Length -gt 0 -and $importCoreBody.Length -gt 0 -and $beginDeleteBody.Length -gt 0 -and
    $beginSweepBody.Length -gt 0
) 'OpenFile, OnInstalledPicked, ImportShimeji, the constructor, the import core, BeginDeleteExtracted and BeginOrphanSweep could be sliced out for inspection'
Assert-True (
    ($openFileBody -cmatch 'if \(_importing\)') -and ($pickedBody -cmatch 'if \(_importing\)')
) 'Open and the installed picker are refused while an import is converting (F163)'

# F159: the recursive deletes and the sweep run on a pool thread. Directory.Delete appears in the window
# exactly twice (DeleteTree and the sweep), the zip path's delete of the previous tree is the first
# statement of the awaited Task.Run, Closed's delete is handed to Task.Run, and the sweep runs inside one.
# INSIDE is the delegate's own try, closed by its finally and then by the delegate: the sweep clause was
# `\{.*SweepOrphanedExtractions` under (?s), which reached past the delegate's close, so a sweep moved after
# `});` onto the UI thread still matched (N-audit-1106-357).
Assert-True (
    ([regex]::Matches($petStudioWindowCode, 'Directory\.Delete\(').Count -eq 2) -and
    ($importZipBody -cmatch '(?s)await Task\.Run\(delegate\s*\{\s*DeleteTree\(previous\);') -and
    ($beginDeleteBody -cmatch 'Task\.Run\(delegate \{ DeleteTree\(path\); \}\)') -and
    ($beginSweepBody -cmatch 'Task\.Run\(delegate\s*\{\s*try\s*\{\s*SweepOrphanedExtractions\(\);\s*\}\s*finally\s*\{[^{}]*\}\s*\}\);')
) 'the extraction trees are deleted and swept on a pool thread, never in the click handler or in Closed (F159)'

# F160: the sweep is started on every load path, and when the window opens.
Assert-True (
    ($ctorBody -cmatch 'BeginOrphanSweep\(\);') -and ($openFileBody -cmatch 'BeginOrphanSweep\(\);') -and
    ($pickedBody -cmatch 'BeginOrphanSweep\(\);') -and ($importFolderBody -cmatch 'BeginOrphanSweep\(\);') -and
    ($importZipBody -cmatch 'BeginOrphanSweep\(\);')
) 'the orphan sweep is started at construction and on every load path: Open, the picker, both imports (F160)'

# F162: the skin folder is remembered at the two entry points from what the author chose, and never from
# the root the core is handed (which is the extraction tree on the zip path).
Assert-True (
    ($importCoreBody -cnotmatch 'RememberSkinDir\(') -and
    ($importFolderBody -cmatch 'RememberSkinDir\(root\);') -and
    ($importZipBody -cmatch 'RememberSkinDir\(Path\.GetDirectoryName\(dlg\.FileName\)\);')
) 'the remembered skin folder is the one the author chose: the import core remembers nothing (F162)'

# F157: picking an installed companion offers Save, as Open and an import do (Save prompts for a path while
# _openedPath is null). The button used to keep whatever state history had left it. Asserted on the
# ASSIGNMENT to true, so a mutation that writes the button's own state back to it does not pass.
Assert-True (
    $pickedBody -cmatch '_saveButton\.IsEnabled = true;'
) 'picking an installed companion offers Save, as Open and an import do (F157)'



# ---- lane fix/reminder ----
# (invariants added by lane fix/reminder go directly below this line)



# ---- lane fix/agentflow ----
# (invariants added by lane fix/agentflow go directly below this line)



# ---- lane fix/followups ----
# (invariants added by lane fix/followups go directly below this line)



# ---- lane burn/reminder ----
# (invariants added by lane burn/reminder go directly below this line)

# EVERY Process.Start IN THE REMINDER MODULE IS DISPOSED. The Join tray entry opens a meeting link through a
# shell-execute Process.Start whose returned Process (null when the shell hands back none, which a using
# accepts) waited for the finalizer, one handle per click: the Reminder site RA-123 named beside the Fortunes
# folder button. The Fortunes lane pinned its module's shape; this is the same pin for Reminder, over every
# .cs file of the module, comment-stripped, both counts reported, the total asserted non-zero first (a module
# with no Start site must not read as a pass), and the file of any bare site named so the failure says where
# to look. Two counts over the same text, not a lookbehind, for the reason the Fortunes block records.
$reminderStartSites = 0
$reminderStartDisposed = 0
$reminderBareFiles = @()
foreach ($reminderFile in (Get-ChildItem -LiteralPath (Join-Path $repoRoot 'modules\Reminder') -Filter *.cs -File)) {
    $reminderCode = Remove-LineComments (Get-Content -LiteralPath $reminderFile.FullName -Raw)
    $reminderFileSites = ([regex]::Matches($reminderCode, 'Process\.Start\(')).Count
    $reminderFileDisposed = ([regex]::Matches($reminderCode, 'using \((?:System\.Diagnostics\.)?Process\.Start\(')).Count
    $reminderStartSites += $reminderFileSites
    $reminderStartDisposed += $reminderFileDisposed
    if ($reminderFileSites -gt $reminderFileDisposed) { $reminderBareFiles += $reminderFile.Name }
}
Assert-True ($reminderStartSites -gt 0) (
    "the Reminder module's Process.Start sites are countable (found $reminderStartSites)")
Assert-True (($reminderStartSites - $reminderStartDisposed) -eq 0) (
    "every Process.Start in the Reminder module disposes what it returns (sites $reminderStartSites, " +
    "disposed $reminderStartDisposed" +
    $(if ($reminderBareFiles.Count -gt 0) { '; bare in ' + ($reminderBareFiles -join ', ') } else { '' }) + ')')

# ---- lane burn/blinkingled ----
# (invariants added by lane burn/blinkingled go directly below this line)
# ---- lane burn/host-shell ----
# (invariants added by lane burn/host-shell go directly below this line)

# CompanionHost.SpeechRoutingKey's no-pet fallback reads the type RUNNING as the default, StartUp.DefaultTypeId,
# not the persisted active id (RA-227, the host-side half; the tray's SpeechRoutingKey(string) and PetTypeIdOf
# are pinned under burn/host-core below). On F305's fallback branch the persisted id names the rejected pet,
# so a key built from it was stored under a pet no tray entry reads. WITNESS first: the body was located and
# still prefers the pet's own type.
$petHostCodeShell = Remove-LineComments $petHostSource
$speechKeyBodyShell = Get-MethodBody $petHostCodeShell 'internal static string SpeechRoutingKey(FormCompanion pet)' @("`n        private ", "`n        internal ", "`n        public ", "`n        static ")
Assert-True ($speechKeyBodyShell.Length -gt 0 -and $speechKeyBodyShell -cmatch 'pet\.PetTypeId') 'CompanionHost.SpeechRoutingKey was located and prefers the pet''s own type (WITNESS)'
Assert-True (
    $speechKeyBodyShell -cmatch 'Program\.Mainthread\.DefaultTypeId' -and $speechKeyBodyShell -cnotmatch 'GetActivePetId'
) 'CompanionHost.SpeechRoutingKey''s no-pet fallback reads the running default type (StartUp.DefaultTypeId), not the persisted active id'

# ModuleConventionSelfTest's author note names the convention that exists (N-burn-tools-04; the template and
# docs halves are RA-333): an in-tree module is added to $Covered in tests\Test-ModuleSelfTests.ps1, and the
# flag lists in tests\run-gate.ps1 and build.yml the note used to send authors to were retired by F397. It is
# a comment, so the RAW source is read, not the comment-stripped copy, and only the class summary is read.
$conventionSourceShell = Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Plugins\ModuleConventionSelfTest.cs') -Raw
$conventionSummaryShell = $conventionSourceShell.Substring(0, [Math]::Max(0, $conventionSourceShell.IndexOf('internal static class ModuleConventionSelfTest')))
Assert-True (
    $conventionSummaryShell.Length -gt 0 -and $conventionSummaryShell.Contains('Test-ModuleSelfTests.ps1') -and $conventionSummaryShell.Contains('$Covered')
) 'ModuleConventionSelfTest''s class summary sends an in-tree author to $Covered in tests\Test-ModuleSelfTests.ps1'
Assert-True (-not $conventionSummaryShell.Contains('Still add the flag to tests\run-gate.ps1')) 'ModuleConventionSelfTest''s class summary no longer sends authors to the retired run-gate.ps1 and build.yml flag lists'

# The Preferences Save reads the Run-key registration BACK after writing it, and so does the reset (RA-320,
# RA-321). StartupRegistration.Set swallows every failure, so a Run key a policy has made read-only made Apply
# report success while the rebuilt pane silently un-ticked the box; the read-back is what lets the refusal be
# said. The Preferences Save reads it with TryReadEnabled, which says null for a key it cannot read, so a
# refused untick is not taken as held (setstart-1208 A12). ORDER asserted in both bodies: Set, then the
# read-back. $prefsSaveBody and $resetBodyHost are the comment-stripped slices the F369 and F371 checks above cut.
$prefsStartupSet = $prefsSaveBody.IndexOf('StartupRegistration.Set(b);')
$prefsStartupReadBack = $prefsSaveBody.IndexOf('StartupRegistration.TryReadEnabled() == b')
Assert-True ($prefsStartupSet -ge 0 -and $prefsStartupReadBack -gt $prefsStartupSet) (
    'the Preferences Save reads the Run-key registration back after writing it, so a refused write is reported')
$resetStartupSet = $resetBodyHost.IndexOf('StartupRegistration.Set(false);')
$resetStartupReadBack = $resetBodyHost.IndexOf('StartupRegistration.IsEnabled()')
Assert-True ($resetStartupSet -ge 0 -and $resetStartupReadBack -gt $resetStartupSet) (
    'reset to defaults reads the Run-key registration back after clearing it')

# The chosen output device is applied to the running companion AFTER the batch commits and FROM THE STORE
# (RA-322). Inside the batch, with the requested value, a failed commit left the runtime on the new device and
# the store on the old. ORDER: Commit precedes the apply; ARGUMENT: the store's read-back; and the old
# argument shape is refused.
$prefsCommitCall = $prefsSaveBody.IndexOf('batch.Commit();')
$prefsApplyDevice = $prefsSaveBody.IndexOf('ApplyAudioDevice(data.GetAudioDeviceId())')
Assert-True (
    $prefsCommitCall -ge 0 -and $prefsApplyDevice -gt $prefsCommitCall -and $prefsSaveBody -cnotmatch 'ApplyAudioDevice\(toStore\)'
) 'the output device is applied after the commit, from what the store holds, never from the requested value inside the batch'

# Reset to defaults does not write the global size fallback either (RA-325): F371's principle, applied to
# ScaleLevel, which the page does not show. The F371 check above is the WITNESS that the slice still holds
# its setters.
Assert-True ($resetBodyHost -cnotmatch 'SetScale\(') 'reset to defaults does not write the global size fallback, which the page does not show'

# The Companions controller refuses a null runtime before it dereferences one (RA-311): Load tolerated a
# null runtime and UsePet/AddPet then threw NullReferenceException. ORDER: the guard precedes the first
# use in each body.
$optionsControllerCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'src\Portable\Options\OptionsController.cs') -Raw)
$usePetBody = Get-MethodBody $optionsControllerCode 'public OpResult UsePet(string petId)' @("`n        public ", "`n        internal ", "`n        private ")
$addPetBody = Get-MethodBody $optionsControllerCode 'public OpResult AddPet(string petId)' @("`n        public ", "`n        internal ", "`n        private ")
Assert-True ($usePetBody.Length -gt 0 -and $addPetBody.Length -gt 0) 'the Companions controller''s UsePet and AddPet were located'
Assert-True (
    $usePetBody.IndexOf('if (_runtime == null)') -ge 0 -and
    $usePetBody.IndexOf('if (_runtime == null)') -lt $usePetBody.IndexOf('_runtime.LoadNewXMLFromString') -and
    $addPetBody.IndexOf('if (_runtime == null)') -ge 0 -and
    $addPetBody.IndexOf('if (_runtime == null)') -lt $addPetBody.IndexOf('_runtime.AddPetFromTray')
) 'UsePet and AddPet refuse a null runtime before they dereference it'

# The Companions pane's Remove reports what RemoveOnePet answered (RA-313), and Use/Add show the controller's
# reason on failure instead of a guess (RA-310). $buildCardBody is the comment-stripped BuildCard slice the
# F365 check above cut. ARGUMENT: the bool is captured and the status is conditional on it; the failure text
# is built from OpResult.Message and the guessed literals are gone.
Assert-True (
    $buildCardBody -cmatch 'removed = Program\.Mainthread\.RemoveOnePet\(removeId\);' -and
    $buildCardBody -cmatch '_status\.Text = removed \?' -and
    $buildCardBody -cnotmatch '_status\.Text = "Removed one "'
) 'the Remove button reports a removal only when RemoveOnePet says one happened'
Assert-True (
    ([regex]::Matches($buildCardBody, 'PaneText\.Short\(r\.Message\)')).Count -eq 2 -and
    $buildCardBody -cnotmatch 'max companions reached\?' -and
    $buildCardBody -cnotmatch '"Couldn''t apply that companion\."'
) 'the Use and Add buttons show the controller''s reason on failure, not a guess'
# N-settings-unreadable-refusal-01 (lane setref-1207): a failed Use names an unreadable settings.json. The Use button counts
# the settings writes BEFORE UsePet and passes its failure line through WithSaveRefusal, whose text
# --preferences-selection-selftest grades on a real refused write; this grades that the button is wired to it. ORDER is
# asserted: the count, then UsePet, then the line, so a count taken after the Use (which never sees a refusal) fails here.
$useCountAt = $buildCardBody.IndexOf('int attemptsBefore = data != null ? data.SaveAttempts : 0;')
$useCallAt = $buildCardBody.IndexOf('OpResult r = _pets.UsePet(addId);')
$useLineAt = $buildCardBody.IndexOf('WithSaveRefusal("Couldn''t apply that companion: " + PaneText.Short(r.Message), data, attemptsBefore)')
Assert-True ($useCountAt -ge 0 -and $useCallAt -gt $useCountAt -and $useLineAt -gt $useCallAt) (
    'the Use button names an unreadable settings file: it counts the writes before UsePet and its failure line goes through WithSaveRefusal')
# The same wiring for the two callers whose surface is a MessageBox: the settings window's Apply (ApplyFailureText) and a pet
# dropped on a companion (DroppedPetRejectedText). Their text is graded by --preferences-selection-selftest; the order of
# count, call and dialog is asserted here, each from its own comment-stripped method slice.
$applyCurrentBody = Get-MethodBody $optionsWindowCodeHost 'private void ApplyCurrent()' @("`n        private ", "`n        internal ", "`n        public ", "`n    }")
$applyCountAt = $applyCurrentBody.IndexOf('int attemptsBefore = data != null ? data.SaveAttempts : 0;')
$applyCallAt = $applyCurrentBody.IndexOf('try { ok = _current.Apply(); }')
$applyLineAt = $applyCurrentBody.IndexOf('MessageBox.Show(this, ApplyFailureText(data, attemptsBefore),')
Assert-True ($applyCountAt -ge 0 -and $applyCallAt -gt $applyCountAt -and $applyLineAt -gt $applyCallAt) (
    'the settings window''s Apply names an unreadable settings file: it counts the writes before Apply and its dialog text comes from ApplyFailureText')
$dropBody = Get-MethodBody (Remove-LineComments $formPetSource) 'private void Form2_DragDrop(object sender, DragEventArgs e)' @("`n        private ", "`n        internal ", "`n        public ")
$dropCountAt = $dropBody.IndexOf('int attemptsBefore = data != null ? data.SaveAttempts : 0;')
# The negated call, its arguments left to stale-pet-xml's origin assertion: the dialog is the refusal's branch, and an
# inverted condition (dialog on success, silence on refusal) must fail here (codexg's round-3 delta review).
$dropCallAt = $dropBody.IndexOf('if (!Program.Mainthread.LoadNewXMLFromString(candidate,')
$dropLineAt = $dropBody.IndexOf('DroppedPetRejectedText(data, attemptsBefore),')
Assert-True ($dropCountAt -ge 0 -and $dropCallAt -gt $dropCountAt -and $dropLineAt -gt $dropCallAt) (
    'a dropped pet whose save is refused names an unreadable settings file: the drop counts the writes before LoadNewXMLFromString and its dialog text comes from DroppedPetRejectedText')
# The pane's sound link and size slider save through StartUp (SavePetSound, SavePetSize), which needs a running host, so
# --preferences-selection-selftest drives both controls with those two set to the store call StartUp makes. This grades what
# that case substitutes: each default goes to Program.Mainthread, each StartUp setter's only return is the store's own
# result, and in each control the count comes before the setter, which comes before UnconfirmedSetting.
$startUpMethodEnd = @("`n        private ", "`n        internal ", "`n        public ")
$petSoundSetter = Get-MethodBody $startUpCodeHost 'public bool SetPetSound(string id, bool enabled)' $startUpMethodEnd
$petSizeSetter = Get-MethodBody $startUpCodeHost 'public bool SetPetScalePercent(string id, int percent)' $startUpMethodEnd
$soundCountAt = $soundClick.IndexOf('_attemptsBefore = SaveAttemptsNow();')
$soundSetAt = $soundClick.IndexOf('saved = SavePetSound(addId, wanted);')
$soundLineAt = $soundClick.IndexOf('UnconfirmedSetting("the sound setting", displayName, observed)')
$sizeCountAt = $sizeRowBody.IndexOf('_attemptsBefore = SaveAttemptsNow();')
$sizeSetAt = $sizeRowBody.IndexOf('saved = SavePetSize(addId, pendingPercent);')
$sizeLineAt = $sizeRowBody.IndexOf('_status.Text = UnconfirmedSetting("the size", displayName, observed);')
Assert-True (
    $companionsPaneCodeHost -cmatch 'SavePetSize \{ get; set; \} =\s*\(id, percent\) => Program\.Mainthread != null && Program\.Mainthread\.SetPetScalePercent\(id, percent\);' -and
    $companionsPaneCodeHost -cmatch 'SavePetSound \{ get; set; \} =\s*\(id, enabled\) => Program\.Mainthread != null && Program\.Mainthread\.SetPetSound\(id, enabled\);' -and
    ([regex]::Matches($petSoundSetter, '\breturn\b')).Count -eq 1 -and
    $petSoundSetter -cmatch 'return Program\.MyData != null && Program\.MyData\.SetPetSoundEnabled\(id, enabled\);' -and
    ([regex]::Matches($petSizeSetter, '\breturn\b')).Count -eq 1 -and
    $petSizeSetter -cmatch 'bool changed = Program\.MyData\.SetPetScalePercent\(id \?\? "", percent\);' -and
    $petSizeSetter -cmatch 'return changed;' -and
    ([regex]::Matches($petSizeSetter, '\bchanged\b')).Count -eq 2 -and
    $soundCountAt -ge 0 -and $soundSetAt -gt $soundCountAt -and $soundLineAt -gt $soundSetAt -and
    $sizeCountAt -ge 0 -and $sizeSetAt -gt $sizeCountAt -and $sizeLineAt -gt $sizeSetAt
) 'the sound link and size slider name an unreadable settings file: StartUp returns the store''s own result, and each control counts the writes before its setter and reports through UnconfirmedSetting'
# The debug-window routes (the lead's round-3 ruling: the Shift-start debug window is on screen). The tray's two routes are
# driven by --preferences-selection-selftest through their real SavePetSpeech; the three host routes run only in a live
# host, so the self-test drives their StartUp helper after the same write and these grade that each caller counts this
# thread's writes before its write and logs through that helper. ORDER is asserted, from comment-stripped slices.
$r3Stops = @("`n        private ", "`n        internal ", "`n        public ")
$r3Tray = Remove-LineComments $contextMenuSource
$r3TraySave = Get-MethodBody $r3Tray 'private static string SavePetSpeech(Func<LocalData, bool> save)' $r3Stops
$r3TrayCount = $r3TraySave.IndexOf('int attemptsBefore = data != null ? data.SaveAttempts : 0;')
# Each call is anchored on its name, and the mix and staged calls on their negation too, here and below: the calls'
# arguments and the tray's result belong to older assertions (w2-hostrt-a, stale-pet-xml) whose rows mutate them, and
# a full-line anchor here would fail first on those mutants. The "if (!" stays, so an inverted condition fails here.
$r3TrayCall = $r3TraySave.IndexOf('save(data)')
$r3TrayText = $r3TraySave.IndexOf('failure = data != null ? data.DescribeSaveFailureSince(failure, attemptsBefore) : failure;')
$r3TrayLog = $r3TraySave.IndexOf('StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.error, failure);')
Assert-True ($r3TrayCount -ge 0 -and $r3TrayCall -gt $r3TrayCount -and $r3TrayText -gt $r3TrayCall -and $r3TrayLog -gt $r3TrayText) (
    'the tray speech save names an unreadable settings file: it counts the writes before the save and logs its line through DescribeSaveFailureSince')
$r3Mix = Get-MethodBody $startUpCodeHost 'private void PersistMix()' $r3Stops
$r3MixCount = $r3Mix.IndexOf('int attemptsBefore = Program.MyData.SaveAttempts;')
$r3MixCall = $r3Mix.IndexOf('if (!Program.MyData.PersistObservedPetMix(')
$r3MixLog = $r3Mix.IndexOf('AddDebugInfo(DEBUG_TYPE.error, MixSaveFailureText(Program.MyData, attemptsBefore));')
Assert-True ($r3MixCount -ge 0 -and $r3MixCall -gt $r3MixCount -and $r3MixLog -gt $r3MixCall) (
    'the on-screen mix save names an unreadable settings file: PersistMix counts the writes before its save and logs MixSaveFailureText')
$r3Load = Get-MethodBody $startUpCodeHost 'internal static void LoadActivePet(' $r3Stops
$r3LoadCount = $r3Load.IndexOf('int commitAttemptsBefore = Program.MyData != null ? Program.MyData.SaveAttempts : 0;')
$r3LoadCall = $r3Load.IndexOf('persisted = ActiveCompanionSource.Commit(')
$r3LoadLog = $r3Load.IndexOf('if (!persisted) AddDebugInfo(DEBUG_TYPE.warning, Program.MyData.DescribeSaveFailureSince(persistWarning, commitAttemptsBefore));')
Assert-True ($r3LoadCount -ge 0 -and $r3LoadCall -gt $r3LoadCount -and $r3LoadLog -gt $r3LoadCall) (
    'the startup pet commit names an unreadable settings file: LoadActivePet counts the writes before Commit and logs its warning through DescribeSaveFailureSince')
$r3Stage = Get-MethodBody $startUpCodeHost 'public bool LoadNewXMLFromString(' $r3Stops
$r3StageCount = $r3Stage.IndexOf('int stagedAttemptsBefore = Program.MyData.SaveAttempts;')
$r3StageCall = $r3Stage.IndexOf('if (!Program.MyData.TrySetPetAssets(strXml,')
$r3StageThrow = $r3Stage.IndexOf('throw new IOException(StagedPetSaveFailureText(Program.MyData, stagedAttemptsBefore));')
$r3StageLog = $r3Stage.IndexOf('AddDebugInfo(DEBUG_TYPE.error, "Could not activate the staged pet: " + ex.Message);')
Assert-True ($r3StageCount -ge 0 -and $r3StageCall -gt $r3StageCount -and $r3StageThrow -gt $r3StageCall -and $r3StageLog -gt $r3StageThrow) (
    'the staged-pet write names an unreadable settings file: it counts the writes before TrySetPetAssets and its refusal carries StagedPetSaveFailureText to the debug line')

# UninstallPet is contained by the one library rule (RA-315): the last inline copy of the containment F337
# folded into CompanionProvenance.SafeLibraryDirectory kept accepting what the install and download paths
# refused. ARGUMENT: the shared helper is called with the id, and the inline StartsWith test is gone.
$uninstallPetBody = Get-MethodBody $companionsPaneCodeHost 'private void UninstallPet(string id, string name)' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($uninstallPetBody.Length -gt 0) 'UninstallPet was located'
Assert-True (
    $uninstallPetBody -cmatch 'CompanionProvenance\.SafeLibraryDirectory\(id, library\)' -and
    $uninstallPetBody -cnotmatch 'StartsWith\(root \+ Path\.DirectorySeparatorChar'
) 'UninstallPet contains the delete through CompanionProvenance.SafeLibraryDirectory, not an inline copy of the rule'

# ModuleHost publishes its loaded set as an immutable snapshot (RA-276): Modules is read off the UI thread
# by CompanionHost.PlaySound's permission lookup while LoadFrom may still be adding, and a LINQ projection
# over the mutable list could see a growth mid-enumeration. ARGUMENT: the getter returns the snapshot and
# never projects the live list.
$moduleHostCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Plugins\ModuleHost.cs') -Raw)
Assert-True (
    $moduleHostCode -cmatch 'public IReadOnlyList<IModule> Modules \{ get \{ return _snapshot; \} \}' -and
    $moduleHostCode -cnotmatch 'Modules \{ get \{ return _loaded\.Select' -and
    ([regex]::Matches($moduleHostCode, 'PublishSnapshot\(\);')).Count -eq 2
) 'ModuleHost.Modules answers from a snapshot republished after every add and on shutdown, never from the live list'

# A claimed styled line keeps its SpeechStyle when a voice module re-shows it (RA-275): the styled Say hands
# the style to the offer, and the pending bubble draws with it on both the targeted and the broadcast path.
# ARGUMENT asserted at all three sites; the plain two-argument offer is refused in the styled Say. No
# headless check can draw a bubble (it needs a FormCompanion), so the source is the layer that sees this.
$styledSayBody = Get-MethodBody $petHostCodeHost 'public void Say(ICompanion pet, string text, SpeechStyle style)' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True (
    $styledSayBody.Length -gt 0 -and
    $styledSayBody -cmatch 'RaiseSpeechRequest\(p\.Pet, text, style\)' -and
    $styledSayBody -cnotmatch 'RaiseSpeechRequest\(p\.Pet, text\)' -and
    $showBubbleBody -cmatch 'SayWithDwell\(_text, dwell, _style\)' -and
    $showBubbleBody -cmatch 'ShowBubbleOnAll\(_text, dwell, _style\)'
) 'a styled line offered to the speech chain keeps its style through the host-supplied ShowBubble'
# ---- lane burn/petstudio ----
# (invariants added by lane burn/petstudio go directly below this line)

# RA-145: a rejected re-parse has no graph, so the behaviour timeline is not resynced against its empty node
# list. The RULE (nothing is dropped without a graph) is pinned as a pure function in --module-selftest=petstudio;
# this is the WIRING, which only the window knows, in both of its halves: RenderMap hands the report's validity
# to Resync, and it clears and rebuilds the map's node dictionary only inside the valid branch, so the last
# accepted graph stands while the text is rejected. Each half alone saves the author's chain, and both are
# asserted so neither can rot unseen behind the other.
$petStudioModuleCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\PetStudio\PetStudioModule.cs') -Raw)
$timelinePaneCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\PetStudio\TimelinePane.cs') -Raw)
$renderMapBody = Get-MethodBody $petStudioWindowCode 'private int RenderMap(PetReport report)' `
    @("`n        private ", "`n        internal ")
$loadConvertedBody = Get-MethodBody $petStudioWindowCode `
    'private void LoadConvertedIntoEditor(ConversionResult result, string name, string extra)' `
    @("`n        private ", "`n        internal ")
$runDebugPetBody = Get-MethodBody $petStudioWindowCode 'private bool RunDebugPet(string debugXml)' `
    @("`n        private ", "`n        internal ")
$openAsyncBody = Get-MethodBody $petStudioModuleCode 'private System.Threading.Tasks.Task<string> OpenAsync()' `
    @("`n        private ", "`n        internal ", "`n        public ")
$timelineRunBody = Get-MethodBody $timelinePaneCode 'private async void Run()' `
    @("`n        private ", "`n        internal ")
Assert-True (
    $renderMapBody.Length -gt 0 -and $loadConvertedBody.Length -gt 0 -and $runDebugPetBody.Length -gt 0 -and
    $openAsyncBody.Length -gt 0 -and $timelineRunBody.Length -gt 0
) 'RenderMap, LoadConvertedIntoEditor, RunDebugPet, OpenAsync and TimelinePane.Run could be sliced out for inspection'
Assert-True (
    ($renderMapBody -cmatch '_timeline\.Resync\(report\.IsValid\)') -and
    ($renderMapBody -cnotmatch 'Resync\((true|false)\)') -and
    ($renderMapBody -cmatch '(?s)if \(report\.IsValid\)\s*\{[^}]*_nodesById\.Clear\(\);') -and
    ($renderMapBody -cnotmatch '(?s)_nodesById\.Clear\(\);.*if \(report\.IsValid\)')
) 'a rejected re-parse does not resync the timeline: RenderMap hands Resync the report''s validity and clears the node dictionary only inside the valid branch (RA-145)'

# RA-140: a close overtakes everything in flight. ORDER inside the Closed handler: the flag first, then the
# generation bump and the rerun cleared, before the timers stop; and the three continuations that can land in a
# closed window -- the analysis, the conversion, the chain build -- each test the flag before touching it.
Assert-True (
    ($ctorBody -cmatch '(?s)Closed \+= delegate\s*\{\s*_closed = true;\s*Interlocked\.Increment\(ref _analyzeGeneration\);\s*_analyzeRerun = false;\s*_analyzeRerunPrefix = null;\s*_playTimer\.Stop\(\);') -and
    ($beginAnalyzeBody -cmatch '(?s)^private async void BeginAnalyze\(string statusPrefix\)\s*\{\s*if \(_closed\) return;') -and
    ($loadConvertedBody -cmatch '(?s)^private void LoadConvertedIntoEditor\([^)]*\)\s*\{\s*if \(_closed\) return;') -and
    ($runDebugPetBody -cmatch '(?s)^private bool RunDebugPet\(string debugXml\)\s*\{\s*if \(_closed\) return false;.*SpawnPreview\(')
) 'closing the studio overtakes the analysis in flight (flag first, generation bumped, rerun cleared) and the analysis, the conversion and the chain build each refuse a closed window (RA-140)'

# RA-133: the chain build (two validating parses, each an XSD compile and a full GDI+ decode of the sheet, and a
# whole-document serialize) runs on a pool thread: BuildDebugXml is called exactly once in the pane, inside the
# awaited Task.Run behind the single-flight gate, and the preview is spawned only after the await.
Assert-True (
    ([regex]::Matches($timelinePaneCode, 'BehaviourChain\.BuildDebugXml\(').Count -eq 1) -and
    ($timelineRunBody -cmatch '(?s)Interlocked\.CompareExchange\(ref _buildInFlight, 1, 0\).*await Task\.Run\(delegate\s*\{[^}]*BehaviourChain\.BuildDebugXml\(') -and
    ($timelineRunBody -cmatch '(?s)await Task\.Run\(.*_runDebugPet\(built\)')
) 'Run chain compiles the debug pet on a pool thread: BuildDebugXml is called once in the pane, inside the awaited Task.Run behind the single-flight gate, and the preview is spawned only after the await (RA-133)'

# RA-142: the zip import refuses a second import BEFORE its picker, as the folder import and Open do, and still
# after it (the modal dialog pumps messages, so a conversion can start while it is open).
Assert-True (
    $importZipBody -cmatch '(?s)^private async void ImportShimejiZip\(\)\s*\{\s*if \(_importing\) \{ SetStatus\(StillConverting\); return; \}\s*var dlg = new Microsoft\.Win32\.OpenFileDialog.*ShowDialog\(this\)[^;]*;\s*if \(_importing\) \{ SetStatus\(StillConverting\); return; \}'
) 'the zip import refuses a second import before its picker and again after it (RA-142)'

# RA-138: the settings pane's status beside "Open Companion Studio" comes from the open's outcome, never from a
# constant. OpenStatus is pinned as a pure function in --module-selftest=petstudio; this is the wiring.
Assert-True (
    ($openAsyncBody -cmatch 'OpenStatus\(TryOpen\(out failureCategory\), failureCategory\)') -and
    ($openAsyncBody -cnotmatch 'Task\.FromResult\("')
) 'reports a failed open on the pane: OpenAsync routes TryOpen''s outcome through OpenStatus and carries no constant status text (RA-138)'

# F161 / RA-147: no PetStudio member carries two <summary> blocks. The compiler merges consecutive summaries
# silently and IntelliSense shows the first, so the stranded one is the one that gets lost; two of them sat on
# SweepAgeHours and one on CanPlayOnPreview. Over the RAW text, since the comments are the subject.
$petStudioSourceFiles = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'modules\PetStudio') -Filter '*.cs' -File)
$petStudioSummaries = 0
$petStudioStackedSummaries = 0
foreach ($petStudioFile in $petStudioSourceFiles) {
    $petStudioRaw = Get-Content -LiteralPath $petStudioFile.FullName -Raw
    $petStudioSummaries += [regex]::Matches($petStudioRaw, '/// <summary>').Count
    $petStudioStackedSummaries += [regex]::Matches($petStudioRaw, '</summary>[ \t]*\r?\n[ \t]*/// <summary>').Count
}
Assert-True ($petStudioSourceFiles.Count -ge 5 -and $petStudioSummaries -gt 20) (
    "the PetStudio sources carry countable <summary> blocks ($petStudioSummaries in $($petStudioSourceFiles.Count) files)")
Assert-True ($petStudioStackedSummaries -eq 0) (
    "no PetStudio member carries two <summary> blocks: a summary is never stacked directly on another (found $petStudioStackedSummaries; F161, RA-147)")
# ---- lane burn/tools ----
# (invariants added by lane burn/tools go directly below this line)

# THE CONVERTER CLI'S SHAPES. tools\ShimejiConvert\Program.cs has no self-test of its own (the selftest
# verb runs the engine's suites), so what the burn-down changed in it is pinned here, method-scoped and
# comment-stripped, asserting the ARGUMENT or the ORDER and the absence of the old shape.
$burnToolsCliCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'tools\ShimejiConvert\Program.cs') -Raw)

# RA-368: reloop rejects 1.1 -- the version it stamps itself -- and used to say "not one this migration
# understands" about its own output. SkipOrStranded names `reground` for it, like every other verb.
$burnToolsReloopBody = Get-MethodBody $burnToolsCliCode 'private static int Reloop(string petsDirectory, string bundlesDirectory)'
Assert-True ($burnToolsReloopBody.Length -gt 0) 'Program.Reloop exists and could be sliced out for inspection'
Assert-True ($burnToolsReloopBody -cmatch 'SkipOrStranded\(root\.Header\.Version\)' -and
    $burnToolsReloopBody -cnotmatch 'not one this migration understands') (
    "reloop's version skip goes through SkipOrStranded, which names the verb for the rung, not a message of its own")

# RA-369: the shape test admits only taskbar/window-bottom edges, so none of the three situations can be
# present; the "already has this edge" loop and its "added nothing" bail could never run and their comment
# credited them with the version gate's idempotence. Positive control: the three edges are still added.
$burnToolsRegroundBody = Get-MethodBody $burnToolsCliCode 'private static int Reground(string petsDirectory)'
Assert-True ($burnToolsRegroundBody.Length -gt 0) 'Program.Reground exists and could be sliced out for inspection'
Assert-True ($burnToolsRegroundBody -cmatch 'foreach \(string situation in situations\)\s*edges\.Add\(new XmlData\.NextNode' -and
    $burnToolsRegroundBody -cnotmatch 'bool already') (
    'reground adds the three situations unconditionally after its shape test; the unreachable already-present guard is gone')

# RA-370: one array. PetGraph.ReservedEntryPointNames is the declaration (the fix/deadcode invariant below
# compares it with the loader); the CLI used to carry a fourth literal copy that neither drift gate read.
# The needle is the two-name HEAD of the literal, not all four names: a copy keeps its head, and the
# fix/deadcode mutation that drops "sync" from the declaration must reach ITS assertion below instead of
# failing this WITNESS first (Assert-True throws, so the first failure is the only one reported).
$burnToolsReservedLiteral = '"fall",\s*"drag"'
$burnToolsPetGraphCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'tools\ShimejiConvert.Engine\PetGraph.cs') -Raw)
$burnToolsEmitterCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'tools\ShimejiConvert.Engine\Emit\PetEmitter.cs') -Raw)
$burnToolsEngineCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'tools\ShimejiConvert.Engine\Engine.cs') -Raw)
Assert-True ($burnToolsPetGraphCode -cmatch $burnToolsReservedLiteral) (
    'WITNESS: PetGraph.cs still declares the reserved names as a literal whose head is "fall", "drag"')
Assert-True (($burnToolsCliCode -cnotmatch $burnToolsReservedLiteral) -and
    ($burnToolsEmitterCode -cnotmatch $burnToolsReservedLiteral) -and
    ($burnToolsEngineCode -cnotmatch $burnToolsReservedLiteral)) (
    'no literal copy of the reserved animation names outside PetGraph: Program.cs, PetEmitter.cs and Engine.cs read the one array')

# RA-372: the fixed-point diagnostic is set exactly when the pet is valid and does not round-trip, and both
# convert verbs printed the engine's reason under `if (!r.Valid)` alone.
$burnToolsConvertBody = Get-MethodBody $burnToolsCliCode 'private static int ConvertVerb('
$burnToolsConvertBundleBody = Get-MethodBody $burnToolsCliCode 'private static int ConvertBundleVerb('
Assert-True ($burnToolsConvertBody.Length -gt 0 -and $burnToolsConvertBundleBody.Length -gt 0) (
    'both convert verbs exist and could be sliced out for inspection')
Assert-True ($burnToolsConvertBody -cmatch 'PrintConversionError\(r\)' -and
    $burnToolsConvertBundleBody -cmatch 'PrintConversionError\(r\)' -and
    $burnToolsConvertBody -cnotmatch 'if \(!r\.Valid\) Console\.Error\.WriteLine' -and
    $burnToolsConvertBundleBody -cnotmatch 'if \(!r\.Valid\) Console\.Error\.WriteLine') (
    "both convert verbs print the engine's reason whenever it has one, not only when the validator refused")

# N-deadcode-03: the serialise / re-validate / reachability / write tail is one helper, and every migration
# verb goes through it. Positive control first: the helper does each of the four things.
$burnToolsCommitBody = Get-MethodBody $burnToolsCliCode 'private static bool CommitMigratedPet('
Assert-True ($burnToolsCommitBody -cmatch 'TryValidate\(' -and $burnToolsCommitBody -cmatch 'Analyze\(' -and
    $burnToolsCommitBody -cmatch 'WritePetXmlPreservingEncoding\(path, outXml\)') (
    'CommitMigratedPet serialises, re-validates, proves reachability and then writes with the encoding preserved')
$burnToolsMigrationVerbs = @('Reweight', 'Rebalance', 'Rejump', 'Reclimb', 'RestSplit', 'Dedupe', 'Undirect', 'Reloop', 'Reground')
$burnToolsVerbsMissingCommit = @()
$burnToolsVerbsWritingDirectly = @()
foreach ($burnToolsVerb in $burnToolsMigrationVerbs) {
    $burnToolsVerbBody = Get-MethodBody $burnToolsCliCode ('private static int ' + $burnToolsVerb + '(')
    if ($burnToolsVerbBody.Length -eq 0 -or $burnToolsVerbBody -cnotmatch 'CommitMigratedPet\(path, root, out commitFailure\)') {
        $burnToolsVerbsMissingCommit += $burnToolsVerb
    }
    if ($burnToolsVerbBody -cmatch 'WritePetXmlPreservingEncoding\(') { $burnToolsVerbsWritingDirectly += $burnToolsVerb }
}
Assert-True ($burnToolsVerbsMissingCommit.Count -eq 0 -and $burnToolsVerbsWritingDirectly.Count -eq 0) (
    'every migration verb commits through CommitMigratedPet and none writes the file itself (missing: ' +
    ($burnToolsVerbsMissingCommit -join ',') + '; direct writers: ' + ($burnToolsVerbsWritingDirectly -join ',') + ')')

# The mount-prefix item's reclimb half: the rung used to write repeatfrom 0 on every surface pose while
# lengthening the repeat, so the rung that fixed reach was also the one that flattened a mount. It keeps
# the value the sequence carries and feeds the solver that same value.
$burnToolsReclimbBody = Get-MethodBody $burnToolsCliCode 'private static int Reclimb(string petsDirectory)'
Assert-True ($burnToolsReclimbBody.Length -gt 0) 'Program.Reclimb exists and could be sliced out for inspection'
Assert-True ($burnToolsReclimbBody -cmatch 'SurfaceRepeatForReach\(frames, repeatFrom\)' -and
    $burnToolsReclimbBody -cnotmatch 'RepeatFromFrame = 0;') (
    'reclimb keeps the repeatfrom a sequence carries and solves the reach around it, instead of flattening a mount prefix to 0')

# RA-333: THE TEMPLATE'S OWN INSTRUCTIONS. Raw text, not comment-stripped, because the doc block IS a
# comment: it told a new author to add the self-test flag to run-gate.ps1 and build.yml, two files that
# stopped carrying a flag list on 2026-09-17, and template.json named a flag shape the host never parsed.
$burnToolsTemplateSource = Get-Content -LiteralPath (
    Join-Path $repoRoot 'templates\desktop-ai-companion-module\SampleModule.cs') -Raw
$burnToolsTemplateDoc = [regex]::Match($burnToolsTemplateSource,
    '(?s)/// The module''s self-test, reached by REFLECTION.*?public static bool SelfTest\(')
$burnToolsTemplateJson = Get-Content -LiteralPath (
    Join-Path $repoRoot 'templates\desktop-ai-companion-module\.template.config\template.json') -Raw
Assert-True ($burnToolsTemplateDoc.Success -and $burnToolsTemplateDoc.Value.Length -gt 0) (
    "the template's self-test doc block exists and could be sliced out for inspection")
Assert-True ($burnToolsTemplateDoc.Value -cmatch 'Test-ModuleSelfTests\.ps1' -and
    $burnToolsTemplateDoc.Value -cnotmatch 'then add that flag to tests\\run-gate\.ps1') (
    'the template''s self-test doc block sends an in-tree author to Test-ModuleSelfTests.ps1 ($Covered), not to the retired run-gate.ps1/build.yml flag lists')
Assert-True ($burnToolsTemplateJson -cmatch '--module-selftest=<id>' -and
    $burnToolsTemplateJson -cnotmatch '\(--<id>-selftest\)') (
    'template.json names the self-test flag as --module-selftest=<id>, the shape the host parses')
# ---- lane burn/remembrance ----
# (invariants added by lane burn/remembrance go directly below this line)

# EVERY SETTINGS WRITE A REMEMBRANCE PANE ACTION MAKES REPORTS ITS RESULT. IModuleSettings.Save() reports
# a failed write by returning false, never by throwing, and seven Save() calls in six user-triggered
# Remembrance actions once discarded that bool and answered with a tick (RA-157): a user who had waited out a
# multi-hundred-megabyte Whisper download read "✓ Whisper is ready" over paths that were gone at the next
# launch. The module now routes every such write through TrySaveSettings, whose false becomes the action's
# answer and one log line. In the pane as it is now (the dialog-opening Browse actions that count included
# went with lane feature/layout-remembrance), AdoptWhisperPaths is the call the Whisper card's "Set up
# Whisper for me…" and "Refresh local models" adopt a pair through, and the module self-test drives it over
# a store whose Save fails (SelfCheckSaveReporting). Every other caller needs the machine's own install or a
# server: the pane's first-open fills (AutoDetectWhisperOnce reads a Whisper already on disk,
# AutoDiscoverModelsOnce asks Ollama), the Ollama card's "Refresh local models" and "Download that model",
# and the cloud card's "Refresh cloud models". So this pins the SHAPE for them: no line of the comment-stripped
# file is a bare `_settings.Save();` whose bool goes nowhere. The pane's own Save keeps `bool ok =
# _settings.Save();`, and the self-test's `linkModule._settings.Save();` is another object's handle; neither
# is a line-start `_settings.Save();`. The positive control is the helper's own definition, so a renamed or
# deleted helper cannot pass as "nothing discards".
$remembranceModuleCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\Remembrance\RemembranceModule.cs') -Raw)
Assert-True ($remembranceModuleCode.Length -gt 0 -and
    $remembranceModuleCode -cmatch 'private bool TrySaveSettings\(string what, out string notPersisted\)') (
    'RemembranceModule.cs could be read and defines TrySaveSettings, the one Save() its actions call')
$discardedRemembranceSaves = [regex]::Matches($remembranceModuleCode, '(?m)^[ \t]*_settings\.Save\(\);[ \t]*$').Count
Assert-True ($discardedRemembranceSaves -eq 0) (
    "no Remembrance pane action discards a Save() result (found $discardedRemembranceSaves bare _settings.Save() statements)")
# ---- lane feature/remembrance-2 ----
# (invariants added by lane feature/remembrance-2 go directly below this line)

# THE TRANSCRIPTION VALIDATE'S CLIP IS THE LENGTH ITS ANSWER NAMES. "Validate" runs the pair on screen through
# WhisperInstaller.TryVerify with a two-second clip (32000 samples at 16 kHz), and answers "ran <model> on a
# 2-second test clip". The module self-test stands the run in for, because a self-test never spawns a child (the
# pipe-drain block above says why), so it can see the length the Validate HANDS OVER and not the clip TryVerify
# then builds: a TryVerify that went back to its fixed one second of silence passed every runtime check while the
# answer claimed two. So this pins the ARGUMENT: the silence is built from the clip length handed in, and the old
# fixed length is gone from the method. The positive control is the parameter with its one-second default, which
# keeps the installer's own call (no length) the check it always was.
$tryVerifyBody = Get-MethodBody $installerCode 'public static bool TryVerify('
Assert-True ($tryVerifyBody.Length -gt 0 -and $tryVerifyBody -cmatch 'out string detail, int clipSamples = 16000\)') (
    'WITNESS TryVerify takes a clip length, one second when the caller names none, and could be sliced out')
Assert-True ($tryVerifyBody -cmatch 'WavAudio\.FromPcm\(new short\[clipSamples\], 16000, 1\)' -and
    $tryVerifyBody -cnotmatch 'new short\[16000\]') (
    'clip length honoured: the install check builds its silence from the length it was handed, not a fixed second')

# "TRANSCRIBE A WAV FILE..." RAISES remembrance.busy FOR ITS RUN. The aibrain-standdown lane reads that flag to keep
# its own model off the GPU while this module runs whisper-cli, and the module self-test drives every other span
# (the stop path, both Validates, "Summarize a transcript...") through stand-ins. This one opened a WinForms file
# dialog before it ran anything, which a headless self-test could not get past, so its ORDER was pinned here; since
# N-audit-1106-282 it takes the host's picker and the module self-test presses it too, and this keeps the half that
# press does not reach: the span is raised on the UI thread before the background run starts, and cleared in that
# run's finally, so a whisper-cli that throws still clears it. The positive control is the run itself going through
# the TranscribeWav seam.
$transcribeExistingBody = Get-MethodBody $remembranceModuleCode 'private string TranscribeExisting('
Assert-True ($transcribeExistingBody.Length -gt 0 -and
    $transcribeExistingBody -cmatch 'TranscribeWav\(wav, transcript, whisperExe, model, name, null, null, out did\)') (
    'WITNESS Transcribe a WAV file runs whisper-cli through the TranscribeWav seam, and could be sliced out')
$manualSpanAt = $transcribeExistingBody.IndexOf('BusySpan busy = Busy(BusyTranscribing);', [StringComparison]::Ordinal)
$manualRunAt = $transcribeExistingBody.IndexOf('Task.Run(', [StringComparison]::Ordinal)
$manualClearAt = $transcribeExistingBody.IndexOf('finally { busy.Dispose(); }', [StringComparison]::Ordinal)
Assert-True ($manualSpanAt -ge 0 -and $manualRunAt -gt $manualSpanAt -and $manualClearAt -gt $manualRunAt) (
    'manual transcription busy: Transcribe a WAV file raises remembrance.busy before its run and clears it in the run''s finally')
# ---- lane burn/scripts-pack ----
# (invariants added by lane burn/scripts-pack go directly below this line)

# CI RUNS THE MODULE SELF-TESTS AFTER A RED PRODUCT SELF-TEST STEP. build.yml's module self-test step ran
# under GitHub Actions' default success() condition, so one failed host self-test skipped all seven module
# suites and the same push had to be made twice to learn about a broken module (RA-001; before F397 four of
# those suites sat inside the product step, whose failures are collected). The step carries an `if:` keyed
# on the BUILD step's outcome, and the build step carries the id it reads; `always()` is not the answer,
# because Test-ModuleSelfTests.ps1 throws without a build. Sliced per step like the release.yml check under
# the fix/scripts anchor: one slice from each `- name:` to the next, comment lines dropped, the ARGUMENT of
# the if: asserted and not the presence of one. Positive control first: both steps are still there to judge.
$buildWorkflowText = Get-Content -LiteralPath (Join-Path $repoRoot '.github\workflows\build.yml') -Raw -Encoding UTF8
$buildWorkflowSteps = @([regex]::Split($buildWorkflowText, '(?m)^      - name:') | Select-Object -Skip 1 |
    ForEach-Object { $_ -replace '(?m)^[ \t]*#.*$', '' })
$buildStepSlices = @($buildWorkflowSteps | Where-Object { $_ -cmatch '\A Build Release x64 and the portable ZIP' })
$moduleSelfTestSlices = @($buildWorkflowSteps | Where-Object { $_ -cmatch "\A Run each module's own self-test" })
Assert-True ($buildStepSlices.Count -eq 1 -and $moduleSelfTestSlices.Count -eq 1) (
    "build.yml has one build step and one module self-test step to judge (found $($buildStepSlices.Count) and $($moduleSelfTestSlices.Count))")
$moduleSelfTestCondition = '        if: ${{ !cancelled() && steps.build.outcome == ''success'' }}'
Assert-True (($buildStepSlices[0] -cmatch '(?m)^        id: build\s*$') -and
             ($moduleSelfTestSlices[0] -cmatch ('(?m)^' + [regex]::Escape($moduleSelfTestCondition) + '\s*$'))) (
    "build.yml's module self-test step runs whenever the build step succeeded, red product self-tests or not (RA-001)")

# Each workflow selects the inherited settings only for a runner that accepts the switch.
function Test-CiStepLine($Steps, [string]$StepName, [string]$Line) {
    $step = @($Steps | Where-Object { $_ -cmatch ('\A ' + [regex]::Escape($StepName) + '\r?\n') })
    return $step.Count -eq 1 -and [regex]::Matches($step[0], '(?m)^' + [regex]::Escape($Line) + '\r?$').Count -eq 1
}
$ciReleaseSteps = @([regex]::Split((Get-Content -Raw -LiteralPath (Join-Path $repoRoot '.github\workflows\release.yml')),
    '(?m)^      - name:') | Select-Object -Skip 1 | ForEach-Object { $_ -replace '(?m)^[ \t]*#.*$', '' })
$ciRunLine = '          try { $output = @(& .\tests\Invoke-SelfTests.ps1 -ExecutablePath $exe -OutputRoot $outputRoot -UseCiInheritedEnvironment) }'
Assert-True (Test-CiStepLine $buildWorkflowSteps 'Run product self-tests' $ciRunLine) (
    'build.yml requests the inherited environment in the product self-test step')
Assert-True (Test-CiStepLine $buildWorkflowSteps "Run each module's own self-test" '        run: .\tests\Test-ModuleSelfTests.ps1 -UseCiInheritedEnvironment') (
    'build.yml requests the inherited environment in the module self-test step')
Assert-True (Test-CiStepLine $buildWorkflowSteps 'Check the module template still scaffolds a module that builds' '        run: .\packaging\Test-ModuleTemplate.ps1 -UseCiInheritedEnvironment') (
    'build.yml requests the inherited environment in the template self-test step')

# Match the executable block directly inside the release foreach. All its other scripts take no switch.
$ciReleaseTest = @($ciReleaseSteps | Where-Object { $_ -cmatch '\A Test the build being released\r?\n' })
$ciForeach = '(?m)^          foreach \(\$checkScript in @\(''tests\\Test-ModuleSelfTests\.ps1'', [^)]*\)\) \{\r?\n'
$ciDispatch = @(
    '            try {'
    '              if ($checkScript -ceq ''tests\Test-ModuleSelfTests.ps1'') {'
    '                & (Join-Path $PWD.Path $checkScript) -UseCiInheritedEnvironment'
    '              } else {'
    '                & (Join-Path $PWD.Path $checkScript)'
    '              }'
    '            }'
) | ForEach-Object { [regex]::Escape($_) }
Assert-True ($ciReleaseTest.Count -eq 1 -and
    [regex]::Matches($ciReleaseTest[0], $ciForeach + ($ciDispatch -join '\r?\n') + '\r?$').Count -eq 1) (
    'release.yml passes the inherited environment switch only to the module self-tests in its script loop')

# Inspect direct destinations and the module runner's literal-bound variable. This source check
# omits provider-qualified Environment:: paths, Rename/Copy/Move-Item destinations in Env:,
# typed or multiple-assignment left sides, indirect .NET calls, command aliases, splats,
# wildcard paths and arbitrary computed names. It also omits paths supplied by pipeline input.
$ciPolicyName = 'DESKTOP_AI_COMPANION_(?:DATA_ROOT|SELFTEST_NO_REAL_INPUT)'
function Test-CiPolicyName($Expression, $NameBinding) {
    if ($Expression -is [Management.Automation.Language.StringConstantExpressionAst]) {
        return $Expression.Value -match ('^' + $ciPolicyName + '\z')
    }
    return $null -ne $NameBinding -and $Expression -is [Management.Automation.Language.VariableExpressionAst] -and
        $Expression.VariablePath.UserPath -eq 'noRealInputVariable'
}
function Get-CiPolicyWrites($Syntax) {
    $nameBinding = $Syntax.EndBlock.Statements | Where-Object {
        $_ -is [Management.Automation.Language.AssignmentStatementAst] -and $_.Operator -eq 'Equals' -and
        $_.Left -is [Management.Automation.Language.VariableExpressionAst] -and $_.Left.VariablePath.UserPath -eq 'noRealInputVariable' -and
        $_.Right -is [Management.Automation.Language.CommandExpressionAst] -and
        $_.Right.Expression -is [Management.Automation.Language.StringConstantExpressionAst] -and
        $_.Right.Expression.Value -match ('^' + $ciPolicyName + '\z')
    }
    $Syntax.FindAll({ param($n)
        if ($n -is [Management.Automation.Language.AssignmentStatementAst]) {
            return $n.Left -is [Management.Automation.Language.VariableExpressionAst] -and
                $n.Left.VariablePath.UserPath -match ('^env:' + $ciPolicyName + '\z')
        }
        if ($n -is [Management.Automation.Language.InvokeMemberExpressionAst]) {
            return $n.Static -and $n.Expression -is [Management.Automation.Language.TypeExpressionAst] -and
                $n.Expression.TypeName.FullName -in @('Environment', 'System.Environment') -and
                $n.Member -is [Management.Automation.Language.StringConstantExpressionAst] -and
                $n.Member.Value -eq 'SetEnvironmentVariable' -and $n.Arguments.Count -in @(2, 3) -and
                (Test-CiPolicyName $n.Arguments[0] $nameBinding)
        }
        if ($n -isnot [Management.Automation.Language.CommandAst] -or $n.GetCommandName() -notmatch
                '^(?:Microsoft\.PowerShell\.Management\\)?(?:Set-Item|Remove-Item|Clear-Item|New-Item|Set-Content)\z') {
            return $false
        }
        # Bind named and positional arguments to their cmdlet parameters without running the command.
        $parameters = [Management.Automation.Language.StaticParameterBinder]::BindCommand($n).BoundParameters
        $separateName = $n.GetCommandName() -match '(?:^|\\)New-Item\z' -and $parameters.ContainsKey('Name')
        foreach ($parameter in @('Path', 'LiteralPath')) {
            if (-not $parameters.ContainsKey($parameter)) { continue }
            $path = $parameters[$parameter].Value
            $paths = if ($path -is [Management.Automation.Language.ArrayLiteralAst]) { $path.Elements } else { $path }
            foreach ($item in $paths) {
                if ($separateName) {
                    if ($item -is [Management.Automation.Language.StringConstantExpressionAst] -and
                        $item.Value -match '^Env:[\\/]?\z' -and
                        (Test-CiPolicyName $parameters['Name'].Value $nameBinding)) { return $true }
                    continue
                }
                if ($item -is [Management.Automation.Language.StringConstantExpressionAst] -and
                    $item.Value -match ('^Env:[\\/]?' + $ciPolicyName + '\z')) { return $true }
                if ($item -is [Management.Automation.Language.ExpandableStringExpressionAst] -and
                    $item.Value -match '^Env:[\\/]?\$(?:\w+|\{\w+\})\z' -and $item.NestedExpressions.Count -eq 1 -and
                    (Test-CiPolicyName $item.NestedExpressions[0] $nameBinding)) { return $true }
            }
        }
        return $false
    }, $true)
}

# Parse the examples as source. Exactly the expected write expressions must come back, in order.
$ciWriteExamples = @(
    '${env:DESKTOP_AI_COMPANION_DATA_ROOT} = "scratch"'
    '$env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT = "1"'
    '[Environment]::SetEnvironmentVariable("DESKTOP_AI_COMPANION_DATA_ROOT", "scratch")'
    '[System.Environment]::SetEnvironmentVariable("DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT", "1", "Process")'
    'Set-Content Env:DESKTOP_AI_COMPANION_DATA_ROOT "scratch"'
    'Set-Content -Value "1" -LiteralPath "Env:\DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT"'
    'Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT'
    '[Environment]::SetEnvironmentVariable($noRealInputVariable, "1", "Process")'
    'Set-Item "Env:$noRealInputVariable" "1"'
    'Clear-Item Env:DESKTOP_AI_COMPANION_DATA_ROOT'
    'New-Item Env:DESKTOP_AI_COMPANION_DATA_ROOT -Value "scratch"'
    'New-Item -Name DESKTOP_AI_COMPANION_DATA_ROOT -Value "scratch" -Path Env:'
    'Clear-Item -LiteralPath Env:OTHER,Env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT'
)
$ciReadExamples = @(
    '$value = ${env:DESKTOP_AI_COMPANION_DATA_ROOT}'
    '$env:DESKTOP_AI_COMPANION_DATA_ROOT_OTHER = "scratch"'
    '[Environment]::GetEnvironmentVariable("DESKTOP_AI_COMPANION_DATA_ROOT", "Process")'
    '[Environment]::SetEnvironmentVariable("OTHER", "DESKTOP_AI_COMPANION_DATA_ROOT")'
    '[Other]::SetEnvironmentVariable("DESKTOP_AI_COMPANION_DATA_ROOT", "scratch")'
    'Get-Content Env:DESKTOP_AI_COMPANION_DATA_ROOT'
    'Set-Content -Value "Env:DESKTOP_AI_COMPANION_DATA_ROOT" -Path note.txt'
    'Set-Item Env:OTHER "Env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT"'
    '[Environment]::GetEnvironmentVariable($noRealInputVariable)'
    '[Environment]::SetEnvironmentVariable($otherVariable, $noRealInputVariable)'
    'Set-Item "Env:$otherVariable" "1"'
    'Set-Item "Env:$noRealInputVariable.other" "1"'
    'Set-Item Env:OTHER "Env:$noRealInputVariable"'
    'New-Item -Path . -Name DESKTOP_AI_COMPANION_DATA_ROOT'
    'New-Item -Path Env: -Name OTHER -Value DESKTOP_AI_COMPANION_DATA_ROOT'
    'Clear-Item -LiteralPath Env:OTHER,Env:ANOTHER'
    'Set-Content Env:DESKTOP_AI_COMPANION_DATA_ROOT.suffix "scratch"'
    'Write-Output "Set-Content Env:DESKTOP_AI_COMPANION_DATA_ROOT"'
    '# ${env:DESKTOP_AI_COMPANION_DATA_ROOT} = "scratch"'
)
$ciExampleBinding = '$noRealInputVariable = "DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT"'
$ciExampleAst = [scriptblock]::Create((@($ciExampleBinding) + $ciWriteExamples + $ciReadExamples) -join [Environment]::NewLine).Ast
$ciExampleWrites = @(Get-CiPolicyWrites $ciExampleAst | ForEach-Object { $_.Extent.Text })
$ciOtherBinding = [scriptblock]::Create('$noRealInputVariable = "OTHER"; [Environment]::SetEnvironmentVariable($noRealInputVariable, "1"); Set-Item "Env:$noRealInputVariable" "1"').Ast
Assert-True (($ciExampleWrites -join ',') -ceq ($ciWriteExamples -join ',') -and @(Get-CiPolicyWrites $ciOtherBinding).Count -eq 0) (
    'The CI policy-write audit identifies direct assignments, environment setters and provider destinations')

# Grade the scope that immediately precedes the analyzer's policy names, excluding examples and test strings.
$ciScopeMatch = [regex]::Match($hardeningOwnSource,
    '(?m)^# omits (?<limits>[^\r\n]*(?:\r?\n# [^\r\n]*)*)\r?\n(?=^\$ciPolicyName = )')
$ciScopeText = $ciScopeMatch.Groups['limits'].Value -replace '\r?\n# ', ' '
$ciNamedLimits = @(
    'provider-qualified Environment:: paths', 'Rename/Copy/Move-Item destinations in Env:',
    'typed or multiple-assignment left sides', 'indirect .NET calls', 'command aliases', 'splats',
    'wildcard paths', 'arbitrary computed names'
)
$ciMissingLimits = @($ciNamedLimits | Where-Object { -not $ciScopeText.Contains($_) })
Assert-True ($ciMissingLimits.Count -eq 0) 'guards-1207: CI policy-write scope names its eight existing limits'

# Use the actual analyzer with a local fixture name. Both WhatIf commands are parsed only.
$ciScopeCounts = @(& {
    $ciPolicyName = 'GUARDS_SCOPE_FIXTURE_ONLY'
    $direct = 'Clear-Item -WhatIf -LiteralPath Env:GUARDS_SCOPE_FIXTURE_ONLY'
    $piped = '''Env:GUARDS_SCOPE_FIXTURE_ONLY'' | Clear-Item -WhatIf'
    foreach ($example in $direct, $piped) {
        $errors = $null
        $syntax = [Management.Automation.Language.Parser]::ParseInput($example, [ref]$null, [ref]$errors)
        $writes = @(Get-CiPolicyWrites $syntax)
        if ($errors.Count -or ($writes.Count -eq 1 -and $writes[0].Extent.Text -cne $example)) { return -1 }
        $writes.Count
    }
})
Assert-True ($ciScopeText.Contains('It also omits paths supplied by pipeline input.') -and
    ($ciScopeCounts -join ',') -ceq '1,0') 'guards-1207: CI write scope names pipeline input with one direct write and zero pipeline writes'

# The template also writes computed names. Its setup loop takes names from one literal table;
# its restore loop uses just the values saved by that setup. Audit that specific provenance.
function Test-CiTemplateHomePolicy($Syntax) {
    $homeAssignments = @($Syntax.FindAll({ param($node)
        if ($node -is [Management.Automation.Language.AssignmentStatementAst]) {
            return $node.Left.Extent.Text -match '^\$templateHomeEnvironment(?:\[|\.|\z)'
        }
        return $node -is [Management.Automation.Language.InvokeMemberExpressionAst] -and
            $node.Expression -is [Management.Automation.Language.VariableExpressionAst] -and
            $node.Expression.VariablePath.UserPath -eq 'templateHomeEnvironment' -and
            $node.Member -is [Management.Automation.Language.StringConstantExpressionAst] -and $node.Member.Value -eq 'Add'
    }, $true))
    if ($homeAssignments.Count -ne 1 -or
        $homeAssignments[0] -isnot [Management.Automation.Language.AssignmentStatementAst] -or
        $homeAssignments[0].Left.Extent.Text -ne '$templateHomeEnvironment' -or
        $homeAssignments[0].Operator -ne 'Equals' -or
        $homeAssignments[0].Right -isnot [Management.Automation.Language.CommandExpressionAst]) { return $false }
    $table = $homeAssignments[0].Right.Expression
    if ($table -is [Management.Automation.Language.ConvertExpressionAst] -and $table.Type.TypeName.FullName -eq 'ordered') {
        $table = $table.Child
    }
    if ($table -isnot [Management.Automation.Language.HashtableAst]) { return $false }
    foreach ($pair in $table.KeyValuePairs) {
        if ($pair.Item1 -isnot [Management.Automation.Language.StringConstantExpressionAst] -or
            $pair.Item1.Value -match ('^' + $ciPolicyName + '\z')) { return $false }
    }
    $helpers = @($Syntax.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.FunctionDefinitionAst] -and
        $_.Name -eq 'Invoke-TemplateDotnetNew' })
    if ($helpers.Count -ne 1) { return $false }
    $body = $helpers[0].Body
    $savedAssignments = @($body.FindAll({ param($node)
        $node -is [Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -match '^\$saved(?:\[|\z)'
    }, $true))
    $loops = @($body.FindAll({ param($node) $node -is [Management.Automation.Language.ForEachStatementAst] -and
        $node.Variable.VariablePath.UserPath -eq 'name' }, $true))
    $setup = @($loops | Where-Object { $_.Condition.Extent.Text -eq '$templateHomeEnvironment.Keys' })
    $restore = @($loops | Where-Object { $_.Condition.Extent.Text -eq '$saved.Keys' })
    if ($setup.Count -ne 1 -or $restore.Count -ne 1 -or $savedAssignments.Count -ne 2 -or
        $savedAssignments[0].Extent.Text -ne '$saved = @{}') { return $false }
    foreach ($loop in @($setup[0], $restore[0])) {
        $reassigned = $loop.Body.Find({ param($node)
            $node -is [Management.Automation.Language.AssignmentStatementAst] -and
                $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and
                $node.Left.VariablePath.UserPath -eq 'name'
        }, $true)
        if ($null -ne $reassigned) { return $false }
    }
    $savedRead = '$saved[$name] = [Environment]::GetEnvironmentVariable($name, ''Process'')'
    $setFromHome = '[Environment]::SetEnvironmentVariable($name, $templateHomeEnvironment[$name], ''Process'')'
    $setFromSaved = '[Environment]::SetEnvironmentVariable($name, $saved[$name], ''Process'')'
    $setupStatements = @($setup[0].Body.Statements | ForEach-Object { $_.Extent.Text })
    $restoreCalls = @($restore[0].Body.FindAll({ param($node)
        $node -is [Management.Automation.Language.InvokeMemberExpressionAst] }, $true) | ForEach-Object { $_.Extent.Text })
    return $setupStatements -contains $savedRead -and $setupStatements -contains $setFromHome -and
        $restoreCalls -contains $setFromSaved
}

# Parse these variants of the same valid setup and restore loops. The fixture never runs.
$ciTemplateLoops = @'
function Invoke-TemplateDotnetNew {
    $saved = @{}
    foreach ($name in $templateHomeEnvironment.Keys) {
        $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $templateHomeEnvironment[$name], 'Process')
    }
    foreach ($name in $saved.Keys) {
        [Environment]::SetEnvironmentVariable($name, $saved[$name], 'Process')
    }
}
'@
$ciLiteralHome = '$templateHomeEnvironment = @{ EXAMPLE_HOME = "fixture" }'
$ciAddHome = '$templateHomeEnvironment.Add("EXAMPLE_HOME", "fixture")'
$ciHomeCandidatesOk = $true
foreach ($case in @(
    @{ Source = $ciLiteralHome; Expected = $true }
    @{ Source = $ciAddHome; Expected = $false }
    @{ Source = $ciLiteralHome + [Environment]::NewLine + $ciAddHome; Expected = $false }
)) {
    $parseErrors = $null
    $syntax = [Management.Automation.Language.Parser]::ParseInput(
        ($case.Source + [Environment]::NewLine + $ciTemplateLoops), [ref]$null, [ref]$parseErrors)
    try {
        $accepted = Test-CiTemplateHomePolicy $syntax
        if ($parseErrors.Count -ne 0 -or $accepted -isnot [bool] -or $accepted -ne $case.Expected) { $ciHomeCandidatesOk = $false }
    } catch {
        Write-Host "Template home candidate '$($case.Source)' raised $($_.Exception.Message)"
        $ciHomeCandidatesOk = $false
    }
}
Assert-True $ciHomeCandidatesOk 'The template home policy audit returns a Boolean for a literal assignment, a lone Add call and both together'

$ciSwitch = @($runnerSyntax.ParamBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -ceq 'UseCiInheritedEnvironment' })
$ciTop = $runnerSyntax.EndBlock.Statements
$ciRefusal = 'if ($UseCiInheritedEnvironment -and -not [string]::Equals($env:GITHUB_ACTIONS, ''true'', [StringComparison]::Ordinal)) { throw ''-UseCiInheritedEnvironment requires GITHUB_ACTIONS=true.'' }'
$ciPreflight = 'if ($UseCiInheritedEnvironment) { Assert-SelfTestInheritedDataRoot -ExecutablePath $ExecutablePath Write-Host ''CI self-tests inherit DESKTOP_AI_COMPANION_DATA_ROOT and DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT from the workflow.'' }'
$ciEnter = 'if (-not $UseCiInheritedEnvironment) { $childEnvironment = Enter-SelfTestChildEnvironment -MarkerDirectory $LogDirectory -ExecutablePath $ExecutablePath }'
$ciExit = 'if (-not $UseCiInheritedEnvironment) { Exit-SelfTestChildEnvironment -State $childEnvironment -KeepData:$anyFailure }'
$ciCalls = @($runnerSyntax.FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] -and
    $n.GetCommandName() -cin @('Enter-SelfTestChildEnvironment', 'Invoke-SelfTestChild', 'Exit-SelfTestChildEnvironment') }, $true))
$ciTry = @($ciTop | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] -and
    $_.Body.Extent.Text.Contains('Invoke-SelfTestChild -ExecutablePath') })
$ciScoped = $false
if ($ciTry.Count -eq 1 -and $null -ne $ciTry[0].Finally -and $ciCalls.Count -eq 3) {
    $ciSetup = @($ciTry[0].Body.Statements | Where-Object { ($_.Extent.Text -replace '\s+', ' ') -ceq $ciEnter })
    $ciRestore = @($ciTry[0].Finally.Statements | Where-Object { ($_.Extent.Text -replace '\s+', ' ') -ceq $ciExit })
    $ciScoped = $ciSetup.Count -eq 1 -and $ciRestore.Count -eq 1 -and $ciCalls[1].GetCommandName() -ceq 'Invoke-SelfTestChild' -and
        $ciSetup[0].Extent.EndOffset -lt $ciCalls[1].Extent.StartOffset -and $ciCalls[1].Extent.EndOffset -lt $ciRestore[0].Extent.StartOffset
}
Assert-True ($ciSwitch.Count -eq 1 -and $ciSwitch[0].StaticType -eq [switch] -and $null -eq $ciSwitch[0].DefaultValue -and
    $ciTop.Count -gt 4 -and $ciTop[0].Extent.Text -ceq 'Set-StrictMode -Version Latest' -and
    ($ciTop[1].Extent.Text -replace '\s+', ' ') -ceq $ciRefusal -and
    $ciTop[3].Extent.Text -ceq '. (Join-Path $PSScriptRoot ''SelfTestChildEnvironment.ps1'')' -and
    ($ciTop[4].Extent.Text -replace '\s+', ' ') -ceq $ciPreflight -and
    @(Get-CiPolicyWrites $runnerSyntax).Count -eq 0 -and $ciScoped) 'Invoke-SelfTests.ps1 refuses the inherited environment outside CI before launch and scopes local setup and restoration'

# Standalone runners launch inside a try whose finally restores local state. Inspect executable
# statements so calls in comments, a reversed condition, or an Enter after the first child cannot pass.
function Test-CiStandaloneScope($Syntax, [string]$Enter, [string]$Exit, [string]$ChildCommand, [int]$ChildCount) {
    $switch = @($Syntax.ParamBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -ceq 'UseCiInheritedEnvironment' })
    $top = $Syntax.EndBlock.Statements
    if ($switch.Count -ne 1 -or $switch[0].StaticType -ne [switch] -or $null -ne $switch[0].DefaultValue -or
        $top.Count -lt 2 -or $top[0].Extent.Text -cne '$ErrorActionPreference = ''Stop''' -or
        ($top[1].Extent.Text -replace '\s+', ' ') -cne $ciRefusal) { return $false }

    $calls = @($Syntax.FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] }, $true))
    $setupCalls = @($calls | Where-Object { $_.GetCommandName() -ieq 'Enter-SelfTestChildEnvironment' })
    $restoreCalls = @($calls | Where-Object { $_.GetCommandName() -ieq 'Exit-SelfTestChildEnvironment' })
    $children = @($calls | Where-Object { $_.Extent.Text.StartsWith($ChildCommand, [StringComparison]::Ordinal) })
    if ($setupCalls.Count -ne 1 -or $restoreCalls.Count -ne 1 -or $children.Count -ne $ChildCount) { return $false }

    $ifs = @($Syntax.FindAll({ param($n) $n -is [Management.Automation.Language.IfStatementAst] }, $true))
    $setup = @($ifs | Where-Object { ($_.Extent.Text -replace '\s+', ' ') -ceq ('if (-not $UseCiInheritedEnvironment) { ' + $Enter + ' }') })
    $restore = @($ifs | Where-Object { ($_.Extent.Text -replace '\s+', ' ') -ceq ('if (-not $UseCiInheritedEnvironment) { ' + $Exit + ' }') })
    if ($setup.Count -ne 1 -or $restore.Count -ne 1) { return $false }
    $run = $setup[0].Parent.Parent
    if ($run -isnot [Management.Automation.Language.TryStatementAst] -or $null -eq $run.Finally -or
        $restore[0].Extent.StartOffset -le $run.Finally.Extent.StartOffset -or $restore[0].Extent.EndOffset -ge $run.Finally.Extent.EndOffset) { return $false }
    foreach ($child in $children) {
        if ($child.Extent.StartOffset -le $setup[0].Extent.EndOffset -or $child.Extent.EndOffset -ge $run.Body.Extent.EndOffset) { return $false }
    }
    return $true
}

$ciModuleAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $testsRoot 'Test-ModuleSelfTests.ps1'), [ref]$null, [ref]$null)
$ciTemplateAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repoRoot 'packaging\Test-ModuleTemplate.ps1'), [ref]$null, [ref]$null)
$ciModuleNotice = 'if ($UseCiInheritedEnvironment) { Assert-SelfTestInheritedDataRoot -ExecutablePath $exe Write-Host ''CI module self-tests inherit DESKTOP_AI_COMPANION_DATA_ROOT and DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT from the workflow.'' }'
$ciTemplateNotice = 'if ($UseCiInheritedEnvironment) { Write-Host ''CI template self-test inherits DESKTOP_AI_COMPANION_DATA_ROOT and DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT from the workflow.'' }'
$ciModuleTop = @($ciModuleAst.EndBlock.Statements | ForEach-Object { $_.Extent.Text -replace '\s+', ' ' })
$ciTemplateTop = @($ciTemplateAst.EndBlock.Statements | ForEach-Object { $_.Extent.Text -replace '\s+', ' ' })
$ciModuleExeAt = [array]::IndexOf($ciModuleTop, '$exe = Join-Path $RepoRoot ''build\DesktopAICompanionPortable\bin\Release\x64\DesktopAICompanion.exe''')
$ciTemplatePreflightAt = [array]::IndexOf($ciTemplateTop, 'Assert-SelfTestInheritedDataRoot -ExecutablePath @($hostExe, $loaderExe)')

$ciChildFunction = @($ciModuleAst.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -ieq 'Invoke-ModuleSelfTest' })
$ciChildPolicy = $false
if ($ciChildFunction.Count -eq 1) {
    $ciChildTry = @($ciChildFunction[0].Body.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] -and
        $_.Body.Extent.Text.Contains('$child = Invoke-SelfTestChild ') })
    if ($ciChildTry.Count -eq 1 -and $null -ne $ciChildTry[0].Finally) {
        $ciBeforeChild = @($ciChildTry[0].Body.Statements | ForEach-Object { $_.Extent.Text -replace '\s+', ' ' })
        $ciAfterChild = @($ciChildTry[0].Finally.Statements | ForEach-Object { $_.Extent.Text -replace '\s+', ' ' })
        $ciChildPolicy = $ciBeforeChild.Count -eq 3 -and
            $ciBeforeChild[0] -ceq 'if (-not $UseCiInheritedEnvironment -and $Id -ine ''blinkingled'') { $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT = ''1'' }' -and
            $ciBeforeChild[1] -ceq '$effectiveInput = $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT' -and
            $ciBeforeChild[2].StartsWith('$child = Invoke-SelfTestChild ', [StringComparison]::Ordinal) -and $ciAfterChild.Count -eq 1 -and
            $ciAfterChild[0] -ceq 'if (-not $UseCiInheritedEnvironment) { if ($null -eq $previousInput) { Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ErrorAction SilentlyContinue } else { $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT = $previousInput } }'
    }
}
Assert-True ($ciModuleExeAt -ge 0 -and $ciModuleTop[$ciModuleExeAt + 1] -ceq $ciModuleNotice -and
    $ciChildPolicy -and @(Get-CiPolicyWrites $ciModuleAst).Count -eq 3 -and
    (Test-CiStandaloneScope $ciModuleAst '$childEnvironment = Enter-SelfTestChildEnvironment -MarkerDirectory $runTemp -ExecutablePath $exe -PreserveRealInput' 'Exit-SelfTestChildEnvironment -State $childEnvironment -KeepData:(-not $runFinished -or $problems.Count -gt 0)' 'Invoke-ModuleSelfTest $id' 2)) (
    'Test-ModuleSelfTests.ps1 preserves both inherited settings in CI through every module child and its finally')
Assert-True ($ciTemplatePreflightAt -ge 0 -and $ciTemplateTop[$ciTemplatePreflightAt + 1] -ceq $ciTemplateNotice -and
    @(Get-CiPolicyWrites $ciTemplateAst).Count -eq 0 -and (Test-CiTemplateHomePolicy $ciTemplateAst) -and
    (Test-CiStandaloneScope $ciTemplateAst '$childEnvironment = Enter-SelfTestChildEnvironment -MarkerDirectory $runTemp -ExecutablePath $loaderExe' 'Exit-SelfTestChildEnvironment -State $childEnvironment -KeepData:$runTempKept' 'Start-Process -FilePath $loaderExe ' 1)) (
    'Test-ModuleTemplate.ps1 preserves both inherited settings in CI through the preflight and loader')

# Closed source policy for these canonical workflows, not YAML parsing or trigger validation. LF/CRLF
# are supported; lone CR, NEL, LS and PS are refused. Outside recognized opaque block bodies, quoted
# tokens and a conservative nonnegative combined count of unquoted []/{} must close on each line.
# Multiline flow is unsupported; plain ASCII key prefixes and leading tag/anchor/alias limits remain.
# MappingLayout lets only an empty value or bare literal | own continuation data. The build retains
# its legacy inline pack form and pre-pack privacy self-test. Release runs privacy self-tests in its test job. Pack/Assemble/Publish
# ordering/if are judged; Assemble/Publish may use continue-on-error. Other steps/scripts are unqualified.
function Test-NuGetMappingLayout([string]$Body, [string[]]$AllowedKeys, [string[]]$RequiredKeys, [int]$IndentWidth) {
    # Only an empty mapping or literal-block header can own more-indented data. A scalar's first line
    # cannot hide a folded shell/run continuation. Callers still judge the values they depend on.
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $prefix = ' ' * $IndentWidth
    $open = $false
    foreach ($line in @($Body -split '\r?\n')) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        if ($line -cmatch ('^' + $prefix + '(?<key>[a-z][a-z0-9-]*):(?<value>(?:[ \t].*)?)$')) {
            $key = $Matches['key']; $value = $Matches['value'].Trim()
            $open = $value.Length -eq 0 -or $value -ceq '|'
            if ($AllowedKeys -cnotcontains $key -or -not $seen.Add($key)) { return $false }
        } elseif (-not $open -or $line -cnotmatch ('^' + $prefix + '  ')) { return $false }
    }
    foreach ($key in $RequiredKeys) { if (-not $seen.Contains($key)) { return $false } }
    return $true
}
function Test-NuGetPhysicalScalars([string]$Text) {
    # Closed lexical precheck: recognized plain |/> block bodies are opaque. Other lines must close
    # quoted tokens and a nonnegative combined unquoted delimiter count. Multiline flow is unsupported.
    # Plain ASCII key-prefix removal needs no space after its colon. Leading tag/anchor/alias markers
    # are refused; tokenStart below defines recognized quotes. This is not YAML nesting or parsing.
    $literalIndent = -1
    foreach ($line in @($Text -split "`n")) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        if ($line -cmatch '^[ \t]*#') { continue }
        $indent = [regex]::Match($line, '^ *').Length
        if ($literalIndent -ge 0 -and $indent -gt $literalIndent) { continue }
        $literalIndent = -1
        $header = [regex]::Match($line, '^(?<indent> *)(?<dash>- )?(?:(?<key>[A-Za-z0-9_-]+):[ \t]*)?(?<value>.*)$')
        $value = $header.Groups['value'].Value
        if ($value.TrimStart() -cmatch '^[!&*]') { return $false }
        $quote = 0; $escaped = $false; $end = $value.Length; $depth = 0
        for ($at = 0; $at -lt $value.Length; $at++) {
            $character = [int][char]$value[$at]
            if ($quote -ne 0) {
                if ($quote -eq 34 -and $escaped) { $escaped = $false; continue }
                if ($quote -eq 34 -and $character -eq 92) { $escaped = $true; continue }
                if ($character -eq $quote) {
                    if ($quote -eq 39 -and $at + 1 -lt $value.Length -and [int][char]$value[$at + 1] -eq 39) { $at++; continue }
                    $quote = 0
                }
            } else {
                if ($character -eq 35 -and ($at -eq 0 -or " `t".Contains([string]$value[$at - 1]))) { $end = $at; break }
                $tokenStart = $at -eq 0 -or [char]::IsWhiteSpace($value[$at - 1]) -or '[{,:'.Contains([string]$value[$at - 1])
                if (($character -eq 39 -or $character -eq 34) -and $tokenStart) { $quote = $character }
                elseif ($character -eq 91 -or $character -eq 123) { $depth++ }
                elseif ($character -eq 93 -or $character -eq 125) {
                    if ($depth -eq 0) { return $false }
                    $depth--
                }
            }
        }
        if ($quote -ne 0 -or $depth -ne 0) { return $false }
        if ($value.Substring(0, $end).Trim() -cmatch '^[|>][+-]?$') {
            $literalIndent = $header.Groups['indent'].Length
            if ($header.Groups['key'].Success) { $literalIndent += $header.Groups['dash'].Length }
        }
    }
    return $true
}
function Get-NuGetWorkflowCode([string]$WorkflowText) {
    if ($WorkflowText -cmatch '\r(?!\n)|[\u0085\u2028\u2029]') { return $null }
    $code = $WorkflowText.TrimStart([char]0xfeff).Replace("`r`n", "`n")
    if (-not (Test-NuGetPhysicalScalars $code)) { return $null }
    $code = $code -replace '(?m)^[ \t]*#.*$', ''
    if ($code -cmatch '(?m)^(?:---|\.\.\.)(?:[ \t].*)?$' -or
        -not (Test-NuGetMappingLayout $code @('name', 'on', 'permissions', 'concurrency', 'jobs') @('on', 'jobs') 0)) { return $null }
    return $code
}
function Test-NuGetPackBody([string]$Body, [bool]$AllowInline) {
    if (-not (Test-NuGetMappingLayout $Body @('shell', 'run') @('shell', 'run') 8) -or
        $Body -cnotmatch '(?m)^        shell: pwsh[ \t]*$') { return $false }
    $lines = @($Body -split '\r?\n')
    $indices = @(for ($index = 0; $index -lt $lines.Count; $index++) { if ($lines[$index] -cmatch '^        run: ') { $index } })
    if ($indices.Count -ne 1) { return $false }
    $runIndex = $indices[0]; $value = $lines[$runIndex].Substring(13).Trim()
    $packCommand = '.\packaging\New-NuGetPackages.ps1 -OutputDirectory dist\nuget'
    if ($value -cne '|') { return $AllowInline -and $value -ceq $packCommand }
    $commands = @()
    for ($index = $runIndex + 1; $index -lt $lines.Count; $index++) {
        if ([string]::IsNullOrWhiteSpace($lines[$index])) { continue }
        if ($lines[$index] -cnotmatch '^          ') { break }
        $commands += $lines[$index].Trim()
    }
    if (-not $AllowInline) { return $commands.Count -eq 1 -and $commands[0] -ceq $packCommand }
    return $commands.Count -eq 2 -and $commands[0] -ceq '.\tests\Test-NuGetPackagePrivacyRules.ps1' -and $commands[1] -ceq $packCommand
}
function Test-NuGetUploadInputs([string]$Body) {
    $blocks = [regex]::Matches($Body, '(?ms)^        with:[ \t]*\n(?<body>.*?)(?=^        \S|\z)')
    if ($blocks.Count -ne 1) { return $false }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $paths = @(); $inPaths = $false
    foreach ($line in @($blocks[0].Groups['body'].Value -split "`n")) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $match = [regex]::Match($line, '^          (?<key>[a-z][a-z0-9-]*):(?<value>(?:[ \t].*)?)$')
        $quoted = $false
        if (-not $match.Success) {
            $match = [regex]::Match($line, "^          '(?<key>[a-z][a-z0-9-]*)':(?<value>(?:[ \t].*)?)$")
            $quoted = $match.Success
        }
        if ($match.Success) {
            $key = $match.Groups['key'].Value; $value = $match.Groups['value'].Value.Trim(); $inPaths = $false
            if (-not $seen.Add($key) -or ($quoted -and $key -cin @('name', 'path', 'if-no-files-found'))) { return $false }
            if ($key -ceq 'path') { if ($value -cne '|') { return $false }; $inPaths = $true }
            elseif ($key -ceq 'name') { if ($value -cne 'DesktopAICompanion-x64') { return $false } }
            elseif ($key -ceq 'if-no-files-found') { if ($value -cne 'error') { return $false } }
            elseif ($value.Length -eq 0 -or $value -cmatch '^[|>!&*\[{]') { return $false }
        } elseif ($inPaths -and $line -cmatch '^            (?<path>\S.*)$') { $paths += $Matches['path'].Trim() }
        else { return $false }
    }
    return $seen.Contains('name') -and $seen.Contains('path') -and $seen.Contains('if-no-files-found') -and
        ($paths -join '|') -ceq 'dist/DesktopAICompanion-Portable.zip|dist/DesktopAICompanion.msi|dist/nuget/*.nupkg'
}
function Test-NuGetBuildWorkflow([string]$WorkflowText) {
    $raCode = Get-NuGetWorkflowCode $WorkflowText
    if ($null -eq $raCode) { return $false }
    $raJobBlocks = [regex]::Matches($raCode, '(?ms)^jobs:[ \t]*\r?\n(?<body>.*?)(?=^\S|\z)')
    if ($raJobBlocks.Count -ne 1) { return $false }
    $raJobs = [regex]::Matches($raJobBlocks[0].Groups['body'].Value, '(?ms)^  build:[ \t]*\r?\n(?<body>.*?)(?=^  \S|\z)')
    if ($raJobs.Count -ne 1) { return $false }
    $raJob = $raJobs[0].Groups['body'].Value
    # Records-only changes skip this job (marathon-1201 DECISIONS 174). Its needs: and if: are removed here in their one
    # exact form, exactly once: the if: runs the job after a failed or skipped scope job, whatever output it kept (the
    # runner keeps a failed job's non-empty outputs), and on any answer but records-only, an empty one included, so a
    # classifier that cannot decide builds. A missing, duplicated or different gate fails the count, and any other
    # job-level condition is a key the closed mapping below refuses.
    # The records job is the other half of the routing: its one job-level if: runs it only after a SUCCESSFUL scope job
    # answered records-only, so exactly one of the two runs. Held to that exact form here too.
    $raRecords = [regex]::Matches($raJobBlocks[0].Groups['body'].Value, '(?ms)^  records:[ \t]*\r?\n(?<body>.*?)(?=^  \S|\z)')
    if ($raRecords.Count -ne 1) { return $false }
    $raRecordsIfs = @([regex]::Matches($raRecords[0].Groups['body'].Value, '(?m)^    [''"]?if[''"]?[ \t]*:.*$'))
    if ($raRecordsIfs.Count -ne 1 -or $raRecordsIfs[0].Value.TrimEnd() -cne
        '    if: ${{ !cancelled() && needs.scope.result == ''success'' && needs.scope.outputs.scope == ''records-only'' }}') { return $false }
    $raScopeGate = [regex]'(?m)^    needs: scope[ \t]*\n    if: \$\{\{ !cancelled\(\) && \(needs\.scope\.result != ''success'' \|\| needs\.scope\.outputs\.scope != ''records-only''\) \}\}[ \t]*\n'
    if ($raScopeGate.Matches($raJob).Count -ne 1) { return $false }
    $raJob = $raScopeGate.Replace($raJob, '', 1)
    if (-not (Test-NuGetMappingLayout $raJob @('name', 'runs-on', 'timeout-minutes', 'steps') @('runs-on', 'steps') 4)) { return $false }
    # Only the actual empty-valued steps mapping contributes executable steps. A display-name scalar
    # may contain the same text, but stops this block at its own four-space job header.
    $raStepBlocks = [regex]::Matches($raJob, '(?ms)^    steps:[ \t]*\r?\n(?<body>.*?)(?=^    \S|\z)')
    if ($raStepBlocks.Count -ne 1) { return $false }
    $raSteps = @([regex]::Matches($raStepBlocks[0].Groups['body'].Value, '(?ms)^      - name: (?<name>[^\r\n]+)\r?\n(?<body>.*?)(?=^      - |\z)'))
    $raMsi = @($raSteps | Where-Object { $_.Groups['name'].Value -ceq 'Install WiX and build the MSI' })
    $raPack = @($raSteps | Where-Object { $_.Groups['name'].Value -ceq 'Pack the module-author NuGet packages' })
    $raUpload = @($raSteps | Where-Object { $_.Groups['name'].Value -ceq 'Upload the ZIP, MSI and author packages' })
    if ($raMsi.Count -ne 1 -or $raPack.Count -ne 1 -or $raUpload.Count -ne 1) { return $false }
    if ($raMsi[0].Index -ge $raPack[0].Index -or $raPack[0].Index -ge $raUpload[0].Index) { return $false }
    # The build's packaging steps also collect results after an earlier check fails. Remove one
    # exact build-success condition. The closed mappings below still reject any other or duplicate if.
    $afterBuild = [regex]'(?m)^        if: \$\{\{ !cancelled\(\) && steps\.build\.outcome == ''success'' \}\}[ \t]*\r?\n'
    $raPackBody = $afterBuild.Replace($raPack[0].Groups['body'].Value, '', 1)
    $raUploadBody = $afterBuild.Replace($raUpload[0].Groups['body'].Value, '', 1)
    if (-not (Test-NuGetPackBody $raPackBody $true) -or
        -not (Test-NuGetMappingLayout $raUploadBody @('uses', 'with') @('uses', 'with') 8)) { return $false }
    return ($raUploadBody -cmatch '(?m)^        uses: actions/upload-artifact@[0-9a-f]{40}(?:[ \t]+#.*)?[ \t]*$' -and
            (Test-NuGetUploadInputs $raUploadBody))
}
Assert-True (Test-NuGetBuildWorkflow $buildWorkflowText) (
    'build.yml packs the module-author NuGet packages on every push the scope job does not answer records-only with a successful result, uploads them with the ZIP and MSI, and runs the records job only on that answer (RA-190, DECISIONS 174)')

$releaseWorkflowText = Get-Content -LiteralPath (Join-Path $repoRoot '.github\workflows\release.yml') -Raw -Encoding UTF8
# The supported release pack body is exact; later Assemble/Publish steps remain after it without an if
# override. Other steps' continue-on-error metadata is not a pack-step suppression and remains supported.
function Test-NuGetReleasePackFailure([string]$WorkflowText) {
    $raCode = Get-NuGetWorkflowCode $WorkflowText
    if ($null -eq $raCode) { return $false }
    $blocks = [regex]::Matches($raCode, '(?ms)^jobs:[ \t]*\n(?<body>.*?)(?=^\S|\z)')
    if ($blocks.Count -ne 1) { return $false }
    $steps = @{}
    foreach ($id in @('release', 'publish')) {
        $job = [regex]::Matches($blocks[0].Groups['body'].Value, '(?ms)^  ' + $id + ':[ \t]*\n(?<body>.*?)(?=^  \S|\z)')
        if ($job.Count -ne 1) { return $false }
        $body = $job[0].Groups['body'].Value
        $allowed = @('name','runs-on','timeout-minutes','steps')
        if ($id -ceq 'release') { $allowed += 'outputs' }
        else {
            $allowed += @('needs','permissions')
            if ($body -cnotmatch '(?m)^    needs: \[release, test\][ \t]*$') { return $false }
        }
        if (-not (Test-NuGetMappingLayout $body $allowed @('runs-on','steps') 4)) { return $false }
        $group = [regex]::Matches($body, '(?ms)^    steps:[ \t]*\n(?<body>.*?)(?=^    \S|\z)')
        if ($group.Count -ne 1) { return $false }
        $steps[$id] = @([regex]::Matches($group[0].Groups['body'].Value, '(?ms)^      - name: (?<name>[^\n]+)\n(?<body>.*?)(?=^      - |\z)'))
    }
    $pack = @($steps['release'] | Where-Object { $_.Groups['name'].Value -ceq 'Pack the module-author NuGet packages' })
    $assemble = @($steps['publish'] | Where-Object { $_.Groups['name'].Value -ceq 'Assemble release assets and checksums' })
    $publish = @($steps['publish'] | Where-Object { $_.Groups['name'].Value -ceq 'Publish the GitHub release' })
    return ($pack.Count -eq 1 -and $assemble.Count -eq 1 -and $publish.Count -eq 1 -and
        $assemble[0].Index -lt $publish[0].Index -and
        (Test-NuGetPackBody $pack[0].Groups['body'].Value $false) -and
        (Test-NuGetMappingLayout $assemble[0].Groups['body'].Value @('shell','run','continue-on-error') @('shell','run') 8) -and
        (Test-NuGetMappingLayout $publish[0].Groups['body'].Value @('env','shell','run','continue-on-error') @('shell','run') 8))
}
Assert-True (Test-NuGetReleasePackFailure $releaseWorkflowText) (
    'release.yml propagates the module-author NuGet pack failure (RA-190)')

# F-C15. The hosted runners have separate workspaces. Only the build job
# supplies artifact IDs, and the publisher requires the test job's success.
function Test-ReleasePublisherIsolation([string]$Workflow) {
    $code = Get-NuGetWorkflowCode $Workflow
    if ($null -eq $code) { return $false }
    $jobs = @{}
    foreach ($id in @('release', 'test', 'publish')) {
        $match = [regex]::Matches($code, '(?ms)^  ' + $id + ':[ \t]*\n(?<body>.*?)(?=^  \S|\z)')
        if ($match.Count -ne 1) { return $false }
        $jobs[$id] = $match[0].Groups['body'].Value
    }
    # Check the release IDs in the job's first step. download-artifact interprets an empty ID as "all".
    foreach ($id in @('test', 'publish')) {
        $first = [regex]::Match($jobs[$id], '(?ms)^    steps:[ \t]*\n      - name: [^\n]+\n(?<body>.*?)(?=^      - |\z)')
        $body = $first.Groups['body'].Value
        if (-not $first.Success -or -not (Test-NuGetMappingLayout $body @('shell','env','run') @('shell','env','run') 8)) { return $false }
        $required = [ordered]@{ ASSET_ID = @('assets', '[1-9][0-9]*') }
        if ($id -ceq 'test') {
            $required = [ordered]@{ BUILD_COMMIT = @('commit', '[0-9a-f]{40}'); ASSET_ID = $required['ASSET_ID'] }
        }
        $run = [regex]::Match($body, '(?ms)^        run: \|\n(?<commands>.*)\z')
        $commands = @($run.Groups['commands'].Value -split "\n" | Where-Object { $_.Trim().Length })
        if (-not $run.Success -or $commands.Count -ne $required.Count) { return $false }
        $index = 0
        foreach ($entry in $required.GetEnumerator()) {
            $mapping = '          ' + $entry.Key + ': ${{ needs.release.outputs.' + $entry.Value[0] + ' }}'
            $condition = '          if ($env:' + $entry.Key + ' -notmatch ''\A' + $entry.Value[1] + '\z'') { throw '''
            if (-not $body.Contains($mapping) -or $commands[$index] -cnotmatch ('^' + [regex]::Escape($condition) + '[^'']+'' \}$')) { return $false }
            $index++
        }
    }
    $publisher = $jobs['publish']
    $forbidden = '(?i)(?:\bpip(?:3(?:\.\d+)?)?(?:\.exe)?\b[^\r\n;&|]*\binstall\b|\bdotnet\s+(?:test|vstest)\b|\b(?:pytest|Invoke-Pester)\b|\bpython(?:3)?\s+-m\s+unittest\b|(?:^|[\\/''"\s])tests[\\/]|[\\/](?:Test-|Invoke-.*Checks)\S*\.ps1\b|--[\w-]*self-?tests?\b)'
    $buildTail = [regex]::Matches($jobs['release'], '(?ms)^      - name: Build Release x64 and the portable ZIP\n.*?^      - name: Save the release assets\n.*?(?=^      - |\z)')
    if ($buildTail.Count -ne 1 -or $buildTail[0].Value -match $forbidden) { return $false }
    $assetId = 'artifact-ids: ${{ needs.release.outputs.assets }}'
    return ($jobs['release'] -cmatch '(?m)^      assets: \$\{\{ steps\.assets\.outputs\.artifact-id \}\}[ \t]*$' -and
            $jobs['release'] -cmatch '(?m)^        id: assets\n        uses: actions/upload-artifact@[0-9a-f]{40}\b' -and
            $jobs['test'] -cmatch '(?m)^    needs: release[ \t]*$' -and
            $jobs['test'] -cnotmatch '(?m)^    (?:outputs|continue-on-error|if):' -and
            $jobs['release'] -cnotmatch '(?m)^          path: build[/\\]' -and
            $jobs['test'] -cmatch '(?m)^          ref: \$\{\{ needs\.release\.outputs\.commit \}\}[ \t]*$' -and
            $jobs['test'].Contains($assetId) -and
            $publisher -cmatch '(?m)^    needs: \[release, test\][ \t]*$' -and
            $publisher -cnotmatch '(?m)^    (?:if|continue-on-error):' -and
            $publisher -cmatch '(?m)^        uses: actions/download-artifact@[0-9a-f]{40}[^\n]*\n        with:\n          artifact-ids: \$\{\{ needs\.release\.outputs\.assets \}\}\n          path: dist\n' -and
            $publisher -cnotmatch '(?m)^        uses: (?!actions/download-artifact@[0-9a-f]{40}\b)' -and
            $publisher -cnotmatch 'needs\.test\.outputs\.' -and
            $publisher -notmatch $forbidden)
}
$releasePublisherIsolated = Test-ReleasePublisherIsolation $releaseWorkflowText
Assert-True $releasePublisherIsolated (
    'F-C15: release.yml publisher hashes the original build artifact after isolated tests, without a test runner or pip install')

# F-A50: an unpublished module leaves freshness red. The remaining evidence still belongs to this build.
$freshnessStep = @($buildWorkflowSteps | Where-Object { $_ -cmatch '\A Check published module payloads are current\r?\n' })
Assert-True ($freshnessStep.Count -eq 1 -and $freshnessStep[0] -cnotmatch '(?m)^        continue-on-error\s*:') (
    'build.yml keeps a published-module freshness failure as a job failure')
foreach ($name in @('Check catalog.json still describes the committed content',
                    'Check the module template still scaffolds a module that builds',
                    'Install WiX and build the MSI', 'Pack the module-author NuGet packages',
                    'Upload the ZIP, MSI and author packages')) {
    $step = @($buildWorkflowSteps | Where-Object { $_ -cmatch ('\A ' + [regex]::Escape($name) + '\r?\n') })
    Assert-True ($step.Count -eq 1 -and $step[0] -cmatch ('(?m)^' + [regex]::Escape($moduleSelfTestCondition) + '[ \t]*\r?$')) (
        "build.yml runs '$name' after a published-module freshness failure")
}

# F-A55: these checks can run after a prior failure, and their own failures must still count.
# The NuGet pack and upload steps already reject suppression in Test-NuGetBuildWorkflow.
foreach ($name in @('Check catalog.json still describes the committed content',
                    'Check the module template still scaffolds a module that builds',
                    'Install WiX and build the MSI')) {
    $step = @($buildWorkflowSteps | Where-Object { $_ -cmatch ('\A ' + [regex]::Escape($name) + '\r?\n') })
    Assert-True ($step.Count -eq 1 -and $step[0] -notmatch '(?m)^        (?:continue-on-error|"continue-on-error"|''continue-on-error'')[ \t]*:') (
        "build.yml keeps a failure of '$name' as a job failure")
}
# Recorded lexical cases for this closed source policy, not a complete multiline or YAML class proof.
# Opaque block data stays opaque; unsupported flow, quoted continuations and comment boundaries are
# judged by the samples below. They are data, not executable workflow commands or Build arguments.
$nugetScalarContract = & {
    foreach ($style in @('|', '|-', '|+', '>', '>-', '>+')) {
        foreach ($quote in @([string][char]39, [string][char]34)) {
            $opaque = 'run: ' + $style + "`n  token " + $quote + 'Built by:' + $quote + " marker`n  token " + $quote + "built`n  today" + $quote + "`nnext: closed`n"
            if (-not (Test-NuGetPhysicalScalars $opaque)) { return $false }
            $bare = '- ' + $style + "`n  " + $quote + "opaque`n- closed`n"
            if (-not (Test-NuGetPhysicalScalars $bare)) { return $false }
            $sibling = '- run: ' + $style + "`n    opaque`n  env:`n    NOTE: " + $quote + "unfinished`n"
            if (Test-NuGetPhysicalScalars $sibling) { return $false }
        }
    }
    foreach ($quote in @([string][char]39, [string][char]34)) {
        $bareQuoted = "name:`n  " + $quote + "open`n  close" + $quote + "`n"
        if (Test-NuGetPhysicalScalars $bareQuoted) { return $false }
        $explicitQuoted = '? ' + $quote + "open`n  close" + $quote + ": value`n"
        if (Test-NuGetPhysicalScalars $explicitQuoted) { return $false }
        $sequenceQuoted = '- ' + $quote + "open`n  close" + $quote + "`n"
        if (Test-NuGetPhysicalScalars $sequenceQuoted) { return $false }
        $closedQuoted = 'name: ' + $quote + 'open close' + $quote + "`n"
        if (-not (Test-NuGetPhysicalScalars $closedQuoted)) { return $false }
        $closedExplicit = '? ' + $quote + 'open close' + $quote + ": value`n"
        if (-not (Test-NuGetPhysicalScalars $closedExplicit)) { return $false }
        $closedSequence = '- ' + $quote + 'open close' + $quote + "`n"
        if (-not (Test-NuGetPhysicalScalars $closedSequence)) { return $false }
        $openFlow = "env: {A: one`n  >`n    , B: " + $quote + "unfinished`n"
        if (Test-NuGetPhysicalScalars $openFlow) { return $false }
        $cancelledFlow = "env:`n  NOTE]: {A: one`n    >`n      , B: " + $quote + "unfinished`n"
        if (Test-NuGetPhysicalScalars $cancelledFlow) { return $false }
        $nbspComment = "env:`n  NOTE: prefix" + [char]0x00A0 + "#, " + $quote + "unfinished`n"
        if (Test-NuGetPhysicalScalars $nbspComment) { return $false }
        $spaceComment = "env:`n  NOTE: prefix #, " + $quote + "unfinished`n"
        if (-not (Test-NuGetPhysicalScalars $spaceComment)) { return $false }
        $tabComment = "env:`n  NOTE: prefix`t#, " + $quote + "unfinished`n"
        if (-not (Test-NuGetPhysicalScalars $tabComment)) { return $false }
    }
    foreach ($closedFlow in @("NOTE: [one]`n", "NOTE: {A: one}`n", "NOTE: ']'`n")) {
        if (-not (Test-NuGetPhysicalScalars $closedFlow)) { return $false }
    }
    $quotedKey = [string][char]34 + "RE:MARK 'x" + [char]34 + ": 'unfinished`n"
    if (Test-NuGetPhysicalScalars ("env:`n  " + $quotedKey)) { return $false }
    return $true
}
Assert-True $nugetScalarContract (
    'NuGet source policy preserves opaque scalar blocks and refuses multiline quoted headers in the recorded cases (RA-190)')
# THE RELEASE NOTES SAY SIGNED OR UNSIGNED FROM THE THUMBPRINT. release.yml hardcoded "Unsigned" in the notes
# while its own header promised the first signed release needs no workflow edit (RA-002). The publish step's
# env maps the thumbprint (the F002 route) and the --notes text is built from $signedWord; the old literal is
# asserted absent from every run body of the file.
$releasePublishSlices = @([regex]::Split($releaseWorkflowText, '(?m)^      - name:') | Select-Object -Skip 1 |
    ForEach-Object { $_ -replace '(?m)^[ \t]*#.*$', '' } | Where-Object { $_ -cmatch '\A Publish the GitHub release' })
$releaseNotesFromThumbprint = '$notesLine = "$signedWord x64 '
Assert-True ($releasePublishSlices.Count -eq 1 -and
             ($releasePublishSlices[0] -cmatch '(?m)^          SIGNING_THUMBPRINT: \$\{\{ needs\.release\.outputs\.thumbprint \}\}\s*$') -and
             ($releasePublishSlices[0] -cmatch [regex]::Escape($releaseNotesFromThumbprint)) -and
             ($releasePublishSlices[0] -cmatch '(?m)^              --notes \$notesLine\s*$')) (
    "release.yml's publish step takes the thumbprint through env and words the notes from it (RA-002)")
$releaseRunBodiesForNotes = @()
foreach ($releaseNoteStep in @([regex]::Split($releaseWorkflowText, '(?m)^      - name:') | Select-Object -Skip 1)) {
    $noteRunAt = [regex]::Match($releaseNoteStep, '(?m)^        run:')
    if ($noteRunAt.Success) { $releaseRunBodiesForNotes += ($releaseNoteStep.Substring($noteRunAt.Index) -replace '(?m)^[ \t]*#.*$', '') }
}
Assert-True ($releaseRunBodiesForNotes.Count -ge 5 -and @($releaseRunBodiesForNotes | Where-Object { $_ -cmatch 'Unsigned x64 build' }).Count -eq 0) (
    'no release.yml run body hardcodes "Unsigned x64 build" any more (RA-002)')

# build.ps1 REFUSES A MISSING OR UNDECLARED MODULE PROJECT BEFORE IT RESTORES. Both module-list assertions
# read only the list and the filesystem and used to run after the restore and the host compile, so a leftover
# modules\TemplateCheck surfaced after the minutes the host build takes (RA-203). An ORDER check on the
# comment-stripped script: the two refusal texts are unique to their sites, and both must precede the first
# restore line. Positive control first, so a renamed message cannot pass as "in order".
$buildScriptCode = (Get-Content -LiteralPath (Join-Path $repoRoot 'build.ps1') -Raw) -replace '(?m)^[ \t]*#.*$', ''
$undeclaredModuleThrowAt = $buildScriptCode.IndexOf('module project(s) on disk but not declared in build.ps1')
$missingModuleThrowAt = $buildScriptCode.IndexOf('module project(s) declared in build.ps1 but not found on disk')
$restoreLineAt = $buildScriptCode.IndexOf("Write-Host 'Restoring NuGet packages...'")
Assert-True ($undeclaredModuleThrowAt -gt 0 -and $missingModuleThrowAt -gt 0 -and $restoreLineAt -gt 0) (
    'build.ps1 still carries both module-list refusals and the restore step (positive control for the order check)')
Assert-True ($missingModuleThrowAt -lt $restoreLineAt -and $undeclaredModuleThrowAt -lt $restoreLineAt) (
    'build.ps1 refuses a missing or undeclared module project BEFORE it restores NuGet packages (RA-203)')
# ---- lane burn/aibrain ----
# (invariants added by lane burn/aibrain go directly below this line)

# THE AIBRAIN PROBE WRITES NO SKIP LINE. Both runners (Invoke-SelfTests.ps1 for --aibrain-selftest,
# Test-ModuleSelfTests.ps1 for the COVERED module) grade a SKIP: line as a failure of the whole run, so a
# "skip-pass" never existed: F083 turned the DPAPI skip into a FAIL naming the check, and the Windows OCR
# recognizer (AiEngineProbe.cs) and the clone's DPAPI branch (AiEngineProbe.Lifecycle.cs) followed on 2026-09-30
# (RA-069, RA-070, R-017). Comment-stripped, so the prose that records the old shape cannot trip it; the positive
# control is that the two FAIL-naming checks are present and the files were read at all.
$aibrainProbeSources = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'modules\AiBrain\engine') -Filter 'AiEngineProbe*.cs' -File)
$aibrainProbeCode = (@($aibrainProbeSources | ForEach-Object { Remove-LineComments (Get-Content -LiteralPath $_.FullName -Raw) }) -join "`n")
Assert-True ($aibrainProbeSources.Count -ge 5 -and $aibrainProbeCode.Length -gt 0 -and
    ($aibrainProbeCode -cmatch 'so the in-context read can be asserted') -and
    ($aibrainProbeCode -cmatch 'so the clone''s key isolation can be asserted')) (
    'the aibrain probe names the check an absent OCR recognizer or DPAPI store stops (positive control, RA-069, R-017)')
Assert-True ($aibrainProbeCode -cnotmatch '"SKIP:') (
    'the aibrain probe writes no SKIP: line: an absent recognizer or DPAPI store is a FAIL naming the check (RA-069, RA-070, R-017)')

# ONE OBSERVE-FAULT CONTINUATION IN THE AIBRAIN ENGINE. F064 consolidated the two copies it named onto
# AiEndpointPolicy.ObserveTaskFailure and its summary said "one helper"; FallbackBackend.ObserveOutcome and
# OllamaClient.ObserveLateStarterFailure were two more, byte-equivalent (RA-086). Counted over the
# comment-stripped engine sources: the OnlyOnFaulted continuation exists in AiEndpointPolicy.cs and nowhere else,
# and the other files reach it by name. Positive control first: the helper is called, qualified, from at least the
# callers that used to carry copies (AiBrain, AiSessionManager, FallbackBackend, OllamaClient, AiBrainModule).
$aibrainEngineSources = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'modules\AiBrain\engine') -Filter '*.cs' -File)
$aibrainEngineCode = (@($aibrainEngineSources | ForEach-Object { Remove-LineComments (Get-Content -LiteralPath $_.FullName -Raw) }) -join "`n")
$aibrainOnlyOnFaulted = @($aibrainEngineSources | Where-Object {
        (Remove-LineComments (Get-Content -LiteralPath $_.FullName -Raw)) -cmatch 'TaskContinuationOptions\.OnlyOnFaulted' } |
    ForEach-Object { $_.Name })
Assert-True ($aibrainEngineSources.Count -ge 10 -and
    ([regex]::Matches($aibrainEngineCode, 'AiEndpointPolicy\.ObserveTaskFailure\(')).Count -ge 6) (
    'AiEndpointPolicy.ObserveTaskFailure is the engine''s observe-fault helper and is called from its former copies (positive control, RA-086)')
Assert-True (($aibrainOnlyOnFaulted -join ',') -ceq 'AiEndpointPolicy.cs') (
    'one observe-fault continuation in the AiBrain engine: OnlyOnFaulted appears in AiEndpointPolicy.cs alone (found ' +
    ($aibrainOnlyOnFaulted -join ',') + ') (RA-086)')
# ---- lane burn/fortunes ----
# (invariants added by lane burn/fortunes go directly below this line)

# NO INVISIBLE CHARACTER IS A LITERAL IN THE FORTUNES ENGINE. FortuneProvider.cs states the rule at IsZeroWidth
# ("By CODE POINT, never as a literal") and carried one exception: LooksTagged stripped a per-line BOM with a
# raw U+FEFF between single quotes, which reads as '' in an editor, which a whitespace-normalising tool or a
# copy-paste would have deleted without a visible diff, and which could not change the result for any
# reachable input (R-029). A file's own BOM at byte 0 is its encoding, not a literal, so the scan starts at the
# second character; every source file of the module is checked, not only the one that states the rule, and
# the generated files under obj\ are left out because they are not source.
$fortunesEngineFiles = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'modules\Fortunes') -Filter '*.cs' -Recurse -File |
    Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' })
Assert-True ($fortunesEngineFiles.Count -ge 7) (
    "the Fortunes module's source files are countable (found $($fortunesEngineFiles.Count))")
foreach ($fortunesFile in $fortunesEngineFiles) {
    $fortunesText = Get-Content -LiteralPath $fortunesFile.FullName -Raw -Encoding UTF8
    Assert-True ($fortunesText.Length -gt 0 -and $fortunesText.IndexOf([char]0xFEFF, 1) -lt 0) (
        "no U+FEFF literal past the first character in $($fortunesFile.Name) (zero-width characters are spelled by code point)")
}

# A SUPERSEDED SMART BUILD STOPS BEFORE IT CONSTRUCTS, AND AGAIN BEFORE IT WARMS. BuildSmartPicker disposed
# the picker it replaces (a wait of up to 3 s on a native call), then constructed the next one (a parse of
# cache.bin, ~94 MB at the full catalog) and warmed it (a session load and an embed), and learnt only at the
# publish that a later rebuild had moved the generation on: two rebuilds within a build's construction
# window ran two parses and two sessions for a few seconds (RA-118), and F143's "the peak stays at one
# session" held for a published picker only (RA-119). The interleaving cannot be forced by a self-test, so
# the SHAPE is asserted the way F144's is: sliced to the method's own body, comment-stripped, the ORDER
# dispose -> check -> construct -> check -> warm, and the absence of the old shape (a construction followed
# straight by the warm). The absence assertion comes FIRST: the script stops at its first failure, and the
# mutation that deletes the second check must be reported by the line that names it.
$smartBuildBodyBurn = Get-MethodBody $fortunesModuleCode `
    'private void BuildSmartPicker(int generation, SmartFortunes old, List<FortuneEntry> pool)' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($smartBuildBodyBurn.Length -gt 0) 'BuildSmartPicker could be sliced out for its supersession checks'
Assert-True (
    $smartBuildBodyBurn -cnotmatch 'new SmartFortunes\(\);\s*built\.Warm\(pool\);'
) 'never goes straight from construction to warm: a smart build asks whether it was superseded in between'
Assert-True (
    $smartBuildBodyBurn -cmatch ('old\.Dispose\(\);[\s\S]*?if \(SmartBuildSuperseded\(generation\)\) return;[\s\S]*?' +
        'built = new SmartFortunes\(\);[\s\S]*?if \(SmartBuildSuperseded\(generation\)\)[\s\S]*?' +
        'built\.Dispose\(\);[\s\S]*?return;[\s\S]*?built\.Warm\(pool\);')
) 're-checks its generation after the dispose it waited on and again before it warms: a superseded smart build constructs and warms nothing it cannot publish'

# EVERY Process.Start IN THE FORTUNES MODULE IS DISPOSED. With UseShellExecute the call returns a Process
# whose handle waits for the finalizer unless it is disposed (null when the shell hands back none, which a
# using accepts), and the folder button leaked one per click while every other Start site in the tree wraps
# its result (RA-123). Nothing pinned the shape, so it could come back with the next shell-execute call.
# Counted over comment-stripped source, both numbers reported, and the total asserted non-zero first: a
# module with no Start site at all must not read as a pass.
# Two counts over the same text, not one pattern with a lookbehind: `Process.Start(` appears once per site
# whatever qualifies it, while a lookbehind anchored on the optional `System.Diagnostics.` prefix matched the
# leaf of a WRAPPED site as well and reported the one disposed call as bare (caught here on the first run).
$fortunesStartSites = 0
$fortunesStartDisposed = 0
foreach ($fortunesFile in $fortunesEngineFiles) {
    $fortunesCode = Remove-LineComments (Get-Content -LiteralPath $fortunesFile.FullName -Raw)
    $fortunesStartSites += ([regex]::Matches($fortunesCode, 'Process\.Start\(')).Count
    $fortunesStartDisposed += ([regex]::Matches($fortunesCode, 'using \((?:System\.Diagnostics\.)?Process\.Start\(')).Count
}
Assert-True ($fortunesStartSites -gt 0) (
    "the Fortunes module's Process.Start sites are countable (found $fortunesStartSites)")
Assert-True (($fortunesStartSites - $fortunesStartDisposed) -eq 0) (
    "every Process.Start in the Fortunes module disposes what it returns (sites $fortunesStartSites, " +
    "disposed $fortunesStartDisposed)")
# ---- lane burn/agentflow ----
# (invariants added by lane burn/agentflow go directly below this line)

# THE TICK HANDS ITS SWEEP PASS THE LIVE SWITCH AND THE LIVE BUDGET (RA-021, RA-047). The per-prompt
# decision moved out of OnTick's lambda into AgentFlowModule.SweepPass so the module self-test can drive
# it, and that test supplies its own PressBudget and its own Func<bool>; what it cannot see is what the
# TICK passes. A constant in place of StillArmed reopens the F026 window (a press landing after the tray
# switch moved) with every runtime assertion green, and a fresh budget in place of _pressBudget resets the
# repeat guard every tick. Method-scoped, comment-stripped, the ARGUMENTS asserted rather than the call.
$agentFlowModuleCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\AgentFlow\AgentFlowModule.cs') -Raw)
$agentFlowTickBody = Get-MethodBody $agentFlowModuleCode 'private void OnTick(object sender, EventArgs args)' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($agentFlowTickBody.Length -gt 0) 'AgentFlow OnTick exists and could be sliced out for inspection'
Assert-True ($agentFlowTickBody -cmatch 'new SweepPass\(cdpPort, mayPress, allProjects, similar, _pressBudget, StillArmed\)') (
    'the tick hands its sweep pass the live StillArmed switch and the live press budget, not a constant (RA-021)')
# Since agentflow 1.11.0 the tick sweeps through SweepOnce, which pairs the sweep with the press budget's end of
# sweep (BUG-018), and that pairing is what the self-test drives; what only the source can see is that the TICK
# hands it its own pass and its own live budget. A fresh PressBudget there would reset every repeat count each tick,
# with every runtime assertion green. And inside SweepOnce, the sweep goes through the pass's Handle with the census.
Assert-True ($agentFlowTickBody -cmatch 'SweepOnce\(cdpPort, pass, _pressBudget, ') (
    'the tick sweeps through its pass and ends the sweep in its own live press budget (RA-047, BUG-018)')
$agentFlowSweepOnceBody = Get-MethodBody $agentFlowModuleCode 'internal static string SweepOnce(' `
    @("`n        private ", "`n        internal ", "`n        public ")
# AgentFlow 1.12.3: SweepOnce also hands the pass's GuardFocus on (the standing focus guard).
Assert-True ($agentFlowSweepOnceBody -cmatch 'CdpApprover\.Sweep\(port, pass\.Handle, timeoutMs, out sawPanel, out sawBlind, census, pass\.GuardFocus\)') (
    'SweepOnce sweeps through the pass, so the sweep can tell a press from a refusal, and fills the census (RA-047, BUG-018)')

# THE MODE HAS ONE WRITER (R-005). `_pressArmed` mirrors the mode for the worker, which must not read the
# host's unsynchronised settings dictionary, and it was kept by hand at every site that wrote the mode: the
# pane's Save, both tray rows, each remembering to set the flag a few lines after `_settings.Set(SettingMode,
# ...)`. A fourth writer that forgot reopens the F026 window (a press landing after the switch moved) with
# every runtime assertion green, since the self-test pins only the writers that exist. So the write and the
# mirror live in one method, SetMode, and this asserts that no BARE `_settings.Set(SettingMode,` exists
# outside it: the lookbehind excludes the self-test's `module._settings.Set(SettingMode, ...)`, which reaches
# through an instance and is the test seeding state, not a writer.
$agentFlowBareModeWrites = ([regex]::Matches($agentFlowModuleCode, '(?<![\w.])_settings\.Set\(SettingMode,')).Count
$agentFlowSetModeBody = Get-MethodBody $agentFlowModuleCode 'private void SetMode(string mode)' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($agentFlowSetModeBody.Length -gt 0 -and $agentFlowBareModeWrites -eq 1 -and
    $agentFlowSetModeBody -cmatch '(?<![\w.])_settings\.Set\(SettingMode, mode\)') (
    "the mode is written in ONE place, SetMode (found $agentFlowBareModeWrites bare writes of SettingMode) (R-005)")
Assert-True ($agentFlowSetModeBody -cmatch '_pressArmed = AgentMode\.Presses\(mode\)') (
    'SetMode mirrors the mode into the press flag, so no writer can forget it (R-005)')
Assert-True (([regex]::Matches($agentFlowModuleCode, '(?<!void )(?<![\w.])SetMode\(')).Count -ge 3) (
    'the pane save and both tray rows write the mode through SetMode (R-005)')

# 'CHECK NOW' RENDERS THE SETUP LINE ON THE CALLING THREAD (RA-032). SetupStatusLine starts BeginSetupProbe
# when the cache is cold, and BeginSetupProbe reads ArgvPath from the host's unsynchronised settings
# dictionary; called inside CheckNowAsync's Task.Run that read ran on a pool thread beside the UI thread's
# Apply, and a throw there wedged the probe's single-flight gate for the rest of the session. Enable and
# Disable already snapshot ArgvPath before their Task.Run; this asserts Check now takes its setup line the
# same way, by ORDER: the call sits before the Task.Run in the method body.
$agentFlowCheckNowBody = Get-MethodBody $agentFlowModuleCode 'private Task<string> CheckNowAsync()' `
    @("`n        private ", "`n        internal ", "`n        public ")
$agentFlowCheckNowSetupAt = $agentFlowCheckNowBody.IndexOf('string setup = SetupStatusLine();')
$agentFlowCheckNowTaskAt = $agentFlowCheckNowBody.IndexOf('Task.Run(')
Assert-True ($agentFlowCheckNowBody.Length -gt 0 -and $agentFlowCheckNowSetupAt -ge 0 -and
    $agentFlowCheckNowTaskAt -ge 0 -and $agentFlowCheckNowSetupAt -lt $agentFlowCheckNowTaskAt) (
    "'Check now' renders the setup line on the calling thread, before its Task.Run (RA-032)")

# DISABLE RE-INSPECTS AFTER ITS WRITE (RA-031). SetupStatusLine inspects only when the cache is null and
# the tick fills the cache only in a scanning mode, so in Off mode -- the default for a new install, and the
# mode someone is in when they press "Disable (undo changes)" -- the pane's Status row and "Check now" went
# on reporting the state from BEFORE the write for the rest of the session: "Waiting for a VS Code restart"
# after the port had been removed and VS Code restarted. EnableCdpAsync has re-inspected since 1.4.7. The
# runtime suites cannot reach this: Disable refuses while VS Code is running and writes a real argv.json, so
# whether it runs at all depends on the machine. Asserted as ORDER, method-scoped: the write comes first,
# then a second Inspect, and ITS report is what the cache keeps.
$agentFlowDisableBody = Get-MethodBody $agentFlowModuleCode 'private Task<string> DisableCdpAsync()' `
    @("`n        private ", "`n        internal ", "`n        public ")
$agentFlowDisableWriteAt = $agentFlowDisableBody.IndexOf('TryWriteAllText(')
$agentFlowDisableReinspectAt = $agentFlowDisableBody.IndexOf('SetupReport after = VsCodeSetup.Inspect(')
Assert-True ($agentFlowDisableBody.Length -gt 0 -and $agentFlowDisableWriteAt -ge 0 -and
    $agentFlowDisableReinspectAt -gt $agentFlowDisableWriteAt) (
    'Disable re-inspects argv.json AFTER it writes it, so the cache is not the state from before (RA-031)')
Assert-True ($agentFlowDisableBody -cmatch '_setupCache = after;') (
    'Disable caches the report it took AFTER the write, which is what the pane renders (RA-031)')

# StripLineComments IS NOT PUBLIC (R-010). F061 moved every offset-based edit onto BlankLineComments and left
# this with no production caller; public on a public static class reads as a supported entry point and invites
# the next offset edit to use it, which is the F061 class of defect. It stays compilable because the
# self-test inspects with it and two mutate-agentflow.py mutants restore it as the shape they break.
$vsCodeSetupCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\AgentFlow\VsCodeSetup.cs') -Raw)
Assert-True ($vsCodeSetupCode -cmatch 'internal static string StripLineComments\(' -and
    $vsCodeSetupCode -cnotmatch 'public static string StripLineComments\(') (
    'VsCodeSetup.StripLineComments is internal, not public API inviting the next offset-based edit (R-010)')

# NO STACKED <summary> BLOCK IN AgentFlowPane.cs (RA-042). The compiler merges consecutive summaries onto
# the member that follows, so a block left behind when its member moved reads as documentation of whatever
# is next: here, a paragraph stating the pre-2026-09-22 installed-only rule PetChoices reversed sat on the
# _initialising field, and a maintainer following it would have reintroduced the v1.2.4 defect. F027's
# census covered AgentFlowModule.cs only, which is why this file kept one. Checked on the raw text, because
# Remove-LineComments does not strip /// lines and this is about their ADJACENCY.
$agentFlowPaneRaw = Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\AgentFlow\AgentFlowPane.cs') -Raw
$agentFlowStackedSummaries = ([regex]::Matches(
    $agentFlowPaneRaw, '(?m)^\s*///\s*</summary>\s*\r?\n\s*///\s*<summary>')).Count
Assert-True ($agentFlowPaneRaw.Length -gt 0 -and
    ([regex]::Matches($agentFlowPaneRaw, '(?m)^\s*///\s*<summary>')).Count -gt 5) (
    'AgentFlowPane.cs was read and carries documentation to judge')
Assert-True ($agentFlowStackedSummaries -eq 0) (
    "no stacked summary in AgentFlowPane.cs: a block whose member moved documents whatever follows it " +
    "(found $agentFlowStackedSummaries) (RA-042)")

# THE DETECTOR'S RECALL FIGURE AGREES WITH THE RECORD (N-records-02). BlockedDetector's class doc quotes the
# measured recall, docs/BLOCKED.md settles it, and they disagreed for a day: the comment said 93% (28/30),
# the harness's predictor figure, while the shipped semantics give 83% (25/30) because an argument-less call
# is Undecidable here and the detector never raises on it (F018). Parsed as NUMBERS from both sides and
# compared, so neither can be edited alone; the detector must also not carry the retired pair.
$blockedDetectorCode = Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\AgentFlow\BlockedDetector.cs') -Raw
$blockedDocText = Get-Content -LiteralPath (Join-Path $repoRoot 'docs\BLOCKED.md') -Raw
$detectorRecall = [regex]::Match($blockedDetectorCode, 'is (\d+)% \((\d+)/(\d+)\) under the semantics')
$recordRecall = [regex]::Match($blockedDocText, 'settled at \*\*(\d+)% \((\d+)/(\d+)\)\*\*')
Assert-True ($detectorRecall.Success -and $recordRecall.Success) (
    'the detector and docs/BLOCKED.md both state a recall figure to compare (detector ' +
    $detectorRecall.Success + ', record ' + $recordRecall.Success + ')')
Assert-True (
    $detectorRecall.Groups[1].Value -ceq $recordRecall.Groups[1].Value -and
    $detectorRecall.Groups[2].Value -ceq $recordRecall.Groups[2].Value -and
    $detectorRecall.Groups[3].Value -ceq $recordRecall.Groups[3].Value) (
    "BlockedDetector's recall figure matches the one docs/BLOCKED.md settles (detector " +
    $detectorRecall.Groups[1].Value + '% ' + $detectorRecall.Groups[2].Value + '/' +
    $detectorRecall.Groups[3].Value + ', record ' + $recordRecall.Groups[1].Value + '% ' +
    $recordRecall.Groups[2].Value + '/' + $recordRecall.Groups[3].Value + ') (N-records-02)')
# ---- lane burn/host-core ----
# (invariants added by lane burn/host-core go directly below this line)
$coreMemberStops = @("`n        private ", "`n        internal ", "`n        public ", "`n        void ", "`n        static ")

# Re-applying a device rebuilds the output whenever the RUNNING output is not on it (RA-218, RA-219). SetDevice
# rebuilt only when the stored GUID moved, and the latch it clears is read only inside EnsureStarted after the
# `_started` short-circuit: once the chosen device had failed and a later sound had opened the fallback on the
# default, re-applying the same device cleared two flags nothing read, and the audio stayed on the fallback for
# the session. The runtime half (the seams RunningDevice / EnsureStartedForTest) belongs to --audio-selftest;
# this pins the ARGUMENT of the rebuild decision and the absence of the GUID-only shape.
$audioOutputCodeCore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\AudioOutput.cs') -Raw)
$setDeviceBodyCore = Get-MethodBody $audioOutputCodeCore 'public void SetDevice(string deviceId)' $coreMemberStops
Assert-True ($setDeviceBodyCore.Length -gt 0) 'AudioOutput.SetDevice was located'
Assert-True (
    $setDeviceBodyCore -cmatch 'bool rebuild = g != _deviceId \|\| \(_runningDevice\.HasValue && _runningDevice\.Value != g\);' -and
    $setDeviceBodyCore -cmatch 'if \(rebuild\) DisposeOutput\(\);' -and
    $setDeviceBodyCore -cnotmatch 'if \(g != _deviceId\)\s*\{\s*_deviceId = g;\s*DisposeOutput\(\);'
) 'SetDevice rebuilds the output when the running device differs from the requested one, not only when the stored GUID moved'

# The module and notification decodes run OUTSIDE _sync (RA-220). Both methods take the lock to prove the device,
# release it, decode (DecodeModuleAudio and NotificationSound.Resolve are static and side-effect free), then take it
# again to queue the samples, so a UI-thread pet Play() no longer waits on a pool thread's decode. Asserted as the
# SHAPE: a brace-balanced lock block with no decode inside it, closed immediately before the decode statement, and a
# second lock block that holds the AddInput. A decode moved back under either lock breaks the first pattern.
$playOwnedBodyCore = Get-MethodBody $audioOutputCodeCore 'public bool PlayOwned(string owner, byte[] audio, double volume)' $coreMemberStops
$playNotificationBodyCore = Get-MethodBody $audioOutputCodeCore 'public bool PlayNotification(string owner, byte[] chosen, double volume)' $coreMemberStops
Assert-True ($playOwnedBodyCore.Length -gt 0 -and $playNotificationBodyCore.Length -gt 0) 'AudioOutput.PlayOwned and PlayNotification were located'
Assert-True (
    ([regex]::Matches($playOwnedBodyCore, 'lock \(_sync\)')).Count -eq 2 -and
    $playOwnedBodyCore -cmatch 'lock \(_sync\)\s*\{[^{}]*\}\s*float\[\] samples = DecodeModuleAudio\(audio\);' -and
    $playOwnedBodyCore -cmatch 'lock \(_sync\)\s*\{[^{}]*AddInput\(samples,' -and
    ([regex]::Matches($playNotificationBodyCore, 'lock \(_sync\)')).Count -eq 2 -and
    $playNotificationBodyCore -cmatch 'lock \(_sync\)\s*\{[^{}]*\}\s*float\[\] samples = NotificationSound\.Resolve\(chosen, builtIn\);' -and
    $playNotificationBodyCore -cmatch 'lock \(_sync\)\s*\{[^{}]*AddInput\(samples,'
) 'PlayOwned and PlayNotification decode between their two lock blocks, so a UI-thread Play() does not wait for a pool-thread decode'

# The LAUNCH rotation shifts with the ceiling, not the field default (RA-231). Start() runs before the settings
# store exists and used to call RotateNoLock(), i.e. RotateIn(_directory, 2): for any user who kept more than two
# files it deleted .2 .. .19 on every launch, and Configure's trim (F-line above, lane fix/gates) could only cut
# further. CoreTests pins the behaviour against a scratch directory; this pins the CALL, because Start() is the
# one caller the CoreTests cannot reach. WITNESS: the cap-driven rotation in Write still goes through RotateNoLock,
# so the absence asserted on Start() is a pattern this file can see.
$diagnosticLogCodeCore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\DiagnosticLog.cs') -Raw)
$diagStartBodyCore = Get-MethodBody $diagnosticLogCodeCore 'internal static void Start(int instanceSlot)' $coreMemberStops
$diagWriteBodyCore = Get-MethodBody $diagnosticLogCodeCore 'internal static void Write(LogCategory category, string level, string moduleId, string text)' $coreMemberStops
$diagLaunchBodyCore = Get-MethodBody $diagnosticLogCodeCore 'internal static void RotateAtLaunchIn(string directory)' $coreMemberStops
Assert-True ($diagStartBodyCore.Length -gt 0 -and $diagWriteBodyCore.Length -gt 0 -and $diagLaunchBodyCore.Length -gt 0) (
    'DiagnosticLog.Start, Write and RotateAtLaunchIn were located')
Assert-True (
    $diagStartBodyCore -cmatch 'RotateAtLaunchIn\(_directory\);' -and
    $diagStartBodyCore -cnotmatch 'RotateNoLock\(\)' -and
    $diagWriteBodyCore -cmatch 'RotateNoLock\(\);' -and
    $diagLaunchBodyCore -cmatch 'RotateIn\(directory, MaximumKeep\);'
) 'the launch rotation shifts with the ceiling (RotateAtLaunchIn) and only the cap-driven rotation in Write uses the keep count'

# The pre-rename Run entry is migrated at LAUNCH (RA-267), between the log starting and the settings loading:
# the rewrite lived only in StartupRegistration.Set, behind a Preferences Apply a user who upgraded with
# autostart on had no reason to press, so the entry Windows ran at logon pointed at the uninstalled product's
# directory for as long as they left the pane alone. CoreTests pins what MigrateLegacy does to the key; this
# pins that Main calls it, and where (ORDER: after DiagnosticLog.Start, so the move is logged; before the
# settings load, the way every other launch-time repair sits).
$programCodeCore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Program.cs') -Raw)
$mainBodyCore = Get-MethodBody $programCodeCore 'static void Main(string[] args)' $coreMemberStops
Assert-True ($mainBodyCore.Length -gt 0) 'Program.Main was located'
$logStartAt = $mainBodyCore.IndexOf('DiagnosticLog.Start(')
$migrateAt = $mainBodyCore.IndexOf('if (StartupRegistration.MigrateLegacy())')
$settingsLoadAt = $mainBodyCore.IndexOf('MyData = new LocalData();')
Assert-True ($logStartAt -ge 0 -and $migrateAt -gt $logStartAt -and $settingsLoadAt -gt $migrateAt) (
    'the pre-rename Run entry is migrated at launch, after the diagnostic log starts and before settings load')

# A refused instance slot asks whether the data root can be written BEFORE it is reported as a running instance
# (RA-247): CrossSessionLock answers one null for a held slot, a lock file it could not open and a directory it
# could not create, so a portable copy in a read-only folder was told a second copy was running. The CONDITION
# is asserted literally, not only the call's presence: a guard disabled in place leaves the call text standing.
$slotDecision = Get-MethodBody $programCodeCore 'internal static IDisposable OpenStartupSlot(' $coreMemberStops
$mainUsesDecision = $mainBodyCore -cmatch 'IDisposable instanceLease = OpenStartupSlot\(\(\) => AppPaths\.DataRoot, TryAcquireInstanceSlot,\s*TryProbeDataRootWritable,.*?\);\s*if \(instanceLease == null\) return;'
$lookupAt = $slotDecision.IndexOf('try { root = resolveRoot(); }')
$leaseAt = $slotDecision.IndexOf('IDisposable lease = acquireSlot(root);')
$acceptedAt = $slotDecision.IndexOf('if (lease != null) return lease;')
$probeAt = $slotDecision.IndexOf('if (!probeWritable(root, out dataRootFault))')
$runningAt = $slotDecision.IndexOf('Application is already running!')
Assert-True ($mainUsesDecision -and $lookupAt -ge 0 -and $leaseAt -gt $lookupAt -and $acceptedAt -gt $leaseAt -and
    $probeAt -gt $acceptedAt -and $runningAt -gt $probeAt) (
    'a refused instance slot probes the data root for writability before it is reported as a running instance')

# N-startup-fatal-slot-order-01: Main hands the slot opening the replacement's one-shot wait, the opening runs it after the
# root lookup and before it asks for a slot, and the wait's line is logged once the log has started. --module-host-selftest
# observes one schedule of it on real slots ("slot-order:"); this pins that Main passes the shipped wait rather than none.
$slotWaitAt = $slotDecision.IndexOf('waitForReplaced();')
Assert-True ($mainBodyCore -cmatch 'Action waitForReplaced = \(\) => WaitForReplacedProcess\(replacedWait\.Add\);\s*IDisposable instanceLease = OpenStartupSlot\([^;]*?, waitForReplaced\);' -and
    $mainBodyCore -cmatch 'DiagnosticLog\.Start\(InstanceSlotOf\(instanceLease\)\);\s*foreach \(string line in replacedWait\)\s*DiagnosticLog\.Write\(LogCategory\.App, "info", null, line\);' -and
    $slotWaitAt -gt $lookupAt -and $slotWaitAt -lt $leaseAt) (
    'a replacement waits for the process it replaces before it claims a startup slot, and logs that wait once the log has started (N-startup-fatal-slot-order-01)')

# Both slots are probed with NO wait before either is retried for the lease timeout (RA-250): a held mutex is a
# definite answer, and the second allowed instance used to wait the whole 1000 ms on slot 1 before slot 2 was
# tried. The patient attempts stay, for a transient failure to open a free slot's lock file.
$slotBodyCore = Get-MethodBody $programCodeCore 'private static IDisposable TryAcquireInstanceSlot(string root)' $coreMemberStops
Assert-True (
    $slotBodyCore.Length -gt 0 -and
    $slotBodyCore.IndexOf('TryAcquireInstanceSlot(root, 1, 0) ?? TryAcquireInstanceSlot(root, 2, 0)') -ge 0 -and
    $slotBodyCore.IndexOf('TryAcquireInstanceSlot(root, 1, 0)') -lt $slotBodyCore.IndexOf('TryAcquireInstanceSlot(root, 1, InstanceSlotTimeoutMilliseconds)')
) 'both instance slots are probed with no wait before either is retried for the lease timeout, so a second instance does not wait on the first'

# The factory reset takes both slots before its first wipe and refuses a running instance (RA-245), and removes
# the Run entry with the files (RA-232). ORDER: probe, refusal test, then Wipe; the refusal CONDITION literally,
# for the same reason as above.
$factoryResetCodeCore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\FactoryReset.cs') -Raw)
$factoryRunBodyCore = Get-MethodBody $factoryResetCodeCore 'internal static int Run()' $coreMemberStops
$clearStartupBodyCore = Get-MethodBody $factoryResetCodeCore 'private static bool ClearStartupRegistration(List<string> log)' $coreMemberStops
Assert-True ($factoryRunBodyCore.Length -gt 0 -and $clearStartupBodyCore.Length -gt 0) 'FactoryReset.Run and ClearStartupRegistration were located'
$slotProbeAt = $factoryRunBodyCore.IndexOf('slot1 = Program.TryAcquireInstanceSlot(1, 0);')
$refuseAt = $factoryRunBodyCore.IndexOf('if (slot1 == null || slot2 == null)')
$firstWipeAt = $factoryRunBodyCore.IndexOf('Wipe(dataRoot,')
Assert-True (
    $slotProbeAt -ge 0 -and $refuseAt -gt $slotProbeAt -and $firstWipeAt -gt $refuseAt -and
    $factoryRunBodyCore -cmatch 'return RunningInstanceExitCode;' -and
    $factoryRunBodyCore -cmatch 'ok &= ClearStartupRegistration\(log\);' -and
    $clearStartupBodyCore -cmatch 'StartupRegistration\.Remove\(out detail\)'
) 'the factory reset takes both instance slots and refuses a running instance before its first wipe, and removes the Run entry with the files'

# A tick that throws is LOGGED, never shown in a modal box, and the pet respawns or is removed (RA-234). The
# catch used to show "Fatal Error" over the desktop, leave that pet's timer off for the session and write
# nothing anywhere. The catch logs before recovery, whose default calls Play(). WITNESS for the absence: the file still
# opens message boxes elsewhere (the local-XML drop path), so the pattern is one this check can see.
$formPetCodeCore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\FormCompanion.cs') -Raw)
$tickBodyCore = Get-MethodBody $formPetCodeCore 'private void Timer1_Tick(object sender, EventArgs e)' $coreMemberStops
$tickCatchAt = $tickBodyCore.IndexOf('catch (Exception ex)')
$tickCatchCore = if ($tickCatchAt -ge 0) { $tickBodyCore.Substring($tickCatchAt) } else { '' }
Assert-True ($tickBodyCore.Length -gt 0 -and $tickCatchCore.Length -gt 0 -and $formPetCodeCore -cmatch 'MessageBox\.Show\(') (
    'Timer1_Tick and its catch were located, and the file still has a message box elsewhere (WITNESS for the absence below)')
Assert-True (
    $tickCatchCore -cmatch 'StartUp\.AddDebugInfo\(StartUp\.DEBUG_TYPE\.error,\s*"tick failed: "' -and
    $tickCatchCore.IndexOf('"tick failed: "') -lt $tickCatchCore.IndexOf('if (isChild || _tickFaults >= MaximumTickFaults)') -and
    $tickCatchCore -cmatch 'try \{ Close\(\); \} catch \{ \}\s*return;\s*\}\s*try \{ RespawnAfterTickFault\(\); \}\s*catch \(Exception again\)' -and
    $formPetCodeCore -cmatch 'internal virtual void RespawnAfterTickFault\(\)\s*\{\s*Play\(\);\s*\}' -and
    $tickCatchCore -cnotmatch 'MessageBox\.Show'
) 'a tick that throws is logged, never shown in a modal box, before the pet respawns or is removed'

# The kill fade is tested BEFORE the next-animation roll and seeded from the opacity the pet shows (RA-235).
# Once the kill has played, nothing replaces CurrentAnimation, so the end-of-animation block runs on every fade
# tick: the roll it then discarded logged "no next animation found" ten times per converted pet, and a fade
# re-seeded at 1.0 popped a kill that had ramped to 0 back to full. The timer's Tag no longer carries the fade.
$nextStepBodyCore = Get-MethodBody $formPetCodeCore 'private void NextStep()' $coreMemberStops
$killTestAt = $nextStepBodyCore.IndexOf('if (CurrentAnimation.ID == Animations.AnimationKill)')
$firstRollAt = $nextStepBodyCore.IndexOf('Animations.SetNextSequenceAnimation(CurrentAnimation.ID')
Assert-True ($nextStepBodyCore.Length -gt 0 -and $firstRollAt -ge 0) 'NextStep and its next-animation roll were located'
# The distinctive words come FIRST in the label: PowerShell wraps a thrown message across lines and the
# mutation harness matched its expected fragment against single lines (the whole run of 2026-09-30 scored
# this case WRONG with the fragment sitting past the wrap; it rejoins a word-wrapped message since
# N-bd-w8-studio-1-02).
Assert-True (
    $killTestAt -ge 0 -and $killTestAt -lt $firstRollAt -and
    $nextStepBodyCore -cmatch 'KillFade\.Seed\(petOpacity\)' -and
    $nextStepBodyCore -cnotmatch 'timer1\.Tag'
) 'the kill fade is seeded from the opacity the pet shows, not 1.0, and the kill is tested before the next-animation roll'

# Every grip release in NextStep zeroes the velocity beside bNewAnimation (RA-236): x and y were computed from
# the climbing animation at the top of the tick and the position update still applied them, so the released
# pet took one step of the climb before it fell, which F263's comment said no longer happened. Counted as a
# ratio against the release count the F263 pin above establishes.
$releasesCore = ([regex]::Matches($nextStepBodyCore, 'ReleaseWindowGrip\(true\);')).Count
$zeroedReleasesCore = ([regex]::Matches($nextStepBodyCore, 'ReleaseWindowGrip\(true\);\s*\}?\s*bNewAnimation = true;\s*x = 0; y = 0;')).Count
Assert-True ($releasesCore -ge 4 -and $zeroedReleasesCore -eq $releasesCore) (
    "every grip release in NextStep zeroes the velocity beside its bNewAnimation ($zeroedReleasesCore of $releasesCore)")

# CheckTopWindow carries no inert title clause (RA-240): `|| sTitle == "sheep"` admitted nothing (companion
# windows are titled "Sheep", the comparison is ordinal) and the rect test admits them anyway. WITNESS: the
# F270 rect test is still in the body.
$checkTopBodyCore = Get-MethodBody $formPetCodeCore 'private bool CheckTopWindow(bool bCheck)' $coreMemberStops
Assert-True (
    $checkTopBodyCore.Length -gt 0 -and
    $checkTopBodyCore -cmatch 'rcTitleBar\.Bottom >= titleBarInfo\.rcTitleBar\.Top' -and
    $checkTopBodyCore -cnotmatch '"sheep"'
) 'CheckTopWindow decides an occluder by the title-bar rect alone, with no inert title clause'

# IsFullscreenActive answers a worker thread from its cache and never scans there (RA-242): the scan reads
# sheeps[] and every child list with List.ToArray, which is not a snapshot a concurrent UI-thread Add survives.
# ORDER: the thread test sits after the cache check and before the scan.
$startUpCodeCore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\StartUp.cs') -Raw)
$fullscreenGetterCore = Get-MethodBody $startUpCodeCore 'internal bool IsFullscreenActive' $coreMemberStops
$offThreadAt = $fullscreenGetterCore.IndexOf('Thread.CurrentThread.ManagedThreadId != uiThreadId')
Assert-True (
    $fullscreenGetterCore.Length -gt 0 -and $offThreadAt -ge 0 -and
    $offThreadAt -gt $fullscreenGetterCore.IndexOf('FullscreenCacheLife') -and
    $offThreadAt -lt $fullscreenGetterCore.IndexOf('FullscreenScan.BlockedMonitors(')
) 'IsFullscreenActive answers a worker thread from its cache, before any scan, and scans only on the UI thread'

# An empty or whitespace line is neither deferred nor shown (RA-243): SayWithDwell refuses it ahead of the
# stand-down guard, and the bubble refuses it ahead of measuring, so a white tail-and-box with no text cannot
# appear for the dwell.
$sayBodyCore = Get-MethodBody $formPetCodeCore 'internal void SayWithDwell(' $coreMemberStops
$formSpeechCodeCore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\FormSpeech.cs') -Raw)
$showSpeechBodyCore = Get-MethodBody $formSpeechCodeCore 'internal void ShowSpeech(string text, int anchorX, int petTopY, int petBottomY, int durationSeconds, bool faceLeft, DesktopAICompanion.Modules.SpeechStyle style)' $coreMemberStops
$whitespaceGuardAt = $sayBodyCore.IndexOf('if (string.IsNullOrWhiteSpace(text)) return;')
$emptyBubbleGuardAt = $showSpeechBodyCore.IndexOf('if (_fullText.Length == 0)')
Assert-True ($sayBodyCore.Length -gt 0 -and $showSpeechBodyCore.Length -gt 0) 'SayWithDwell and FormSpeech.ShowSpeech were located'
Assert-True (
    $whitespaceGuardAt -ge 0 -and $whitespaceGuardAt -lt $sayBodyCore.IndexOf('if (IsStoodDownForFullscreen)') -and
    $emptyBubbleGuardAt -ge 0 -and $emptyBubbleGuardAt -lt $showSpeechBodyCore.IndexOf('RecomputeGeometry(')
) 'an empty or whitespace line is refused before the stand-down guard in SayWithDwell and before the bubble measures it'

# NO <summary> BLOCK IS STACKED OVER ANOTHER in this lane's host files (RA-238, RA-266). The compiler accepts
# two <summary> elements on one member and IntelliSense shows the first, so a summary stranded above another
# member's describes the wrong thing forever; nine such stacks were found on 2026-09-30 (FormCompanion,
# StartUp, AudioOutput, ContextMenus, Program). Raw source, not comment-stripped, because comments ARE the
# subject. WITNESS first: the census recognises the shape on a literal sample.
$stackedSummaryPattern = '(?m)</summary>[ \t]*\r?\n(?:[ \t]*//[^\r\n]*\r?\n|[ \t]*\r?\n)*[ \t]*///[ \t]*<summary>'
$stackedSample = "    /// <summary>A</summary>`n    /// <remarks>r</remarks>`n    /// <summary>B</summary>`n    void M() { }"
Assert-True (([regex]::Matches($stackedSample, $stackedSummaryPattern)).Count -eq 1) (
    'WITNESS the stacked-summary census recognises a summary stacked over another')
$summaryCensusFiles = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'src\dotNet') -Filter '*.cs' -File |
    Where-Object { $_.Name -notin @('SecuritySelfTest.cs', 'RuntimeHardeningSelfTest.cs', 'AudioOutputSelfTest.cs', 'WpfOptionsSelfTest.cs') }) +
    @(Get-Item -LiteralPath (Join-Path $repoRoot 'src\Tools\XmlToDot.cs')) +
    @(Get-Item -LiteralPath (Join-Path $repoRoot 'src\LocalData\AnimationXML.cs'))
$stackedSites = @()
foreach ($censusFile in $summaryCensusFiles) {
    $censusText = Get-Content -LiteralPath $censusFile.FullName -Raw
    foreach ($stackedMatch in [regex]::Matches($censusText, $stackedSummaryPattern)) {
        $stackedSites += ($censusFile.Name + ':' + (($censusText.Substring(0, $stackedMatch.Index) -split "`n").Count))
    }
}
Assert-True ($summaryCensusFiles.Count -gt 20 -and $stackedSites.Count -eq 0) (
    "no <summary> block is stacked over another in this lane's host files ($($summaryCensusFiles.Count) files; stacked at: " +
    $(if ($stackedSites.Count -gt 0) { $stackedSites -join ', ' } else { 'none' }) + ')')

# ONE pet-XML cap (RA-225): CompanionCatalog reads the validator's constant instead of carrying a third 12 MiB
# literal, and AppSettingsDocument's literal (kept, because CoreTests compiles the settings store without the
# validator) is held equal to it as a NUMBER parsed from both sources, the F287/F124 shape.
$companionCatalogCodeCore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\CompanionCatalog.cs') -Raw)
$validatorCodeCore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\CompanionXmlValidator.cs') -Raw)
$settingsStoreCodeCore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\Portable\AppSettingsStore.cs') -Raw)
$validatorCap = [regex]::Match($validatorCodeCore, 'public const int MaximumXmlBytes = (\d+) \* (\d+) \* (\d+);')
$settingsCap = [regex]::Match($settingsStoreCodeCore, 'public const int MaximumXmlBytes = (\d+) \* (\d+) \* (\d+);')
Assert-True ($validatorCap.Success -and $settingsCap.Success) (
    'the validator and the settings store each declare one pet-XML cap as a product of three numbers')
Assert-True (
    $companionCatalogCodeCore -cmatch 'internal const int MaximumPetXmlBytes = CompanionXmlValidator\.MaximumXmlBytes;' -and
    $companionCatalogCodeCore -cnotmatch 'MaximumPetXmlBytes = \d' -and
    ([long]$validatorCap.Groups[1].Value * [long]$validatorCap.Groups[2].Value * [long]$validatorCap.Groups[3].Value) -eq
    ([long]$settingsCap.Groups[1].Value * [long]$settingsCap.Groups[2].Value * [long]$settingsCap.Groups[3].Value)
) 'the pet-XML cap is one number: CompanionCatalog reads the validator''s constant and the settings store''s literal equals it'

# ONE resolver for the running default type (RA-227, RA-265): StartUp.DefaultTypeId reads animations.PetTypeId
# (which F305 rekeys to the built-in on the fallback branch); PetTypeIdOf prefers the pet's own PetTypeId, then
# the registry, then that resolver; and the tray's "" speech entry reads the resolver, not the persisted active
# id. WITNESS for the two absences: the persisted id is still read where it means "what the user chose".
$petTypeIdOfBodyCore = Get-MethodBody $startUpCodeCore 'internal string PetTypeIdOf(FormCompanion pet)' $coreMemberStops
$defaultTypeIdBodyCore = Get-MethodBody $startUpCodeCore 'internal string DefaultTypeId' $coreMemberStops
$contextMenusCodeCore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\ContextMenus.cs') -Raw)
$speechKeyBodyCore = Get-MethodBody $contextMenusCodeCore 'private static string SpeechRoutingKey(string mixId)' $coreMemberStops
Assert-True (
    $petTypeIdOfBodyCore.Length -gt 0 -and $defaultTypeIdBodyCore.Length -gt 0 -and $speechKeyBodyCore.Length -gt 0 -and
    $startUpCodeCore -cmatch 'string activeId = Program\.MyData != null \? Program\.MyData\.GetActivePetId\(\)'
) 'PetTypeIdOf, DefaultTypeId and the tray''s SpeechRoutingKey were located, and the persisted id is still read where it means the user''s choice (WITNESS)'
Assert-True (
    $defaultTypeIdBodyCore -cmatch 'animations\.PetTypeId' -and
    $petTypeIdOfBodyCore.IndexOf('pet.PetTypeId') -ge 0 -and
    $petTypeIdOfBodyCore.IndexOf('pet.PetTypeId') -lt $petTypeIdOfBodyCore.IndexOf('petEntries.TryGetValue') -and
    $petTypeIdOfBodyCore -cmatch 'return DefaultTypeId;' -and $petTypeIdOfBodyCore -cnotmatch 'GetActivePetId' -and
    $speechKeyBodyCore -cmatch 'Program\.Mainthread\.DefaultTypeId' -and $speechKeyBodyCore -cnotmatch 'GetActivePetId'
) 'the running default type has one resolver: PetTypeIdOf prefers the pet''s own type and falls back to DefaultTypeId, and the tray''s speech key reads DefaultTypeId, neither the persisted active id'

# A same-Xml re-add answers the EXISTING entry (RA-226): CompanionTypeRegistry.Add returns the displaced entry,
# with its reference count, when it already owns the pair, instead of a fresh entry at 0 over the borrowed pair.
$registryCodeCore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\CompanionTypeRegistry.cs') -Raw)
$registryAddBodyCore = Get-MethodBody $registryCodeCore 'internal Entry Add(string id, Xml xml, Animations animations, bool transient = false)' $coreMemberStops
Assert-True (
    $registryAddBodyCore.Length -gt 0 -and
    $registryAddBodyCore -cmatch '(?s)if \(ReferenceEquals\(displaced\.Xml, xml\)\)\s*\{(?:(?!new Entry).)*?displaced\.IsTransient = transient;\s*return displaced;'
) 'CompanionTypeRegistry.Add returns the existing entry, with its reference count, for a re-add of the pair it already owns'
# Re-pointed at the merge of burn/host-shell (2026-10-01): its Add adopts a different Animations object over the same
# Xml before returning, so the branch is matched as "no new Entry between the ReferenceEquals test and the return"
# rather than as two adjacent statements.

# The tray's base items are disposed as trees BEFORE the menu (RA-228), the bold Font explicitly, and the icon is
# read under a using: once per process, at exit, so never soak-visible, and asserted as ORDER and SHAPE.
$menusDisposeBodyCore = Get-MethodBody $contextMenusCodeCore 'public void Dispose()' $coreMemberStops
$menusCreateBodyCore = Get-MethodBody $contextMenusCodeCore 'public ContextMenuStrip Create()' $coreMemberStops
Assert-True ($menusDisposeBodyCore.Length -gt 0 -and $menusCreateBodyCore.Length -gt 0) 'ContextMenus.Dispose and Create were located'
Assert-True (
    $menusDisposeBodyCore.IndexOf('foreach (ToolStripItem item in baseItems) DisposeItemTree(item);') -ge 0 -and
    $menusDisposeBodyCore.IndexOf('foreach (ToolStripItem item in baseItems) DisposeItemTree(item);') -lt $menusDisposeBodyCore.IndexOf('menu.Dispose();') -and
    $menusDisposeBodyCore -cmatch 'boldItemFont\.Dispose\(\)' -and
    $menusCreateBodyCore -cmatch 'using \(Icon trayIcon = Resources\.icon\) addPetMenuItem\.Image = trayIcon\.ToBitmap\(\);' -and
    $menusCreateBodyCore -cnotmatch 'Resources\.icon\.ToBitmap\(\)'
) 'the tray''s base items are disposed as trees before the menu, the bold Font is disposed, and the icon is read under a using'

# DesktopWindows' live walk is a SMOKE run (RA-230): no live assertion restates Snapshot, and the one FAIL the
# walk can raise is a throw. WITNESS: the pure MonitorIndexFor assertions above it are still there.
$desktopWindowsCodeCore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\DesktopWindows.cs') -Raw)
$desktopSelfTestBodyCore = Get-MethodBody $desktopWindowsCodeCore 'public static bool SelfTest()' $coreMemberStops
Assert-True (
    $desktopSelfTestBodyCore.Length -gt 0 -and
    ([regex]::Matches($desktopSelfTestBodyCore, 'MonitorIndexFor\(')).Count -ge 8 -and
    $desktopSelfTestBodyCore -cmatch 'FAIL live walk threw' -and
    $desktopSelfTestBodyCore -cnotmatch 'live walk exceeded its cap|z-order is not the list order|degenerate window survived|unbounded title survived|claims foreground'
) 'the live walk is a smoke whose one failure is a throw, and DesktopWindows.SelfTest asserts only the pure monitor attribution'

# Each <sound> is decoded ONCE per staged type and its base64 is not retained (RA-271): the loader takes the
# validator's proven bytes (the ARGUMENT), clears the base64 in the commit block beside the sheet's and the
# icon's, and the string-decoding AddSound stays only for a RootNode adopted without TryReadXml.
$xmlCodeCore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Xml.cs') -Raw)
$tryReadBodyCore = Get-MethodBody $xmlCodeCore 'public bool TryReadXml(string xmlText, out string error)' $coreMemberStops   # the one overload left after RA-270
$loadAnimationsBodyCore = Get-MethodBody $xmlCodeCore 'public void LoadAnimations(Animations animations)' $coreMemberStops
Assert-True ($tryReadBodyCore.Length -gt 0 -and $loadAnimationsBodyCore.Length -gt 0) 'Xml.TryReadXml and LoadAnimations were located'
Assert-True (
    $tryReadBodyCore -cmatch 'CompanionXmlValidator\.TryParse\(xmlText, out parsed, out sheetBytes, out iconBytes, out soundBytes, out error\)' -and
    $tryReadBodyCore -cmatch 'stagedSoundBytes = soundBytes;' -and
    $tryReadBodyCore.IndexOf('sound.Base64 = string.Empty;') -gt $tryReadBodyCore.IndexOf('AnimationXML.Header.Icon = string.Empty;') -and
    $loadAnimationsBodyCore -cmatch 'animations\.AddSound\(node\.Id, node\.Probability, node\.Loop, stagedSoundBytes\[i\]\);'
) 'the loader hands the validator''s decoded sound bytes to AddSound and clears the sound base64 in the commit block, so a sound is decoded once per staged type and its text is not retained'

# The window-walk plumbing is ONE definition (N-deadcode-07): FullscreenScan declares no P/Invoke of its own and
# reads DesktopWindows' imports and two filters through `using static`, which keeps the bare names the N-host-04
# pin above asserts. WITNESS: DesktopWindows still declares them. FormCompanion.NativeMethods' own copy for the
# title-bar walk is recorded (F257), not counted here.
$fullscreenScanCodeCore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\FullscreenScan.cs') -Raw)
Assert-True (
    ([regex]::Matches($desktopWindowsCodeCore, 'DllImport')).Count -ge 6 -and
    ([regex]::Matches($desktopWindowsCodeCore, 'internal static bool IsCloaked\(IntPtr hWnd\)')).Count -eq 1 -and
    ([regex]::Matches($desktopWindowsCodeCore, 'internal static bool IsShell\(IntPtr hWnd\)')).Count -eq 1 -and
    $fullscreenScanCodeCore -cmatch 'using static DesktopAICompanion\.DesktopWindows;' -and
    $fullscreenScanCodeCore -cnotmatch 'DllImport' -and
    $fullscreenScanCodeCore -cnotmatch 'static bool IsCloaked\(|static bool IsShell\('
) 'the fullscreen scan reads the window-walk imports and the two filters from DesktopWindows and declares none of its own'

# Every Process.Start in OptionsWindow.cs is using-wrapped (RA-123, the two sites the Fortunes lane's line
# left to this lane): a Process returned by a shell-execute Start and dropped is a finalizer-reclaimed handle
# per click. Counted as a ratio, so a third site added later is held to the rule; the lower bound is the
# positive control that the file still starts processes at all. The label leads with the file, so the
# mutation harness's fragment survives PowerShell's wrap.
$optionsWindowCodeCore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\Portable\Wpf\OptionsWindow.cs') -Raw)
$optionsProcessStarts = ([regex]::Matches($optionsWindowCodeCore, 'Process\.Start\(')).Count
$optionsUsingWrapped = ([regex]::Matches($optionsWindowCodeCore, 'using \(System\.Diagnostics\.Process\.Start\(')).Count
Assert-True ($optionsProcessStarts -ge 2 -and $optionsUsingWrapped -eq $optionsProcessStarts) (
    "OptionsWindow.cs: every Process.Start is using-wrapped ($optionsUsingWrapped of $optionsProcessStarts)")

# The validator's oversize refusals name the cap they enforce (N-burn-tools-03): both format their figure through
# MebibytesOf(MaximumXmlBytes), and the comment-stripped file carries no literal "<digits> MiB" anywhere, so a raised
# constant cannot leave a message naming the old figure (the converter's residue has formatted this way since RA-376).
# WITNESS for the absence: the constant's own declaration is present in the same stripped text, so an empty or wrong
# read cannot pass by saying nothing; the count of formatted sites follows, so a refusal that drops the helper AND
# the figure is seen too. The absence check is judged before the count on purpose: the mutation harness expects
# the absence label when a literal comes back.
Assert-True ($validatorCodeCore -cmatch 'public const int MaximumXmlBytes = \d+ \* 1024 \* 1024;') (
    'WITNESS: CompanionXmlValidator.cs declares MaximumXmlBytes in the comment-stripped text the literal-figure check reads')
Assert-True ($validatorCodeCore -cnotmatch '\d\s*MiB') 'CompanionXmlValidator.cs carries no literal MiB figure'
Assert-True (([regex]::Matches($validatorCodeCore, 'MebibytesOf\(MaximumXmlBytes\)')).Count -eq 2) (
    'both validator refusals for an oversize pet format their figure from MaximumXmlBytes')

# FormCompanion's drag-drop read refuses an oversize pet with the same sentence, formatted from the bound it enforces
# (N-burn-host-core-01, filed beside the hand-over). Scoped to the method, so the rest of the file's prose is not judged.
$readBoundedPetBodyCore = Get-MethodBody $formPetCodeCore 'private static string ReadBoundedPetXml(string file)' $coreMemberStops
Assert-True (
    $readBoundedPetBodyCore.Length -gt 0 -and
    $readBoundedPetBodyCore -cmatch 'CompanionXmlValidator\.MebibytesOf\(maximumBytes\)' -and
    $readBoundedPetBodyCore -cnotmatch '\d\s*MiB'
) 'the drop read''s oversize refusal formats its figure from the bound it enforces and carries no literal MiB figure'

# AudioOutput's custom-notification refusal names the cap it enforces (N-burn-host-core-02, the third site of the
# N-burn-tools-03 shape): the comment-stripped file carries no literal "<digits> MiB" (the three prose mentions name
# the constant now, and they are stripped here anyway), and the refusal formats from MaximumCustomFileBytes through
# the validator's helper. WITNESS for the absence: the constant's own declaration is present in the same stripped text.
Assert-True ($audioOutputCodeCore -cmatch 'internal const long MaximumCustomFileBytes = \d+ \* 1024 \* 1024;') (
    'WITNESS: AudioOutput.cs declares MaximumCustomFileBytes in the comment-stripped text the literal-figure check reads')
Assert-True ($audioOutputCodeCore -cnotmatch '\d\s*MiB') 'AudioOutput.cs carries no literal MiB figure'
Assert-True ($audioOutputCodeCore -cmatch 'CompanionXmlValidator\.MebibytesOf\(MaximumCustomFileBytes\)') (
    'the custom-notification refusal formats its figure from MaximumCustomFileBytes')

# The broadcast half of the same rule (N-host-shell-01): StartUp's styled SayAll offers the style too, and the
# plain pair is refused in that body.
$styledSayAllBody = Get-MethodBody (Remove-LineComments $startUpSource) 'public void SayAll(string text, DesktopAICompanion.Modules.SpeechStyle style)' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True (
    $styledSayAllBody.Length -gt 0 -and
    $styledSayAllBody -cmatch 'Host\.RaiseSpeechRequest\(null, text, style\)' -and
    $styledSayAllBody -cnotmatch 'Host\.RaiseSpeechRequest\(null, text\)'
) 'a styled broadcast offered to the speech chain carries its style, so a claiming voice module can re-show it styled'

# LocalData builds no OpenExeConfiguration candidate (N-deadcode-06, RA-309): the call cost a measured 226 ms
# median per launch for a path that can never name the DesktopPet-era file. WITNESS: the two legacy paths are
# still what the migration gets.
$legacyCandidatesCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\Portable\LocalData.cs') -Raw)
Assert-True (
    $legacyCandidatesCode -cnotmatch 'OpenExeConfiguration' -and
    $legacyCandidatesCode -cnotmatch 'System\.Configuration\.' -and
    $legacyCandidatesCode -cmatch 'return new List<string>\(AppPaths\.LegacySettingsFiles\);'
) 'LocalData builds its legacy settings candidates from AppPaths.LegacySettingsFiles alone, with no System.Configuration lookup'

# The Modules pane's five restart sites go through Program.TryRequestRestartAfterSave (RA-248, RA-249): the
# restart is asked for only after the marker write (or, for an install, the loadable-DLL check; for Update all,
# at least one marker write) succeeded, and a failure reaches the status line. COUNTED: every RestartToApply call
# in the pane sits inside a helper call (two inside the helper's restart delegate, two passed as the method group,
# and Update all's, which passes its staged count), so a site that bypasses the helper leaves the two counts
# unequal. Re-pointed 2026-10-02 by lane feature/modules-update-all, which added the fifth site; the one-change
# overload's forward to RestartToApply(1) is the definition, not a site, and no pattern here matches it.
$modulesPaneRestartCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\Portable\Wpf\ModulesPaneControl.cs') -Raw)
$restartHelperCalls = ([regex]::Matches($modulesPaneRestartCode, 'Program\.TryRequestRestartAfterSave\(')).Count
$restartSiteCalls = ([regex]::Matches($modulesPaneRestartCode, 'RestartToApply\(\);')).Count +
    ([regex]::Matches($modulesPaneRestartCode, ',\s*RestartToApply\);')).Count +
    ([regex]::Matches($modulesPaneRestartCode, 'RestartToApply\(staged\.Count\);')).Count
Assert-True ($restartHelperCalls -eq 5 -and $restartSiteCalls -eq 5) (
    "the Modules pane's five restart sites all go through Program.TryRequestRestartAfterSave (helper calls $restartHelperCalls, restart sites $restartSiteCalls)")



# ---- lane fix/deadcode ----
# (invariants added by lane fix/deadcode go directly below this line)

# The four reserved animation names exist as ONE array (PetGraph.ReservedEntryPointNames, read by the emitter,
# the graph and PetStudio since F432) and as the loader's switch in src/dotNet/Xml.cs. The converter's csproj
# asserts the loader still binds each of the four names it knows; nothing compared the ARRAY with the loader,
# so an element removed from it, or a fifth entry point added to the loader, built clean. Both sets are parsed
# from comment-stripped source and compared as sorted lists.
$petGraphCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'tools\ShimejiConvert.Engine\PetGraph.cs') -Raw)
$xmlLoaderCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Xml.cs') -Raw)
$reservedArray = [regex]::Match($petGraphCode, 'ReservedEntryPointNames\s*=\s*\{([^}]*)\}')
$reservedNames = @([regex]::Matches($reservedArray.Groups[1].Value, '"([a-z]+)"') |
    ForEach-Object { $_.Groups[1].Value } | Sort-Object)
$loaderNames = @([regex]::Matches($xmlLoaderCode, 'case\s+"([a-z]+)":\s*animations\.Animation[A-Za-z]+\s*=\s*node\.Id') |
    ForEach-Object { $_.Groups[1].Value } | Sort-Object)
Assert-True ($reservedArray.Success -and $reservedNames.Count -gt 0 -and $loaderNames.Count -gt 0 -and
    (($reservedNames -join ',') -ceq ($loaderNames -join ','))) (
    'PetGraph.ReservedEntryPointNames names exactly the animation names Xml.cs binds as entry points (array ' +
    ($reservedNames -join ',') + '; loader ' + ($loaderNames -join ',') + ')')



# ---- lane fix/scripts ----
# (invariants added by lane fix/scripts go directly below this line)

# NO RUNNER-SUPPLIED EXPRESSION IS PASTED INTO A release.yml RUN BODY. The workflow's own rule, stated
# at its tag step ("The three ${{ }} values arrive through env, never interpolated into the script
# body"), was applied to the dispatch input and not to `vars.SIGN_TIMESTAMP_URL`, which sat between
# single quotes in the two build steps' run bodies -- the steps that run with the imported signing
# certificate in the store (F002). GitHub expands `${{ }}` before pwsh parses the text, so a value
# that closes the literal runs as PowerShell, and validating it afterwards is the wrong order.
#
# Asserted per STEP rather than per file, because `inputs.tag` is legitimately interpolated into the
# `concurrency:` group above the steps: each slice from one `- name:` to the next is cut at its `run:`
# line and only the part AFTER `run:` is judged. That is meaningful because every step's `env:` block
# sits above its `run:`. Comment lines are dropped first so the prose explaining the rule cannot
# trip it. The first assertion is the positive control: the file still has run bodies to judge and
# still routes the URL through env at all, so deleting the mapping cannot pass as "nothing pasted".
$releaseStepsText = Get-Content -LiteralPath (Join-Path $repoRoot '.github\workflows\release.yml') -Raw
$releaseRunBodies = @()
foreach ($releaseStep in @([regex]::Split($releaseStepsText, '(?m)^      - name:') | Select-Object -Skip 1)) {
    $runKeyAt = [regex]::Match($releaseStep, '(?m)^        run:')
    if ($runKeyAt.Success) {
        $releaseRunBodies += ($releaseStep.Substring($runKeyAt.Index) -replace '(?m)^[ \t]*#.*$', '')
    }
}
$signTimestampEnvMappings = [regex]::Matches(
    $releaseStepsText, '(?m)^          SIGN_TIMESTAMP_URL: \$\{\{ vars\.SIGN_TIMESTAMP_URL \}\}[ \t]*$').Count
Assert-True ($releaseRunBodies.Count -ge 5 -and $signTimestampEnvMappings -ge 2) (
    "release.yml has countable run bodies (found $($releaseRunBodies.Count)) and maps " +
    "SIGN_TIMESTAMP_URL through env in both build steps (found $signTimestampEnvMappings)")
Assert-True (@($releaseRunBodies | Where-Object { $_ -cmatch '\$\{\{\s*(vars|secrets|inputs)\.' }).Count -eq 0) (
    'no release.yml run body interpolates a vars./secrets./inputs. expression; they arrive through env')

# THE GUI SMOKES' PROCESS SWEEPS ARE SCOPED TO THIS CHECKOUT. tests\tray-menu-smoke.ps1 and
# tests\debug-menu-smoke.ps1 stop stray DesktopAICompanion instances before and after a run, so a stale
# one cannot hold the exe or be graded as the build under test, and the filter was
# `$_.Path -like '*\build\*'`: every OTHER worktree's build output on this box matches that as well
# (D:\...\.dac-worktrees\<lane>\build\...), so a coordinator smoke run killed a lane's self-test or
# mutation-harness exe mid-run and scored it a spurious FIRED or a missing marker (N-scripts-01, found
# 2026-09-30). The sweeps now compare against the script's own `$buildRoot = Join-Path $repo 'build\'`.
#
# Asserted on the AST rather than the text, the way the signing guard above is: a comment that quotes
# the old literal can neither satisfy nor trip it. Positive control first -- the definition exists and
# every Where-Object filter that reads `.Path` calls StartsWith($buildRoot, OrdinalIgnoreCase) -- then the
# negative: the old wildcard appears as a string constant nowhere in the script.
foreach ($sweepScript in @('tests\tray-menu-smoke.ps1', 'tests\debug-menu-smoke.ps1')) {
    $sweepTokens = $null
    $sweepErrors = $null
    $sweepAst = [System.Management.Automation.Language.Parser]::ParseFile(
        (Join-Path $repoRoot $sweepScript), [ref]$sweepTokens, [ref]$sweepErrors)
    $sweepFilters = @($sweepAst.FindAll({ param($node)
            $node -is [System.Management.Automation.Language.CommandAst] -and
            $node.GetCommandName() -eq 'Where-Object' -and $node.Extent.Text -match '\$_\.Path' }, $true) |
        ForEach-Object { $_.Extent.Text })
    $sweepRootDefinitions = @($sweepAst.FindAll({ param($node)
            $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and
            $node.Left.Extent.Text -eq '$buildRoot' -and
            $node.Right.Extent.Text -like "*Join-Path `$repo 'build\'*" }, $true)).Count
    $sweepScopedFilter = [regex]::Escape('.StartsWith($buildRoot, [StringComparison]::OrdinalIgnoreCase)')
    $sweepUnscoped = @($sweepFilters | Where-Object { $_ -notmatch $sweepScopedFilter }).Count
    $sweepOldLiterals = @($sweepAst.FindAll({ param($node)
            $node -is [System.Management.Automation.Language.StringConstantExpressionAst] -and
            $node.Value -eq '*\build\*' }, $true)).Count
    # The distinctive words come FIRST in both labels: PowerShell wraps a thrown message across lines
    # and mutate-hardening-guards.py matched the expected fragment against single lines (it rejoins a
    # word-wrapped message since N-bd-w8-studio-1-02).
    Assert-True ($sweepErrors.Count -eq 0 -and $sweepRootDefinitions -eq 1 -and $sweepFilters.Count -ge 2 -and $sweepUnscoped -eq 0) (
        "sweeps scoped to this checkout: $sweepScript defines `$buildRoot from `$repo and its " +
        "$($sweepFilters.Count) process sweep(s) all compare against it ($sweepUnscoped do not)")
    Assert-True ($sweepOldLiterals -eq 0) (
        "no other checkout's build output: $sweepScript no longer carries the '*\build\*' wildcard in its sweeps")
}

# ---- lane feature/modules-update-all ----
# (invariants added by lane feature/modules-update-all go directly below this line)

# THE MODULES PANE'S SHIPPED SEAMS ARE THE REAL CALLS. --wpf-options-selftest presses Update and Update all on a
# pane built over fakes (ModulesPaneSeams), so every behavioural check of the update path reads the FAKES; what
# ships is ModulesPaneSeams.Live, which no running check can see. A Live that skipped the catalog's hash, answered
# its own questions, marked nothing or counted a pane as loaded would pass that self-test untouched. So the wiring
# is pinned here by its arguments, and the update path is held to asking and downloading ONLY through the seams:
# a direct MessageBox.Show or DownloadVerifiedAsync there is the one call the self-test never answers (a headless
# modal box would hang it) and the shipped pane always makes. Positive control first (the update path and Live
# were found), then the wiring as the WITNESS that these patterns match this source, then the absence.
$updatePathPaneCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\Portable\Wpf\ModulesPaneControl.cs') -Raw)
$updatePathStops = @("`n        private ", "`n        internal ", "`n        public ")
$liveSeamsWiring = Get-MethodBody $updatePathPaneCode 'internal static ModulesPaneSeams Live()' $updatePathStops
$updatePathBodies = @(@(
        'private async Task UpdateModuleAsync(CatalogModule module, string folder, Button update)',
        'private bool ConfirmUpdatePermissions(CatalogModule module, string folder, out ModulePermissions added)',
        'private async Task<string> StageUpdateAsync(CatalogModule module, string folder, CancellationToken token)',
        'private async Task UpdateAllAsync()',
        'private void RestartToApply(int changes)') |
    ForEach-Object { Get-MethodBody $updatePathPaneCode $_ $updatePathStops })
Assert-True ($liveSeamsWiring.Length -gt 0 -and $updatePathBodies.Count -eq 5 -and
    @($updatePathBodies | Where-Object { $_.Length -eq 0 }).Count -eq 0) (
    'ModulesPaneSeams.Live and the five update-path methods of the Modules pane were located')
Assert-True (
    $liveSeamsWiring -cmatch 'RemoteCatalogClient\.DownloadVerifiedAsync\(m\.Url, m\.Sha256, RemoteCatalogClient\.MaximumModuleBytes,\s*proxySignIn: (?:true|false), cancellationToken: t\)' -and
    $liveSeamsWiring -cmatch 'MessageBox\.Show\(text, caption, MessageBoxButton\.YesNo, icon\) == MessageBoxResult\.Yes' -and
    $liveSeamsWiring -cmatch 'PublishStaged = DesktopAICompanion\.Plugins\.PendingModuleUpdates\.PublishStaged,' -and
    $liveSeamsWiring -cmatch 'IsStaged = DesktopAICompanion\.Plugins\.PendingModuleUpdates\.IsStaged,' -and
    $liveSeamsWiring -cmatch 'IsBeingRemoved = DesktopAICompanion\.Plugins\.PendingModuleRemovals\.IsMarked,' -and
    $liveSeamsWiring -cmatch 'StagingRoot = DesktopAICompanion\.Plugins\.PendingModuleUpdates\.DefaultStagingRoot,' -and
    $liveSeamsWiring -cmatch 'LoadedInfo = ModulesPaneControl\.LiveLoadedInfo,' -and
    $liveSeamsWiring -cmatch 'CountsAsLoaded = false,'
) 'WITNESS the shipped Modules pane seams are the real calls: the hash-checked download, a MessageBox Yes, the real markers, staging root and live infos, and never loaded by pretence'
Assert-True (@($updatePathBodies | Where-Object {
            $_ -cmatch 'MessageBox\.Show\(' -or $_ -cmatch 'RemoteCatalogClient\.DownloadVerifiedAsync\(' }).Count -eq 0) (
    'the Modules pane update path asks and downloads only through its seams, never a direct MessageBox.Show or DownloadVerifiedAsync')

# UPDATE ALL ASKS EVERY CONSENT BEFORE ITS FIRST DOWNLOAD. The row's order check above reads UpdateModuleAsync only,
# and Update all has a consent loop and a fetch loop of its own: a consent placed after the first StageUpdateAsync
# would put a payload on disk before the question that could have refused it. Read from UpdateAllAsync's
# comment-stripped body, the LAST consent call must come before the FIRST stage call. The runtime half, that no
# question is asked once a download has begun (so the two loops are not interleaved either), is the consent case
# of --wpf-options-selftest, which records how many downloads had begun at each question.
$updateAllCode = $updatePathBodies[3]
$lastConsentAt = $updateAllCode.LastIndexOf('ConfirmUpdatePermissions(')
$firstStageAt = $updateAllCode.IndexOf('StageUpdateAsync(')
Assert-True ($lastConsentAt -ge 0 -and $firstStageAt -ge 0 -and $lastConsentAt -lt $firstStageAt) (
    "Update all puts every consent to the user BEFORE its first download (last consent at $lastConsentAt, first download at $firstStageAt)")
# ---- lane feature/aibrain-standdown ----
# (invariants added by lane feature/aibrain-standdown go directly below this line)

# THE AUTOMATIC PATHS DECLINE FOR REMEMBRANCE BEFORE THEY ASK. Remembrance's busy flag (aibrain 1.2.0) is checked in the
# three places the fullscreen guard is: in OnDrop and OnPokeReaction, where declining is what lets the responder chain
# fall through to Fortunes, and in Ask for the hotkey and the tray row. Ask's copy refuses a responder's turn too, so
# while that refusal was log-only, deleting either responder's own check changed nothing the module self-test could
# observe (the turn was refused one call later with the same false); mutation testing showed it for this lane's two
# responder cases. Ask's refusal now speaks, so the self-test sees a responder that lost its check speak where it should
# be silent; this source check stays as the second pin, and asserts the ORDER on comment-stripped bodies: the
# release-free predicate before the Ask call. Positive control first: the predicate is defined and both bodies sliced.
$aiBrainStandDownCode = Remove-LineComments $aiBrainSource
$standDownDropBody = Get-MethodBody $aiBrainStandDownCode 'private bool OnDrop(ICompanion pet)'
$standDownPokeBody = Get-MethodBody $aiBrainStandDownCode 'private bool OnPokeReaction(ICompanion pet)'
Assert-True ($aiBrainStandDownCode.IndexOf('private string RemembranceBlockingPhase()', [StringComparison]::Ordinal) -ge 0 -and
    $standDownDropBody.Length -gt 0 -and $standDownPokeBody.Length -gt 0) (
    'the Remembrance predicate and the AI drop and poke responders were found (positive control for the order check)')
$dropRemembranceAt = $standDownDropBody.IndexOf('if (RemembranceBlockingPhase() != null) return false;', [StringComparison]::Ordinal)
$dropAskAt = $standDownDropBody.IndexOf('return Ask(pet, true);', [StringComparison]::Ordinal)
$pokeRemembranceAt = $standDownPokeBody.IndexOf('if (RemembranceBlockingPhase() != null) return false;', [StringComparison]::Ordinal)
$pokeAskAt = $standDownPokeBody.IndexOf('return Ask(pet, false);', [StringComparison]::Ordinal)
Assert-True ($dropRemembranceAt -ge 0 -and $dropAskAt -gt $dropRemembranceAt -and
    $pokeRemembranceAt -ge 0 -and $pokeAskAt -gt $pokeRemembranceAt) (
    'the drop and the poke decline for Remembrance BEFORE they ask, so Fortunes answers instead (feature/aibrain-standdown)')
# ---- lane feature/cli-backend ----
# (invariants added by lane feature/cli-backend go directly below this line)

# THE CODING-AGENT CLI RUNNER EXISTS ONCE, AND BOTH MODULES COMPILE THAT ONE. AI Brain and Remembrance run Claude Code and
# Codex through shared/CodingAgentCli (aibrain 1.3.0, remembrance 2.1.0): the flags, the executable trust rules and the
# failure wording are one policy, and a copy in a module folder would be the second implementation that drifts. The
# copies are counted over the branch's files (git ls-files, as the redirect scan above), so an untracked copy counts too.
$cliProjectLink = '<Compile Include="..\..\shared\CodingAgentCli\CodingAgentCli.cs"'
$cliAiBrainProject = Get-Content -LiteralPath (Join-Path $repoRoot 'modules\AiBrain\AiBrain.csproj') -Raw
$cliRemembranceProject = Get-Content -LiteralPath (Join-Path $repoRoot 'modules\Remembrance\Remembrance.csproj') -Raw
Assert-True ($cliAiBrainProject.Contains($cliProjectLink) -and $cliRemembranceProject.Contains($cliProjectLink) -and
    $cliRemembranceProject.Contains('<Compile Include="..\AiBrain\engine\AiExecutablePolicy.cs"')) (
    'AI Brain and Remembrance both compile the shared CLI runner by link, and Remembrance the trust rules it applies (feature/cli-backend)')
$cliRunnerCopies = @(Get-TrackedFiles -GitArguments 'ls-files', '-co', '--exclude-standard', '--', '*CodingAgentCli.cs')
Assert-True ($cliRunnerCopies.Count -eq 1 -and $cliRunnerCopies[0] -ceq 'shared/CodingAgentCli/CodingAgentCli.cs') (
    "the CLI runner exists once, in shared/CodingAgentCli (found $($cliRunnerCopies -join ', '))")

# THE REAL CHILD IS DRAINED BEFORE IT IS FED, AND THE FEED IS NOT AWAITED AHEAD OF THE EXIT. RunRealProcessAsync is the one
# part of the runner the module self-tests cannot reach: they drive a fake through the process seam, because no self-test
# starts a child. Both readers start before the first byte of stdin goes in (a CLI that fills its stdout pipe before it
# reads its stdin would otherwise deadlock the feed), the feed is a task the exit wait does not sit behind (a CLI that
# never reads its stdin would otherwise hang the call past its bound), and a cancelled wait kills the whole tree. Sliced
# to the method, comment-stripped, the old shape's absence first and then the ORDER.
$cliRunnerCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'shared\CodingAgentCli\CodingAgentCli.cs') -Raw)
$cliRealRun = Get-MethodBody $cliRunnerCode 'internal static async Task<CliProcessResult> RunRealProcessAsync(' @(
    "`n        private ", "`n        internal ")
Assert-True ($cliRealRun.Length -gt 0) 'RunRealProcessAsync could be sliced out for its drain-order checks'
Assert-True ($cliRealRun -cnotmatch 'await\s+FeedAsync\(' -and $cliRealRun -cnotmatch 'await\s+feed\b') (
    'the CLI runner never awaits its stdin feed ahead of the exit wait')
$cliErrorPumpAt = $cliRealRun.IndexOf('new BoundedPump(process.StandardError', [StringComparison]::Ordinal)
$cliFeedAt = $cliRealRun.IndexOf('Task feed = FeedAsync(process, standardInput);', [StringComparison]::Ordinal)
$cliWaitAt = $cliRealRun.IndexOf('await process.WaitForExitAsync(cancellationToken)', [StringComparison]::Ordinal)
$cliKillAt = $cliRealRun.IndexOf('try { process.Kill(true); } catch { }', [StringComparison]::Ordinal)
Assert-True ($cliErrorPumpAt -ge 0 -and $cliFeedAt -gt $cliErrorPumpAt -and $cliWaitAt -gt $cliFeedAt -and $cliKillAt -gt $cliWaitAt) (
    "the CLI runner drains both streams, then feeds stdin, then waits for the exit under the token and kills the tree when it fires (readers $cliErrorPumpAt, feed $cliFeedAt, wait $cliWaitAt, kill $cliKillAt)")

# THE REFUSED ALTERNATIVES STAY REFUSED. Codex's model comes from THIS CLI's own `codex debug models`, never from
# ~/.codex/models_cache.json (every Codex app on the machine rewrites that shared file with its version's list), and Codex
# runs on the user's own login: no CODEX_HOME of the module's, no auth.json read or copied (refresh tokens are single-use,
# so a copy that renews first signs the user out of every other Codex they run). Comment-stripped code of the runner, its
# self-check and both modules; the WITNESS is the catalog call the pick does make.
$cliScanFiles = @((Join-Path $repoRoot 'shared\CodingAgentCli\CodingAgentCliSelfCheck.cs')) +
    @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'modules\AiBrain') -Filter '*.cs' -Recurse -File |
        Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' } | ForEach-Object { $_.FullName }) +
    @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'modules\Remembrance') -Filter '*.cs' -Recurse -File |
        Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' } | ForEach-Object { $_.FullName })
# Widened by lane feature/host-abi-180 (host 1.8.0): the host now keeps the token (HostCredentialStore, behind CompanionHost's
# IHostCredentials), so its code is scanned with the runner's, and the host may no more put it on this process than they may.
$cliScanFiles += @((Join-Path $repoRoot 'src\dotNet\Plugins\HostCredentialStore.cs'), (Join-Path $repoRoot 'src\dotNet\Plugins\CompanionHost.cs'))
$cliScanCode = $cliRunnerCode + "`n" + (@($cliScanFiles | ForEach-Object { Remove-LineComments (Get-Content -LiteralPath $_ -Raw) }) -join "`n")
Assert-True ($cliScanFiles.Count -ge 20 -and $cliRunnerCode.Contains('new[] { "debug", "models" }')) (
    "WITNESS Codex's model is picked from its own catalog call, debug models ($($cliScanFiles.Count) files scanned besides the runner)")
Assert-True ($cliScanCode -cnotmatch 'models_cache' -and $cliScanCode -cnotmatch 'auth\.json' -and $cliScanCode -cnotmatch 'CODEX_HOME') (
    'no code reads models_cache.json, touches auth.json or sets a CODEX_HOME of its own (feature/cli-backend)')

# THE SIGN-IN TOKEN REACHES A CLAUDE CODE CHILD AND NOTHING ELSE (aibrain 1.3.1, remembrance 2.1.1). A module's saved
# `claude setup-token` token is put on the child the runner starts, in ApplyClaudeToken, and nowhere else: set on THIS
# process it would reach every program the app starts, and set for the user it would outrank the user's own /login in
# every Claude Code on the machine. The self-tests read each child's environment through the fake, so a process-wide or
# user-wide write is the one shape they cannot see. Comment-stripped code of the runner, its self-check and both modules.
$cliTokenApply = Get-MethodBody $cliRunnerCode 'internal static void ApplyClaudeToken(' @("`n        private ", "`n        internal ")
$cliTokenWrites = [regex]::Matches($cliScanCode, '\["CLAUDE_CODE_OAUTH_TOKEN"\]\s*=(?!=)').Count
Assert-True ($cliTokenApply.Contains('environment["CLAUDE_CODE_OAUTH_TOKEN"] = token;') -and $cliTokenWrites -eq 1 -and
    $cliScanCode -cnotmatch 'SetEnvironmentVariable\s*\([^;]*CLAUDE_CODE_OAUTH_TOKEN') (
    "the sign-in token is put on a Claude Code child in ApplyClaudeToken alone, never on this process or for the user ($cliTokenWrites writes)")

# EVERY STARTED TURN IS RECORDED FOR AI BRAIN'S STATUS CARD, AND A FAILED ONE ONLY BY ITS CLASS. AskCoreAsync is where a
# started turn ends, and the module self-test stops every turn before it (AskSinkForDiagnostics), because the rest needs a
# screen; so the record's position is pinned here, as an ORDER: after the session answers and before the early return a
# silent turn takes, or a failed ask would leave the card naming the remark before it. The failure the card shows is the
# brain's LastFailure, set in AskAboutScreenAsync's catch from the CLI's outcome class or DescribeError's category, never
# from an exception's message: what a CLI said can name an account, and the card is on screen. Comment-stripped bodies.
$cliAskCore = Get-MethodBody $aiBrainStandDownCode 'private async Task AskCoreAsync(' @("`n        private ", "`n        internal ")
Assert-True ($cliAskCore.Length -gt 0) 'AskCoreAsync could be sliced out for its Status card order check'
$cliAskAt = $cliAskCore.IndexOf('await session.AskAsync(', [StringComparison]::Ordinal)
$cliRecordAt = $cliAskCore.IndexOf('RecordRemark(DateTime.Now, clock.ElapsedMilliseconds,', [StringComparison]::Ordinal)
$cliSilentAt = $cliAskCore.IndexOf('if (r == null || string.IsNullOrWhiteSpace(r.Text)) return;', [StringComparison]::Ordinal)
Assert-True ($cliAskAt -ge 0 -and $cliRecordAt -gt $cliAskAt -and $cliSilentAt -gt $cliRecordAt) (
    "every started AI Brain turn is recorded for the Status card after the session answers and before a silent turn returns (ask $cliAskAt, record $cliRecordAt, return $cliSilentAt)")
$cliBrainCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'modules\AiBrain\engine\AiBrain.cs') -Raw)
$cliAskAbout = Get-MethodBody $cliBrainCode 'public async Task<BrainResponse> AskAboutScreenAsync(' @("`n        internal ", "`n        private ", "`n        public ")
Assert-True ($cliAskAbout.Length -gt 0 -and $cliAskAbout.Contains('LastFailure = null;')) (
    'AskAboutScreenAsync could be sliced out, and clears its last failure as each ask starts')
# Re-pointed by lane feature/codex-config-refusal (aibrain 1.5.6): the brief of the ANSWER, which for a setting Codex
# refused names the setting and what to do (CodingAgentCliText.Brief(CliAnswer)); still never an exception's message.
Assert-True ($cliAskAbout.Contains('CodingAgentCliText.Brief(cliFailure.Answer)') -and $cliAskAbout.Contains(': DescribeError(ex);') -and
    $cliAskAbout -cnotmatch 'LastFailure\s*=[^;]*\.Message') (
    "AI Brain's last failure, which the Status card shows, is a class or a category and never an exception's message")

# ---- lane feature/catalog-insight ----
# (invariants added by lane feature/catalog-insight go directly below this line)

# BUG-014: on 2026-10-06 a catalog every installed app refused reached master with every check green, because nothing
# ran the app's own parser over the repository's catalog.json, and the panes then called a catalog that was reached and
# refused "Couldn't reach the catalog". The runtime halves are --catalog-selftest (the parser, the words, the app-version
# read) and --wpf-options-selftest (the Modules pane); these pin the WIRING no running check can see, on comment-stripped
# sources: what each path is handed, and in what order it acts. PowerShell sources lose their whole-line # comments.
function Remove-PsLineComments {
    param([string] $Text)
    return (($Text -split "`n") | Where-Object { $_ -notmatch '^\s*#' }) -join "`n"
}
$insightCatalogCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\RemoteCatalog.cs') -Raw)
$insightAppVersionBody = Get-MethodBody $insightCatalogCode 'public static async Task<string> FetchAppVersionAsync(CancellationToken cancellationToken)' @("`n        private ", "`n        internal ", "`n        public ")
$insightSharedBody = Get-MethodBody $insightCatalogCode 'internal static async Task<RemoteCatalog> FetchSharedAsync(bool proxySignIn, CancellationToken cancellationToken)' @("`n        private ", "`n        internal ", "`n        public ")
$insightFetchBody = Get-MethodBody $insightCatalogCode 'public static async Task<RemoteCatalog> FetchAsync(CancellationToken cancellationToken)' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($insightAppVersionBody.Length -gt 0 -and $insightSharedBody.Length -gt 0 -and $insightFetchBody.Length -gt 0) (
    'catalog-insight: FetchAppVersionAsync, FetchSharedAsync and FetchAsync were located')
# The launch app-version check stamps whatever this returns as the week's answer, so the read it makes must REFUSE an
# unreadable catalog (true) rather than answer "" for it, which would hide a release for a week.
Assert-True (
    $insightAppVersionBody -cmatch 'return ParseAppVersion\(SecureDownload\.DecodeUtf8\(bytes\), true\);' -and
    $insightAppVersionBody -cnotmatch 'ParseAppVersion\(SecureDownload\.DecodeUtf8\(bytes\)\)'
) 'catalog-insight: the launch app-version check reads the catalog with the refusing read, so an unreadable catalog is not stamped as "nothing newer"'
# Every fetched catalog is read through ParseBytes, the door with the download cap and the UTF-8 refusal in the words
# the panes show; a bare Parse(DecodeUtf8(...)) would hand a pane a decoder exception's message as "couldn't reach".
Assert-True (
    $insightSharedBody -cmatch 'RemoteCatalog parsed = ParseBytes\(bytes\);' -and
    $insightFetchBody -cmatch 'return ParseBytes\(bytes\);' -and
    $insightCatalogCode -cnotmatch 'Parse\(SecureDownload\.DecodeUtf8\('
) 'catalog-insight: every fetched catalog is read through ParseBytes, never Parse(DecodeUtf8(...))'

# --catalog-parse-file is the gate's and the publish scripts' way in, so it must read a file the way a fetch does.
$insightProgramCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Program.cs') -Raw)
$insightFlagAt = $insightProgramCode.IndexOf('"--catalog-parse-file="', [StringComparison]::Ordinal)
$insightFlagBody = if ($insightFlagAt -ge 0) { $insightProgramCode.Substring($insightFlagAt, [Math]::Min(4000, $insightProgramCode.Length - $insightFlagAt)) } else { '' }
Assert-True ($insightFlagBody.Length -gt 0) 'catalog-insight: the --catalog-parse-file handler was located'
Assert-True (
    $insightFlagBody -cmatch 'RemoteCatalogClient\.ParseBytes\(catalogBytes\)' -and
    $insightFlagBody -cmatch 'RemoteCatalogClient\.ParseAppVersion\(\s*DesktopAICompanion\.SecureDownload\.DecodeUtf8\(catalogBytes\), true\)' -and
    $insightFlagBody -cmatch 'int refusedCount = parsedCatalog\.Rejected\.Count \+ parsedCatalog\.VariantsRefused\.Count;' -and
    $insightFlagBody -cmatch 'if \(refusedCount == 0\)' -and
    $insightFlagBody -cnotmatch 'RemoteCatalogClient\.Parse\(\s*File\.ReadAllText'
) 'catalog-insight: --catalog-parse-file reads the file as a fetch does and passes only a catalog with no entry refused'

# The weekly checks do not call a check complete while an entry of their kind was refused, or the refused update waits a
# week after the catalog is fixed. Every stamp that follows the fetch must sit behind its kind's refused count.
$insightStartUpCode = Remove-LineComments $startUpSource
$insightPetBody = Get-MethodBody $insightStartUpCode 'private async System.Threading.Tasks.Task RunPetUpdateCheckAsync()' @("`n        private ", "`n        internal ", "`n        public ")
$insightModuleBody = Get-MethodBody $insightStartUpCode 'private async void EvaluateModuleUpdateCheck()' @("`n        private ", "`n        internal ", "`n        public ")
$insightModuleAfterFetch = ''
$insightModuleFetchAt = $insightModuleBody.IndexOf('FetchSharedAsync(', [StringComparison]::Ordinal)
if ($insightModuleFetchAt -ge 0) { $insightModuleAfterFetch = $insightModuleBody.Substring($insightModuleFetchAt) }
Assert-True ($insightPetBody.Length -gt 0 -and $insightModuleAfterFetch.Length -gt 0) (
    'catalog-insight: the pet check and the module check (from its fetch on) were located')
Assert-True (
    $insightPetBody -cmatch 'int refusedPets = catalog\.RefusedCount\(CatalogRejection\.Companion\);' -and
    ([regex]::Matches($insightPetBody, 'SetPetUpdateResult\(')).Count -eq 1 -and
    $insightPetBody -cmatch 'if \(refusedPets == 0\) data\.SetPetUpdateResult\(DateTimeOffset\.UtcNow\);'
) 'catalog-insight: the weekly pet check stamps itself done only when no companion entry was refused'
Assert-True (
    $insightModuleAfterFetch -cmatch 'int refusedModules = catalog\.RefusedCount\(CatalogRejection\.Module\);' -and
    ([regex]::Matches($insightModuleAfterFetch, 'SetModuleUpdateResult\(')).Count -eq 1 -and
    $insightModuleAfterFetch -cmatch 'string notStamped = ModuleCheckNotStampedLine\(refusedModules, unreadableModules\);' -and
    $insightModuleAfterFetch -cmatch 'if \(notStamped == null\) data\.SetModuleUpdateResult\(DateTimeOffset\.UtcNow\);'
) 'catalog-insight: the weekly module check stamps itself done only when no module entry was refused (nor any loaded module unreadable, F-A38)'

# A failed fetch is said in its own case's words wherever the panes say it. Both catch sites of the Modules pane (the
# on-open fetch, which used to swallow everything, and the Check button) hand the failure to ShowFetchFailure, and the
# Companions pane's Check button to CatalogText.FetchFailed; neither pane spells the old one-size message any more.
$insightModulesCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\Portable\Wpf\ModulesPaneControl.cs') -Raw)
$insightCompanionsCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\Portable\Wpf\CompanionsPaneControl.cs') -Raw)
$insightOpenBody = Get-MethodBody $insightModulesCode 'private async void RefreshCatalogOnOpen()' @("`n        private ", "`n        internal ", "`n        public ")
$insightModulesCheckBody = Get-MethodBody $insightModulesCode 'private async void CheckButton_Click(object sender, RoutedEventArgs e)' @("`n        private ", "`n        internal ", "`n        public ")
$insightShowBody = Get-MethodBody $insightModulesCode 'internal void ShowFetchFailure(Exception failure)' @("`n        private ", "`n        internal ", "`n        public ")
$insightCompanionsCheckBody = Get-MethodBody $insightCompanionsCode 'private async void CheckButton_Click(object sender, RoutedEventArgs e)' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($insightOpenBody.Length -gt 0 -and $insightModulesCheckBody.Length -gt 0 -and $insightShowBody.Length -gt 0 -and
    $insightCompanionsCheckBody.Length -gt 0) (
    "catalog-insight: the panes' on-open fetch, Check handlers and ShowFetchFailure were located")
Assert-True (
    $insightOpenBody -cmatch 'catch \(Exception ex\)[\s\S]{0,200}?ShowFetchFailure\(ex\);' -and
    $insightOpenBody -cnotmatch 'catch \{ \}' -and
    $insightModulesCheckBody -cmatch 'catch \(Exception ex\) \{ if \(IsUp\) ShowFetchFailure\(ex\); \}' -and
    $insightShowBody -cmatch 'ShowProblem\(CatalogText\.ProblemForFailure\(failure, now, _occasion\)\);'
) "catalog-insight: the Modules pane's on-open fetch and its Check button both say a failure through ShowFetchFailure, in the problem panel"
# The problem panel's two buttons and what ships behind them (mockup M2): Try again is the Check button's own press,
# held while a check or Update all runs; Copy details goes through the seam whose shipped wiring is the clipboard.
$insightProblemBody = Get-MethodBody $insightModulesCode 'private void ShowProblem(CatalogProblem problem)' @("`n        private ", "`n        internal ", "`n        public ")
$insightCopyBody = Get-MethodBody $insightModulesCode 'private void CopyDetails()' @("`n        private ", "`n        internal ", "`n        public ")
$insightLiveSeams = Get-MethodBody $insightModulesCode 'internal static ModulesPaneSeams Live()' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($insightProblemBody.Length -gt 0 -and $insightCopyBody.Length -gt 0 -and $insightLiveSeams.Length -gt 0) (
    'catalog-insight: the problem panel''s builder, Copy details and the shipped seams were located')
Assert-True (
    $insightProblemBody -cmatch 'if \(_updatingAll \|\| _checkInFlight\) return;\s*CheckButton_Click\(sender, e\);' -and
    $insightProblemBody -cmatch 'IsEnabled = !_updatingAll && !_checkInFlight,' -and
    $insightCopyBody -cmatch '_seams\.CopyText\(_shownProblem\.ForCopy\(\)\);' -and
    $insightCopyBody -cnotmatch 'Clipboard\.' -and
    $insightLiveSeams -cmatch 'CopyText = Clipboard\.SetText,'
) "catalog-insight: Try again is the Check press, held beside a check or Update all, and Copy details reaches the clipboard only through the seam"
Assert-True (
    $insightCompanionsCheckBody -cmatch '_status\.Text = CatalogText\.FetchFailed\(ex, DateTime\.Now, CheckButtonText\);' -and
    $insightModulesCode -cnotmatch "Couldn't reach the catalog: " -and $insightCompanionsCode -cnotmatch "Couldn't reach the catalog: "
) "catalog-insight: neither pane says ""Couldn't reach the catalog"" for every failure; the Companions Check line uses CatalogText.FetchFailed too"
# WITNESS: the unreachable case keeps those words, in the one place that now owns them (the method, not the file: the
# catalog self-test quotes the same words in its own check).
$insightFetchFailedBody = Get-MethodBody $insightCatalogCode 'internal static string FetchFailed(Exception ex, DateTime when, string retryButton)' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($insightFetchFailedBody -cmatch 'return "✗ Couldn''t reach the catalog at " \+ at') (
    "catalog-insight: WITNESS CatalogText.FetchFailed still says ""Couldn't reach the catalog"" for a catalog that was not reached")

# THE CHECK THAT WOULD HAVE CAUGHT IT. Test-ContentCatalogIntegrity.ps1 (the gate and CI) runs the app's parser over
# catalog.json and proves on each run that it can fail; it needs the built exe, so the gate must build first.
$insightIntegrityCode = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'packaging\Test-ContentCatalogIntegrity.ps1') -Raw)
$insightGateCode = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\run-gate.ps1') -Raw)
$insightGateBuildAt = $insightGateCode.IndexOf("& (Join-Path `$repoRoot 'build.ps1') @buildParams", [StringComparison]::Ordinal)
$insightGateIntegrityAt = $insightGateCode.IndexOf("& (Join-Path `$repoRoot 'packaging\Test-ContentCatalogIntegrity.ps1')", [StringComparison]::Ordinal)
Assert-True ($insightIntegrityCode.Length -gt 0 -and $insightGateBuildAt -ge 0 -and $insightGateIntegrityAt -ge 0) (
    'catalog-insight: the integrity script and the gate''s build and integrity steps were located')
Assert-True (
    $insightIntegrityCode -cmatch '\$appParse = Invoke-AppCatalogParse -RepoRoot \$RepoRoot -CatalogPath \$catalogPath' -and
    $insightIntegrityCode -cmatch 'foreach \(\$controlLength in @\(1025, 1024\)\)' -and
    $insightGateIntegrityAt -gt $insightGateBuildAt
) "catalog-insight: the gate runs the app's own parser over catalog.json, with its 1025/1024 controls, after the build that makes the parser"

# The generator judges what it writes BEFORE it writes it: the modules.json entries before the hashing starts, the
# finished catalog before it replaces catalog.json, and it never writes catalog.json directly.
$insightGeneratorCode = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'packaging\New-ContentCatalog.ps1') -Raw)
$insightPreflightAt = $insightGeneratorCode.IndexOf('Test-ModuleEntriesWithAppParser -RepoRoot $RepoRoot', [StringComparison]::Ordinal)
$insightFirstHashAt = $insightGeneratorCode.IndexOf('Get-CatalogAsset $RepoRoot', [StringComparison]::Ordinal)
$insightJudgeAt = $insightGeneratorCode.IndexOf('$candidateParse = Invoke-AppCatalogParse -RepoRoot $RepoRoot -CatalogPath $candidatePath', [StringComparison]::Ordinal)
$insightRefuseAt = $insightGeneratorCode.IndexOf('if (-not $candidateParse.Passed)', [StringComparison]::Ordinal)
$insightCopyAt = $insightGeneratorCode.IndexOf('[IO.File]::Copy($candidatePath, $OutputPath, $true)', [StringComparison]::Ordinal)
Assert-True ($insightPreflightAt -ge 0 -and $insightFirstHashAt -ge 0 -and $insightJudgeAt -ge 0 -and $insightCopyAt -ge 0) (
    'catalog-insight: the generator''s preflight, first hash, judgement and copy were located')
Assert-True (
    $insightPreflightAt -lt $insightFirstHashAt -and
    $insightJudgeAt -lt $insightRefuseAt -and $insightRefuseAt -lt $insightCopyAt -and
    $insightGeneratorCode -cnotmatch 'WriteAllText\(\s*\$OutputPath'
) "catalog-insight: New-ContentCatalog.ps1 has the app's parser judge the module entries before hashing and the catalog before it lands, and never writes catalog.json unjudged"

# The publish judges the module's entry before it builds, zips or writes anything.
$insightPublishCode = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'packaging\New-ModulePublish.ps1') -Raw)
$insightPublishJudgeAt = $insightPublishCode.IndexOf('Test-ModuleEntriesWithAppParser -RepoRoot $repoRoot', [StringComparison]::Ordinal)
$insightPublishBuildAt = $insightPublishCode.IndexOf('& dotnet build $csproj.FullName', [StringComparison]::Ordinal)
$insightPublishZipAt = $insightPublishCode.IndexOf('$zip = & (Join-Path $PSScriptRoot ''New-ModuleDistZip.ps1'') @zipArguments', [StringComparison]::Ordinal)
$insightPublishManifestAt = $insightPublishCode.IndexOf('[IO.File]::WriteAllText($manifestPath', [StringComparison]::Ordinal)
Assert-True ($insightPublishJudgeAt -ge 0 -and $insightPublishBuildAt -ge 0 -and $insightPublishZipAt -ge 0 -and $insightPublishManifestAt -ge 0) (
    'catalog-insight: the publish''s judgement, build, zip and manifest write were located')
Assert-True (
    $insightPublishJudgeAt -lt $insightPublishBuildAt -and $insightPublishJudgeAt -lt $insightPublishZipAt -and
    $insightPublishJudgeAt -lt $insightPublishManifestAt -and
    $insightPublishCode -cmatch 'if \(-not \$preflight\.Passed\)'
) "catalog-insight: New-ModulePublish.ps1 has the app's parser judge the module's entry before it builds, zips or writes modules.json"

# ---- lane feature/fortunes-index ----
# (invariants added by lane feature/fortunes-index go directly below this line)

# IMPORT AND DOWNLOAD HOLD THE FOLDER WATCHER OFF ACROSS THEIR WRITES AND THEIR OWN REBUILD (fortunes 1.1.0). A
# Download writes one pack per await; a quiet window elapsing between two of them rebuilt the index on a
# half-written batch and the action's own rebuild did it again, so N packs were two builds or more. The
# module self-test drives the watcher's side of the bracket (a window inside it rebuilds nothing); WHERE each
# action takes and releases it is ordering inside an async method no headless test can interleave, so the
# ORDER is asserted on the comment-stripped bodies: taken before the first write, released only after the
# action's own rebuild (the FIRST release in the body, so a release moved ahead of the rebuild fails it).
$fortunesIndexCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\Fortunes\FortunesModule.cs') -Raw)
$fortunesIndexProviderCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\Fortunes\engine\FortuneProvider.cs') -Raw)
$indexStops = @("`n        private ", "`n        internal ", "`n        public ")
$downloadBracketBody = Get-MethodBody $fortunesIndexCode 'private PackDownloadBatch BeginPackDownload(IReadOnlyList<string> ids)' $indexStops
$legacyDownload = Get-MethodBody $fortunesIndexCode 'private async Task<string> DownloadPacksAsync()' $indexStops
$boundDownload = Get-MethodBody $catalogBindings 'public void BindSelectedDownloads<TBatch>(' $catalogMemberEnds
$importBracketBody = Get-MethodBody $fortunesIndexCode 'private async Task<string> ImportPacksAsync()' $indexStops
Assert-True ($downloadBracketBody.Length -gt 0 -and $importBracketBody.Length -gt 0) 'DownloadPacksAsync and ImportPacksAsync exist and could be sliced out for their folder-write brackets'
Assert-True ($downloadBracketBody.Contains('OwnWrites = BeginOwnFolderWrites()') -and
    $downloadBracketBody.Contains('await RebuildEngineAsync(IndexChange.Packs);') -and $downloadBracketBody -cnotmatch '\.Dispose\(' -and
    $fortunesIndexCode.Contains('if (OwnWrites != null) OwnWrites.Dispose();') -and
    $legacyDownload -cmatch 'using \(PackDownloadBatch batch = BeginPackDownload\(ids\)\)' -and
    $legacyDownload -cmatch 'await batch\.ReceiveAsync[\s\S]+return await batch\.FinishAsync\(\);' -and
    $boundDownload -cmatch 'using \(TBatch batch = begin\(ids\)\)\s*\{[^{}]+try\s*\{[\s\S]+foreach \(string id in ids\)\s*\{[\s\S]+await receive\(batch, id, bytes, failure\);\s*\}\s*token\.ThrowIfCancellationRequested\(\);\s*\}\s*finally\s*\{\s*result = await finish\(batch\);\s*\}\s*return result;') (
    'Download holds the folder watcher off from before its first write until after its own rebuild')
$imTaken = $importBracketBody.IndexOf('ownWrites = BeginOwnFolderWrites();', [StringComparison]::Ordinal)
$imWrite = $importBracketBody.IndexOf('FortuneFileImporter.Import(', [StringComparison]::Ordinal)
$imRebuild = $importBracketBody.IndexOf('await RebuildEngineAsync(IndexChange.Packs);', [StringComparison]::Ordinal)
$imReleased = $importBracketBody.IndexOf('ownWrites.Dispose()', [StringComparison]::Ordinal)
Assert-True ($imTaken -ge 0 -and $imWrite -gt $imTaken -and $imRebuild -gt $imWrite -and $imReleased -gt $imRebuild) (
    "Import holds the folder watcher off from before its import until after its own rebuild (taken $imTaken, import $imWrite, rebuild $imRebuild, released $imReleased)")

# NO SMART BUILD STARTS ONCE SHUTDOWN HAS BEGUN (fortunes 1.1.0). A rebuild that passed PublishEngine's token check
# an instant before Shutdown reached ScheduleSmartPicker after it, and started a build (a cache.bin parse and an
# ONNX session) nothing would dispose; the watcher and the retry timer made that path reachable without a click.
# The module self-test pins the reachable halves (after Shutdown a window starts no rebuild, a pending retry no
# build, a Rescan publishes nothing); this two-thread interleaving it cannot force, so the SHAPE is asserted the
# way F144's is: the gate sits inside ScheduleSmartPicker's lock (_smartLock) ahead of the generation bump, and
# Shutdown raises it inside the same lock. -cmatch, single-depth blocks, comment-stripped.
$gateScheduleBody = Get-MethodBody $fortunesIndexCode 'private void ScheduleSmartPicker(bool wanted, List<FortuneEntry> pool, IndexChange why)' $indexStops
$gateShutdownBody = Get-MethodBody $fortunesIndexCode 'public void Shutdown()' $indexStops
Assert-True ($gateScheduleBody.Length -gt 0 -and $gateShutdownBody.Length -gt 0) 'ScheduleSmartPicker and Shutdown exist and could be sliced out for the shutdown gate'
Assert-True (
    $gateScheduleBody -cmatch 'lock \(_smartLock\)\s*\{[^}]*if \(_shuttingDown\) return;[^}]*Interlocked\.Increment\(ref _smartGeneration\);' -and
    $gateShutdownBody -cmatch 'lock \(_smartLock\)\s*\{[^}]*_shuttingDown = true;[^}]*\}'
) 'no smart build is scheduled once Shutdown has begun: the gate sits in _smartLock before the generation bump, and Shutdown raises it under that lock'

# THE WATCHER WATCHES EXACTLY WHAT THE LOADER READS (fortunes 1.1.0). The no-op skip trusts the folder
# fingerprint (CustomDirSignature: top-level files of one pattern), and the watcher exists to notice when that
# fingerprint moves. A loader that started reading a second pattern, or subfolders, would leave changes the
# watcher is never told about while the pane says the index maintains itself. Both patterns are read out of
# the comment-stripped source and compared; the positive control is that both were found at all.
$watchStartBody = Get-MethodBody $fortunesIndexCode 'private void StartFolderWatch()' $indexStops
$loaderSignatureBody = Get-MethodBody $fortunesIndexProviderCode 'private static string CustomDirSignature(string directory)' $indexStops
$watchPattern = [regex]::Match($watchStartBody, 'new FileSystemWatcher\(FortunePaths\.FortunesDirPath, "([^"]+)"\)')
$loaderPattern = [regex]::Match($loaderSignatureBody, 'Directory\.EnumerateFiles\(\s*directory, "([^"]+)", SearchOption\.TopDirectoryOnly\)')
Assert-True ($watchPattern.Success -and $loaderPattern.Success) 'the fortunes-folder watcher and the loader fingerprint were found with their file patterns'
Assert-True ($watchPattern.Groups[1].Value -ceq $loaderPattern.Groups[1].Value -and
    $watchStartBody -cmatch 'IncludeSubdirectories = false') (
    "the fortunes-folder watcher watches exactly the files the loader fingerprints, top level only (watcher " +
    $watchPattern.Groups[1].Value + ', loader ' + $loaderPattern.Groups[1].Value + ')')

# "CHECK ONLINE FOR PACKS" SAYS WHY THE CATALOG CHECK FAILED (N-catalog-insight-05, fortunes 1.1.0). Its catch put
# "Couldn't reach the catalog: " in front of every host error, a catalog that was reached and refused included. The
# wording per cause is a pure function the module self-test asserts case by case. Since layout F2 (lane
# feature/layout-fortunes) the catch hands the exception to ShowCatalogFailure, which shows it as Available online's
# red block, and answers nothing beside the button; the module self-test now drives a fetch that throws, and this
# stays as the second layer on the catch's shape: its ARGUMENT and its empty answer are asserted, and the old blanket
# prefix is gone from the method; comment-stripped, method-scoped, -cmatch.
$catalogCheckBody = Get-MethodBody $fortunesIndexCode 'internal async Task<string> ShowPackListingAsync(Task<CatalogListing> clickedListing)' $indexStops
Assert-True ($catalogCheckBody.Length -gt 0) 'CheckPacksOnlineAsync exists and could be sliced out for its failure wording'
Assert-True (
    $catalogCheckBody -cmatch 'catch \(Exception ex\)\s*\{\s*ShowCatalogFailure\(ex, DateTime\.Now\);\s*return "";\s*\}' -and
    $catalogCheckBody -cnotmatch "Couldn't reach the catalog"
) "a failed catalog check is worded by its cause: CheckPacksOnlineAsync's catch hands the exception to ShowCatalogFailure (the card's red block), not one 'Couldn't reach' for every error"

# ---- lane feature/remembrance-delete-logging ----
# (invariants added by lane feature/remembrance-delete-logging go directly below this line)

# THE PURGE'S OUTER CATCH IS NOT EMPTY, AND IT LOGS THE TYPE (remembrance 2.1.0, the owner's rule of 2026-10-07: every
# deletion of the user's data writes one metadata-only line, and no failure is swallowed in silence). RunPurge ran the
# purge inside Task.Run(() => { try { ... } catch { } }), so a purge that threw left no trace. The module self-test
# drives one that throws through the StorePurge seam; this is the second layer on the catch's SHAPE, comment-stripped
# and method-scoped: it binds the exception and logs its TYPE name (never Message, which can name the path, and the
# path carries a meeting title), and no empty catch is left in the method. The WITNESS proves the empty-catch pattern
# matches the shape RunPurge shipped with, so its absence below means something.
$purgeModuleCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\Remembrance\RemembranceModule.cs') -Raw)
$runPurgeBody = Get-MethodBody $purgeModuleCode 'private Task RunPurge()' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($runPurgeBody.Length -gt 0 -and $runPurgeBody.Contains('StorePurge(root, layout)')) 'RunPurge exists and could be sliced out for its catch, and it purges through StorePurge'
$emptyCatchPattern = 'catch\s*(\(\s*Exception(\s+\w+)?\s*\))?\s*\{\s*\}'
Assert-True ('Task.Run(() => { try { new CaptureStore(root, layout).Purge(); } catch { } });' -cmatch $emptyCatchPattern) 'WITNESS the empty-catch pattern matches the shape RunPurge shipped with'
Assert-True ($runPurgeBody -cmatch 'catch \(Exception (\w+)\)\s*\{\s*Log\("purge failed: " \+ \1\.GetType\(\)\.Name\);\s*\}' -and
    $runPurgeBody -cnotmatch $emptyCatchPattern) "RunPurge's catch is not empty: it logs a failed purge by the exception's type name (feature/remembrance-delete-logging)"

# ---- lane feature/fullscreen-per-monitor ----
# (invariants added by lane feature/fullscreen-per-monitor go directly below this line)

# THE SOUND RULE (app 1.5.0, the owner's rule of 2026-10-07: a companion on a monitor with a fullscreen app stands down,
# one on a free monitor carries on). While a fullscreen window is up and no companion is in view, the app makes no
# sound. Before 1.5.0 the companion's BUBBLE was held (SayWithDwell) and its sounds were not, so a single-monitor game
# heard AgentFlow's chime and the hidden sheep's own animation sounds. Every path that plays a sound on its own
# initiative asks the rule BEFORE it plays (asserted as order, method-scoped, comment-stripped); the two the user
# presses for answer the press and do not ask, which is the WITNESS that the slices are the right ones. Runtime proof
# needs a real window station and a fullscreen window, which is the fullscreen stand-down probe's job at release.
$fpmStops = @("`n        private ", "`n        internal ", "`n        public ")
$fpmStartUp = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\StartUp.cs') -Raw)
$fpmSoundRule = Get-MethodBody $fpmStartUp 'internal bool SoundHeldForFullscreen()' $fpmStops
$fpmInView = Get-MethodBody $fpmStartUp 'internal bool AnyCompanionInView()' $fpmStops
# Re-pointed by lane feature/host-runtime: one companion's "in view" is IsInView now, which AnyCompanionInView asks per
# companion and the speaker and drop-subject choices prefer (N-fullscreen-per-monitor-01); the rule itself is unchanged.
$fpmInViewOne = Get-MethodBody $fpmStartUp 'private static bool IsInView(FormCompanion pet)' $fpmStops
$fpmModuleSound = Get-MethodBody $fpmStartUp 'internal bool PlayModuleSound(' $fpmStops
$fpmChime = Get-MethodBody $fpmStartUp 'internal bool PlayNotificationSound(' $fpmStops
$fpmPreview = Get-MethodBody $fpmStartUp 'internal NotificationOutcome PreviewNotificationSound()' $fpmStops
$fpmTestSound = Get-MethodBody $fpmStartUp 'public void PlayTestSound()' $fpmStops
$fpmSinkAt = $fpmStartUp.IndexOf('Animations.SoundSink = (petTypeId, animId, data, loop) =>')
$fpmSinkEnd = if ($fpmSinkAt -ge 0) { $fpmStartUp.IndexOf('};', $fpmSinkAt) } else { -1 }
$fpmSink = if ($fpmSinkAt -ge 0 -and $fpmSinkEnd -gt $fpmSinkAt) { $fpmStartUp.Substring($fpmSinkAt, $fpmSinkEnd - $fpmSinkAt) } else { '' }
Assert-True ($fpmSoundRule.Length -gt 0 -and $fpmInView.Length -gt 0 -and $fpmInViewOne.Length -gt 0 -and $fpmModuleSound.Length -gt 0 -and $fpmChime.Length -gt 0 -and
    $fpmPreview.Length -gt 0 -and $fpmTestSound.Length -gt 0 -and $fpmSink.Length -gt 0) 'the sound rule, its three callers and the two pressed-for sounds were all found (feature/fullscreen-per-monitor)'
Assert-True ($fpmSoundRule -cmatch 'held = IsFullscreenActive && !AnyCompanionInView\(\);' -and
    $fpmInView -cmatch 'if \(IsInView\(pet\)\) return true;' -and
    $fpmInViewOne -cmatch 'pet\.Visible && !pet\.IsStoodDownForFullscreen') 'a sound is held only while a fullscreen window is up AND no companion is in view, in view meaning visible and not stood down'
Assert-True (
    $fpmModuleSound.IndexOf('if (SoundHeldForFullscreen()) return false;') -ge 0 -and
    $fpmModuleSound.IndexOf('if (SoundHeldForFullscreen()) return false;') -lt $fpmModuleSound.IndexOf('PlayOwned(') -and
    $fpmChime.IndexOf('if (SoundHeldForFullscreen()) return false;') -ge 0 -and
    $fpmChime.IndexOf('if (SoundHeldForFullscreen()) return false;') -lt $fpmChime.IndexOf('NotificationSound.Play(') -and
    $fpmSink.IndexOf('!SoundHeldForFullscreen()') -ge 0 -and $fpmSink.IndexOf('!SoundHeldForFullscreen()') -lt $fpmSink.IndexOf('a.Play(')
) 'a module sound, a notification chime and a companion animation sound each ask the sound rule before they play'
Assert-True ($fpmPreview -cmatch 'NotificationSound\.Play\(' -and $fpmPreview -cnotmatch 'SoundHeldForFullscreen' -and
    $fpmTestSound -cnotmatch 'SoundHeldForFullscreen') 'WITNESS the two sounds the user presses for answer the press: neither the notification preview nor Test sound asks the sound rule'

# THE HOST TELLS A MODULE WHAT IT HOLDS SPEECH ON (ICompanionStandDown, app 1.5.0). AI Brain refused its hotkey for a
# companion in plain view beside a game on another monitor because IHost.IsFullscreenActive, the only question it could
# ask, is the any-monitor answer. The host answers the per-companion question from FormCompanion.IsStoodDownForFullscreen,
# the property SayWithDwell defers a line on (asserted above, 'a stood-down companion defers its line'), for a live
# companion only, so "the host held this companion's line" and "a module was told it cannot be seen" are one fact.
$fpmHost = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Plugins\CompanionHost.cs') -Raw)
$fpmQuery = Get-MethodBody $fpmHost 'public bool IsCompanionStoodDown(ICompanion pet)' $fpmStops
Assert-True ($fpmQuery.Length -gt 0) 'CompanionHost.IsCompanionStoodDown could be sliced out (feature/fullscreen-per-monitor)'
Assert-True (
    $fpmHost -cmatch 'internal sealed partial class CompanionHost : IHost, ICompanionStandDown' -and
    $fpmQuery.IndexOf('IsLivePet(p.Pet)') -ge 0 -and
    $fpmQuery.IndexOf('IsLivePet(p.Pet)') -lt $fpmQuery.IndexOf('p.Pet.IsStoodDownForFullscreen')
) 'the host answers ICompanionStandDown from the companion''s own stand-down, the one its speech is held on, for a live companion only'

# ---- lane feature/cli-model-effort ----
# (invariants added by lane feature/cli-model-effort go directly below this line)

# THE MODEL-CALL LEVERS GO ON A CLAUDE CODE CHILD AND NOWHERE ELSE (aibrain 1.5.0, remembrance 2.3.0). A Claude Code model
# call's child gets CLAUDE_CODE_DISABLE_ADVISOR_TOOL=1 (every call measured on 2026-10-09 attached an advisor tool with
# claude-opus-5-5 behind it, even on --model haiku) and CLAUDE_CODE_DISABLE_TERMINAL_TITLE=1 (the extra title request), and
# loses CLAUDE_CODE_EFFORT_LEVEL (it outranks --effort), in ApplyModelCallEnvironment, on the child's own environment.
# Written to THIS process instead, the levers would reach every program the app starts, and a CLAUDE_CODE_EFFORT_LEVEL taken
# off it would be gone for them too. The self-tests read each child's environment through the fake, and a child inherits
# this process's environment, so a process-wide write is the one shape they cannot see: the sign-in token's rule above, for
# the same reason. Comment-stripped code: in the runner each name is written once on the child's environment and once in
# the --settings env block of a model call (ClaudeModelCallSettings, review finding F1: a user's settings.json env block
# would otherwise put CLAUDE_CODE_EFFORT_LEVEL back inside the child), no module names one, and nothing in the runner, its
# self-check or either module hands one to SetEnvironmentVariable. The WITNESS is the two writers and their callers.
$cmeLevers = @('CLAUDE_CODE_DISABLE_ADVISOR_TOOL', 'CLAUDE_CODE_DISABLE_TERMINAL_TITLE', 'CLAUDE_CODE_EFFORT_LEVEL')
$cmeApply = Get-MethodBody $cliRunnerCode 'internal static void ApplyModelCallEnvironment(' @("`n        private ", "`n        internal ")
$cmeAsk = Get-MethodBody $cliRunnerCode 'internal async Task<CliAnswer> AskAsync(' @("`n        private ", "`n        internal ")
$cmeSettings = Get-MethodBody $cliRunnerCode 'internal static string ClaudeModelCallSettings(' @("`n        private ", "`n        internal ")
Assert-True ($cmeApply.Length -gt 0 -and $cmeAsk.Length -gt 0 -and $cmeSettings.Length -gt 0) 'ApplyModelCallEnvironment and AskAsync could be sliced out for the model-call levers, and ClaudeModelCallSettings for the --settings env block (feature/cli-model-effort)'
Assert-True ($cmeApply.Contains('environment["CLAUDE_CODE_DISABLE_ADVISOR_TOOL"] = "1";') -and
    $cmeApply.Contains('environment["CLAUDE_CODE_DISABLE_TERMINAL_TITLE"] = "1";') -and
    $cmeApply.Contains('environment.Remove("CLAUDE_CODE_EFFORT_LEVEL");') -and
    $cmeAsk.Contains('if (request.Agent == CodingAgentKind.Claude) ApplyModelCallEnvironment(startInfo.Environment);') -and
    $cmeSettings.Contains('["CLAUDE_CODE_EFFORT_LEVEL"] = effort,') -and $cmeSettings.Contains('["CLAUDE_CODE_DISABLE_ADVISOR_TOOL"] = "1",') -and
    $cmeSettings.Contains('["CLAUDE_CODE_DISABLE_TERMINAL_TITLE"] = "1",') -and
    $cliRunnerCode.Contains('string settings = ClaudeModelCallSettings(effort);')) (
    'WITNESS a Claude Code model call''s child gets the advisor and title levers and loses CLAUDE_CODE_EFFORT_LEVEL in ApplyModelCallEnvironment, called on its start info, and its --settings env block sets both and the call''s effort in ClaudeModelCallSettings')
$cmeModules = (@($cliScanFiles | Where-Object { $_ -like '*\modules\*' } |
    ForEach-Object { Remove-LineComments (Get-Content -LiteralPath $_ -Raw) }) -join "`n")
$cmeOutsideSettings = $cliRunnerCode.Replace($cmeSettings, '')
$cmeRunnerLiterals = @($cmeLevers | ForEach-Object { [regex]::Matches($cmeOutsideSettings, [regex]::Escape('"' + $_ + '"')).Count })
$cmeSettingsLiterals = @($cmeLevers | ForEach-Object { [regex]::Matches($cmeSettings, [regex]::Escape('"' + $_ + '"')).Count })
$cmeInModules = @($cmeLevers | Where-Object { $cmeModules.Contains($_) })
Assert-True (@($cmeRunnerLiterals + $cmeSettingsLiterals | Where-Object { $_ -ne 1 }).Count -eq 0 -and $cmeInModules.Count -eq 0 -and $cmeModules.Length -gt 0 -and
    $cliScanCode -cnotmatch 'SetEnvironmentVariable\s*\([^;]*CLAUDE_CODE_(DISABLE_ADVISOR_TOOL|DISABLE_TERMINAL_TITLE|EFFORT_LEVEL)') (
    "the model-call levers are written on a Claude Code child in ApplyModelCallEnvironment alone and into its --settings in ClaudeModelCallSettings alone, never on this process or by a module (runner literals $($cmeRunnerLiterals -join '/'), settings literals $($cmeSettingsLiterals -join '/'), module mentions $($cmeInModules.Count))")

# ROUND 3: AI BRAIN'S STATUS CARD NAMES THE MODEL ITS LAST REMARK RAN ON, FROM THAT REMARK (aibrain 1.5.0). The card paired
# "last answered" (any real call, an audition sample included) with a "last remark" that was another call (the second
# on-screen walk); its remark field now carries the model the remark's own response was generated on
# (BrainResponse.AnsweredOn). AskCoreAsync is where a started turn is recorded, and no self-test can drive it (a turn
# about the screen needs a screen), so its ARGUMENT is pinned, on the comment-stripped body sliced above: the record takes
# the response's own model, and the remark path never reads the runner's LastAnswered, which an audition sample finishing
# in between would answer for. The WITNESS is the CLI row's read of LastAnswered, the call the record must not make.
Assert-True ($cliAskCore -cmatch 'RecordRemark\(DateTime\.Now, clock\.ElapsedMilliseconds,[^;]*,\s*r != null \? r\.AnsweredOn : null\);' -and
    $cliAskCore -cnotmatch 'LastAnswered\(') (
    "AI Brain's Status card records each remark with the model its own response ran on, never the runner's last answer")
Assert-True ($aiBrainStandDownCode.Contains('_cli.LastAnswered(agent)')) (
    'WITNESS the CLI row reads the runner''s LastAnswered, the call the remark record must not make (feature/cli-model-effort round 3)')

# ---- lane feature/cli-home-files ----
# (invariants added by lane feature/cli-home-files go directly below this line)

# A COMPANION CLAUDE CODE CALL LEAVES THE USER'S OWN SETUP OUT, AND SWITCHES OFF NONE OF AN ORGANISATION'S CONTROLS (aibrain
# 1.5.1, remembrance 2.3.1). The levers allowed: the five claudeMdExcludes patterns (the home folder's CLAUDE.md and
# AGENTS.md went with every installed-app call until this lane, measured 2026-10-10), and disableAllHooks and
# disableClaudeAiConnectors in each model call's --settings, beside --strict-mcp-config. Refused outright by the
# coordinator's ruling the same day, each for a reason a later reader could miss: --safe-mode and CLAUDE_CODE_SAFE_MODE
# narrow far past the user's setup; --bare wants an API key in place of the sign-in; a private CLAUDE_CONFIG_DIR moves where
# Claude Code reads its sign-in and settings (a saved-token path the measurements never covered); syncClaudeAiPlugins is
# the user's own switch; DISABLE_TELEMETRY, CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC, CLAUDE_CODE_ENABLE_TELEMETRY and
# OTEL_* are the CLI's own reporting, the user's and the organisation's to set; CLAUDE_CODE_DISABLE_CLAUDE_MDS drops an
# organisation's managed instructions too; allowManagedHooksOnly is a managed-settings key; an enabledPlugins list drops
# what a user or employer keeps in the settings files. --setting-sources left this list with lane feature/cli-runner-aibrain
# (BACKLOG N-cli-home-files-01, the owner's decision: an opt-in, default off); the invariant under that lane's anchor below
# allows it in BuildArguments alone, behind the opt-in's condition. The self-tests see the command line and the child environment of the calls they drive; a refused lever on
# another path, or set by a module, is the shape they cannot see. Comment-stripped code of the runner and both modules, not
# the self-check, which names --bare to assert it is absent; -cmatch. Positive controls first: the slices, and the pattern
# matching a planted line.
$chfStops = @("`n        private ", "`n        internal ")
$chfSettings = Get-MethodBody $cliRunnerCode 'internal static string ClaudeModelCallSettings(' $chfStops
$chfBuild = Get-MethodBody $cliRunnerCode 'internal static List<string> BuildArguments(' $chfStops
$chfRefused = @('--safe-mode', 'CLAUDE_CODE_SAFE_MODE', '--bare', 'CLAUDE_CONFIG_DIR', 'syncClaudeAiPlugins', 'DISABLE_TELEMETRY',
    'CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC', 'CLAUDE_CODE_DISABLE_CLAUDE_MDS', 'CLAUDE_CODE_ENABLE_TELEMETRY', 'OTEL_',
    'allowManagedHooksOnly', 'enabledPlugins')
$chfPattern = '(' + (@($chfRefused | ForEach-Object { [regex]::Escape($_) }) -join '|') + ')'
Assert-True ($chfSettings.Length -gt 0 -and $chfBuild.Length -gt 0 -and $cmeModules.Length -gt 0 -and
    'args.Add("--safe-mode");' -cmatch $chfPattern -and 'environment["OTEL_METRICS_EXPORTER"] = "none";' -cmatch $chfPattern) (
    'cli-home-files: ClaudeModelCallSettings, BuildArguments and both modules were sliced, and the refused pattern matches a planted line')
Assert-True (
    $cliRunnerCode -cmatch 'ClaudeMdExcludes =\s*\{\s*"\*\*/\.claude/CLAUDE\.md", "\*\*/\.claude/rules/\*\*", "\*\*/CLAUDE\.md", "\*\*/CLAUDE\.local\.md", "\*\*/AGENTS\.md",\s*\};' -and
    $chfSettings.Contains('["claudeMdExcludes"] = excludes,') -and $chfSettings.Contains('["disableAllHooks"] = true,') -and
    $chfSettings.Contains('["disableClaudeAiConnectors"] = true,') -and $chfBuild.Contains('args.Add("--strict-mcp-config");') -and
    $chfBuild.Contains('string settings = ClaudeModelCallSettings(effort);')) (
    'WITNESS cli-home-files: a Claude Code model call''s --settings excludes all five instruction-file patterns and turns the user''s hooks and connectors off, beside --strict-mcp-config')
$chfFound = @([regex]::Matches(($cliRunnerCode + "`n" + $cmeModules), $chfPattern) | ForEach-Object { $_.Value } | Sort-Object -Unique)
Assert-True ($chfFound.Count -eq 0) (
    "cli-home-files: no refused lever (safe mode, bare, a private config folder, a telemetry switch, the managed-instructions switch, a managed-only key or a plugin list) is in the runner or a module (found: $($chfFound -join ', '))")

# ---- lane feature/blinkingled-resume ----
# (invariants added by lane feature/blinkingled-resume go directly below this line)

# A REAL-INPUT SKIP IS ACCEPTED ONLY WHEN THE RUN ASKED FOR IT, AND THE GATE SAYS SO AHEAD OF ITS VERDICT (blinkingled 1.0.7,
# the owner's "Skip on agent runs", 2026-10-14). With DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT=1 the Blinking LED self-test
# prints a "SKIPPED: real input disabled by ...=1;" line in place of each check that would press the real Scroll Lock.
# tests\Test-ModuleSelfTests.ps1 accepts that line, beside the module's OK, only when the variable reads 1 in its own process,
# and still grades every other SKIPPED: line as a SKIP; tests\run-gate.ps1 streams the runner, collects its SELFTEST-NOT-RUN:
# lines and lists them ahead of both GATE FAILED and GATE PASSED. The runner's refusal can be seen failing only in a run with
# the variable unset, which presses a real key, so the CONDITION and the ORDER are pinned here, on comment-stripped sources.
# Positive control first: both files were read, and the runner names the one line it accepts.
$briRunner = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Test-ModuleSelfTests.ps1') -Raw)
$briGate = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\run-gate.ps1') -Raw)
Assert-True ($briRunner.Length -gt 0 -and $briGate.Length -gt 0 -and $briRunner.Contains(
    '$realInputSkipPattern = ''^\s*(\[[^\]]*\]\s*)?SKIPPED: real input disabled by DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT=1;''')) (
    'blinkingled-resume: the module self-test runner and the gate were read, and the runner names the real-input SKIPPED line it accepts')
Assert-True (
    $briRunner.Contains('$noRealInputVariable = ''DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT''') -and
    $briRunner.Contains('$noRealInputRequested = ("$([Environment]::GetEnvironmentVariable($noRealInputVariable))".Trim() -ceq ''1'')') -and
    $briRunner -cmatch 'elseif \(\$r\.RealInputSkips\.Count -gt 0 -and -not \$noRealInputRequested\) \{\s+\$problems \+= ' -and
    $briRunner.Contains('Where-Object { $_ -match ''^\s*(\[[^\]]*\]\s*)?SKIP(PED)?:'' -and $_ -cnotmatch $realInputSkipPattern }')
) 'blinkingled-resume: Test-ModuleSelfTests.ps1 accepts a real-input SKIPPED line only when DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT reads 1 in its own run, and grades every other SKIPPED line as a SKIP'
$briStreamAt = $briGate.IndexOf("& (Join-Path `$repoRoot 'tests\Test-ModuleSelfTests.ps1') | ForEach-Object {", [StringComparison]::Ordinal)
$briCollectAt = $briGate.IndexOf("if (`$runnerLine -like 'SELFTEST-NOT-RUN:*') { `$notRunByRequest.Add(", [StringComparison]::Ordinal)
$briShowAt = $briGate.IndexOf('if ($noRealInputThisRun -or $notRunByRequest.Count -gt 0) {', [StringComparison]::Ordinal)
$briListAt = $briGate.IndexOf('foreach ($notRun in $notRunByRequest) { Write-Host "  - $notRun"', [StringComparison]::Ordinal)
$briFailedAt = $briGate.IndexOf('Write-Host "GATE FAILED:"', [StringComparison]::Ordinal)
$briPassedAt = $briGate.IndexOf('Write-Host ("GATE PASSED', [StringComparison]::Ordinal)
Assert-True ($briStreamAt -ge 0 -and $briCollectAt -gt $briStreamAt -and $briShowAt -gt $briCollectAt -and
    $briListAt -gt $briShowAt -and $briFailedAt -gt $briListAt -and $briPassedAt -gt $briFailedAt -and
    $briGate.Contains('$noRealInputThisRun = ("$([Environment]::GetEnvironmentVariable(''DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT''))".Trim() -ceq ''1'')')) (
    "blinkingled-resume: the gate collects the runner's not-run lines and lists them ahead of GATE FAILED and GATE PASSED whenever the variable is 1 or a module reported one (found at $briStreamAt, $briCollectAt, $briShowAt, $briListAt, $briFailedAt, $briPassedAt)")

# THE ENGINE'S ONE SENDINPUT CALL WITHHOLDS FIRST (the second fix round). With the variable at 1 in a self-test process,
# ScrollLockBlinker.SendScrollLockKeypress counts the press as withheld and returns before the real-press counter and before
# SendInput, which is what keeps the convention runner's own instance, shut down by the loader after the module's self-test
# has returned and pinned by nothing, from pressing a lit Scroll Lock (the mutation case "burn: Shutdown clears a light this
# session never drove again" puts that press back). No self-test can see the check removed without making the very press it
# prevents, so the ORDER is pinned here on the comment-stripped engine, with the absence of any second SendInput call.
# Positive control first: the sender was located and is where SendInput is called.
$briEngine = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'modules\BlinkingLed\engine\ScrollLockBlinker.cs') -Raw)
$briSender = Get-MethodBody $briEngine 'private static bool SendScrollLockKeypress(out int win32Error)' @("`n        internal ", "`n        private ", "`n        public ")
Assert-True ($briSender.Length -gt 0 -and $briSender.Contains('uint sent = SendInput(')) (
    "blinkingled-resume: the engine's real sender was located, and it is where SendInput is called")
$briWithholdAt = $briSender.IndexOf('if (RealInputWithheld)', [StringComparison]::Ordinal)
$briCountAt = $briSender.IndexOf('RealKeypressCount++;', [StringComparison]::Ordinal)
$briCallAt = $briSender.IndexOf('uint sent = SendInput(', [StringComparison]::Ordinal)
$briSendInputCalls = [regex]::Matches($briEngine, 'SendInput\(').Count
Assert-True ($briWithholdAt -ge 0 -and $briCountAt -gt $briWithholdAt -and $briCallAt -gt $briCountAt -and
    $briSender -cmatch 'if \(RealInputWithheld\)\s*\{[^{}]*;\s*return false;\s*\}' -and $briSendInputCalls -eq 2) (
    "blinkingled-resume: the engine's one SendInput call is reached only past the withhold check, which returns before the real-press counter and the call, and the engine has no other SendInput call (found at $briWithholdAt, $briCountAt, $briCallAt; SendInput( x$briSendInputCalls)")

# THE GATE SAYS WHAT WAS REQUESTED, AND ONLY A MEASUREMENT SAYS NOTHING WAS PRESSED (the second fix round). The first round's
# header read "no real input was sent" whenever the variable was 1, which no run could make false. Now the header says the
# input was withheld by request, the gate never says "no real input was sent" itself, and it lists the runner's measured
# SELFTEST-NO-REAL-INPUT: lines after the header and ahead of the verdict; in the runner the sentence is built in one place,
# after the three real-input rules (Get-RealInputProblem) have found nothing.
$briHeaderAt = $briGate.IndexOf("'NOT RUN, BY REQUEST (DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT=1: real input withheld by request):'", [StringComparison]::Ordinal)
$briMeasuredCollectAt = $briGate.IndexOf("if (`$runnerLine -like 'SELFTEST-NO-REAL-INPUT:*') { `$noRealInputMeasured.Add(", [StringComparison]::Ordinal)
$briMeasuredListAt = $briGate.IndexOf('foreach ($measured in $noRealInputMeasured) { Write-Host "  - measured: $measured"', [StringComparison]::Ordinal)
Assert-True ($briMeasuredCollectAt -gt $briStreamAt -and $briHeaderAt -gt $briMeasuredCollectAt -and $briMeasuredListAt -gt $briHeaderAt -and
    $briFailedAt -gt $briMeasuredListAt -and -not $briGate.Contains('no real input was sent')) (
    "blinkingled-resume: the gate's header says real input was withheld by request, the gate never says itself that no real input was sent, and it lists the runner's measured lines after the header and ahead of the verdict (found at $briMeasuredCollectAt, $briHeaderAt, $briMeasuredListAt)")
$briMeasureAt = $briRunner.IndexOf('function Get-RealInputMeasurement(', [StringComparison]::Ordinal)
$briMeasureBody = if ($briMeasureAt -ge 0) { $briRunner.Substring($briMeasureAt, [Math]::Max(0, $briRunner.IndexOf("`n}", $briMeasureAt, [StringComparison]::Ordinal) - $briMeasureAt)) } else { '' }
$briProblemGateAt = $briMeasureBody.IndexOf('if (Get-RealInputProblem $Id $r) { return $null }', [StringComparison]::Ordinal)
$briSentenceAt = $briMeasureBody.IndexOf('no real input was sent', [StringComparison]::Ordinal)
Assert-True ($briMeasureBody.Length -gt 0 -and $briProblemGateAt -ge 0 -and $briSentenceAt -gt $briProblemGateAt -and
    [regex]::Matches($briRunner, 'no real input was sent').Count -eq 1) (
    "blinkingled-resume: Test-ModuleSelfTests.ps1 says 'no real input was sent' in one place, built only after Get-RealInputProblem found nothing (found at $briProblemGateAt, $briSentenceAt)")

# THE RUNNER NAMES EVERY CHECK IT DID NOT RUN, AND A RUN THAT PRESSES SAYS SO FIRST (the final round). The runner's
# SELFTEST-NOT-RUN: line, which the gate lists under its "NOT RUN, BY REQUEST" header, quoted only the first SKIPPED line, so
# the second of Blinking LED's two skipped checks was named nowhere while the counts said two. No rule grades the runner's
# own output lines at run time, so the line's shape is pinned here: the check names are taken from every skipped line and
# joined, and the first-line-only shape is gone. And with the variable not 1 the runner prints one REAL INPUT line before
# any module runs, as tests\mutate-selftest-guards.py does at its start; seeing that at run time takes a run with the
# variable unset, which presses a real key, so its CONDITION and its ORDER are pinned.
$briNotRunNamesAt = $briRunner.IndexOf('$notRunChecks = @($r.RealInputSkips | ForEach-Object { $_ -replace ''^.*?so this check did not run: '', '''' })', [StringComparison]::Ordinal)
$briNotRunAt = $briRunner.IndexOf('Write-Output ("SELFTEST-NOT-RUN: $id : ', [StringComparison]::Ordinal)
$briNotRunJoinAt = $briRunner.IndexOf('"because $noRealInputVariable=1 -- " + ($notRunChecks -join '' / ''))', [StringComparison]::Ordinal)
Assert-True ($briNotRunNamesAt -ge 0 -and $briNotRunAt -gt $briNotRunNamesAt -and $briNotRunJoinAt -gt $briNotRunAt -and
    $briRunner.IndexOf("`n", $briNotRunAt, [StringComparison]::Ordinal) -lt $briNotRunJoinAt -and
    $briRunner.IndexOf("`n", $briRunner.IndexOf("`n", $briNotRunAt, [StringComparison]::Ordinal) + 1, [StringComparison]::Ordinal) -gt $briNotRunJoinAt -and
    -not $briRunner.Contains('=1 -- $($r.RealInputSkips[0])")')) (
    "blinkingled-resume: Test-ModuleSelfTests.ps1's SELFTEST-NOT-RUN: line names every check a module did not run, joined from all its SKIPPED lines, not the first alone (found at $briNotRunNamesAt, $briNotRunAt, $briNotRunJoinAt)")
$briRealInputLine = [regex]::Match($briRunner, 'if \(-not \$noRealInputRequested -and \$Covered -contains ''blinkingled''\) \{\s*Write-Host "REAL INPUT: DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT is not 1, so blinkingled''s self-test makes one pair of real Scroll Lock presses"\s*\}')
$briFirstModuleAt = $briRunner.IndexOf('foreach ($id in $Covered) {', [StringComparison]::Ordinal)
Assert-True ($briRealInputLine.Success -and $briFirstModuleAt -gt $briRealInputLine.Index -and
    $briRunner.IndexOf('$noRealInputRequested = (', [StringComparison]::Ordinal) -lt $briRealInputLine.Index) (
    "blinkingled-resume: Test-ModuleSelfTests.ps1 prints its REAL INPUT line when DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT is not 1 and blinkingled is selected, before the first module runs (found at $($briRealInputLine.Index), first module at $briFirstModuleAt)")

# ---- lane feature/stale-pet-xml ----
# (invariants added by lane feature/stale-pet-xml go directly below this line)

# THE DEFAULT COMPANION RUNS ITS OWN FILE, NOT A COPY OF IT SAVED IN SETTINGS (app 1.5.1, BACKLOG N-stale-pet-xml-01). Until 1.5.1 the
# launch took settings.json's "xml" copy whenever there was one and never read the companion file, so an Update in the
# Companions pane never reached the default companion: the owner's pink_sheep ran its 1.0.0 definition for three weeks
# after its fix, through restarts and an app upgrade. --hardening-selftest drives every outcome of ActiveCompanionSource.Resolve
# and the store's plumbing; what no self-test can reach is the WIRING inside the StartUp constructor and the two
# callers' declarations, which need a live runtime. So the ARGUMENTS and the ORDER are pinned here, on comment-stripped
# sources, with the old shape's absence. Positive control first: the constructor was located and still stages a pet.
$sspCtor = $startupSelection
Assert-True ($sspCtor.Length -gt 0 -and
    $sspCtor.Contains('bool staged = candidate != null && TryStageRuntime(candidate, activeFactor, out xml, out animations, out error);')) (
    'stale-pet-xml: the StartUp constructor was located, and it stages the resolved companion only when there is one')
$sspResolveAt = $sspCtor.IndexOf('ActiveCompanionSource.Choice choice = ActiveCompanionSource.Resolve(', [StringComparison]::Ordinal)
$sspStageAt = $sspCtor.IndexOf('TryStageRuntime(', [StringComparison]::Ordinal)
Assert-True ($sspResolveAt -ge 0 -and $sspStageAt -gt $sspResolveAt -and
    $sspCtor -cmatch 'ActiveCompanionSource\.Resolve\(\s*Program\.InitialXmlOverride, activeId, Program\.MyData\.GetXml\(\), Program\.MyData\.GetXmlSource\(\),\s*CompanionCatalog\.TryReadPetXml\);' -and
    $sspCtor.Contains('string candidate = choice.Xml;') -and
    [regex]::Matches($sspCtor, 'GetXml\(\)').Count -eq 1 -and
    -not $sspCtor.Contains('candidate = Program.MyData.GetXml();')) (
    "stale-pet-xml: the default companion is resolved from the settings copy, its marker and the companion file before anything stages, and the copy is read nowhere else (found at $sspResolveAt, $sspStageAt)")
$sspFallbackAt = $sspCtor.IndexOf('if (!staged && choice.Fallback != null)', [StringComparison]::Ordinal)
$sspBuiltInAt = $sspCtor.IndexOf('if (!staged)', $sspFallbackAt + 1, [StringComparison]::Ordinal)
$sspActivateAt = $sspCtor.IndexOf('animations.Activate();', [StringComparison]::Ordinal)
# The fix round (review of 73e8cc3) moved the launch line AFTER the write and the write into Commit, which keeps a copy
# replaced on its header name alone in a side file in the DATA FOLDER before it saves anything: logged first, a failed
# write left a line claiming a replacement. So the ORDER is Commit, then the one Describe, handed Commit's answer; the
# data folder is the argument; and the constructor no longer calls SetXml itself (the old shape).
$sspDescribeAt = $sspCtor.IndexOf(': ActiveCompanionSource.Describe(choice, activeId, persisted, keptAt));', [StringComparison]::Ordinal)
$sspPersistAt = $sspCtor.IndexOf('persisted = ActiveCompanionSource.Commit(choice, activeId, Program.MyData.SetXml, AppPaths.DataRoot,', [StringComparison]::Ordinal)
Assert-True ($sspFallbackAt -gt $sspStageAt -and $sspBuiltInAt -gt $sspFallbackAt -and $sspActivateAt -gt $sspBuiltInAt -and
    $sspPersistAt -gt $sspActivateAt -and $sspDescribeAt -gt $sspPersistAt -and
    [regex]::Matches($sspCtor, 'ActiveCompanionSource\.Describe\(').Count -eq 1 -and
    [regex]::Matches($sspCtor, 'ActiveCompanionSource\.Commit\(').Count -eq 1 -and
    -not $sspCtor.Contains('Program.MyData.SetXml(') -and
    $sspCtor -cmatch 'candidate = choice\.Fallback;\s*persistCandidate = false;' -and
    $sspCtor.Contains('activeSlotIsCustom = !fellBackToBuiltIn && ActiveCompanionSource.IsCustomMarker(candidateSource);')) (
    "stale-pet-xml: a rejected companion file falls back to the settings copy before the built-in, and the launch saves through Commit into the data folder before it logs its source (found at $sspFallbackAt, $sspBuiltInAt, $sspPersistAt, $sspDescribeAt)")

# "Use this companion" declares a copy of the file and a drop declares a hand-loaded XML, and LoadNewXMLFromString saves
# the declaration in the same atomic write as the copy, putting the old one back on its rollback. A caller that stopped
# declaring would compile against neither shape, so the ARGUMENT each one passes is pinned.
$sspUsePet = Get-MethodBody $optionsControllerCode 'public OpResult UsePet(string petId)' @("`n        public ", "`n        internal ", "`n        private ")
Assert-True ($sspUsePet.Contains('_runtime.LoadNewXMLFromString(xml, true);') -and
    $formPetCodeHost.Contains('Program.Mainthread.LoadNewXMLFromString(candidate, false)') -and
    $loadNewBody -cmatch 'string newSource = fromPack\s*\?\s*ActiveCompanionSource\.PackMarker\(strXml\)\s*:\s*ActiveCompanionSource\.CustomMarker\(strXml\);' -and
    $loadNewBody.Contains('Program.MyData.TrySetPetAssets(strXml, "", "", newSource)') -and
    $loadNewBody -cmatch 'oldPersistedIcon,\s*oldPersistedSource\);' -and
    $loadNewBody -cmatch 'persisted = true;\s*activeSlotIsCustom = !fromPack;') (
    'stale-pet-xml: Use declares a copy of the companion file, a drop declares a hand-loaded XML, and the declaration is saved with the copy')

# The pane's restart is now TRUE, and a default companion's file is answered as one on BOTH paths: before 1.5.1 a default
# that also had copies added by id on screen reloaded those and answered Reloaded, and the pane said "The one on screen
# was reloaded." while the default kept the old definition. A default running a hand-loaded XML is not the file's.
Assert-True ($reloadTypeBody.Contains('bool targetIsDefault = !activeSlotIsCustom &&') -and
    $reloadTypeBody -cmatch 'if \(targetIsDefault\)\s*return CompanionReloadOutcome\.NeedsRestart;' -and
    $reloadTypeBody.Contains('return targetIsDefault ? CompanionReloadOutcome.NeedsRestart : CompanionReloadOutcome.Reloaded;') -and
    -not $reloadTypeBody.Contains('return CompanionReloadOutcome.Reloaded;')) (
    'stale-pet-xml: a reload of the default companion''s file asks for a restart on both paths, even after reloading copies added by id')
$sspReloadOnScreen = Get-MethodBody $companionsPaneCodeHost 'private string ReloadOnScreen(string id, string display)' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($sspReloadOnScreen -cmatch 'case StartUp\.CompanionReloadOutcome\.NeedsRestart:\s*if \(reloaded > 0\)\s*return \(reloaded == 1' -and
    $sspReloadOnScreen.Contains('" restart to see the change on your default companion."') -and
    $sspReloadOnScreen.Contains('return " Restart to see the change (this is your default companion).";')) (
    'stale-pet-xml: the pane says which copies were reloaded and that the default companion waits for the restart')

# The same rule for every companion the mix loads: a pet added by id is staged from its own file each time it is staged,
# never from the settings copy, which is what kept those copies current while the default was not. WITNESS-shaped: the
# file read is present AND the settings copy is absent.
# Since N-audit-1106-304 the body is StageExtraType, over a reader the app hands it (the self-test hands its own), so the
# app's reader is pinned at ResolveExtraType's call and the read at StageExtraType's.
$sspExtra = Get-MethodBody $startUpCodeHost 'private CompanionTypeRegistry.Entry ResolveExtraType(string id)' @("`n        private ", "`n        internal ", "`n        public ")
$sspStage = Get-MethodBody $startUpCodeHost 'internal static CompanionTypeRegistry.Entry StageExtraType(' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($sspExtra.Length -gt 0 -and $sspStage.Length -gt 0 -and
    $sspExtra -cmatch 'return StageExtraType\(registry, id, CompanionCatalog\.TryReadPetXml, Program\.MyData,' -and
    $sspStage.Contains('if (!read(id, out xmlText, out error))') -and
    -not $sspExtra.Contains('GetXml(') -and -not $sspStage.Contains('GetXml(')) (
    'stale-pet-xml: a companion added by id is staged from its own file, never from the settings copy')

# ---- lane feature/tray-questions ----
# (invariants added by lane feature/tray-questions go directly below this line)

# QUESTIONS BY THE CLOCK (app 1.6.0). --trayquestions-selftest drives the queue, the rules and a real card; what it cannot
# reach is the WIRING that makes those guarantees true in the running app, so the wiring is pinned here on comment-stripped
# sources. Positive control first: every file and method sliced below was found.
$tqStops = @("`n        private ", "`n        internal ", "`n        public ")
$tqContracts = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\DesktopAICompanion.Contracts\PluginApi.cs') -Raw)
$tqRecordingHost = Get-Content -LiteralPath (Join-Path $repoRoot 'src\DesktopAICompanion.ModuleKit\Testing\RecordingHost.cs') -Raw
$tqHost = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Plugins\CompanionHost.cs') -Raw)
$tqArbiter = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\TrayQuestions.cs') -Raw)
$tqCard = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\Portable\Wpf\TrayQuestionCard.cs') -Raw)
$tqAnchor = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\TrayAnchor.cs') -Raw)
$tqStartUp = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\StartUp.cs') -Raw)
$tqIcon = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\ProcessIcon.cs') -Raw)
$tqSettings = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\Portable\AppSettingsStore.cs') -Raw)
$tqAsk = Get-MethodBody $tqHost 'public System.Threading.Tasks.Task<TrayAnswer> AskAsync(' $tqStops
$tqDispose = Get-MethodBody $tqStartUp 'public void Dispose()' $tqStops
$tqReassert = Get-MethodBody $tqIcon 'private void ReassertIcon(string reason)' @("`n        private ", "`n        internal ", "`n        public ", "`n        /// ")
$tqSourceInit = Get-MethodBody $tqCard 'private void OnSourceInitialized(Window w)' $tqStops
$tqPresence = Get-MethodBody $tqAnchor 'internal static QuestionHold Current(StartUp startUp)' $tqStops
$iHostAt = $tqContracts.IndexOf('public interface IHost')
$iHostEnd = if ($iHostAt -ge 0) { $tqContracts.IndexOf('public interface ICompanionStandDown', $iHostAt) } else { -1 }
$tqIHost = if ($iHostAt -ge 0 -and $iHostEnd -gt $iHostAt) { $tqContracts.Substring($iHostAt, $iHostEnd - $iHostAt) } else { '' }
Assert-True ($tqAsk.Length -gt 0 -and $tqDispose.Length -gt 0 -and $tqReassert.Length -gt 0 -and $tqSourceInit.Length -gt 0 -and
    $tqPresence.Length -gt 0 -and $tqIHost.Length -gt 0) 'tray-questions: AskAsync, Dispose, ReassertIcon, the card''s SourceInitialized, the hold probe and IHost were all found'

# A separate interface, never an IHost member, so RecordingHost -- which ships in every module zip -- does not change and no
# other module republishes; and the host's IHost implements it, so `host as ITrayQuestions` is never null on 1.6.0+.
Assert-True ($tqContracts -cmatch 'public interface ITrayQuestions' -and $tqIHost -cnotmatch 'AskAsync' -and
    $tqRecordingHost -cnotmatch 'ITrayQuestions' -and
    $tqHost -cmatch 'internal sealed partial class CompanionHost : IHost, ICompanionStandDown, ITrayQuestions') (
    'tray-questions: ITrayQuestions is its own interface, not on IHost and not on RecordingHost, and the host implements it')

# The answer completes asynchronously, so module code never runs inside the host's click handler or timer tick.
# Re-pointed by burndown/w10-host-1 (N-audit-1106-248): AskAsync takes its completion from TrayQuestionRules.NewAnswer,
# the one factory --trayquestions-selftest's rig also builds with, so that self-test's continuation check reaches the
# host's option; the option is asserted on the factory, and AskAsync building its own completion fails here.
$tqNewAnswer = Get-MethodBody $tqArbiter 'internal static TaskCompletionSource<TrayAnswer> NewAnswer()' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($tqAsk -cmatch 'var completion = TrayQuestionRules\.NewAnswer\(\);' -and $tqAsk -cnotmatch 'new [\w.]*TaskCompletionSource<' -and
    $tqNewAnswer -cmatch 'return new TaskCompletionSource<TrayAnswer>\(TaskCreationOptions\.RunContinuationsAsynchronously\);' -and
    'var completion = new System.Threading.Tasks.TaskCompletionSource<TrayAnswer>(' -cmatch 'new [\w.]*TaskCompletionSource<' -and
    $tqAsk.IndexOf('TrayQuestionRules.TryAccept(') -ge 0 -and $tqAsk.IndexOf('TrayQuestionRules.TryAccept(') -lt $tqAsk.IndexOf('questions.Ask(entry, withdraw)')) (
    'tray-questions: AskAsync copies and validates the question before queueing it, and its answer runs continuations asynchronously, through the one factory (WITNESS: an own-completion line matches the absent pattern)')

# The log carries a question's key, outcome and choice id -- never its text, title or labels (the self-test asserts the
# LINES; this pins that no [question] log statement reads those members at all, in the queue or the host).
$tqLogLines = @(([regex]::Matches($tqArbiter + "`n" + $tqHost, '(?m)^.*"\[question\][^;]*;')) | ForEach-Object { $_.Value })
Assert-True ($tqLogLines.Count -ge 6 -and -not ($tqLogLines | Where-Object { $_ -cmatch '\.Text\b|\.Title\b|\.Label\b|LabelOf\(' })) (
    "tray-questions: no [question] log statement reads a question's Text, Title or a Label ($($tqLogLines.Count) statements)")

# The card never activates on its own and is excluded from screen capture (owner, 2026-10-15).
Assert-True ($tqCard -cmatch 'ShowActivated = false' -and $tqSourceInit -cmatch 'ex \| WS_EX_NOACTIVATE \| WS_EX_TOOLWINDOW' -and
    $tqSourceInit -cmatch 'SetWindowDisplayAffinity\(hwnd, WDA_EXCLUDEFROMCAPTURE\)' -and
    $tqCard -cmatch 'msg == WM_MOUSEACTIVATE && !_keyboard') (
    'tray-questions: the card is shown without activation, never activates on a click until asked, and is excluded from capture')
Assert-True ($tqCard -cmatch 'AutomationProperties\.SetName\(button, c\.Label\)') 'tray-questions: each card button is named for screen readers by its label'

# Every question ends Cancelled BEFORE modules shut down.
Assert-True ($tqDispose.IndexOf('DisposeQuestions();') -ge 0 -and $tqDispose.IndexOf('DisposeQuestions();') -lt $tqDispose.IndexOf('Host.RaiseShutdown();')) (
    'tray-questions: StartUp.Dispose cancels every question before the modules shut down')

# The hold probe asks the shell AND the tray's own monitor (the per-monitor rule of 2026-10-07).
Assert-True ($tqPresence -cmatch 'SHQueryUserNotificationState\(out state\)' -and $tqPresence -cmatch 'BlockedMonitorsForStandDown\(\)' -and
    $tqPresence -cmatch 'TrayAnchor\.ScreenIndexOf\(TrayAnchor\.Read\(\)\.Monitor\)') (
    "tray-questions: a card is held for the shell's presenting/fullscreen/locked state and for a fullscreen window on the tray's monitor")

# A tray icon add or re-add goes out under the app's own name, never the question tooltip, which Windows would keep.
Assert-True ($tqIcon -cnotmatch 'PromoteOnce\(Application\.ExecutablePath, (ni|icon)\.Text\)' -and
    $tqReassert.IndexOf('icon.Text = TrayDisplayName;') -ge 0 -and
    $tqReassert.IndexOf('icon.Text = TrayDisplayName;') -lt $tqReassert.IndexOf('ReassertSequence(')) (
    "tray-questions: the icon's re-add and promotion use TrayDisplayName, never the current tooltip")

# The heads-up preference is persisted: a field Save does not copy is silently dropped (the trap MergeChangedFields names).
Assert-True ($tqSettings -cmatch 'target\.QuestionHeadsUp = current\.QuestionHeadsUp;' -and $tqSettings -cmatch 'QuestionHeadsUp = source\.QuestionHeadsUp,') (
    'tray-questions: QuestionHeadsUp is cloned and merged on save')

# ---- lane feature/host-runtime ----
# (invariants added by lane feature/host-runtime go directly below this line)

# The halves of the lane's rules a runtime self-test cannot see, because each is a CALL SITE handing a tested pure
# rule its argument: --module-host-selftest pins ModuleUpdateScan.FindUpdates' host-version filter, and
# --fullscreen-selftest pins MonitorDecider's click-through rule and StartUp's in-view choice, all with described
# inputs. Here: the weekly module check hands FindUpdates the RUNNING host's version (a constant there would make the
# filter inert), the fullscreen enumeration hands the decider each window's real extended style, and the speaker and
# the random drop's subject choose through the in-view rule, the drop's after its busy filter and before its round-robin.
$hrtStops = @("`n        private ", "`n        internal ", "`n        public ")
$hrtStartUp = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\StartUp.cs') -Raw)
$hrtFullscreen = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\FullscreenScan.cs') -Raw)
$hrtModuleCheck = Get-MethodBody $hrtStartUp 'private async void EvaluateModuleUpdateCheck()' $hrtStops
$hrtScan = Get-MethodBody $hrtFullscreen 'public static bool[] BlockedMonitors(ICollection<IntPtr> petHandles)' $hrtStops
$hrtSpeaker = Get-MethodBody $hrtStartUp 'internal FormCompanion DefaultSpeaker()' $hrtStops
$hrtDrop = Get-MethodBody $hrtStartUp 'private FormCompanion PickDropSubject()' $hrtStops
Assert-True ($hrtModuleCheck.Length -gt 0 -and $hrtScan.Length -gt 0 -and $hrtSpeaker.Length -gt 0 -and $hrtDrop.Length -gt 0) (
    'host-runtime: EvaluateModuleUpdateCheck, BlockedMonitors, DefaultSpeaker and PickDropSubject were all found')
Assert-True ($hrtModuleCheck -cmatch 'ModuleUpdateScan\.FindUpdates\(\s*catalog, modules, Application\.ProductVersion, needsNewerApp, out unreadableModules[,)]') (
    'host-runtime: the weekly module check asks FindUpdates with the running host version, so it announces only what this host can run')
# N-audit-1201-F-C08 (marathon-1201 lane w2-hostmods): and it leaves out an update already staged, asked by the FOLDER the
# module loaded from, as the pane marks and asks. --module-host-selftest pins the filter; this pins the call handing it the
# real IsStaged and the pane's folder lookup (a null there would make the filter inert).
Assert-True ($hrtModuleCheck -cmatch 'out unreadableModules,\s*DesktopAICompanion\.Plugins\.PendingModuleUpdates\.IsStaged, DesktopAICompanion\.Wpf\.ModulesPaneControl\.LoadedFolderOf\);') (
    'host-runtime: the weekly module check leaves out an update already staged, asked by the folder (N-audit-1201-F-C08)')
Assert-True ($hrtScan -cmatch 'decider\.Offer\(hWnd, Rectangle\.FromLTRB\(r\.Left, r\.Top, r\.Right, r\.Bottom\), ExtendedStyle\(hWnd\), IsFramedMaximised\(hWnd\)\);') (
    "host-runtime: the fullscreen enumeration offers each window's extended style and whether it is a framed maximized window, so a click-through overlay passes to the window beneath and a maximized window is never fullscreen")
$hrtBusyAt = $hrtDrop.IndexOf('if (!pet.IsBusy) eligible.Add(pet);')
$hrtInViewAt = $hrtDrop.IndexOf('eligible = InViewOrAll(eligible, IsInView);')
$hrtRoundRobinAt = $hrtDrop.IndexOf('dropSubjectCursor = (dropSubjectCursor + 1) % eligible.Count;')
Assert-True ($hrtSpeaker -cmatch 'return ChooseSpeaker\(PersistentPets\(\), IsInView, ' -and
    $hrtBusyAt -ge 0 -and $hrtInViewAt -gt $hrtBusyAt -and $hrtRoundRobinAt -gt $hrtInViewAt) (
    'host-runtime: the default speaker and the drop subject choose through the in-view rule, the drop between its busy filter and its round-robin')
# ---- lane feature/test-infra ----
# (invariants added by lane feature/test-infra go directly below this line)

# THE WINDOW SOAK JUDGES PRIVATE BYTES BY THEIR SLOPE, AND NOTHING ELSE MOVED (N-release-150-01). The judge itself is graded
# by the soak exe's --judge-selftest, over the entry's recorded series and synthetic leaks (tests\mutate-selftest-guards.py,
# flag WINDOWSOAK-JUDGE); what no headless run can reach is the WIRING inside Run(), because the soak opens real windows and
# is the coordinator's to run. So it is pinned here on comment-stripped source: every segment's post-Collect sample is kept,
# the judge is handed the whole series once after the loop and its verdict is folded into the result, the judge proves
# itself before the first window, and the old shape (the last segment's private bytes against the one before) is gone.
# Positive control first, and a WITNESS that the handle, GDI and USER counts are still judged exactly as before: last
# segment against the previous one, each bounded at 16.
$tiSoak = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\DesktopAICompanion.WindowSoak\Program.cs') -Raw)
$tiSoakRun = Get-MethodBody $tiSoak 'private static bool Run(WindowDriver driver, string petXml, Options options, StringBuilder sb)'
Assert-True ($tiSoakRun.Length -gt 0 -and
    $tiSoakRun.Contains('after.Handles - previous.Handles <= options.MaximumHandleGrowth);') -and
    $tiSoakRun.Contains('after.Gdi - previous.Gdi <= options.MaximumGdiGrowth);') -and
    $tiSoakRun.Contains('after.User - previous.User <= options.MaximumUserGrowth);') -and
    $tiSoakRun.Contains('if (previous != null && segment == options.Segments)') -and
    $tiSoak -cmatch 'internal long MaximumHandleGrowth = 16;\s+internal long MaximumGdiGrowth = 16;\s+internal long MaximumUserGrowth = 16;') (
    'WITNESS test-infra: the window soak still judges handles, GDI and USER on the last segment against the one before, each bounded at 16')
$tiSelfTestAt = $tiSoakRun.IndexOf('bool ok = PrivateBytesJudge.SelfTest(sb);', [StringComparison]::Ordinal)
$tiLoopAt = $tiSoakRun.IndexOf('for (int segment = 1; segment <= options.Segments; segment++)', [StringComparison]::Ordinal)
$tiKeepAt = $tiSoakRun.IndexOf('privateAfter.Add(after.PrivateBytes);', [StringComparison]::Ordinal)
$tiJudgeAt = $tiSoakRun.IndexOf('PrivateBytesJudge.Verdict privateVerdict = PrivateBytesJudge.Judge(privateAfter, options.MaximumPrivateByteSlope);', [StringComparison]::Ordinal)
$tiFoldAt = $tiSoakRun.IndexOf('ok &= Check(sb, privateVerdict.Text, privateVerdict.Passed);', [StringComparison]::Ordinal)
$tiResultAt = $tiSoakRun.IndexOf('sb.AppendLine("RESULT=" + (ok ? "PASS" : "FAIL"));', [StringComparison]::Ordinal)
Assert-True ($tiSelfTestAt -ge 0 -and $tiLoopAt -gt $tiSelfTestAt -and $tiKeepAt -gt $tiLoopAt -and $tiJudgeAt -gt $tiKeepAt -and
    $tiFoldAt -gt $tiJudgeAt -and $tiResultAt -gt $tiFoldAt -and
    [regex]::Matches($tiSoakRun, 'PrivateBytesJudge\.Judge\(').Count -eq 1 -and
    $tiSoak -cnotmatch 'PrivateBytes - previous\.PrivateBytes') (
    "test-infra: the window soak judges private bytes once, by their slope over every segment after the loop, and never the last segment against the one before (found at $tiSelfTestAt, $tiLoopAt, $tiKeepAt, $tiJudgeAt, $tiFoldAt, $tiResultAt)")

# FORTUNES HAS ITS OWN SELF-TEST LIMIT, AND A TIMEOUT SAYS WHOSE (N-release-150-02). Its self-test measured 174 and 187 s under
# load against the runner's shared 180 s; tests\Test-ModuleSelfTests.ps1 now gives it 300 s, every other module keeps 180,
# and the TIMEOUT reason names the module and the limit it ran under. Seeing the limit at run time takes a module that
# runs past it, so the SHAPE is pinned: the one entry in the table, the wait handed the module's limit and never the shared
# value, the limit never below the shared one, and the reason's words. Positive control: the shared limit is still 180.
$tiRunner = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Test-ModuleSelfTests.ps1') -Raw)
$tiInvokeAt = $tiRunner.IndexOf('function Invoke-ModuleSelfTest(', [StringComparison]::Ordinal)
$tiInvoke = if ($tiInvokeAt -ge 0) { $tiRunner.Substring($tiInvokeAt, [Math]::Max(0, $tiRunner.IndexOf("`n}", $tiInvokeAt, [StringComparison]::Ordinal) - $tiInvokeAt)) } else { '' }
Assert-True ($tiInvoke.Length -gt 0 -and $tiRunner -cmatch '\[int\]\$TimeoutSeconds = 180\b') (
    'WITNESS test-infra: the module self-test runner was read, Invoke-ModuleSelfTest was sliced, and the shared limit is still 180 s')
$tiLimitAt = $tiInvoke.IndexOf('$limit = Get-ModuleTimeoutSeconds $Id', [StringComparison]::Ordinal)
$tiWaitAt = $tiInvoke.IndexOf('Invoke-SelfTestChild -ExecutablePath $exe -Flag "--module-selftest=$Id" -TimeoutSeconds $limit ', [StringComparison]::Ordinal)
$tiChild = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\SelfTestDesktopResource.ps1') -Raw)
Assert-True ([regex]::Matches($tiRunner, '(?m)^\$ModuleTimeoutSeconds = @\{ ''fortunes'' = 300 \}\s*$').Count -eq 1 -and
    $tiRunner.Contains('if ($ModuleTimeoutSeconds.ContainsKey($Id)) { return [Math]::Max([int]$ModuleTimeoutSeconds[$Id], $TimeoutSeconds) }') -and
    $tiLimitAt -ge 0 -and $tiWaitAt -gt $tiLimitAt) (
    "test-infra: Test-ModuleSelfTests.ps1 gives fortunes, and only fortunes, its own 300 s limit, never below the shared one, and waits each module for its own limit (found at $tiLimitAt, $tiWaitAt)")
# Check the first wait and launch, including an extra unbounded wait before the intended one.
$tiWaits = [regex]::Matches($tiChild, '(?i)(?:\.|::)Wait\w*\s*\(|\b(?:Wait-[\w-]+|Start-Sleep|Enter-SelfTestDesktopMutex(?=\s+\$mutex))\b')
$tiFirstLaunch = [regex]::Match($tiChild, '(?i)\bStart-Process\b')
$tiSliceAt = $tiChild.IndexOf('.WaitOne([int][Math]::Min([long]250, $remainingMs))', [StringComparison]::Ordinal)
$tiMutexAt = $tiChild.IndexOf('Enter-SelfTestDesktopMutex $mutex $TimeoutSeconds ([ref]$owned)', [StringComparison]::Ordinal)
$tiLaunchAt = $tiChild.IndexOf('Start-Process -FilePath $ExecutablePath ', [StringComparison]::Ordinal)
$tiExitWaitAt = $tiChild.IndexOf('.WaitForExit($TimeoutSeconds * 1000)', [StringComparison]::Ordinal)
Assert-True ($tiWaits.Count -ge 3 -and $tiWaits[0].Index -eq $tiSliceAt -and
    $tiWaits[1].Index -eq $tiMutexAt -and $tiMutexAt -gt $tiSliceAt -and
    $tiFirstLaunch.Success -and $tiFirstLaunch.Index -eq $tiLaunchAt -and $tiLaunchAt -gt $tiMutexAt -and
    $tiWaits[2].Index -eq $tiExitWaitAt -and $tiExitWaitAt -gt $tiLaunchAt) (
    'test-infra: the bounded desktop mutex wait precedes launch and the first child wait uses its execution limit')
Assert-True ($tiInvoke.Contains('Reasons = @("$Id did not exit within its ${limit}s limit ($whose)")')) (
    'test-infra: a module self-test TIMEOUT names the module, the limit it ran under and whose limit that was')
# ---- lane feature/cli-runner-aibrain ----
# (invariants added by lane feature/cli-runner-aibrain go directly below this line)

# THE USER'S OWN CLAUDE CODE SETTINGS FILES LEAVE A COMPANION CALL ONLY BY THE OPT-IN (aibrain, BACKLOG N-cli-home-files-01,
# the owner's decision: "an opt-in", default off). --setting-sources with an empty list reads none of the user's, the
# project's or the local settings files, which also drops a sign-in helper, forceLoginMethod and an env block's proxy, so it
# is allowed in exactly one place, BuildArguments' Claude Code branch, behind CliRequest.LeaveOutOwnClaudeSettings. The
# self-checks see the command lines of the calls they drive, with the switch on and off; a second site, an unconditional
# add or one in a module is the shape they cannot see. Comment-stripped runner and both modules ($crModules), -cmatch; the
# condition and the arguments it guards are asserted together, so a guard removed with the add left standing fails.
$crBuildAt = $chfBuild.IndexOf('if (request.Agent == CodingAgentKind.Claude)')
$crCodexAt = $chfBuild.IndexOf('if (request.Agent == CodingAgentKind.Codex)')
$crClaude = if ($crBuildAt -ge 0 -and $crCodexAt -gt $crBuildAt) { $chfBuild.Substring($crBuildAt, $crCodexAt - $crBuildAt) } else { '' }
# The modules' code without AI Brain's self-test files (AiEngineProbe*.cs), which name the flag to assert where it goes,
# as the runner's self-check (never scanned here) does.
$crModules = (@($cliScanFiles | Where-Object { $_ -like '*\modules\*' -and (Split-Path $_ -Leaf) -notlike 'AiEngineProbe*' } |
    ForEach-Object { Remove-LineComments (Get-Content -LiteralPath $_ -Raw) }) -join "`n")
$crSettingSources = [regex]::Matches(($cliRunnerCode + "`n" + $crModules), [regex]::Escape('--setting-sources')).Count
Assert-True ($chfBuild.Length -gt 0 -and $crClaude.Length -gt 0 -and $crModules.Length -gt 0 -and $crModules.Contains('CliLeaveOutClaudeSettings')) (
    'cli-runner-aibrain: BuildArguments and its Claude Code branch were sliced, and both modules read')
Assert-True ($crSettingSources -eq 1 -and
    $crClaude -cmatch 'if \(request\.LeaveOutOwnClaudeSettings\)\s*\{\s*args\.Add\("--setting-sources"\);\s*args\.Add\(""\);\s*\}') (
    "cli-runner-aibrain: --setting-sources is in BuildArguments' Claude Code branch alone, once, behind the opt-in's condition (found $crSettingSources)")

# ---- lane feature/abi-pane-actions ----
# THE CATALOG AS LISTED, REFUSALS INCLUDED (ICatalogListing, app 1.7.0; BACKLOG N-catalog-insight-05), wired the way
# ITrayQuestions is above: its own interface, never an IHost member, so RecordingHost -- in every module's zip -- does not
# change and no other module republishes; and the host's IHost implements it, so `host as ICatalogListing` is never null on
# 1.7.0+. --catalog-selftest asserts what the listing carries; this is the wiring it cannot see. The slices are the
# tray-questions block's ($tqContracts, $tqIHost, $tqRecordingHost, $tqHost), whose positive control ran above.
Assert-True ($tqContracts -cmatch 'public interface ICatalogListing\s*\{\s*System\.Threading\.Tasks\.Task<CatalogListing> FetchCatalogListingAsync\(string kind\);' -and
    $tqIHost.Contains('FetchCatalogItemsAsync(string kind)') -and $tqIHost -cnotmatch 'FetchCatalogListingAsync' -and
    $tqRecordingHost -cnotmatch 'ICatalogListing' -and
    $tqHost -cmatch 'internal sealed partial class CompanionHost : IHost,[^{]*\bICatalogListing\b' -and
    $tqHost -cmatch 'public System\.Threading\.Tasks\.Task<CatalogListing> FetchCatalogListingAsync\(string kind\)') (
    'abi-pane-actions: ICatalogListing is its own interface, not on IHost and not on RecordingHost, and the host implements it')

# ---- lane feature/host-fixes ----
# (invariants added by lane feature/host-fixes go directly below this line)

# EACH PRODUCTION DOWNLOAD IS HANDED ITS OWN LIMITS (N-host-catalog-02). --security-selftest drives CatalogLimits and
# AssetLimits through fake handlers, so it pins what each set DOES and never which one a production caller PASSES: the
# catalog fetch takes the one 60 s deadline, and every asset the catalog lists takes the stall timer, the size-scaled
# cap (N-catalog-insight-03) and the "Download" wording (N-host-catalog-01). Swapped, a module download fails a slow
# link again, in the catalog's words, and no running check sees it. Comment-stripped and method-scoped; each call's
# ARGUMENT is asserted, and the other set's absence beside it.
$hfStops = @("`n        private ", "`n        internal ", "`n        public ")
$hfSecureDownload = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\SecureDownload.cs') -Raw)
$hfRemoteCatalog = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\RemoteCatalog.cs') -Raw)
$hfCatalogEntry = Get-MethodBody $hfSecureDownload 'public static Task<byte[]> DownloadBytesAsync(Uri uri, int maximumBytes, bool proxySignIn, CancellationToken ct)' $hfStops
$hfCatalogFetch = Get-MethodBody $hfRemoteCatalog 'private static async Task<byte[]> FetchBytesAsync(bool proxySignIn, CancellationToken cancellationToken)' $hfStops
$hfAssetFetch = Get-MethodBody $hfRemoteCatalog 'internal static async Task<byte[]> DownloadVerifiedAsync(' $hfStops
Assert-True ($hfCatalogEntry.Length -gt 0 -and $hfCatalogFetch.Length -gt 0 -and $hfAssetFetch.Length -gt 0) (
    'host-fixes: the catalog download entry, FetchBytesAsync and the asset DownloadVerifiedAsync were located')
Assert-True ($hfCatalogEntry -cmatch 'return DownloadBytesAsync\(uri, maximumBytes, CatalogLimits, null, proxySignIn, ct\);' -and
    $hfCatalogEntry -cnotmatch 'AssetLimits' -and
    $hfCatalogFetch -cmatch 'SecureDownload\.DownloadBytesAsync\(\s*uri, MaximumCatalogBytes, proxySignIn, cancellationToken\)' -and
    $hfCatalogFetch -cnotmatch 'AssetLimits') (
    'host-fixes: the catalog fetch goes through the entry that hands DownloadBytesAsync CatalogLimits, never AssetLimits')
Assert-True ($hfAssetFetch -cmatch 'SecureDownload\.DownloadBytesAsync\(\s*uri, maximumBytes, SecureDownload\.AssetLimits, transport, proxySignIn, cancellationToken\)' -and
    $hfAssetFetch -cnotmatch 'CatalogLimits') (
    'host-fixes: a catalog asset download hands DownloadBytesAsync AssetLimits, never CatalogLimits')

# THE SPEECH BUBBLE'S Z-ORDER NEVER GOES THROUGH Form.TopMost (N-cli-model-effort-16). WinForms' setter calls SetWindowPos
# with no SWP_NOACTIVATE, and the pet ran it on every animation tick while stood down, so the hidden bubble took activation
# from the app's tray menu and Settings dropdowns. --hardening-selftest records the z-order calls through a seam and
# checks Form.TopMost before the window has a handle; what it cannot run is a build that makes the activating call WITH a
# handle (that would activate a window on the machine running it), and it never calls ShowSpeech (that would show one).
# So, on comment-stripped FormSpeech.cs: no assignment to TopMost anywhere, and the one SetWindowPos call passes the
# flags that include SWP_NOACTIVATE; SetFullscreenSuppressed returns on an unchanged policy BEFORE it applies anything,
# ShowSpeech raises BEFORE it shows, and the creation style carries topmost only while not stood down.
$hfSpeech = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\FormSpeech.cs') -Raw)
$hfSuppress = Get-MethodBody $hfSpeech 'internal void SetFullscreenSuppressed(bool suppressed)' $hfStops
$hfShow = Get-MethodBody $hfSpeech 'internal void ShowSpeech(string text,' $hfStops
$hfApply = Get-MethodBody $hfSpeech 'private void ApplyZOrder(IntPtr insertAfter)' $hfStops
Assert-True ($hfSuppress.Length -gt 0 -and $hfShow.Length -gt 0 -and $hfApply.Length -gt 0) (
    'host-fixes: FormSpeech.SetFullscreenSuppressed, ShowSpeech and ApplyZOrder were located')
Assert-True ($hfSpeech -cnotmatch '(?<!\w)TopMost\s*=(?!=)' -and
    $hfApply -cmatch 'const uint flags = SwpNoMove \| SwpNoSize \| SwpNoActivate;' -and
    $hfApply -cmatch 'SetWindowPos\(Handle, insertAfter, 0, 0, 0, 0, flags\);' -and
    [regex]::Matches($hfSpeech, 'SetWindowPos\(').Count -eq 2) (
    'host-fixes: the speech bubble never sets Form.TopMost, and its one SetWindowPos call passes SWP_NOACTIVATE')
$hfUnchangedAt = $hfSuppress.IndexOf('if (suppressed == _fullscreenSuppressed) return;')
$hfApplyAt = $hfSuppress.IndexOf('ApplyZOrder(')
$hfRaiseAt = $hfShow.IndexOf('RaiseForShow();')
$hfShowAt = $hfShow.IndexOf('if (!Visible) Show();')
Assert-True ($hfUnchangedAt -ge 0 -and $hfApplyAt -gt $hfUnchangedAt -and $hfRaiseAt -ge 0 -and $hfShowAt -gt $hfRaiseAt -and
    $hfSpeech -cmatch 'if \(!_fullscreenSuppressed\) cp\.ExStyle \|= WsExTopMost;') (
    "host-fixes: the speech bubble changes z-order only when its policy changes, raises before a remark shows, and is created topmost only while not stood down (found at $hfUnchangedAt, $hfApplyAt, $hfRaiseAt, $hfShowAt)")
# ---- lane feature/host-abi-180 ----
# THE SHARED CLAUDE CODE SIGN-IN (IHostCredentials, host 1.8.0; BACKLOG N-cli-token-02 and the binding design review of
# 2026-10-29). --module-host-selftest drives the store through a real CompanionHost and the modules' self-tests drive the
# runner through a fake store; these are the wiring and the ORDERS no run can see: the interface where ICatalogListing's
# is (its own, never on IHost or RecordingHost); every verb of the store refusing before it touches the disk, the
# declaration checked before the grant; a change announced only after its lock is released; the runner deleting its old
# token only after the store answered the import; and a runner with a shared store never reading the token it sends from
# the module's own file. Comment-stripped, -cmatch, method-scoped.
$abiStore = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Plugins\HostCredentialStore.cs') -Raw)
$abiStops = @("`n        private ", "`n        internal ", "`n        public ")
$abiRefusal = Get-MethodBody $abiStore 'private HostCredentialState? Refusal(' $abiStops
$abiRead = Get-MethodBody $abiStore 'internal HostCredentialReading Read(' $abiStops
$abiChange = Get-MethodBody $abiStore 'private HostCredentialCommit Change(' $abiStops
$abiRemove = Get-MethodBody $abiStore 'internal HostCredentialCommit Remove(' $abiStops
$abiMigrate = Get-MethodBody $cliRunnerCode 'private void MigrateLocalClaudeToken()' $abiStops
$abiReadToken = Get-MethodBody $cliRunnerCode 'private ClaudeTokenState ReadClaudeToken(out string token, out bool ownLeftover)' $abiStops
# (Re-pointed by lane fix/audit-runner-1029, N-audit-20261029-02: the read takes whether to move the old copy on this thread.)
$abiReadShared = Get-MethodBody $cliRunnerCode 'private ClaudeTokenState ReadSharedClaudeToken(out string token, out bool ownLeftover, bool migrate)' $abiStops
Assert-True ($abiRefusal.Length -gt 0 -and $abiRead.Length -gt 0 -and $abiChange.Length -gt 0 -and $abiRemove.Length -gt 0 -and
    $abiMigrate.Length -gt 0 -and $abiReadToken.Length -gt 0 -and $abiReadShared.Length -gt 0) (
    'abi180: the store''s gate and three verbs, and the runner''s migration and two token reads, were sliced')
Assert-True ($tqContracts -cmatch 'public interface IHostCredentials\s*\{\s*HostCredentialReading ReadCredential\(string moduleId, HostCredentialId credential\);' -and
    $tqIHost -cnotmatch 'ReadCredential' -and $tqIHost -cnotmatch 'IHostCredentials' -and $tqRecordingHost -cnotmatch 'IHostCredentials' -and
    $tqHost -cmatch 'internal sealed partial class CompanionHost : IHost,[^{]*\bIHostCredentials\b' -and
    $tqHost -cmatch 'public HostCredentialReading ReadCredential\(string moduleId, HostCredentialId credential\)\s*\{\s*return CredentialStore\.Read\(moduleId, credential\);') (
    'abi180: IHostCredentials is its own interface, not on IHost and not on RecordingHost, and the host implements it through its store')
$abiDeclaredAt = $abiRefusal.IndexOf('_declares((moduleId ?? "").Trim())', [StringComparison]::Ordinal)
$abiGrantedAt = $abiRefusal.IndexOf('bool granted = IsGranted(_directory, moduleId, out readable);', [StringComparison]::Ordinal)
$abiGateFirst = $true
foreach ($abiVerb in @(@($abiRead, 'ReadEnvelope()'), @($abiChange, 'TryLock()'), @($abiRemove, 'TryLock()'))) {
    $abiGateAt = $abiVerb[0].IndexOf('Refusal(moduleId, credential, out reason)', [StringComparison]::Ordinal)
    $abiDiskAt = $abiVerb[0].IndexOf($abiVerb[1], [StringComparison]::Ordinal)
    if (-not ($abiGateAt -ge 0 -and $abiDiskAt -gt $abiGateAt -and $abiVerb[0] -cmatch 'if \(refused\.HasValue\)\s*\{[^}]*return ')) { $abiGateFirst = $false }
}
Assert-True ($abiDeclaredAt -ge 0 -and $abiGrantedAt -gt $abiDeclaredAt -and $abiGateFirst) (
    "abi180: every verb of the credential store refuses before it touches the disk, the declaration checked before the grant (declared $abiDeclaredAt, granted $abiGrantedAt)")
$abiAnnounceAfter = $true
foreach ($abiVerb in @($abiChange, $abiRemove)) {
    $abiReleaseAt = $abiVerb.IndexOf('finally { lease.Dispose(); }', [StringComparison]::Ordinal)
    $abiAnnounceAt = $abiVerb.IndexOf('Announce(credential, committed);', [StringComparison]::Ordinal)
    if (-not ($abiReleaseAt -ge 0 -and $abiAnnounceAt -gt $abiReleaseAt)) { $abiAnnounceAfter = $false }
}
Assert-True ($abiAnnounceAfter) 'abi180: the credential store announces a change only after its lock is released, in save, import and remove'
$abiImportAt = $abiMigrate.IndexOf('ImportCredentialIfUnset(_moduleId, HostCredentialId.ClaudeCodeSignIn, local)', [StringComparison]::Ordinal)
$abiOutcomeAt = $abiMigrate.IndexOf('import.Outcome != HostCredentialOutcome.Imported && import.Outcome != HostCredentialOutcome.NotImported', [StringComparison]::Ordinal)
$abiDeleteAt = $abiMigrate.IndexOf('DeleteLocalClaudeToken(path)', [StringComparison]::Ordinal)
Assert-True ($abiImportAt -ge 0 -and $abiOutcomeAt -gt $abiImportAt -and $abiDeleteAt -gt $abiOutcomeAt) (
    "abi180: the runner deletes its old token only after the shared store answered the import (import $abiImportAt, outcome $abiOutcomeAt, delete $abiDeleteAt)")
$abiSharedAt = $abiReadToken.IndexOf('if (_sharedSignIn != null) return ReadSharedClaudeToken(out token, out ownLeftover, true);', [StringComparison]::Ordinal)
$abiLocalAt = $abiReadToken.IndexOf('return ReadLocalClaudeToken(out token);', [StringComparison]::Ordinal)
Assert-True ($abiSharedAt -ge 0 -and $abiLocalAt -gt $abiSharedAt -and $abiReadShared -cnotmatch 'ReadLocalClaudeToken\(out token\)' -and
    $abiReadShared.Contains('ReadLocalClaudeToken(out ignored)')) (
    'abi180: a runner with a shared store never takes the token it sends from the module''s own file (WITNESS: it reads that file''s state alone)')
# THE PANE'S READ STARTS THE OLD COPY'S MOVE AFTER ITS ANSWER (the gate of 2026-10-29, under load: a move started before the
# store read finished between it and the waiting-copy test, and a saved token read as none). A timing race no run can pin;
# the order can be: ReadSharedClaudeToken never starts the pool-thread move, ClaudeTokenShowsAsSaved starts it after reading.
$abiShows = Get-MethodBody $cliRunnerCode 'internal bool ClaudeTokenShowsAsSaved()' $abiStops
$abiShowsReadAt = $abiShows.IndexOf('ReadSharedClaudeToken(out ignored, out ownLeftover, false);', [StringComparison]::Ordinal)
$abiShowsMoveAt = $abiShows.IndexOf('BeginMigration();', [StringComparison]::Ordinal)
Assert-True ($abiShows.Length -gt 0 -and $abiShowsReadAt -ge 0 -and $abiShowsMoveAt -gt $abiShowsReadAt -and $abiReadShared -cnotmatch 'BeginMigration\(') (
    "audit-race: the pane's read starts the old copy's move only after the reading it answers from, and the shared read never starts it (read $abiShowsReadAt, move $abiShowsMoveAt)")
# THE START QUESTION (the coordinator's finding of 2026-10-29: an MSI-installed module never passes the update question).
# --module-host-selftest drives the asking and the answers; these are what it cannot see: that the app asks at all, after
# the modules load, and that the one grant in the answer code sits behind the user's press of Allow.
$abiStartUp = Remove-LineComments $startUpSource
$abiLoadAt = $abiStartUp.IndexOf('moduleHost.LoadFrom(modulesDir, Host,', [StringComparison]::Ordinal)
$abiAskAt = $abiStartUp.IndexOf('AskForSignInGrants();', [StringComparison]::Ordinal)
$abiAskBody = Get-MethodBody $abiStartUp 'private void AskForSignInGrants()' $abiStops
$abiApply = Get-MethodBody $abiStore 'internal static string Apply(string directory, string moduleId, TrayAnswer answer, Action<string, string> log)' $abiStops
$abiGrantCalls = [regex]::Matches($abiApply, 'SetGrant\(').Count
Assert-True ($abiLoadAt -ge 0 -and $abiAskAt -gt $abiLoadAt -and $abiAskBody -cmatch 'host\.AskForSignInGrantsAsync\(infos\)') (
    "abi180: the app asks the start question for the shared sign-in, after the modules load (load $abiLoadAt, ask $abiAskAt)")
Assert-True ($abiApply -cmatch 'if \(answer == null \|\| answer\.Outcome != TrayQuestionOutcome\.Chosen\) word = "unanswered";\s*else if \(string\.Equals\(answer\.ChoiceId, AllowChoice, StringComparison\.Ordinal\)\)\s*word = HostCredentialStore\.SetGrant\(directory, moduleId, true, log\)' -and
    $abiGrantCalls -eq 1) (
    "abi180: the start question grants only behind the user's press of Allow, the one SetGrant in its answer code ($abiGrantCalls found)")

# ---- lane feature/followups ----
# THE PET'S STAND-DOWN Z-ORDER NEVER GOES THROUGH Form.TopMost (N-host-fixes-02), the bubble's shape above on FormCompanion.
# --hardening-selftest checks the decision, the flags, ApplyStandDownZOrder against a real window and the clear branch on
# a form with no window. What it cannot run is CheckFullScreen's blocked branch (it needs a live monitor scan) or a build
# that makes the activating call with a window. So, on comment-stripped FormCompanion.cs: the blocked branch stands down
# through ApplyStandDownZOrder(true) after setting the marker and before it relocates or hides, the clear branch comes
# back through ApplyStandDownZOrder(false), and neither assigns TopMost; ApplyStandDownZOrder returns on an unchanged state
# BEFORE its z-order call, ApplyZOrder (lane feature/followups2: the pet's one SetWindowPos, shared with ApplyTopMost),
# which passes the flags that hold SWP_NOACTIVATE.
$fuPet = Remove-LineComments $formPetSource
$fuStops = @("`n        private ", "`n        internal ", "`n        public ")
$fuCheckFs = Get-MethodBody $fuPet 'private void CheckFullScreen()' $fuStops
$fuClear = Get-MethodBody $fuPet 'private void ClearFullscreenStandDown()' $fuStops
$fuApply = Get-MethodBody $fuPet 'internal void ApplyStandDownZOrder(bool standDown)' $fuStops
$fuZOrder = Get-MethodBody $fuPet 'private void ApplyZOrder(IntPtr insertAfter)' $fuStops
Assert-True ($fuCheckFs.Length -gt 0 -and $fuClear.Length -gt 0 -and $fuApply.Length -gt 0 -and $fuZOrder.Length -gt 0) (
    'followups: CheckFullScreen, ClearFullscreenStandDown, ApplyStandDownZOrder and ApplyZOrder were located')
$fuMarkerAt = $fuCheckFs.IndexOf('hwndFullscreenWindow = FullscreenBlockedMarker;')
$fuDownAt = $fuCheckFs.IndexOf('ApplyStandDownZOrder(true);')
$fuRelocateAt = $fuCheckFs.IndexOf('DesktopGeometry.ChooseRelocationTarget(')
Assert-True ($fuMarkerAt -ge 0 -and $fuDownAt -gt $fuMarkerAt -and $fuRelocateAt -gt $fuDownAt -and
    $fuCheckFs -cnotmatch '(?<!\w)TopMost\s*=(?!=)' -and
    $fuClear -cmatch 'hwndFullscreenWindow = IntPtr\.Zero;\s+ApplyStandDownZOrder\(false\);' -and
    $fuClear -cnotmatch '(?<!\w)TopMost\s*=(?!=)') (
    "followups: the pet stands down and comes back through ApplyStandDownZOrder, never Form.TopMost (found at $fuMarkerAt, $fuDownAt, $fuRelocateAt)")
$fuUnchangedAt = $fuApply.IndexOf('if (!StandDownZOrder(standDown, (DesktopWindows.ExtendedStyle(Handle) & FormSpeech.WsExTopMost) != 0, out insertAfter)) return;')
$fuCallAt = $fuApply.IndexOf('ApplyZOrder(insertAfter);')
Assert-True ($fuUnchangedAt -ge 0 -and $fuCallAt -gt $fuUnchangedAt -and
    $fuZOrder -cmatch 'NativeMethods\.SetWindowPos\(Handle, insertAfter, 0, 0, 0, 0, ZOrderFlags\);' -and
    $fuPet -cmatch 'internal const uint ZOrderFlags = FormSpeech\.SwpNoMove \| FormSpeech\.SwpNoSize \| FormSpeech\.SwpNoActivate;' -and
    [regex]::Matches($fuPet, 'SetWindowPos\(').Count -eq 2) (
    "followups: the pet's one SetWindowPos passes SWP_NOACTIVATE, after the unchanged-state return (found at $fuUnchangedAt, $fuCallAt)")

# ---- lane feature/followups2 ----
# THE PET NEVER WRITES Form.TopMost (N-followups-01), the bubble's shape (d5115b2) on every topmost write the pet has: the
# setter activates the window, Form.CreateHandle re-runs it for a set flag, and Form.SetVisibleCore focuses a form it shows
# whose flag is set. --hardening-selftest checks the Designer's flag, ApplyTopMost against a real window and CreateParams'
# policy. What it cannot run are the callers, which need a live pet: Play's spawn and a grab are pinned in the respawn block
# above; here, on comment-stripped source, nothing in FormCompanion.cs or StartUp.cs assigns TopMost (the WITNESS proves the
# pattern finds the old writes and not the policy field), and the per-animation raise and the tray click's TopMostSheeps
# raise through ApplyTopMost, each AFTER its stand-down guard.
$fu2Pet = Remove-LineComments $formPetSource
$fu2StartUp = Remove-LineComments $startUpSource
$fu2Stops = @("`n        private ", "`n        internal ", "`n        public ", "`n        protected ")
$fu2Animation = Get-MethodBody $fu2Pet 'private void SetNewAnimationCore(int id)' $fu2Stops
$fu2Sheeps = Get-MethodBody $fu2StartUp 'public void TopMostSheeps()' $fu2Stops
Assert-True ($fu2Animation.Length -gt 0 -and $fu2Sheeps.Length -gt 0) 'followups2: SetNewAnimationCore and TopMostSheeps were located'
$fu2Assigns = '(?<!\w)TopMost\s*=(?!=)'
Assert-True ('pet.TopMost = true;' -cmatch $fu2Assigns -and 'TopMost = !spawningOntoBlockedMonitor;' -cmatch $fu2Assigns -and
    '_topMost = topMost;' -cnotmatch $fu2Assigns -and 'if (TopMost == x)' -cnotmatch $fu2Assigns) (
    'followups2: WITNESS the TopMost-assignment pattern finds the old writes and not the policy field or a comparison')
Assert-True ($fu2Pet -cnotmatch $fu2Assigns -and $fu2StartUp -cnotmatch $fu2Assigns) (
    'followups2: the pet never assigns Form.TopMost, in FormCompanion.cs or StartUp.cs')
$fu2SkipAt = $fu2Sheeps.IndexOf('if (pet.IsFullscreenBlocked) continue;')
$fu2SheepRaiseAt = $fu2Sheeps.IndexOf('pet.ApplyTopMost(true);')
Assert-True ($fu2SkipAt -ge 0 -and $fu2SheepRaiseAt -gt $fu2SkipAt -and
    $fu2Animation -cmatch 'hwndFullscreenWindow == IntPtr\.Zero &&[^{}]{0,200}\{\s*ApplyTopMost\(true\);') (
    "followups2: the per-animation raise and the tray click raise the pet through ApplyTopMost, each after its stand-down guard (found at $fu2SkipAt, $fu2SheepRaiseAt)")

# ---- lane feature/shimeji-host-runtime ----
# A MODULE'S STOP NEVER REACHES THE PET'S OWN SOUNDS. IHost.StopSound takes the module id as an argument, so "" names the
# engine's owner and a "companion-clip|" string a companion's clip. AudioOutput.StopModuleOwned refuses both, and the
# Shimeji sound self-test pins that against live inputs. What no self-test can run is StartUp.StopModuleSound, which needs a
# live app, so here its body must call StopModuleOwned and never the unguarded StopOwned; the WITNESS shows the pattern
# tells the two apart.
$shrStartUp = Remove-LineComments $startUpSource
$shrStops = @("`n        private ", "`n        internal ", "`n        public ", "`n        protected ")
$shrStop = Get-MethodBody $shrStartUp 'internal bool StopModuleSound(string owner)' $shrStops
Assert-True ($shrStop.Length -gt 0) 'shimeji-host-runtime: StopModuleSound was located'
Assert-True ('a.StopModuleOwned(owner)' -cmatch '\.StopModuleOwned\(owner\)' -and 'a.StopOwned(owner)' -cnotmatch '\.StopModuleOwned\(owner\)' -and
    'a.StopOwned(owner)' -cmatch '\.StopOwned\(') (
    'shimeji-host-runtime: WITNESS the stop pattern tells StopModuleOwned from StopOwned')
Assert-True ($shrStop -cmatch '\.StopModuleOwned\(owner\)' -and $shrStop -cnotmatch '\.StopOwned\(') (
    "shimeji-host-runtime: a module's StopSound reaches the audio output only through StopModuleOwned")

# ---- lane feature/studio-packs ----
# The complete-file and scalar checks exercise refusals. Here the reader's operands must still
# come from the respective wire fields and stream positions, in order, before the record scan.
$studioZipCode = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $repoRoot 'modules/PetStudio/SkinZipDirectory.cs')))
$studioZipCheck = [regex]::Match($studioZipCode, '(?ms)^        internal static void Check\(Stream file,.*?^        \}').Value
$studioZipScan = [regex]::Match($studioZipCode, '(?ms)^        internal static void CheckRecords\(Stream file,.*?^        \}').Value
$studioZipCheck = [regex]::Replace($studioZipCheck, '\s+', ' ')
$studioZipScan = [regex]::Replace($studioZipScan, '\s+', ' ')
$studioZipSequence = @(
    'long tailStart = file.Length - tail.Length; file.Position = tailStart; file.ReadExactly(tail);',
    'while (end >= 0 && U32(tail, end) != EndSignature) end--;',
    'ushort commentBytes = U16(tail, end + 20); int remainingBytes = tail.Length - end - endSize; CheckCommentLength(commentBytes, remainingBytes);',
    'int entriesOnDisk = U16(tail, end + 8), entries = U16(tail, end + 10); long directoryBytes = U32(tail, end + 12), directoryStart = U32(tail, end + 16); long directoryEnd = tailStart + end; long entryCount = entries; long locatorStart = directoryEnd - 20;',
    'file.Position = locatorStart; file.ReadExactly(locator);',
    'bool hasZip64 = locatorStart >= 0 && U32(locator, 0) == Zip64LocatorSignature; if (hasZip64) { long zip64Start = I64(locator, 8);',
    'file.Position = zip64Start; Span<byte> zip64 = stackalloc byte[56]; file.ReadExactly(zip64);',
    'entryCount = I64(zip64, 32); long fullSize = I64(zip64, 40), fullStart = I64(zip64, 48); CheckZip64Fields((entries, entriesOnDisk, directoryBytes, directoryStart), (entryCount, fullSize, fullStart)); directoryBytes = fullSize; directoryStart = fullStart; directoryEnd = zip64Start; }',
    'throw SplitArchive(); CheckDirectoryLayout(hasZip64, entryCount, directoryStart, directoryBytes, directoryEnd); if (entryCount > maximumEntries)',
    'if (directoryBytes > maximumDirectoryBytes) throw MetadataLimit(maximumDirectoryBytes); file.Position = directoryStart; CheckRecords(file, directoryEnd, entryCount, maximumDirectoryBytes);'
)
$studioZipPosition = 0
$studioZipOrigins = $true
foreach ($observation in $studioZipSequence) {
    $found = $studioZipCheck.IndexOf($observation, $studioZipPosition, [StringComparison]::Ordinal)
    if ($found -lt 0) { $studioZipOrigins = $false; break }
    $studioZipPosition = $found + $observation.Length
}
Assert-True ($studioZipOrigins -and
    $studioZipScan.Contains('int maximumDirectoryBytes) { if (directoryEnd - file.Position > maximumDirectoryBytes) throw MetadataLimit(maximumDirectoryBytes); Span<byte> header = stackalloc byte[46]; for (long i = 0; i < entryCount; i++)')
) 'w2-studio R5: the ZIP checks use independently decoded end records and the record reader bounds its physical span'

# Companion Studio 1.3.0 converts a whole Shimeji pack: every member's sprites decoded and composited, seconds of work,
# so it runs on a pool thread like the single-skin conversion pinned near the top of this file. Thread placement is
# dispatcher ordering no headless self-test can force, so the SHAPE is asserted on comment-stripped source: the member
# listing and PackImport.ConvertGuarded (the one route to ShimejiEngine.ConvertPack) are each called inside an awaited
# Task.Run in ImportPackAsync, ConvertGuarded once there and once in RecoverPackClicked (decision 64: the author's
# "Import with recovery", the only call that selects recovery), each inside an awaited Task.Run, and the window never
# calls ConvertPack itself.
$spImportCode = Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\PetStudio\PackImport.cs') -Raw)
$spPackBody = Get-MethodBody $petStudioWindowCode 'private async Task ImportPackAsync(string root, DetectedSkin main)' `
    @("`n        private ", "`n        internal ")
$spRecoverBody = Get-MethodBody $petStudioWindowCode 'private async void RecoverPackClicked()' `
    @("`n        private ", "`n        internal ")
Assert-True ($spPackBody.Length -gt 0 -and $spRecoverBody.Length -gt 0 -and $spImportCode.Length -gt 0) 'studio-packs: ImportPackAsync, RecoverPackClicked and PackImport.cs could be sliced out for inspection'
# A refused import keeps the draft on screen. Its old import report goes with that draft.
$packFlow = $spPackBody -replace '\s+', ' '
Assert-True ($packFlow.Contains('if (packRoot == null || string.IsNullOrEmpty(mainKey)) { SetStatus(PackImport.NotAPackLayout); return; }') -and
    $packFlow.Contains('if (!keys.Contains(mainKey)) { SetStatus("Couldn''t list this pack''s image sets, so nothing was converted."); return; }') -and
    $packFlow.Contains('if (result == null) { SetStatus("The pack was not converted: " + refusal); return; } _packRoot = packRoot; LoadPackReport(result, options, PackImport.PackTitle(packRoot, root, _importTitle));') -and
    $spPackBody -cnotmatch '\bHideImportLoss\s*\(') (
    'w2-studio r4: pack import refusals preserve the current report')
Assert-True ([regex]::Matches($spImportCode, 'ShimejiEngine\.ConvertPack\(').Count -eq 1) (
    'studio-packs: WITNESS the ConvertPack pattern finds the one call, in PackImport.cs')
Assert-True (
    ([regex]::Matches($petStudioWindowCode, 'ShimejiEngine\.ConvertPack\(').Count -eq 0) -and
    ([regex]::Matches($petStudioWindowCode, 'PackImport\.ConvertGuarded\(').Count -eq 2) -and
    ($spRecoverBody -cmatch '(?s)await Task\.Run\(delegate\s*\{[^}]*PackImport\.ConvertGuarded\(packRoot, recovering, PackImport\.ConvertWithEngine, out r\);') -and
    ($spPackBody -cmatch '(?s)await Task\.Run\(delegate\s*\{[^}]*PackImport\.ConvertGuarded\(packRoot, options, PackImport\.ConvertWithEngine, out r\);') -and
    ($spPackBody -cmatch '(?s)await Task\.Run\(delegate\s*\{\s*List<string> listed = PackImport\.ListMemberKeys\(packRoot\);\s*helperShaped = PackImport\.HelperShapedKeys\(packRoot, listed, mainKey\);\s*return listed;\s*\}\);')
) 'studio-packs: the pack is listed and converted on a pool thread: ConvertGuarded is called twice in the window (the import, and the author''s Import with recovery), each inside an awaited Task.Run, and the window never calls ConvertPack itself'

# ---- lane feature/host-pack-abi ----
# A WHOLE-PACK PREVIEW (ICompanionPackPreview, host 1.10.0). Its namespace, its staging and its "a closed preview's birth
# gets no window" rule run in --shimeji-window-selftest over a real tick host and registry; what no headless self-test can
# reach is StartUp's wiring, which needs a live app. So its ORDER is pinned here on comment-stripped source: the shared caps
# before anything is validated or staged, the namespace opened before the spawn (which resolves the startup member at once)
# and closed on the throw path, removal closing the namespace before it removes windows by namespace, a born window refused
# for a closed preview, and the handle removing by namespace rather than the one window it was given.
$hpaStartUp = Remove-LineComments $startUpSource
$hpaPacks = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\StartUp.Packs.cs') -Raw)
$hpaHost = Remove-LineComments $petHostSource
$hpaStops = @("`n        private ", "`n        internal ", "`n        public ", "`n        protected ")
$hpaSpawn = Get-MethodBody $hpaPacks 'internal FormCompanion SpawnPackPreviewPet(' $hpaStops
$hpaRemove = Get-MethodBody $hpaPacks 'internal int RemovePackPreview(string previewId)' $hpaStops
$hpaBorn = Get-MethodBody $hpaStartUp 'private FormCompanion OpenBornTickPet(Shimeji.TickHostType type)' $hpaStops
$hpaSingle = Get-MethodBody $hpaStartUp 'internal FormCompanion SpawnPreviewPet(string animationsXml, out string error)' $hpaStops
$hpaAt = $hpaHost.IndexOf('internal sealed class PackPreviewHandle')
$hpaHandle = if ($hpaAt -ge 0) { $hpaHost.Substring($hpaAt) } else { '' }
$hpaHandleRemove = Get-MethodBody $hpaHandle 'public void Remove()' $hpaStops
$hpaBridge = Get-MethodBody $hpaHost 'public ICompanionPreview SpawnPackPreview(IReadOnlyDictionary<string, string> memberXmlByKey, string mainKey, out string error)' $hpaStops
Assert-True ($hpaSpawn.Length -gt 0 -and $hpaRemove.Length -gt 0 -and $hpaBorn.Length -gt 0 -and $hpaSingle.Length -gt 0 -and
    $hpaHandleRemove.Length -gt 0 -and $hpaBridge.Length -gt 0) 'host-pack-abi: the pack preview spawn, removal, born window, single preview, handle and bridge could be sliced out'
$hpaCap = $hpaSpawn.IndexOf('error = PreviewCapRefusal();')
$hpaPrepare = $hpaSpawn.IndexOf('Shimeji.TickPreviewPacks.Prepare(memberXmlByKey, mainKey, out error)')
$hpaStage = $hpaSpawn.IndexOf('TryStageRuntime(pack.MainXml,')
$hpaOpen = $hpaSpawn.IndexOf('previewPacks.Open(id, pack);')
$hpaAdd = $hpaSpawn.IndexOf('AddSheepCore(entry.Xml, entry.Animations, entry)')
Assert-True ($hpaCap -ge 0 -and $hpaPrepare -gt $hpaCap -and $hpaStage -gt $hpaPrepare -and $hpaOpen -gt $hpaStage -and $hpaAdd -gt $hpaOpen -and
    $hpaSpawn -cmatch 'catch \{ previewPacks\.Close\(id\); registry\.DropIfUnused\(entry\); throw; \}') (
    'host-pack-abi: a pack preview checks the caps before it validates or stages, opens its namespace before the spawn, and closes it on the throw path')
Assert-True ($hpaSingle -cmatch 'error = PreviewCapRefusal\(\);' -and
    [regex]::Matches($hpaStartUp, 'previews >= MAX_PREVIEW_PETS').Count -eq 1 -and [regex]::Matches($hpaStartUp, 'petCount >= MAX_SHEEPS\) return "').Count -eq 1 -and
    $hpaStartUp.Contains('return PreviewCapRefusal(iSheeps, previews);')) (
    'host-pack-abi: a single preview and a pack preview share one statement of the pet and preview caps')
$hpaClose = $hpaRemove.IndexOf('previewPacks.Close(previewId);')
$hpaLoop = $hpaRemove.IndexOf('if (BelongsToPreview(sheeps[i], previewId)) mine.Add(sheeps[i]);')
Assert-True ($hpaClose -ge 0 -and $hpaLoop -gt $hpaClose -and $hpaRemove -cmatch 'if \(RemovePetInstance\(pet\)\) removed\+\+;') (
    'host-pack-abi: removing a pack preview closes its namespace first, then removes every window that belongs to it')
Assert-True ($hpaBorn -cmatch 'if \(!previewPacks\.MayOpenWindow\(entry\)\) return null;' -and
    $hpaBorn.IndexOf('previewPacks.MayOpenWindow(entry)') -lt $hpaBorn.IndexOf('CreateAndInitializeOwnedPet(')) (
    "host-pack-abi: a closed pack preview's pending birth gets no window")
$birthCode = $hpaBorn -creplace '(?s)/\*.*?\*/', ''
# F-A30 (lane pfshim): the lookup is StartUp.EntryForBirth now, the table's entry or the type's owner once the table let it go.
$birthLookup = $birthCode.IndexOf('CompanionTypeRegistry.Entry entry = EntryForBirth(tickEntries, type.Type.Name, type.Owner);')
$birthGuard = [regex]::Match($birthCode, '(?m)^[ \t]*if \(RefusePreviewBirth\(entry, PreviewCapRefusal\(\)\)\) return null;[ \t]*\r?$')
$birthWindow = $birthCode.IndexOf('CreateAndInitializeOwnedPet(')
Assert-True ($birthLookup -ge 0 -and $birthGuard.Success -and $birthGuard.Index -gt $birthLookup -and $birthWindow -gt $birthGuard.Index) (
    'preview births: OpenBornTickPet refuses an over-cap preview after the entry lookup and before allocating its window')
Assert-True ($hpaHandleRemove -cmatch '_startUp\.RemovePackPreview\(id\)' -and $hpaHandleRemove -cnotmatch 'RemovePetInstance' -and
    (Get-MethodBody $hpaHost 'public void Remove()' $hpaStops) -cmatch '_startUp\.RemoveSinglePreview\(pet, _previewId\)' -and
    $hpaBridge -cmatch 'new PackPreviewHandle\(_startUp, _host, pet, previewId\)' -and $hpaBridge -cnotmatch 'new PreviewHandle\(') (
    "host-pack-abi: a pack preview's handle removes by namespace, never the one window it was handed (WITNESS: the single preview's Remove goes by its registry entry too, N-host-pack-abi-01)")
Assert-True ($hpaPacks -cmatch 'tickPacks\.StagePreviewMember = \(scope, key\) => previewPacks\.Stage\(registry, scope, key, PreviewScaleFactor\(\),' -and
    'catch { registry.DropIfUnused(entry); throw; }' -cnotmatch 'catch \{ previewPacks\.Close\(id\); registry\.DropIfUnused\(entry\); throw; \}') (
    "host-pack-abi: the app's binding stages a preview's members from the preview namespaces (WITNESS: the single preview's catch does not satisfy the pack's)")

# Companion Studio's pack report window (the review of Studio's pack import, items 1, 4 and 5). No headless self-test
# builds the WPF window, so the shape is pinned: picking another member forgets the file the previous one was saved to
# before the editor takes the new text (the F157 guard OnInstalledPicked keeps), a refused member and a pack with no
# prepared main member leave an empty editor with nothing to save rather than the previous document, a pack with no
# members states its error once, and the withheld single install's tooltip shows on the disabled button.
$hpaStudioStops = @("`n        private ", "`n        internal ", "`n        public ")
$hpaPicked = Get-MethodBody $petStudioWindowCode 'private void OnPackMemberPicked()' $hpaStudioStops
$hpaLoad = Get-MethodBody $petStudioWindowCode 'private void LoadPackReport(PackConversionResult result, PackConversionOptions options, string title)' $hpaStudioStops
$hpaClear = Get-MethodBody $petStudioWindowCode 'private void ClearPackDocument()' $hpaStudioStops
Assert-True ($hpaPicked.Length -gt 0 -and $hpaLoad.Length -gt 0 -and $hpaClear.Length -gt 0) 'host-pack-abi: the pack report window methods could be sliced out'
$hpaFirstReturn = $hpaPicked.IndexOf('return;', $hpaPicked.IndexOf('PackMemberDisposition.Prepared'))
Assert-True ($hpaPicked.IndexOf('_openedPath = null;') -ge 0 -and
    $hpaPicked.IndexOf('_openedPath = null;') -lt $hpaPicked.IndexOf('SetEditorText(member.EmittedXml);') -and
    $hpaPicked.IndexOf('ClearPackDocument();') -ge 0 -and $hpaPicked.IndexOf('ClearPackDocument();') -lt $hpaFirstReturn) (
    'host-pack-abi: picking another pack member forgets the saved path before the editor takes it, and a refused member clears the editor')
Assert-True ($hpaLoad.IndexOf('ClearPackDocument();') -ge 0 -and
    $hpaLoad.IndexOf('ClearPackDocument();') -lt $hpaLoad.IndexOf('foreach (PackMemberConversionResult member in result.Members)') -and
    $hpaLoad -cmatch 'SetStatus\(PackStatusPrefix\(\) \+ "It has no members to open\."\);' -and $hpaLoad -cnotmatch 'result\.Error \?\?' -and
    'SetStatus(PackStatusPrefix() + (result.Error ?? ""));' -cmatch 'result\.Error \?\?') (
    'host-pack-abi: a pack report clears the previous document before its rows, and a pack with no members states its error once (WITNESS: the old status line matches the pattern)')
Assert-True ($hpaLoad -cmatch 'ToolTipService\.SetShowOnDisabled\(_installButton, true\);') (
    "host-pack-abi: the withheld single install's tooltip shows on its disabled button")
Assert-True ($hpaClear -cmatch 'SetEditorText\(""\);' -and $hpaClear -cmatch '_openedPath = null;' -and $hpaClear -cmatch '_saveButton\.IsEnabled = false;') (
    'host-pack-abi: an empty pack document has no text, no file it came from and nothing to save')

# ---- lane feature/shimeji-host-wav ----
# A TICK CLIP'S DECLARED FORMAT REACHES THE DECODER. The validator proves a clip's bytes are the format its document
# declares, staging carries the declaration with the bytes (TickClipAudio), and --shimeji-window-selftest and
# --audio-selftest grade the two sides of AppTickAudio. AppTickAudio.Play itself needs the app's live audio output, which
# no headless self-test opens, so its body must hand the declared format through to PlayClip, never a constant; the
# WITNESS shows the pattern tells the two apart.
$hwAudio = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Shimeji\TickAudio.cs') -Raw)
$hwPlay = Get-MethodBody $hwAudio 'public bool Play(string owner, byte[] audio, bool wav, double gain)' @("`n        public ", "`n        internal ", "`n        private ")
Assert-True ($hwPlay.Length -gt 0) 'shimeji-host-wav: AppTickAudio.Play was located'
Assert-True ('output.PlayClip(owner, audio, wav, volume)' -cmatch '\.PlayClip\(owner, audio, wav, volume\)' -and
    'output.PlayClip(owner, audio, false, volume)' -cnotmatch '\.PlayClip\(owner, audio, wav, volume\)' -and
    $hwPlay -cmatch '\.PlayClip\(owner, audio, wav, volume\)' -and $hwPlay -cnotmatch '\.PlayClip\(owner, audio, (true|false),') (
    'shimeji-host-wav: a tick clip reaches the audio output with the format its document declared (WITNESS: a constant format does not match)')

# ---- burndown/remembrance-1 ----
# WHISPER-CLI ENDS WITH THE APP (N-audit-1106-041). A self-test never spawns a child, and the property is what Windows does
# to a job's processes when its last handle closes, so this asserts the ORDER in RunWhisper's source: the job is taken in
# a using straight after Process.Start and before the wait, and the job carries the kill-on-close flag. A check that the
# class merely exists would pass the regression that stops attaching it.
$rbTranscriber = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'modules\Remembrance\Transcriber.cs') -Raw)
$rbRun = Get-MethodBody $rbTranscriber 'private static string RunWhisper('
Assert-True ($rbRun.Length -gt 0) 'remembrance-1: RunWhisper was located'
# Since N-cxr-w1-02 the start and the attach go through Transcriber.StartChild and Transcriber.AttachJob (seams the
# module self-test uses to have the job refused); their defaults are asserted here, and what a refusal does is asserted by
# --module-selftest=remembrance, which this order check cannot see.
$rbStart = $rbRun.IndexOf('using (Process proc = StartChild(psi))', [StringComparison]::Ordinal)
$rbJob = $rbRun.IndexOf('using (IDisposable job = AttachJob(proc))', [StringComparison]::Ordinal)
$rbWait = $rbRun.IndexOf('proc.WaitForExit(', [StringComparison]::Ordinal)
Assert-True ($rbStart -ge 0 -and $rbJob -gt $rbStart -and $rbWait -gt $rbJob -and
    $rbRun.Substring($rbStart, $rbJob - $rbStart) -cmatch '^using \(Process proc = StartChild\(psi\)\)\s*$' -and
    $rbTranscriber -cmatch 'internal static Func<ProcessStartInfo, Process> StartChild = Process\.Start;' -and
    $rbTranscriber -cmatch 'internal static Func<Process, IDisposable> AttachJob = WhisperJob\.TryAttach;') (
    'remembrance-1: whisper-cli is put in its kill-on-close job straight after it starts and before the wait')
Assert-True ($rbTranscriber -cmatch 'JobObjectLimitKillOnJobClose = 0x00002000;' -and
    $rbTranscriber -cmatch 'limits\.BasicLimitInformation\.LimitFlags = JobObjectLimitKillOnJobClose;') (
    'remembrance-1: the whisper job ends its processes when its last handle closes')

# ---- burndown/w2-fortunes-1 ----
# THE EMBEDDING SESSION IS BUILT WITH THE CAPPED OPTIONS (N-audit-1106-018). The session ran on ONNX Runtime's defaults,
# an intra-op pool of every physical core, so a cold warm took the user's whole CPU. --module-selftest=fortunes asserts
# the values Embedder.CreateSessionOptions returns; ORT has no way to read options back off a session, so that
# EnsureLoaded HANDS them to the session is asserted here, as the argument, with the one-argument form (the defaults)
# absent from the file. The WITNESS shows the pattern tells the two forms apart.
$w2fEmbedder = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'modules\Fortunes\engine\Embedder.cs') -Raw)
$w2fLoad = Get-MethodBody $w2fEmbedder 'private void EnsureLoaded()' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($w2fLoad.Length -gt 0) 'w2-fortunes-1: Embedder.EnsureLoaded was located'
Assert-True ('new InferenceSession(_modelPath)' -cmatch 'new InferenceSession\([^,()]*\)' -and
    'new InferenceSession(_modelPath, options)' -cnotmatch 'new InferenceSession\([^,()]*\)' -and
    $w2fLoad -cmatch '(?s)using \(SessionOptions options = CreateSessionOptions\(\)\)\s*session = new InferenceSession\(_modelPath, options\);' -and
    $w2fEmbedder -cnotmatch 'new InferenceSession\([^,()]*\)') (
    'w2-fortunes-1: the embedder builds its session with the capped options')
# ---- burndown/w2-host-1 ----
# A RELOAD RESPAWNS ONLY THE PETS THE USER CHOSE (N-audit-1106-028). A companion born this session (Breed) is not in the
# saved mix; counted as a pet to respawn, it was removed, respawned as a chosen pet and persisted, so it came back at
# every launch. StartUp needs a live desktop no headless self-test has, so the COUNT and the REMOVAL are pinned here,
# each with its old shape absent (WITNESS: the old count line matches the absent pattern).
$w2Reload = Get-MethodBody $startUpCodeHost 'internal CompanionReloadOutcome ReloadPetType(string id, out int reloaded, out string error)' @("`n        private ", "`n        internal ", "`n        public ")
$w2Chosen = Get-MethodBody $startUpCodeHost 'private bool RemoveOneChosenPet(string id)' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($w2Reload.Length -gt 0 -and $w2Chosen.Length -gt 0) 'w2-host-1: ReloadPetType and RemoveOneChosenPet were located'
$w2OldCount = '                if (string.Equals(petId, target, StringComparison.OrdinalIgnoreCase)) live++;'
Assert-True ($w2Reload -cmatch 'if \(bornPets\.Contains\(pet\)\) born\+\+;\s*else live\+\+;' -and
    $w2Reload -cnotmatch 'StringComparison\.OrdinalIgnoreCase\)\) live\+\+;' -and
    $w2OldCount -cmatch 'StringComparison\.OrdinalIgnoreCase\)\) live\+\+;') (
    'w2-host-1: a reload counts the chosen pets of the type apart from the born ones (WITNESS: the old count line matches)')
$w2Skip = $w2Chosen.IndexOf('if (pet == null || bornPets.Contains(pet)) continue;', [StringComparison]::Ordinal)
Assert-True ($w2Reload -cmatch 'for \(int i = 0; i < live; i\+\+\) RemoveOneChosenPet\(target\);' -and
    $w2Reload -cnotmatch 'RemoveOnePet\(' -and
    $w2Skip -ge 0 -and $w2Skip -lt $w2Chosen.IndexOf('return KillSheep(pet);', [StringComparison]::Ordinal)) (
    'w2-host-1: a reload removes only chosen pets, passing over the born ones')
# With only born companions up, the new file is staged to displace the cached parse and nothing is removed or persisted.
$w2Staged = $w2Reload.IndexOf('registry.Add(target, stagedXml, stagedAnimations);', [StringComparison]::Ordinal)
$w2BornOnly = $w2Reload.IndexOf('if (live == 0)', $w2Staged + 1, [StringComparison]::Ordinal)
Assert-True ($w2Staged -ge 0 -and $w2BornOnly -gt $w2Staged -and
    $w2BornOnly -lt $w2Reload.IndexOf('reloadInProgress = true;', [StringComparison]::Ordinal) -and
    $w2Reload.Substring($w2BornOnly) -cmatch '^if \(live == 0\)\s*\{\s*AddDebugInfo\([^;]*;\s*return CompanionReloadOutcome\.NothingOnScreen;') (
    'w2-host-1: with only born companions up a reload stages the file and returns before removing anything')

# A FAILED 'USE THIS COMPANION' PUTS THE SPAWN TIMER BACK (N-audit-1106-029). The catch re-armed "A" whatever had
# happened, so a failure before any pet closed spawned the whole saved mix again on top of the pets on screen. "A" is
# re-armed only once CloseAllPetsImmediate has run; otherwise the timer's own Tag, Interval and Enabled come back, taken
# before timer1.Stop(). ORDER and CONDITION are asserted, and the old unconditional re-arm is absent.
$w2Use = Get-MethodBody $startUpCodeHost 'public bool LoadNewXMLFromString(string strXml, bool fromPack)' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($w2Use.Length -gt 0) 'w2-host-1: LoadNewXMLFromString was located'
$w2Taken = $w2Use.IndexOf('object oldTimerTag = timer1.Tag;', [StringComparison]::Ordinal)
$w2Stop = $w2Use.IndexOf('timer1.Stop();', [StringComparison]::Ordinal)
$w2Catch = $w2Use.IndexOf('catch (Exception ex)', [StringComparison]::Ordinal)
Assert-True ($w2Taken -ge 0 -and $w2Stop -gt $w2Taken -and $w2Catch -gt $w2Stop -and
    $w2Use.Substring(0, $w2Catch) -cmatch 'CloseAllPetsImmediate\(\);\s*petsClosed = true;') (
    "w2-host-1: Use takes the spawn timer's state before it stops it, and marks the pets closed right after closing them")
$w2OldRearm = "stagedXml.Dispose();`n                timer1.Tag = `"A`";`n                timer1.Start();"
Assert-True ($w2Catch -gt 0 -and
    $w2Use.Substring($w2Catch) -cmatch 'if \(petsClosed\)\s*\{\s*spawnPlan = null;\s*spawnPlanIndex = 0;\s*timer1\.Tag = "A";' -and
    $w2Use.Substring($w2Catch) -cmatch '\}\s*else\s*\{\s*timer1\.Tag = oldTimerTag;\s*timer1\.Interval = oldTimerInterval;\s*timer1\.Enabled = oldTimerEnabled;' -and
    $w2Use.Substring($w2Catch) -cnotmatch 'stagedXml\.Dispose\(\);\s*timer1\.Tag = "A";' -and
    $w2OldRearm -cmatch 'stagedXml\.Dispose\(\);\s*timer1\.Tag = "A";') (
    'w2-host-1: a failed Use re-arms the startup spawn only once every pet was closed (WITNESS: the old re-arm matches)')
# ---- burndown/w2-packaging-ci-1 ----
# THE RELEASE TESTS THE BUILD IT PUBLISHES (N-audit-1106-034). release.yml built, signed and published on a v* tag without
# running one test, and nothing tied it to a green build.yml run. Sliced per step like the RA-002 check under the
# burn/scripts-pack anchor, comment lines dropped so the step's own explanation cannot satisfy it: the test step must call
# the runners by their real invocations, carry no if: or continue-on-error that could skip or excuse it, and sit AFTER the
# MSI step and BEFORE the step that hashes the assets (an ORDER, so a test step moved below the upload fails here).
$w2pReleaseSteps = @([regex]::Split((Get-Content -LiteralPath (Join-Path $repoRoot '.github\workflows\release.yml') -Raw),
    '(?m)^      - name:') | Select-Object -Skip 1 | ForEach-Object { $_ -replace '(?m)^[ \t]*#.*$', '' })
$w2pStepAt = @{}
$w2pStepHits = 0
for ($w2pIndex = 0; $w2pIndex -lt $w2pReleaseSteps.Count; $w2pIndex++) {
    foreach ($w2pName in @('Install WiX and build the MSI', 'Remove the signing certificate from the runner',
                           'Test the build being released', 'Assemble release assets and checksums')) {
        if ($w2pReleaseSteps[$w2pIndex] -cmatch ('\A ' + [regex]::Escape($w2pName) + '\r?\n')) { $w2pStepAt[$w2pName] = $w2pIndex; $w2pStepHits++ }
    }
}
# Once EACH: a second step reusing a name would let the ORDER below judge whichever copy came last.
Assert-True ($w2pStepAt.Count -eq 4 -and $w2pStepHits -eq 4) (
    "w2-packaging-ci-1: release.yml's MSI, scrub, test and assemble steps were located once each (found $($w2pStepAt.Count) in $w2pStepHits)")
$w2pTestStep = $w2pReleaseSteps[$w2pStepAt['Test the build being released']]
Assert-True (($w2pTestStep -cmatch '(?m)^          try \{ \$output = @\(& \.\\tests\\Invoke-SelfTests\.ps1 -ExecutablePath \$exe -OutputRoot \$outputRoot(?: -UseCiInheritedEnvironment)?\) \}') -and
    ($w2pTestStep -cmatch "(?m)^            \`$coreOutput = @\(& '\.\\tests\\DesktopAICompanion\.CoreTests\\bin\\Release\\DesktopAICompanion\.CoreTests\.exe'\)") -and
    ($w2pTestStep -cmatch '(?m)^              try \{ \$null = Assert-CoreRegressionSummary \$coreOutput \}') -and
    ($w2pTestStep -cmatch "'tests\\Test-ModuleSelfTests\.ps1'") -and ($w2pTestStep -cmatch "'tests\\runtime-hardening-selftest\.ps1'") -and
    ($w2pTestStep -cmatch '(?m)^            throw "\$\(\$failures\.Count\) failure\(s\) in the build being released')) (
    'w2-packaging-ci-1: release test step runs core tests, self-tests, module self-tests and invariants, and throws on a failure')
# Assert runner presence first so losing the entire call keeps its original missing-suite diagnostic.
Assert-True (Test-CiStepLine $ciReleaseSteps 'Test the build being released' $ciRunLine) (
    'release.yml requests the inherited environment in the product self-test step')
Assert-True ($w2pReleaseSteps[$w2pStepAt['Remove the signing certificate from the runner']] -cmatch '(?m)^        if: ') (
    'w2-packaging-ci-1: WITNESS the step-key pattern matches the scrub step''s if:')
Assert-True ($w2pTestStep -cnotmatch '(?m)^        (if|continue-on-error): ') (
    'w2-packaging-ci-1: release test step has no if: or continue-on-error to skip or excuse it')
Assert-True ($w2pStepAt['Install WiX and build the MSI'] -lt $w2pStepAt['Test the build being released'] -and
    $w2pStepAt['Remove the signing certificate from the runner'] -lt $w2pStepAt['Test the build being released'] -and
    $w2pStepAt['Test the build being released'] -lt $w2pStepAt['Assemble release assets and checksums']) (
    'w2-packaging-ci-1: release tests run after the MSI and the key scrub, before any asset is hashed or published')

# THE SETUP UI'S REPAIR FORCE-COPIES (N-audit-1106-035). The REINSTALLMODE Property row is only a default: the stock
# VerifyReadyDlg Repair button publishes ReinstallMode=ecmus at Ordering 1 and closes at 3, so the override must be a
# second ReinstallMode publish at 2 whose value carries the a. packaging\Test-MsiSurface.ps1 judges the BUILT table; this
# is the source half, which the local gate reaches without building an MSI. Parsed as XML, not regexed.
$w2pWxs = [xml](Get-Content -LiteralPath (Join-Path $repoRoot 'installer\DesktopAICompanion.wxs') -Raw)
$w2pWxsNs = New-Object System.Xml.XmlNamespaceManager($w2pWxs.NameTable)
$w2pWxsNs.AddNamespace('w', 'http://wixtoolset.org/schemas/v4/wxs')
$w2pRepairPublish = @($w2pWxs.SelectNodes("//w:UI/w:Publish[@Dialog='VerifyReadyDlg' and @Control='Repair' and @Event='ReinstallMode']", $w2pWxsNs))
Assert-True ($w2pRepairPublish.Count -eq 1 -and $w2pRepairPublish[0].GetAttribute('Value') -clike '*a*' -and
    $w2pRepairPublish[0].GetAttribute('Order') -ceq '2' -and $w2pRepairPublish[0].GetAttribute('Condition') -ceq 'OutOfDiskSpace <> 1') (
    "w2-packaging-ci-1: the setup UI's Repair button publishes a force-copy ReinstallMode at Order 2 (found $($w2pRepairPublish.Count))")

# THE MODULE PUBLISH COMMITS ITS OWN TWO PATHS, AND ONLY WHEN THEY CHANGED (N-audit-1106-263). A bare `git commit` took the
# whole index into 'chore(modules): publish', and threw on a re-run that had nothing new to commit. No check may run
# New-ModulePublish.ps1 (it writes modules-dist\ and catalog.json), so this is the source half, comment-stripped. Since the
# master merge of 905c03b9 the commit is master's Invoke-ModulePayloadCommit (Test-ModulePublishCommit.ps1 runs it against a
# synthetic repository), so the slice is that function: the staged-paths question comes first, an empty answer returns
# before the commit (ORDER), the commit names $paths after `--`, and the old bare form is gone from the whole file
# (WITNESS: the absence pattern matches that form).
$w2pPublish = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'packaging\New-ModulePublish.ps1') -Raw)
$w2pCommitFn = Get-MethodBody $w2pPublish 'function Invoke-ModulePayloadCommit(' @("`n}")
$w2pStagedAt = $w2pCommitFn.IndexOf("`$changes = @(Invoke-Git (@('-C', `$Repository, 'diff', '--cached', '--name-only', '--') + `$paths)", [StringComparison]::Ordinal)
$w2pSkipAt = $w2pCommitFn.IndexOf('if ($changes.Count -eq 0) { return $false }', [StringComparison]::Ordinal)
$w2pCommitAt = $w2pCommitFn.IndexOf("Invoke-Git (@('-C', `$Repository, 'commit', ", [StringComparison]::Ordinal)
Assert-True ($w2pCommitFn.Length -gt 0 -and $w2pStagedAt -gt 0 -and $w2pSkipAt -gt $w2pStagedAt -and $w2pCommitAt -gt $w2pSkipAt) (
    'w2-packaging-ci-1: the module publish commits only when its two paths have staged changes, asked first')
$w2pCommitTail = "'-m', `$Subject, '-m', `$Body, '--') + `$paths) 'git commit payload'"
Assert-True ($w2pCommitAt -gt 0 -and $w2pCommitFn.Substring($w2pCommitAt) -cmatch ('\A[^\r\n]*' + [regex]::Escape($w2pCommitTail))) (
    'w2-packaging-ci-1: the module publish commit names its two paths after --, not the whole index')
Assert-True (("Invoke-Git @('commit', '-q', '-m'" -cmatch "Invoke-Git @\('commit'") -and $w2pPublish -cnotmatch "Invoke-Git @\('commit'") (
    'w2-packaging-ci-1: no bare whole-index commit is left in the module publish (WITNESS: the pattern matches that form)')
# ---- burndown/w2-tests-scripts-1 ----
# EVERY CORETESTS GROUP AND EVERY AGENTBROKER CHECK CLASS IS REGISTERED (N-audit-1106-054). The gate reads only the exit code
# of DesktopAICompanion.CoreTests.exe and of each AgentBroker harness, so deleting one Run("...", TestX) line or one
# XChecks.Run(...) call left every check green: the group still compiled and simply never ran. A pinned floor would need a
# deliberate edit for every added group; this asks the question directly instead. A group method is any parameterless
# static void Test*() in the CoreTests sources, and it must be named by a Run("<name>", <method>) registration. A check class
# is any static class *Checks in an AgentBroker.*.Tests folder, and some OTHER file of that folder must call one of its
# Run* entry points (its own file calling itself is no registration). A group or class deleted whole is a deliberate edit
# and is not what this catches.
$w2CoreSource = (@(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'tests\DesktopAICompanion.CoreTests') -Filter '*.cs' -File |
    Sort-Object Name | ForEach-Object { Remove-LineComments (Get-Content -LiteralPath $_.FullName -Raw) })) -join "`n"
# F-R1: an isolation failure still makes the executable exit 1 if the other groups run afterwards.
# Check Main's order and the condition on the call, including its return after either outcome.
$coreMain = Get-MethodBody $w2CoreSource 'private static int Main()'
$coreIsolationOrder = '\Aprivate static int Main\(\)\s*\{\s*' +
    'Run\("AppPaths CoreTests data root isolation",\s*TestCurrentDataRootIsolation\);\s*' +
    'if\s*\(\s*Failures\.Count\s*==\s*0\s*\)\s*(?:RunRegressionGroups\(\);|\{\s*RunRegressionGroups\(\);\s*\})\s*' +
    'return\s+ReportResult\(\);\s*\}\s*\z'
Assert-True ($coreMain -cmatch $coreIsolationOrder) 'F-R1: CoreTests runs regression groups only after the isolation guard succeeds'
$w2CoreGroups = @([regex]::Matches($w2CoreSource, '(?m)^\s*(?:private |internal |public )?static void (Test\w+)\(\)') |
    ForEach-Object { $_.Groups[1].Value })
$w2CoreRegistered = @([regex]::Matches($w2CoreSource, '(?m)^\s*Run\("[^"\r\n]+", (Test\w+)\);') | ForEach-Object { $_.Groups[1].Value })
$w2CoreUnregistered = @($w2CoreGroups | Where-Object { $w2CoreRegistered -cnotcontains $_ })
Assert-True ($w2CoreGroups.Count -gt 0 -and $w2CoreRegistered.Count -gt 0) (
    "w2-tests-scripts-1: the CoreTests group methods and their Run registrations were found ($($w2CoreGroups.Count) and $($w2CoreRegistered.Count))")
Assert-True ($w2CoreUnregistered.Count -eq 0 -and @(@('TestW2WitnessGroup') | Where-Object { $w2CoreRegistered -cnotcontains $_ }).Count -eq 1) (
    'w2-tests-scripts-1: every CoreTests group method is registered in Main''s Run list (WITNESS: an unregistered name is reported)' +
    $(if ($w2CoreUnregistered.Count) { ' -- not registered: ' + ($w2CoreUnregistered -join ', ') } else { '' }))
# A class is also called once per focused --*-only switch in some harnesses (AgentBroker.Core.Tests runs each check class
# from its own switch AND from the default run the gate uses), so "called somewhere" alone misses a deleted default-run
# call. The CALL SITES are therefore also floored, pinned to the count the harnesses carry today, as
# tests\Invoke-ShimejiConvertChecks.ps1 pins $shimejiSuiteFloor: deleting one fails here and has to be a deliberate edit of
# this number, while adding one costs nothing.
# 118 -> 234 in the step 11 merge of master 905c03b9, whose AgentBroker harnesses carry 234 call sites (measured).
# 234 -> 278 after the AgentBroker 2.1.0 release (marathon-1201 release-210, Codex L3 review of 534ec0da): the harnesses
# had grown to 276 call sites under a floor of 234, so deleting the default AcceptedIncomingChecks.Run(root) beside its
# focused switch still passed and its mutation case could only SURVIVE. The two AgentGuideEndpointChecks entry points
# renamed RunContract and RunServedAsync add two; 278 measured on this tree.
$w2BrokerCallSiteFloor = 278
$w2BrokerClasses = 0
$w2BrokerCallSites = 0
$w2BrokerUnrun = New-Object 'Collections.Generic.List[string]'
function Get-W2CheckClassCalls([string] $ClassName, [string[]] $OtherTexts) {
    $calls = 0
    foreach ($text in $OtherTexts) { $calls += [regex]::Matches($text, '\b' + [regex]::Escape($ClassName) + '\.Run\w*\(').Count }
    return $calls
}
function Test-W2CheckClassCalled([string] $ClassName, [string[]] $OtherTexts) {
    return ((Get-W2CheckClassCalls $ClassName $OtherTexts) -gt 0)
}
foreach ($w2Dir in @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'tests') -Directory -Filter 'AgentBroker.*.Tests')) {
    $w2Texts = @{}
    foreach ($w2File in @(Get-ChildItem -LiteralPath $w2Dir.FullName -Filter '*.cs' -File)) {
        $w2Texts[$w2File.Name] = Remove-LineComments (Get-Content -LiteralPath $w2File.FullName -Raw)
    }
    foreach ($w2Name in @($w2Texts.Keys)) {
        foreach ($w2Class in [regex]::Matches($w2Texts[$w2Name], '(?m)^\s*(?:internal |public )?static class (\w+Checks)\b')) {
            $w2BrokerClasses++
            $w2Others = @($w2Texts.Keys | Where-Object { $_ -cne $w2Name } | ForEach-Object { $w2Texts[$_] })
            $w2Calls = Get-W2CheckClassCalls $w2Class.Groups[1].Value $w2Others
            $w2BrokerCallSites += $w2Calls
            if ($w2Calls -eq 0) { $w2BrokerUnrun.Add($w2Dir.Name + '\' + $w2Class.Groups[1].Value) }
        }
    }
}
Assert-True ($w2BrokerClasses -gt 0) "w2-tests-scripts-1: the AgentBroker harnesses' check classes were found ($w2BrokerClasses)"
Assert-True ($w2BrokerUnrun.Count -eq 0 -and (Test-W2CheckClassCalled 'W2WitnessChecks' @('W2WitnessChecks.RunAsync(check);')) -and
    -not (Test-W2CheckClassCalled 'W2WitnessChecks' @('// W2WitnessChecks is not called here', 'OtherW2WitnessChecks.Run(root);'))) (
    'w2-tests-scripts-1: every AgentBroker check class is run from another file of its harness (WITNESS: a call is seen, a mention or a longer name is not)' +
    $(if ($w2BrokerUnrun.Count) { ' -- never run: ' + ($w2BrokerUnrun -join ', ') } else { '' }))
Assert-True ($w2BrokerCallSites -ge $w2BrokerCallSiteFloor) (
    "w2-tests-scripts-1: the AgentBroker harnesses keep at least the $w2BrokerCallSiteFloor check-class call sites they carry today" +
    $(if ($w2BrokerCallSites -lt $w2BrokerCallSiteFloor) { " -- found $w2BrokerCallSites; a registration was deleted, or this floor needs a deliberate edit" } else { " (found $w2BrokerCallSites)" }))

# THE STAND-DOWN A/B DRIVER DELETES ONLY ITS OWN RUN FOLDER (N-audit-1106-052). After a clean sweep it deleted -WorkRoot
# recursively, so a -WorkRoot naming an existing folder lost everything in it. Asserted as ARGUMENTS and ORDER: the one
# recursive Directory.Delete takes $runRoot; $runRoot is a fresh standdown-ab-<guid> child made without -Force (which
# refuses an existing folder); each per-arm data root sits under $runRoot; and the leaf-and-parent check precedes the delete.
$w2Ab = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\fullscreen-standdown-probe\standdown-ab.ps1') -Raw)
Assert-True ($w2Ab.Length -gt 0) 'w2-tests-scripts-1: standdown-ab.ps1 was read'
$w2AbDeletes = @([regex]::Matches($w2Ab, '\[IO\.Directory\]::Delete\(([^,]+),') | ForEach-Object { $_.Groups[1].Value.Trim() })
$w2AbRemoves = @([regex]::Matches($w2Ab, 'Remove-Item\b[^\r\n}]*-Recurse[^\r\n}]*') | ForEach-Object { $_.Value })
$w2AbGuard = $w2Ab.IndexOf('(Split-Path -Leaf $runRoot) -cnotmatch ''^standdown-ab-[0-9a-f]{32}$''', [StringComparison]::Ordinal)
$w2AbDeleteAt = $w2Ab.IndexOf('[IO.Directory]::Delete($runRoot, $true)', [StringComparison]::Ordinal)
Assert-True ($w2AbDeletes.Count -eq 1 -and $w2AbDeletes[0] -ceq '$runRoot' -and
    $w2AbRemoves.Count -eq 1 -and @($w2AbRemoves | Where-Object { $_ -cnotmatch '-Force \$root\s*$' }).Count -eq 0 -and
    $w2Ab -cmatch '(?m)^\s*\$root = Join-Path \$runRoot \("dataroot-" \+ \$arm\)' -and
    @([regex]::Matches('try { [IO.Directory]::Delete($WorkRoot, $true) }', '\[IO\.Directory\]::Delete\(([^,]+),') | ForEach-Object { $_.Groups[1].Value }) -cne '$runRoot') (
    'w2-tests-scripts-1: the A/B driver recursively deletes only its own run folder and the data roots under it (WITNESS: a delete of $WorkRoot is told apart)' +
    " (deletes: $($w2AbDeletes -join ', '))")
Assert-True ($w2Ab -cmatch '(?m)^\$runRoot = Join-Path \$WorkRoot \(''standdown-ab-'' \+ \[Guid\]::NewGuid\(\)\.ToString\(''N''\)\)\r?$' -and
    $w2Ab -cmatch '(?m)^New-Item -ItemType Directory -Path \$runRoot \| Out-Null\r?$' -and
    $w2AbGuard -ge 0 -and $w2AbDeleteAt -gt $w2AbGuard) (
    "w2-tests-scripts-1: the A/B driver's run folder is a fresh standdown-ab-<guid> child, and its leaf is checked before the delete (guard at $w2AbGuard, delete at $w2AbDeleteAt)")

# THE GATE TRIES MODULE DISCOVERY AND PUBLISH FRESHNESS SEPARATELY (N-audit-1106-351). One try held both, so a discovery
# failure skipped the freshness check and was reported under the freshness script's name. Each call must be the only
# statement of its own try, whose catch names that script.
$w2Gate = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\run-gate.ps1') -Raw)
$w2GateDiscovery = '(?m)^\s*try \{ & \(Join-Path \$repoRoot ''tests\\Test-ModuleSourceDiscovery\.ps1''\) \}\r?\n\s*catch \{ \$failures\.Add\(''Test-ModuleSourceDiscovery\.ps1: '' \+ \$_\.Exception\.Message\) \}'
$w2GateFreshness = '(?m)^\s*try \{ & \(Join-Path \$repoRoot ''packaging\\Test-ModulePublishFreshness\.ps1''\) \}\r?\n\s*catch \{ \$failures\.Add\(''Test-ModulePublishFreshness\.ps1: '' \+ \$_\.Exception\.Message\) \}'
$w2GateMerged = "    try {`n        & (Join-Path `$repoRoot 'tests\Test-ModuleSourceDiscovery.ps1')`n        & (Join-Path `$repoRoot 'packaging\Test-ModulePublishFreshness.ps1')`n    }`n    catch { `$failures.Add('Test-ModulePublishFreshness.ps1: ' + `$_.Exception.Message) }"
Assert-True ($w2Gate -cmatch $w2GateDiscovery -and $w2Gate -cmatch $w2GateFreshness -and
    $w2GateMerged -cnotmatch $w2GateDiscovery -and $w2GateMerged -cnotmatch $w2GateFreshness) (
    'w2-tests-scripts-1: the gate runs module discovery and publish freshness in separate tries, each failure under its own script name (WITNESS: the shared try does not match)')

# THE DISCOVERY-TIMEOUT CHECKS REMOVE THEIR OWN SCRATCH TREE (N-audit-1106-343). Each run made artifacts\discovery-timeouts\<guid>
# with a NuGet package cache in it, and nothing deleted any of them. ORDER inside the script's finally: the guid-leaf check,
# then the recursive delete of $scratch, and nothing else is deleted recursively.
$w2Dt = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Invoke-DesktopDiscoveryTimeoutChecks.ps1') -Raw)
$w2DtFinally = $w2Dt.IndexOf("`nfinally {", [StringComparison]::Ordinal)
$w2DtGuard = $w2Dt.IndexOf('(Split-Path -Leaf $scratch) -cnotmatch ''^[0-9a-f]{32}$''', [StringComparison]::Ordinal)
$w2DtDelete = $w2Dt.IndexOf('[IO.Directory]::Delete($scratch, $true)', [StringComparison]::Ordinal)
Assert-True ($w2Dt.Length -gt 0 -and $w2DtFinally -ge 0 -and $w2DtGuard -gt $w2DtFinally -and $w2DtDelete -gt $w2DtGuard -and
    @([regex]::Matches($w2Dt, '\[IO\.Directory\]::Delete\(')).Count -eq 1) (
    "w2-tests-scripts-1: the discovery-timeout checks delete their own <guid> scratch tree in their finally, after checking its leaf (finally at $w2DtFinally, guard at $w2DtGuard, delete at $w2DtDelete)")

# THE POKE SASS'S BUBBLE IS THE FALLBACK (N-audit-1106-354). The order check above (offer before '.Say(') passes when the
# condition is inverted, and dropping the ! there silences every poke sass on a default install, where no speech responder
# is registered and the offer returns false. This asserts the CONDITION: the bubble is drawn only when no responder took it.
$w2Sass = [regex]::Match((Remove-LineComments $startUpSource), '(?s)PokeReactions\.RandomSass\(\).*?return;')
$w2SassFallback = '(?m)^\s*if \(Host == null \|\| !Host\.RaiseSpeechRequest\(subject, s\)\) subject\.Say\(s\);'
Assert-True ($w2Sass.Success -and $w2Sass.Value -cmatch $w2SassFallback -and @([regex]::Matches($w2Sass.Value, '\.Say\(')).Count -eq 1 -and
    'if (Host == null || Host.RaiseSpeechRequest(subject, s)) subject.Say(s);' -cnotmatch $w2SassFallback) (
    'w2-tests-scripts-1: the poke sass draws its bubble only when no speech responder took it (WITNESS: the un-negated offer does not match)')

# THE AGENTFLOW TICK WORKER INSPECTS THE COPIED PATH (N-audit-1106-355). The check above asserts the copy exists and that the
# literal 'Inspect(ArgvPath' is absent; a worker reading the live setting any other way passed. Every VsCodeSetup.Inspect
# call in OnTick must take argvPathNow as its path.
$w2Tick = Get-MethodBody (Remove-LineComments $agentFlowSource) 'private void OnTick(' @("`n        private ", "`n        internal ", "`n        public ")
$w2InspectArgs = @([regex]::Matches($w2Tick, 'VsCodeSetup\.Inspect\(\s*([^,)]*)') | ForEach-Object { $_.Groups[1].Value.Trim() })
Assert-True ($w2Tick.Length -gt 0 -and $w2InspectArgs.Count -gt 0 -and @($w2InspectArgs | Where-Object { $_ -cne 'argvPathNow' }).Count -eq 0 -and
    @([regex]::Matches('VsCodeSetup.Inspect(_settings.Get(SettingArgvPath, ""), 200)', 'VsCodeSetup\.Inspect\(\s*([^,)]*)') |
        ForEach-Object { $_.Groups[1].Value.Trim() } | Where-Object { $_ -cne 'argvPathNow' }).Count -eq 1) (
    'w2-tests-scripts-1: every VsCodeSetup.Inspect call in the AgentFlow tick takes the copied argvPathNow (WITNESS: a live settings read is told apart)' +
    " (paths: $($w2InspectArgs -join ', '))")

# THE GATE RUNS THE MUTATION HARNESSES' OWN UNIT TESTS, ALL OF THEM (N-bd-tests-harness-1-01). tests\run_mutation_capture_checks.py
# was called by nothing, so the test_mutation_*.py modules guarded the harnesses only when somebody remembered them. ORDER in
# run-gate.ps1: the runner is called, its exit code is read straight after, and a nonzero exit is added to $failures, all
# before the GATE FAILED summary. And every tests\test_mutation_*.py is named in the runner's list, so a new module cannot
# be written and left out of the gate.
$w2GateCall = $w2Gate.IndexOf("& `$python.Source -X utf8 (Join-Path `$repoRoot 'tests\run_mutation_capture_checks.py') 2>&1", [StringComparison]::Ordinal)
$w2GateExit = $w2Gate.IndexOf('$mutationUnitExit = $LASTEXITCODE', [StringComparison]::Ordinal)
$w2GateAdd = $w2Gate.IndexOf('if ($null -ne $mutationUnitExit -and $mutationUnitExit -ne 0) { $failures.Add("run_mutation_capture_checks.py (exit $mutationUnitExit)") }', [StringComparison]::Ordinal)
$w2GateSummary = $w2Gate.IndexOf('Write-Host "GATE FAILED:"', [StringComparison]::Ordinal)
Assert-True ($w2GateCall -ge 0 -and $w2GateExit -gt $w2GateCall -and $w2GateAdd -gt $w2GateExit -and $w2GateSummary -gt $w2GateAdd -and
    $w2Gate.Substring($w2GateCall, $w2GateExit - $w2GateCall) -cnotmatch '\$LASTEXITCODE|\r?\n\s*&') (
    "w2-tests-scripts-1: the gate runs run_mutation_capture_checks.py and fails on its exit code before the summary (call at $w2GateCall, exit read at $w2GateExit, failure at $w2GateAdd, summary at $w2GateSummary)")
$w2MutationRunner = Get-Content -LiteralPath (Join-Path $repoRoot 'tests\run_mutation_capture_checks.py') -Raw
$w2MutationListed = @([regex]::Matches($w2MutationRunner, '(?m)^\s*"(test_mutation_\w+)",') | ForEach-Object { $_.Groups[1].Value })
$w2MutationModules = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'tests') -Filter 'test_mutation_*.py' -File | ForEach-Object { $_.BaseName })
$w2MutationUnlisted = @($w2MutationModules | Where-Object { $w2MutationListed -cnotcontains $_ })
Assert-True ($w2MutationModules.Count -gt 0 -and $w2MutationUnlisted.Count -eq 0 -and @(@('test_mutation_w2_witness') | Where-Object { $w2MutationListed -cnotcontains $_ }).Count -eq 1) (
    "w2-tests-scripts-1: run_mutation_capture_checks.py names every tests\test_mutation_*.py module ($($w2MutationModules.Count); WITNESS: an unlisted name is reported)" +
    $(if ($w2MutationUnlisted.Count) { ' -- not run: ' + ($w2MutationUnlisted -join ', ') } else { '' }))

# ---- burndown/w3-host-1 ----
# THE RESOURCE SOAK RUNS A TICK COMPANION EVERY CYCLE (N-shimeji-1106-04). The churn's pet step builds a CLASSIC form, so
# tick companions, their windows and their clip decoding ran under no leak soak. The step itself is proved working by
# --shimeji-window-selftest ("resource churn: the tick step ..."); the soak is not a gate step, so what is pinned here is
# that the churn keeps calling it: ORDER inside RunCycle (the call, its failure thrown, its counter, all before the settled
# sample), and the driver requiring the counter, which it then holds equal to the cycle count like every other step's.
$w3ProgramCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Program.cs') -Raw)
$w3RunCycle = Get-MethodBody $w3ProgramCode 'private void RunCycle(int cycle)' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($w3RunCycle.Length -gt 0) 'w3-host-1: RuntimeResourceChurn.RunCycle was located'
$w3TickCall = $w3RunCycle.IndexOf('string tickFailure = Shimeji.ShimejiWindowSelfTest.RunResourceChurnTickCycle(tickAudio, cycle);', [StringComparison]::Ordinal)
$w3TickThrow = $w3RunCycle.IndexOf('if (tickFailure != null)', [Math]::Max(0, $w3TickCall), [StringComparison]::Ordinal)
$w3TickCount = $w3RunCycle.IndexOf('tickCompanionCycles++;', [Math]::Max(0, $w3TickThrow), [StringComparison]::Ordinal)
$w3Settled = $w3RunCycle.IndexOf('SettleAndSample(out sg, out su, out sh);', [StringComparison]::Ordinal)
$w3SoakDriver = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\runtime-resource-soak.ps1') -Raw)
Assert-True ($w3TickCall -ge 0 -and $w3TickThrow -gt $w3TickCall -and $w3TickCount -gt $w3TickThrow -and $w3Settled -gt $w3TickCount -and
    $w3SoakDriver -cmatch "foreach \(\`$expected in @\([^)]*'tickCompanionCycles'\)\)") (
    "w3-host-1: every churn cycle runs the tick-companion step, fails on its failure and counts it before the settled sample, and the soak driver requires its counter (call at $w3TickCall, count at $w3TickCount, settled at $w3Settled)")

# THREE CLASSIC-ENGINE CONDITIONS a headless self-test cannot reach (they need a classic pet moving on a live desktop), each
# asserted as its CONDITION or ARGUMENT with the old shape absent, and a WITNESS that the old shape is what the pattern
# would have caught. N-audit-1106-226: a sequence action of 'Flip' loads (the validator compares ignoring case) and must
# flip. N-audit-1106-227: a RISING pet never takes another companion's window ("Sheep") as a ceiling, while a falling one
# still lands on it. N-audit-1106-224: a right-side window grip is pinned with the sprite's full width, not the form's,
# which the colour-key clip narrows.
$w3FormCode = Remove-LineComments $formPetSource
$w3Rise = Get-MethodBody $w3FormCode 'private WindowTopHit RiseDetect(double y, SpriteInsets ins)' @("`n        private ", "`n        internal ", "`n        public ")
$w3Fall = Get-MethodBody $w3FormCode 'private WindowTopHit FallDetect(double y)' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($w3Rise.Length -gt 0 -and $w3Fall.Length -gt 0) 'w3-host-1: FormCompanion.RiseDetect and FallDetect were located'
$w3OldFlip = '                    if(CurrentAnimation.Sequence.Action == "flip")'
Assert-True ($w3FormCode -cmatch 'if \(string\.Equals\(CurrentAnimation\.Sequence\.Action, "flip", StringComparison\.OrdinalIgnoreCase\)\)' -and
    $w3FormCode -cnotmatch 'Sequence\.Action == "flip"' -and $w3OldFlip -cmatch 'Sequence\.Action == "flip"') (
    "w3-host-1: a classic pet's sequence action flips in any letter case, as the validator accepts it (WITNESS: the exact compare matches the absent pattern)")
Assert-True ($w3Rise -cmatch 'if \(title == "Sheep"\) return true;' -and $w3Rise -cnotmatch 'if \(title == "Sheep"\) \{ \}' -and
    $w3Fall -cmatch 'if \(title == "Sheep"\) \{ \}') (
    'w3-host-1: a rising pet skips other companions'' windows as ceilings (WITNESS: a falling pet still exempts them, to land on another pet)')
$w3OldGrip = '                    PositionX = GripPositionX(windowGrip, gripRect.Left, gripRect.Right, Width, ins.Left, ins.Right);'
Assert-True ($w3FormCode -cmatch 'PositionX = GripPositionX\(windowGrip, gripRect\.Left, gripRect\.Right, Math\.Max\(1, pictureBox1\.Width\), ins\.Left, ins\.Right\);' -and
    $w3FormCode -cnotmatch 'GripPositionX\(windowGrip, gripRect\.Left, gripRect\.Right, Width,' -and
    $w3OldGrip -cmatch 'GripPositionX\(windowGrip, gripRect\.Left, gripRect\.Right, Width,') (
    "w3-host-1: a side window grip is pinned with the sprite's full width, not the clipped form's (WITNESS: the form-width call matches the absent pattern)")
# ---- burndown/w3-studio-1 ----
# COMPANION STUDIO'S PACK REPORT AND IMPORT WINDOW (Companion Studio 1.4.1). No headless self-test builds the WPF window, so
# its wiring is pinned on comment-stripped source as the host-pack-abi block above pins the rest of the pack report; the
# rules these lines call (InstallPackAsked, RefusedMemberStatus, LivesUnder, the replace path's partial message) are graded
# by --module-selftest=petstudio. Each assertion states the ORDER or the ARGUMENT, never only that a statement exists.
$w3sStops = @("`n        private ", "`n        internal ", "`n        public ")
$w3sInstall = Get-MethodBody $petStudioWindowCode 'private void InstallPackClicked()' $w3sStops
$w3sPreview = Get-MethodBody $petStudioWindowCode 'private void PreviewPack()' $w3sStops
$w3sClear = Get-MethodBody $petStudioWindowCode 'private void ClearPackDocument()' $w3sStops
$w3sZip = Get-MethodBody $petStudioWindowCode 'private async void ImportShimejiZip()' $w3sStops
$w3sRecover = Get-MethodBody $petStudioWindowCode 'private async void RecoverPackClicked()' $w3sStops
$w3sWithdrawBody = Get-MethodBody $petStudioWindowCode 'private void WithdrawPackRecovery()' $w3sStops
$w3sCore = Get-MethodBody $petStudioWindowCode 'private async Task ImportSkinFromRootCoreAsync(string root)' $w3sStops
$w3sModule = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'modules\PetStudio\PetStudioModule.cs') -Raw)
$w3sOpen = Get-MethodBody $w3sModule 'private bool TryOpen(out string failureCategory)' $w3sStops
Assert-True ($w3sInstall.Length -gt 0 -and $w3sPreview.Length -gt 0 -and $w3sClear.Length -gt 0 -and $w3sZip.Length -gt 0 -and
    $w3sRecover.Length -gt 0 -and $w3sWithdrawBody.Length -gt 0 -and $w3sCore.Length -gt 0 -and $w3sOpen.Length -gt 0) (
    'w3-studio-1: the pack report, import and open methods could be sliced out for inspection')
# N-audit-1106-047: an import in flight lands a new pack under Install pack's modal replace question, and the old click read
# _pack again after it. Both pack actions refuse while an import holds the window, before the question or the preview, and
# the install goes through InstallPackAsked with the pack captured at the click, never PackImport.InstallPack on the field.
$w3sGuard = 'if (_importing) { SetStatus(StillConverting); return; }'
Assert-True ($w3sInstall.IndexOf($w3sGuard) -ge 0 -and $w3sInstall.IndexOf($w3sGuard) -lt $w3sInstall.IndexOf('PackImport.InstallPackAsked(') -and
    $w3sPreview.IndexOf($w3sGuard) -ge 0 -and $w3sPreview.IndexOf($w3sGuard) -lt $w3sPreview.IndexOf('PackImport.PreviewPack(')) (
    'w3-studio-1: Install pack and Preview pack refuse while an import holds the window (N-audit-1106-047)')
Assert-True ($w3sInstall -cmatch 'PackConversionResult pack = _pack;' -and $w3sInstall -cmatch 'PackImport\.InstallPackAsked\(pack, title, _pets,' -and
    $w3sInstall -cmatch 'delegate \{ return _pack; \}\);' -and $w3sInstall -cnotmatch 'PackImport\.InstallPack\(' -and
    'PackImport.InstallPack(_pack, _packTitle, _pets, null)' -cmatch 'PackImport\.InstallPack\(') (
    'w3-studio-1: Install pack installs the pack captured at its click, through InstallPackAsked (WITNESS: the old call matches)')
# N-audit-1106-317: the outcome, a partial install's list of ids included, also goes to the pack report, where a member
# analysis landing later cannot overwrite it. The CONDITION is asserted: something was written, and the report is still
# the clicked pack's.
Assert-True ($w3sInstall -cmatch 'if \(\(outcome\.Complete \|\| outcome\.FailedKey != null\) && ReferenceEquals\(_pack, pack\)\)\s*_packSummary\.Text = _packSummaryBase \+ [^;]*outcome\.Message;') (
    "w3-studio-1: Install pack's outcome is kept in the pack report (N-audit-1106-317)")
# N-audit-1106-316: clearing the editor for a refused member overtakes the analysis in flight (the generation bump BEFORE the
# editor is emptied), drops its queued rerun, and withdraws the previous member's Preview and report.
$w3sBump = $w3sClear.IndexOf('Interlocked.Increment(ref _analyzeGeneration);')
Assert-True ($w3sBump -ge 0 -and $w3sBump -lt $w3sClear.IndexOf('SetEditorText("");') -and $w3sClear -cmatch '_analyzeRerun = false;' -and
    $w3sClear -cmatch '_previewButton\.IsEnabled = false;' -and $w3sClear -cmatch '_reportText\.Text = "";') (
    'w3-studio-1: an emptied pack document drops the analysis in flight first (N-audit-1106-316)')
# N-audit-1106-315: Re-analyze passes the pack prefix, so "Converted with recovery: N dropped" survives it.
Assert-True ($petStudioWindowCode -cmatch 'private void Analyze\(\) \{ BeginAnalyze\(PackStatusPrefix\(\)\); \}' -and
    $petStudioWindowCode -cnotmatch 'BeginAnalyze\(""\)') (
    'w3-studio-1: Re-analyze keeps the pack prefix (N-audit-1106-315)')
# N-audit-1106-312: a zip import withdraws "Import with recovery" BEFORE it deletes the tree the report was converted from,
# and the recovery click refuses a folder that is gone BEFORE it converts.
$w3sWithdraw = $w3sZip.IndexOf('if (PackImport.LivesUnder(_packRoot, previous)) WithdrawPackRecovery();')
$w3sGone = $w3sRecover.IndexOf('if (!Directory.Exists(_packRoot))')
Assert-True ($w3sWithdraw -ge 0 -and $w3sZip.IndexOf('DeleteTree(previous);') -gt $w3sWithdraw -and
    $w3sGone -ge 0 -and $w3sGone -lt $w3sRecover.IndexOf('PackImport.ConvertGuarded(') -and
    $w3sWithdrawBody -cmatch '_packRoot = null;' -and $w3sWithdrawBody -cmatch '_recoverPackButton\.Visibility = Visibility\.Collapsed;') (
    'w3-studio-1: Import with recovery is withdrawn before its folder is deleted (N-audit-1106-312)')
# N-audit-1106-314: a window closed during detection converts nothing: the close test directly follows each await that
# precedes a conversion or the skin picker.
Assert-True ($w3sCore -cmatch 'await Task\.Run\(\(\) => FindBundleRoot\(root\)\);\s*if \(_closed\) return;' -and
    $w3sCore -cmatch 'await Task\.Run\(\(\) => ReadBundleName\(bundleRoot\)\);\s*if \(_closed\) return;' -and
    $w3sCore -cmatch 'return found;\s*\}\);\s*if \(_closed\) return;') (
    'w3-studio-1: a window closed during skin detection converts nothing (N-audit-1106-314)')
# N-audit-1106-311: opening the studio restores a minimized window BEFORE it activates it.
$w3sRestore = $w3sOpen.IndexOf('if (_window.WindowState == System.Windows.WindowState.Minimized) _window.WindowState = System.Windows.WindowState.Normal;')
Assert-True ($w3sRestore -ge 0 -and $w3sRestore -lt $w3sOpen.IndexOf('_window.Activate();')) (
    'w3-studio-1: opening the studio restores a minimized window (N-audit-1106-311)')
# ---- burndown/w3-tests-core-1 ----
# A CHILD CROSSES THE MONITOR ORIGIN EXACTLY ONCE EACH WAY (N-audit-1106-336). CoreTests' "Child-position coordinate
# reproduction" re-did the arithmetic inline and so could not fail on FormCompanion applying the origin twice; it is gone,
# and no headless test can build a FormCompanion with its animations. The parent's virtual position becomes monitor-local
# ONCE, and that local point is what the child is constructed with (it feeds the child's expressions through
# CreateExpressionContext, which converts nothing); PlayChild turns the expression's local result back into a virtual
# position ONCE. ARGUMENTS and COUNTS are asserted, each against a WITNESS of the doubled shape.
$w3Core = Get-MethodBody $respawnPet 'private void SetNewAnimationCore(int id)' $respawnStops
$w3Context = Get-MethodBody $respawnPet 'private IDisposable CreateExpressionContext()' $respawnStops
Assert-True ($w3Core.Length -gt 0 -and $respawnChild.Length -gt 0 -and $w3Context.Length -gt 0) (
    'w3-tests-core-1: SetNewAnimationCore, PlayChild and CreateExpressionContext were located in comment-stripped FormCompanion.cs')
$w3ChildCtor = 'new FormCompanion\(\s*Animations,\s*Xml,\s*this,\s*parentLocal,'
Assert-True ($w3Core -cmatch 'Point parentLocal = DesktopGeometry\.VirtualToMonitorLocal\(\s*parentVirtual, ScreenBounds\);' -and
    $w3Core -cmatch $w3ChildCtor -and @([regex]::Matches($w3Core, 'new FormCompanion\(')).Count -eq 1 -and
    $w3Core -cnotmatch 'MonitorLocalToVirtual\(' -and
    $w3Context -cmatch 'CanonicalParentX\(\s*parentPosition\.X,' -and $w3Context -cnotmatch 'MonitorLocalToVirtual\(|VirtualToMonitorLocal\(' -and
    'child = new FormCompanion(Animations, Xml, this, parentVirtual, !IsMovingLeft,' -cnotmatch $w3ChildCtor) (
    "w3-tests-core-1: a child is constructed with its parent's monitor-local position, converted once (WITNESS: the virtual position does not match)")
$w3ToVirtual = 'DesktopGeometry\.MonitorLocalToVirtual\('
$w3Doubled = 'Point childPosition = DesktopGeometry.MonitorLocalToVirtual(DesktopGeometry.MonitorLocalToVirtual(new Point(childX, childY), ScreenBounds), ScreenBounds);'
Assert-True (@([regex]::Matches($respawnChild, $w3ToVirtual)).Count -eq 1 -and
    $respawnChild -cmatch 'Point childPosition = DesktopGeometry\.MonitorLocalToVirtual\(\s*new Point\(childX, childY\), ScreenBounds\);\s*Left = childPosition\.X;\s*Top = childPosition\.Y;' -and
    $respawnChild -cnotmatch 'VirtualToMonitorLocal\(' -and @([regex]::Matches($w3Doubled, $w3ToVirtual)).Count -eq 2) (
    "w3-tests-core-1: PlayChild converts the child's local position to virtual exactly once (WITNESS: a doubled conversion counts 2; found $(@([regex]::Matches($respawnChild, $w3ToVirtual)).Count))")
# ---- burndown/w3-tests-harness-1 ----
# The mutation check lists must reach the shared child runner, which reads the exit code and
# collects failures before the final throw. The dispatch fixtures exercise each actual route.
$w3Offline = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Invoke-OfflineScriptChecks.ps1') -Raw)
$w3Wanted = @("@('mutate-agentflow.py', '--check-patterns',", "@('mutate-diagnostics.py', '--check-patterns',",
    "@('run_codex_tolerant_note_mutations.py', '--self-test',")
$w3PythonList = [regex]::Match($w3Offline, '(?ms)^\$mutationPython = @\(.*?\)\)\r?$').Value
$w3Missing = @($w3Wanted | Where-Object { -not $w3PythonList.Contains($_) })
$w3Child = [regex]::Match($w3Offline, '(?ms)^function Invoke-CheckedChild\b.*?^}').Value
$w3ReadsExit = $w3Child -cmatch '\$output = @\(& \$Executable @Arguments\)\s+\$childExit = \$LASTEXITCODE'
$w3FailsExit = $w3Child.Contains('if ($null -eq $childExit -or $childExit -ne 0) { $script:failures.Add("$Name (exit $childExit)") }')
$w3PwshAt = $w3Offline.IndexOf('Invoke-CheckedChild $check.Name $pwshPath', [StringComparison]::Ordinal)
$w3PythonAt = $w3Offline.IndexOf('Invoke-CheckedChild $label $PythonExecutable $arguments $check[2]', [StringComparison]::Ordinal)
$w3Throw = $w3Offline.IndexOf('if ($failures.Count -gt 0) {', [StringComparison]::Ordinal)
Assert-True ($w3Missing.Count -eq 0 -and $w3ReadsExit -and $w3FailsExit -and
    $w3PwshAt -ge 0 -and $w3PythonAt -gt $w3PwshAt -and $w3Throw -gt $w3PythonAt) (
    'w3-tests-harness-1: the offline script checks run every mutation-tooling check through the checked child and fail on exit errors' +
    $(if ($w3Missing.Count) { ' -- not listed: ' + ($w3Missing -join ', ') } else { '' }))
# ---- burndown/w4-converter-1 ----
# THE CONVERTER STARTS FFMPEG FROM PATH BY ITS FULL PATH (N-audit-1106-153). A bare "ffmpeg" with UseShellExecute=false
# reaches CreateProcess, which searches the current directory before PATH. FfmpegOnPath's rule (full paths only, relative
# entries passed over) is graded by the converter's sound-resolve self-test; that FindFfmpeg's last candidate is that
# resolver's answer, probed and returned as the same value, needs a spawn the self-test's zero-probe budget forbids, so it
# is pinned here. The ARGUMENT is asserted: the probe and the return carry onPath, and the bare name is gone.
$w4cFind = Get-MethodBody $engineCode 'private static string FindFfmpeg()' @("`n        private ", "`n        internal ", "`n        public ", "`n        /// ")
Assert-True ($w4cFind.Length -gt 0) 'w4-converter-1: FindFfmpeg could be sliced out for inspection'
Assert-True ($w4cFind -cmatch 'string onPath = FfmpegOnPath\(Environment\.GetEnvironmentVariable\("PATH"\)\);' -and
    $w4cFind -cmatch 'return onPath != null && ProbeFfmpeg\(onPath\) \? onPath : null;' -and
    $w4cFind -cnotmatch 'ProbeFfmpeg\("ffmpeg"\)' -and $w4cFind -cnotmatch '\? "ffmpeg"' -and
    'return ProbeFfmpeg("ffmpeg") ? "ffmpeg" : null;' -cmatch 'ProbeFfmpeg\("ffmpeg"\)') (
    "w4-converter-1: the converter's PATH ffmpeg candidate is FfmpegOnPath's full path, never the bare name (WITNESS: the old line matches)")

# ---- burndown/w4-contracts-1 ----
# NO WARNING-LEVEL PIN BELOW THE SDK DEFAULT IN src\ (N-audit-1106-136). src\Directory.Build.props pinned WarningLevel 4, the
# .NET Framework value; for a net10 project the SDK default is the framework's major version, 10, so the pin switched the
# compiler's warning waves 5 to 10 off for the host, Contracts, ModuleKit and AgentBroker.Core, and TreatWarningsAsErrors
# could never fire on those classes. XML comments are stripped first (the props file explains the rule in one), then every
# WarningLevel element in the props file and in each src project must be a number of at least 10. WITNESS: the scan read
# the props file and at least four projects, and the props file still sets TreatWarningsAsErrors, so a scan that read
# nothing, or the wrong file, fails instead of passing.
$w4SrcBuildFiles = @(Get-Item -LiteralPath (Join-Path $repoRoot 'src\Directory.Build.props')) +
    @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'src') -Recurse -Filter '*.csproj' -File |
        Where-Object { $_.FullName -cnotmatch '\\(bin|obj)\\' })
$w4LowPins = @()
$w4PropsText = ''
foreach ($w4File in $w4SrcBuildFiles) {
    $w4Xml = [regex]::Replace((Get-Content -LiteralPath $w4File.FullName -Raw), '(?s)<!--.*?-->', '')
    if ($w4File.Name -ceq 'Directory.Build.props') { $w4PropsText = $w4Xml }
    foreach ($w4Pin in [regex]::Matches($w4Xml, '<WarningLevel\b[^>]*>\s*([^<]*?)\s*</WarningLevel>')) {
        $w4Value = $w4Pin.Groups[1].Value
        if ($w4Value -cnotmatch '^\d{1,5}$' -or [int] $w4Value -lt 10) { $w4LowPins += ($w4File.Name + '=' + $w4Value) }
    }
}
Assert-True ($w4SrcBuildFiles.Count -ge 5 -and $w4PropsText -cmatch '<TreatWarningsAsErrors>true</TreatWarningsAsErrors>') (
    "w4-contracts-1: the warning-level scan read src\Directory.Build.props and the src projects (WITNESS: TreatWarningsAsErrors is still set; $($w4SrcBuildFiles.Count) files)")
Assert-True ($w4LowPins.Count -eq 0) (
    "w4-contracts-1: no src project pins WarningLevel below the net10 default of 10" +
    $(if ($w4LowPins.Count) { ' -- ' + ($w4LowPins -join ', ') } else { '' }))
# ---- burndown/w5-host-1 ----
# A NEW TICK COMPANION'S WINDOW STAYS HIDDEN UNTIL ITS FIRST FRAME (N-shimeji-host-05). StartUp's spawn and birth paths
# need the running app, so --shimeji-window-selftest ("first show: ...") proves the opener itself, and its host factories
# call the same one; what is pinned here is that both app paths call it, with the old Show(w, h) absent from both.
# WITNESS: the classic spawn in AddSheepCore still shows its form with Show(w, h), which the absent pattern matches.
$w5StartUp = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\StartUp.cs') -Raw)
$w5Spawn = Get-MethodBody $w5StartUp 'private FormCompanion SpawnTickPet('
$w5Born = Get-MethodBody $w5StartUp 'private FormCompanion OpenBornTickPet('
$w5Classic = Get-MethodBody $w5StartUp 'private FormCompanion AddSheepCore('
Assert-True ($w5Spawn.Length -gt 0 -and $w5Born.Length -gt 0 -and $w5Classic.Length -gt 0) 'w5-host-1: StartUp.SpawnTickPet, OpenBornTickPet and AddSheepCore were located'
Assert-True ($w5Spawn -cmatch 'pet\.OpenHiddenForTick\(petXml\.spriteWidth, petXml\.spriteHeight\);\s*spawned = host\.SpawnLikeSource\(' -and
    $w5Spawn -cnotmatch '\.Show\(' -and $w5Born -cmatch 'p\.OpenHiddenForTick\(type\.Sprites\.spriteWidth, type\.Sprites\.spriteHeight\);' -and
    $w5Born -cnotmatch '\.Show\(' -and $w5Classic -cmatch 'pet\.Show\(petXml\.spriteWidth, petXml\.spriteHeight\);' -and $w5Classic -cmatch '\.Show\(') (
    "w5-host-1: a spawned or born tick companion's window opens hidden, for RenderTick to show with its first frame (WITNESS: the classic spawn's Show(w, h) matches the absent pattern)")

# ---- burndown/w5-agentflow-1 ----
# THE TICK HANDS ITS SWEEP PASS THE TWO OPT-INS' LAST LOOK (N-bd-w4-agentflow-1-02). N-audit-1106-095 gave SweepPass an
# AllProjectsNow and a SimilarNow, read inside Decide right before the click, so unticking "for all projects" or "Allow
# similar commands" reaches a sweep already under way. The module self-test drives the pass with its own delegates; what it
# cannot see is that the TICK assigns them, and with either line gone the pass falls back to the snapshot taken before a
# sweep several round trips long, every runtime assertion green. ORDER, method-scoped and comment-stripped: each live
# delegate is assigned after the pass is built and before SweepOnce is handed it.
$w5afTick = Get-MethodBody (Remove-LineComments (Get-Content -LiteralPath (
    Join-Path $repoRoot 'modules\AgentFlow\AgentFlowModule.cs') -Raw)) 'private void OnTick(object sender, EventArgs args)' `
    @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($w5afTick.Length -gt 0) 'w5-agentflow-1: AgentFlow OnTick could be sliced out for inspection'
$w5afPassAt = $w5afTick.IndexOf('var pass = new SweepPass(', [StringComparison]::Ordinal)
$w5afAllAt = $w5afTick.IndexOf('pass.AllProjectsNow = StillAllProjects;', [StringComparison]::Ordinal)
$w5afSimilarAt = $w5afTick.IndexOf('pass.SimilarNow = StillSimilar;', [StringComparison]::Ordinal)
$w5afSweepAt = $w5afTick.IndexOf('SweepOnce(cdpPort, pass, ', [StringComparison]::Ordinal)
Assert-True ($w5afPassAt -ge 0 -and $w5afSweepAt -gt $w5afPassAt -and
    $w5afAllAt -gt $w5afPassAt -and $w5afAllAt -lt $w5afSweepAt -and
    $w5afSimilarAt -gt $w5afPassAt -and $w5afSimilarAt -lt $w5afSweepAt) (
    "w5-agentflow-1: the tick hands its sweep pass the live opt-in switches before it sweeps (N-bd-w4-agentflow-1-02)" +
    " (pass at $w5afPassAt, all-projects at $w5afAllAt, similar at $w5afSimilarAt, sweep at $w5afSweepAt)")
# ---- burndown/w5-contracts-1 ----
# THE OFFLINE SCRIPT CHECKS RUN build-corpus.sh --check IN THE GIT BASH GIT NAMES (N-audit-1106-137). Nothing ran the
# corpus check while its header said "in CI", so src\Fortunes\fortunes.txt could drift from packs\dadjokes.txt unnoticed.
# tests\Invoke-OfflineScriptChecks.ps1 (run-gate.ps1 and build.yml both call it) now runs it. ORDER: the Git Bash comes from
# git --exec-path, the call uses it, the exit code is read straight after the call, and a nonzero one is added as a
# failure before the final throw. A bare "bash" can resolve to System32's WSL launcher, so no line may call or look up
# one (WITNESS: the pattern matches a bare call).
$w5Offline = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Invoke-OfflineScriptChecks.ps1') -Raw)
$w5ExecPath = $w5Offline.IndexOf('$gitExecPath = [string](@(& $git.Source --exec-path 2>$null) | Select-Object -First 1)', [StringComparison]::Ordinal)
$w5BashJoin = $w5Offline.IndexOf("`$bashCandidate = Join-Path `$gitRoot 'bin\bash.exe'", [StringComparison]::Ordinal)
$w5Call = $w5Offline.IndexOf('& $gitBash $corpusScript --check 2>&1', [StringComparison]::Ordinal)
$w5ExitRead = [regex]::Match($w5Offline, '(?m)^\s*\$corpusExit = \$LASTEXITCODE\r?$')
$w5ExitAdd = $w5Offline.IndexOf('if ($null -ne $corpusExit -and $corpusExit -ne 0) {', [StringComparison]::Ordinal)
$w5Throw = $w5Offline.IndexOf('if ($failures.Count -gt 0) {', [StringComparison]::Ordinal)
$w5BareBash = "(?m)(&\s*['""]?bash(\.exe)?['""]?\s|Get-Command\s+(-Name\s+)?['""]?bash\b)"
Assert-True ($w5Offline.Length -gt 0 -and $w5ExecPath -ge 0 -and $w5BashJoin -gt $w5ExecPath -and $w5Call -gt $w5BashJoin -and
    $w5ExitRead.Success -and $w5ExitRead.Index -gt $w5Call -and $w5ExitAdd -gt $w5ExitRead.Index -and $w5Throw -gt $w5ExitAdd) (
    "w5-contracts-1: the offline script checks run build-corpus.sh --check in git's own Git Bash and fail on its exit code before the throw" +
    " (exec-path at $w5ExecPath, bash at $w5BashJoin, call at $w5Call, exit read at $($w5ExitRead.Index), exit check at $w5ExitAdd, throw at $w5Throw)")
Assert-True ($w5Offline -cnotmatch $w5BareBash -and '        & bash $corpusScript --check' -cmatch $w5BareBash) (
    "w5-contracts-1: the offline script checks never call or look up a bare bash (WITNESS: a bare call matches)")

# ---- burndown/w5-options-ui-1 ----
# EVERY DRIVER THAT LAUNCHES THE REAL APP SEEDS ITS FRESH DATA ROOT WITH THE UPDATE CHECKS OFF, BEFORE THE LAUNCH
# (N-shimeji-1106-17). A fresh root reads as a fresh install, whose module, app and companion update checks are on and
# armed by every launch, so each soak, smoke and probe run reached the network on its own. ORDER and ARGUMENT are asserted
# per driver: the seed call names the root the launch runs against and stands before the launch. The launch is located in
# each driver first, so a renamed launch fails here rather than passing with the seed placed anywhere. The helper is held
# to copying tests\quiet-settings.json (whose shape CoreTests' "Settings quiet test seed" grades) to settings.json in the
# root it is given, after refusing a root that already has one.
$w5Here = "(Join-Path `$PSScriptRoot 'Set-QuietSettings.ps1')"
$w5Drivers = @(
    @{ File = 'tests\runtime-resource-soak.ps1'; Seed = "& $w5Here -DataRoot `$scratchRoot"; Launch = 'if (-not $startupProcess.Start()) {' },
    @{ File = 'tests\tray-menu-smoke.ps1'; Seed = "& $w5Here -DataRoot `$dataRoot"; Launch = '$proc = Start-Process -FilePath $exe -PassThru' },
    @{ File = 'tests\debug-menu-smoke.ps1'; Seed = "& $w5Here -DataRoot `$dataRoot"; Launch = '$proc = Start-Process -FilePath $exe -PassThru' },
    @{ File = 'tests\tray-question-smoke.ps1'; Seed = "& $w5Here -DataRoot `$dataRoot"
        Launch = "`$proc = Start-Process -FilePath (Join-Path `$app 'DesktopAICompanion.exe') -PassThru" },
    @{ File = 'tests\fullscreen-standdown-probe\standdown-ab.ps1'
        Seed = "& (Join-Path (Split-Path `$PSScriptRoot -Parent) 'Set-QuietSettings.ps1') -DataRoot `$root"
        Launch = '(& $Probe standdown $arms[$arm] $root $phase 2>&1' }
)
$w5Unseeded = @()
foreach ($w5Driver in $w5Drivers) {
    $w5Text = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot $w5Driver.File) -Raw)
    # The whole line, so a seed of another root whose name merely starts the same ($root2, $dataRootOld) is no match.
    $w5Seed = [regex]::Match($w5Text, '(?m)^\s*' + [regex]::Escape($w5Driver.Seed) + '\r?$')
    $w5SeedAt = if ($w5Seed.Success) { $w5Seed.Index } else { -1 }
    $w5LaunchAt = $w5Text.IndexOf($w5Driver.Launch, [StringComparison]::Ordinal)
    if ($w5LaunchAt -lt 0 -or $w5SeedAt -lt 0 -or $w5SeedAt -gt $w5LaunchAt) {
        $w5Unseeded += ($w5Driver.File + ' (seed at ' + $w5SeedAt + ', launch at ' + $w5LaunchAt + ')')
    }
}
Assert-True ($w5Drivers.Count -eq 5 -and $w5Unseeded.Count -eq 0) (
    'w5-options-ui-1: every driver that launches the real app seeds its data root with the update checks off before the launch' +
    $(if ($w5Unseeded.Count) { ' -- ' + ($w5Unseeded -join ', ') } else { '' }))
$w5Quiet = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Set-QuietSettings.ps1') -Raw)
$w5RefuseAt = $w5Quiet.IndexOf('if (Test-Path -LiteralPath $target) {', [StringComparison]::Ordinal)
$w5CopyAt = $w5Quiet.IndexOf('Copy-Item -LiteralPath $fixture -Destination $target', [StringComparison]::Ordinal)
Assert-True ($w5Quiet -cmatch "(?m)^\`$fixture = Join-Path \`$PSScriptRoot 'quiet-settings\.json'\r?$" -and
    $w5Quiet -cmatch "(?m)^\`$target = Join-Path \`$DataRoot 'settings\.json'\r?$" -and
    $w5RefuseAt -ge 0 -and $w5CopyAt -gt $w5RefuseAt) (
    "w5-options-ui-1: Set-QuietSettings.ps1 copies quiet-settings.json to settings.json in the root it is given, after refusing a root that has one (refuse at $w5RefuseAt, copy at $w5CopyAt)")

# ---- burndown/w5-packaging-ci-1 ----
# EVERY WORKFLOW THAT RUNS THE OFFLINE CHECKS INSTALLS PILLOW FIRST, AT ONE PIN (found re-deriving N-cxr-w2-05). d33aaec made
# tests\Invoke-OfflineScriptChecks.ps1 count a Python without Pillow as a failure and added the install step to build.yml
# only; release.yml's 'Test the build being released' calls the same runner, so every release stopped there with nothing
# published. Sliced per step with comment lines dropped (the w2-packaging-ci-1 shape above), so the prose cannot satisfy
# it: in each workflow the FIRST step that installs a pinned Pillow and throws on a failed install must come before the
# first step that calls the runner, both pins must be equal (one pin read from two files, not two copies trusted to
# agree), and in release.yml the install comes after the signing-key scrub so no package install runs while the key is in
# the store. WITNESS: both workflows still call the runner, so a slice that found nothing cannot pass.
$w5pPins = @{}
$w5pOrderFaults = @()
$w5pRunnerFiles = 0
$w5pReleasePillowAt = -1
$w5pReleaseScrubAt = -1
foreach ($w5pWorkflow in @('build.yml', 'release.yml')) {
    $w5pSteps = @([regex]::Split((Get-Content -LiteralPath (Join-Path $repoRoot ('.github\workflows\' + $w5pWorkflow)) -Raw),
        '(?m)^      - name:') | Select-Object -Skip 1 | ForEach-Object { $_ -replace '(?m)^[ \t]*#.*$', '' })
    $w5pPillowAt = -1
    $w5pRunnerAt = -1
    for ($w5pIndex = 0; $w5pIndex -lt $w5pSteps.Count; $w5pIndex++) {
        $w5pPin = [regex]::Match($w5pSteps[$w5pIndex],
            '(?m)^          python -m pip install --disable-pip-version-check "Pillow==([0-9][0-9.]*)"\r?\n          if \(\$LASTEXITCODE -ne 0\) \{ throw ')
        if ($w5pPin.Success -and $w5pPillowAt -lt 0) { $w5pPillowAt = $w5pIndex; $w5pPins[$w5pWorkflow] = $w5pPin.Groups[1].Value }
        if ($w5pRunnerAt -lt 0 -and $w5pSteps[$w5pIndex] -cmatch 'tests\\Invoke-OfflineScriptChecks\.ps1') { $w5pRunnerAt = $w5pIndex }
        if ($w5pWorkflow -ceq 'release.yml' -and $w5pSteps[$w5pIndex] -cmatch '\A Remove the signing certificate from the runner\r?\n') { $w5pReleaseScrubAt = $w5pIndex }
    }
    if ($w5pRunnerAt -ge 0) { $w5pRunnerFiles++ }
    # A misplaced install in the publisher already has the F-C15 runner-isolation diagnostic.
    $w5pPublisherMisplaced = $w5pWorkflow -ceq 'release.yml' -and -not $releasePublisherIsolated -and $w5pPillowAt -gt $w5pRunnerAt
    if (-not $w5pPublisherMisplaced -and $w5pRunnerAt -ge 0 -and ($w5pPillowAt -lt 0 -or $w5pPillowAt -gt $w5pRunnerAt)) { $w5pOrderFaults += ($w5pWorkflow + ' (Pillow step ' + $w5pPillowAt + ', runner step ' + $w5pRunnerAt + ')') }
    if ($w5pWorkflow -ceq 'release.yml') { $w5pReleasePillowAt = $w5pPillowAt }
}
Assert-True ($w5pRunnerFiles -eq 2) (
    "w5-packaging-ci-1: WITNESS build.yml and release.yml both call Invoke-OfflineScriptChecks.ps1 (found $w5pRunnerFiles)")
Assert-True ($w5pOrderFaults.Count -eq 0) (
    'w5-packaging-ci-1: every workflow that runs the offline checks installs Pillow in an earlier step' +
    $(if ($w5pOrderFaults.Count) { ' -- ' + ($w5pOrderFaults -join ', ') } else { '' }))
Assert-True ($w5pPins.Count -eq 2 -and $w5pPins['build.yml'] -ceq $w5pPins['release.yml']) (
    "w5-packaging-ci-1: build.yml and release.yml install one Pillow pin (build $($w5pPins['build.yml']), release $($w5pPins['release.yml']))")
Assert-True ($w5pReleaseScrubAt -ge 0 -and $w5pReleasePillowAt -gt $w5pReleaseScrubAt) (
    "w5-packaging-ci-1: release.yml installs Pillow after the signing key is scrubbed (scrub $w5pReleaseScrubAt, Pillow $w5pReleasePillowAt)")
# CI RUNS THE MUTATION-INFRASTRUCTURE UNIT TESTS (N-bd-w2-tests-scripts-1-01). 256b90e wired tests\run_mutation_capture_checks.py
# into the local gate only, so a green CI run said nothing about the byte capture and restore rules every harness grades
# through. Same per-step slicing, comments dropped: exactly one build.yml step runs it and throws on its exit code, with no
# if: or continue-on-error to skip or excuse it. WITNESS: the step-key pattern matches the module self-test step's if:.
$w5pBuildSteps = @([regex]::Split((Get-Content -LiteralPath (Join-Path $repoRoot '.github\workflows\build.yml') -Raw),
    '(?m)^      - name:') | Select-Object -Skip 1 | ForEach-Object { $_ -replace '(?m)^[ \t]*#.*$', '' })
$w5pCaptureSteps = @($w5pBuildSteps | Where-Object {
    $_ -cmatch '(?m)^          python -X utf8 \.\\tests\\run_mutation_capture_checks\.py\r?\n          if \(\$LASTEXITCODE -ne 0\) \{ throw ' })
Assert-True (@($w5pBuildSteps | Where-Object { $_ -cmatch '\A Run each module''s own self-test\r?\n' -and $_ -cmatch '(?m)^        if: ' }).Count -eq 1) (
    'w5-packaging-ci-1: WITNESS the step-key pattern matches the build.yml module self-test step''s if:')
Assert-True ($w5pCaptureSteps.Count -eq 1 -and $w5pCaptureSteps[0] -cnotmatch '(?m)^        (if|continue-on-error): ') (
    "w5-packaging-ci-1: build.yml runs run_mutation_capture_checks.py in one step that throws on its exit code and cannot be skipped (found $($w5pCaptureSteps.Count))")
# ---- burndown/codex-parity-2 ----
# The strict map reader must run in both normal verification paths. Match executable calls and their
# failure handling, so retaining a comment, an echo, or a detached PASS marker cannot keep these green.
$p2MapGate = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\run-gate.ps1') -Raw)
$p2MapCi = [regex]::Replace((Get-Content -LiteralPath (Join-Path $repoRoot '.github\workflows\build.yml') -Raw), '(?m)^\s*#.*$', '')
$p2MapCaller = (Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tools\ShimejiConvert.ValidationProbe\Invoke-Checks.ps1') -Raw)).Replace("`r`n", "`n")
$p2MapResult = Get-MethodBody $p2MapCaller 'function Assert-MapReaderResult(' @("`nfunction ")
Assert-True ($p2MapGate.Length -gt 0 -and $p2MapCi.Length -gt 0 -and $p2MapResult.Length -gt 0) 'bd-codex-parity-2: map-reader verification sources and result method were read'
$p2MapGateRule = '(?m)^\s*try \{ & \(Join-Path \$repoRoot ''tools\\ShimejiConvert\.ValidationProbe\\Invoke-Checks\.ps1''\) \}\r?\n\s*catch \{ \$failures\.Add\(''Invoke-Checks\.ps1: '' \+ \$_\.Exception\.Message\) \}'
$p2MapComment = Remove-PsLineComments '# try { & (Join-Path $repoRoot ''tools\ShimejiConvert.ValidationProbe\Invoke-Checks.ps1'') }'
Assert-True ($p2MapGate -cmatch $p2MapGateRule -and $p2MapComment -cnotmatch $p2MapGateRule) 'bd-codex-parity-2: local gate invokes the map-reader caller and collects its failure (WITNESS: a comment cannot invoke it)'
$p2MapCiRule = '(?m)^\s+\.\\tools\\ShimejiConvert\.ValidationProbe\\Invoke-Checks\.ps1\s*$'
Assert-True ($p2MapCi -cmatch $p2MapCiRule -and 'Write-Host ''.\tools\ShimejiConvert.ValidationProbe\Invoke-Checks.ps1''' -cnotmatch $p2MapCiRule) 'bd-codex-parity-2: CI executes the same map-reader caller (WITNESS: an echo does not match)'
$p2MapSelfTestAt = $p2MapCaller.IndexOf("`nTest-MapReaderResult`n", [StringComparison]::Ordinal)
$p2MapChildAt = $p2MapCaller.IndexOf('& powershell.exe -NoLogo -NoProfile -NonInteractive -File', [StringComparison]::Ordinal)
$p2MapJudgeAt = $p2MapCaller.IndexOf('Assert-MapReaderResult $childExit $output', [StringComparison]::Ordinal)
Assert-True ($p2MapSelfTestAt -ge 0 -and $p2MapChildAt -gt $p2MapSelfTestAt -and $p2MapJudgeAt -gt $p2MapChildAt -and $p2MapCaller -cmatch '\$env:PSModulePath=\$originalModulePath') 'bd-codex-parity-2: caller self-check precedes child execution and actual-result grading, with module-path restoration'

# ---- burndown/codex-parity-2-review ----
# Success-only cleanup belongs to the caller: the direct lane verifier may retain its requested evidence.
$p2ReviewCleanup = Get-MethodBody $p2MapCaller 'function Remove-MapReaderScratch(' @("`nTest-MapReaderResult")
Assert-True ($p2ReviewCleanup.Length -gt 0) 'bd-codex-parity-2-review: Invoke-Checks.ps1 cleanup method was read'
$p2ReviewConfinement = 'if ([IO.Path]::GetDirectoryName($full).TrimEnd(''\'') -ine $expectedParent -or'
$p2ReviewNameGuard = '[IO.Path]::GetFileName($full) -cnotmatch ''^mr-[0-9a-f]{12}$'') { throw ''MAP_READERS_CLEANUP_UNSAFE_PATH'' }'
$p2ReviewGuardAt = $p2ReviewCleanup.IndexOf($p2ReviewConfinement, [StringComparison]::Ordinal)
$p2ReviewDeleteAt = $p2ReviewCleanup.IndexOf('Remove-Item -LiteralPath $full -Recurse -Force -ErrorAction Stop', [StringComparison]::Ordinal)
$p2ReviewAbsentAt = $p2ReviewCleanup.IndexOf('if (Test-Path -LiteralPath $full) { throw ''MAP_READERS_CLEANUP_FAILED'' }', [StringComparison]::Ordinal)
Assert-True ($p2ReviewGuardAt -ge 0 -and $p2ReviewCleanup.Contains($p2ReviewNameGuard) -and $p2ReviewDeleteAt -gt $p2ReviewGuardAt -and $p2ReviewAbsentAt -gt $p2ReviewDeleteAt -and @([regex]::Matches($p2ReviewCleanup, 'Remove-Item -LiteralPath')).Count -eq 1 -and $p2ReviewConfinement.Replace('-ine', '-ieq') -cne $p2ReviewConfinement) 'bd-codex-parity-2-review: Invoke-Checks.ps1 confines and executes cleanup before proving absence (WITNESS: the inverted parent comparison differs)'
$p2ReviewCreateAt = $p2MapCaller.IndexOf('[IO.Directory]::CreateDirectory($callerScratch)', [StringComparison]::Ordinal)
$p2ReviewPassAt = $p2MapCaller.IndexOf('$readerPassed=$true', [StringComparison]::Ordinal)
$p2ReviewRemoveAt = $p2MapCaller.IndexOf('Remove-MapReaderScratch $callerScratch $callerScratchParent', [StringComparison]::Ordinal)
$p2ReviewSuccessOnly = 'if \(\$readerPassed\)\s*\{\s*try \{ Remove-MapReaderScratch \$callerScratch \$callerScratchParent \}'
Assert-True ($p2ReviewCreateAt -ge 0 -and $p2ReviewCreateAt -lt $p2MapChildAt -and $p2MapCaller.Contains('-ScratchRoot $callerScratch 2>&1') -and $p2ReviewPassAt -gt $p2MapJudgeAt -and $p2ReviewRemoveAt -gt $p2ReviewPassAt -and $p2MapCaller -cmatch $p2ReviewSuccessOnly -and $p2MapCaller.Contains('else { Write-Host (''Map reader failure evidence retained: '' + $callerScratch) }') -and 'if ($true) { try { Remove-MapReaderScratch $callerScratch $callerScratchParent }' -cnotmatch $p2ReviewSuccessOnly) 'bd-codex-parity-2-review: Invoke-Checks.ps1 owns scratch and cleans only after the actual pass (WITNESS: unconditional cleanup differs)'

# ---- burndown/w6-shared-1 ----
# N-audit-1106-299: the CLI runner reads a call's output through ONE Interpret, which takes the call's command line. A
# three-argument overload that passed null for it had no caller, and any caller it gained would have read every call with
# the setting refusals, the ignored settings and the MCP policy refusal switched off, with nothing to say so. The
# comment-stripped runner ($cliRunnerCode, above): the declarations counted, the one call handing over the call's own
# command line as the WITNESS, and no call of it anywhere passing null in that place.
$w6sInterpretDeclarations = @([regex]::Matches($cliRunnerCode, '(?m)^[ \t]*internal static void Interpret\(([^)]*)\)'))
$w6sInterpretCalls = @([regex]::Matches($cliRunnerCode, '(?<![\w.])Interpret\(request\.Agent, result, answer, arguments\);'))
Assert-True ($w6sInterpretDeclarations.Count -ge 1 -and $w6sInterpretCalls.Count -eq 1) (
    "w6-shared-1: WITNESS the CLI runner declares Interpret and calls it once with the call's command line (declarations $($w6sInterpretDeclarations.Count), calls $($w6sInterpretCalls.Count))")
Assert-True ($w6sInterpretDeclarations.Count -eq 1 -and $w6sInterpretDeclarations[0].Groups[1].Value -cmatch ',\s*IList<string> arguments\s*$' -and
    $cliRunnerCode -cnotmatch '(?<![\w.])Interpret\([^;]*,\s*null\s*\)\s*;') (
    "w6-shared-1: the CLI runner's one Interpret takes the command line, and nothing reads a call without it (declarations $($w6sInterpretDeclarations.Count))")
# ---- burndown/w6-tests-scripts-1 ----
# N-audit-1106-356: the worker branch of NoteFullscreenScan ENDS at its post. The order check above (thread test, then
# Post, then the last inline raise) still held with the branch's `return;` deleted, and a worker scan then posts the
# raise AND raises inline on the worker. Asserted on the slice from the Post to the inline raise: the post, the return,
# the branch's close and nothing else. WITNESS: the same slice with its return removed does not match.
$w6NoteScan = Get-MethodBody $startUpCodeHost 'internal void NoteFullscreenScan(bool[] blocked)' @("`n        internal ", "`n        private ", "`n        public ")
$w6PostAt = $w6NoteScan.IndexOf('uiContext.Post(', [StringComparison]::Ordinal)
$w6InlineAt = $w6NoteScan.LastIndexOf('Host.RaiseFullscreenChanged(any)', [StringComparison]::Ordinal)
$w6PostToRaise = ''
if ($w6PostAt -ge 0 -and $w6InlineAt -gt $w6PostAt) { $w6PostToRaise = $w6NoteScan.Substring($w6PostAt, $w6InlineAt - $w6PostAt) }
$w6PostReturns = '\AuiContext\.Post\([^\r\n]*\);\s*return;\s*\}\s*\z'
Assert-True ($w6PostToRaise -cmatch $w6PostReturns -and $w6PostToRaise.Replace('return;', '') -cnotmatch $w6PostReturns) (
    'w6-tests-scripts-1: a worker-thread fullscreen scan returns after posting its raise, so the inline raise never runs on the worker (WITNESS: the slice without its return does not match)')

# N-audit-1106-358: the resource soak's GDI/USER/handle verdict reads only the app's own settled series, so a series of
# zeros (GetGuiResources answers 0 on failure) would difference to no growth and pass. The driver refuses any settled
# sample below 1 on any of the three, and it does so BEFORE the growth loop reads the series.
$w6Soak = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\runtime-resource-soak.ps1') -Raw)
$w6SoakSettledAt = $w6Soak.IndexOf('$settled = @($churn.settledSeries)', [StringComparison]::Ordinal)
$w6SoakGuard = [regex]::Match($w6Soak, 'foreach \(\$settledSample in \$settled\) \{\s*foreach \(\$settledField in @\(''gdi'', ''user'', ''handles''\)\) \{\s*if \(\[long\]\$settledSample\.\$settledField -lt 1\) \{\s*throw')
$w6SoakVerdictAt = $w6Soak.IndexOf("foreach (`$counter in @('GdiObjects', 'UserObjects', 'Handles'))", [StringComparison]::Ordinal)
Assert-True ($w6SoakSettledAt -ge 0 -and $w6SoakGuard.Success -and $w6SoakGuard.Index -gt $w6SoakSettledAt -and $w6SoakVerdictAt -gt $w6SoakGuard.Index) (
    "w6-tests-scripts-1: the resource soak refuses a settled sample below 1 on gdi, user or handles before it reads a growth verdict (series at $w6SoakSettledAt, guard at $($w6SoakGuard.Index), verdict at $w6SoakVerdictAt)")

# N-ci-leak-soak-noise-01. These checks read the churn launch and timer without starting the windowed host.
$soakParseErrors = $null
$soakAst = [Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $repoRoot 'tests\runtime-resource-soak.ps1'), [ref]$null, [ref]$soakParseErrors)
$soakDriverTry = @($soakAst.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] })
$soakMain = @($soakDriverTry | ForEach-Object { $_.Body.Statements } | ForEach-Object { $_.Extent.Text -replace '\s+', ' ' })
# Count assignments inside the launch try as well as at the script's top level. A function's
# local floor is independent, but an explicitly script-scoped assignment changes the driver floor.
$soakFloor = @($soakAst.FindAll({
    param($node)
    if ($node -isnot [Management.Automation.Language.AssignmentStatementAst]) { return $false }
    $target = $node.Left
    while ($target -is [Management.Automation.Language.ConvertExpressionAst]) { $target = $target.Child }
    if ($target -isnot [Management.Automation.Language.VariableExpressionAst]) { return $false }
    if ($target.VariablePath.UserPath -eq 'script:minimumSettledSamples') { return $true }
    if ($target.VariablePath.UserPath -notin 'minimumSettledSamples', 'local:minimumSettledSamples', 'private:minimumSettledSamples') { return $false }
    for ($owner = $node.Parent; $null -ne $owner; $owner = $owner.Parent) {
        if ($owner -is [Management.Automation.Language.FunctionDefinitionAst]) { return $false }
    }
    return $true
}, $true))
$soakArgsAt = [Array]::IndexOf($soakMain, '$startInfo.Arguments = ''--resource-churn-selftest''')
$soakSendAt = [Array]::IndexOf($soakMain, '$startInfo.EnvironmentVariables[''DESKTOPPET_RESOURCE_CHURN_MIN_SETTLED_SAMPLES''] = [string]$minimumSettledSamples')
$soakInstallAt = [Array]::IndexOf($soakMain, '$process.StartInfo = $startInfo')
Assert-True ($soakParseErrors.Count -eq 0 -and $soakDriverTry.Count -eq 1 -and $soakFloor.Count -eq 1 -and
    $soakAst.EndBlock.Statements -contains $soakFloor[0] -and ($soakFloor[0].Extent.Text -replace '\s+', ' ') -ceq '$minimumSettledSamples = 4' -and
    $soakFloor[0].Extent.EndOffset -lt $soakDriverTry[0].Extent.StartOffset -and
    $soakArgsAt -ge 0 -and $soakSendAt -gt $soakArgsAt -and $soakInstallAt -gt $soakSendAt -and
    $soakInstallAt + 1 -lt $soakMain.Count -and $soakMain[$soakInstallAt + 1] -cmatch '^if \(-not \$process\.Start\(\)\) \{') (
    'resource soak: the driver sends its own four-sample floor to the churn process it starts')

$soakConfig = Get-MethodBody $w3ProgramCode 'internal static bool TryCreate('
$soakMarker = Get-MethodBody $w3ProgramCode 'private void WriteMarker(bool passed, Exception failure)'
Assert-True ($soakConfig -cmatch 'MinimumSettledSamples = ReadBoundedInteger\(\s*"DESKTOPPET_RESOURCE_CHURN_MIN_SETTLED_SAMPLES",\s*2,\s*2,\s*4\),' -and
    $soakMarker -cmatch '\["minimumSettledSamples"\]\s*=\s*configuration\.MinimumSettledSamples,') (
    'resource soak: the host reads the requested sample floor and reports the configured value')

$soakTick = Get-MethodBody $w3ProgramCode 'private void CycleTimer_Tick(object sender, EventArgs e)'
$soakPass = 'RunCycle\(cycles\);\s*cycles\+\+;\s*long elapsedMilliseconds = elapsed\.ElapsedMilliseconds;\s*' +
    'bool minimumRunComplete = cycles >= configuration\.Cycles &&\s*elapsedMilliseconds >= configuration\.MinimumDurationMilliseconds;\s*' +
    'if \(minimumRunComplete && settledSeries\.Count >= configuration\.MinimumSettledSamples\)\s*\{\s*Finish\(true, null\);\s*return;\s*\}'
Assert-True ($soakTick -cmatch $soakPass -and [regex]::Matches($soakTick, '\bFinish\(true,').Count -eq 1) (
    'resource soak: a successful child finish requires the target cycles, duration and actual settled sample count')
$soakCeiling = 'Finish\(true, null\);\s*return;\s*\}\s*if \(elapsedMilliseconds >= configuration\.MaximumDurationMilliseconds\)\s*\{\s*' +
    'Finish\(false, new TimeoutException\([^;]*\)\);\s*return;\s*\}\s*' +
    'if \(minimumRunComplete\) extendedForSettledSamples = true;\s*cycleTimer\.Start\(\);'
Assert-True ($soakTick -cmatch $soakCeiling) (
    'resource soak: the child fails at its duration ceiling before scheduling another cycle')

$soakReducer = @($soakAst.EndBlock.Statements | Where-Object {
    $_ -is [Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -ceq 'Get-SettledResourceResult'
} | ForEach-Object { $_.Body.EndBlock.Statements } | ForEach-Object { $_.Extent.Text -replace '\s+', ' ' })
$soakReducerCall = @($soakMain -cmatch '^\$settledResult = Get-SettledResourceResult -churn \$churn -minimumSettledSamples \$minimumSettledSamples\b')
$soakSamplesAt = [Array]::IndexOf($soakReducer, '$settled = @($churn.settledSeries)')
$soakFirstAt = [Array]::IndexOf($soakReducer, '$settledFirst = $settled[0]')
Assert-True ($soakReducerCall.Count -eq 1 -and $soakSamplesAt -ge 0 -and $soakFirstAt -gt $soakSamplesAt + 1 -and
    $soakReducer[$soakSamplesAt + 1] -cmatch '^if \(\$settled\.Count -lt \$minimumSettledSamples\) \{ throw\b') (
    'resource soak: the driver rejects a short actual sample series against its own floor before grading growth')
$soakIntervalsAt = [Array]::IndexOf($soakReducer, '$observedIntervals = $intervalSeries.Count')
$soakMeasurePairs = '^\$intervalSeries = @\(for \(\$i = 1; \$i -lt \$settled\.Count; \$i\+\+\) \{ ' +
    '\$previous = \$settled\[\$i - 1\] \$current = \$settled\[\$i\]'
$soakRateGuard = '^foreach \(\$counter in @\(''GdiObjects'', ''UserObjects'', ''Handles''\)\) \{ ' +
    '\$perInterval = switch \(\$counter\) \{ ''GdiObjects'' \{ \$MaximumGdiGrowth \} ''UserObjects'' \{ \$MaximumUserGrowth \} ''Handles'' \{ \$MaximumHandleGrowth \} \} ' +
    '\$bound = \$perInterval \* \$observedIntervals \$value = \$settledGrowth\.\$counter if \(\$value -gt \$bound\) \{ throw\b'
$soakMedianFields = @('GdiObjects', 'UserObjects', 'Handles' | Where-Object {
    $soakReducer.Count -gt 0 -and $soakReducer[-1].Contains(('Median{0} = (& $medianOf @($intervalSeries | ForEach-Object {{ $_.{0} }}))' -f $_))
})
Assert-True ($soakIntervalsAt -gt 0 -and $soakIntervalsAt + 2 -lt $soakReducer.Count -and
    $soakReducer[$soakIntervalsAt - 1] -cmatch $soakMeasurePairs -and $soakReducer[$soakIntervalsAt + 1] -cmatch $soakRateGuard -and
    $soakReducer[$soakIntervalsAt + 2] -cmatch '^\$medianOf = \{' -and $soakMedianFields.Count -eq 3) (
    'resource soak: the driver bounds each counter by its rate times the measured adjacent intervals before reporting their medians')

# N-bd-codex-converter-1-03: the ShimejiConvert suite floor EQUALS the suites the selftest runs: RunAll's registrations
# plus each suite Program.SelfTest calls and counts after them (the CLI round-trip suite, the only permanent killer of
# Verify's wiring). The gate's and CI's floors sat at 9 while the suites grew to 13, so removing the CLI suite left both
# green. Derived from the sources, so a deleted registration fails the runtime floor and a floor left behind fails here;
# adding a suite is a deliberate floor edit. Re-pointed by burndown/w8-packaging-ci-1: the floor has one copy now, in
# tests\Invoke-ShimejiConvertChecks.ps1, which the gate, build.yml and release.yml all call (N-bd-w5-packaging-ci-1-02),
# and the w8 block below holds it the only copy.
$w6EngineCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tools\ShimejiConvert.Engine\Shimeji\EngineSelfTest.cs') -Raw)
$w6RunAll = Get-MethodBody $w6EngineCode 'public static bool RunAll(out string detail, out int ran)' @("`n        private ", "`n        internal ", "`n        public ")
$w6CliCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tools\ShimejiConvert\Program.cs') -Raw)
$w6CliSelfTest = Get-MethodBody $w6CliCode 'private static int SelfTest()' @("`n        private ", "`n        internal ", "`n        public ")
$w6EngineSuites = [regex]::Matches($w6RunAll, 'new \{ Name = "\w+", Run = \(SubTest\)\w+\.Run \}').Count
$w6CliSuites = [regex]::Matches($w6CliSelfTest, '= \w+SelfTest\(out \w+\);\s*ran\+\+;').Count
$w6Registered = $w6EngineSuites + $w6CliSuites
$w6RunnerFloor = [regex]::Match((Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Invoke-ShimejiConvertChecks.ps1') -Raw)), '(?m)^\s*\$shimejiSuiteFloor = (\d+)\s*$')
Assert-True ($w6EngineSuites -gt 0 -and $w6RunnerFloor.Success) (
    "w6-tests-scripts-1: the ShimejiConvert suite registrations and the shared runner's suite floor were read (engine $w6EngineSuites, CLI $w6CliSuites)")
Assert-True ($w6RunnerFloor.Success -and [int]$w6RunnerFloor.Groups[1].Value -eq $w6Registered) (
    "w6-tests-scripts-1: the ShimejiConvert suite floor equals the suites run, in the runner the gate, CI and the release call -- registered $w6Registered, floor $($w6RunnerFloor.Groups[1].Value)")
# ---- burndown/w5-converter-1 ----
# N-bd-w2-docs-1-01: Pet Studio embeds the BSD-licensed base behaviour XML from the engine's base-conf folder, and
# petstudio.zip is its output folder zipped (packaging/New-ModuleDistZip.ps1), so the project must copy that folder's
# NOTICE.txt to its output. Asserted as the CONDITION (an embedded base-conf XML implies the copied notice), read
# from the project with its XML comments removed, so a commented-out item does not count.
$w5cStudioProject = [regex]::Replace((Get-Content -LiteralPath (Join-Path $repoRoot 'modules\PetStudio\PetStudio.csproj') -Raw),
    '<!--.*?-->', '', [Text.RegularExpressions.RegexOptions]::Singleline)
$w5cEmbedsBaseConf = $w5cStudioProject -cmatch '<EmbeddedResource\s+Include="[^"]*tools\\ShimejiConvert\.Engine\\base-conf\\[^"\\]+\.xml"'
$w5cShipsNotice = $w5cStudioProject -cmatch ('<None\s+Include="[^"]*tools\\ShimejiConvert\.Engine\\base-conf\\NOTICE\.txt"\s+' +
    'Link="base-conf\\NOTICE\.txt">\s*<CopyToOutputDirectory>(PreserveNewest|Always)</CopyToOutputDirectory>')
Assert-True ($w5cEmbedsBaseConf) 'bd-w5-converter-1: WITNESS PetStudio.csproj embeds base-conf behaviour XML'
Assert-True ((-not $w5cEmbedsBaseConf) -or $w5cShipsNotice) (
    'bd-w5-converter-1: PetStudio.csproj copies base-conf\NOTICE.txt to its output beside the embedded base-conf XML (ships ' +
    $w5cShipsNotice + ')')

# ---- burndown/w6-tests-core-1 ----
# NO WARNING-LEVEL PIN BELOW THE SDK DEFAULT IN CoreTests (N-bd-w4-contracts-1-02): the src rule w4-contracts-1 pinned
# above, carried to the harness that recompiles src's pure-logic files. Its project pinned WarningLevel 4, so the
# compiler's warning waves 5 to 10 were off for the harness and for every production file it links, and
# TreatWarningsAsErrors could never fire on those classes there. The floor is the SDK's own default for a .NETCoreApp
# target, the target framework's major version, read from the project so a framework move carries it along. XML comments
# are stripped first (the project explains the rule in one). A Directory.Build.props or .targets in the project's folder,
# in tests\ or at the repo root is scanned too, since MSBuild would import one into this project. WITNESS: the project was
# read, still sets TreatWarningsAsErrors and names a netN target framework of at least net5 (the first with warning
# waves), so a scan that read nothing, or the wrong file, fails instead of passing.
$w6tcDir = Join-Path $repoRoot 'tests\DesktopAICompanion.CoreTests'
$w6tcFiles = @(Get-Item -LiteralPath (Join-Path $w6tcDir 'DesktopAICompanion.CoreTests.csproj')) +
    @(foreach ($w6tcAt in @($w6tcDir, (Join-Path $repoRoot 'tests'), $repoRoot)) {
        foreach ($w6tcName in @('Directory.Build.props', 'Directory.Build.targets')) {
            $w6tcPath = Join-Path $w6tcAt $w6tcName
            if (Test-Path -LiteralPath $w6tcPath -PathType Leaf) { Get-Item -LiteralPath $w6tcPath }
        }
    })
$w6tcProject = [regex]::Replace((Get-Content -LiteralPath $w6tcFiles[0].FullName -Raw), '(?s)<!--.*?-->', '')
$w6tcFramework = [regex]::Match($w6tcProject, '<TargetFramework>\s*net(\d{1,3})\.\d+(-[A-Za-z0-9.]+)?\s*</TargetFramework>')
$w6tcFloor = 0
if ($w6tcFramework.Success) { $w6tcFloor = [int] $w6tcFramework.Groups[1].Value }
$w6tcLowPins = @()
foreach ($w6tcFile in $w6tcFiles) {
    $w6tcXml = [regex]::Replace((Get-Content -LiteralPath $w6tcFile.FullName -Raw), '(?s)<!--.*?-->', '')
    foreach ($w6tcPin in [regex]::Matches($w6tcXml, '<WarningLevel\b[^>]*>\s*([^<]*?)\s*</WarningLevel>')) {
        $w6tcValue = $w6tcPin.Groups[1].Value
        if ($w6tcValue -cnotmatch '^\d{1,5}$' -or [int] $w6tcValue -lt $w6tcFloor) {
            $w6tcLowPins += ($w6tcFile.Directory.Name + '\' + $w6tcFile.Name + '=' + $w6tcValue)
        }
    }
}
Assert-True ($w6tcFloor -ge 5 -and $w6tcProject -cmatch '<TreatWarningsAsErrors>true</TreatWarningsAsErrors>') (
    "w6-tests-core-1: the CoreTests warning-level scan read its project (WITNESS: TreatWarningsAsErrors is still set and the target framework is net$w6tcFloor; $($w6tcFiles.Count) files)")
Assert-True ($w6tcLowPins.Count -eq 0) (
    "w6-tests-core-1: CoreTests pins no WarningLevel below its target framework's default of $w6tcFloor" +
    $(if ($w6tcLowPins.Count) { ' -- ' + ($w6tcLowPins -join ', ') } else { '' }))
# ---- burndown/w7-packaging-ci-1 ----
# A DEAD CATALOG CHILD IS ONE FAILURE WHICHEVER PIPE NOTICES FIRST (N-audit-1106-265). Under pwsh a request written to a
# child that has already exited throws from Flush; that exception used to reach Get-CatalogAsset's generic catch as
# 'could not talk to the child', so the verifier's dead-child witness, whose one-off child races the write, failed CI
# whenever the child won. The behaviour is driven for real by Test-ContentCatalogIntegrity.ps1 (a cached child waited out
# before the write), but this script runs under Windows PowerShell, whose .NET Framework swallows that pipe error, so
# only the shape can be pinned here: comment-stripped, Get-CatalogAsset alone, the ORDER Flush, the sent flag, a catch
# for IOException that names the INPUT, then the header read only behind the sent flag; and in the verifier, the
# dead-child witness accepting either pipe and the closed-pipe leg seeding the cache before it calls. WITNESS: the EOF
# branch still names the OUTPUT, so a slice that found nothing cannot pass.
$w7pAssetsCode = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'packaging\ContentCatalogAssets.ps1') -Raw)
$w7pAssetStart = $w7pAssetsCode.IndexOf('function Get-CatalogAsset(', [StringComparison]::Ordinal)
$w7pAssetBody = ''
if ($w7pAssetStart -ge 0) {
    $w7pAssetEnd = $w7pAssetsCode.IndexOf("`nfunction ", $w7pAssetStart + 1, [StringComparison]::Ordinal)
    if ($w7pAssetEnd -lt 0) { $w7pAssetEnd = $w7pAssetsCode.Length }
    $w7pAssetBody = $w7pAssetsCode.Substring($w7pAssetStart, $w7pAssetEnd - $w7pAssetStart)
}
Assert-True ($w7pAssetBody.Length -gt 0 -and
    $w7pAssetBody -cmatch "elseif \(\`$header\.Eof\) \{ \`$failure = 'the child exited or closed its output before answering' \}") (
    'w7-packaging-ci-1: WITNESS Get-CatalogAsset was located and its EOF branch still names the output pipe')
$w7pFlushAt = $w7pAssetBody.IndexOf('$batch.Stdin.Flush()', [StringComparison]::Ordinal)
$w7pSentAt = $w7pAssetBody.IndexOf('$requestSent = $true', [StringComparison]::Ordinal)
$w7pCatchAt = $w7pAssetBody.IndexOf('catch [System.IO.IOException] {', [StringComparison]::Ordinal)
$w7pInputAt = $w7pAssetBody.IndexOf('$failure = "the child exited or closed its input before answering', [StringComparison]::Ordinal)
$w7pGuardAt = $w7pAssetBody.IndexOf('if ($requestSent) {', [StringComparison]::Ordinal)
$w7pReadAt = $w7pAssetBody.IndexOf('$header = Read-CatalogBatchLine $batch $TimeoutMs', [StringComparison]::Ordinal)
Assert-True ($w7pFlushAt -ge 0 -and $w7pFlushAt -lt $w7pSentAt -and $w7pSentAt -lt $w7pCatchAt -and $w7pCatchAt -lt $w7pInputAt -and
    $w7pInputAt -lt $w7pGuardAt -and $w7pGuardAt -lt $w7pReadAt -and
    $w7pAssetBody.IndexOf('$batch.Stdin.Flush()', $w7pFlushAt + 1, [StringComparison]::Ordinal) -lt 0) (
    "w7-packaging-ci-1: Get-CatalogAsset names a failed request write as a dead child and reads no reply after it (flush $w7pFlushAt, sent $w7pSentAt, catch $w7pCatchAt, input $w7pInputAt, guard $w7pGuardAt, read $w7pReadAt)")
$w7pVerifierCode = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'packaging\Test-ContentCatalogIntegrity.ps1') -Raw)
$w7pSeedAt = $w7pVerifierCode.IndexOf('$script:CatalogAssetBatches[$deadKey] = $deadCached', [StringComparison]::Ordinal)
$w7pWaitAt = $w7pVerifierCode.IndexOf('$deadCached.Process.WaitForExit(', [StringComparison]::Ordinal)
$w7pCall = [regex]::Match($w7pVerifierCode, '\$null = Get-CatalogAsset \$repoRootForProbe \$timeoutProbeRel \$timeoutProbeFull \$stallBudgetMs\r?\n')
$w7pCallAt = if ($w7pCall.Success) { $w7pCall.Index } else { -1 }
Assert-True (([regex]::Matches($w7pVerifierCode, "-notmatch 'exited or closed its \(\?:input\|output\) before answering'")).Count -eq 2 -and
    $w7pVerifierCode -cnotmatch "-notmatch 'exited or closed its output'" -and
    $w7pWaitAt -ge 0 -and $w7pWaitAt -lt $w7pSeedAt -and $w7pSeedAt -lt $w7pCallAt) (
    "w7-packaging-ci-1: the catalog verifier's dead-child legs accept either pipe and seed a waited-out child before the call (wait $w7pWaitAt, seed $w7pSeedAt, call $w7pCallAt)")

# ---- burndown/w7-converter-1 ----
# NO WARNING-LEVEL PIN BELOW THE SDK DEFAULT IN THE CONVERTER (N-bd-w6-tests-core-1-02): the same rule as src's and CoreTests'
# above, for tools\ShimejiConvert (the CLI the gate runs) and tools\ShimejiConvert.Engine (the engine, which recompiles the
# app's validators by link). Both pinned WarningLevel 4 on net10.0-windows, so the compiler's warning waves 5 to 10 were off
# and TreatWarningsAsErrors could never fire on those classes there. The floor is each project's own target framework's major
# version, the SDK's default for a .NETCoreApp target. XML comments are stripped first (each project explains the rule in
# one). A Directory.Build.props or .targets in either project's folder, in tools\ or at the repo root is scanned too, since
# MSBuild would import one. WITNESS: both projects were read, each still sets TreatWarningsAsErrors and names a netN target
# framework of at least net5, so a scan that read nothing, or the wrong file, fails instead of passing.
$w7cvProjects = @(
    (Join-Path $repoRoot 'tools\ShimejiConvert\ShimejiConvert.csproj'),
    (Join-Path $repoRoot 'tools\ShimejiConvert.Engine\ShimejiConvert.Engine.csproj'))
$w7cvImports = @(foreach ($w7cvAt in @((Join-Path $repoRoot 'tools\ShimejiConvert'), (Join-Path $repoRoot 'tools\ShimejiConvert.Engine'), (Join-Path $repoRoot 'tools'), $repoRoot)) {
    foreach ($w7cvName in @('Directory.Build.props', 'Directory.Build.targets')) {
        $w7cvPath = Join-Path $w7cvAt $w7cvName
        if (Test-Path -LiteralPath $w7cvPath -PathType Leaf) { $w7cvPath }
    }
})
$w7cvRead = 0
$w7cvFloor = 0
$w7cvLowPins = @()
foreach ($w7cvProject in $w7cvProjects) {
    if (-not (Test-Path -LiteralPath $w7cvProject -PathType Leaf)) { continue }
    $w7cvXml = [regex]::Replace((Get-Content -LiteralPath $w7cvProject -Raw), '(?s)<!--.*?-->', '')
    $w7cvFramework = [regex]::Match($w7cvXml, '<TargetFramework>\s*net(\d{1,3})\.\d+(-[A-Za-z0-9.]+)?\s*</TargetFramework>')
    if ($w7cvFramework.Success -and [int] $w7cvFramework.Groups[1].Value -ge 5 -and $w7cvXml -cmatch '<TreatWarningsAsErrors>true</TreatWarningsAsErrors>') {
        $w7cvRead++
        $w7cvMajor = [int] $w7cvFramework.Groups[1].Value
        if ($w7cvFloor -eq 0 -or $w7cvMajor -lt $w7cvFloor) { $w7cvFloor = $w7cvMajor }
    }
}
foreach ($w7cvFile in @($w7cvProjects + $w7cvImports)) {
    if (-not (Test-Path -LiteralPath $w7cvFile -PathType Leaf)) { continue }
    $w7cvXml = [regex]::Replace((Get-Content -LiteralPath $w7cvFile -Raw), '(?s)<!--.*?-->', '')
    foreach ($w7cvPin in [regex]::Matches($w7cvXml, '<WarningLevel\b[^>]*>\s*([^<]*?)\s*</WarningLevel>')) {
        $w7cvValue = $w7cvPin.Groups[1].Value
        if ($w7cvValue -cnotmatch '^\d{1,5}$' -or [int] $w7cvValue -lt $w7cvFloor) {
            $w7cvLowPins += ((Split-Path -Leaf (Split-Path -Parent $w7cvFile)) + '\' + (Split-Path -Leaf $w7cvFile) + '=' + $w7cvValue)
        }
    }
}
Assert-True ($w7cvRead -eq 2 -and $w7cvFloor -ge 5) (
    "w7-converter-1: the converter warning-level scan read the CLI and engine projects (WITNESS: both set TreatWarningsAsErrors and a net5+ target framework; $w7cvRead of 2, floor net$w7cvFloor)")
Assert-True ($w7cvLowPins.Count -eq 0) (
    "w7-converter-1: no converter project pins WarningLevel below its framework default of $w7cvFloor" +
    $(if ($w7cvLowPins.Count) { ' -- ' + ($w7cvLowPins -join ', ') } else { '' }))

# ---- burndown/w7-host-1 ----
# N-audit-1106-221: the second allowed instance shares the data root, so its launch rotation moved the first
# instance's live log to .1 and Configure's keep trim deleted the previous run's. CoreTests proves the two slots'
# folders keep apart (DirectoryForSlot); this pins the WIRING CoreTests cannot reach: Main hands Start the slot
# of the lease it holds, and Start picks its folder from that slot. Asserted as the ARGUMENT, since a Start(1)
# would still read as a call to Start.
$w7h1StartBody = Get-MethodBody $diagnosticLogCodeCore 'internal static void Start(int instanceSlot)' $coreMemberStops
Assert-True ($w7h1StartBody.Length -gt 0 -and $mainBodyCore.Length -gt 0) 'w7-host-1: DiagnosticLog.Start and Program.Main were located'
Assert-True (
    $mainBodyCore -cmatch 'DiagnosticLog\.Start\(InstanceSlotOf\(instanceLease\)\);' -and
    $w7h1StartBody -cmatch 'string directory = DirectoryForSlot\(root, instanceSlot\);' -and
    $w7h1StartBody -cmatch '_directory = directory;' -and
    $w7h1StartBody -cnotmatch '_directory = root;'
) 'w7-host-1: the diagnostic log starts in the folder of the instance slot this process took'

# N-audit-1106-225: RiseDetect walks every top-level window on every upward tick, and its hit is used only by an
# animation with an exact window-bottom edge. --hardening-selftest proves Animations.HasUndersideGrip; this pins that
# the walk is GATED on it, as the CONDITION of the call, so a predicate left standing but no longer asked fails.
$w7h1FormCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\FormCompanion.cs') -Raw)
Assert-True (
    $w7h1FormCode -cmatch 'WindowTopHit underside = hwndWindow == \(IntPtr\)0 && Animations\.HasUndersideGrip\(CurrentAnimation\.ID\)\s*\?\s*RiseDetect\(y, ins\) : WindowTopHit\.None;' -and
    $w7h1FormCode -cnotmatch 'underside = hwndWindow == \(IntPtr\)0 \? RiseDetect'
) 'w7-host-1: the window-underside walk runs only for an animation that can hang from one'

# ---- burndown/w8-studio-1 ----
# ONE FAILURE NAMES EVERY PUBLISH VERDICT (N-bd-converter-1-02). Test-ModulePublishFreshness.ps1 threw on a version
# MISMATCH before it printed or threw its STALE verdict. A mismatch is the normal state while a module waits on its
# publish, so a payload gone stale with its versions agreeing (through a source-linked file or the bundled ModuleKit)
# was named nowhere in the run; at 2dcaeba8 that hid agentbroker.zip. The script needs git history, tags and committed
# zips to run, so the shape is pinned here, comment-stripped, between the MISMATCH report and the all-current line: the
# ORDER (MISMATCH, degraded and STALE each add their own sentence to the list, and no throw comes before STALE) and the
# ARGUMENT (the file's last line-start throw throws that list). Since N-bd-w14-review-06 that throw is the file's last
# statement, after every later section, so this window holds no throw; one throw of the list after STALE is still this
# measure's shape and is left to the w14-packaging-ci-1 ordering run, which judges what such a throw hides. Every index
# below sits behind the count or order test before it.
# WITNESS: the same measure over this file with each block throwing its own sentence again, which is the old shape,
# must fail, so a measure that cannot see a throw cannot pass.
$w8sMeasure = {
    param([string] $Code)
    $mismatchAt = $Code.IndexOf('Write-Host "MISMATCH $($m.Id)', [StringComparison]::Ordinal)
    $degradedAt = $Code.IndexOf('Write-Host ''Watch set degraded', [StringComparison]::Ordinal)
    $staleAt = $Code.IndexOf('Write-Host "STALE $($s.Id)', [StringComparison]::Ordinal)
    $allAt = $Code.IndexOf('Write-Host "All $($ids.Count) published', [StringComparison]::Ordinal)
    $throwsAt = @()
    if ($mismatchAt -ge 0 -and $allAt -gt $mismatchAt) {
        $throwsAt = @([regex]::Matches($Code.Substring($mismatchAt, $allAt - $mismatchAt), '(?m)^[ \t]*throw\b') |
            ForEach-Object { $mismatchAt + $_.Index })
    }
    $lastThrow = @([regex]::Matches($Code, '(?m)^[ \t]*throw\b') | ForEach-Object { $_.Index }) | Select-Object -Last 1
    if ($null -eq $lastThrow) { $lastThrow = -1 }
    $holds = $mismatchAt -ge 0 -and $mismatchAt -lt $degradedAt -and $degradedAt -lt $staleAt -and $staleAt -lt $allAt -and
        $throwsAt.Count -le 1 -and
        @($throwsAt | Where-Object { $_ -lt $staleAt -or $Code.Substring($_) -cnotmatch '^[ \t]*throw \(\$verdicts -join ' }).Count -eq 0 -and
        $Code.IndexOf('$verdicts.Add("Module version(s) disagree', $mismatchAt, $degradedAt - $mismatchAt, [StringComparison]::Ordinal) -ge 0 -and
        $Code.IndexOf('$verdicts.Add("$($degraded.Count) module watch set(s) degraded', $degradedAt, $staleAt - $degradedAt, [StringComparison]::Ordinal) -ge 0 -and
        $Code.IndexOf('$verdicts.Add((Get-StalePayloadRemedy -StaleIds @($stale.Id)))', $staleAt, $allAt - $staleAt, [StringComparison]::Ordinal) -ge 0 -and
        $lastThrow -gt $allAt -and $Code.Substring($lastThrow) -cmatch '^[ \t]*throw \(\$verdicts -join '
    [pscustomobject]@{ Holds = $holds; Detail = "mismatch $mismatchAt, degraded $degradedAt, stale $staleAt, all-current $allAt, throws before it at $($throwsAt -join '/'), last throw at $lastThrow" }
}
$w8sFresh = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'packaging\Test-ModulePublishFreshness.ps1') -Raw)
$w8sNow = & $w8sMeasure $w8sFresh
$w8sOld = & $w8sMeasure ($w8sFresh.Replace('$verdicts.Add(', 'throw ('))
Assert-True ($w8sFresh.Length -gt 0 -and -not $w8sOld.Holds) (
    "w8-studio-1: WITNESS the publish-verdict measure fails the old shape, each verdict throwing on its own ($($w8sOld.Detail))")
Assert-True ($w8sNow.Holds) (
    "w8-studio-1: every freshness verdict is reported before one throw carrying them all ($($w8sNow.Detail))")
# ---- burndown/w8-packaging-ci-1 ----
# The release runs the AgentBroker harnesses, plus the converter and border checks on shipped content (N-bd-w5-packaging-ci-1-02).
# release.yml's test step ran neither Test-AgentBroker.ps1, the ShimejiConvert verify and selftest over Companions\, nor
# companion-border-invariants.ps1, so a tag on a commit build.yml never ran published without them. The converter block sat
# inline in the gate and in build.yml, so it became tests\Invoke-ShimejiConvertChecks.ps1 before release.yml could call it.
# Asserted as the CONDITION: each name must be in the list literal of the foreach that INVOKES `& (Join-Path $PWD.Path
# $checkScript)`, sliced from the comment-stripped test step above ($w2pTestStep), so a name in a comment or an echo
# elsewhere in the step does not count. WITNESS: the slice holds a runner the step has always run.
$w8pTestList = [regex]::Match($w2pTestStep, '(?s)foreach \(\$checkScript in @\(([^)]*)\)\) \{\s*try \{\s*if \([^\r\n]+\) \{\s*& \(Join-Path \$PWD\.Path \$checkScript\)[^\r\n]*\s*\} else \{\s*& \(Join-Path \$PWD\.Path \$checkScript\)\s*\}')
$w8pListed = @(if ($w8pTestList.Success) { [regex]::Matches($w8pTestList.Groups[1].Value, "'([^']+)'") | ForEach-Object { $_.Groups[1].Value } })
Assert-True ($w8pTestList.Success -and $w8pListed -ccontains 'tests\Test-ModuleSelfTests.ps1') (
    "w8-packaging-ci-1: WITNESS the release test step's runner list was sliced from the loop that invokes it ($($w8pListed.Count) scripts)")
$w8pMissing = @(@('tests\Test-AgentBroker.ps1', 'tests\Invoke-ShimejiConvertChecks.ps1', 'tests\companion-border-invariants.ps1') |
    Where-Object { $w8pListed -cnotcontains $_ })
Assert-True ($w8pListed.Count -gt 0 -and $w8pMissing.Count -eq 0) (
    'w8-packaging-ci-1: the release invokes the AgentBroker harnesses, converter checks and border invariants' +
    $(if ($w8pMissing.Count) { ' -- not in its runner list: ' + ($w8pMissing -join ', ') } else { '' }))
# build.yml's corpus step runs the shared runner as its whole body, with no if: or continue-on-error to skip or excuse it.
$w8pBuildYml = (Get-Content -LiteralPath (Join-Path $repoRoot '.github\workflows\build.yml') -Raw) -replace '(?m)^[ \t]*#.*$', ''
$w8pCorpusSteps = @([regex]::Split($w8pBuildYml, '(?m)^      - name:') | Select-Object -Skip 1 |
    Where-Object { $_ -cmatch '\A Convert and verify the shipped companion corpus\r?\n' })
Assert-True ($w8pCorpusSteps.Count -eq 1 -and
    $w8pCorpusSteps[0] -cmatch '(?m)^        run: \.\\tests\\Invoke-ShimejiConvertChecks\.ps1[ \t]*\r?$' -and
    $w8pCorpusSteps[0] -cnotmatch '(?m)^        (if|continue-on-error): ') (
    "w8-packaging-ci-1: build.yml's corpus step runs the shared converter runner, unconditionally (step found $($w8pCorpusSteps.Count) time(s))")
# The gate invokes it, collects its throw, and fails a run whose pass reported no suite count (ORDER: call, catch, guard),
# because the summary prints that count and "0 suites" must never read as a green converter.
$w8pGate = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\run-gate.ps1') -Raw)
$w8pGateCallAt = $w8pGate.IndexOf("foreach (`$line in @(& (Join-Path `$repoRoot 'tests\Invoke-ShimejiConvertChecks.ps1'))) {", [StringComparison]::Ordinal)
$w8pGateCatchAt = $w8pGate.IndexOf("`$failures.Add('Invoke-ShimejiConvertChecks.ps1: ' + `$_.Exception.Message)", [StringComparison]::Ordinal)
$w8pGateEmptyAt = $w8pGate.IndexOf("if (-not `$shimejiAborted -and `$shimejiSuiteCount -le 0) {", [StringComparison]::Ordinal)
Assert-True ($w8pGateCallAt -ge 0 -and $w8pGateCatchAt -gt $w8pGateCallAt -and $w8pGateEmptyAt -gt $w8pGateCatchAt) (
    "w8-packaging-ci-1: the gate calls the shared converter runner and fails on its throw or an empty count (call $w8pGateCallAt, catch $w8pGateCatchAt, guard $w8pGateEmptyAt)")
# ONE COPY. The converter build, its exe and the suite floor appear in no caller's code: a second floor would be one the
# w6-tests-scripts-1 check above no longer reads. WITNESS: the rule matches the runner itself, so it can see the shape.
$w8pCopyRule = 'ShimejiConvert\.csproj|ShimejiConvert\.exe|\$shimejiSuiteFloor\s*='
$w8pRunner = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Invoke-ShimejiConvertChecks.ps1') -Raw)
$w8pCopies = @(foreach ($w8pCaller in @(@('tests\run-gate.ps1', $w8pGate), @('build.yml', $w8pBuildYml),
                                       @('release.yml', ((Get-Content -LiteralPath (Join-Path $repoRoot '.github\workflows\release.yml') -Raw) -replace '(?m)^[ \t]*#.*$', '')))) {
    if ($w8pCaller[1] -cmatch $w8pCopyRule) { $w8pCaller[0] }
})
Assert-True ($w8pRunner -cmatch $w8pCopyRule -and $w8pCopies.Count -eq 0) (
    'w8-packaging-ci-1: the converter build, verbs and suite floor live only in the shared runner (WITNESS: the rule matches the runner)' +
    $(if ($w8pCopies.Count) { ' -- an inline copy in: ' + ($w8pCopies -join ', ') } else { '' }))
$w8pConverterOutputAt = $w8pRunner.IndexOf('$shimejiSelfTestOutput = @(& $shimejiExe selftest', [StringComparison]::Ordinal)
$w8pCiCondition = 'if ($env:GITHUB_ACTIONS -eq ''true'' -and ($shimejiSelfTestOutput -cmatch ''^\s*DEGRADED: bundle file links:''))'
$w8pCiFailure = '$failures.Add(''ShimejiConvert CI must exercise both bundle file-link refusals.'
$w8pCiFileLinks = [regex]::Match($w8pRunner,
    '(?m)^[ \t]*' + [regex]::Escape($w8pCiCondition) + '\s*\{\s*' + [regex]::Escape($w8pCiFailure))
Assert-True ($w8pConverterOutputAt -ge 0 -and $w8pCiFileLinks.Success -and $w8pCiFileLinks.Index -gt $w8pConverterOutputAt) (
    'the shared converter runner fails CI on a degraded bundle file-link selftest after collecting its output')
# ---- burndown/w8-host-1 ----
# N-bd-w7-host-1-01: Blinking LED's engine withholds every real Scroll Lock press when
# DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT reads 1 in ANY process, because a lane build that started as the full app
# by mistake (its flag list collapsed into one argument) blinked the real key with the variable set: the decision then
# also asked the command line for a self-test flag. The module self-test runs under a self-test flag, so it cannot see
# a decision that asks for one again; this pins it on the comment-stripped sources, as the ARGUMENT of the engine's one
# decision and the absence of any command-line read in the decision or in the engine.
$w8h1Module = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'modules\BlinkingLed\BlinkingLedModule.cs') -Raw)
$w8h1Decision = Get-MethodBody $w8h1Module 'internal static bool WithholdsRealInput(Func<string, string> readVariable)' $coreMemberStops
$w8h1Withheld = Get-MethodBody $briEngine 'internal static bool RealInputWithheld' $coreMemberStops
Assert-True ($w8h1Decision.Length -gt 0 -and $w8h1Withheld.Length -gt 0) 'w8-host-1: the engine decision WithholdsRealInput and its reader RealInputWithheld were located'
Assert-True (
    $w8h1Decision -cmatch 'return RealInputDisabled\(readVariable\);\s*\}\s*$' -and
    $w8h1Decision -cnotmatch 'CommandLine|&&|\|\|' -and
    $w8h1Withheld -cmatch 'decided = BlinkingLedModule\.WithholdsRealInput\(Environment\.GetEnvironmentVariable\) \? 1 : 2;' -and
    $briEngine -cnotmatch 'GetCommandLineArgs|Environment\.CommandLine'
) 'w8-host-1: the engine withholds real input on the variable alone, in any process: its decision reads no command line'

# N-bd-w7-host-1-02: the window-underside border roll hands Animations the HangsFromUnderside predicate, so a wildcard or
# unconditional pick, which would not hang, is declined before it is announced or sounded. --hardening-selftest drives the
# declining itself; this pins the WIRING it cannot reach, as the ARGUMENT of the one underside call.
Assert-True (
    $w7h1FormCode -cmatch 'SetNextBorderAnimation\(CurrentAnimation\.ID, TNextAnimation\.TOnly\.WINDOW \| TNextAnimation\.TOnly\.WINDOW_BOTTOM, out chosenOnly, absenceIsNormal: true, plays: HangsFromUnderside\);'
) 'w8-host-1: the window-underside border roll declines a pick that would not hang before it sounds'

# ---- burndown/w9-tests-scripts-1 ----
# The MSI logging probe's two in-memory suites run through the PowerShell 7 registry (N-audit-1106-367/368).
$w9tsOffline = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Invoke-OfflineScriptChecks.ps1') -Raw)
$w9tsPwshList = [regex]::Match($w9tsOffline, '(?ms)^\$powerShellChecks = @\((.*?)^\)').Groups[1].Value
Assert-True ($w9tsPwshList.Contains('@{ Name = ''Test-MutationTempBudget.ps1''; Path = (Join-Path $PSScriptRoot ''Test-MutationTempBudget.ps1'')')) 'w9-tests-scripts-1: WITNESS the offline checks'' PowerShell 7 list was sliced'
$w9tsMissing = @('Test-IsolatedMsiApiLogging.ps1', 'Test-IsolatedMsiApiLoggingCase.ps1' | Where-Object {
    -not $w9tsPwshList.Contains('Name = ''SUITE''; Path = (Join-Path $PSScriptRoot ''SUITE''); Args = @(); Summary ='.Replace('SUITE', $_))
})
Assert-True ($w9tsMissing.Count -eq 0) (
    'w9-tests-scripts-1: the offline checks run both MSI API logging suites in PowerShell 7 with passing summaries')
# NO TEST PROJECT PINS A WARNING LEVEL BELOW THE SDK DEFAULT (N-bd-w6-tests-core-1-01). w6-tests-core-1's rule above covers
# CoreTests alone, and the window soak harness kept a WarningLevel 4 pin on net10.0-windows, so warning waves 5 to 10 were
# off there and TreatWarningsAsErrors could not fire on them (measured 2026-11-08: a type with an all-lowercase name,
# CS8981, built clean under the pin and failed the build without it). Every project one folder below tests\ is scanned,
# so the next harness project is covered without an edit here. Per project, the floor is its target framework's major
# version (0 when the project names no single netN.M target, so it is not judged), and the files are the project with XML comments
# stripped plus any Directory.Build.props or .targets MSBuild would import from its folder, tests\ or the repo root.
# WITNESS: the window soak project was read, still sets TreatWarningsAsErrors and targets net5 or later.
$w9tsTestsRoot = Join-Path $repoRoot 'tests'
$w9tsProjects = @(Get-ChildItem -LiteralPath $w9tsTestsRoot -Directory | ForEach-Object {
    Get-ChildItem -LiteralPath $_.FullName -Filter '*.csproj' -File })
$w9tsShared = @(foreach ($w9tsAt in @($w9tsTestsRoot, $repoRoot)) {
    foreach ($w9tsName in @('Directory.Build.props', 'Directory.Build.targets')) {
        $w9tsPath = Join-Path $w9tsAt $w9tsName
        if (Test-Path -LiteralPath $w9tsPath -PathType Leaf) { Get-Item -LiteralPath $w9tsPath }
    }
})
$w9tsLowPins = @()
$w9tsSoakFloor = 0
$w9tsSoakErrors = $false
foreach ($w9tsProject in $w9tsProjects) {
    $w9tsXml = [regex]::Replace((Get-Content -LiteralPath $w9tsProject.FullName -Raw), '(?s)<!--.*?-->', '')
    $w9tsFramework = [regex]::Match($w9tsXml, '<TargetFramework>\s*net(\d{1,3})\.\d+(-[A-Za-z0-9.]+)?\s*</TargetFramework>')
    $w9tsFloor = 0
    if ($w9tsFramework.Success) { $w9tsFloor = [int] $w9tsFramework.Groups[1].Value }
    if ($w9tsProject.Name -ceq 'DesktopAICompanion.WindowSoak.csproj') {
        $w9tsSoakFloor = $w9tsFloor
        $w9tsSoakErrors = $w9tsXml -cmatch '<TreatWarningsAsErrors>true</TreatWarningsAsErrors>'
    }
    $w9tsLocal = @(foreach ($w9tsName in @('Directory.Build.props', 'Directory.Build.targets')) {
        $w9tsPath = Join-Path $w9tsProject.DirectoryName $w9tsName
        if (Test-Path -LiteralPath $w9tsPath -PathType Leaf) { Get-Item -LiteralPath $w9tsPath }
    })
    foreach ($w9tsFile in @(@($w9tsProject) + $w9tsLocal + $w9tsShared)) {
        $w9tsText = [regex]::Replace((Get-Content -LiteralPath $w9tsFile.FullName -Raw), '(?s)<!--.*?-->', '')
        foreach ($w9tsPin in [regex]::Matches($w9tsText, '<WarningLevel\b[^>]*>\s*([^<]*?)\s*</WarningLevel>')) {
            $w9tsValue = $w9tsPin.Groups[1].Value
            if ($w9tsValue -cnotmatch '^\d{1,5}$' -or [int] $w9tsValue -lt $w9tsFloor) {
                $w9tsLowPins += ($w9tsProject.Name + ' via ' + $w9tsFile.Directory.Name + '\' + $w9tsFile.Name + '=' + $w9tsValue)
            }
        }
    }
}
Assert-True ($w9tsProjects.Count -ge 2 -and $w9tsSoakFloor -ge 5 -and $w9tsSoakErrors) (
    "w9-tests-scripts-1: the test-project warning-level scan read the window soak project (WITNESS: TreatWarningsAsErrors is still set and the target framework is net$w9tsSoakFloor; $($w9tsProjects.Count) projects)")
Assert-True ($w9tsLowPins.Count -eq 0) (
    "w9-tests-scripts-1: no project under tests pins a WarningLevel below its target framework's default" +
    $(if ($w9tsLowPins.Count) { ' -- ' + ($w9tsLowPins -join ', ') } else { '' }))
# ---- burndown/w9-host-1 ----
# N-audit-1106-234: a module's settings.json is replaced WHOLE on save, because File.WriteAllText truncated it in place
# first and a save cut short left a damaged file that the next load read as empty. Since the master merge of 905c03b9 the
# write is master's lane H Write seam, which calls ModuleKit's AtomicFile.TryWriteAllText outside the self-test.
# --module-host-selftest drives the load side (the set-aside and the one log line per file); no reachable input makes an
# in-place write fail half-way, so the write itself is pinned here, as the CALL and the absence of any in-place writer.
$w9h1HostCode = Remove-LineComments $petHostSource
$w9h1Stops = @("`n            private ", "`n            public ", "`n            internal ")
$w9h1SettingsSave = Get-MethodBody $w9h1HostCode 'public bool Save()' $w9h1Stops
$w9h1SettingsWrite = Get-MethodBody $w9h1HostCode 'private static bool Write(string path, string json)' $w9h1Stops
Assert-True ($w9h1SettingsSave.Length -gt 0 -and $w9h1SettingsWrite.Length -gt 0) 'w9-host-1: the module settings Save and its Write were located'
Assert-True (
    $w9h1SettingsSave -cmatch 'bool written = Write\(_path, JsonSerializer\.Serialize\(_d\)\);' -and
    $w9h1SettingsSave -cnotmatch 'File\.(WriteAll|Create|Open|AppendAll)' -and
    $w9h1SettingsWrite -cmatch 'DesktopAICompanion\.ModuleKit\.AtomicFile\.TryWriteAllText\(path, json, null\)' -and
    $w9h1SettingsWrite -cnotmatch 'File\.(WriteAll|Create|Open|AppendAll)'
) 'w9-host-1: a module settings save replaces settings.json whole through the atomic write, never truncating it in place'

# N-audit-1106-242: the resource-churn soak arms its exit timer whatever the verdict's sampling and marker write do.
# Finish sets `finished` first, so a throw from WriteMarker reached the tick's catch, whose Finish(false, ex) returned at
# once, and the process never exited. Running the churn is a soak, so this pins the ORDER: the sampling and the write sit
# in a try whose catch fails the exit code, and the timer is armed after that try/catch closes.
$w9h1Churn = Get-MethodBody (Remove-LineComments $programSource) 'private void Finish(bool passed, Exception failure)' @("`n        private ", "`n        public ")
Assert-True ($w9h1Churn.Length -gt 0) 'w9-host-1: the resource churn Finish was located'
Assert-True (
    $w9h1Churn -cmatch 'finished = true;[\s\S]*try\s*\{\s*SettleAndSample\(out settledGdi, out settledUser, out settledHandles\);\s*WriteMarker\(passed, failure\);[^{}]*\}\s*catch \(Exception \w+\)\s*\{\s*Environment\.ExitCode = 1;[\s\S]*?\}\s*\}\s*exitTimer = new System\.Windows\.Forms\.Timer' -and
    ([regex]::Matches($w9h1Churn, 'WriteMarker\(')).Count -eq 1
) 'w9-host-1: a resource churn whose verdict write throws still arms its exit timer, failing by exit code'

# ---- burndown/parity-host-2 ----
# CH16 of the trace/2 host matrix (tools/ShimejiParity/CONTRACT-v1.2-trace2-consolidated.md, Part D.3; CONTRACT.md
# 10.3.4): a parity error code is formed where its cause arises, from stored provenance, and never read back from the
# message. Asserted as the CONDITION over the comment-stripped engine sources (src\dotNet\Shimeji, its self-test files
# excepted), in five parts: (1) a code is set only by TickFaultCause's private constructor, which only its own factories
# call, each with one of the class's own code constants as the code; (2) no engine source spells a code anywhere else,
# so no site can write one of its own choosing; (3) no single statement that forms a cause also reads a message (a
# classifier split across statements is part (5)'s); (4) the cause a site hands to TickWorld.ReportFault reaches
# ParityTraceWriter.ErrorObject unchanged, ErrorObject takes no message, and the code it writes is the cause's own or
# unclassified; (5), below, the statements that form a cause are pinned to a reviewed list. A presence check
# ("TickFaultCause.Of" appears) still passes a message classifier added beside the factories, which is the D.3 mutation;
# these do not. The product log's throttle key (TickEnvironment Identity) reads
# message text for its own purpose and forms no cause, so it is outside every part.
$ph2Files = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'src\dotNet\Shimeji') -Filter '*.cs' -File |
    Where-Object { $_.Name -cnotmatch 'SelfTest' })
$ph2Code = @{}
foreach ($ph2File in $ph2Files) { $ph2Code[$ph2File.Name] = Remove-LineComments (Get-Content -LiteralPath $ph2File.FullName -Raw) }
$ph2Members = @("`n        public ", "`n        internal ", "`n        private ")
$ph2Cause = Get-MethodBody $ph2Code['TickRuntime.cs'] 'internal sealed class TickFaultCause' @("`n    internal ")
$ph2Report = Get-MethodBody $ph2Code['TickRuntime.cs'] 'public void ReportFault(TickMascot mascot, string message, TickFaultCause cause, string via)' @("`n")
$ph2Fault = Get-MethodBody $ph2Code['ParityRun.cs'] 'public void Fault(TickMascot mascot, string message, TickFaultCause cause, string via)' $ph2Members
$ph2ErrorObject = Get-MethodBody $ph2Code['ParityRun.cs'] 'internal static string ErrorObject(' $ph2Members
$ph2Constants = 'BehaviorMissing|ActionMissing|VariantMissing|ParameterInvalid|ScanTargetMissing'
$ph2Built = [regex]::Matches($ph2Cause, 'new TickFaultCause\(').Count
$ph2BuiltFromConstant = [regex]::Matches($ph2Cause, "new TickFaultCause\((?:$ph2Constants), ").Count
$ph2BuiltAnywhere = 0
$ph2Formed = 0
$ph2Spelled = @()
$ph2Mixed = @()
$ph2Literal = '"(?:behavior-missing|action-missing|variant-missing|parameter-invalid|scan-target-missing|unclassified)"'
foreach ($ph2Name in $ph2Code.Keys) {
    $ph2Text = $ph2Code[$ph2Name]
    $ph2BuiltAnywhere += [regex]::Matches($ph2Text, 'new TickFaultCause\(').Count
    $ph2Formed += [regex]::Matches($ph2Text, 'TickFaultCause\.Of\w+\(').Count
    $ph2Outside = $ph2Text
    if ($ph2Name -ceq 'TickRuntime.cs' -and $ph2Cause.Length -gt 0) { $ph2Outside = $ph2Text.Replace($ph2Cause, '') }
    foreach ($ph2Hit in [regex]::Matches($ph2Outside, $ph2Literal)) { $ph2Spelled += ($ph2Name + ' ' + $ph2Hit.Value) }
    foreach ($ph2Statement in $ph2Text.Split(';')) {
        if ($ph2Statement -cmatch 'TickFaultCause\.Of\w+\(|new TickFaultCause\(' -and $ph2Statement -cmatch '[Mm]essage') {
            $ph2Mixed += ($ph2Name + ': ' + ($ph2Statement.Trim() -replace '\s+', ' '))
        }
    }
}
Assert-True ($ph2Files.Count -ge 5 -and $ph2Cause.Length -gt 0 -and $ph2Report.Length -gt 0 -and $ph2Fault.Length -gt 0 -and
    $ph2ErrorObject.Length -gt 0 -and $ph2Built -ge 5 -and $ph2Formed -ge 15) (
    "bd-parity-host-2: WITNESS the TickFaultCause class, TickWorld.ReportFault, ParityTraceWriter.Fault and ErrorObject were sliced " +
    "($ph2Built factory constructions, $ph2Formed causes formed, $($ph2Files.Count) files)")
Assert-True ($ph2Cause -cmatch 'private TickFaultCause\(string code, ' -and $ph2Cause -cnotmatch '(?:public|internal|protected)\s+TickFaultCause\(' -and
    $ph2Cause -cmatch 'public readonly string Code;' -and [regex]::Matches($ph2Cause, '\bCode\s*=[^=]').Count -eq 1 -and
    $ph2Built -eq $ph2BuiltFromConstant -and $ph2BuiltAnywhere -eq $ph2Built) (
    "bd-parity-host-2: a fault code is set only by TickFaultCause's private constructor, from its own factories' code constants " +
    "($ph2BuiltFromConstant of $ph2Built in the class, $ph2BuiltAnywhere in the engine)")
Assert-True ([regex]::Matches($ph2Cause, $ph2Literal).Count -eq 6 -and $ph2Spelled.Count -eq 0) (
    "bd-parity-host-2: no engine source spells an error code outside TickFaultCause's six constants" +
    $(if ($ph2Spelled.Count) { ' -- ' + ($ph2Spelled -join ', ') } else { '' }))
Assert-True ($ph2Mixed.Count -eq 0) (
    "bd-parity-host-2: no statement that forms a fault cause reads a message" +
    $(if ($ph2Mixed.Count) { ' -- ' + ($ph2Mixed -join ' | ') } else { '' }))
Assert-True ($ph2Report -cmatch '\{\s*Observer\.Fault\(mascot, message, cause, via\);\s*\}' -and
    $ph2Fault -cmatch '\.Raw\("error", ErrorObject\(cause, via\)\)' -and
    $ph2ErrorObject -cmatch '^internal static string ErrorObject\(TickFaultCause cause, string via\)' -and
    [regex]::Matches($ph2ErrorObject, '\.Str\("code", ').Count -eq 1 -and
    $ph2ErrorObject -cmatch '\.Str\("code", cause == null \? TickFaultCause\.Unclassified : cause\.Code\)' -and
    $ph2ErrorObject -cnotmatch '[Mm]essage') (
    'bd-parity-host-2: the cause a site reports reaches the error object unchanged, and its code is read from that cause, never from the message')

# Codex review H2-02 (2026-11-08): part (3) is a STATEMENT predicate. A classifier split across statements (the
# message copied to a local, a flag derived from it, then a cause formed from that flag) passes it, because the
# statement that forms the cause names no message. A source-text check cannot follow data between statements, so the
# claim is narrowed to what is asserted and the rest becomes a review step that cannot be skipped: (5) the statements
# that form a cause through a TickFaultCause factory (called, aliased or passed as a method group: the factory's name
# anywhere outside its class) are exactly the reviewed list below, compared whole as a multiset. A new forming
# statement, a changed one (a condition put around a factory call) or one placed in a wrapper's catch fails here, and
# adding it to the list is that review: each listed statement forms its cause from the operands of the lookup or read
# that failed in that statement, and none reads a value derived from a message. NOT shown here: a value carried into a
# listed statement from elsewhere (a field, a return value) without that statement's text changing.
$ph2Factories = @([regex]::Matches($ph2Cause, 'public static TickFaultCause (Of\w+)\(') | ForEach-Object { $_.Groups[1].Value })
$ph2FactoryUse = '\b(?:' + ($ph2Factories -join '|') + ')\b'
$ph2Sites = @()
foreach ($ph2Name in $ph2Code.Keys) {
    $ph2Outside = $ph2Code[$ph2Name]
    if ($ph2Name -ceq 'TickRuntime.cs' -and $ph2Cause.Length -gt 0) { $ph2Outside = $ph2Outside.Replace($ph2Cause, '') }
    foreach ($ph2Statement in $ph2Outside.Split(';')) {
        $ph2Use = [regex]::Match($ph2Statement, $ph2FactoryUse)
        if (-not $ph2Use.Success) { continue }
        $ph2From = $ph2Statement.Substring(0, $ph2Use.Index).LastIndexOfAny([char[]] '{}') + 1
        $ph2Sites += ($ph2Name + ': ' + ($ph2Statement.Substring($ph2From).Trim() -replace '\s+', ' '))
    }
}
$ph2Pinned = @(@'
TickMotionFamily.cs: if (variant == null) throw new TickCantBeAliveException("action '" + action.Name + "' has no variant whose condition holds", TickFaultCause.OfMissingVariant(action))
TickRuntime.cs: World.ReportFault(Mascot, Name + ": " + name + " is not a number (" + v.ToDisplayString() + ")", TickFaultCause.OfParameter(this, name), null)
TickRuntime.cs: World.ReportFault(Mascot, Name + ": " + name + " is not a number (" + v.ToDisplayString() + ")", TickFaultCause.OfParameter(this, name), null)
TickRuntime.cs: World.ReportFault(Mascot, Name + ": " + what + " is not a boolean (" + v.ToDisplayString() + ")", parameter == null ? null : TickFaultCause.OfParameter(this, parameter), null)
TickRuntime.cs: if (!child.Type.RootByName.TryGetValue(name ?? "", out def)) throw new TickCantBeAliveException("no behaviour named '" + name + "' in " + child.Type.Name, TickFaultCause.OfMissingBehaviour(child.Type, name))
TickRuntime.cs: if (!type.Actions.TryGetValue(name ?? "", out def)) throw new TickCantBeAliveException("no action named '" + name + "' in " + type.Name, TickFaultCause.OfMissingAction(type, name))
TickRuntime.cs: if (!type.RootByName.TryGetValue(name ?? "", out def)) throw new TickCantBeAliveException("no behaviour named '" + name + "' in " + type.Name, TickFaultCause.OfMissingBehaviour(type, name))
TickRuntime.cs: if (!type.RootByName.TryGetValue(name ?? "", out def)) throw new TickCantBeAliveException("no behaviour named '" + name + "' in " + type.Name, TickFaultCause.OfMissingBehaviour(type, name))
TickRuntime.cs: if (_action.EvalInt("BornCount", 1) < 1) throw new TickCantBeAliveException(_action.Name + ": BornCount must be positive", TickFaultCause.OfParameter(_action, "BornCount"))
TickRuntime.cs: if (_action.EvalInt("BornInterval", 1) < 1) throw new TickCantBeAliveException(_action.Name + ": BornInterval must be positive", TickFaultCause.OfParameter(_action, "BornInterval"))
TickRuntime.cs: if (interval == 0) throw new TickCantBeAliveException(_action.Name + ": BornInterval became 0", TickFaultCause.OfParameter(_action, "BornInterval"))
TickRuntime.cs: if (v == null) throw new TickCantBeAliveException("action '" + Name + "' has no variant for turning=" + _turning, TickFaultCause.OfMissingVariant(this))
TickRuntime.cs: if (variant == null) throw new TickCantBeAliveException("action '" + Name + "' has no variant whose condition holds", TickFaultCause.OfMissingVariant(this))
TickSocialFamily.cs: if (characteristics == null) throw new TickCantBeAliveException("action '" + action.Name + "': Characteristics is null", TickFaultCause.OfParameter(action, "Characteristics"))
TickSocialFamily.cs: if (target == null) throw new TickCantBeAliveException("action '" + action.Name + "' has no scan target", TickFaultCause.OfMissingScanTarget(action))
TickSocialFamily.cs: if (target == null) throw new TickCantBeAliveException("there is no target to enter a behaviour", TickFaultCause.OfMissingScanTarget(action))
TickSocialFamily.cs: if (value == null) throw new TickCantBeAliveException("action '" + action.Name + "': " + parameter + " is null", TickFaultCause.OfParameter(action, parameter))
'@ -split "`n" | ForEach-Object { $_.TrimEnd("`r") } | Where-Object { $_.Length -gt 0 })
$ph2Unlisted = New-Object System.Collections.Generic.List[string]
$ph2Gone = New-Object System.Collections.Generic.List[string]
foreach ($ph2Site in $ph2Pinned) { $ph2Gone.Add($ph2Site) }
foreach ($ph2Site in $ph2Sites) { if (-not $ph2Gone.Remove($ph2Site)) { $ph2Unlisted.Add($ph2Site) } }
Assert-True ($ph2Factories.Count -eq 5 -and $ph2Unlisted.Count -eq 0 -and $ph2Gone.Count -eq 0) (
    "bd-parity-host-2: the statements that form a fault cause are exactly the reviewed list, so no cause is formed unreviewed " +
    "($($ph2Sites.Count) forming statements through $($ph2Factories.Count) factories)" +
    $(if ($ph2Unlisted.Count) { ' -- unlisted: ' + ($ph2Unlisted -join ' | ') } else { '' }) +
    $(if ($ph2Gone.Count) { ' -- listed but gone: ' + ($ph2Gone -join ' | ') } else { '' }))

# ---- burndown/w9-tests-scripts-2 ----
# NO C# SOURCE STARTS cmd.exe BY ITS BARE NAME (N-bd-w4-converter-1-03). With UseShellExecute=false a bare name reaches
# CreateProcess, which searches the current directory ahead of System32, the order N-audit-1106-153 closed for ffmpeg.
# The converter's mklink /J helper (BundleSelfTest) used Environment.SystemDirectory while the host's three copies, in
# ShimejiWindowSelfTest and WpfOptionsSelfTest, named "cmd.exe" bare. Every .cs under src, tools and modules (bin and obj
# skipped), comment-stripped: no ProcessStartInfo constructor and no FileName names cmd bare, in either case. WITNESS:
# the scan found the full-path starts, so it read the files it must, and the old line matches the bare-name pattern.
$w9tsCsFiles = @(foreach ($w9tsRoot in @('src', 'tools', 'modules')) {
    Get-ChildItem -LiteralPath (Join-Path $repoRoot $w9tsRoot) -Filter '*.cs' -Recurse -File |
        Where-Object { $_.FullName -cnotmatch '\\(bin|obj)\\' } })
$w9tsBarePattern = '(?:ProcessStartInfo\s*\(\s*|FileName\s*=\s*)"(?i:cmd(?:\.exe)?)"'
$w9tsBare = @()
$w9tsFullStarts = 0
foreach ($w9tsFile in $w9tsCsFiles) {
    $w9tsCode = Remove-LineComments ([IO.File]::ReadAllText($w9tsFile.FullName))
    if ($w9tsCode -cmatch $w9tsBarePattern) { $w9tsBare += $w9tsFile.FullName.Substring($repoRoot.Length + 1) }
    $w9tsFullStarts += @([regex]::Matches($w9tsCode, 'ProcessStartInfo\(Path\.Combine\(Environment\.SystemDirectory, "cmd\.exe"\)')).Count
}
Assert-True ($w9tsCsFiles.Count -gt 0 -and $w9tsFullStarts -gt 0 -and
    'var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link' -cmatch $w9tsBarePattern) (
    "w9-tests-scripts-2: WITNESS the C# scan found full-path cmd.exe starts ($w9tsFullStarts in $($w9tsCsFiles.Count) files) and the old bare line matches")
Assert-True ($w9tsBare.Count -eq 0) (
    "w9-tests-scripts-2: no C# source starts cmd.exe by its bare name" +
    $(if ($w9tsBare.Count) { ' -- bare in: ' + ($w9tsBare -join ', ') } else { '' }))

# ---- burndown/w10-tests-scripts-2 ----
# THE ISOLATED MSI LIFECYCLE REPORTS AN OBSERVED InstalledApplicationTouched (N-audit-1106-397). It was the constant
# $false. tests\Test-InstallerMsiCallerSafety.ps1 (the offline checks run it) drives the actual snapshot, comparison and
# report expression over fakes; what it cannot see is WHERE the run takes its two snapshots, because the run installs
# software and no check executes it. Pinned here as the ORDER over the comment-stripped script: exactly one assignment
# of the before snapshot, ahead of the lifecycle's try (so ahead of its first MSI); exactly one comparison, after that
# try's cleanup finally and ahead of the report, whose after side is a FRESH read; and the report's field is the
# comparison's value. A before snapshot re-taken after the run, or the before snapshot compared with itself, both read as
# untouched whatever happened. WITNESS: the try, its first MSI, the cleanup's warning and the report are found in order.
$w10tsLife = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Test-IsolatedMsiLifecycle.ps1') -Raw)
$w10tsTry = $w10tsLife.IndexOf("`ntry {`n    foreach (`$family in `$manifest.Families) {`n")
$w10tsFirstMsi = $w10tsLife.IndexOf("Invoke-OwnedMsi -Name 'install-v1' ")
$w10tsCleanup = $w10tsLife.IndexOf("Write-Warning 'Owned lifecycle cleanup also failed; preserving the primary failure.'")
$w10tsReport = $w10tsLife.IndexOf("`n`$report = [ordered]@{`n")
Assert-True ($w10tsTry -gt 0 -and $w10tsFirstMsi -gt $w10tsTry -and $w10tsCleanup -gt $w10tsFirstMsi -and $w10tsReport -gt $w10tsCleanup) (
    'w10-tests-scripts-2: WITNESS the lifecycle try, its first MSI, its cleanup warning and its report were found in order')
$w10tsBefore = @([regex]::Matches($w10tsLife, '\$installedBefore\s*='))
$w10tsCompare = @([regex]::Matches($w10tsLife, 'Compare-InstalledApplicationSnapshots\b'))
$w10tsCompareCall = @([regex]::Matches($w10tsLife, '(?m)^\$installedApplication = Compare-InstalledApplicationSnapshots \$installedBefore \(Get-InstalledApplicationSnapshot\)$'))
Assert-True ($w10tsBefore.Count -eq 1 -and $w10tsBefore[0].Index -lt $w10tsTry -and
    $w10tsLife.Substring($w10tsBefore[0].Index) -cmatch '^\$installedBefore = Get-InstalledApplicationSnapshot\n' -and
    $w10tsCompare.Count -eq 2 -and $w10tsCompareCall.Count -eq 1 -and
    $w10tsCompareCall[0].Index -gt $w10tsCleanup -and $w10tsCompareCall[0].Index -lt $w10tsReport) (
    'w10-tests-scripts-2: the lifecycle snapshots the installed application once before its first MSI and compares it with a fresh snapshot after its cleanup')
$w10tsReportBody = $w10tsLife.Substring($w10tsReport, [Math]::Max(0, $w10tsLife.IndexOf("`n}`n", $w10tsReport + 1) - $w10tsReport))
Assert-True ($w10tsReportBody.Length -gt 0 -and $w10tsReportBody -cmatch 'InstalledApplicationTouched = \$installedApplication\.Touched\n' -and
    @([regex]::Matches($w10tsReportBody, 'InstalledApplicationTouched')).Count -eq 1 -and
    $w10tsReportBody -cmatch 'InstalledApplicationObservation = \$installedApplication\.Observation\n') (
    'w10-tests-scripts-2: the lifecycle report''s InstalledApplicationTouched is the observed value with its observation, never a literal')
# THE DOC-COUNT BLOCK'S COMMENT APPEARS ONCE, BELOW EVERY LANE BLOCK (N-bd-w10-tests-scripts-2-01). A lane branched before a
# fix to that comment's first line inserts its block between the old first line and the rest, and the merge keeps both:
# 53c81415 (N-bd-w7-host-1-03) deleted one such stray copy, and the w9-tests-scripts-2 merge (274f4177) left another
# above its own anchor, reading as the start of the last block with lane blocks still below it. Comments guard nothing,
# so this file reads its own lines: exactly one starts with the comment's words, and no lane anchor follows it, which is
# also the lane rule that nothing goes below the doc-count block. WITNESS: the anchors and the comment were found.
$w10tsOwnLines = $hardeningOwnSource -split "`n"
$w10tsMarks = @(); $w10tsLastAnchor = -1
for ($w10tsAt = 0; $w10tsAt -lt $w10tsOwnLines.Count; $w10tsAt++) {
    if ($w10tsOwnLines[$w10tsAt] -cmatch '^# LAST, and deliberately') { $w10tsMarks += $w10tsAt }
    if ($w10tsOwnLines[$w10tsAt] -cmatch '^# ---- \S') { $w10tsLastAnchor = $w10tsAt }
}
Assert-True ($w10tsMarks.Count -ge 1 -and $w10tsLastAnchor -gt 0) (
    "w10-tests-scripts-2: WITNESS this file's lane anchors and its doc-count comment were found ($($w10tsMarks.Count) comment lines)")
Assert-True ($w10tsMarks.Count -eq 1 -and $w10tsMarks[0] -gt $w10tsLastAnchor) (
    "w10-tests-scripts-2: the doc-count block's comment appears once, below every lane block" +
    $(if ($w10tsMarks.Count -ne 1 -or $w10tsMarks[0] -le $w10tsLastAnchor) { " -- comment at line(s) $(($w10tsMarks | ForEach-Object { $_ + 1 }) -join ', '), last anchor at line $($w10tsLastAnchor + 1)" } else { '' }))
# ---- burndown/w10-tests-scripts-1 ----
# THE GATE RUNS THE REGISTRY SELF-TEST IN TWO CONCURRENT PROCESSES (N-audit-1106-371). tests\Test-PetTypeRegistryConcurrency.ps1
# was called by no gate, CI step, harness or document. ORDER in comment-stripped tests\run-gate.ps1: the self-test runner,
# then the probe against the built $exe at -Parallelism 2 -Rounds 1, then its exit code read, then a failure added on a
# nonzero exit, then the verdict; a missing pwsh adds a failure of its own. WITNESS: the self-test runner's call was found.
$w10Gate = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\run-gate.ps1') -Raw)
$w10SelfTests = $w10Gate.IndexOf('-ExecutablePath $exe -OutputRoot $outputRoot', [StringComparison]::Ordinal)
$w10Probe = [regex]::Match($w10Gate, '& \$registryPwsh\.Source -NoProfile -ExecutionPolicy Bypass -File \(Join-Path \$repoRoot ''tests\\Test-PetTypeRegistryConcurrency\.ps1''\) `\r?\n\s*-Executable \$exe -Parallelism 2 -Rounds 1 2>&1')
$w10ProbeAt = $(if ($w10Probe.Success) { $w10Probe.Index } else { -1 })
$w10ExitRead = $w10Gate.IndexOf('$registryExit = $LASTEXITCODE', [StringComparison]::Ordinal)
$w10ExitAdd = $w10Gate.IndexOf('if ($null -ne $registryExit -and $registryExit -ne 0) { $failures.Add("Test-PetTypeRegistryConcurrency.ps1 (exit $registryExit)") }', [StringComparison]::Ordinal)
$w10Verdict = $w10Gate.LastIndexOf('Write-Host "GATE FAILED:"', [StringComparison]::Ordinal)
Assert-True ($w10Gate.Length -gt 0 -and $w10SelfTests -ge 0) 'w10-tests-scripts-1: WITNESS run-gate.ps1 was read and its self-test runner call found'
Assert-True ($w10ProbeAt -gt $w10SelfTests -and $w10ExitRead -gt $w10ProbeAt -and $w10ExitAdd -gt $w10ExitRead -and $w10Verdict -gt $w10ExitAdd -and
    $w10Gate.Contains('Test-PetTypeRegistryConcurrency.ps1: it needs PowerShell 7.4, and pwsh is not on PATH, so it did not run')) (
    "w10-tests-scripts-1: the gate runs the registry self-test in two concurrent processes after the self-tests and fails on its exit code (self-tests at $w10SelfTests, probe at $w10ProbeAt, exit read at $w10ExitRead, exit check at $w10ExitAdd, verdict at $w10Verdict)")
# The parity script itself calls -ParityOnly. It belongs in the ordinary runner's Python list.
$w10Offline = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Invoke-OfflineScriptChecks.ps1') -Raw)
$w10PythonList = [regex]::Match($w10Offline, '(?ms)^\$mutationPython = @\(.*?\)\)\r?$').Value
$w10ListAt = $w10Offline.IndexOf('$mutationPython = @(', [StringComparison]::Ordinal)
Assert-True ($w10PythonList.Contains("@('mutate-agentflow.py', '--check-patterns',")) 'w10-tests-scripts-1: WITNESS the offline checks'' Python list was sliced'
Assert-True ($w10PythonList.Contains("@('test_shimeji_parity_scripts.py', '--only=offline-runner',") -and
    $w10ListAt -gt $w10Offline.LastIndexOf('if (-not $ParityOnly) {', [StringComparison]::Ordinal)) (
    'w10-tests-scripts-1: the offline checks run the parity script test''s offline-runner leg outside -ParityOnly, with its passing summary')
# THE WORKER-CLEANUP AND INSTALLER-SHUTDOWN TESTS REMOVE THEIR SCRATCH TREES ON A PASS (N-audit-1106-363, N-audit-1106-366).
# Each run left artifacts\worker-cleanup-tests-<guid> (a Git repository and its worktree) or build\scoped-shutdown-tests\<guid>
# (six copies of the synthetic exe) behind. The shutdown test, comment-stripped: past its failure throw (itself after its
# child-cleanup finally), then the leaf check, then the reparse-point refusal, then the recursive delete of $scratch, the
# only recursive delete in the file; a failing run says where its kept folder is. The worker test is master's since the
# merge of 905c03b9 (its failed-run evidence follows master): ORDER, comment-stripped: the worktree is marked registered
# straight after `worktree add`; the main finally removes that worktree, then the whole scratch tree through
# OwnedTestTree.ps1's Remove-OwnedTestTree (whose leaf and parent checks Test-OwnedTestTree.ps1 grades); and the absence of
# the tree is a check after the finally. No hand-written recursive delete is left in the file.
$w10Worker = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Test-CompletedWorkerBinaryCleanup.ps1') -Raw)
$w10WorkerAdd = $w10Worker.IndexOf('[void](Invoke-WorkerBinaryGit $tiny @(''worktree'',''add'',''--quiet'',''--detach'',$worker))', [StringComparison]::Ordinal)
$w10WorkerRegistered = $w10Worker.IndexOf('$registered = $true', [StringComparison]::Ordinal)
$w10WorkerFinallyMatch = [regex]::Match($w10Worker, '(?m)^finally \{')
$w10WorkerFinally = $(if ($w10WorkerFinallyMatch.Success) { $w10WorkerFinallyMatch.Index } else { -1 })
$w10WorkerRemove = $w10Worker.IndexOf('[void](Invoke-WorkerBinaryGit $tiny @(''worktree'',''remove'',''--force'',$worker))', [StringComparison]::Ordinal)
$w10WorkerTree = $w10Worker.IndexOf('Remove-OwnedTestTree $scratch (Join-Path $repo ''artifacts'')', [StringComparison]::Ordinal)
$w10WorkerAbsent = $w10Worker.IndexOf('Check (-not (Test-Path -LiteralPath $scratch)) ''fixture and registered worktree removed''', [StringComparison]::Ordinal)
$w10WorkerRecursive = @([regex]::Matches($w10Worker, '\[IO\.Directory\]::Delete\([^()]*,\s*\$true\)')).Count
Assert-True ($w10Worker.Length -gt 0 -and $w10WorkerAdd -ge 0 -and $w10WorkerRegistered -gt $w10WorkerAdd -and
    $w10WorkerFinally -gt $w10WorkerRegistered -and $w10WorkerRemove -gt $w10WorkerFinally -and $w10WorkerTree -gt $w10WorkerRemove -and
    $w10WorkerAbsent -gt $w10WorkerTree -and $w10WorkerRecursive -eq 0) (
    "w10-tests-scripts-1: the worker-cleanup test removes its own scratch tree and registered worktree in its finally, then checks they are gone (add at $w10WorkerAdd, registered at $w10WorkerRegistered, finally at $w10WorkerFinally, worktree remove at $w10WorkerRemove, tree removal at $w10WorkerTree, absence check at $w10WorkerAbsent, recursive deletes $w10WorkerRecursive)")
$w10Shutdown = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Test-InstallerShutdown.ps1') -Raw)
$w10ShutdownFinally = $w10Shutdown.IndexOf('$cleanupFailures = New-Object', [StringComparison]::Ordinal)
$w10ShutdownThrow = $w10Shutdown.IndexOf('throw $primaryFailure', [StringComparison]::Ordinal)
$w10ShutdownGuard = $w10Shutdown.IndexOf('(Split-Path -Leaf $scratch) -cnotmatch ''^[0-9a-f]{32}$''', [StringComparison]::Ordinal)
$w10ShutdownLinks = $w10Shutdown.IndexOf('elseif (@(Get-ChildItem -LiteralPath $scratch -Recurse -Force -Attributes ReparsePoint).Count -gt 0) {', [StringComparison]::Ordinal)
$w10ShutdownDelete = $w10Shutdown.IndexOf('[IO.Directory]::Delete($scratch, $true)', [StringComparison]::Ordinal)
$w10ShutdownRecursive = @([regex]::Matches($w10Shutdown, '\[IO\.Directory\]::Delete\([^()]*,\s*\$true\)')).Count
Assert-True ($w10Shutdown.Length -gt 0 -and $w10ShutdownFinally -ge 0 -and $w10ShutdownThrow -gt $w10ShutdownFinally -and
    $w10ShutdownGuard -gt $w10ShutdownThrow -and $w10ShutdownLinks -gt $w10ShutdownGuard -and $w10ShutdownDelete -gt $w10ShutdownLinks -and
    $w10ShutdownRecursive -eq 1 -and $w10Shutdown.Contains('their scratch folder is kept for inspection: $scratch')) (
    "w10-tests-scripts-1: the installer shutdown test removes its own scratch tree after its failure throw, leaf and reparse points checked first (finally at $w10ShutdownFinally, throw at $w10ShutdownThrow, guard at $w10ShutdownGuard, reparse at $w10ShutdownLinks, delete at $w10ShutdownDelete, recursive deletes $w10ShutdownRecursive)")
# EVERY MSI LIFECYCLE -Apply REFUSES AN APPLIED FIXTURE BEFORE ANY MSI RUNS (N-audit-1106-369). Both refusals (a prior
# lifecycle-result.json, a prior lifecycle log or sidecar) were inside `if ($ObserveMaintenanceLog)`, so a plain second
# -Apply installed v1 and overwrote the logs first. Asserted as the CONDITION: each refusal's `if` tests only the file's
# existence, with no switch beside it, and the result-file refusal is a top-level statement; ORDER: both come before the
# first Invoke-OwnedMsi call.
$w10Life = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Test-IsolatedMsiLifecycle.ps1') -Raw)
$w10LifeResult = [regex]::Match($w10Life, '(?m)^if \(\[IO\.File\]::Exists\(\(Fixture-Path ''lifecycle-result\.json''\)\)\) \{ throw ''Apply requires a never-applied fixture')
$w10LifeLogs = [regex]::Match($w10Life, '(?m)^\s+if \(\[IO\.File\]::Exists\(\(Fixture-Path \(\$family\.Name \+ ''\\'' \+ \$name \+ \$suffix\)\)\)\) \{ throw ''Apply refuses to overwrite')
$w10LifeFirstMsi = $w10Life.IndexOf("Invoke-OwnedMsi -Name 'install-v1'", [StringComparison]::Ordinal)
Assert-True ($w10Life.Length -gt 0 -and $w10LifeFirstMsi -ge 0 -and $w10LifeResult.Success -and $w10LifeLogs.Success -and
    $w10LifeResult.Index -lt $w10LifeFirstMsi -and $w10LifeLogs.Index -lt $w10LifeFirstMsi) (
    "w10-tests-scripts-1: every MSI lifecycle -Apply refuses an applied fixture before its first MSI (result refusal $($w10LifeResult.Success), log refusal $($w10LifeLogs.Success), first MSI at $w10LifeFirstMsi)")
# ---- burndown/w10-options-ui-1 ----
# THE PANE'S ENFORCED SET IS THE SET THE HOST ENFORCES (N-bd-w9-docs-1-01). ModulesPaneControl.EnforcedPermissions is what
# the Modules pane tells a user the app enforces, and --module-host-selftest holds the tooltip's sentence to it; the
# enforcing itself is CompanionHost's, which checks a module's declaration with ModuleDeclares before a verb acts. Nothing
# tied the two: a gate added for another flag would leave the pane calling that flag a mere statement, and a gate removed
# would leave it promising enforcement the host no longer does. Comment-stripped: the flags named in the second argument
# of every ModuleDeclares call in CompanionHost.cs, against the flags named in the constant, both directions. WITNESS:
# the constant and the method were found and the read sees the Audio gate, so an empty match cannot pass as agreement.
$w10ouHostCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Plugins\CompanionHost.cs') -Raw)
$w10ouPaneCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\Portable\Wpf\ModulesPaneControl.cs') -Raw)
$w10ouGated = New-Object 'System.Collections.Generic.SortedSet[string]'
foreach ($w10ouCall in [regex]::Matches($w10ouHostCode, '(?<![\w.])ModuleDeclares\(\s*[^,()]+,\s*([^()]+?)\s*\)')) {
    foreach ($w10ouFlag in [regex]::Matches($w10ouCall.Groups[1].Value, 'ModulePermissions\.(\w+)')) { [void] $w10ouGated.Add($w10ouFlag.Groups[1].Value) }
}
$w10ouConst = [regex]::Match($w10ouPaneCode, 'internal const ModulePermissions EnforcedPermissions = ([^;]+);')
$w10ouEnforced = New-Object 'System.Collections.Generic.SortedSet[string]'
foreach ($w10ouFlag in [regex]::Matches($w10ouConst.Groups[1].Value, 'ModulePermissions\.(\w+)')) { [void] $w10ouEnforced.Add($w10ouFlag.Groups[1].Value) }
Assert-True ($w10ouConst.Success -and $w10ouEnforced.Count -gt 0 -and $w10ouGated.Contains('Audio') -and
    $w10ouHostCode -cmatch 'private bool ModuleDeclares\(string moduleId, ModulePermissions required\)') (
    "w10-options-ui-1: WITNESS the host's ModuleDeclares gates and the pane's EnforcedPermissions were both read ($($w10ouGated.Count) gated, $($w10ouEnforced.Count) enforced)")
$w10ouUnlisted = @($w10ouGated | Where-Object { -not $w10ouEnforced.Contains($_) })
Assert-True ($w10ouUnlisted.Count -eq 0) (
    "w10-options-ui-1: every flag CompanionHost gates with ModuleDeclares is in the pane's EnforcedPermissions" +
    $(if ($w10ouUnlisted.Count) { ' -- not in the set: ' + ($w10ouUnlisted -join ', ') } else { '' }))
$w10ouUngated = @($w10ouEnforced | Where-Object { -not $w10ouGated.Contains($_) })
Assert-True ($w10ouUngated.Count -eq 0) (
    "w10-options-ui-1: every flag in the pane's EnforcedPermissions has a ModuleDeclares gate in CompanionHost" +
    $(if ($w10ouUngated.Count) { ' -- no gate: ' + ($w10ouUngated -join ', ') } else { '' }))
# ---- burndown/w10-host-1 ----
# THE LIVE SMOKE TEST JUDGES ITS CATALOG BEFORE ANY DOWNLOAD (N-audit-1106-244). --catalog-selftest drives the verdict,
# OnlineCatalogProblem, offline; the online test needs the network no gate has, so its use of the verdict is pinned
# here: the fetched catalog is judged, a problem clears ok, and both come before the first download.
$w10Online = Get-MethodBody $remoteCatalogCodeHost 'internal static bool OnlineSelfTest()' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($w10Online.Length -gt 0) 'w10-host-1: OnlineSelfTest was located'
$w10Judged = $w10Online.IndexOf('string problem = OnlineCatalogProblem(catalog);', [StringComparison]::Ordinal)
$w10Download = $w10Online.IndexOf('DownloadVerifiedAsync(', [StringComparison]::Ordinal)
Assert-True ($w10Judged -ge 0 -and $w10Download -gt $w10Judged -and
    $w10Online.Substring([Math]::Max(0, $w10Judged)) -cmatch '^string problem = OnlineCatalogProblem\(catalog\);\s*if \(problem != null\)\s*\{\s*ok = false;') (
    'w10-host-1: the online test judges the fetched catalog and fails on its problem before any download')

# REMOVE TAKES A COMPANION THE USER CHOSE, NEVER A BORN ONE (N-audit-1106-246, N-bd-w2-host-1-01). The tray row, the
# Companions pane's button and the ABI's RemoveOne all offer it for an OnScreenMix count, which leaves born companions
# out; walking every pet newest-first removed the hatchling instead. StartUp needs a live desktop, so the delegation is
# pinned: RemoveOnePet's body is the call to RemoveOneChosenPet, whose skip the w2-host-1 block pins, with no walk of its
# own (WITNESS: the old walk's line matches the absent pattern).
$w10Remove = Get-MethodBody $startUpCodeHost 'public bool RemoveOnePet(string id)' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($w10Remove.Length -gt 0) 'w10-host-1: RemoveOnePet was located'
$w10OldWalk = '                if (pet == null) continue;'
Assert-True ($w10Remove -cmatch '^public bool RemoveOnePet\(string id\)\s*\{\s*return RemoveOneChosenPet\(id\);\s*\}\s*$' -and
    $w10Remove -cnotmatch 'if \(pet == null\) continue;' -and $w10OldWalk -cmatch 'if \(pet == null\) continue;') (
    'w10-host-1: Remove takes one of the companions the user chose, through RemoveOneChosenPet (WITNESS: the old walk matches)')
# ---- burndown/w11-options-ui-1 ----
# UNINSTALL REMOVES EVERY COMPANION OF THE TYPE BEFORE ITS FOLDER GOES, BORN ONES INCLUDED (N-bd-w10-host-1-01). The pane
# called RemoveOnePet once per pet its card counted, an OnScreenMix count that leaves born companions out, so a hatchling
# of the type kept running from the deleted folder until exit. --shimeji-window-selftest drives the selection
# (StartUp.PetsOfInstalledType); the pane's confirmation dialog and StartUp's live desktop are out of a self-test's reach,
# so the wiring is pinned here. ORDER: the removal comes before the delete. ARGUMENT: the id. ABSENCE: no RemoveOnePet
# and no count loop in the pane, no born test in RemoveEveryPetOfType. WITNESS: the old loop's line matches the absent
# count pattern, and RemoveOneChosenPet's body matches the absent born pattern.
$w11Uninstall = Get-MethodBody $companionsPaneCodeHost 'private void UninstallPet(string id, string name)' @("`n        private ", "`n        internal ", "`n        public ")
$w11Every = Get-MethodBody $startUpCodeHost 'internal int RemoveEveryPetOfType(string id)' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($w11Uninstall.Length -gt 0 -and $w11Every.Length -gt 0 -and $w2Chosen.Length -gt 0) 'w11-options-ui-1: UninstallPet, RemoveEveryPetOfType and RemoveOneChosenPet were located'
# Re-pointed in marathon-1201's tick round four (Codex B's review of d489e9b7: the pane took the companions off the screen
# before the delete could refuse): the pane hands RemoveFromScreen to the one locked plain-folder delete, which calls it
# only once the delete is admitted, after the folder is classified again under the library's lease, and before the folder
# goes. ORDER in DeletePlainFolder: the refusal's return, the removal, the delete. ABSENCE: the pane itself calls neither
# RemoveEveryPetOfType nor RemoveFromScreen.
$w11Screen = Get-MethodBody $companionsPaneCodeHost 'private static void RemoveFromScreen(string id)' @("`n        private ", "`n        internal ", "`n        public ")
$w11HostCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Plugins\CompanionHost.cs') -Raw)
$w11Plain = Get-MethodBody $w11HostCode 'internal static string DeletePlainFolder(string typeId, string libraryRoot, Action<string> beforeDelete, string confirmedIdentity = null)' @("`n        public ", "`n        private ", "`n        internal ", "`n        ///")
$w11Delete = $w11Uninstall.IndexOf('CompanionManagerBridge.DeletePlainFolder(id, library, RemoveFromScreen, confirmed.Identity);', [StringComparison]::Ordinal)
$w11Refused = $w11Plain.IndexOf('if (refusal != null) return refusal;', [StringComparison]::Ordinal)
$w11ConfirmedRefused = $w11Plain.IndexOf('if (catalogRefusal != null) return catalogRefusal;', [StringComparison]::Ordinal)
$w11Removal = $w11Plain.IndexOf('beforeDelete?.Invoke(typeId);', [StringComparison]::Ordinal)
$w11FolderGone = $w11Plain.IndexOf('DeleteConfirmedTree(current);', [StringComparison]::Ordinal)
$w11OtherRemoval = $w11Plain.IndexOf('if (beforeDelete != null) beforeDelete(typeId);', [StringComparison]::Ordinal)
$w11OtherFolderGone = $w11Plain.IndexOf('if (Directory.Exists(directory)) Directory.Delete(directory, true);', [StringComparison]::Ordinal)
$w11OldLoop = '                for (int i = 0; i < onScreen; i++)'
Assert-True ($w11Delete -ge 0 -and $w11Screen -cmatch 'Program\.Mainthread\.RemoveEveryPetOfType\(id\);' -and
    $w11ConfirmedRefused -ge 0 -and $w11Removal -gt $w11ConfirmedRefused -and $w11FolderGone -gt $w11Removal -and
    $w11Refused -ge 0 -and $w11OtherRemoval -gt $w11Refused -and $w11OtherFolderGone -gt $w11OtherRemoval -and
    $w11Uninstall -cnotmatch 'RemoveEveryPetOfType\(|RemoveFromScreen\(' -and
    $w11Uninstall -cnotmatch 'RemoveOnePet\(' -and $w11Uninstall -cnotmatch 'i < onScreen' -and $w11OldLoop -cmatch 'i < onScreen') (
    "w11-options-ui-1: Uninstall removes every companion of the type through RemoveEveryPetOfType before the delete, and only once the delete is admitted, with no counted RemoveOnePet loop (WITNESS: the old loop matches; delete call at $w11Delete, refusal at $w11Refused, removal at $w11Removal, folder deleted at $w11FolderGone)")
Assert-True ($w11Every -cmatch 'foreach \(FormCompanion pet in PetsOfInstalledType\(sheeps, iSheeps, petEntries, id\)\)\s*if \(RemovePetInstance\(pet\)\) removed\+\+;' -and
    $w11Every -cnotmatch 'bornPets' -and $w2Chosen -cmatch 'bornPets\.Contains\(pet\)') (
    'w11-options-ui-1: RemoveEveryPetOfType removes every window the selection takes, with no born test of its own (WITNESS: RemoveOneChosenPet''s born test matches)')

# ---- burndown/w11-tests-scripts-1 ----
# THE STAND-DOWN PROBE'S REPLICA READS WHAT THE APP'S WALK READS, IN ITS ORDER, AND DECIDES BY ITS RULES
# (N-audit-1106-342, N-bd-w2-tests-scripts-1-03). tests\fullscreen-standdown-probe\Program.cs replicates
# FullscreenScan.BlockedMonitors call for call, to count it and as the stand-down probe's INCONCLUSIVE oracle, and it
# fell behind the click-through rule and the framed-maximised rule: it read neither GWL_EXSTYLE nor IsZoomed. The app's
# arguments after the rect are read from its comment-stripped Offer call and each is mapped to the replica's counted
# read, so an argument the app adds that the replica does not read fails here by name. ORDER in the replica's callback:
# the rect, each read in the app's argument order, the pet check, the click-through skip, the size check, then the
# blocked verdict conditioned on the window not being framed maximized. The copied constants equal the app's, and the
# framed read short-circuits on IsZoomed before it reads GWL_STYLE, as DesktopWindows.IsFramedMaximised does.
$w11Probe = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\fullscreen-standdown-probe\Program.cs') -Raw)
$w11ProbeStops = @("`n    private ", "`n    internal ", "`n    public ")
$w11Core = Get-MethodBody $w11Probe 'private static bool[] BlockedMonitorsCore(ICollection<IntPtr> petHandles, Rectangle[] screens, IntPtr[] deciders)' $w11ProbeStops
$w11Framed = Get-MethodBody $w11Probe 'private static bool CountedIsFramedMaximised(IntPtr h)' $w11ProbeStops
$w11AppCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\FullscreenScan.cs') -Raw)
$w11AppWindows = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\DesktopWindows.cs') -Raw)
$w11AppScan = Get-MethodBody $w11AppCode 'public static bool[] BlockedMonitors(ICollection<IntPtr> petHandles)' @("`n        private ", "`n        internal ", "`n        public ")
$w11AppOffer = [regex]::Match($w11AppScan, 'decider\.Offer\(hWnd, Rectangle\.FromLTRB\(r\.Left, r\.Top, r\.Right, r\.Bottom\)((?:, \w+\(hWnd\))*)\);')
$w11AppArgs = @([regex]::Matches($w11AppOffer.Groups[1].Value, '(\w+)\(hWnd\)') | ForEach-Object { $_.Groups[1].Value })
Assert-True ($w11Core.Length -gt 0 -and $w11Framed.Length -gt 0 -and $w11AppOffer.Success -and $w11AppArgs.Count -gt 0) (
    "w11-tests-scripts-1: WITNESS the probe's replica, its framed read and the app's Offer call were all located ($($w11AppArgs.Count) argument(s) after the rect)")
$w11ReadFor = @{ 'ExtendedStyle' = 'int extendedStyle = CountedExtendedStyle(hWnd);'; 'IsFramedMaximised' = 'bool framedMaximised = CountedIsFramedMaximised(hWnd);' }
$w11At = $w11Core.IndexOf('if (!GetWindowRect(hWnd, out r)) return true;', [StringComparison]::Ordinal)
$w11Unread = @()
foreach ($w11Arg in $w11AppArgs) {
    $w11Next = $(if ($w11ReadFor.ContainsKey($w11Arg)) { $w11Core.IndexOf($w11ReadFor[$w11Arg], [StringComparison]::Ordinal) } else { -1 })
    if ($w11At -lt 0 -or $w11Next -le $w11At) { $w11Unread += $w11Arg } else { $w11At = $w11Next }
}
$w11PetAt = $w11Core.IndexOf('if (petHandles != null && petHandles.Contains(hWnd)) return true;', [StringComparison]::Ordinal)
Assert-True ($w11Unread.Count -eq 0 -and $w11PetAt -gt $w11At) (
    "w11-tests-scripts-1: the probe's replica reads each argument the app's walk offers after the rect, in the app's order, before its pet check" +
    $(if ($w11Unread.Count) { ' -- not read, or out of order: ' + ($w11Unread -join ', ') } else { '' }))
$w11SkipAt = $w11Core.IndexOf('if ((extendedStyle & ClickThroughStyle) == ClickThroughStyle) return true;', [StringComparison]::Ordinal)
$w11SizeAt = $w11Core.IndexOf('if (bounds.Width <= 0 || bounds.Height <= 0) return true;', [StringComparison]::Ordinal)
$w11BlockAt = $w11Core.IndexOf('if (!framedMaximised && IsFullscreenOnMonitor(bounds, mon)) blocked[i] = true;', [StringComparison]::Ordinal)
$w11AppClick = [regex]::Match($w11AppCode,'internal const int ClickThroughStyle = ([^;]+);').Groups[1].Value
$w11ProbeClick = [regex]::Match($w11Probe, 'private const int ClickThroughStyle = ([^;]+);').Groups[1].Value
$w11AppFrame = [regex]::Matches($w11AppWindows, 'private const int (WS_CAPTION|WS_THICKFRAME) = (0x[0-9A-Fa-f]+);') | ForEach-Object { $_.Groups[1].Value + '=' + $_.Groups[2].Value }
$w11ProbeFrame = [regex]::Matches($w11Probe, 'private const int (WS_CAPTION|WS_THICKFRAME) = (0x[0-9A-Fa-f]+);') | ForEach-Object { $_.Groups[1].Value + '=' + $_.Groups[2].Value }
$w11ZoomAt = $w11Framed.IndexOf('if (!IsZoomed(h)) return false;', [StringComparison]::Ordinal)
$w11StyleAt = $w11Framed.IndexOf('GetWindowLong(h, GWL_STYLE)', [StringComparison]::Ordinal)
Assert-True ($w11SkipAt -gt $w11PetAt -and $w11SizeAt -gt $w11SkipAt -and $w11BlockAt -gt $w11SizeAt -and
    $w11AppClick.Length -gt 0 -and $w11ProbeClick -ceq $w11AppClick -and
    @($w11AppFrame).Count -eq 2 -and (@($w11ProbeFrame) -join ',') -ceq (@($w11AppFrame) -join ',') -and
    $w11ZoomAt -ge 0 -and $w11StyleAt -gt $w11ZoomAt -and
    $w11Framed -cmatch 'return \(style & WS_CAPTION\) == WS_CAPTION \|\| \(style & WS_THICKFRAME\) != 0;') (
    "w11-tests-scripts-1: the probe's replica skips a click-through window and never calls a framed maximized window fullscreen, with the app's constants (pet at $w11PetAt, skip at $w11SkipAt, size at $w11SizeAt, verdict at $w11BlockAt, zoomed at $w11ZoomAt, style at $w11StyleAt)")
# THE REGISTRY CONCURRENCY PROBE REMOVES ITS EVIDENCE FOLDER ON A PASS AND KEEPS IT ON A FAILURE (N-bd-w10-tests-scripts-1-01).
# tests\Test-PetTypeRegistryConcurrency.ps1 kept artifacts\pettyperegistry-concurrency-<guid> on every run, and the gate runs
# it. ORDER, comment-stripped: the finally's failure branch writes the report and says where the folder is kept; past the
# finally (which a failing run leaves by its throw), the leaf check, the reparse-point refusal, the recursive delete of
# $evidence (the only recursive delete in the file), then the report written only when the folder survived. The report is
# written in exactly those two places, so the old unconditional write in the finally fails here too.
$w11Reg = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Test-PetTypeRegistryConcurrency.ps1') -Raw)
$w11RegFinally = $w11Reg.IndexOf("`nfinally {", [StringComparison]::Ordinal)
$w11RegKeep = $w11Reg.IndexOf('    if (-not $passed) {', [StringComparison]::Ordinal)
$w11RegKept = $w11Reg.IndexOf('its evidence folder is kept for inspection: $evidence', [StringComparison]::Ordinal)
$w11RegGuard = $w11Reg.IndexOf('(Split-Path -Leaf $evidence) -cnotmatch ''^pettyperegistry-concurrency-[0-9a-f]{32}$''', [StringComparison]::Ordinal)
$w11RegLinks = $w11Reg.IndexOf('elseif (@(Get-ChildItem -LiteralPath $evidence -Recurse -Force -Attributes ReparsePoint).Count -gt 0) {', [StringComparison]::Ordinal)
$w11RegDelete = $w11Reg.IndexOf('[IO.Directory]::Delete($evidence, $true)', [StringComparison]::Ordinal)
$w11RegSurvived = $w11Reg.IndexOf('if (-not $evidenceRemoved) {', [StringComparison]::Ordinal)
$w11RegRecursive = @([regex]::Matches($w11Reg, '\[IO\.Directory\]::Delete\([^()]*,\s*\$true\)')).Count
$w11RegWrites = @([regex]::Matches($w11Reg, '\[IO\.File\]::WriteAllText\(\(Join-Path \$evidence ''result\.json''\)') | ForEach-Object { $_.Index })
Assert-True ($w11Reg.Length -gt 0 -and $w11RegFinally -ge 0 -and $w11RegKeep -gt $w11RegFinally -and $w11RegKept -gt $w11RegKeep -and
    $w11RegGuard -gt $w11RegKept -and $w11RegLinks -gt $w11RegGuard -and $w11RegDelete -gt $w11RegLinks -and
    $w11RegSurvived -gt $w11RegDelete -and $w11RegRecursive -eq 1 -and $w11RegWrites.Count -eq 2 -and
    $w11RegWrites[0] -gt $w11RegKeep -and $w11RegWrites[0] -lt $w11RegKept -and $w11RegWrites[1] -gt $w11RegSurvived) (
    "w11-tests-scripts-1: the registry concurrency probe removes its evidence folder on a pass and keeps it on a failure, leaf and reparse points checked first (finally at $w11RegFinally, keep at $w11RegKeep, guard at $w11RegGuard, reparse at $w11RegLinks, delete at $w11RegDelete, survived at $w11RegSurvived, recursive deletes $w11RegRecursive, report writes $($w11RegWrites.Count))")
# ---- burndown/w12-host-1 ----
# AN UNINSTALL DROPS THE TYPE'S BIRTHS STILL QUEUED (N-bd-w11-options-ui-1-01). A birth requested at one tick step waits in
# the world's pending list with no window until the next, so RemoveEveryPetOfType's window walk cannot find it, and at the
# next step OpenBornTickPet opened a window for it from the type whose folder had just been deleted.
# --shimeji-window-selftest drives StartUp.RemovePendingBirthsOfInstalledType through the real tick host and registry;
# StartUp's live desktop is out of a self-test's reach, so the wiring is pinned here: the drop is RemoveEveryPetOfType's
# first statement, unconditional, with the app's tick host, the uninstalled id and the map OpenBornTickPet looks a born
# window's entry up in. WITNESS: OpenBornTickPet's lookup is in tickEntries by the type's name (through StartUp.EntryForBirth
# since F-A30, lane pfshim, which falls back to the type's owner only when the table has no entry for that name).
$w12Every = Get-MethodBody $startUpCodeHost 'internal int RemoveEveryPetOfType(string id)' @("`n        private ", "`n        internal ", "`n        public ")
$w12Born = Get-MethodBody $startUpCodeHost 'private FormCompanion OpenBornTickPet(Shimeji.TickHostType type)' @("`n        private ", "`n        internal ", "`n        public ")
Assert-True ($w12Every.Length -gt 0 -and $w12Born.Length -gt 0 -and $w12Born -cmatch 'CompanionTypeRegistry\.Entry entry = EntryForBirth\(tickEntries, type\.Type\.Name, type\.Owner\);' -and
    $startUpCodeHost -cmatch 'if \(entries != null && typeName != null && entries\.TryGetValue\(typeName, out entry\)\) return entry;') (
    'w12-host-1: WITNESS RemoveEveryPetOfType and OpenBornTickPet were located, and OpenBornTickPet looks a born window''s entry up in tickEntries by type name')
Assert-True ($w12Every -cmatch '^internal int RemoveEveryPetOfType\(string id\)\s*\{\s*RemovePendingBirthsOfInstalledType\(tickHost, tickEntries, id\);\s*int removed = 0;') (
    'w12-host-1: an uninstall first drops the births of the type still queued in the app''s tick host, through the entries OpenBornTickPet reads')

# ---- burndown/w13-shimeji-host-1 ----
# A DEGRADED LEG IS SAID ON THE CONSOLE (N-bd-w12-review-02). A self-test that cannot exercise a leg on this machine writes
# a DEGRADED line into its marker; Invoke-SelfTests.ps1 deletes the marker after a green run and CI prints only the
# runner's console, so a degraded run read exactly as a full one. Comment-stripped and in ORDER: the runner reads the
# marker for DEGRADED lines after it grades FAIL/EXC under a green exit, names them in a verdict conditioned on finding one,
# and only then prints the plain ok. WITNESS: the runner was read, still grades FAIL/EXC, and still prints a plain ok.
$w13Runner = Remove-PsLineComments $selfTestsSource
$w13Unfolded = $w13Runner.IndexOf('$unfolded = @(Select-String -LiteralPath $markerPath', [StringComparison]::Ordinal)
$w13Scan = $w13Runner.IndexOf('$degraded = @(Select-String -LiteralPath $markerPath -Pattern ''^\s*(\[[^\]]*\]\s*)?(NOTE:\s*)?DEGRADED:'')', [StringComparison]::Ordinal)
$w13Said = $w13Runner.IndexOf('if ($degraded.Count -gt 0) {', [StringComparison]::Ordinal)
$w13Verdict = $w13Runner.IndexOf('Write-Host (''  ok    {0} -- DEGRADED ({1} leg(s) not exercised here){2}'' -f $flag, $degraded.Count, $census)', [StringComparison]::Ordinal)
$w13Plain = $w13Runner.IndexOf('Write-Host (''  ok    {0}{1}'' -f $flag, $census) -ForegroundColor DarkGray', [StringComparison]::Ordinal)
Assert-True ($w13Runner.Length -gt 0 -and $w13Unfolded -ge 0 -and $w13Plain -ge 0) (
    'w13-shimeji-host-1: WITNESS Invoke-SelfTests.ps1 was read, grades a FAIL/EXC line under a green exit and prints a plain ok')
Assert-True ($w13Scan -gt $w13Unfolded -and $w13Said -gt $w13Scan -and $w13Verdict -gt $w13Said -and $w13Plain -gt $w13Verdict) (
    'w13-shimeji-host-1: the self-test runner reads DEGRADED lines from a green marker and names them beside the verdict, before any plain ok (N-bd-w12-review-02)')

# ---- burndown/w14-host-1 ----
# AN UNINSTALL TAKES THE TYPE'S REGISTRY ENTRY OFF ITS ID (N-bd-w13-review-05). A companion can still hold the entry after
# the uninstall (a kept window whose companion had transformed into the type), and StageExtraType answered every later
# stage of the id with that live entry, so when the deleted library copy shadowed a bundled copy with the same id, a Breed
# or an Add of the id drew the deleted copy's sprites. --shimeji-window-selftest drives StartUp.ForgetInstalledEntry
# through the real tick host and registry; StartUp's live desktop is out of a self-test's reach, so the wiring is pinned
# here: the forget follows the window walk directly, unconditional, with the app's registry and the uninstalled id, and the
# method returns right after it. That is a positive match, so an empty body fails it by itself. WITNESS: the static the
# call names takes the entry it finds under the id off through CompanionTypeRegistry.Forget, which keeps a held entry
# alive; DropIfUnused, the defect's shape, leaves a held entry on its id. The witness asserts nothing an earlier block
# asserts, so it can be the failure the run reports. It used to re-check that RemoveEveryPetOfType was located and walks
# the windows PetsOfInstalledType selects, which the w11-options-ui-1 block asserts first, so no input could make it the
# failure (w14 review); the walk stays that block's to pin.
$w14Every = Get-MethodBody $startUpCodeHost 'internal int RemoveEveryPetOfType(string id)' @("`n        private ", "`n        internal ", "`n        public ")
# N-bd-w14-review-08 (marathon 1201, host lane): the witness matched the lookup followed by any text without ; { or }, so a
# negated condition, an added false conjunct or an extra installed-type test kept it true while nothing was ever forgotten.
# It now pins the whole comment-stripped body: one declaration, then the forget as the body of an if whose condition is
# EXACTLY the real one, compared as text.
$w14Forget = Get-MethodBody $startUpCodeHost 'internal static void ForgetInstalledEntry(CompanionTypeRegistry registry, string typeId)' @("`n        private ", "`n        internal ", "`n        public ")
$w14ForgetCondition = 'registry != null && registry.TryGet(typeId, out entry) && IsOfInstalledType(entry, typeId)'
$w14ForgetShape = $w14Forget -cmatch '^internal static void ForgetInstalledEntry\(CompanionTypeRegistry registry, string typeId\)\s*\{\s*CompanionTypeRegistry\.Entry entry;\s*if \((?<condition>[^\r\n]*)\)\s*registry\.Forget\(entry\);\s*\}\s*$'
$w14ForgetFound = if ($w14ForgetShape) { $Matches['condition'] } else { '<no single if/Forget body>' }
Assert-True ($w14Forget.Length -gt 0 -and $w14ForgetShape -and $w14ForgetFound -ceq $w14ForgetCondition) (
    'w14-host-1: WITNESS ForgetInstalledEntry was located and takes the entry it finds under the id off through CompanionTypeRegistry.Forget, ' +
    'under exactly the condition ' + $w14ForgetCondition + ' (N-bd-w14-review-08; found: ' + $w14ForgetFound + ')')
Assert-True ($w14Every -cmatch 'if \(RemovePetInstance\(pet\)\) removed\+\+;\s*ForgetInstalledEntry\(registry, id\);\s*return removed;') (
    'w14-host-1: an uninstall takes the type''s registry entry off its id after its windows, through the app''s registry (N-bd-w13-review-05)')
# ---- burndown/w14-packaging-ci-1 ----
# A BUILD MACHINE'S IDENTITY IN A COMMITTED ZIP (N-bd-w13-contracts-1-02). The freshness check's shipped-DLL scan read the
# CodeView string and the embedded PDB's Document table, so all eight committed zips passed while every ModuleKit.dll in
# them carried a Source Link record mapping its build folder, one under a user profile. Get-BuildIdentityFindings in
# packaging\EmbeddedPortablePdb.ps1 now judges the PDB's records, the inflated PDB and the DLL bytes too.
# BEHAVIOUR first, unlike the rest of this file: the committed zips are the scan's only real input and stay red until the
# release republishes them, so the oracle for its rules is Test-BuildIdentityScan's synthetic images, one assertion per
# leg with the leg's name in the label. Dot-sourced inside a child scope so its helpers stay out of this file's.
# Then the WIRING, comment-stripped and in ORDER (RULINGS R-9 kept master's zip loop verbatim and put the identity scan
# in a pass of its own after the legacy WITNESS; N-bd-w14-review-06 turned every decision into a sentence the file's last
# statement throws): the freshness check proves the scan before the zip loop and refuses on a failed leg; the
# build-identity pass re-reads every zip and turns each DLL's findings into lines naming the zip, the DLL and the kind; a
# finding adds a verdict that the run's one throw carries; and no offender line quotes a path the scan found (OURS'
# CodeView and document lines did; master's lines are counts).
# WITNESS: the legs ran; the zip loop hands every zip to master's Get-ModuleZipPrivacyVerdict, which reads each DLL of
# ours and scans the CodeView string; and the identity pass after the loop reads every zip's own DLLs.
$w14Legs = @(& { . (Join-Path $repoRoot 'packaging\EmbeddedPortablePdb.ps1'); Test-BuildIdentityScan })
# EXACTLY fourteen legs, not "some" (eleven until N-bd-w14-review-07 added three UNC spellings): a leg deleted from Test-BuildIdentityScan leaves its rule with no grader and every
# remaining leg green, and only the count can see that.
Assert-True ($w14Legs.Count -eq 14) "w14-packaging-ci-1: WITNESS the build-identity scan's synthetic proof ran exactly its 14 legs (ran $($w14Legs.Count))"
foreach ($w14Leg in $w14Legs) {
    Assert-True ($w14Leg.Passed) ("w14-packaging-ci-1: the build-identity scan proves the leg: $($w14Leg.Name) ($($w14Leg.Detail))")
}
$w14Fresh = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'packaging\Test-ModulePublishFreshness.ps1') -Raw)
$w14Loop = $w14Fresh.IndexOf('foreach ($bpZip in $buildPathZips) {', [StringComparison]::Ordinal)
$w14LoopEnd = -1
if ($w14Loop -ge 0) { $w14LoopEnd = $w14Fresh.IndexOf("`n}", $w14Loop, [StringComparison]::Ordinal) }
$w14LoopPattern = $w14Fresh.IndexOf('CodeViewPattern = $buildPathPattern', [StringComparison]::Ordinal)
$w14LoopVerdict = $w14Fresh.IndexOf('$bpVerdict = Get-ModuleZipPrivacyVerdict @bpArguments', [StringComparison]::Ordinal)
# Master's per-zip verdict is a function DEFINED BEFORE the loop, so its DLL read and its CodeView scan are found inside
# its own body (to the next line-start function), never by position against the loop.
$w14VerdictAt = $w14Fresh.IndexOf('function Get-ModuleZipPrivacyVerdict {', [StringComparison]::Ordinal)
$w14VerdictBody = ''
if ($w14VerdictAt -ge 0) {
    $w14VerdictEnd = $w14Fresh.IndexOf("`nfunction ", $w14VerdictAt + 1, [StringComparison]::Ordinal)
    if ($w14VerdictEnd -gt $w14VerdictAt) { $w14VerdictBody = $w14Fresh.Substring($w14VerdictAt, $w14VerdictEnd - $w14VerdictAt) }
}
$w14VerdictDlls = $w14VerdictBody.IndexOf('foreach ($dll in @(Read-ZipEntryBytes -ZipBytes $ZipBytes -EntryNames @($OurAssemblies))) {', [StringComparison]::Ordinal)
$w14CodeView = $w14VerdictBody.IndexOf('$codeView = $CodeViewPattern.Matches([Text.Encoding]::GetEncoding(28591).GetString($dll.Bytes)).Count', [StringComparison]::Ordinal)
$w14LegacyWitness = $w14Fresh.IndexOf('if ($legacyWithoutSourceLink.Count -gt 0) {', [StringComparison]::Ordinal)
$w14Pass = $w14Fresh.IndexOf('for ($bpIndex = 0; $bpIndex -lt $buildPathZips.Count; $bpIndex++) {', [StringComparison]::Ordinal)
$w14Entries = $w14Fresh.IndexOf('foreach ($bpDll in @(Read-ZipEntryBytes -ZipBytes $bpZipBytes -EntryNames @($ourAssemblies))) {', [StringComparison]::Ordinal)
$w14Proof = $w14Fresh.IndexOf('$identityProof = @(Test-BuildIdentityScan)', [StringComparison]::Ordinal)
$w14Refuse = $w14Fresh.IndexOf('if ($identityProof.Count -eq 0 -or $identityProofFailed.Count -gt 0) {', [StringComparison]::Ordinal)
$w14Judge = $w14Fresh.IndexOf('$identity = Get-BuildIdentityFindings -Image $bpDll.Bytes', [StringComparison]::Ordinal)
$w14Add = $w14Fresh.IndexOf('foreach ($kind in $identity.Findings) { $buildIdentityOffenders.Add($bpZip.Name + '' -> '' + $bpDll.FullName + '' : '' + $kind) }', [StringComparison]::Ordinal)
$w14Verdict = $w14Fresh.IndexOf('if ($buildIdentityOffenders.Count -gt 0) {', [StringComparison]::Ordinal)
$w14SourceLinkAdd = $w14Fresh.IndexOf('$verdicts.Add("$($sourceLinkOffenders.Count) published DLL(s) outside the LEGACY_PRESERVED set', [StringComparison]::Ordinal)
$w14VerdictAdd = $w14Fresh.IndexOf('$verdicts.Add("$($buildIdentityOffenders.Count) build-identity finding(s)', [StringComparison]::Ordinal)
$w14Misread = $w14Fresh.IndexOf('$verdicts.Add("WITNESS failed: the embedded PDB of "', [StringComparison]::Ordinal)
# The LAST throw of the list: the run's one throw is the file's last statement (N-bd-w14-review-06).
$w14Throw = $w14Fresh.LastIndexOf('throw ($verdicts -join '' '')', [StringComparison]::Ordinal)
Assert-True ($w14Fresh.Length -gt 0 -and $w14Loop -ge 0 -and $w14VerdictAt -ge 0 -and $w14VerdictAt -lt $w14Loop -and
             $w14VerdictDlls -ge 0 -and $w14CodeView -gt $w14VerdictDlls -and
             $w14LoopPattern -gt $w14Loop -and $w14LoopVerdict -gt $w14LoopPattern -and $w14LoopEnd -gt $w14LoopVerdict -and
             $w14Pass -gt $w14LoopEnd -and $w14Entries -gt $w14Pass) (
    'w14-packaging-ci-1: WITNESS the freshness check was read, its zip loop hands every zip to the verdict that reads each DLL of ours and scans the CodeView string, and the build-identity pass after it reads every zip''s own DLLs')
Assert-True ($w14Proof -ge 0 -and $w14Refuse -gt $w14Proof -and $w14Loop -gt $w14Refuse -and
             $w14Fresh.Substring($w14Refuse, $w14Loop - $w14Refuse) -cmatch '(?m)^[ \t]*throw \("The build-identity scan failed its own proof') (
    'w14-packaging-ci-1: the freshness check proves the build-identity scan on synthetic images before the zip loop and refuses on a failed leg')
Assert-True ($w14Judge -gt $w14Entries -and $w14Add -gt $w14Judge -and $w14Verdict -gt $w14Add) (
    'w14-packaging-ci-1: every one of our DLLs in every zip is judged for a build identity, each finding a line naming the zip, the DLL and the kind')
# ORDER (N-bd-w14-review-06): master's SourceLink decision adds its sentence after the zip loop and before the legacy
# WITNESS, the identity pass runs after that WITNESS, its verdict block adds the identity sentence, the compilation-options
# WITNESS adds its own after it, and the run's one throw comes last, with no other throw between the identity verdict
# block and it. The CONDITION of that throw is judged by the section runs below, not here.
Assert-True ($w14SourceLinkAdd -gt $w14LoopEnd -and $w14LegacyWitness -gt $w14SourceLinkAdd -and $w14Pass -gt $w14LegacyWitness -and
             $w14Verdict -gt $w14Pass -and $w14VerdictAdd -gt $w14Verdict -and $w14Misread -gt $w14VerdictAdd -and $w14Throw -gt $w14Misread -and
             $w14Fresh.IndexOf('throw', $w14Verdict, $w14Throw + 5 - $w14Verdict, [StringComparison]::Ordinal) -eq $w14Throw) (
    'w14-packaging-ci-1: a build-identity finding adds a verdict that the run''s one throw carries, after the build-path and SourceLink verdicts')
# Master's offender lines are COUNTS, and these three are every line its verdict adds: one that appends the match, a
# name or any other text is a different line and fails here (the section run below also judges a planted path).
$w14CountLines = @([regex]::Matches($w14VerdictBody, '(?m)^[ \t]*\$(?:buildPath|sourceLink)\.Add\(.*$') | ForEach-Object { $_.Value.Trim() })
$w14CountWanted = @(
    '$buildPath.Add($Name + '' -> '' + $dll.Name + " : $codeView CodeView build path(s)")',
    '$buildPath.Add($Name + '' -> '' + $dll.Name + " : $($privacy.AbsoluteDocumentCount) absolute embedded PDB document name(s)")',
    '$sourceLink.Add($Name + '' -> '' + $dll.Name + " : SourceLink record in $($privacy.SourceLinkPdbCount) embedded PDB(s)")')
Assert-True ($w14Fresh -cnotmatch '\$bpMatch\.Value' -and $w14Fresh -cnotmatch '\+ \$documentName\)' -and
             ($w14CountLines -join "`n") -ceq ($w14CountWanted -join "`n")) (
    'w14-packaging-ci-1: the shipped-DLL scan prints no path it found, neither a CodeView path nor a document name')
# THE SECTION RUN, NOT ONLY READ (the review of N-bd-w13-contracts-1-02; reworked at the step 11 merge, R-5). The order
# checks above cannot see a CONDITION that stops firing ("if ($scanVerdicts.Count -gt 1)", or a proof refusal fed "@()"),
# and a redaction check over source text bans only the spellings it names. So the shipped-DLL section's own text, cut
# from the comment-stripped freshness check in three pieces (the setup, the proof refusal, then master's zip loop through
# the build-identity pass, every verdict and witness and the run's one throw), is RUN in a child scope on the freshness
# check's OWN helpers,
# extracted by AST as tests\Test-ModulePublishFreshnessRules.ps1 extracts them, so the verdict, the hash, the legacy list
# and the tally are the real ones and no stub stands in for a reader. The input is a real zip holding one ModuleKit.dll,
# written under a scratch folder this file creates and removes; only the proof is stubbed, to pass (its legs are graded
# above) or, for the refusal, to fail one leg of two. What the section prints (Write-Host is stream 6) and the message it
# throws are captured and judged; a planted path must appear in neither.
$w14SetupAt = $w14Fresh.IndexOf('$buildPathPattern = [regex]', [StringComparison]::Ordinal)
$w14SetupEnd = $w14Fresh.IndexOf('$ourAssemblies = New-Object', [StringComparison]::Ordinal)
$w14ProofAt = $w14Fresh.IndexOf('$buildIdentityOffenders = [System.Collections.Generic.List[string]]::new()', [StringComparison]::Ordinal)
# Every freshness function the cut text calls, each defined exactly once (EmbeddedPortablePdb.ps1 supplies the rest).
$w14HelperNames = @('Read-ZipEntryBytes', 'Get-Sha256Hex', 'Get-LegacyModuleZipBaselines', 'Test-LegacyModuleZip',
                    'Get-ModuleZipPrivacyVerdict', 'Get-SourceLinkTallyLine', 'Select-BuildIdentityFindings')
$w14ParseTokens = $null
$w14ParseErrors = $null
$w14Ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repoRoot 'packaging\Test-ModulePublishFreshness.ps1'), [ref]$w14ParseTokens, [ref]$w14ParseErrors)
$w14Helpers = @(foreach ($w14HelperName in $w14HelperNames) {
    $w14Defined = @($w14Ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $w14HelperName }, $true))
    if ($w14Defined.Count -eq 1) { $w14Defined[0].Extent.Text }
})
$w14HelperText = $w14Helpers -join "`n"
$w14Cut = ($w14ParseErrors.Count -eq 0 -and $w14Helpers.Count -eq $w14HelperNames.Count -and
           $w14SetupAt -ge 0 -and $w14SetupEnd -gt $w14SetupAt -and $w14ProofAt -gt $w14SetupEnd -and $w14Loop -gt $w14ProofAt)
$w14SetupText = ''; $w14ProofText = ''; $w14LoopText = ''
if ($w14Cut) {
    $w14SetupText = $w14Fresh.Substring($w14SetupAt, $w14SetupEnd - $w14SetupAt)
    $w14ProofText = $w14Fresh.Substring($w14ProofAt, $w14Loop - $w14ProofAt)
    $w14LoopText = $w14Fresh.Substring($w14Loop)
}
$w14Whole = $w14SetupText + "`n" + $w14ProofText + "`n" + $w14LoopText
# The scratch folder: a fresh GUID-named child of TEMP, created below and removed after the runs, its absence asserted.
$w14ScratchParent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$w14Scratch = Join-Path $w14ScratchParent ('dac-hardening-w14-' + [Guid]::NewGuid().ToString('N'))
# THE ORDERING RUN (N-bd-w14-review-06): the freshness verdict block, then the Fortunes section, then the shipped-DLL
# section above, cut from the same comment-stripped text and run as one, with a planted version mismatch. The Fortunes
# section reads this checkout's own packs\collections.json and modules-dist\fortunes.zip, one DLL entry, read-only.
$w14FreshAt = $w14Fresh.IndexOf('$verdicts = New-Object ''Collections.Generic.List[string]''', [StringComparison]::Ordinal)
$w14FreshEnd = $w14Fresh.IndexOf('if (-not $declaredVersions.ContainsKey(''agentbroker'')) {', [StringComparison]::Ordinal)
$w14FortunesAt = $w14Fresh.IndexOf("try {`n    `$collectionsPath = Join-Path `$repoRoot 'packs\collections.json'", [StringComparison]::Ordinal)
$w14FortunesEnd = $w14Fresh.IndexOf(". (Join-Path `$PSScriptRoot 'EmbeddedPortablePdb.ps1')", [StringComparison]::Ordinal)
$w14OrderCut = ($w14Cut -and $w14FreshAt -ge 0 -and $w14FreshEnd -gt $w14FreshAt -and $w14FortunesAt -gt $w14FreshEnd -and
                $w14FortunesEnd -gt $w14FortunesAt -and $w14SetupAt -gt $w14FortunesEnd)
$w14OrderText = ''
if ($w14OrderCut) {
    $w14OrderText = $w14Fresh.Substring($w14FreshAt, $w14FreshEnd - $w14FreshAt) + "`n" +
                    $w14Fresh.Substring($w14FortunesAt, $w14FortunesEnd - $w14FortunesAt) + "`n" + $w14Whole
}
$w14RunSection = {
    param([string]$Text, [byte[]]$Image, [bool]$ProofFails, [object[]]$Mismatched = @())
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    # The run's one verdict list, as the freshness check creates it before its first section; the ordering run's own
    # text creates it again. The freshness block's inputs: $Mismatched is the block's $mismatched (one name, any case).
    $verdicts = New-Object 'Collections.Generic.List[string]'
    $degraded = @(); $stale = @(); $ids = @('planted')
    $versionInputs = @()
    $contractFindings = @()
    . (Join-Path $repoRoot 'packaging\EmbeddedPortablePdb.ps1')
    . ([scriptblock]::Create($w14HelperText))
    $stubLegs = @([pscustomobject]@{ Name = 'stub leg'; Passed = $true; Detail = '' })
    if ($ProofFails) { $stubLegs += [pscustomobject]@{ Name = 'stub failing leg'; Passed = $false; Detail = 'found []' } }
    function Test-BuildIdentityScan { $stubLegs }
    # A FILE, because both passes read each zip's bytes off disk: one entry, lib/DesktopAICompanion.ModuleKit.dll.
    $zipMemory = New-Object IO.MemoryStream
    $zipArchive = New-Object IO.Compression.ZipArchive($zipMemory, [IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        $zipEntry = $zipArchive.CreateEntry('lib/DesktopAICompanion.ModuleKit.dll').Open()
        try { $zipEntry.Write($Image, 0, $Image.Length) } finally { $zipEntry.Dispose() }
    }
    finally { $zipArchive.Dispose() }
    $zipPath = Join-Path $w14Scratch 'planted.zip'
    [IO.File]::WriteAllBytes($zipPath, $zipMemory.ToArray())
    $buildPathZips = @(Get-Item -LiteralPath $zipPath)
    $ourAssemblies = @('DesktopAICompanion.ModuleKit.dll')
    $printed = New-Object 'Collections.Generic.List[string]'
    $message = ''
    # EVERY stream, not the host and the pipeline alone (N-bd-w14-review-07): a section that printed a found path with
    # Write-Warning or Write-Verbose was invisible to the planted-path checks below.
    try { . ([scriptblock]::Create($Text)) *>&1 | ForEach-Object { $printed.Add([string]$_) } }
    catch { $message = $_.Exception.Message }
    [pscustomobject]@{ Threw = ($message.Length -gt 0); Message = $message; Printed = ($printed -join "`n") }
}
$w14Planted = 'Zq7PlantedAccount'
$w14Images = & {
    . (Join-Path $repoRoot 'packaging\EmbeddedPortablePdb.ps1')
    $options = @{ Kind = $script:CompilationOptionsRecordKind; Text = "language`0C#" }
    $sourceLink = @{ Kind = $script:SourceLinkRecordKind; Text = '{"documents":{"/_/*":"https://example.invalid/*"}}' }
    @{
        Clean        = (New-PortablePdbTestImage -Documents @('/_/src/Kit/A.cs') -Records @($options))
        SourceLink   = (New-PortablePdbTestImage -Documents @('/_/src/Kit/A.cs') -Records @($options, $sourceLink))
        # A profile path with no .pdb after it, in the DLL bytes: no CodeView path, no document, no SourceLink record, so
        # master's verdict passes it and the build-identity pass is the only check that can see it.
        IdentityOnly = (New-PortablePdbTestImage -Documents @('/_/src/Kit/A.cs') -Records @($options) -AsciiTail "C:\Users\$w14Planted\src\Kit")
        Planted      = (New-PortablePdbTestImage -Documents @("C:\Users\$w14Planted\src\Kit\A.cs") -Records @($options) -AsciiTail "C:\Users\$w14Planted\obj\Kit.pdb")
        NoOptions    = (New-PortablePdbTestImage -Documents @('/_/src/Kit/A.cs') -Records @())
    }
}
# Every run first, inside try/finally, so the scratch folder goes whatever a run does; the assertions judge the results
# after it. A cleanup fault is reported by exception TYPE only: the folder sits under TEMP, inside the user profile.
$w14ScratchFault = ''
[void][IO.Directory]::CreateDirectory($w14Scratch)
try {
    $w14Clean = & $w14RunSection $w14Whole $w14Images.Clean $false
    $w14Refused = & $w14RunSection ($w14SetupText + "`n" + $w14ProofText) $w14Images.Clean $true
    $w14SourceLink = & $w14RunSection $w14Whole $w14Images.SourceLink $false
    $w14IdOnly = & $w14RunSection $w14Whole $w14Images.IdentityOnly $false
    $w14Path = & $w14RunSection $w14Whole $w14Images.Planted $false
    $w14NoOptions = & $w14RunSection $w14Whole $w14Images.NoOptions $false
    $w14Order = & $w14RunSection $w14OrderText $w14Images.SourceLink $false @([pscustomobject]@{ Id = 'planted'; Reason = 'version mismatch -- planted' })
}
finally {
    try {
        $w14ZipLeft = Join-Path $w14Scratch 'planted.zip'
        if ([IO.File]::Exists($w14ZipLeft)) { [IO.File]::Delete($w14ZipLeft) }
        if ([IO.Directory]::Exists($w14Scratch)) { [IO.Directory]::Delete($w14Scratch, $false) }
    }
    catch { $w14ScratchFault = $_.Exception.GetType().Name }
}
Assert-True ($w14Cut -and -not $w14Clean.Threw -and
             $w14Clean.Printed -cmatch 'no CodeView path or absolute embedded-document name in 1 of our own published DLL\(s\) across 1 zip\(s\)' -and
             $w14Clean.Printed -cmatch 'No build identity, 1 synthetic leg\(s\) proved first\.') (
    "w14-packaging-ci-1: WITNESS the shipped-DLL section, cut from the freshness check and run on a clean planted DLL, passes it ($($w14Clean.Message))")
Assert-True ($w14Refused.Threw -and $w14Refused.Message -cmatch 'failed its own proof on synthetic images \(1 of 2 leg\(s\)\)' -and
             $w14Refused.Printed -cmatch 'build-identity proof failed: stub failing leg') (
    "w14-packaging-ci-1: run with one proof leg of two failing, the freshness check refuses before the zip loop ($($w14Refused.Message))")
# A Source Link record trips master's SourceLink verdict AND the build-identity pass (N-bd-w14-review-06): neither hides
# the other, both print their lines, and the one throw carries the SourceLink sentence first and the identity one after.
Assert-True ($w14SourceLink.Threw -and
             $w14SourceLink.Message -cmatch '^1 published DLL\(s\) outside the LEGACY_PRESERVED set carry a SourceLink record' -and
             $w14SourceLink.Message.IndexOf('1 build-identity finding(s) in published DLLs', [StringComparison]::Ordinal) -gt 0 -and
             $w14SourceLink.Printed -cmatch 'SourceLink record: planted\.zip -> DesktopAICompanion\.ModuleKit\.dll : SourceLink record in 1 embedded PDB\(s\)' -and
             $w14SourceLink.Printed -cmatch 'build identity: planted\.zip -> lib/DesktopAICompanion\.ModuleKit\.dll : a Source Link record in the embedded PDB' -and
             $w14SourceLink.Printed -cnotmatch 'no CodeView path') (
    'w14-packaging-ci-1: run on a DLL whose only finding is a Source Link record, the SourceLink verdict and the build-identity finding both print, the one throw carries both, and no success line')
Assert-True ($w14IdOnly.Threw -and $w14IdOnly.Message -cmatch '^1 build-identity finding\(s\) in published DLLs' -and
             $w14IdOnly.Printed -cmatch 'build identity: planted\.zip -> lib/DesktopAICompanion\.ModuleKit\.dll : a user-profile path in the DLL bytes \(ASCII\)' -and
             $w14IdOnly.Printed -cnotmatch 'no CodeView path' -and
             ($w14IdOnly.Printed + "`n" + $w14IdOnly.Message).IndexOf($w14Planted, [StringComparison]::OrdinalIgnoreCase) -lt 0) (
    'w14-packaging-ci-1: run on a DLL whose only finding is a user-profile path in its bytes, the build-identity pass throws its verdict, prints no success line and quotes none of the path')
$w14PathSaid = $w14Path.Printed + "`n" + $w14Path.Message
Assert-True ($w14Path.Threw -and
             $w14Path.Message -cmatch '^2 embedded build path\(s\) found in published DLLs \(2 DLL finding\(s\)' -and
             $w14Path.Printed -cmatch 'embedded build path: planted\.zip -> DesktopAICompanion\.ModuleKit\.dll : 1 CodeView build path\(s\)' -and
             $w14Path.Printed -cmatch 'embedded build path: planted\.zip -> DesktopAICompanion\.ModuleKit\.dll : 1 absolute embedded PDB document name\(s\)' -and
             $w14PathSaid.IndexOf($w14Planted, [StringComparison]::OrdinalIgnoreCase) -lt 0) (
    'w14-packaging-ci-1: run on a DLL planted with a profile path, the shipped-DLL section reports it on the CodeView and document lines and prints none of it, in any spelling')
Assert-True ($w14NoOptions.Threw -and
             $w14NoOptions.Message -cmatch '^WITNESS failed: the embedded PDB of planted\.zip -> lib/DesktopAICompanion\.ModuleKit\.dll did not read back one C# compilation options record per PDB') (
    "w14-packaging-ci-1: run on a DLL whose embedded PDB reads back no compilation options record, the freshness check refuses it as a misread ($($w14NoOptions.Message))")
# A FRESHNESS FAILURE DOES NOT HIDE THE LATER SECTIONS (N-bd-w14-review-06). The freshness block threw its list before
# the Fortunes check and the shipped-DLL scan ran, so while any module waited on its publish neither produced a result.
# Run as one with a planted mismatch, the Fortunes section must still report (its success line on this checkout, or its
# own sentence), the scan must still print its SourceLink and build-identity lines, the all-current and scan success
# lines must not print, and the one throw must carry the mismatch FIRST and the scan's two verdicts after it, in order.
$w14OrderMessage = [string]$w14Order.Message
$w14OrderSl = $w14OrderMessage.IndexOf('outside the LEGACY_PRESERVED set carry a SourceLink record', [StringComparison]::Ordinal)
$w14OrderId = $w14OrderMessage.IndexOf('1 build-identity finding(s) in published DLLs', [StringComparison]::Ordinal)
$w14OrderFortunes = $w14Order.Printed -cmatch 'fortunes\.zip embeds all \d+ current pack-to-collection mappings across \d+ collection\(s\)' -or
                    $w14OrderMessage -cmatch 'pack-to-collection'
Assert-True ($w14OrderCut -and $w14Order.Threw -and
             $w14OrderMessage.StartsWith('Module version(s) disagree across source, modules-dist\modules.json and catalog.json: planted.', [StringComparison]::Ordinal) -and
             $w14OrderSl -gt 0 -and $w14OrderId -gt $w14OrderSl -and $w14OrderFortunes -and
             $w14Order.Printed -cmatch 'MISMATCH planted -- version mismatch -- planted' -and
             $w14Order.Printed -cnotmatch 'published module payload\(s\) are current' -and
             $w14Order.Printed -cmatch 'SourceLink record: planted\.zip -> DesktopAICompanion\.ModuleKit\.dll' -and
             $w14Order.Printed -cmatch 'build identity: planted\.zip -> lib/DesktopAICompanion\.ModuleKit\.dll : a Source Link record in the embedded PDB' -and
             $w14Order.Printed -cnotmatch 'no CodeView path') (
    "w14-packaging-ci-1: a freshness failure does not hide the later sections: with a planted version mismatch the Fortunes check and the shipped-DLL scan still print, and the one throw carries the mismatch, then the SourceLink and build-identity verdicts (Fortunes reported: $w14OrderFortunes; SourceLink at $w14OrderSl, identity at $w14OrderId)")
Assert-True ($w14ScratchFault -eq '' -and -not [IO.Directory]::Exists($w14Scratch)) (
    "w14-packaging-ci-1: the section runs wrote their planted zip under a scratch folder this file created, and the folder is gone$(if ($w14ScratchFault) { ' -- cleanup threw ' + $w14ScratchFault } else { '' })")
# REAL INPUT for the CustomDebugInformation read (same review). The synthetic PDB holds only the Document and
# CustomDebugInformation tables, so a width misread in any of the six tables between them (LocalScope's, sized from the
# assembly's MethodDef count) passes every leg and shifts every record of a real PDB; with Source Link off, a clean scan
# then looks exactly like a misread one. So each DLL of ours (the freshness check's .csproj-derived set) in each committed
# zip that carries an embedded PDB must read back one C# compilation options record per PDB. Ours only: reading every
# DLL in the eight zips took 49 to 63 s in three runs under 5.1 on 2026-11-12 (a probe that also scanned ours in full),
# where this whole block takes about 5 to 8 s, and none of the package DLLs there embeds a PDB.
$w14Real = @(& {
    . (Join-Path $repoRoot 'packaging\EmbeddedPortablePdb.ps1')
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $ours = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($proj in Get-ChildItem -LiteralPath $repoRoot -Recurse -Filter '*.csproj') {
        if ($proj.FullName -like '*\obj\*' -or $proj.FullName -like '*\bin\*') { continue }
        $declared = [regex]::Match((Get-Content -LiteralPath $proj.FullName -Raw), '<AssemblyName>\s*([^<]+?)\s*</AssemblyName>')
        if ($declared.Success) { $null = $ours.Add($declared.Groups[1].Value + '.dll') }
        else { $null = $ours.Add([IO.Path]::GetFileNameWithoutExtension($proj.Name) + '.dll') }
    }
    foreach ($zip in Get-ChildItem -LiteralPath (Join-Path $repoRoot 'modules-dist') -Filter '*.zip') {
        $archive = [IO.Compression.ZipFile]::OpenRead($zip.FullName)
        try {
            foreach ($entry in $archive.Entries) {
                if (-not $ours.Contains($entry.Name)) { continue }
                $buffer = New-Object IO.MemoryStream
                $stream = $entry.Open()
                try { $stream.CopyTo($buffer) } finally { $stream.Dispose() }
                $where = $zip.Name + ' -> ' + $entry.FullName
                try {
                    $content = Get-EmbeddedPortablePdbContent -Image $buffer.ToArray()
                    if ($content.EmbeddedPdbCount -eq 0) { continue }
                    $languages = @(Get-CompilationOptionsLanguages -Records $content.Records)
                    [pscustomobject]@{ Where = $where; Pdbs = $content.EmbeddedPdbCount; Records = $languages.Count
                                       CSharp = @($languages | Where-Object { $_ -ceq 'C#' }).Count; Error = '' }
                }
                catch { [pscustomobject]@{ Where = $where; Pdbs = -1; Records = 0; CSharp = 0; Error = $_.Exception.Message } }
            }
        }
        finally { $archive.Dispose() }
    }
})
Assert-True ($w14Real.Count -gt 0) "w14-packaging-ci-1: WITNESS the committed zips hold DLLs of ours with an embedded PDB to read ($($w14Real.Count))"
foreach ($w14R in $w14Real) {
    Assert-True ($w14R.Error -eq '' -and $w14R.Records -eq $w14R.Pdbs -and $w14R.CSharp -eq $w14R.Pdbs) (
        "w14-packaging-ci-1: the CustomDebugInformation read finds one C# compilation options record per embedded PDB in a committed zip: $($w14R.Where) ($($w14R.Records) of $($w14R.Pdbs), $($w14R.Error))")
}

# ---- burndown/host-policy-1 ----
# N-parity-1107-03 C7 (signed revision H :45, :56-62, :230-232): the scenario/2 candidate route's ORDER, comment-stripped
# and method-scoped. (1) The scan facts and the full SHA come from the single read: ScenarioFile's constructor takes both
# from the bytes Read hands it, nothing else in ParityRun.cs scans or reads a scenario file, and the core run tests the
# stored facts before anything parses the bytes. (2) The output claim precedes the drift self-test: EnsureVerified is
# called once, in the core run, and each caller that reaches the core run claims the trace path first. (3) EnsureVerified
# takes no table (H :64, no test-only admission override): one declaration, with the engine, the runId and the log only.
# The admission lookup is C8's and gets the same rule there. WITNESS first: both files read, every body located.
$hpRun = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Shimeji\ParityRun.cs') -Raw)
$hpRegistry = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Shimeji\ParityPolicyRegistry.cs') -Raw)
$hpMembers = @("`n        public ", "`n        internal ", "`n        private ")
$hpCore = Get-MethodBody $hpRun ("internal static int Run(ScenarioFile scenarioFile, string petsDir, string tracePath, Dictionary<string, string> build, TextWriter log, bool traceOff,`n            ParityLoadedEngine engine, bool synthetic, bool scriptSites = true)") $hpMembers
$hpPaths = Get-MethodBody $hpRun ("internal static int Run(string scenarioPath, string petsDir, string tracePath, Dictionary<string, string> build, TextWriter log, bool traceOff,`n            ParityEnginePaths paths)") $hpMembers
$hpExecute = Get-MethodBody $hpRun 'internal static int Execute(string[] args, int at, TextWriter log, System.Reflection.Assembly stamped, bool isolated)' $hpMembers
$hpFile = Get-MethodBody $hpRun 'internal sealed class ScenarioFile' @("`n        }")
Assert-True ($hpRun.Length -gt 0 -and $hpRegistry.Length -gt 0 -and $hpCore.Length -gt 0 -and $hpPaths.Length -gt 0 -and $hpExecute.Length -gt 0 -and $hpFile.Length -gt 0) (
    'host-policy-1: WITNESS ParityRun.cs and ParityPolicyRegistry.cs were read and the run, its callers and ScenarioFile located')
$hpCandidate = $hpCore.IndexOf('if (scenarioFile.Scan != null && scenarioFile.Scan.Candidate)', [StringComparison]::Ordinal)
$hpEnsure = $hpCore.IndexOf('ParityPolicyRegistry.EnsureVerified(engine, runId, log)', [StringComparison]::Ordinal)
$hpParse = $hpCore.IndexOf('JsonDocument.Parse(', [StringComparison]::Ordinal)
Assert-True ($hpFile -cmatch 'File\.ReadAllBytes\(scenarioPath\)' -and $hpFile -cmatch 'Sha256 = ParityRun\.Sha256\(bytes\);\s*Scan = ParityScenarioScan\.Scan\(bytes\);' -and
             [regex]::Matches($hpRun, 'ParityScenarioScan\.Scan\(').Count -eq 1 -and [regex]::Matches($hpRun, 'File\.ReadAllBytes\(scenario').Count -eq 1 -and
             $hpCandidate -ge 0 -and $hpEnsure -gt $hpCandidate -and $hpParse -gt $hpEnsure) (
    'host-policy-1: the scan is taken from the single read, before the claim and the parse (H :45, :56)')
$hpExecClaim = $hpExecute.IndexOf('ParityRun.TraceClaim.Claim(', [StringComparison]::Ordinal)
$hpExecRun = $hpExecute.IndexOf('return ParityRun.Run(scenario, ', [StringComparison]::Ordinal)
$hpPathsClaim = $hpPaths.IndexOf('TraceClaim.Claim(scenarioFile, ', [StringComparison]::Ordinal)
$hpPathsRun = $hpPaths.IndexOf('return Run(scenarioFile, ', [StringComparison]::Ordinal)
Assert-True ([regex]::Matches($hpRun, 'EnsureVerified\(').Count -eq 1 -and $hpEnsure -ge 0 -and $hpExecClaim -ge 0 -and $hpExecRun -gt $hpExecClaim -and
             $hpPathsClaim -ge 0 -and $hpPathsRun -gt $hpPathsClaim) (
    'host-policy-1: the output claim precedes the registry drift self-test (H :45, :230)')
$hpDecl = [regex]::Matches($hpRegistry, 'static bool EnsureVerified\(([^)]*)\)')
Assert-True ($hpDecl.Count -eq 1 -and $hpDecl[0].Groups[1].Value -ceq 'ParityLoadedEngine engine, string runId, TextWriter log') (
    'host-policy-1: EnsureVerified takes no table parameter (H :64)')
# N-parity-1107-03 C8 (H steps 4-6, :52, :64, :232; CONTRACT v1.3): the admitted route's ORDER in the core run, on the same
# comment-stripped body. (4) The drift self-test precedes the lookup, Find is the one admission site in ParityRun.cs, and
# it takes the scenario digest only. (5) On the admitted branch the pack is hashed before the pets are loaded: the legacy
# LoadPets is guarded by "no admission" and the admitted one comes after PackSha256. (6) INPUT-ADMITTED is written once,
# after the registered-pack comparison and before the admitted LoadPets. Then the external signed-file equality: the
# installed REGISTRY.json and declaration schema hash to their signed values, the compiled digest is the signed one, and
# the host project embeds exactly that file under ParityPolicyRegistry's ResourceName.
$hpFind = $hpCore.IndexOf('ParityPolicyRegistry.Admission.Find(scenarioFile.Sha256)', [StringComparison]::Ordinal)
$hpFindDecl = [regex]::Matches($hpRegistry, 'static Admission Find\(([^)]*)\)')
Assert-True ($hpEnsure -ge 0 -and $hpFind -gt $hpEnsure -and [regex]::Matches($hpRun, 'Admission\.Find\(').Count -eq 1 -and
             $hpFindDecl.Count -eq 1 -and $hpFindDecl[0].Groups[1].Value -ceq 'string scenarioSha256') (
    'host-policy-1: EnsureVerified precedes Find, the single admission site, which takes the scenario digest only (H :52, :64)')
$hpPackHash = $hpCore.IndexOf('packSha256 = PackSha256(packDir);', [StringComparison]::Ordinal)
$hpPackCompare = $hpCore.IndexOf('if (!string.Equals(packSha256, admission.Row.PackSha256, StringComparison.Ordinal))', [StringComparison]::Ordinal)
$hpAdmittedLine = $hpCore.IndexOf('ParityRunLog.InputAdmittedLine(', [StringComparison]::Ordinal)
$hpLoads = [regex]::Matches($hpCore, 'LoadPets\(petsDir, log, scriptSites\)')
$hpAdmittedLoad = if ($hpLoads.Count -eq 2) { $hpLoads[1].Index } else { -1 }
Assert-True ($hpLoads.Count -eq 2 -and $hpCore -cmatch 'if \(admission == null\)\s*\{\s*pets = LoadPets\(petsDir, log, scriptSites\);' -and
             $hpPackHash -gt $hpLoads[0].Index -and $hpAdmittedLoad -gt $hpPackHash) (
    'host-policy-1: the admitted branch hashes the pack before LoadPets, the legacy branch keeps pets first (H step 6)')
Assert-True ([regex]::Matches($hpCore, 'InputAdmittedLine\(').Count -eq 1 -and $hpPackCompare -gt $hpPackHash -and $hpAdmittedLine -gt $hpPackCompare -and
             $hpAdmittedLoad -gt $hpAdmittedLine) (
    'host-policy-1: INPUT-ADMITTED follows the registered-pack comparison and precedes the admitted LoadPets (H step 6, :232)')
$hpPolicy = Join-Path $repoRoot 'tools\ShimejiParity\policy'
$hpProject = Get-Content -LiteralPath (Join-Path $repoRoot 'src\DesktopAICompanion_Portable.csproj') -Raw
Assert-True ((Test-Path -LiteralPath (Join-Path $hpPolicy 'REGISTRY.json')) -and (Test-Path -LiteralPath (Join-Path $hpPolicy 'schema\policy-declaration.schema.json')) -and
             $hpProject.Length -gt 0) (
    'host-policy-1: WITNESS the installed registry, the declaration schema and the host project were read')
$hpRegistrySha = (Get-FileHash -LiteralPath (Join-Path $hpPolicy 'REGISTRY.json') -Algorithm SHA256).Hash.ToLowerInvariant()
$hpSchemaSha = (Get-FileHash -LiteralPath (Join-Path $hpPolicy 'schema\policy-declaration.schema.json') -Algorithm SHA256).Hash.ToLowerInvariant()
$hpDigest = [regex]::Match($hpRegistry, 'internal const string CompiledDigest = "([0-9a-f]{64})";')
$hpResource = [regex]::Match($hpRegistry, 'internal const string ResourceName = "([^"]+)";')
$hpEmbedded = [regex]::Matches($hpProject, '<EmbeddedResource Include="([^"]*REGISTRY\.json)" LogicalName="([^"]+)" />')
Assert-True ($hpRegistrySha -ceq '954776734f2ab70a4a96645e15e188d2d936e935b89e703e488c9e5de76f1442' -and
             $hpSchemaSha -ceq 'f76a30eedb8720acdba9c352522fbfe9bbb1391d9cec191fe710eafb7a438335' -and
             $hpDigest.Success -and $hpDigest.Groups[1].Value -ceq $hpRegistrySha -and $hpResource.Success -and $hpEmbedded.Count -eq 1 -and
             $hpEmbedded[0].Groups[1].Value -ceq '..\tools\ShimejiParity\policy\REGISTRY.json' -and $hpEmbedded[0].Groups[2].Value -ceq $hpResource.Groups[1].Value) (
    "host-policy-1: the installed REGISTRY.json and schema equal their signed SHA-256, the compiled digest is that value and the project embeds that file under ResourceName (registry $hpRegistrySha, schema $hpSchemaSha)")
# ---- burndown/coordinator ----
# NO MODULE PROJECT PINS A WARNING LEVEL BELOW ITS TARGET FRAMEWORK'S DEFAULT (N-bd-w4-contracts-1-01). modules\Directory.Build.props
# pinned WarningLevel 4, the .NET Framework value, for every module project, so the compiler's warning waves 5 to 10 were off
# for all nine and TreatWarningsAsErrors could not fire on them (measured 2026-11-14: without the pin all nine rebuilt with 0
# warnings, Release and Debug, and a type with an all-lowercase name, CS8981, failed BlinkingLed's build without the pin and
# built clean under it). w4-contracts-1 above covers src\ only. Every project one folder below modules\ is scanned, so the
# next module is covered without an edit here. The files are the project with XML comments stripped plus any
# Directory.Build.props or .targets MSBuild would import from its folder, modules\ or the repo root. Per project, the floor
# is its target framework's major version, judged only when those files hold exactly one TargetFramework element, singular,
# whose value is a literal netN.M of at least net5.0. Anything else (TargetFrameworks, a TFM set through a property, two
# elements, none, an older framework) leaves the project unjudged, and the WITNESS names it and fails: a project this
# check cannot judge is never exempt in silence (the round 1 review of the coordinator batch found it read floor 0 then).
# WITNESS: at least nine module projects were read, EVERY one was judged with a floor of at least 5, and
# modules\Directory.Build.props was read and still sets TreatWarningsAsErrors, so a scan that read nothing, read the wrong
# folder or could not judge a project fails instead of passing.
$bdcModulesRoot = Join-Path $repoRoot 'modules'
$bdcProjects = @(Get-ChildItem -LiteralPath $bdcModulesRoot -Directory | ForEach-Object {
    Get-ChildItem -LiteralPath $_.FullName -Filter '*.csproj' -File })
$bdcShared = @(foreach ($bdcAt in @($bdcModulesRoot, $repoRoot)) {
    foreach ($bdcName in @('Directory.Build.props', 'Directory.Build.targets')) {
        $bdcPath = Join-Path $bdcAt $bdcName
        if (Test-Path -LiteralPath $bdcPath -PathType Leaf) { Get-Item -LiteralPath $bdcPath }
    }
})
$bdcPropsPath = Join-Path $bdcModulesRoot 'Directory.Build.props'
$bdcPropsText = ''
if (Test-Path -LiteralPath $bdcPropsPath -PathType Leaf) {
    $bdcPropsText = [regex]::Replace((Get-Content -LiteralPath $bdcPropsPath -Raw), '(?s)<!--.*?-->', '')
}
$bdcLowPins = @()
$bdcUnjudged = @()
$bdcFloors = @()
foreach ($bdcProject in $bdcProjects) {
    $bdcLocal = @(foreach ($bdcName in @('Directory.Build.props', 'Directory.Build.targets')) {
        $bdcPath = Join-Path $bdcProject.DirectoryName $bdcName
        if (Test-Path -LiteralPath $bdcPath -PathType Leaf) { Get-Item -LiteralPath $bdcPath }
    })
    $bdcFiles = @(@($bdcProject) + $bdcLocal + $bdcShared)
    $bdcTexts = @(foreach ($bdcFile in $bdcFiles) {
        [regex]::Replace((Get-Content -LiteralPath $bdcFile.FullName -Raw), '(?s)<!--.*?-->', '')
    })
    $bdcFrameworks = @(foreach ($bdcText in $bdcTexts) {
        [regex]::Matches($bdcText, '<(TargetFrameworks?)\b[^>]*>\s*([^<]*?)\s*</\1>')
    })
    $bdcMajor = 0
    if ($bdcFrameworks.Count -eq 1 -and $bdcFrameworks[0].Groups[1].Value -ceq 'TargetFramework') {
        $bdcLiteral = [regex]::Match($bdcFrameworks[0].Groups[2].Value, '^net(\d{1,3})\.\d+(-[A-Za-z0-9.]+)?$')
        if ($bdcLiteral.Success) { $bdcMajor = [int] $bdcLiteral.Groups[1].Value }
    }
    $bdcFloor = 0
    if ($bdcMajor -ge 5) {
        $bdcFloor = $bdcMajor
        $bdcFloors += $bdcFloor
    } else {
        $bdcSeen = @($bdcFrameworks | ForEach-Object { $_.Groups[1].Value + '=' + $_.Groups[2].Value })
        $bdcUnjudged += ($bdcProject.Name + ': ' + $(if ($bdcSeen.Count) { $bdcSeen -join ' and ' } else { 'no TargetFramework' }))
    }
    for ($bdcAt = 0; $bdcAt -lt $bdcFiles.Count; $bdcAt++) {
        foreach ($bdcPin in [regex]::Matches($bdcTexts[$bdcAt], '<WarningLevel\b[^>]*>\s*([^<]*?)\s*</WarningLevel>')) {
            $bdcValue = $bdcPin.Groups[1].Value
            if ($bdcValue -cnotmatch '^\d{1,5}$' -or [int] $bdcValue -lt $bdcFloor) {
                $bdcLowPins += ($bdcProject.Name + ' via ' + $bdcFiles[$bdcAt].Directory.Name + '\' + $bdcFiles[$bdcAt].Name + '=' + $bdcValue)
            }
        }
    }
}
$bdcLowestFloor = $(if ($bdcFloors.Count) { ($bdcFloors | Measure-Object -Minimum).Minimum } else { 'none' })
Assert-True ($bdcProjects.Count -ge 9 -and $bdcFloors.Count -eq $bdcProjects.Count -and
             $bdcPropsText -cmatch '<TreatWarningsAsErrors>true</TreatWarningsAsErrors>') (
    "coordinator: the module warning-level scan judged every module project it read against a framework floor of at least 5" +
    $(if ($bdcUnjudged.Count) { ' -- could not judge ' + ($bdcUnjudged -join ', ') } else { '' }) +
    " (WITNESS: $($bdcFloors.Count) of $($bdcProjects.Count) projects judged, lowest floor $bdcLowestFloor; TreatWarningsAsErrors is still set)")
Assert-True ($bdcLowPins.Count -eq 0) (
    "coordinator: no module project pins a WarningLevel below its target framework's default" +
    $(if ($bdcLowPins.Count) { ' -- ' + ($bdcLowPins -join ', ') } else { '' }))
# THE MODULE ZIPS ON A FIXED LIST SHIP THE LICENCE TEXTS OF THE LIBRARIES THEY CARRY (N-audit-1106-017). reminder.zip,
# remembrance.zip and fortunes.zip carried Ical.Net, NodaTime, NAudio and System.Numerics.Tensors with no licence text beside
# them, and Fortunes' two ONNX Runtime licence items were conditioned on the package path existing, so a build without it
# shipped fortunes.zip with no licence and said nothing. The modules and their files are the FIXED list below, Reminder,
# Remembrance and Fortunes, the three ZIPs that finding was about. THIRD_PARTY_NOTICES.md's tables are NOT read for
# module names, so this check does not cover every module they name: a module added to them is not judged until it is
# added to the list by hand. AI Brain ships no licence file (its one component, the Windows SDK projection, is an
# unresolved item there), and AgentBroker's notices ship by the route that file describes. PetStudio is outside the list
# by choice, not because it ships nothing: its project ships base-conf\NOTICE.txt and native\NOTICE-libwebp.txt, the BSD
# notices of the base behaviour XML and the dwebp decoder it takes from the converter engine (N-bd-w2-docs-1-01). Those
# are not the NuGet library licences this finding was about, both name Link as an attribute, a form this check does not
# read, and base-conf\NOTICE.txt is held by the bd-w5-converter-1 assertion above; no assertion in this file holds
# native\NOTICE-libwebp.txt. For each module on the list, its project (parsed as XML, so a commented-out item does not
# count) must ship each named file as exactly one None item whose Link element is that name, copied to the output,
# with NO Condition on the item,
# on any element that holds it (its ItemGroup, or a Choose's When) or on any element inside it (its CopyToOutputDirectory
# or Link metadata among them: MSBuild drops metadata whose Condition is false, so the item falls back to not copied, or
# to no Link, while the element still reads as present), so a missing file fails the build instead of being skipped.
# The item may not sit inside a Choose at all, since this check cannot evaluate which branch is taken (an item in the
# Otherwise of a Choose whose When is true is dropped), and it may carry no Exclude. No None Remove and no None Update in
# the project may name it: one with a wildcard or an item, property or metadata reference, or one whose path cannot be
# resolved, is refused because this check cannot resolve it, and any other is compared with the item's Include as MSBuild
# matches them (%XX escapes decoded, "." and ".." resolved against the project folder, slashes one way, case ignored, and
# the item type None matched in any case), so an equivalent spelling cannot slip past. A source inside the repository
# must exist, and the notices' "License files that ship" bullet for that ZIP must name the file. The ItemGroup Condition
# and the None Remove were found by the round 1 review of the coordinator batch, each skipping a licence in silence while
# the check passed. The round 2 review found the Condition on a metadata element (the round 1 block's exact-text match
# refused it, and the round 2 XML rewrite let it through), the Choose, the None Update, the Exclude and the equivalent
# path spelling; MSBuild, run on a scratch project, drops the item, drops the metadata or sets it to Never in each of
# those shapes.
# WITNESS: Fortunes' ONNX Runtime licence item was read, its Include naming the restored package's LICENSE, and the
# notices section was found.
$bdcLicenceShips = [ordered]@{
    'Reminder'    = @('ICALNET_LICENSE.txt', 'NODATIME_LICENSE.txt', 'NODATIME_NOTICE.txt')
    'Remembrance' = @('NAUDIO_LICENSE.txt', 'TENSORS_LICENSE.txt', 'TENSORS_THIRD_PARTY_NOTICES.txt')
    'Fortunes'    = @('ONNXRUNTIME_LICENSE.txt', 'ONNXRUNTIME_THIRD_PARTY_NOTICES.txt', 'TENSORS_LICENSE.txt', 'TENSORS_THIRD_PARTY_NOTICES.txt')
}
$bdcNotices = Get-Content -LiteralPath (Join-Path $repoRoot 'THIRD_PARTY_NOTICES.md') -Raw
$bdcShipsSection = [regex]::Match($bdcNotices, '(?s)\n### License files that ship\r?\n(.*?)\r?\n## ').Groups[1].Value
$bdcLicenceFaults = @()
$bdcOnnxWitness = $false
# A path as MSBuild matches it: %XX escapes decoded, joined to the project folder, "." and ".." resolved, slashes one way.
# $null when GetFullPath refuses it, and the caller then treats it as naming the item.
$bdcMsbuildPath = {
    param([string] $bdcDir, [string] $bdcSpec)
    $bdcPlain = [regex]::Replace($bdcSpec, '%([0-9A-Fa-f]{2})', { param($bdcEscape) [string] [char] [Convert]::ToInt32($bdcEscape.Groups[1].Value, 16) })
    try { return [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($bdcDir, $bdcPlain.Replace('/', '\'))) } catch { return $null }
}
# Whether a None Remove or Update spec can name the item: a wildcard or an item, property or metadata reference, which this
# check cannot resolve; a path it cannot resolve; or the item's own Include as MSBuild matches it, case ignored.
$bdcNamesItem = {
    param([string] $bdcDir, [string] $bdcSpec, [string] $bdcInclude)
    if ($bdcSpec -match '[*?]|[$@%]\(') { return $true }
    # A rooted literal spec cannot be compared with an Include that holds a reference, whose expansion this check does not
    # know (lane bl/e, N-bd-coordinator-02 (3)): Fortunes' ONNX Runtime items are that case, so such a spec names the item.
    if ($bdcInclude -match '[$@%]\(' -and [System.IO.Path]::IsPathRooted($bdcSpec)) { return $true }
    $bdcSpecPath = & $bdcMsbuildPath $bdcDir $bdcSpec
    $bdcIncludePath = & $bdcMsbuildPath $bdcDir $bdcInclude
    return ($null -eq $bdcSpecPath -or $null -eq $bdcIncludePath -or $bdcSpecPath -ieq $bdcIncludePath)
}
# ONE METADATA READER (lane bl/e, Codex's round-2 review c85e1e74): an item's metadata as MSBuild reads it, from an attribute
# or a child element, its name in any case, every value it finds (MSBuild takes the last, so more than one is a fault). The
# licence items are found, counted and judged for copying through it, so a valid attribute-only spelling is read, not missed.
$leMetaValues = {
    param([System.Xml.XmlElement] $leItem, [string] $leName)
    @(@($leItem.Attributes | Where-Object { $_.LocalName -ieq $leName } | ForEach-Object { $_.Value.Trim() }) +
      @($leItem.ChildNodes | Where-Object { $_ -is [System.Xml.XmlElement] -and $_.LocalName -ieq $leName } | ForEach-Object { $_.InnerText.Trim() }))
}
# What a Directory.Build.targets text holds for this check: its None Remove and Update specs, and every Import, which this
# check does not resolve, so each is reported as an unresolved import.
$leTargetsFacts = {
    param([string] $leText)
    $leDoc = New-Object System.Xml.XmlDocument
    $leDoc.LoadXml($leText)
    $leRemoves = @(); $leUpdates = @()
    foreach ($leNone in @($leDoc.SelectNodes('//*') | Where-Object { $_.LocalName -ieq 'None' })) {
        if ($leNone.HasAttribute('Remove')) { $leRemoves += @($leNone.GetAttribute('Remove') -split ';' | ForEach-Object { $_.Trim() } | Where-Object { $_.Length -gt 0 }) }
        if ($leNone.HasAttribute('Update')) { $leUpdates += @($leNone.GetAttribute('Update') -split ';' | ForEach-Object { $_.Trim() } | Where-Object { $_.Length -gt 0 }) }
    }
    $leImports = @($leDoc.SelectNodes('//*') | Where-Object { $_.LocalName -ieq 'Import' } | ForEach-Object { $_.GetAttribute('Project') })
    [pscustomobject]@{ Removes = $leRemoves; Updates = $leUpdates; Imports = $leImports }
}
# The Directory.Build.targets files that apply to a module project (Codex's round-3 review, 4ff79e4a: the fixed-list loop read
# them, PetStudio's block did not): beside the project, under modules\ and at the root, each read by $leTargetsFacts. Returns
# their None Remove and Update specs and one sentence per Import, which this check does not resolve.
$leProjectTargets = {
    param([string] $leProjectDir)
    $leRemoves = @(); $leUpdates = @(); $leImports = @()
    foreach ($leTargetsPath in @((Join-Path $leProjectDir 'Directory.Build.targets'), (Join-Path $repoRoot 'modules\Directory.Build.targets'),
                                 (Join-Path $repoRoot 'Directory.Build.targets'))) {
        if (-not (Test-Path -LiteralPath $leTargetsPath -PathType Leaf)) { continue }
        $leFacts = & $leTargetsFacts (Get-Content -LiteralPath $leTargetsPath -Raw)
        $leRemoves += @($leFacts.Removes)
        $leUpdates += @($leFacts.Updates)
        foreach ($leImport in @($leFacts.Imports)) {
            $leImports += ($leTargetsPath.Substring($repoRoot.Length).TrimStart('\') + ' has an unresolved import of ' + $leImport +
                           ', whose None Remove and Update this check does not read')
        }
    }
    [pscustomobject]@{ Removes = $leRemoves; Updates = $leUpdates; Imports = $leImports }
}
# WITNESS for both readers, on synthetic XML: the attribute-only, the child and the lowercase spellings are each read, two
# settings are both seen, and an Import inside a targets file is reported.
$leWitnessDoc = New-Object System.Xml.XmlDocument
$leWitnessDoc.LoadXml('<Project><ItemGroup><None Include="a" Link="A.txt" CopyToOutputDirectory="Always" /><None Include="b"><link>B.txt</link><CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory><copytooutputdirectory>Never</copytooutputdirectory></None></ItemGroup></Project>')
$leWitnessItems = @($leWitnessDoc.SelectNodes('//*') | Where-Object { $_.LocalName -ieq 'None' })
$leWitnessTargets = & $leTargetsFacts '<Project><Import Project="shared.targets" /><ItemGroup><None Remove="x.txt" /></ItemGroup></Project>'
Assert-True ((@(& $leMetaValues $leWitnessItems[0] 'Link') -join '|') -ceq 'A.txt' -and (@(& $leMetaValues $leWitnessItems[0] 'CopyToOutputDirectory') -join '|') -ceq 'Always' -and
             (@(& $leMetaValues $leWitnessItems[1] 'Link') -join '|') -ceq 'B.txt' -and (@(& $leMetaValues $leWitnessItems[1] 'CopyToOutputDirectory') -join '|') -ceq 'PreserveNewest|Never' -and
             (@($leWitnessTargets.Imports) -join '|') -ceq 'shared.targets' -and (@($leWitnessTargets.Removes) -join '|') -ceq 'x.txt') (
    'lane bl/e: WITNESS the licence metadata reader reads attribute, child and lowercase spellings, and the targets reader reports an Import')
foreach ($bdcModule in $bdcLicenceShips.Keys) {
    $bdcProjectPath = Join-Path $repoRoot ('modules\' + $bdcModule + '\' + $bdcModule + '.csproj')
    $bdcProjectDir = Split-Path -Parent $bdcProjectPath
    $bdcProjectDoc = New-Object System.Xml.XmlDocument
    $bdcProjectDoc.LoadXml((Get-Content -LiteralPath $bdcProjectPath -Raw))
    # MSBuild matches an item type in any case, so a <none Remove> takes a None item out too (measured).
    $bdcNones = @($bdcProjectDoc.SelectNodes('//*') | Where-Object { $_.LocalName -ieq 'None' })
    $bdcRemoves = @($bdcNones | Where-Object { $_.HasAttribute('Remove') } | ForEach-Object { $_.GetAttribute('Remove') -split ';' } |
        ForEach-Object { $_.Trim() } | Where-Object { $_.Length -gt 0 })
    $bdcUpdates = @($bdcNones | Where-Object { $_.HasAttribute('Update') } | ForEach-Object { $_.GetAttribute('Update') -split ';' } |
        ForEach-Object { $_.Trim() } | Where-Object { $_.Length -gt 0 })
    # (lane bl/e, N-bd-coordinator-02 (2)) An SDK project applies Directory.Build.targets AFTER its own body, so a None
    # Remove or Update there acts on these items: each such file beside the project, under modules\ or at the root is read
    # the same way (none exists today, so nothing is added). An explicit Import, in the project or in any of those files, is
    # refused as unresolved, since this check does not read what it imports; an item under a Target is refused below.
    $bdcProjectTargets = & $leProjectTargets $bdcProjectDir
    $bdcRemoves += @($bdcProjectTargets.Removes)
    $bdcUpdates += @($bdcProjectTargets.Updates)
    foreach ($bdcTargetsImport in @($bdcProjectTargets.Imports)) { $bdcLicenceFaults += ($bdcModule + ': ' + $bdcTargetsImport) }
    foreach ($bdcImport in @($bdcProjectDoc.SelectNodes('//*') | Where-Object { $_.LocalName -ieq 'Import' })) {
        $bdcLicenceFaults += ($bdcModule + ': imports ' + $bdcImport.GetAttribute('Project') + ', an unresolved import whose None Remove and Update this check does not read')
    }
    $bdcZip = '`' + $bdcModule.ToLowerInvariant() + '.zip`:'
    $bdcBullet = [regex]::Match($bdcShipsSection, '(?s)\n- ' + [regex]::Escape($bdcZip) + '(.*?)(?=\r?\n- |\r?\n\r?\n|\z)').Groups[1].Value
    foreach ($bdcName in $bdcLicenceShips[$bdcModule]) {
        $bdcFound = @($bdcNones | Where-Object {
            $_.HasAttribute('Include') -and @(& $leMetaValues $_ 'Link' | Where-Object { $_ -ceq $bdcName }).Count -gt 0 })
        if ($bdcBullet.IndexOf('`' + $bdcName + '`', [StringComparison]::Ordinal) -lt 0) { $bdcLicenceFaults += ($bdcModule + ' ' + $bdcName + ': not named for ' + $bdcZip) }
        if ($bdcFound.Count -ne 1) { $bdcLicenceFaults += ($bdcModule + ' ' + $bdcName + ': ' + $bdcFound.Count + ' items'); continue }
        $bdcItem = $bdcFound[0]
        $bdcInclude = $bdcItem.GetAttribute('Include')
        if ($bdcItem.HasAttribute('Condition')) { $bdcLicenceFaults += ($bdcModule + ' ' + $bdcName + ': skipped in silence under a Condition') }
        $bdcHolders = @(for ($bdcUp = $bdcItem.ParentNode; $bdcUp -is [System.Xml.XmlElement]; $bdcUp = $bdcUp.ParentNode) {
            if ($bdcUp.HasAttribute('Condition')) { $bdcUp.LocalName }
        })
        if ($bdcHolders.Count) { $bdcLicenceFaults += ($bdcModule + ' ' + $bdcName + ': skipped in silence under a Condition on its ' + ($bdcHolders -join ' and its ')) }
        $bdcInner = @($bdcItem.SelectNodes('.//*') | Where-Object { $_.HasAttribute('Condition') } | ForEach-Object { $_.LocalName })
        if ($bdcInner.Count) { $bdcLicenceFaults += ($bdcModule + ' ' + $bdcName + ': a Condition on its ' + ($bdcInner -join ' and its ') + ' metadata can stop it shipping in silence') }
        $bdcChooses = @(for ($bdcUp = $bdcItem.ParentNode; $bdcUp -is [System.Xml.XmlElement]; $bdcUp = $bdcUp.ParentNode) {
            if ($bdcUp.LocalName -ieq 'Choose') { $bdcUp.LocalName }
        })
        if ($bdcChooses.Count) { $bdcLicenceFaults += ($bdcModule + ' ' + $bdcName + ': inside a Choose, whose branch this check cannot evaluate') }
        $bdcTargets = @(for ($bdcUp = $bdcItem.ParentNode; $bdcUp -is [System.Xml.XmlElement]; $bdcUp = $bdcUp.ParentNode) {
            if ($bdcUp.LocalName -ieq 'Target') { $bdcUp.LocalName }
        })
        if ($bdcTargets.Count) { $bdcLicenceFaults += ($bdcModule + ' ' + $bdcName + ': inside a Target, which adds it only when that target runs') }
        # (lane bl/e, N-bd-coordinator-02 (1)) Exactly ONE CopyToOutputDirectory and ONE Link, as children or attributes, in
        # any case: MSBuild matches metadata names in any case and takes the LAST, so a second one set to Never wins.
        foreach ($bdcMeta in @('CopyToOutputDirectory', 'Link')) {
            $bdcMetaCount = @(& $leMetaValues $bdcItem $bdcMeta).Count
            if ($bdcMetaCount -ne 1) { $bdcLicenceFaults += ($bdcModule + ' ' + $bdcName + ': ' + $bdcMetaCount + ' ' + $bdcMeta + ' settings, of which MSBuild takes the last') }
        }
        if ($bdcItem.HasAttribute('Exclude')) { $bdcLicenceFaults += ($bdcModule + ' ' + $bdcName + ': an Exclude on it can drop it (' + $bdcItem.GetAttribute('Exclude') + ')') }
        $bdcRemovedBy = @($bdcRemoves | Where-Object { & $bdcNamesItem $bdcProjectDir $_ $bdcInclude })
        if ($bdcRemovedBy.Count) { $bdcLicenceFaults += ($bdcModule + ' ' + $bdcName + ': a None Remove can take it out again (' + ($bdcRemovedBy -join ';') + ')') }
        $bdcUpdatedBy = @($bdcUpdates | Where-Object { & $bdcNamesItem $bdcProjectDir $_ $bdcInclude })
        if ($bdcUpdatedBy.Count) { $bdcLicenceFaults += ($bdcModule + ' ' + $bdcName + ': a None Update can change it (' + ($bdcUpdatedBy -join ';') + ')') }
        if (@(& $leMetaValues $bdcItem 'CopyToOutputDirectory' | Select-Object -Last 1 | Where-Object { $_ -cmatch '^(PreserveNewest|Always)$' }).Count -eq 0) {
            $bdcLicenceFaults += ($bdcModule + ' ' + $bdcName + ': not copied to the output')
        }
        if ($bdcInclude -ceq '$(PkgMicrosoft_ML_OnnxRuntime)\LICENSE') { $bdcOnnxWitness = $true }
        if ($bdcInclude.Length -eq 0) { $bdcLicenceFaults += ($bdcModule + ' ' + $bdcName + ': no Include') }
        elseif (-not $bdcInclude.StartsWith('$(', [StringComparison]::Ordinal) -and
                -not (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $bdcProjectPath) $bdcInclude) -PathType Leaf)) {
            $bdcLicenceFaults += ($bdcModule + ' ' + $bdcName + ': ' + $bdcInclude + ' does not exist')
        }
    }
}
Assert-True ($bdcOnnxWitness -and $bdcShipsSection.Length -gt 0) (
    'coordinator: WITNESS the licence scan read Fortunes'' ONNX Runtime licence item and the notices'' License files that ship section')
Assert-True ($bdcLicenceFaults.Count -eq 0) (
    "coordinator: each module on the fixed licence list ships the licence texts of the libraries it carries, with no Condition" +
    $(if ($bdcLicenceFaults.Count) { ' -- ' + ($bdcLicenceFaults -join '; ') } else { '' }))
# PETSTUDIO SHIPS THE LIBWEBP NOTICE (lane bl/e, N-bd-coordinator-02 (4)). PetStudio is outside the fixed list above, and its
# native\NOTICE-libwebp.txt (the BSD notice of the dwebp decoder petstudio.zip carries) was held by no assertion. Its project
# must hold exactly one None item whose Link, as an attribute or a child (read by the one metadata reader above), is
# native\NOTICE-libwebp.txt, copied to the output (one CopyToOutputDirectory, PreserveNewest or Always), with no Condition on
# it, on its metadata or on any element around it, outside any Choose or Target, its source present, the notices'
# petstudio.zip bullet naming native/NOTICE-libwebp.txt, and the committed petstudio.zip carrying that notice.
$lePetDir = Join-Path $repoRoot 'modules\PetStudio'
$lePetDoc = New-Object System.Xml.XmlDocument
$lePetDoc.LoadXml((Get-Content -LiteralPath (Join-Path $lePetDir 'PetStudio.csproj') -Raw))
$lePetNones = @($lePetDoc.SelectNodes('//*') | Where-Object { $_.LocalName -ieq 'None' })
$lePetItems = @($lePetNones | Where-Object { $_.HasAttribute('Include') -and
    @(& $leMetaValues $_ 'Link' | Where-Object { $_ -ceq 'native\NOTICE-libwebp.txt' }).Count -gt 0 })
$lePetFaults = @()
# Its Directory.Build.targets too, as the fixed list's (Codex's round-3 review): an Import there or in the project is a fault,
# and a None Remove or Update in either that names the notice item is one.
$lePetTargets = & $leProjectTargets $lePetDir
$lePetFaults += @($lePetTargets.Imports)
foreach ($lePetImport in @($lePetDoc.SelectNodes('//*') | Where-Object { $_.LocalName -ieq 'Import' })) {
    $lePetFaults += ('imports ' + $lePetImport.GetAttribute('Project') + ', an unresolved import whose None Remove and Update this check does not read')
}
$lePetRemoves = @(@($lePetNones | Where-Object { $_.HasAttribute('Remove') } | ForEach-Object { $_.GetAttribute('Remove') -split ';' } |
    ForEach-Object { $_.Trim() } | Where-Object { $_.Length -gt 0 }) + @($lePetTargets.Removes))
$lePetUpdates = @(@($lePetNones | Where-Object { $_.HasAttribute('Update') } | ForEach-Object { $_.GetAttribute('Update') -split ';' } |
    ForEach-Object { $_.Trim() } | Where-Object { $_.Length -gt 0 }) + @($lePetTargets.Updates))
if ($lePetItems.Count -ne 1) { $lePetFaults += ($lePetItems.Count.ToString() + ' items link native\NOTICE-libwebp.txt') }
else {
    $lePetItem = $lePetItems[0]
    $lePetCopies = @(& $leMetaValues $lePetItem 'CopyToOutputDirectory')
    if ($lePetCopies.Count -ne 1 -or $lePetCopies[0] -cnotmatch '^(PreserveNewest|Always)$') { $lePetFaults += ('copy settings: ' + ($lePetCopies -join ',')) }
    if (@(& $leMetaValues $lePetItem 'Link').Count -ne 1) { $lePetFaults += 'more than one Link' }
    $lePetInclude = $lePetItem.GetAttribute('Include')
    $lePetRemovedBy = @($lePetRemoves | Where-Object { & $bdcNamesItem $lePetDir $_ $lePetInclude })
    if ($lePetRemovedBy.Count) { $lePetFaults += ('a None Remove can take it out again (' + ($lePetRemovedBy -join ';') + ')') }
    $lePetUpdatedBy = @($lePetUpdates | Where-Object { & $bdcNamesItem $lePetDir $_ $lePetInclude })
    if ($lePetUpdatedBy.Count) { $lePetFaults += ('a None Update can change it (' + ($lePetUpdatedBy -join ';') + ')') }
    # A Condition on its metadata (Codex's round-2 review): MSBuild drops metadata whose Condition is false, so the copy falls
    # back to not copied while the element still reads as present.
    foreach ($lePetInner in @($lePetItem.SelectNodes('.//*') | Where-Object { $_.HasAttribute('Condition') })) {
        $lePetFaults += ('a Condition on its ' + $lePetInner.LocalName + ' metadata')
    }
    for ($leUp = $lePetItem; $leUp -is [System.Xml.XmlElement]; $leUp = $leUp.ParentNode) {
        if ($leUp.HasAttribute('Condition')) { $lePetFaults += ('a Condition on its ' + $leUp.LocalName) }
        if ($leUp.LocalName -ieq 'Choose' -or $leUp.LocalName -ieq 'Target') { $lePetFaults += ('inside a ' + $leUp.LocalName) }
    }
    if (-not (Test-Path -LiteralPath (Join-Path (Join-Path $repoRoot 'modules\PetStudio') $lePetItem.GetAttribute('Include')) -PathType Leaf)) {
        $lePetFaults += 'its source does not exist'
    }
}
if ($bdcShipsSection.IndexOf('- `petstudio.zip`: `native/NOTICE-libwebp.txt`', [StringComparison]::Ordinal) -lt 0) { $lePetFaults += 'the notices do not name it for petstudio.zip' }
# AND THE PACKAGE SHIPS IT (Codex's round-2 review): the committed modules-dist\petstudio.zip holds native/NOTICE-libwebp.txt,
# byte for byte the engine's notice, which is what a user receives whatever the project file says.
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$lePetZip = [System.IO.Compression.ZipFile]::OpenRead((Join-Path $repoRoot 'modules-dist\petstudio.zip'))
try {
    $lePetEntries = @($lePetZip.Entries | Where-Object { $_.FullName -ceq 'native/NOTICE-libwebp.txt' })
    if ($lePetEntries.Count -ne 1) { $lePetFaults += ('petstudio.zip holds ' + $lePetEntries.Count + ' native/NOTICE-libwebp.txt entries') }
    else {
        $lePetStream = $lePetEntries[0].Open()
        $lePetMemory = New-Object System.IO.MemoryStream
        try { $lePetStream.CopyTo($lePetMemory) } finally { $lePetStream.Dispose() }
        $lePetSource = [System.IO.File]::ReadAllBytes((Join-Path $repoRoot 'tools\ShimejiConvert.Engine\native\NOTICE-libwebp.txt'))
        if ([Convert]::ToBase64String($lePetMemory.ToArray()) -cne [Convert]::ToBase64String($lePetSource)) { $lePetFaults += 'petstudio.zip ships a notice that differs from the engine''s' }
    }
}
finally { $lePetZip.Dispose() }
Assert-True ($lePetFaults.Count -eq 0) (
    'lane bl/e: PetStudio ships native\NOTICE-libwebp.txt as one copied item with no Condition, petstudio.zip carries it and the notices name it' +
    $(if ($lePetFaults.Count) { ' -- ' + ($lePetFaults -join '; ') } else { '' }))
# ---- lane bl/e ----
# A RED MODULE SELF-TEST RUN KEEPS ITS MARKERS IN CI (N-remembrance-pull-shutdown-flake-01). Both of that check's failures were
# on hosted runners, whose TEMP goes with the job, so neither kept the marker naming which part lost the race. In each workflow
# the one step that runs tests\Test-ModuleSelfTests.ps1 carries an id and sets DESKTOP_AI_COMPANION_SELFTEST_EVIDENCE (the
# variable that script reads) to one folder under runner.temp, and exactly one upload-artifact step AFTER it uploads that folder
# when, and only when, that step failed. Per-step slicing with comment lines dropped, as w5-packaging-ci-1 does, so a
# commented-out env line or upload step does not count. WITNESS: both workflows were sliced into steps and the runner's own
# assignment of the variable was read.
$leSteps = {
    param([string] $leName)
    @([regex]::Split((Get-Content -LiteralPath (Join-Path $repoRoot ('.github\workflows\' + $leName)) -Raw), '(?m)^      - name:') |
        Select-Object -Skip 1 | ForEach-Object { $_ -replace '(?m)^[ \t]*#.*$', '' })
}
$leRunnerText = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Test-ModuleSelfTests.ps1') -Raw)
$leWiring = @()
$leStepCounts = @()
# Codex's review of lane E (14ca9b52): release.yml's step runs eight runners, so its upload now fires on an explicit
# module_selftests_failed output that only the Test-ModuleSelfTests.ps1 catch writes, not on the step's failure.
$leReleaseOutput = '(?m)^\s+if \(\$checkScript -ceq ''tests\\Test-ModuleSelfTests\.ps1''\) \{ Add-Content -LiteralPath \$env:GITHUB_OUTPUT -Value ''module_selftests_failed=true'' \}\r?$'
foreach ($leCase in @(@('build.yml', 'module_selftests', '(?m)^        run: \.\\tests\\Test-ModuleSelfTests\.ps1(?: -UseCiInheritedEnvironment)?\r?$',
                        '\.outcome == ''failure'''),
                      @('release.yml', 'release_tests', '(?m)^\s+foreach \(\$checkScript in @\(''tests\\Test-ModuleSelfTests\.ps1'', ',
                        '\.outputs\.module_selftests_failed == ''true'''))) {
    $leAll = @(& $leSteps $leCase[0])
    $leStepCounts += $leAll.Count
    $leRunAt = @(for ($leAt = 0; $leAt -lt $leAll.Count; $leAt++) { if ($leAll[$leAt] -cmatch $leCase[2]) { $leAt } })
    $leUploadAt = @(for ($leAt = 0; $leAt -lt $leAll.Count; $leAt++) {
        if ($leAll[$leAt] -cmatch '(?m)^        uses: actions/upload-artifact@' -and
            $leAll[$leAt] -cmatch ('(?m)^        if: \$\{\{ !cancelled\(\) && steps\.' + $leCase[1] + $leCase[3] + ' \}\}\r?$') -and
            $leAll[$leAt] -cmatch '(?m)^          path: \$\{\{ runner\.temp \}\}/module-selftest-evidence/\r?$') { $leAt }
    })
    if ($leRunAt.Count -ne 1) { $leWiring += ($leCase[0] + ': ' + $leRunAt.Count + ' steps run the module self-tests'); continue }
    $leRun = $leAll[$leRunAt[0]]
    if ($leRun -cnotmatch ('(?m)^        id: ' + $leCase[1] + '\r?$')) { $leWiring += ($leCase[0] + ': that step has no id ' + $leCase[1]) }
    if ($leRun -cnotmatch '(?m)^        env:\r?\n          DESKTOP_AI_COMPANION_SELFTEST_EVIDENCE: \$\{\{ runner\.temp \}\}\\module-selftest-evidence\r?$') {
        $leWiring += ($leCase[0] + ': that step does not set DESKTOP_AI_COMPANION_SELFTEST_EVIDENCE to the folder the upload reads')
    }
    if ($leCase[0] -ceq 'release.yml' -and $leRun -cnotmatch $leReleaseOutput) {
        $leWiring += 'release.yml: the test step does not set module_selftests_failed from the Test-ModuleSelfTests.ps1 catch alone'
    }
    if ($leUploadAt.Count -ne 1 -or $leUploadAt[0] -le $leRunAt[0]) {
        $leWiring += ($leCase[0] + ': ' + $leUploadAt.Count + ' upload step(s) for that step''s failure, at ' + ($leUploadAt -join ',') + ' against the run at ' + $leRunAt[0])
    }
}
Assert-True (@($leStepCounts | Where-Object { $_ -gt 10 }).Count -eq 2 -and
             $leRunnerText -cmatch '(?m)^\$evidenceVariable = ''DESKTOP_AI_COMPANION_SELFTEST_EVIDENCE''\r?$') (
    "lane bl/e: WITNESS both workflows were sliced into steps and Test-ModuleSelfTests.ps1 reads DESKTOP_AI_COMPANION_SELFTEST_EVIDENCE (steps $($leStepCounts -join ', '))")
Assert-True ($leWiring.Count -eq 0) (
    'lane bl/e: each workflow uploads the module self-test markers when, and only when, its module self-test step failed' +
    $(if ($leWiring.Count) { ' -- ' + ($leWiring -join '; ') } else { '' }))
# Host and unrelated checks share a CI step. Publish only the fresh directory reported by a failed host runner.
$hostMarkerFaults = @(& {
    $hostRunner = Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Invoke-SelfTests.ps1') -Raw
    $onFailure = [regex]::Match($hostRunner, '(?ms)^    if \(\$anyFailure -and \$env:DESKTOP_AI_COMPANION_HOST_SELFTEST_EVIDENCE\) \{\r?\n.*?^    \}').Value
    $copyCall = '                Copy-HostSelfTestMarkers -LogDirectory $LogDirectory -Destination $env:DESKTOP_AI_COMPANION_HOST_SELFTEST_EVIDENCE -Names $ranMarkers.ToArray()'
    # Pin initialization and the single write during the flag loop independently of the final publication.
    # The stop flag is a value. For the list, exclude known read-only operations and count every other use,
    # including a handoff to another variable that could then add names on a different path.
    $runnerAst = [scriptblock]::Create($hostRunner).Ast
    $refs = @($runnerAst.FindAll({ param($node)
        $node -is [Management.Automation.Language.VariableExpressionAst] -and
            $node.VariablePath.UserPath -imatch '(^|:)(ranMarkers|unconfirmedChild)$'
    }, $true))
    $stopAssignments = @($refs | Where-Object {
        $_.VariablePath.UserPath -imatch '(^|:)unconfirmedChild$' -and
        $_.Parent -is [Management.Automation.Language.AssignmentStatementAst] -and $_.Parent.Left -eq $_
    })
    $markerWrites = @($refs | Where-Object {
        if ($_.VariablePath.UserPath -inotmatch '(^|:)ranMarkers$') { return $false }
        $member = $_.Parent
        return $member -isnot [Management.Automation.Language.MemberExpressionAst] -or
            $member.Expression -ne $_ -or $member.Member -isnot [Management.Automation.Language.StringConstantExpressionAst] -or
            $member.Member.Value -notin @('Count', 'Contains', 'IndexOf', 'LastIndexOf', 'ToArray')
    })
    $initialized = [regex]::Match($hostRunner, '(?m)^\$ranMarkers = \[Collections\.Generic\.List\[string\]\]::new\(\)\r?\n\$unconfirmedChild = \$false\r?\ntry \{')
    $flagLoop = $runnerAst.Find({ param($node)
        $node -is [Management.Automation.Language.ForEachStatementAst] -and $node.Variable.VariablePath.UserPath -ieq 'flag' -and
            $node.Condition.Extent.Text -imatch '^\$SelfTestFlags\s*\.\s*Keys$'
    }, $true)
    # The registry lookup is the only assignment to the name used by the collector.
    $markerAssignments = @(if ($null -ne $flagLoop) {
        $flagLoop.Body.FindAll({ param($node)
            if ($node -isnot [Management.Automation.Language.VariableExpressionAst] -or -not $node.VariablePath.IsVariable -or
                $node.VariablePath.UserPath -inotmatch '(^|:)marker$') { return $false }
            $target = $node
            while ($target.Parent -is [Management.Automation.Language.AttributedExpressionAst] -or
                   $target.Parent -is [Management.Automation.Language.ArrayLiteralAst]) { $target = $target.Parent }
            return $target.Parent -is [Management.Automation.Language.AssignmentStatementAst] -and $target.Parent.Left -eq $target
        }, $true)
    })
    # Collect immediately after the launch try/catch. Even a failed child can leave a useful marker.
    $order = @(if ($null -ne $flagLoop) {
        $launchIndex = -2
        for ($index = 0; $index -lt $flagLoop.Body.Statements.Count; $index++) {
            $statement = $flagLoop.Body.Statements[$index]
            if ($statement -is [Management.Automation.Language.TryStatementAst] -and $statement.CatchClauses.Count -eq 1 -and
                $statement.CatchClauses[0].Body.Statements[-1] -is [Management.Automation.Language.ContinueStatementAst]) {
                $assign = $statement.Body.Statements[-1]
                if ($assign -is [Management.Automation.Language.AssignmentStatementAst] -and
                    $assign.Right -is [Management.Automation.Language.PipelineAst] -and $assign.Right.PipelineElements.Count -eq 1 -and
                    $assign.Right.PipelineElements[0] -is [Management.Automation.Language.CommandAst] -and
                    $assign.Right.PipelineElements[0].GetCommandName() -ieq 'Invoke-SelfTestChild' -and
                    $assign.Extent.Text -imatch '(?s)^\$child\s*=\s*Invoke-SelfTestChild\s+.*?-Flag\s+\$flag\b') {
                    $launchIndex = $index
                    'launch'; continue
                }
            }
            if ($statement -isnot [Management.Automation.Language.IfStatementAst]) { continue }
            $condition = $statement.Clauses[0].Item1.Extent.Text
            $body = $statement.Clauses[0].Item2.Statements
            if ($index -eq ($launchIndex + 1) -and $condition -ieq '$marker' -and $body.Count -eq 1 -and
                $body[0].Extent.Text -imatch '^\$ranMarkers\s*\.\s*Add\s*\(\s*\$marker\s*\)$') { 'collect' }
            if ($condition -imatch '^-not\s+\$child\s*\.\s*Exited$') {
                foreach ($check in $body) {
                    if ($check -is [Management.Automation.Language.IfStatementAst] -and
                        $check.Clauses[0].Item1.Extent.Text -imatch '^\$child\s*\.\s*StopProblem$' -and
                        $check.Clauses[0].Item2.Statements[0].Extent.Text -imatch '^\$unconfirmedChild\s*=\s*\$true$') { 'timeout' }
                }
            }
        }
    })
    if ($null -eq $flagLoop -or -not $initialized.Success -or $initialized.Index -ge $flagLoop.Extent.StartOffset -or
        $flagLoop.Body.Statements[0].Extent.Text -inotmatch '^\$marker\s*=\s*\$SelfTestFlags\s*\[\s*\$flag\s*\]$' -or
        $markerAssignments.Count -ne 1 -or ($order -join ',') -cne 'launch,collect,timeout' -or
        $stopAssignments.Count -ne 2 -or $markerWrites.Count -ne 2) {
        'Invoke-SelfTests.ps1 must start with empty marker state, collect only the launched marker and remember every unconfirmed child stop'
    }
    if ($onFailure -cnotmatch ('(?m)^        if \(\$unconfirmedChild\) \{\r?\n            Write-Warning [^\r\n]+\r?\n        \} else \{\r?\n            try \{\r?\n' + [regex]::Escape($copyCall) + '\r?$')) {
        'Invoke-SelfTests.ps1 must pass only registered names from children that ran, after a failure with the child stopped'
    }
    $copy = [regex]::Match($hostRunner, '(?ms)^function Copy-HostSelfTestMarkers\([^\r\n]+\) \{.*?^\}').Value
    $byName = [regex]::Match($copy, '(?ms)^        foreach \(\$name in \$Names\) \{\r?\n            \$source = Join-Path \$LogDirectory \$name\r?\n(?<body>.*?)^        \}').Groups['body'].Value
    $copyLine = '            [IO.File]::Copy($source, (Join-Path $staging $name))'
    if ($byName -cnotmatch ('(?m)^' + [regex]::Escape($copyLine) + '\r?$') -or
        $copy -imatch '\b(?:Get-ChildItem|gci|GetFiles|EnumerateFiles|GetFileSystemEntries|EnumerateFileSystemEntries)\b[^\r\n]*\$LogDirectory|\bdp-\*') {
        'Invoke-SelfTests.ps1 must copy the original host markers by registered filename without enumerating the run directory'
    }
    $issue = '[IO.File]::AppendAllText($env:GITHUB_OUTPUT, ''host_marker_directory='' + $target + [Environment]::NewLine)'
    if ($copy -cnotmatch ('(?m)^        if \(\$copied\) \{\r?\n            \[IO\.Directory\]::Move\(\$staging, \$target\)\r?\n            if \(\$env:GITHUB_OUTPUT\) \{\r?\n                ' + [regex]::Escape($issue) + '\r?$') -or
        [regex]::Matches($hostRunner, 'host_marker_directory=').Count -ne 1) {
        'Invoke-SelfTests.ps1 must issue the completed nonempty marker directory only after promotion'
    }
    # Inspect only Actions expressions. For example, a shell string containing the text
    # "github.token" is not itself a binding. Quoted YAML values may contain a literal '#'.
    function Get-HostWorkflowCode([string]$text) {
        $quotedOrComment = '''(?:''''|[^''])*''|"(?:\\.|[^"\\])*"|(?<comment>(?:^|[ \t])#.*$)'
        $literalIndent = -1
        $lines = foreach ($line in $text -split '\r?\n') {
            if ([string]::IsNullOrWhiteSpace($line)) { ''; continue }
            $indent = $line.Length - $line.TrimStart([char]' ').Length
            # Everything in an indented | or > scalar is data, including a leading '#'.
            if ($literalIndent -ge 0 -and $indent -gt $literalIndent) { $line; continue }
            $literalIndent = -1
            if ($line.Contains('#')) {
                $line = [regex]::Replace($line, $quotedOrComment, {
                    param($part)
                    if ($part.Groups['comment'].Success) { return '' }
                    return $part.Value
                })
            }
            if ($line -cmatch '^[ ]*(?:[\w-]+|''[^'']+''|"[^"]+"):[ \t]*[|>](?:[+-][1-9]?|[1-9][+-]?)?[ \t]*$') { $literalIndent = $indent }
            $line
        }
        return $lines -join "`n"
    }
    function Test-HostWorkflowReference([string]$code, [string]$reference) {
        # A step-level if also accepts an Actions expression without the usual delimiters.
        $code = [regex]::Replace($code, '(?m)^(?:        )?if:[ \t]*(?<test>(?!\s*\$\{\{)\S[^\r\n]*)', {
            param($condition)
            return '${{ ' + $condition.Groups['test'].Value + ' }}'
        })
        $expressions = [regex]::Matches($code, '(?s)\$\{\{(?<body>(?:''(?:''''|[^''])*''|"(?:\\.|[^"\\])*"|[^''"}]|}(?!}))*?)\}\}')
        $references = '(?i)''(?:''''|[^''])*''|"(?:\\.|[^"\\])*"|(?<reference>' + $reference + ')'
        foreach ($expression in $expressions) {
            foreach ($token in [regex]::Matches($expression.Groups['body'].Value, $references)) {
                if ($token.Groups['reference'].Success) { return $true }
            }
        }
        return $false
    }
    $credentialReference = '(?<![.\w])(?:secrets\b|github\s*(?:\.\s*token\b|\[\s*(?:''{1,2}token''{1,2}|"token")\s*\])|toJSON\s*\(\s*github\s*\))'
    # A reference is a path in an Actions expression. Plain filenames and quoted expression strings do not read an output.
    $access = '\s*(?:\.\s*KEY\b|\[\s*[''"]{1,2}KEY[''"]{1,2}\s*\])'
    $markerReference = '(?<![.\w])steps' + $access.Replace('KEY', '[\w-]+') + $access.Replace('KEY', 'outputs') + $access.Replace('KEY', 'host_marker_directory')
    # The host step supplies this destination to its producer. No other step may use the directory directly.
    $hostDestination = '          DESKTOP_AI_COMPANION_HOST_SELFTEST_EVIDENCE: ${{ runner.temp }}\host-selftest-evidence'
    $literalDirectory = '(?<![\w.-])host-selftest-evidence(?![\w.-])'
    function Test-HostMarkerReader([string]$step, [bool]$isHost) {
        # Actions evaluates output references even in a display name or a shell comment.
        if (Test-HostWorkflowReference $step $markerReference) { return $true }
        $pathText = $step
        if ($isHost) {
            $pathText = [regex]::Replace($pathText, '(?m)^' + [regex]::Escape($hostDestination) + '$', '')
        }
        # A step name (including a multiline name) is display text. The next peer key ends it.
        $pathText = [regex]::Replace($pathText, '(?ms)^(?: {8})?(?:name|''name''|"name")[ \t]*:.*?(?=^ {0,8}\S|\z)', '')
        $pathText = [regex]::Replace($pathText, '(?m)''(?:''''|[^''\n])*''|"(?:\\.|[^"\\\n])*"|(?<comment>(?:^|[ \t])#.*$)', {
            param($match)
            if ($match.Groups['comment'].Success) { return '' }
            return $match.Value
        })
        return $pathText -imatch $literalDirectory
    }
    $readerSamples = [ordered]@{
        'Join-Path' = 'run: $path = Join-Path $env:RUNNER_TEMP ''host-selftest-evidence'''
        'concatenation' = 'run: $path = $env:RUNNER_TEMP + ''\host-selftest-evidence'''
    }
    $missedReaders = @(foreach ($sample in $readerSamples.GetEnumerator()) {
        if (-not (Test-HostMarkerReader $sample.Value $false)) { $sample.Key }
    })
    if ($missedReaders.Count) { 'reader samples missed: ' + ($missedReaders -join ', ') }
    $description = 'name: Describe host-selftest-evidence' + [char]10 +
        '        run: Write-Output ''host-selftest-evidence-old'' # host-selftest-evidence'
    if (Test-HostMarkerReader $description $false) { 'a display name, comment, or similarly named directory counted as a host marker reader' }
    foreach ($route in @(@('build.yml', 'Run product self-tests', 'host_selftests', 'build'),
                         @('release.yml', 'Test the build being released', 'release_tests', 'test'))) {
        $workflow, $stepName, $id, $jobId = $route
        $uploadName = 'Keep the host self-test markers of a red run'
        $steps = @(& $leSteps $workflow)
        $runAt = @(for ($i = 0; $i -lt $steps.Count; $i++) {
            if ($steps[$i] -cmatch ('\A ' + [regex]::Escape($stepName) + '\r?\n')) { $i }
        })
        $uploadAt = @(for ($i = 0; $i -lt $steps.Count; $i++) {
            if ($steps[$i] -cmatch ('\A ' + [regex]::Escape($uploadName) + '\r?\n')) { $i }
        })
        if ($runAt.Count -ne 1 -or $uploadAt.Count -ne 1 -or $uploadAt[0] -le $runAt[0]) {
            "$workflow needs one host run followed by its marker upload"
            continue
        }
        $beforeUpload = $steps[($runAt[0])..($uploadAt[0] - 1)] -join "`n"
        if ($beforeUpload -cmatch '(?m)^    steps:[ \t]*\r?$') {
            "$workflow must upload in the same job that issued the host marker directory"
            continue
        }
        $run = $steps[$runAt[0]]
        $upload = $steps[$uploadAt[0]]
        $yaml = (Get-Content -LiteralPath (Join-Path $repoRoot ('.github\workflows\' + $workflow)) -Raw).TrimStart([char]0xfeff)
        $yaml = Get-HostWorkflowCode $yaml
        $credentialSteps = [regex]::Split($yaml, '(?m)^      - name:')
        $jobs = [regex]::Match($yaml, '(?ms)^(?:jobs|''jobs''|"jobs"):[^\r\n]*\r?\n(?<body>.*?)(?=^\S|\z)').Groups['body'].Value
        $job = [regex]::Match($jobs, ('(?ms)^  (?:JOB|''JOB''|"JOB"):[^\r\n]*\r?\n(?<body>.*?)(?=^  \S|\z)').Replace('JOB', $jobId))
        if (-not $job.Success) {
            "$workflow cannot locate the $jobId job containing $stepName"
        } else {
            # Workflow and job env are inherited by both steps; another job's env is unrelated.
            foreach ($scope in @(@('workflow env', $yaml, ''), @("job $jobId env", $job.Groups['body'].Value, '    '))) {
                $location, $section, $indent = $scope
                $envPattern = '(?ms)^' + $indent + '(?:env|''env''|"env")[ \t]*:[^\r\n]*(?:\r?\n(?:(?!^' + $indent + '\S).)*|\z)'
                foreach ($binding in [regex]::Matches($section, $envPattern)) {
                    if (Test-HostWorkflowReference $binding.Value $credentialReference) {
                        "$workflow $location supplies a credential to '$stepName' and its host marker upload"
                    }
                }
            }
            # An earlier step can also supply a credential through the environment file or the checkout.
            # Scan whole steps in this job, including unnamed actions. A token confined to a different
            # step is allowed unless that step also accesses GITHUB_ENV on the route to the upload.
            $stepList = [regex]::Match($job.Groups['body'].Value, '(?ms)^    steps:[ \t]*\n(?<steps>.*?)(?=^    \S|\z)').Groups['steps'].Value
            $priorSteps = [regex]::Split($stepList, '(?m)^      -[ \t]+')
            $sawCheckout = $false
            $sawHost = $false
            $sawUpload = $false
            $markerReaders = @()
            foreach ($prior in $priorSteps | Select-Object -Skip 1) {
                $nameMatch = [regex]::Match($prior, '(?m)^(?:        )?name:[ \t]*(?<name>[^\n]+)')
                $name = if ($nameMatch.Success) { $nameMatch.Groups['name'].Value.Trim() } else { 'unnamed step' }
                if (Test-HostMarkerReader $prior ($name -ceq $stepName)) { $markerReaders += $name }
                if ($name -ceq $uploadName) { $sawUpload = $true }
                if ($sawUpload) { continue }
                if ($name -ceq $stepName) {
                    $sawHost = $true
                    if (-not $sawCheckout) { "$workflow job $jobId needs a checkout with credential persistence disabled before '$stepName'" }
                    continue
                }
                if ($prior -imatch '(?m)^(?:        )?uses:[ \t]*[''"]?actions/checkout@[^\s''"]+[''"]?[ \t]*$') {
                    $sawCheckout = $true
                    $checkoutInputs = [regex]::Match($prior, '(?ms)^(?:        )?with:[ \t]*\n(?<body>.*?)(?=^ {0,8}\S|\z)').Groups['body'].Value
                    if ($checkoutInputs -inotmatch '(?m)^          [''"]?persist-credentials[''"]?[ \t]*:[ \t]*(?:false|''false''|"false")[ \t]*$') {
                        "$workflow checkout '$name' must set persist-credentials to false before the host marker upload"
                    }
                }
                if ($prior -imatch '\bGITHUB_ENV\b' -and (Test-HostWorkflowReference $prior $credentialReference)) {
                    "$workflow step '$name' has access to a credential and GITHUB_ENV before the host marker upload"
                }
            }
            if (-not $sawHost) { "$workflow must run '$stepName' in job $jobId before its marker upload" }
            if ($markerReaders.Count -ne 1 -or $markerReaders[0] -cne $uploadName) {
                "$workflow job $jobId must reserve the host_marker_directory output for '$uploadName' (readers: $($markerReaders -join ', '))"
            }
        }
        foreach ($scope in @(@($stepName, $credentialSteps[$runAt[0] + 1]), @($uploadName, $credentialSteps[$uploadAt[0] + 1]))) {
            $stepBody = [regex]::Split($scope[1], '\r?\n(?= {0,7}\S)')[0]
            if (Test-HostWorkflowReference $stepBody $credentialReference) { "$workflow step '$($scope[0])' binds a credential" }
        }
        $envBlock = [regex]::Match($run, '(?m)^        env:\r?\n(?:          [A-Z_0-9]+:[^\r\n]*\r?\n)+').Value
        $snapshot = '(?m)^          \$beforeHostFailures = \$failures\.Count\r?\n          \$runnerAborted = \$false\r?\n          try \{ \$output = @\(& \.\\tests\\Invoke-SelfTests\.ps1 '
        $signal = 'if ($failures.Count -gt $beforeHostFailures) { Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value ''host_selftests_failed=true'' }'
        $afterHost = '(?m)^          if \(-not \$runnerAborted -and \$selfTestCount -le 0\) \{\r?\n            \$failures \+= [^\r\n]+\r?\n          \}\r?\n          ' + [regex]::Escape($signal) + '\r?$'
        if ($run -cnotmatch ('(?m)^        id: ' + $id + '\r?$') -or
            $envBlock -cnotmatch ('(?m)^' + [regex]::Escape($hostDestination) + '\r?$') -or
            $run -cnotmatch $snapshot -or $run -cnotmatch $afterHost -or [regex]::Matches($run, 'host_selftests_failed=true').Count -ne 1) {
            "$workflow does not report the failures added by its host runner from the designated evidence directory"
        }
        $requiredIf = '        if: ${{ !cancelled() && steps.ID.outcome == ''failure'' && steps.ID.outputs.host_selftests_failed == ''true'' && steps.ID.outputs.host_marker_directory != '''' }}'.Replace('ID', $id)
        $requiredPath = '          path: ${{ steps.ID.outputs.host_marker_directory }}'.Replace('ID', $id)
        if ($upload -cnotmatch ('(?m)^' + [regex]::Escape($requiredIf) + '\r?$') -or
            $upload -cnotmatch '(?m)^        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9(?:[ \t]+#.*)?\r?$' -or
            $upload -cnotmatch ('(?m)^        with:\r?\n          name: host-selftest-markers\r?\n' + [regex]::Escape($requiredPath) + '\r?$')) {
            "$workflow does not limit its pinned upload to the failed host's reported marker directory"
        }
    }
})
Assert-True ($hostMarkerFaults.Count -eq 0) (
    "CI host markers: build.yml and release.yml upload only the host runner's failure evidence" +
    $(if ($hostMarkerFaults.Count) { ' -- ' + ($hostMarkerFaults -join '; ') } else { '' }))
# THE GATE'S LOG NAMES THE COMMIT IT JUDGED (N-bd-int-w3-10): run-gate.ps1 prints GATE-COMMIT, HEAD read by git rev-parse and
# the tree's state read by git status, inside its try and BEFORE the first build header, so a saved log is tied to a commit
# by its own text. Comment-stripped; the order is asserted, not the presence of the line alone.
$leGate = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\run-gate.ps1') -Raw)
$leGateRevParse = $leGate.IndexOf('$gateHead = @(& git -C $repoRoot rev-parse HEAD 2>$null)', [StringComparison]::Ordinal)
$leGateStatus = $leGate.IndexOf('$gateChanged = @(& git -C $repoRoot status --porcelain=v1 --untracked-files=normal 2>$null)', [StringComparison]::Ordinal)
$leGatePrint = $leGate.IndexOf("Write-Host ('GATE-COMMIT: ' + `$gateCommit)", [StringComparison]::Ordinal)
$leGateBuild = $leGate.IndexOf("Write-Host '=== build (Release x64, host + modules)'", [StringComparison]::Ordinal)
$leGateTry = $leGate.IndexOf("Push-Location `$repoRoot`r`ntry {", [StringComparison]::Ordinal)
if ($leGateTry -lt 0) { $leGateTry = $leGate.IndexOf("Push-Location `$repoRoot`ntry {", [StringComparison]::Ordinal) }
Assert-True ($leGateTry -ge 0 -and $leGateRevParse -gt $leGateTry -and $leGateStatus -gt $leGateRevParse -and $leGatePrint -gt $leGateStatus -and
             $leGateBuild -gt $leGatePrint) (
    "lane bl/e: run-gate.ps1 prints GATE-COMMIT (HEAD and the tree's state) inside its try, before the first build header (try $leGateTry, rev-parse $leGateRevParse, status $leGateStatus, print $leGatePrint, build $leGateBuild)")
# CATALOG app.version FOLLOWS THE PUBLISHED RELEASES, NOT THE TAGS (N-bd-w2-packaging-ci-1-01, decision 189 option (a)).
# The freshness check's check 2 and the catalog generator each load packaging\ReleaseVersions.ps1 and take the newest
# release from Get-NewestPublishedRelease, and neither lists v* tags itself any more (a tag can stand with no release
# behind it); build.yml's freshness step gives gh its token, without which CI refuses. Comment-stripped. WITNESS: the
# library's CI refusal is still decided by GITHUB_ACTIONS, so the token wiring is not vacuous.
$leRelFaults = @()
foreach ($leRelScript in @('packaging\Test-ModulePublishFreshness.ps1', 'packaging\New-ContentCatalog.ps1')) {
    $leRelText = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot $leRelScript) -Raw)
    $leRelLoad = $leRelText.IndexOf(". (Join-Path `$PSScriptRoot 'ReleaseVersions.ps1')", [StringComparison]::Ordinal)
    $leRelCall = $leRelText.IndexOf('$newestPublished = Get-NewestPublishedRelease -RepoRoot $RepoRoot', [StringComparison]::Ordinal)
    if ($leRelLoad -lt 0 -or $leRelCall -le $leRelLoad) { $leRelFaults += ($leRelScript + ' does not load ReleaseVersions.ps1 and then call Get-NewestPublishedRelease') }
    if ($leRelText -cmatch "tag'?,?\s*'?--list'?,?\s*'v\*'") { $leRelFaults += ($leRelScript + ' still lists v* tags itself') }
}
$leRelLibrary = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'packaging\ReleaseVersions.ps1') -Raw)
# ONE repository (Codex's review of lane E, 14ca9b52): the catalog's release link is built by Get-ReleasePageUrl from the
# repository the selector reads, no script spells the link itself, and the selector never reads GITHUB_REPOSITORY.
$leRelCatalog = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'packaging\New-ContentCatalog.ps1') -Raw)
if ($leRelCatalog -cnotmatch 'releases = \(Get-ReleasePageUrl\)' -or $leRelCatalog -cmatch 'github\.com/[^/"'']+/[^/"'']+/releases') {
    $leRelFaults += 'New-ContentCatalog.ps1 does not take app.releases from Get-ReleasePageUrl alone'
}
if ($leRelLibrary -cmatch 'GITHUB_REPOSITORY' -or $leRelLibrary -cnotmatch '\$Repository = \$script:ReleaseRepository') {
    $leRelFaults += 'ReleaseVersions.ps1 does not read the one ReleaseRepository'
}
$leRelFreshnessStep = @(& $leSteps 'build.yml' | Where-Object { $_ -cmatch '(?m)^          \.\\packaging\\Test-ModulePublishFreshness\.ps1\r?$' })
if ($leRelFreshnessStep.Count -ne 1 -or $leRelFreshnessStep[0] -cnotmatch '(?m)^        env:\r?\n          GH_TOKEN: \$\{\{ github\.token \}\}\r?$') {
    $leRelFaults += ('build.yml''s freshness step (' + $leRelFreshnessStep.Count + ' found) does not give gh GH_TOKEN')
}
# A PLAIN BUILD OF CONTRACTS OR MODULEKIT EQUALS A SHIPPING BUILD (N-fulltier-1123-06): each project sets
# EmbedUntrackedSources and EmbedAllSources false itself, as every shipping route passed on its command line, so a plain
# dotnet build -c Release no longer embeds the two generated obj sources (measured 2026-11-27 for Contracts, 2026-11-28
# and 2026-11-30 for ModuleKit: at one revision, plain and shipping builds hash equal). It does not make a later build
# reproduce published bytes: both assemblies carry the commit in their version stamp, so a ModuleKit commit still needs
# every zip republished. ModuleKit's half was held from 115f5ba7 because any ModuleKit commit stales every module zip;
# re-done as 72eb4985 (2026-11-28) and held again, it landed with marathon-1201's ModuleKit lane beside
# N-bd-coordinator-01, for a release that republishes every zip anyway. XML comments stripped, so a commented-out
# property does not count. WITNESS: both read.
$leKitFaults = @()
$leKitRead = 0
foreach ($leKit in @('DesktopAICompanion.Contracts', 'DesktopAICompanion.ModuleKit')) {
    $leKitText = [regex]::Replace((Get-Content -LiteralPath (Join-Path $repoRoot ('src\' + $leKit + '\' + $leKit + '.csproj')) -Raw), '(?s)<!--.*?-->', '')
    if ($leKitText -cmatch '<EnableSourceLink>false</EnableSourceLink>') { $leKitRead++ }
    foreach ($leKitProperty in @('EmbedUntrackedSources', 'EmbedAllSources')) {
        if (([regex]::Matches($leKitText, '<' + $leKitProperty + '>\s*false\s*</' + $leKitProperty + '>')).Count -ne 1 -or
            ([regex]::Matches($leKitText, '<' + $leKitProperty + '\b')).Count -ne 1) { $leKitFaults += ($leKit + ' ' + $leKitProperty) }
    }
}
Assert-True ($leKitRead -eq 2 -and $leKitFaults.Count -eq 0) (
    "lane bl/e: Contracts and ModuleKit each set EmbedUntrackedSources and EmbedAllSources false exactly once (WITNESS: $leKitRead of 2 projects read)" +
    $(if ($leKitFaults.Count) { ' -- ' + ($leKitFaults -join ', ') } else { '' }))
Assert-True ($leRelLibrary -cmatch '\$env:GITHUB_ACTIONS -eq ''true''' -and $leRelLibrary -cmatch 'api --paginate \(' -and
             $leRelLibrary -cmatch 'select\(\.draft == false and \.prerelease == false\)' -and $leRelLibrary -cmatch '--jq ''\[length\], ') (
    'lane bl/e: WITNESS ReleaseVersions.ps1 reads every page of published releases with gh, counting each page read, and decides the CI refusal by GITHUB_ACTIONS')
Assert-True ($leRelFaults.Count -eq 0) (
    'lane bl/e: the catalog generator and the freshness check take app.version from the newest published release, and CI gives gh its token' +
    $(if ($leRelFaults.Count) { ' -- ' + ($leRelFaults -join '; ') } else { '' }))

# ---- lane bl/d ----
# THE BRING-TO-FRONT OPTION IS GUARDED BY ITS PREDICATE, WITH THE STAGED PET EXCLUDED (N-bd-int-w3-12). FallDetect raises the
# window a pet landed on only when the user's option is on and the pet is not a self-test's staged one; --hardening-selftest
# asserts the predicate (RaisesLandedWindow) on every input, and this asserts the ARGUMENT at its one call site, which no
# run can reach without raising a real window: flipping `!= null` or passing true would silently disable the option. On
# comment-stripped FallDetect, ending at RiseDetect. WITNESS first: the body was found and holds the raise itself.
$bldForm = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\FormCompanion.cs') -Raw)
$bldFall = Get-MethodBody $bldForm 'private WindowTopHit FallDetect(double y)' @("`n        private WindowTopHit RiseDetect(")
Assert-True ($bldFall.Length -gt 0 -and [regex]::Matches($bldFall, 'NativeMethods\.SetForegroundWindow\(').Count -eq 1) (
    'lane bl/d: WITNESS FallDetect was found in comment-stripped FormCompanion.cs and raises a window exactly once')
Assert-True ($bldFall -cmatch 'if \(RaisesLandedWindow\(EnumWindowsForSelfTest != null, \(\) => Program\.MyData\.GetWindowForeground\(\)\)\)\s*\{\s*NativeMethods\.ShowWindow\(window, 5\);\s*NativeMethods\.SetForegroundWindow\(window\);') (
    'lane bl/d: FallDetect raises the landed-on window only under RaisesLandedWindow(EnumWindowsForSelfTest != null, the option) (N-bd-int-w3-12)')

# THE WEEKLY COMPANION CHECK SHOWS ITS ANSWER (N-bd-w6-docs-1-04). --hardening-selftest asserts the balloon's words
# (StartUp.PetUpdateBalloon); this asserts that RunPetUpdateCheckAsync asks for it with the check's own count, AFTER
# that count exists, and hands both strings to the tray icon's balloon whose click opens Settings, Companions. On the
# comment-stripped method, ending at the next private member. WITNESS first: the body and its stale list were found.
$bldPetCheck = Get-MethodBody (Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\StartUp.cs') -Raw)) 'private async System.Threading.Tasks.Task RunPetUpdateCheckAsync()'
$bldStaleAt = $bldPetCheck.IndexOf('List<string> stale = ', [StringComparison]::Ordinal)
Assert-True ($bldPetCheck.Length -gt 0 -and $bldStaleAt -ge 0) (
    'lane bl/d: WITNESS RunPetUpdateCheckAsync and its stale list were found in comment-stripped StartUp.cs')
$bldBalloonAt = $bldPetCheck.IndexOf('string[] balloon = PetUpdateBalloon(stale.Count);', [StringComparison]::Ordinal)
Assert-True ($bldBalloonAt -gt $bldStaleAt -and
             $bldPetCheck -cmatch 'if \(balloon != null\)\s*PostToUi\(delegate\s*\{\s*if \(pi != null\)\s*pi\.ShowBalloon\(balloon\[0\], balloon\[1\], delegate\s*\{\s*(?:try\s*\{\s*)?DesktopAICompanion\.Wpf\.OptionsShell\.Open\("Companions"\);') (
    'lane bl/d: the weekly companion check shows its count in a balloon that opens Settings, Companions (N-bd-w6-docs-1-04)')

# ---- lane 1108-t ----
# THE MCP TRANSPORT PROBE'S PASS RECEIPT HOLDS NO CONSTANT VERDICT (N-bd-int-w3-29, after N-audit-1106-375). A member set to a
# bare true or false reads the same whatever the run observed: MixedRevisionUsedForNegotiation = false said nothing and was
# removed, as the receipt's earlier constants were. On comment-stripped Program.cs, the anonymous object of the first
# JsonSerializer.Serialize call, the PASS receipt (the FAIL one is built in the catch). WITNESS first: the slice was found
# and holds observed members, and the measure finds the removed member's shape.
$l8tProbe = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tools\AgentBroker.McpTransportProbe\Program.cs') -Raw)
$l8tPassAt = $l8tProbe.IndexOf('JsonSerializer.Serialize(new', [StringComparison]::Ordinal)
$l8tPassEnd = if ($l8tPassAt -ge 0) { $l8tProbe.IndexOf('}));', $l8tPassAt, [StringComparison]::Ordinal) } else { -1 }
$l8tPass = if ($l8tPassEnd -gt $l8tPassAt) { $l8tProbe.Substring($l8tPassAt, $l8tPassEnd - $l8tPassAt) } else { '' }
$l8tConstant = '\b[A-Z][A-Za-z0-9]* = (?:true|false)\s*[,}]'
Assert-True ($l8tPass -cmatch 'Status = "PASS"' -and $l8tPass -cmatch 'MixedInitializeSessionIssued = observed\.MixedSessionIssued' -and
             'Status = "PASS", MixedRevisionUsedForNegotiation = false,' -cmatch $l8tConstant) (
    'lane 1108-t: WITNESS the MCP transport probe''s PASS receipt was found in comment-stripped Program.cs and the measure finds a constant member')
$l8tFound = @([regex]::Matches($l8tPass, $l8tConstant) | ForEach-Object { $_.Value.Trim() })
Assert-True ($l8tFound.Count -eq 0) (
    'lane 1108-t: the MCP transport probe''s PASS receipt sets no member to a literal true or false (N-bd-int-w3-29)' +
    $(if ($l8tFound.Count) { ' -- ' + ($l8tFound -join ', ') } else { '' }))
# THE CLAUDE SMOKE PROBE OPENS THE NATIVE PIPE AT IDENTIFICATION, AS THE PRODUCTION CLIENT DOES (N-bd-int-w3-31 (4)). Opened
# without a level, the pipe's server could impersonate the probe's user at the system default. Asserted as the ARGUMENT of
# the probe's one pipe-client construction, comment-stripped. WITNESS first: there is exactly one, and the production client
# it must match still asks for Identification.
$l8tSmoke = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tools\AgentBroker.ClaudeSmokeProbe\PipeOwnerProbe.cs') -Raw)
$l8tClient = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tools\AgentBroker.ClaudeAdapter\WindowsNativePeerConnection.cs') -Raw)
$l8tSmokeOpens = @([regex]::Matches($l8tSmoke, 'new NamedPipeClientStream\(([^;]*)\);'))
Assert-True ($l8tSmokeOpens.Count -eq 1 -and
             $l8tClient -cmatch 'new NamedPipeClientStream\("\.", pipeName, PipeDirection\.InOut, PipeOptions\.Asynchronous,\s*TokenImpersonationLevel\.Identification\)') (
    'lane 1108-t: WITNESS the Claude smoke probe constructs one pipe client and the production client opens its own at Identification')
Assert-True ($l8tSmokeOpens.Count -eq 1 -and $l8tSmokeOpens[0].Groups[1].Value -cmatch ',\s*TokenImpersonationLevel\.Identification\s*\z') (
    'lane 1108-t: the Claude smoke probe opens the native pipe at Identification, as the production client does (N-bd-int-w3-31)')
# THE INSTALL STILL PUBLISHES ITS SETTINGS STAGE THROUGH Publish-NewSettingsStage (N-bd-int-w3-31 (1)). Its -SelfTest calls the
# function directly, so nothing failed if the install stopped calling it. Asserted as the call with its arguments, once, in
# ORDER after the install's destination check and before it records the data installed; comment-stripped. WITNESS first.
$l8tInstall = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tools\agentbroker\Install-LocalAgentBroker.ps1') -Raw)
$l8tGuard = $l8tInstall.IndexOf('[void](Assert-ContainedPath $moduleData $dataParent)', [StringComparison]::Ordinal)
$l8tPublish = $l8tInstall.IndexOf('Publish-NewSettingsStage $dataStage $moduleData $dataParent', [StringComparison]::Ordinal)
$l8tDone = $l8tInstall.IndexOf('$dataInstalled = $true', [StringComparison]::Ordinal)
Assert-True ($l8tGuard -ge 0 -and $l8tDone -gt $l8tGuard -and [regex]::Matches($l8tInstall, 'function Publish-NewSettingsStage\(').Count -eq 1) (
    'lane 1108-t: WITNESS Install-LocalAgentBroker.ps1 defines Publish-NewSettingsStage once, and its install path checks the data destination and records the data installed')
Assert-True ($l8tPublish -gt $l8tGuard -and $l8tDone -gt $l8tPublish -and
             [regex]::Matches($l8tInstall, [regex]::Escape('Publish-NewSettingsStage $dataStage $moduleData $dataParent')).Count -eq 1) (
    'lane 1108-t: the install publishes its new settings stage through Publish-NewSettingsStage, after the destination check and before it records the data installed (N-bd-int-w3-31)')

# ---- lane bl/d round 2 ----
# THE LEGACY DATA FOLDER IS NAMED, NEVER MOVED (N-audit-1106-233, revised 2026-11-28). Who owns a folder ids used to share
# cannot be proved from one launch's admitted modules, so LoadFrom only names it, once, after every module is admitted and
# before any Init, and nothing in the module host moves a data folder. --module-host-selftest asserts the note's outcome;
# this asserts the call, its argument and its order, and that no Directory.Move is left in ModuleHost.cs. Comment-stripped.
$bld2Host = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Plugins\ModuleHost.cs') -Raw)
$bld2Loader = Get-MethodBody $bld2Host 'public int LoadFrom(string modulesRoot, IHost host, Action<string> log, IReadOnlyCollection<string> pendingRemoval)'
$bld2Admit = $bld2Loader.IndexOf('admitted.Add(new Admitted {', [StringComparison]::Ordinal)
$bld2Move = $bld2Loader.IndexOf('NoteLegacyDataFolders(admitted.ConvertAll(x => x.Id), DataRootForSelfTest ?? Path.Combine(AppPaths.DataRoot, "modules"), log);', [StringComparison]::Ordinal)
$bld2Init = $bld2Loader.IndexOf('module.Init(host)', [StringComparison]::Ordinal)
$fb2Info = [regex]::Matches($bld2Loader, '\.\s*Info\b|\bInfo\s*:')
Assert-True ($fb2Info.Count -eq 1 -and $fb2Info[0].Index -lt $bld2Admit -and $bld2Admit -lt $bld2Init) (
    'F-B2 MODULE_INFO_READ_ONCE_AT_ADMISSION')
Assert-True ($bld2Loader.Length -gt 0 -and $bld2Admit -ge 0 -and $bld2Init -ge 0) (
    'lane bl/d r2: WITNESS LoadFrom was found in comment-stripped ModuleHost.cs, with its admission and its Init')
Assert-True ($bld2Move -gt $bld2Admit -and $bld2Init -gt $bld2Move -and [regex]::Matches($bld2Loader, 'NoteLegacyDataFolders\(').Count -eq 1 -and
             $bld2Host.IndexOf('Directory.Move(', [StringComparison]::Ordinal) -lt 0) (
    'lane bl/d r2: LoadFrom names legacy data folders once, after admitting every module and before any Init, and moves none (N-audit-1106-233)')

# THE UNINSTALL AND THE IDENTITY ARE ONE WRITE (N-audit-1106-241, revised 2026-11-28). --module-host-selftest asserts what a
# marker line with, without and with an unknown identity removes; this asserts the Modules pane writes the one line with the
# id the loader ADMITTED its module under (Codex ff5c1ae9, point 3b: never a reread of Info; "" when none was loaded), and
# that the shipped seam is the loader's snapshot. Comment-stripped ModulesPaneControl.cs.
$bld2Pane = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\Portable\Wpf\ModulesPaneControl.cs') -Raw)
# Re-pointed by marathon-1201 lane w2-hostmods (N-audit-1201-F-C04): the write goes through the MarkForRemoval seam, so
# --wpf-options-selftest can press Uninstall; its shipped wiring is the very call this asserted before.
Assert-True ($bld2Pane -cmatch 'string admitted = _seams\.AdmittedIdOf != null \? _seams\.AdmittedIdOf\(id\) : null;\s*_seams\.MarkForRemoval\(id, admitted \?\? ""\);' -and
             $bld2Pane -cmatch 'MarkForRemoval = DesktopAICompanion\.Plugins\.PendingModuleRemovals\.MarkForRemovalWithIdentity,' -and
             $bld2Pane -cmatch 'AdmittedIdOf = ModulesPaneControl\.LiveAdmittedId,' -and
             $bld2Pane -cnotmatch 'PendingModuleRemovals\.MarkForRemoval\(id\)') (
    'lane bl/d r2: the Modules pane marks an uninstall with the identity its loaded module declared, in one write (N-audit-1106-241)')

# PROXY SIGN-IN ONLY FROM THE HOST'S OWN BUTTONS (N-audit-1106-387, revised 2026-11-28). --security-selftest asserts the
# handler (credentials only when a call opts in) and the words for a withheld sign-in; this asserts WHO opts in, which no
# self-test reaches without pressing a real button: each pane's one Check fetch and one Install/Update download pass
# proxySignIn: true. The three additional sites are the scoped catalog listing, catalog lookup and asset download.
# The module receives results and never inherits an ambient permission.
# comment-stripped sources. WITNESS first: each pane's press paths were found. Re-pointed at the bl/c merge
# (N-shipped-shimeji-tick-01): the Companions pane downloads a tick variant's members and the classic file through one
# asset loop, so its one download names asset.Url and asset.Sha256.
$bld2Pets =Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\Portable\Wpf\CompanionsPaneControl.cs') -Raw)
$bld2Mods = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\Portable\Wpf\ModulesPaneControl.cs') -Raw)
Assert-True ([regex]::Matches($bld2Pets, 'RemoteCatalogClient\.RefreshSharedAsync\(').Count -eq 1 -and
             [regex]::Matches($bld2Pets, 'RemoteCatalogClient\.DownloadVerifiedAsync\(').Count -eq 1 -and
             [regex]::Matches($bld2Mods, 'RemoteCatalogClient\.RefreshSharedAsync\(').Count -eq 1 -and
             [regex]::Matches($bld2Mods, 'RemoteCatalogClient\.DownloadVerifiedAsync\(').Count -eq 1) (
    'lane bl/d r2: WITNESS the Companions and Modules panes each make one Check fetch and one Install/Update download')
Assert-True ($bld2Pets -cmatch 'RemoteCatalogClient\.RefreshSharedAsync\(proxySignIn: true, cancellationToken: _netCts\.Token\)' -and
             $bld2Pets -cmatch 'RemoteCatalogClient\.DownloadVerifiedAsync\(\s*asset\.Url, asset\.Sha256, CompanionXmlValidator\.MaximumXmlBytes, proxySignIn: true, ' -and
             $bld2Mods -cmatch 'RemoteCatalogClient\.RefreshSharedAsync\(proxySignIn: true, cancellationToken: token\)' -and
             $bld2Mods -cmatch 'RemoteCatalogClient\.DownloadVerifiedAsync\(m\.Url, m\.Sha256, RemoteCatalogClient\.MaximumModuleBytes,\s*proxySignIn: true, ') (
    'lane bl/d r2: the host''s own Check, Install and Update opt in to the proxy sign-in (N-audit-1106-387)')
$bld2OptIns = 0
foreach ($bld2File in Get-ChildItem -LiteralPath (Join-Path $repoRoot 'src') -Recurse -Filter '*.cs') {
    $bld2OptIns += [regex]::Matches((Remove-LineComments (Get-Content -LiteralPath $bld2File.FullName -Raw)), 'proxySignIn: true').Count
}
$bld2Secure = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\SecureDownload.cs') -Raw)
$buttonOptIns = [regex]::Matches($catalogBindings, 'proxySignIn: true').Count
Assert-True ($bld2OptIns -eq 7 -and $buttonOptIns -eq 3 -and $catalogBindings -cnotmatch 'AsyncLocal' -and $bld2Secure.IndexOf('AsyncLocal', [StringComparison]::Ordinal) -lt 0) (
    'lane bl/d r2: nothing else in src opts in to the proxy sign-in, and no ambient mark exists (N-audit-1106-387)')

# THE SESSIONS ROW IS FED THE TICK'S SCREEN READ (N-audit-1106-108). --module-selftest=agentflow asserts the row's words for
# every combination (SessionsLine with a screen count or none); this asserts the WIRING no self-test tick reaches without a
# real VS Code panel: the sweep's unpressed count is taken only when a panel was read and no card was unreadable, it is
# handed to the UI thread and stored there BEFORE Apply builds the row, and Apply passes it. On comment-stripped
# AgentFlowModule.cs. WITNESS first: the store and the Apply call were found.
$bld2Flow = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'modules\AgentFlow\AgentFlowModule.cs') -Raw)
$bld2Store = $bld2Flow.IndexOf('_screenPrompts = forScreenPrompts;', [StringComparison]::Ordinal)
$bld2Apply = $bld2Flow.IndexOf('Apply(forApply, forWatchClaude, forWatchCodex);', [StringComparison]::Ordinal)
Assert-True ($bld2Store -ge 0 -and $bld2Apply -ge 0) (
    'lane bl/d r2: WITNESS the tick stores its screen count and calls Apply, in comment-stripped AgentFlowModule.cs')
Assert-True ($bld2Flow -cmatch 'if \(sawPanel && !sawBlind\) screenPrompts = pass\.Unpressed\.Count;' -and
             $bld2Store -lt $bld2Apply -and
             $bld2Flow -cmatch '_sessionsLine = SessionsLine\(results, scannedClaude, scannedCodex, _screenPrompts\);') (
    'lane bl/d r2: the sessions row is built from the tick''s screen read, stored before Apply (N-audit-1106-108)')

# A PACK ON DISK THE LOADER REFUSED IS REPAIRED, NEVER OVERWRITTEN IN PLACE (N-audit-1106-216, owner decision (b); revised
# 2026-11-28 for Codex bdd89f78 point 6). --module-selftest=fortunes asserts the pieces (RefusedOnDisk with each file's
# SHA-256, DecidePackWrite, create-new, ReplaceKeepingRefusedCopy keeping the refused copy, the status clause); this asserts
# their WIRING in the two pane paths no self-test drives (they need a live host's catalog): Download selected asks
# DecidePackWrite against the files SHOWN, leaves what it must, repairs through the importer, and writes a new pack only
# create-new; Available online labels the repair rows from what CacheMissingPacks recorded. Comment-stripped. WITNESS first.
$bld2Fort = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'modules\Fortunes\FortunesModule.cs') -Raw)
$bld2Download = Get-MethodBody $bld2Fort 'private PackDownloadBatch BeginPackDownload(IReadOnlyList<string> ids)'
$bld2Listing = Get-MethodBody $bld2Fort 'private IReadOnlyList<ListItem> LoadAvailablePackItems()'
$bld2Cache = Get-MethodBody $bld2Fort 'private int CacheMissingPacks(IReadOnlyList<CatalogItem> items)'
Assert-True ($bld2Download.Length -gt 0 -and $bld2Listing.Length -gt 0 -and $bld2Cache.Length -gt 0 -and
             [regex]::Matches($bld2Download, 'DecidePackWrite\(').Count -eq 1) (
    'lane bl/d r2: WITNESS DownloadPacksAsync, LoadAvailablePackItems and CacheMissingPacks were found, the download deciding in one place')
Assert-True ($bld2Download -cmatch 'PackWrite write = DecidePackWrite\(id, directory, shown, out leftReason\);\s*if \(write == PackWrite\.Leave\)\s*\{[^}]*return;\s*\}\s*if \(write == PackWrite\.Replace\)\s*\{\s*string listed = shown\[id\];\s*RepairResult repair = await Task\.Run\(delegate \{ return ReplaceKeepingRefusedCopy\(bytes, id, directory, listed, _shutdown\.Token\); \}\);\s*if \(!repair\.Replaced\)\s*\{[^}]*return;\s*\}[^}]*\}\s*else\s*await WriteNewPackAsync\(destination, bytes, _shutdown\.Token\);' -and
             $bld2Download.IndexOf('File.WriteAllBytesAsync(', [StringComparison]::Ordinal) -lt 0 -and
             $bld2Listing -cmatch 'Detail = _refusedOnDisk\.ContainsKey\(pack\.Id\) \? RefusedOnDiskDetail : detail,' -and
             $bld2Cache -cmatch 'foreach \(KeyValuePair<string, string> shown in RefusedOnDisk\(_availablePacks, FortunePaths\.FortunesDir\)\)\s*_refusedOnDisk\[shown\.Key\] = shown\.Value;') (
    'lane bl/d r2: Download selected repairs a pack on disk through the importer and Available online labels it (N-audit-1106-216)')
# ...and the digests it is bound to are the ones SHOWN when Download was pressed (Codex d4443cdc, point b): taken from the
# live set by ShownDigestsOf before the method's first await, and the live set read nowhere else in it, so a Check online
# that rebuilds it during the downloads cannot lend a later file's digest to the repair.
$bld2FirstAwait = $bld2Download.IndexOf('await ', [StringComparison]::Ordinal)
$bld2Snapshot = $bld2Download.IndexOf('Dictionary<string, string> shown = ShownDigestsOf(pending, _refusedOnDisk);', [StringComparison]::Ordinal)
Assert-True ($bld2Snapshot -ge 0 -and $bld2FirstAwait -gt $bld2Snapshot -and
             [regex]::Matches($bld2Download, '_refusedOnDisk').Count -eq 1) (
    'lane bl/d r2: Download selected binds each repair to the digest shown when it was pressed (N-audit-1106-216)')

# ---- lane 1109-v ----
$v1109LaunchSource = Remove-LineComments (Get-Content -Raw -LiteralPath (Join-Path $repoRoot 'tools\AgentBroker.Worker\Adapters\CodexNoticeProcess.cs'))
$v1109Launch = Get-MethodBody $v1109LaunchSource 'internal static async Task<CodexQueueRun> RunAsync(' @("`n    private static ")
$v1109Create = $v1109Launch.IndexOf('CodexNoticeNative.CreateProcessW(path, commandLine', [StringComparison]::Ordinal)
$v1109Compare = $v1109Launch.IndexOf('(compareChild ?? CodexImageFile.Compare)(child, image)', [StringComparison]::Ordinal)
$v1109Resume = $v1109Launch.IndexOf('CodexNoticeNative.ResumeThread(thread)', [StringComparison]::Ordinal)
Assert-True ($v1109Create -ge 0 -and $v1109Compare -gt $v1109Create -and $v1109Resume -gt $v1109Compare -and
            $v1109Launch -cmatch 'CreateProcessW\(path, commandLine,\s*0, 0, true,\s*CodexNoticeNative\.CreateSuspended \|' -and
            $v1109Launch -cmatch 'if \(match != "ok"\)\s*return await AbortSuspendedAsync\(child,' -and
            $v1109Launch -cnotmatch 'UseShellExecute|\.Arguments\s*=') 'lane 1109-v: the fixed queue child stays suspended until its held image matches'
$v1109Program = Remove-LineComments (Get-Content -Raw -LiteralPath (Join-Path $repoRoot 'tools\AgentBroker.Worker\Program.cs'))
$v1109Bridge = Remove-LineComments (Get-Content -Raw -LiteralPath (Join-Path $repoRoot 'tools\AgentBroker.Worker\McpStdioBridge.cs'))
Assert-True ($v1109Program -cmatch 'if \(args\.Length == 3 && args\[0\] == "--mcp-stdio" && args\[1\] == "--data"\)\s*return await McpStdioBridge\.RunStandardInputAsync\(args\[2\]\);' -and
            $v1109Bridge -cmatch 'RunStandardInputAsync\(string directory\)\s*=> ForwardInputAsync\(directory, Console\.OpenStandardInput\(\), Console\.OpenStandardOutput\(\), CodexStdinOrigin\.Observe\(\), default\)' -and
            $v1109Bridge -cmatch '=> ForwardInputAsync\(directory, input, output, null, stop\)' -and
            $v1109Bridge -cmatch 'if \(origin is not null\) request\.Headers\.Add\(CodexStdinOrigin\.HeaderName, origin\.HeaderValue\)') 'lane 1109-v: only the standard input entry supplies a pipe observation for forwarding'

# ---- lane 1129-wake ----
# FRESH INSTALLS WAKE BY DEFAULT (the owner's ruling of 2026-11-29). Install-LocalAgentBroker.ps1 -SelfTest pins the values
# New-FreshAgentBrokerSettings returns, but nothing failed if the install path stopped calling it and wrote its own literal.
# Asserted as the exact statement at the fresh-settings site (between the settings stage being created and the settings
# being serialized), with the function's literal the only settings literal left; comment-stripped. WITNESS first.
$w1129Install = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tools\agentbroker\Install-LocalAgentBroker.ps1') -Raw)
$w1129StageMarker = '$dataStageCreated = $true'
$w1129Stage = $w1129Install.IndexOf($w1129StageMarker, [StringComparison]::Ordinal)
$w1129Serialize = $w1129Install.IndexOf('$settingsBytes = [Text.UTF8Encoding]::new($false).GetBytes(($settings | ConvertTo-Json -Compress))', [StringComparison]::Ordinal)
Assert-True ($w1129Stage -ge 0 -and $w1129Serialize -gt $w1129Stage -and
             [regex]::Matches($w1129Install, 'function New-FreshAgentBrokerSettings \{').Count -eq 1) (
    'lane 1129-wake: WITNESS Install-LocalAgentBroker.ps1 defines New-FreshAgentBrokerSettings once and has its fresh-settings site')
$w1129Site = if ($w1129Stage -ge 0 -and $w1129Serialize -gt $w1129Stage) {
    $w1129Install.Substring($w1129Stage + $w1129StageMarker.Length, $w1129Serialize - $w1129Stage - $w1129StageMarker.Length).Trim() } else { '' }
Assert-True ($w1129Site -ceq '$settings = New-FreshAgentBrokerSettings' -and
             [regex]::Matches($w1129Install, '\[ordered\]@\{ enabled = ').Count -eq 1) (
    'lane 1129-wake: the install writes the settings New-FreshAgentBrokerSettings returns at its fresh-settings site, and no other settings literal exists')

# ---- lane 1129-tools ----
# A SAVED ENVIRONMENT VALUE GOES BACK THROUGH THE NULL GUARD (N-tools-pwsh-null-env-restore-01). Under pwsh,
# [Environment]::SetEnvironmentVariable(name, $null, 'Process') leaves an EMPTY variable instead of removing it: PowerShell
# passes '' for $null to a .NET string parameter, and .NET 10 keeps an empty value (measured 2026-11-29: pwsh 7.6.5 on .NET
# 10.0.11 present, Windows PowerShell 5.1 absent). A script that saved an absent variable and wrote it back that way left
# every later child an empty one, and a test of "the variable is unset" tested '' under pwsh. Read by AST from every
# tracked or untracked-not-ignored .ps1 ($ciScripts, above), so comments never count: a SetEnvironmentVariable call on
# [Environment] whose value is the literal $null, or a variable (or an element of one) that the same file assigns from
# GetEnvironmentVariable or an $env: read, must sit in the else branch of `if ($null -eq <that value>)` whose first
# branch runs Remove-Item on Env:. A value from anywhere else (a literal, a computed path) is not judged, since only a
# read-back value can be the null a restore writes. WITNESS first: a synthetic script with each shape, then the real
# tree's guarded restores, then the real tree's offenders (none).
function Get-NullEnvRestoreSites([System.Management.Automation.Language.Ast]$Ast) {
    $unwrap = {
        param($node)
        while ($true) {
            if ($node -is [System.Management.Automation.Language.ParenExpressionAst] -and
                $node.Pipeline -is [System.Management.Automation.Language.PipelineAst] -and
                $node.Pipeline.PipelineElements.Count -eq 1 -and
                $node.Pipeline.PipelineElements[0] -is [System.Management.Automation.Language.CommandExpressionAst]) {
                $node = $node.Pipeline.PipelineElements[0].Expression
            }
            elseif ($node -is [System.Management.Automation.Language.ConvertExpressionAst]) { $node = $node.Child }
            else { return $node }
        }
    }
    $rootName = {
        param($node)
        $node = & $unwrap $node
        while ($node -is [System.Management.Automation.Language.IndexExpressionAst] -or
               $node -is [System.Management.Automation.Language.MemberExpressionAst]) {
            $node = if ($node -is [System.Management.Automation.Language.IndexExpressionAst]) { $node.Target } else { $node.Expression }
            $node = & $unwrap $node
        }
        if ($node -is [System.Management.Automation.Language.VariableExpressionAst]) { return $node.VariablePath.UserPath }
        return $null
    }
    $isEnvironmentCall = {
        param($node, [string]$Member)
        $node -is [System.Management.Automation.Language.InvokeMemberExpressionAst] -and $node.Static -and
        $node.Expression -is [System.Management.Automation.Language.TypeExpressionAst] -and
        $node.Expression.TypeName.FullName -match '^(?i)(System\.)?Environment$' -and
        $node.Member -is [System.Management.Automation.Language.StringConstantExpressionAst] -and
        $node.Member.Value -ieq $Member
    }
    # The variable a SetEnvironmentVariable call names, and the one a Remove-Item of Env: removes, resolved the same way:
    # 'lit:<name>' for a literal ('NAME', 'Env:NAME', a bare Env:NAME), 'var:<variable>' for $variable and
    # ('Env:' + $variable). Anything else (an expandable string, a member, a call) is $null, and an unresolved name never
    # matches, so a guard whose names cannot be read statically is refused (Codex's review of 9a97f47d).
    $nameKey = {
        param($node)
        $node = & $unwrap $node
        if ($node -is [System.Management.Automation.Language.StringConstantExpressionAst]) { return 'lit:' + $node.Value.ToLowerInvariant() }
        if ($node -is [System.Management.Automation.Language.VariableExpressionAst] -and -not $node.VariablePath.DriveName) {
            return 'var:' + $node.VariablePath.UserPath.ToLowerInvariant()
        }
        return $null
    }
    $envPathKey = {
        param($node)
        $node = & $unwrap $node
        if ($node -is [System.Management.Automation.Language.StringConstantExpressionAst] -and $node.Value -match '^(?i)env:\\?(.+)$') {
            return 'lit:' + $Matches[1].ToLowerInvariant()
        }
        if ($node -is [System.Management.Automation.Language.BinaryExpressionAst] -and
            $node.Operator -eq [System.Management.Automation.Language.TokenKind]::Plus -and
            $node.Left -is [System.Management.Automation.Language.StringConstantExpressionAst] -and
            $node.Left.Value -match '^(?i)env:\\?$') {
            return & $nameKey $node.Right
        }
        return $null
    }
    # The key a Remove-Item statement removes, or $null: its -LiteralPath/-Path argument, else its first positional one.
    $removedKey = {
        param($statement)
        if ($statement -isnot [System.Management.Automation.Language.PipelineAst] -or $statement.PipelineElements.Count -ne 1) { return $null }
        $command = $statement.PipelineElements[0]
        if ($command -isnot [System.Management.Automation.Language.CommandAst] -or $command.GetCommandName() -ine 'Remove-Item') { return $null }
        $elements = $command.CommandElements
        $positional = $null
        $named = $null
        $hasNamed = $false
        for ($i = 1; $i -lt $elements.Count; $i++) {
            $element = $elements[$i]
            if ($element -is [System.Management.Automation.Language.CommandParameterAst]) {
                # A WhatIf in any spelling only previews, even -WhatIf:$false is refused (conservative): the full name, its
                # alias -wi and every prefix from -Wh up. -W is refused too: WarningAction and WarningVariable also start
                # with W, so it is ambiguous and the command fails to bind and removes nothing (measured on 5.1 and 7.6.5).
                if ($element.ParameterName -match '^(?i)(w|wh|wha|what|whati|whatif|wi)$') { return $null }
                $value = $element.Argument
                if ($null -eq $value -and $element.ParameterName -notmatch '^(?i)(Force|Recurse|WhatIf|Confirm|Verbose|Debug)$' -and
                    $i + 1 -lt $elements.Count) { $i++; $value = $elements[$i] }
                if ($element.ParameterName -match '^(?i)(LiteralPath|Path|PSPath|LP)$') { $named = $value; $hasNamed = $true }
            }
            elseif ($null -eq $positional) { $positional = $element }
        }
        # Answered only once every element is read, so a WhatIf after the path refuses the guard as one before it does.
        if ($hasNamed) { return & $envPathKey $named }
        if ($null -eq $positional) { return $null }
        return & $envPathKey $positional
    }
    $saved = @{}
    foreach ($assignment in @($Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] }, $true))) {
        $right = $assignment.Right
        if ($right -is [System.Management.Automation.Language.PipelineAst] -and $right.PipelineElements.Count -eq 1) { $right = $right.PipelineElements[0] }
        if ($right -isnot [System.Management.Automation.Language.CommandExpressionAst]) { continue }
        $value = & $unwrap $right.Expression
        $fromEnvironment = (& $isEnvironmentCall $value 'GetEnvironmentVariable') -or
            ($value -is [System.Management.Automation.Language.VariableExpressionAst] -and $value.VariablePath.DriveName -ieq 'env')
        if (-not $fromEnvironment) { continue }
        $name = & $rootName $assignment.Left
        if ($name) { $saved[$name.ToLowerInvariant()] = $true }
    }
    $sites = New-Object 'Collections.Generic.List[object]'
    foreach ($call in @($Ast.FindAll({ param($n) & $isEnvironmentCall $n 'SetEnvironmentVariable' }, $true))) {
        if ($null -eq $call.Arguments -or $call.Arguments.Count -lt 2) { continue }
        $value = & $unwrap $call.Arguments[1]
        $literalNull = $value -is [System.Management.Automation.Language.VariableExpressionAst] -and $value.VariablePath.UserPath -ieq 'null'
        $root = & $rootName $value
        $readBack = -not $literalNull -and $null -ne $root -and $saved.ContainsKey($root.ToLowerInvariant())
        if (-not $literalNull -and -not $readBack) { continue }
        $guarded = $false
        $setKey = & $nameKey $call.Arguments[0]
        if ($readBack -and $null -ne $setKey) {
            $want = '$null -eq ' + $value.Extent.Text
            $parent = $call.Parent
            while ($null -ne $parent -and -not $guarded) {
                if ($parent -is [System.Management.Automation.Language.IfStatementAst] -and $null -ne $parent.ElseClause -and
                    $call.Extent.StartOffset -ge $parent.ElseClause.Extent.StartOffset -and
                    $call.Extent.EndOffset -le $parent.ElseClause.Extent.EndOffset -and
                    ($parent.Clauses[0].Item1.Extent.Text -replace '\s+', ' ') -ieq $want) {
                    # The null branch must REMOVE THE SAME VARIABLE as one of its own top-level statements, reached before
                    # any return, throw, exit, break or continue: a removal nested in another condition, loop or
                    # scriptblock, or after a jump, may never run, and one of another variable leaves this one empty.
                    foreach ($statement in $parent.Clauses[0].Item2.Statements) {
                        if ($statement -is [System.Management.Automation.Language.ReturnStatementAst] -or
                            $statement -is [System.Management.Automation.Language.ThrowStatementAst] -or
                            $statement -is [System.Management.Automation.Language.ExitStatementAst] -or
                            $statement -is [System.Management.Automation.Language.BreakStatementAst] -or
                            $statement -is [System.Management.Automation.Language.ContinueStatementAst]) { break }
                        if ((& $removedKey $statement) -ceq $setKey) { $guarded = $true; break }
                    }
                }
                $parent = $parent.Parent
            }
        }
        $sites.Add([pscustomobject]@{ Line = $call.Extent.StartLineNumber; Guarded = $guarded; LiteralNull = $literalNull })
    }
    return ,$sites
}
$nullEnvFixture = @'
$keep = [Environment]::GetEnvironmentVariable('A', 'Process')
$table = @{}
$table['B'] = [System.Environment]::GetEnvironmentVariable('B', 'Process')
$fromDrive = $env:C
$computed = Join-Path 'x' 'y'
[Environment]::SetEnvironmentVariable('A', $null, 'Process')
[Environment]::SetEnvironmentVariable('A', $keep, 'Process')
[Environment]::SetEnvironmentVariable('B', $table['B'], 'Process')
[Environment]::SetEnvironmentVariable('C', ([string]$fromDrive), 'Process')
if ($null -eq $keep) { Remove-Item -LiteralPath 'Env:A' -ErrorAction SilentlyContinue }
else { [Environment]::SetEnvironmentVariable('A', $keep, 'Process') }
if ($null -eq $table['B']) { Write-Output 'kept' }
else { [Environment]::SetEnvironmentVariable('B', $table['B'], 'Process') }
[Environment]::SetEnvironmentVariable('D', $computed, 'Process')
[Environment]::SetEnvironmentVariable('E', 'literal', 'Process')
foreach ($n in @('B')) { if ($null -eq $table[$n]) { Remove-Item -LiteralPath ('Env:' + $n) -ErrorAction SilentlyContinue } else { [Environment]::SetEnvironmentVariable($n, $table[$n], 'Process') } }
if ($null -eq $keep) { Remove-Item Env:OTHER } else { [Environment]::SetEnvironmentVariable('A', $keep, 'Process') }
if ($null -eq $keep) { if ($false) { Remove-Item -LiteralPath 'Env:A' } } else { [Environment]::SetEnvironmentVariable('A', $keep, 'Process') }
if ($null -eq $keep) { return; Remove-Item -LiteralPath 'Env:A' } else { [Environment]::SetEnvironmentVariable('A', $keep, 'Process') }
if ($null -eq $keep) { Remove-Item -LiteralPath "Env:$n" } else { [Environment]::SetEnvironmentVariable("$n", $keep, 'Process') }
foreach ($n in @('B')) { if ($null -eq $table[$n]) { Remove-Item -LiteralPath ('Env:' + $other) } else { [Environment]::SetEnvironmentVariable($n, $table[$n], 'Process') } }
if ($null -eq $keep) { Remove-Item -LiteralPath 'Env:A' -WhatIf } else { [Environment]::SetEnvironmentVariable('A', $keep, 'Process') }
if ($null -eq $keep) { Remove-Item -wi -LiteralPath 'Env:A' } else { [Environment]::SetEnvironmentVariable('A', $keep, 'Process') }
if ($null -eq $keep) { Remove-Item -LiteralPath 'Env:A' -Wh:$false } else { [Environment]::SetEnvironmentVariable('A', $keep, 'Process') }
'@
$nullEnvFixtureTokens = $null
$nullEnvFixtureErrors = $null
$nullEnvFixtureAst = [System.Management.Automation.Language.Parser]::ParseInput($nullEnvFixture, [ref]$nullEnvFixtureTokens, [ref]$nullEnvFixtureErrors)
$nullEnvFixtureSites = Get-NullEnvRestoreSites $nullEnvFixtureAst
$nullEnvFixtureFlagged = (@($nullEnvFixtureSites | Where-Object { -not $_.Guarded -and $_.Line -lt 16 } | ForEach-Object { $_.Line }) -join ',')
Assert-True ($nullEnvFixtureErrors.Count -eq 0 -and $nullEnvFixtureFlagged -ceq '6,7,8,9,13' -and
             (@($nullEnvFixtureSites | Where-Object { $_.Guarded -and $_.Line -lt 16 } | ForEach-Object { $_.Line }) -join ',') -ceq '11') (
    "lane 1129-tools: WITNESS the null-restore scan flags a literal `$null, an unguarded read-back value and a guard that removes nothing, and passes the guarded restore (flagged lines $nullEnvFixtureFlagged)")
# Codex's review of 9a97f47d: a null branch that removes ANOTHER variable (17, 21), whose removal is nested in a condition
# (18) or follows a return (19), or whose names cannot be read statically (20) is no guard; nor is a removal that only
# previews, with WhatIf spelled out (22), as its alias -wi (23) or as a prefix, even set false (24, -Wh:$false; the
# re-review of eb3b4533). Lines 11 and 16 (a literal name and a variable name) are the guards that pass.
$nullEnvFixtureLoose = (@($nullEnvFixtureSites | Where-Object { -not $_.Guarded -and $_.Line -ge 16 } | ForEach-Object { $_.Line }) -join ',')
$nullEnvFixtureGuarded = (@($nullEnvFixtureSites | Where-Object { $_.Guarded -and $_.Line -ge 16 } | ForEach-Object { $_.Line }) -join ',')
Assert-True ($nullEnvFixtureLoose -ceq '17,18,19,20,21,22,23,24' -and $nullEnvFixtureGuarded -ceq '16') (
    "lane 1129-tools: the null-restore scan refuses a guard that removes another variable, removes it only conditionally or after a return, names it dynamically or only previews it with WhatIf (refused lines $nullEnvFixtureLoose, guarded lines $nullEnvFixtureGuarded)")
$nullEnvGuarded = 0
$nullEnvOffenders = New-Object 'Collections.Generic.List[string]'
foreach ($nullEnvScript in $ciScripts) {
    $nullEnvTokens = $null
    $nullEnvErrors = $null
    $nullEnvAst = [System.Management.Automation.Language.Parser]::ParseFile($nullEnvScript, [ref]$nullEnvTokens, [ref]$nullEnvErrors)
    foreach ($nullEnvSite in (Get-NullEnvRestoreSites $nullEnvAst)) {
        if ($nullEnvSite.Guarded) { $nullEnvGuarded++ }
        else { $nullEnvOffenders.Add($nullEnvScript.Substring($repoRoot.Length).TrimStart('\') + ':' + $nullEnvSite.Line) }
    }
}
Assert-True ($nullEnvGuarded -ge 10) (
    "lane 1129-tools: WITNESS the null-restore scan finds the tracked scripts' guarded environment restores (found $nullEnvGuarded, floor 10)")
Assert-True ($nullEnvOffenders.Count -eq 0) (
    'lane 1129-tools: no tracked script restores a saved environment value with SetEnvironmentVariable outside the null guard' +
    $(if ($nullEnvOffenders.Count) { ': ' + ($nullEnvOffenders -join ', ') } else { '' }))

# THE OFFLINE RUNNER'S WINDOWS POWERSHELL MODULE PATH (N-tools-offline-checks-under-51-01). Started as powershell.exe from a
# pwsh parent, tests/Invoke-OfflineScriptChecks.ps1 failed Test-InstallerPathSafety.ps1 on "Get-FileHash is not recognized"
# (pwsh's module folders first in the inherited PSModulePath). Asserted on the comment-stripped runner, by ORDER: under the
# Desktop edition the process path is set to the Windows PowerShell one before the first in-process installer check, and
# the Python children (one of which starts Windows PowerShell) get that path set before they start. WITNESS first.
$offline51Code = Remove-PsLineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'tests\Invoke-OfflineScriptChecks.ps1') -Raw)
$offline51Installers = $offline51Code.IndexOf("foreach (`$name in @('Test-InstallerMsiCallerSafety.ps1'", [StringComparison]::Ordinal)
$offline51Python = $offline51Code.IndexOf('Invoke-CheckedChild $label $PythonExecutable $arguments $check[2]', [StringComparison]::Ordinal)
Assert-True ($offline51Installers -gt 0 -and $offline51Python -gt 0 -and
             $offline51Code -cmatch '\$windowsModulePath = Get-WindowsPowerShellModulePath \$originalModulePath') (
    'lane 1129-tools: WITNESS the offline runner has its in-process installer checks, its Python child call and the Windows PowerShell module path')
$offline51Desktop = [regex]::Match($offline51Code, "if \(\`$PSVersionTable\.PSEdition -eq 'Desktop'\) \{\s*\`$env:PSModulePath = \`$windowsModulePath\s")
$offline51Child = $offline51Code.LastIndexOf('$env:PSModulePath = $windowsModulePath', $(if ($offline51Python -gt 0) { $offline51Python } else { 0 }), [StringComparison]::Ordinal)
$offline51Loop = $offline51Code.IndexOf('foreach ($check in $mutationPython)', [StringComparison]::Ordinal)
Assert-True ($offline51Desktop.Success -and $offline51Desktop.Index -lt $offline51Installers -and
             $offline51Child -gt $offline51Desktop.Index + $offline51Desktop.Length -and
             $offline51Child -lt $offline51Loop -and $offline51Loop -lt $offline51Python -and
             $offline51Code.IndexOf('finally { $env:PSModulePath = $runnerModulePath }', [StringComparison]::Ordinal) -gt $offline51Python) (
    "lane 1129-tools: the offline runner gives Windows PowerShell its own module path before its installer checks and its Python children (desktop at $($offline51Desktop.Index), installers at $offline51Installers, child at $offline51Child)")

# ---- lane 1129-studio ----
# N-studio-picker-owner-01: Studio's "Import skin folder" picker is a WinForms FolderBrowserDialog, and with no owner Studio
# stayed enabled behind it, so a second press opened a second picker. A modal picker cannot be shown headless, so the
# ARGUMENT is asserted: the one ShowDialog in ImportShimeji takes a DialogOwner built from `this`, and DialogOwner hands
# the dialog this window's handle. Non-vacuity first: the method was sliced out and holds exactly one ShowDialog call.
$s1129WindowCode = Remove-LineComments (Get-Content -Raw -LiteralPath (Join-Path $repoRoot 'modules\PetStudio\PetStudioWindow.cs'))
$s1129ImportFolder = Get-MethodBody $s1129WindowCode 'private async void ImportShimeji()' @("`n        private ", "`n        internal ")
Assert-True ($s1129ImportFolder.Length -gt 0 -and [regex]::Matches($s1129ImportFolder, 'ShowDialog\(').Count -eq 1 -and
            $s1129ImportFolder -cmatch 'if \(dlg\.ShowDialog\(new DialogOwner\(this\)\) != System\.Windows\.Forms\.DialogResult\.OK\) return;' -and
            $s1129WindowCode -cmatch 'internal DialogOwner\(Window window\) \{ _handle = new System\.Windows\.Interop\.WindowInteropHelper\(window\)\.Handle; \}' -and
            $s1129WindowCode -cmatch 'public IntPtr Handle \{ get \{ return _handle; \} \}') 'lane 1129-studio: the skin folder picker is owned by the Studio window that opened it (N-studio-picker-owner-01)'

# ---- lane bl/f ----
# The module self-test checks compiled references from the reader and its model. This source check inventories the
# files declaring that namespace, callers of the reader seam, and acting calls across all module sources and the probe.
$blfActs = '\b(InvokePattern|TogglePattern|SelectionItemPattern|ScrollPattern|ScrollItemPattern|ValuePattern|ExpandCollapsePattern|WindowPattern|TransformPattern|LegacyIAccessiblePattern)\b|\.SetFocus\(|\b(GetCurrentPattern|TryGetCurrentPattern|GetCachedPattern|TryGetCachedPattern)\(|\bAdd\w*EventHandler\(|\bSendInput\b|\bPostMessage\b|\bSendMessage\b|\bkeybd_event\b|\bmouse_event\b|\bSetForegroundWindow\b|\bSendKeys\b|\bSendWait\b'
$blfRemembrance = Join-Path $repoRoot 'modules\Remembrance'
$blfAudited = @('Captions\TeamsCaptionSource.cs', 'Captions\CaptionModel.cs', 'Captions\CaptionLog.cs', 'RemembranceModule.Captions.cs',
                '..\..\shared\MeetingApps\MeetingAppMicrophone.cs')
$blfSelfTestOnly = @('Captions\SyntheticCaptionsWindow.cs', 'Captions\CaptionSelfCheck.cs', 'Captions\CaptionModuleSelfCheck.cs',
                     'Captions\CaptionReaderDependencySelfCheck.cs')
$blfSources = [ordered]@{}
Get-ChildItem -LiteralPath $blfRemembrance -Recurse -Filter '*.cs' -File | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
    Sort-Object FullName | ForEach-Object {
        $blfSources[$_.FullName.Substring($blfRemembrance.Length + 1)] = Remove-LineComments (Get-Content -LiteralPath $_.FullName -Raw)
    }
$blfProjectDoc = New-Object System.Xml.XmlDocument
$blfProjectDoc.LoadXml((Get-Content -LiteralPath (Join-Path $blfRemembrance 'Remembrance.csproj') -Raw))
foreach ($blfLink in @($blfProjectDoc.SelectNodes('//*[local-name()="Compile"][@Include]'))) {
    $blfInclude = $blfLink.GetAttribute('Include')
    $blfSources[$blfInclude] = Remove-LineComments (Get-Content -LiteralPath (Join-Path $blfRemembrance $blfInclude) -Raw)
}
$blfReaderSide = @('Captions\TeamsCaptionSource.cs', 'Captions\CaptionModel.cs')
$blfAuditBoundary = {
    param($Sources, [string[]] $Audited, [string[]] $SelfTestOnly, [string[]] $ReaderSide)
    $readerNamespace = '(?m)^\s*namespace\s+DesktopAICompanion\.RemembranceModule\.CaptionReader\b'
    $namespaces = @($Sources.Keys | Where-Object { $Sources[$_] -cmatch $readerNamespace })
    $misplaced = @(foreach ($file in $namespaces) { if ($ReaderSide -notcontains $file) { $file } })
    $missing = @(foreach ($file in $ReaderSide) {
        if ($namespaces -notcontains $file -or [regex]::Matches($Sources[$file], '(?m)^\s*namespace\s+').Count -ne 1) { $file }
    })
    $callers = @($Sources.Keys | Where-Object { $ReaderSide -notcontains $_ -and $Sources[$_] -cmatch '\b(TeamsCaptionSource|ICaptionSource)\b' })
    $unlisted = @($callers | Where-Object { $Audited -notcontains $_ -and $SelfTestOnly -notcontains $_ })
    $acts = @(foreach ($file in $Sources.Keys) { foreach ($m in [regex]::Matches($Sources[$file], $blfActs)) { $file + ': ' + $m.Value } })
    return [pscustomobject]@{ Callers = $callers; Unlisted = @($unlisted + $misplaced + $missing | Sort-Object -Unique); Acts = $acts }
}
$blfFixture = [ordered]@{
    'Reader.cs' = "namespace DesktopAICompanion.RemembranceModule.CaptionReader { internal interface ICaptionSource {} }"
    'Caller.cs' = 'internal class Caller { ICaptionSource reader; void T(dynamic e) { e.SetFocus(); } }'
}
$blfFixtureRun = & $blfAuditBoundary $blfFixture @() @() @('Reader.cs')
$blfReal = & $blfAuditBoundary $blfSources $blfAudited $blfSelfTestOnly $blfReaderSide
$blfProbePath = Join-Path $repoRoot 'tools\remembrance\Describe-TeamsCaptions.ps1'
$blfProbe = Remove-PsLineComments (Get-Content -LiteralPath $blfProbePath -Raw)
Assert-True ((@($blfFixtureRun.Unlisted) -join ',') -ceq 'Caller.cs' -and
    (@($blfFixtureRun.Acts) -join ',') -ceq 'Caller.cs: .SetFocus(' -and
    'x.GetCachedPattern(p)' -cmatch $blfActs -and 'Automation.AddStructureChangedEventHandler(' -cmatch $blfActs -and
    $blfReal.Callers -contains 'RemembranceModule.Captions.cs' -and
    $blfSources.Contains('..\..\shared\MeetingApps\MeetingAppMicrophone.cs') -and
    @($blfSelfTestOnly | Where-Object { $blfSources.Contains($_) }).Count -eq $blfSelfTestOnly.Count -and
    $blfProbe -cmatch '\$Window\.GetUpdatedCache\(\$request\)') (
    'lane bl/f: WITNESS an unlisted caller is named and the source scan includes acting calls, linked sources and the probe')
Assert-True ($blfReal.Unlisted.Count -eq 0) (
    "lane bl/f: the caption reader's audited boundary contains its two source files and every caller of the reader seam" +
    $(if ($blfReal.Unlisted.Count) { ' -- not audited: ' + ($blfReal.Unlisted -join ', ') } else { '' }))
$blfProbeActs = @([regex]::Matches($blfProbe, $blfActs) | ForEach-Object { 'tools\remembrance\Describe-TeamsCaptions.ps1: ' + $_.Value })
$blfFound = @($blfReal.Acts) + $blfProbeActs
Assert-True ($blfFound.Count -eq 0) (
    'lane bl/f: the Teams caption reader only reads properties: no acting pattern, focus, event handler, input or window message in any of ' +
    $blfSources.Count + ' compiled Remembrance sources (self-test code included, linked sources included) or the probe' +
    $(if ($blfFound.Count) { ' -- found ' + ($blfFound -join '; ') } else { '' }))
# Run the probe's production cache traversal and output functions against invented data. No real window is opened.
$blfCacheDetail = ''
try {
    $blfCache = & (Join-Path $repoRoot 'tests\Test-CaptionsProbePrivacy.ps1') -ProbePath $blfProbePath
} catch {
    $blfCache = $false
    $blfCacheDetail = ' -- ' + $_.Exception.Message
}
Assert-True ($blfCache -is [bool] -and $blfCache -and
    [regex]::Matches($blfProbe, '\bNameProperty\b', 'IgnoreCase').Count -eq 2 -and
    [regex]::Matches($blfProbe, '\.\s*TreeScope\s*=', 'IgnoreCase').Count -eq 2 -and
    $blfProbe -notmatch '\.\s*Current\b(?!\s*\.\s*ProcessId\b)|\bGetCurrentPropertyValue\b|\.\s*Clone\s*\(|-bor\b') (
    'F-L03 P1: only the descendants request caches Name' + $blfCacheDetail)
$blfOutput = $null
$blfOutputDetail = ''
try {
    $blfOutput = & (Join-Path $repoRoot 'tests\Test-CaptionsProbeOutput.ps1') -ProbePath $blfProbePath
} catch { $blfOutputDetail = ' -- ' + $_.Exception.Message }
Assert-True ($null -ne $blfOutput) ('F-L03 R3 output fixture: the probe formatting checks could be evaluated' + $blfOutputDetail)
if ($null -ne $blfOutput) {
    Assert-True ($blfOutput.Screening -and $blfProbe -cmatch 'Id = \(Format-ProbeToken \$id\)') (
        'F-L03 P2: complete screened identifiers alone are displayed')
    Assert-True ($blfOutput.Classes -and $blfProbe -cmatch 'Class = \(Format-ProbeToken \$class -Class\)') (
        'F-L03 P3: each class token is screened in its original order')
    Assert-True ($blfOutput.Framework -and $blfProbe -cmatch 'Framework = \(Get-KnownFramework ') (
        'F-L03 framework: framework identifiers use ordinal matching')
    Assert-True $blfOutput.RawOptIn 'F-L03 opt-in: unscreened tokens require ShowTokens'
    Assert-True $blfOutput.RawSafe 'F-L03 local output: printable selectors stay literal and controls cannot create a line'
    Assert-True $blfOutput.RawMarked 'F-L03 marker: every unscreened row is marked for local reading'
    Assert-True $blfOutput.Lengths 'F-L03 lengths: only eligible nodes expose lengths in every output mode'
    $blfNotices = [regex]::Matches($blfProbe, '(?m)^Write-SharingNotice\r?$')
    $blfOutputCall = $blfProbe.IndexOf('Format-ProbeRows $second | ForEach-Object { Write-Host $_ }', [StringComparison]::Ordinal)
    Assert-True ($blfOutput.Notice -and $blfNotices.Count -eq 2 -and $blfNotices[0].Index -lt $blfOutputCall -and
        $blfNotices[1].Index -gt $blfOutputCall) (
        'F-L03 notices: warnings bracket console-only output and describe the sharing limits')
    Assert-True $blfOutput.NoFileWriters 'F-L03 R3 sinks: the probe has no file-writing command, writer type or file redirection'
}
$blfPolicyDetail = ''
try {
    $blfPolicy = & (Join-Path $repoRoot 'tests\Test-CaptionsProbeTranscription.ps1') -ProbePath $blfProbePath
} catch { $blfPolicy = $false; $blfPolicyDetail = ' -- ' + $_.Exception.Message }
Assert-True ($blfPolicy -is [bool] -and $blfPolicy) (
    'F-L03 policy: raw output respects shell edition and logging policy before discovery' + $blfPolicyDetail)
$blfPipelineDetail = ''
try {
    $blfPipeline = & (Join-Path $repoRoot 'tests\Test-CaptionsProbePrivacy.ps1') -ProbePath $blfProbePath -CheckOutput
} catch { $blfPipeline = $false; $blfPipelineDetail = ' -- ' + $_.Exception.Message }
Assert-True ($blfPipeline -is [bool] -and $blfPipeline) (
    'F-L03 R3 pipeline: invented Names stay private in every output mode' + $blfPipelineDetail)

# BOTH STOP PATHS FINISH THE CAPTIONS WITH THE TRIM, BEFORE THE AUDIO SAVE (lane bl/f). StopRecording freezes the captions
# session before it branches, and each branch writes the captions file, cut where the meeting-end trim cuts the audio
# (keepUntil), before recorder.Stop: a crash, a kill or an exit that does not wait out the mix must not lose the captions,
# a few milliseconds of text against a save that can take tens of seconds. The module self-test drives both paths through
# the module; the trim's argument and this order are what it cannot see, since its trims come from the meeting-end watch.
$blfModule = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'modules\Remembrance\RemembranceModule.cs') -Raw)
$blfStop = Get-MethodBody $blfModule 'private void StopRecording(bool shuttingDown, TimeSpan? keepUntil, string reason)'
$blfFreeze = $blfStop.IndexOf('CaptionSession captions = FreezeCaptions();', [StringComparison]::Ordinal)
$blfBranch = $blfStop.IndexOf('if (shuttingDown)', [StringComparison]::Ordinal)
$blfExitSave = 'string wav = recorder.Stop(keepUntil);'
$blfExitStop = $blfStop.IndexOf($blfExitSave, [StringComparison]::Ordinal)
$blfNormalStop = if ($blfExitStop -ge 0) { $blfStop.IndexOf('wav = recorder.Stop(keepUntil);', $blfExitStop + $blfExitSave.Length, [StringComparison]::Ordinal) } else { -1 }
$blfFinishes = @([regex]::Matches($blfStop, 'FinishCaptions\(([^)]*)\)'))
Assert-True ($blfStop.Length -gt 0 -and $blfBranch -gt 0 -and $blfExitStop -gt $blfBranch -and $blfNormalStop -gt $blfExitStop) (
    'lane bl/f: WITNESS StopRecording was located with its two audio saves')
Assert-True ($blfFreeze -ge 0 -and $blfFreeze -lt $blfBranch -and $blfFinishes.Count -eq 2 -and
    @($blfFinishes | Where-Object { $_.Groups[1].Value -cne 'captions, keepUntil' }).Count -eq 0 -and
    $blfFinishes[0].Index -gt $blfBranch -and $blfFinishes[0].Index -lt $blfExitStop -and
    $blfFinishes[1].Index -gt $blfExitStop -and $blfFinishes[1].Index -lt $blfNormalStop) (
    'lane bl/f: both stop paths finish the captions with the trim, before the audio save' +
    ' -- ' + $blfFinishes.Count + ' FinishCaptions call(s): ' + (@($blfFinishes | ForEach-Object { $_.Groups[1].Value }) -join '; '))

# ---- lane bl/c ----
# A catalog companion (N-shipped-shimeji-tick-01) under the proven-files removal rule (design "Proven-files removal rule
# for every catalog-installed companion", 4.3 H2, H3, H5, H7; marathon-1201's tick lane, round two). --catalog-selftest
# drives the rule itself on a scratch library; the pane is WPF and reaches the network, so its WIRING is pinned here.
# ORDER in FetchPetAsync: the file set chosen, every member checked and a refusal returning, the plan made, the questions
# asked through CatalogTickInstall.Ask (after the plan, so a yes names its files), then the one Execute. ABSENCE (H7): no
# question of its own and no write of its own (the classic file goes through Execute too); WITNESS: UninstallPet's question
# and the old classic write match those patterns. ORDER in UninstallPet (H2): KindOf before the first question, the catalog
# branch returning into UninstallCatalogPet, master's question, KindOf again with a return, and only then master's
# recursive delete. ABSENCE in UninstallCatalogPet and RemoveUnfinished (H3): no delete of their own, exactly one
# Uninstall( or Cancel( call, and no catalog in the cancel. ProvenSha never reads the pending operation (H5).
$blcFetch = Get-MethodBody $companionsPaneCodeHost 'private async Task FetchPetAsync(CatalogCompanion pet, Button trigger, bool isUpdate)' `
    @("`n        private ", "`n        internal ", "`n        public ")
$blcUninstall = Get-MethodBody $companionsPaneCodeHost 'private void UninstallPet(string id, string name)' `
    @("`n        private ", "`n        internal ", "`n        public ")
$blcCatalogUninstall = Get-MethodBody $companionsPaneCodeHost 'private void UninstallCatalogPet(string id, string name)' `
    @("`n        private ", "`n        internal ", "`n        public ")
$blcReload = Get-MethodBody $companionsPaneCodeHost 'private void Reload()' @("`n        private ", "`n        internal ", "`n        public ", "`n        //")
$blcUnfinished = Get-MethodBody $companionsPaneCodeHost 'private void RemoveUnfinished(string entryId, string token)' @("`n        private ", "`n        internal ", "`n        public ", "`n        //")
Assert-True ($blcFetch.Length -gt 0 -and $blcUninstall.Length -gt 0 -and $blcCatalogUninstall.Length -gt 0 -and $blcReload.Length -gt 0 -and
    $blcUnfinished.Length -gt 0) (
    'bl/c: FetchPetAsync, UninstallPet, UninstallCatalogPet, Reload and RemoveUnfinished were located')
$blcAt = { param($body, $text) $body.IndexOf($text, [StringComparison]::Ordinal) }
$blcReturnsBetween = { param($body, $from, $to) $from -ge 0 -and $to -gt $from -and $body.Substring($from, $to - $from) -cmatch '(?s)\{[^{}]*\breturn;\s*\}' }
$blcChoose = & $blcAt $blcFetch 'CatalogTickInstall.Choose(pet, CatalogTickInstall.RunningHostVersion)'
$blcCheck = & $blcAt $blcFetch 'CatalogTickInstall.CheckMembers(variant, memberBytes)'
$blcRefusal = & $blcAt $blcFetch 'if (refusal != null)'
$blcPlan = & $blcAt $blcFetch 'TickInstallPlan plan = replan();'
# The refusal's own return, looked for in the variant branch only: the classic branch's validation has a return of its
# own, which made the window from the refusal to the plan pass with the refusal's return gone (the mutant survived).
$blcClassicBranch = & $blcAt $blcFetch 'string xml = SecureDownload.DecodeUtf8(memberBytes[""]);'
$blcAsk = & $blcAt $blcFetch 'CatalogConsent consent = CatalogTickInstall.Ask(ref plan, replan, libraryRoot, display,'
$blcExecute = & $blcAt $blcFetch 'installed = CatalogTickInstall.Execute(plan, memberBytes, consent, libraryRoot, bundledRoot,'
$blcOrdered = $blcChoose -ge 0 -and $blcCheck -gt $blcChoose -and (& $blcReturnsBetween $blcFetch $blcRefusal $blcClassicBranch) -and
    $blcPlan -gt $blcClassicBranch -and $blcAsk -gt $blcPlan -and $blcExecute -gt $blcAsk
# Round four (Codex B's review of d489e9b7): Execute is given Ask's outcome, so a record Ask set aside is still reported
# when Execute stops.
$blcCarried = $blcExecute -ge 0 -and $blcFetch.Substring($blcExecute) -cmatch (
    '^installed = CatalogTickInstall\.Execute\(plan, memberBytes, consent, libraryRoot, bundledRoot,\s*new CatalogSeams \{ BeforeTypeRemoved = RemoveFromScreen \}, installed\);')
Assert-True ($blcOrdered -and $blcCarried) (
    "bl/c: the catalog download checks every member, plans, asks through Ask, and only then executes, with Ask's outcome " +
    "(choose $blcChoose, check $blcCheck, plan $blcPlan, ask $blcAsk, execute $blcExecute, carried $blcCarried)")
$blcQuestion = 'MessageBox\.Show\('
$blcPlainQuestion = 'if (!Ask("Uninstall companion")(plainQuestion)) return;'
$blcAskBody = Get-MethodBody $companionsPaneCodeHost 'private static Func<string, bool> Ask(string title)' @("`n        private ", "`n        internal ", "`n        public ")
$blcOwnWrite = 'WriteAllBytesAtomic\(|WriteStamp\(|File\.WriteAll'
$blcOldWrite = 'SecureDownload.WriteAllBytesAtomic(Path.Combine(directory, "animations.xml"), bytes);'
Assert-True ($blcFetch -cnotmatch $blcQuestion -and $blcFetch -cnotmatch $blcOwnWrite -and
    $blcUninstall.Contains($blcPlainQuestion) -and $blcAskBody -cmatch $blcQuestion -and
    $blcOldWrite -cmatch $blcOwnWrite) (
    "bl/c: the catalog download asks no question of its own before the plan exists, and writes nothing itself (WITNESS: UninstallPet's question and the old classic write match)")
$blcKind = 'CatalogEntryKind initial = CatalogTickInstall.KindOfRemovalEntry(id, library, out string refusal);'
$blcInitialGate = & $blcAt $blcUninstall 'if (initial.Kind != CatalogKind.NotCatalog)'
$blcKind1 = & $blcAt $blcUninstall $blcKind
$blcBranch = & $blcAt $blcUninstall 'UninstallCatalogPet(id, name);'
$blcShow = & $blcAt $blcUninstall $blcPlainQuestion
$blcRecheck = [regex]::Match($blcUninstall, 'if \(CatalogTickInstall\.KindOfRemovalEntry\(id, library, out refusal\)\?\.Kind != CatalogKind\.NotCatalog\)\s*\{[^{}]*\breturn;\s*\}')
$blcDelete = & $blcAt $blcUninstall 'CompanionManagerBridge.DeletePlainFolder(id, library, RemoveFromScreen, confirmed.Identity);'
$blcBranchReturns = $blcBranch -ge 0 -and $blcShow -gt $blcBranch -and $blcUninstall.Substring($blcBranch, $blcShow - $blcBranch) -cmatch '(?s)^UninstallCatalogPet\(id, name\);\s*return;'
Assert-True ($blcKind1 -ge 0 -and $blcInitialGate -gt $blcKind1 -and $blcBranch -gt $blcInitialGate -and $blcBranchReturns -and
    $blcRecheck.Success -and $blcRecheck.Index -gt $blcShow -and $blcDelete -ge $blcRecheck.Index + $blcRecheck.Length) (
    "bl/c: uninstalling asks KindOf first and sends a catalog install to UninstallCatalogPet, and master's recursive delete runs only after KindOf again " +
    "(kind $blcKind1, branch $blcBranch, question $blcShow, recheck found $($blcRecheck.Success), delete $blcDelete)")
$blcCapture = & $blcAt $blcUninstall 'CatalogFolderOpen opened = CatalogFiles.OpenFolder(library, id, CatalogFolderAccess.ConfirmRemoval);'
$blcHeld = & $blcAt $blcUninstall 'using (CatalogFolder confirmed = opened.Folder)'
$blcFirstAsk = [regex]::Match($blcUninstall, '\bAsk\s*\(\s*"Uninstall companion"\s*\)\s*\(')
Assert-True ($blcCapture -ge 0 -and $blcHeld -gt $blcCapture -and $blcFirstAsk.Success -and
    $blcFirstAsk.Index -gt $blcHeld -and $blcDelete -gt $blcFirstAsk.Index) (
    'pane-fu: plain uninstall holds the confirmed folder before the first question and passes its identity to deletion')
$blcOwnDelete = 'Directory\.Delete\(|File\.Delete\('
$blcHostCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Plugins\CompanionHost.cs') -Raw)
$blcDeletePlain = Get-MethodBody $blcHostCode 'internal static string DeletePlainFolder(string typeId, string libraryRoot, Action<string> beforeDelete, string confirmedIdentity = null)' @("`n        public ", "`n        private ", "`n        internal ", "`n        ///")
Assert-True ($blcCatalogUninstall -cnotmatch $blcOwnDelete -and ([regex]::Matches($blcCatalogUninstall, 'CatalogTickInstall\.Uninstall\(')).Count -eq 1 -and
    $blcUnfinished -cnotmatch $blcOwnDelete -and ([regex]::Matches($blcUnfinished, 'CatalogTickInstall\.Cancel\(')).Count -eq 1 -and
    $blcUnfinished -cnotmatch '_lastCatalog|RemoteCatalogClient' -and
    $blcReload -cmatch 'CatalogTickInstall\.UnfinishedInstalls\(AppPaths\.LibraryPetsDirectory\)' -and
    $blcDeletePlain -cmatch $blcOwnDelete -and $blcFetch -cmatch 'RemoteCatalogClient') (
    "bl/c: a catalog uninstall and an unfinished-download removal make one call each and delete nothing themselves, the removal without the catalog, and unfinished entries are listed (WITNESS: master's uninstall deletes, the download reads the catalog)")
$blcInstallCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\CatalogTickInstall.cs') -Raw)
$blcRemovalEntry = Get-MethodBody $blcInstallCode 'internal static CatalogEntryKind KindOfRemovalEntry(string id, string libraryRoot, CatalogFolderAccess access,'
$blcFindOwner = & $blcAt $blcRemovalEntry 'owner = OtherRemovalRecord(id, root, out refusal);'
$blcOwnerBranch = [regex]::Match($blcRemovalEntry, '(?ms)^[ \t]*if \(owner != null\)\s*\{.*?^[ \t]*\}')
$blcOwnerBody = $blcOwnerBranch.Value
$blcPersonal = & $blcAt $blcRemovalEntry 'return new CatalogEntryKind { Kind = CatalogKind.NotCatalog, Entry = id };'
$blcPaneRefusal = [regex]::Match($blcUninstall, 'if \(refusal != null\)\s*\{[^{}]*\breturn;\s*\}')
# The WHOLE owner branch (DELTA2-REVIEW G1, guard-rows lane): only an absent entry (`entry == null`) returns Member, and
# the owner refusal comes straight after it. Pinning only the branch's end let `if (true)` in front of the Member return
# pass while the refusal sat there unreachable, every owned link then classifying as its owner's Member.
Assert-True ($blcFindOwner -ge 0 -and $blcOwnerBranch.Success -and $blcOwnerBranch.Index -gt $blcFindOwner -and
    $blcOwnerBody -cmatch ('^[ \t]*if \(owner != null\)\s*\{\s*' +
        'if \(entry == null\) return new CatalogEntryKind \{ Kind = CatalogKind\.Member, Entry = owner \};\s*' +
        'refusal\s*=\s*[^;]*\bowner\b[^;]*;\s*return null;\s*\}$') -and
    $blcPersonal -ge $blcOwnerBranch.Index + $blcOwnerBranch.Length -and
    $blcKind1 -ge 0 -and $blcPaneRefusal.Success -and $blcPaneRefusal.Index -gt $blcKind1 -and $blcCapture -gt $blcPaneRefusal.Index) (
    'pane-fu: a sibling owner returns a refusal before personal classification and the pane stops before confirmation; ' +
    'only an absent entry returns Member first')

$blcInspected = & $blcAt $blcDeletePlain 'out string inspectionFailure, out string classifiedIdentity);'
$blcCurrent = & $blcAt $blcDeletePlain 'CatalogFiles.OpenFolder(libraryRoot, typeId, CatalogFolderAccess.Remove);'
$blcIdentityGuard = [regex]::Match($blcDeletePlain, 'if \(!string\.Equals\(classifiedIdentity, current\.Identity, StringComparison\.Ordinal\)\)\s*return "[^"]*";')
$blcAdmitted = & $blcAt $blcDeletePlain 'beforeDelete?.Invoke(typeId);'
$blcRemoveTree = & $blcAt $blcDeletePlain 'DeleteConfirmedTree(current);'
Assert-True ($blcInspected -ge 0 -and $blcCurrent -gt $blcInspected -and $blcIdentityGuard.Success -and
    $blcIdentityGuard.Index -gt $blcCurrent -and $blcAdmitted -ge $blcIdentityGuard.Index + $blcIdentityGuard.Length -and
    $blcRemoveTree -ge $blcIdentityGuard.Index + $blcIdentityGuard.Length) (
    'pane-fu: a different inspected identity returns before the screen callback and folder deletion')

$blcFileCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\CatalogFiles.cs') -Raw)
$blcHeldFolder = Get-MethodBody $blcFileCode 'private static CatalogFolderOpen CheckHeld('
$blcReadTag = & $blcAt $blcHeldFolder 'GetFileInformationByHandleEx(handle, FileAttributeTagInfoClass, out FileAttributeTagInfo tag,'
$blcTagGuard = [regex]::Match($blcHeldFolder, 'if \(tag\.Tag != MountPointTag && tag\.Tag != SymbolicLinkTag\)\s*\{\s*handle\.Dispose\(\);\s*return new CatalogFolderOpen \{ Result = CatalogActResult\.Unsafe,[^{}]*\};\s*\}')
$blcAdmitFolder = & $blcAt $blcHeldFolder 'Folder = new CatalogFolder(path, final, handle, ownedParent, IdentityOf(information), directoryLink)'
Assert-True ($blcReadTag -ge 0 -and $blcTagGuard.Success -and $blcTagGuard.Index -gt $blcReadTag -and
    $blcAdmitFolder -ge $blcTagGuard.Index + $blcTagGuard.Length) (
    'pane-fu: a reparse tag other than a junction or symbolic link returns Unsafe before admitting the folder')

# DELTA2-REVIEW G2 (guard-rows lane): two production self-test hooks sit directly in front of the compared values above.
# Each may only turn an admission into a refusal, so each is pinned by its GATE and its place, not by its presence. The
# identity hook is read once, consulted only when the classified and current ids already agree, writes the only
# assignment to classifiedIdentity, and the classified guard comes straight after it. The tag hook rewrites the tag only
# at its exact path, only after the tag query succeeded (its failure block returns first), to a fixed unsupported tag,
# with the allow-list straight after it.
$blcConfirmedGuard = & $blcAt $blcDeletePlain 'if (!string.Equals(confirmedIdentity, current.Identity, StringComparison.Ordinal))'
$blcIdentityHook = [regex]::Match($blcDeletePlain, ('var alternateIdentity = AlternateInspectedIdentityForSelfTest;\s*' +
    'if \(alternateIdentity != null && string\.Equals\(classifiedIdentity, current\.Identity, StringComparison\.Ordinal\)\)\s*' +
    'classifiedIdentity = alternateIdentity\(typeId, classifiedIdentity\) \?\? classifiedIdentity;\s*' +
    'if \(!string\.Equals\(classifiedIdentity, current\.Identity, StringComparison\.Ordinal\)\)'))
$blcIdentityHookReads = ([regex]::Matches($blcDeletePlain, '\bAlternateInspectedIdentityForSelfTest\b')).Count
$blcIdentityWrites = ([regex]::Matches($blcDeletePlain, '\bclassifiedIdentity\s*(?:\?\?)?=(?!=)|\b(?:ref|out)\s+classifiedIdentity\b')).Count
Assert-True ($blcCurrent -ge 0 -and $blcConfirmedGuard -gt $blcCurrent -and $blcIdentityHook.Success -and
    $blcIdentityHook.Index -gt $blcConfirmedGuard -and $blcIdentityHookReads -eq 1 -and $blcIdentityWrites -eq 1 -and
    $blcIdentityGuard.Success -and $blcIdentityGuard.Index -gt $blcIdentityHook.Index -and
    $blcIdentityHook.Index + $blcIdentityHook.Length -gt $blcIdentityGuard.Index) (
    'pane-fu: the inspected-identity self-test hook is read once, only when the classified and current ids agree, and the classified guard follows it ' +
    "(remove open $blcCurrent, confirmed guard $blcConfirmedGuard, hook found $($blcIdentityHook.Success), reads $blcIdentityHookReads, writes $blcIdentityWrites)")
$blcTagHook = [regex]::Match($blcHeldFolder, ('if \(!GetFileInformationByHandleEx\(handle, FileAttributeTagInfoClass, out FileAttributeTagInfo tag,\s*' +
    '\(uint\)Marshal\.SizeOf<FileAttributeTagInfo>\(\)\)\)\s*' +
    '\{\s*int error = Marshal\.GetLastWin32Error\(\);\s*handle\.Dispose\(\);\s*' +
    'return new CatalogFolderOpen \{ Result = CatalogActResult\.Unreadable, Reason = Win32Message\(error\) \};\s*\}\s*' +
    'if \(string\.Equals\(path, UnsupportedRemovalTagPathForSelfTest, StringComparison\.Ordinal\)\)\s*' +
    'tag\.Tag = 0x8000FFFFu;\s*' +
    'if \(tag\.Tag != MountPointTag && tag\.Tag != SymbolicLinkTag\)'))
$blcTagHookReads = ([regex]::Matches($blcHeldFolder, '\bUnsupportedRemovalTagPathForSelfTest\b')).Count
$blcTagWrites = ([regex]::Matches($blcHeldFolder, '\btag\.Tag\s*(?:[|&^+\-]|<<|>>|\?\?)?=(?!=)|\b(?:ref|out)\s+tag\b')).Count
Assert-True ($blcReadTag -ge 0 -and $blcTagHook.Success -and $blcReadTag -gt $blcTagHook.Index -and
    $blcReadTag -lt $blcTagHook.Index + $blcTagHook.Length -and $blcTagHookReads -eq 1 -and $blcTagWrites -eq 1 -and
    $blcTagGuard.Success -and $blcTagGuard.Index -gt $blcTagHook.Index -and
    $blcTagHook.Index + $blcTagHook.Length -gt $blcTagGuard.Index) (
    'pane-fu: the unsupported-tag self-test hook rewrites the tag only at its exact path, after a successful tag query and before the allow-list ' +
    "(tag query $blcReadTag, hook found $($blcTagHook.Success) at $($blcTagHook.Index), reads $blcTagHookReads, writes $blcTagWrites)")
# Where the two hooks may be SET: only the WPF options self-test's own files, src/dotNet/WpfOptionsSelfTest*.cs, which
# restore them in a finally. Every tracked or untracked .cs outside bin and obj is read with its line comments removed. An
# assignment, a compound assignment, an initialiser, an expression body or a ref/out argument elsewhere fails, and at least
# one assignment must be found inside the allowed files, so a scan that saw nothing cannot pass.
$blcHookFiles = @($redirectScanFiles | Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' })
$blcHookAllowed = '^src\\dotNet\\WpfOptionsSelfTest[^\\]*\.cs$'
$blcHookSites = @{}
foreach ($blcHookName in @('AlternateInspectedIdentityForSelfTest', 'UnsupportedRemovalTagPathForSelfTest')) {
    $blcHookSites[$blcHookName] = @{ Allowed = 0; Outside = @() }
}
foreach ($blcHookFile in $blcHookFiles) {
    $blcHookText = [IO.File]::ReadAllText($blcHookFile.FullName)
    if (-not ($blcHookText.Contains('AlternateInspectedIdentityForSelfTest') -or $blcHookText.Contains('UnsupportedRemovalTagPathForSelfTest'))) { continue }
    $blcHookCode = Remove-LineComments $blcHookText
    $blcHookRelative = $blcHookFile.FullName.Substring($repoRoot.Length + 1)
    foreach ($blcHookName in @($blcHookSites.Keys)) {
        $blcHookSetCount = ([regex]::Matches($blcHookCode,
            ('\b' + $blcHookName + '\s*(?:[+\-]|\?\?)?=(?!=)|\b(?:ref|out)\s+(?:[\w.]+\.)?' + $blcHookName + '\b'))).Count
        if ($blcHookSetCount -eq 0) { continue }
        if ($blcHookRelative -match $blcHookAllowed) { $blcHookSites[$blcHookName].Allowed += $blcHookSetCount }
        else { $blcHookSites[$blcHookName].Outside += "$blcHookRelative x$blcHookSetCount" }
    }
}
$blcIdentitySites = $blcHookSites['AlternateInspectedIdentityForSelfTest']
Assert-True ($blcHookFiles.Count -gt 50 -and $blcIdentitySites.Allowed -gt 0 -and $blcIdentitySites.Outside.Count -eq 0) (
    'pane-fu: AlternateInspectedIdentityForSelfTest is set only in src/dotNet/WpfOptionsSelfTest*.cs ' +
    "(files read $($blcHookFiles.Count), sets there $($blcIdentitySites.Allowed), elsewhere: $($blcIdentitySites.Outside -join '; '))")
$blcTagSites = $blcHookSites['UnsupportedRemovalTagPathForSelfTest']
Assert-True ($blcHookFiles.Count -gt 50 -and $blcTagSites.Allowed -gt 0 -and $blcTagSites.Outside.Count -eq 0) (
    'pane-fu: UnsupportedRemovalTagPathForSelfTest is set only in src/dotNet/WpfOptionsSelfTest*.cs ' +
    "(files read $($blcHookFiles.Count), sets there $($blcTagSites.Allowed), elsewhere: $($blcTagSites.Outside -join '; '))")

$blcProven = Get-MethodBody $blcInstallCode 'internal static string ProvenSha(CatalogInstallRecord record, string file)' @("`n        private ", "`n        internal ", "`n        public ")
$blcNamed = Get-MethodBody $blcInstallCode 'public List<string> NamedIds()' @("`n        public ", "`n        private ", "`n        internal ")
Assert-True ($blcProven.Length -gt 0 -and $blcProven -cnotmatch 'Pending' -and $blcNamed -cmatch 'Pending') (
    'bl/c: ownership is only the written rows: ProvenSha never reads the pending operation (WITNESS: NamedIds does)')
# H6 (design 2.5, Codex B's round-two review): the module API's UninstallType and the pane's plain-folder uninstall delete a
# folder only through DeletePlainFolder, which takes the library's lease, classifies the folder again under it, returns on
# a catalog install, and only then deletes. ORDER in DeletePlainFolder: the lease, busy returning, the refusal, its return,
# the delete. ABSENCE: UninstallType deletes nothing itself and returns on the refusal.
$blcUninstallType = Get-MethodBody $blcHostCode 'public bool UninstallType(string typeId, out string error)' @("`n        public ", "`n        private ", "`n        internal ")
$blcDpLease = & $blcAt $blcDeletePlain 'IDisposable lease = CatalogTickInstall.AcquireLease(libraryRoot);'
$blcDpBusy = & $blcAt $blcDeletePlain 'if (lease == null) return CatalogTickInstall.BusyText;'
$blcDpRefuse = & $blcAt $blcDeletePlain 'string refusal = CatalogRefusal(typeId, libraryRoot);'
$blcDpReturn = & $blcAt $blcDeletePlain 'if (refusal != null) return refusal;'
$blcDpDelete = & $blcAt $blcDeletePlain 'Directory.Delete(directory, true);'
$blcRefuse = & $blcAt $blcUninstallType 'string refusal = DeletePlainFolder(typeId, AppPaths.LibraryPetsDirectory);'
$blcRefuseReturn = & $blcAt $blcUninstallType 'if (refusal != null) { error = refusal; return false; }'
Assert-True ($blcDpLease -ge 0 -and $blcDpBusy -gt $blcDpLease -and $blcDpRefuse -gt $blcDpBusy -and $blcDpReturn -gt $blcDpRefuse -and
    $blcDpDelete -gt $blcDpReturn -and $blcRefuse -ge 0 -and $blcRefuseReturn -gt $blcRefuse -and $blcUninstallType -cnotmatch 'Directory\.Delete\(') (
    "bl/c: the module API's UninstallType refuses a catalog install before its recursive delete, which is DeletePlainFolder's, under the library's lease (lease $blcDpLease, busy $blcDpBusy, refusal $blcDpRefuse, return $blcDpReturn, delete $blcDpDelete)")

# ---- lane bl/c r4 ----
# H4 (N-shipped-shimeji-tick-01, design 4.3, amendment A3): the catalog install looks at a file only by OPENING it and
# removes or renames one only through the handle that proved its bytes (src\dotNet\CatalogFiles.cs). Neither
# CatalogTickInstall.cs nor CatalogFiles.cs may ask whether a path exists (File.Exists answers false for a folder, a
# locked path and a denied one alike, and its answer is stale by the time it is used), delete a file by its path, or
# delete a folder recursively. On comment-stripped sources. --catalog-selftest drives the primitives themselves (labels
# "catalog install:"). WITNESS first: the recursive pattern matches CompanionHost.UninstallType, master's recursive
# delete, and the other two match the line bl/c's record deletion used.
$blc4Exists = '\bFile\.Exists\('
$blc4Delete = '\bFile\.Delete\('
$blc4Recursive = 'Directory\.Delete\([^;]*,\s*(?:recursive:\s*)?true\s*\)'
$blc4HostCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Plugins\CompanionHost.cs') -Raw)
# Re-pointed in marathon-1201's tick round three: UninstallType's recursive delete is now DeletePlainFolder's.
$blc4Uninstall = Get-MethodBody $blc4HostCode 'internal static string DeletePlainFolder(string typeId, string libraryRoot, Action<string> beforeDelete, string confirmedIdentity = null)' @("`n        public ", "`n        private ", "`n        internal ", "`n        ///")
$blc4OldLine = 'if (File.Exists(path)) File.Delete(path);'
Assert-True ($blc4Uninstall.Length -gt 0 -and $blc4Uninstall -cmatch $blc4Recursive -and
             $blc4OldLine -cmatch $blc4Exists -and $blc4OldLine -cmatch $blc4Delete) (
    'lane bl/c r4: WITNESS the recursive-delete pattern matches CompanionHost.UninstallType, and the other two the old record deletion')
$blc4Faults = @()
foreach ($blc4Name in @('CatalogTickInstall.cs', 'CatalogFiles.cs')) {
    $blc4Path = Join-Path $repoRoot ('src\dotNet\' + $blc4Name)
    if (-not (Test-Path -LiteralPath $blc4Path)) { $blc4Faults += "$blc4Name is missing"; continue }
    $blc4Code = Remove-LineComments (Get-Content -LiteralPath $blc4Path -Raw)
    foreach ($blc4Pattern in @($blc4Exists, $blc4Delete, $blc4Recursive)) {
        foreach ($blc4Match in [regex]::Matches($blc4Code, $blc4Pattern)) { $blc4Faults += "${blc4Name}: $($blc4Match.Value)" }
    }
}
Assert-True ($blc4Faults.Count -eq 0) (
    'lane bl/c r4: the catalog install looks at a file only by opening it: no File.Exists(, File.Delete( or recursive Directory.Delete( in CatalogTickInstall.cs or CatalogFiles.cs' +
    $(if ($blc4Faults.Count) { ' -- ' + ($blc4Faults -join '; ') } else { '' }))

# F-A31 (lane pfshim, marathon-1201 phase F audit): the parity trace writer forgets every companion a checkpoint did not
# step (ParityMotion; CoreTests grades the forgetting with a 2,000-descendant churn). What CoreTests cannot see is the
# writer's own call, and the window self-test that drives the writer is not run on agent lanes, so its CONDITION and ORDER
# are asserted here: States steps every member through _motion in both branches (trace-off keeping velocities, traced not)
# and only then ends the checkpoint, once, at the method's own depth, outside both branches. Inside one branch the other
# mode's memory grows again; before a step it forgets a companion still in the run.
$pfsRun = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Shimeji\ParityRun.cs') -Raw)
$pfsStates = Get-MethodBody $pfsRun 'public void States(TickWorld world)' @("`n        /// ", "`n        public ", "`n        private ")
$pfsSteps = @([regex]::Matches($pfsStates, '_motion\.Step\(m\.Sid, m\.Anchor, (true|false)\)'))
$pfsEnds = @([regex]::Matches($pfsStates, '_motion\.EndCheckpoint\(\);'))
$pfsDepth = -1
if ($pfsEnds.Count -eq 1) {
    $pfsBefore = $pfsStates.Substring(0, $pfsEnds[0].Index)
    $pfsDepth = ([regex]::Matches($pfsBefore, '\{')).Count - ([regex]::Matches($pfsBefore, '\}')).Count
}
Assert-True ($pfsStates.Length -gt 0 -and $pfsSteps.Count -eq 4 -and
    (@($pfsSteps | ForEach-Object { $_.Groups[1].Value }) -join ',') -ceq 'true,true,false,false' -and
    $pfsEnds.Count -eq 1 -and $pfsEnds[0].Index -gt $pfsSteps[3].Index -and $pfsDepth -eq 1 -and
    $pfsRun -cmatch 'State\(m, true, _motion\.Final\(m\.Sid\)\)') (
    'lane pfshim: F-A31 the trace writer ends each checkpoint of its motion memory once, after every step of both modes, outside both branches' +
    ' -- ' + $pfsSteps.Count + ' step(s), ' + $pfsEnds.Count + ' end(s) at depth ' + $pfsDepth)

# N-parity-trace-transient-nonfinite-01 (lane conv-1208): a traced checkpoint's state line refuses a stored numeric
# variable that is not finite (Vars -> JsonLine.Number), so a value non-finite at a middle checkpoint and finite by the end
# failed only the traced run. The trace-off branch now checks the same variables with no line formed. The window
# self-test that drives both modes (ShimejiWindowSelfTest.Parity.cs: three "transient" labels and a pending-companion
# witness) is not run on agent lanes, so REACHABILITY, ORDER and CONDITION are asserted here. Reachable and ordered: States
# opens with the trace-off branch, and that branch's whole body is the Mascots loop and then the Pending loop, each stepping
# the companion and THEN calling RequireFiniteVars(m), with only whitespace between them and nothing after them before
# the else. So no return, throw or other statement can stand before either check (round 2: a loop placed after an early
# return passed the first form; round 3, Codex H: two independent loop searches passed the loops swapped, and a return
# between two intact loops that fires only when both lists hold someone). RequireFiniteVars's body is exactly its loop.
# Condition: the loop reads every stored value, skips only points and Java objects, and hands each Number to
# JsonLine.RequireFinite. The detail lists the loops in the order the source holds them, for the reader.
$c12Loop = 'foreach \(TickMascot m in world\.{0}\)\s*\{{\s*_motion\.Step\(m\.Sid, m\.Anchor, true\);\s*RequireFiniteVars\(m\);\s*\}}'
$c12Branch = $pfsStates -cmatch ('^public void States\(TickWorld world\)\s*\{\s*if \(_traceOff\)\s*\{\s*' +
    ($c12Loop -f 'Mascots') + '\s*' + ($c12Loop -f 'Pending') + '\s*\}\s*else\s*\{')
$c12TraceOff = ''
$c12If = $pfsStates.IndexOf('if (_traceOff)')
$c12Else = if ($c12If -ge 0) { $pfsStates.IndexOf("`n            else", $c12If) } else { -1 }
if ($c12If -ge 0 -and $c12Else -gt $c12If) { $c12TraceOff = $pfsStates.Substring($c12If, $c12Else - $c12If) }
$c12Found = @('Mascots', 'Pending' | ForEach-Object {
    $c12Hit = [regex]::Match($c12TraceOff, ($c12Loop -f $_))
    if ($c12Hit.Success) { [pscustomobject]@{ Name = $_; At = $c12Hit.Index } } } | Sort-Object At | ForEach-Object { $_.Name })
$c12Check = Get-MethodBody $pfsRun 'private static void RequireFiniteVars(TickMascot m)' @("`n        public ", "`n        private ", "`n        internal ")
$c12Whole = $c12Check -cmatch ('^private static void RequireFiniteVars\(TickMascot m\)\s*\{\s*' +
    'foreach \(ScriptValue v in m\.Variables\.Values\)\s*\{\s*if \(v\.Kind == ScriptValueKind\.Point \|\| v\.IsJavaObject\) continue;\s*' +
    'if \(v\.Kind == ScriptValueKind\.Number\) JsonLine\.RequireFinite\(v\.Number\);\s*\}\s*\}\s*$')
Assert-True ($c12Branch -and $c12Whole) (
    'lane conv-1208: N-parity-trace-transient-nonfinite-01 a trace-off checkpoint checks every stored numeric variable after it steps each companion, Mascots then Pending' +
    ' -- States opens with a trace-off branch that is exactly the two loops in order: ' + $c12Branch +
    '; loops found in the branch, in source order: ' + $(if ($c12Found.Count) { $c12Found -join ',' } else { 'none' }) +
    '; check body is exactly its loop: ' + $c12Whole + ' (' + $(if ($c12Check.Length) { 'found' } else { 'missing' }) + ')')

# F-A30 (lane pfshim, marathon-1201 phase F audit): a closed or retired preview's record (TickRetiredPreviews, graded in
# CoreTests) goes only when the registry holds no entry of it, and the registry says so only AFTER the entry's pair is
# disposed, so a released record can never meet an entry a birth could still open a window for (OpenBornTickPet refuses
# an entry whose Animations are null before it asks MayOpenWindow). The window self-test that drives the previews is not
# run on agent lanes, so the ORDER in DisposePair and the app's wiring of both hooks are asserted here.
$pfsRegistry = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\CompanionTypeRegistry.cs') -Raw)
$pfsDispose = Get-MethodBody $pfsRegistry 'private void DisposePair(Entry entry)' @("`n        }`n")
$pfsAnimNull = $pfsDispose.IndexOf('entry.Animations = null;', [StringComparison]::Ordinal)
$pfsXmlNull = $pfsDispose.IndexOf('entry.Xml = null;', [StringComparison]::Ordinal)
$pfsTold = $pfsDispose.IndexOf('EntryDisposed(entry);', [StringComparison]::Ordinal)
$pfsStart = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\StartUp.cs') -Raw)
$pfsCtor = Get-MethodBody $pfsStart 'public StartUp(ProcessIcon processIcon)' @("`n        }`n")
$pfsWire = Get-MethodBody $pfsStart 'internal static void WirePreviewRecords(' @("`n        }`n")
Assert-True ($pfsAnimNull -gt 0 -and $pfsXmlNull -gt 0 -and $pfsTold -gt $pfsAnimNull -and $pfsTold -gt $pfsXmlNull -and
    $pfsCtor -cmatch 'WirePreviewRecords\(registry, previewPacks, tickEntries\);' -and
    $pfsWire -cmatch 'previews\.LiveEntryIds = delegate \{ return registry\.Ids; \};' -and
    $pfsWire -cmatch 'ForgetTickEntries\(entries, gone\);' -and $pfsWire -cmatch 'previews\.EntryDisposed\(gone\);') (
    'lane pfshim: F-A30 the registry reports a disposed entry only after its pair is disposed, and the app wires both preview-record hooks' +
    ' -- Animations null at ' + $pfsAnimNull + ', Xml null at ' + $pfsXmlNull + ', told at ' + $pfsTold)

# F-A27 (lane pfshim, marathon-1201 phase F audit): the Pets pane's first test of a companion document reads the header's
# clock as XML (TickSettingRows.DeclaresTickClock, graded in CoreTests over every spelling the validator accepts), not a
# raw-text pattern, which hid every switch of a tick companion spelling its clock with CDATA, a character reference or a
# space in the tag. The window self-test that drives the pane rows is not run on agent lanes, so the call is asserted here:
# it is ForPetXml's FIRST test, before the parse, and no text pattern for the clock is left in the file.
$pfsSettingsHost = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Shimeji\TickSettingsHost.cs') -Raw)
$pfsRows = Get-MethodBody $pfsSettingsHost 'public static List<TickSettingRow> ForPetXml(string xml)' @("`n        }`n")
$pfsClock = $pfsRows.IndexOf('if (!TickSettingRows.DeclaresTickClock(xml)) return new List<TickSettingRow>();', [StringComparison]::Ordinal)
$pfsParse = $pfsRows.IndexOf('CompanionXmlValidator.TryParse(', [StringComparison]::Ordinal)
$pfsFirstIf = $pfsRows.IndexOf('if (', [StringComparison]::Ordinal)
Assert-True ($pfsRows.Length -gt 0 -and $pfsClock -gt 0 -and $pfsClock -eq $pfsFirstIf -and $pfsParse -gt $pfsClock -and
    $pfsSettingsHost -cnotmatch '<clock>') (
    'lane pfshim: F-A27 the Pets pane reads the clock as XML first, before the parse, with no text pattern for it' +
    ' -- clock test at ' + $pfsClock + ', first if at ' + $pfsFirstIf + ', parse at ' + $pfsParse)

# F-C23. Window construction can fail locally. Both modal loops dispatch the UI thread's callbacks
# and must let unexpected exceptions propagate to LastChance while relinquishing their tracked window.
$modalSource = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\Portable\Wpf\OptionsShell.cs') -Raw)
foreach ($dialog in @(
    @{ Signature = 'public static void Open(string initialPaneTitle)'; Window = 'OptionsWindow'; Slot = '_openWindow' }
    @{ Signature = 'public static void OpenAbout(string author, string title, string version, string info)'; Window = 'AboutWindow'; Slot = '_openAbout' }
)) {
    $body = Get-MethodBody $modalSource $dialog.Signature @("`n        }`n")
    $construction = [regex]::Match($body, ('(?s)\btry\s*\{\s*window\s*=\s*new\s+' + $dialog.Window +
        '\s*\([^;]*\);\s*\}\s*catch\s*\(Exception ex\)\s*\{[^{}]*\breturn;\s*\}'))
    $track = $body.IndexOf($dialog.Slot + ' = window;', [StringComparison]::Ordinal)
    $show = $body.IndexOf('window.ShowDialog();', [StringComparison]::Ordinal)
    $release = [regex]::Match($body, ('\bfinally\s*\{\s*if\s*\(ReferenceEquals\(' + $dialog.Slot +
        ',\s*window\)\)\s*' + $dialog.Slot + '\s*=\s*null;\s*\}'))
    Assert-True ($construction.Success -and $construction.Index + $construction.Length -le $track -and
        $track -lt $show -and $release.Success -and $show -lt $release.Index -and
        [regex]::Matches($body.Substring($construction.Index), '\bcatch\s*(?:\(|\{)').Count -eq 1) (
        'w2-hostrt-a: ' + $dialog.Window + ' catches construction failures and releases modal ownership without swallowing dispatch exceptions')
}

# Host runtime R2. Inspect the bodies reached by the tray events. The notification setup and
# restart timer registration return before the corresponding UI callbacks run.
$rtSrc = (Join-Path $repoRoot 'src') + [IO.Path]::DirectorySeparatorChar
$rtOpenCounts = @{}
$rtOpenSources = @{}
foreach ($file in $redirectScanFiles) {
    if (!$file.FullName.StartsWith($rtSrc, [StringComparison]::OrdinalIgnoreCase) -or
        $file.Name -like '*SelfTest*') { continue }
    $raw = [IO.File]::ReadAllText($file.FullName)
    if (!$raw.Contains('OptionsShell')) { continue }
    $src = Remove-LineComments $raw
    $calls = [regex]::Matches($src, '\bOptionsShell\s*\.\s*Open(?:About)?\s*\(').Count
    if ($calls -gt 0) {
        $name = $file.FullName.Substring($rtSrc.Length).Replace('\', '/')
        $rtOpenCounts[$name] = $calls
        $rtOpenSources[$name] = $src
    }
}
Assert-True ($rtOpenCounts.Count -eq 3 -and $rtOpenCounts['dotNet/ContextMenus.cs'] -eq 2 -and
    $rtOpenCounts['dotNet/StartUp.cs'] -eq 2 -and $rtOpenCounts['dotNet/Program.cs'] -eq 1) (
    'w2-hostrt-a: every production Settings and About call has an audited UI entry')
$rtMenus = $rtOpenSources['dotNet/ContextMenus.cs']
$rtMethodEnd = @("`n        }")
$rtTraySettings = Get-MethodBody $rtMenus 'void Options_Click(' $rtMethodEnd
$rtTrayAbout = Get-MethodBody $rtMenus 'void About_Click(' $rtMethodEnd
$rtRestart = 'openTimer\.Tick\s*\+=\s*delegate\s*\{\s*openTimer\.Stop\(\);\s*openTimer\.Dispose\(\);\s*openTimer = null;\s*if \(!pi\.ExitRequested\) DesktopAICompanion\.Wpf\.OptionsShell\.Open\(paneToOpen\);\s*\};'
$rtBalloonOpen = 'delegate\s*\{\s*DesktopAICompanion\.Wpf\.OptionsShell\.Open\("{0}"\);\s*\}'
$rtShowBalloon = Get-MethodBody $trayAvailabilityCode 'public void ShowBalloon(' $trayAvailabilityStops
$rtRequestBalloon = Get-MethodBody $trayAvailabilityCode 'private void RequestBalloon(' $trayAvailabilityStops
$rtNativeBalloon = Get-MethodBody $trayAvailabilityCode 'private bool SendNativeBalloon(' $rtMethodEnd
$rtForwardsClick = $rtShowBalloon -cmatch '\Apublic void ShowBalloon\(string title, string text, Action onClicked\)\s*=>\s*RequestBalloon\(title, text, onClicked, false, null\);\s*\z' -and
    $rtRequestBalloon -cmatch '\bvoid Submit\(\)\s*\{\s*if \(fatalRemoval\) return;\s*if \(!sendBalloon\(title, text, onClicked\) \|\| onSubmitted == null\) return;'
$rtClick = 'balloonClicked\s*=\s*delegate\s*\{\s*if\s*\(balloonClicked != null\)\s*\{[^{}]*?\}\s*onClicked\(\);\s*\};'
$rtCallbacks = [ordered]@{
    'tray Settings' = ($rtMenus -cmatch 'item\.Click \+= new EventHandler\(Options_Click\);' -and
        $rtTraySettings -cmatch 'OptionsShell\.Open\(\);' -and $rtTraySettings -cnotmatch '\bcatch\b')
    'tray About' = ($rtMenus -cmatch 'item\.Click \+= new EventHandler\(About_Click\);' -and
        $rtTrayAbout -cmatch 'OptionsShell\.OpenAbout\(' -and $rtTrayAbout -cnotmatch '\bcatch\b')
    'restart timer' = ($rtOpenSources['dotNet/Program.cs'] -cmatch $rtRestart)
    'companion updates' = ($rtOpenSources['dotNet/StartUp.cs'] -cmatch $rtBalloonOpen.Replace('{0}', 'Companions'))
    'module updates' = ($rtOpenSources['dotNet/StartUp.cs'] -cmatch $rtBalloonOpen.Replace('{0}', 'Modules'))
    'notification click' = ($rtForwardsClick -and $rtNativeBalloon -cmatch ($rtClick + '\s*ni\.BalloonTipClicked \+= balloonClicked;'))
}
foreach ($route in $rtCallbacks.Keys) {
    Assert-True $rtCallbacks[$route] ('w2-hostrt-a: modal callback propagates dispatch exceptions from ' + $route)
}
$rtOpen = Get-MethodBody $modalSource 'public static void Open(string initialPaneTitle)' $rtMethodEnd
$rtRedirect = Get-MethodBody $modalSource 'private static void RedirectOpenWindow(' $rtMethodEnd
$rtOpenExisting = '^public static void Open\(string initialPaneTitle\)\s*\{\s*if \(_openWindow != null\)\s*\{\s*RedirectOpenWindow\(_openWindow, initialPaneTitle\);\s*return;\s*\}'
$rtRedirectLocal = '\{\s*try\s*\{\s*window\.Activate\(\);\s*if \(string\.IsNullOrEmpty\(paneTitle\) \|\| window\.ShowPane\(paneTitle\) \|\| !window\.HasPane\(paneTitle\)\) return;\s*\}\s*catch \(Exception ex\)\s*\{\s*StartUp\.AddDebugInfo\(StartUp\.DEBUG_TYPE\.warning,[^;{}]+ex\.Message\);\s*return;\s*\}'
$rtRedirectQuestion = '\s*string question = [^;{}]+;\s*var choice = System\.Windows\.MessageBox\.Show\(window,\s*question,[^;{}]+;\s*if \(choice == System\.Windows\.MessageBoxResult\.Yes\) window\.ShowPane\(paneTitle, true\);\s*$'
Assert-True ($rtOpen -cmatch $rtOpenExisting -and $rtRedirect -cmatch ($rtRedirectLocal + $rtRedirectQuestion) -and
    [regex]::Matches($rtRedirect, '\btry\b').Count -eq 1) (
    'w2-hostrt-a: Settings logs local redirect failures and lets the discard question and confirmed redirect propagate')

$rtSpeech = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $rtSrc 'dotNet/FormSpeech.cs')))
$rtPet = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $rtSrc 'dotNet/FormCompanion.cs')))
$rtTick = Get-MethodBody $rtPet 'internal void RenderTick(' $rtMethodEnd
Assert-True ($rtTick -cmatch 'if \(blocked != _fullscreenHidden\)\s*\{\s*_fullscreenHidden = blocked;\s*if \(_speech != null && !_speech\.IsDisposed\) _speech\.SetFullscreenSuppressed\(blocked\);\s*if \(!blocked\) ReplayDeferredSpeech\(\);\s*\}') (
    'w2-hostrt-a: RenderTick applies the changed fullscreen state to speech before replaying a deferred remark')
$rtSuppress = Get-MethodBody $rtSpeech 'internal void SetFullscreenSuppressed(' $rtMethodEnd
Assert-True ($rtSuppress -match 'if \(suppressed == _fullscreenSuppressed\) return;\s*_fullscreenSuppressed = suppressed;\s*DismissForFullscreen\(suppressed, Visible, DismissSpeech\);\s*if \(IsHandleCreated\) ApplyZOrder\(') (
    'w2-hostrt-a: changing fullscreen suppression dismisses visible speech before changing its z-order')
$rtDismiss = Get-MethodBody $rtSpeech 'private void DismissSpeech()' $rtMethodEnd
Assert-True ($rtDismiss -match '_typeTimer\.Stop\(\);\s*_dismissTimer\.Stop\(\);\s*_dismissed = true;\s*Hide\(\);') (
    'w2-hostrt-a: dismissing speech stops both timers and marks the bubble dismissed before hiding it')
$rtFullscreen = Get-MethodBody $rtPet 'private void CheckFullScreen()' $rtMethodEnd
$rtStand = [regex]::Match($rtFullscreen, 'hwndFullscreenWindow = FullscreenBlockedMarker;\s*ApplyStandDownZOrder\(true\);\s*if \(_speech != null && !_speech\.IsDisposed\)\s*_speech\.SetFullscreenSuppressed\(true\);')
$rtRelocate = $rtFullscreen.IndexOf('RelocateToDisplay(target)', [StringComparison]::Ordinal)
$rtHide = $rtFullscreen.IndexOf('if (Visible) Visible = false;', [StringComparison]::Ordinal)
Assert-True ($rtStand.Success -and $rtRelocate -gt $rtStand.Index -and $rtHide -gt $rtStand.Index) (
    'w2-hostrt-a: a blocked monitor suppresses speech before the pet relocates or hides')
$rtWalk = Get-MethodBody $rtPet 'private bool CheckTopWindow(bool bCheck)' $rtMethodEnd
Assert-True ($rtWalk -match 'return DesktopWindows\.IsSurfaceCovered\(hwndWindow, NextWindow, CoversSurface\);') (
    'w2-hostrt-a: CheckTopWindow uses the bounded surface walk with its coverage predicate')

$rtPlay = Get-MethodBody $rtPet 'public void Play(int forceSpawn = -1)' $rtMethodEnd
Assert-True ($rtPlay -cmatch 'if \(spawningOntoBlockedMonitor\) _speech\?\.SetFullscreenSuppressed\(true\);\s*SetPetOpacity\(0\.0\);') (
    'w2-hostrt-a: Play suppresses existing speech when spawning onto a blocked monitor')
$rtDesktop = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $rtSrc 'dotNet/DesktopWindows.cs')))
$rtSurface = Get-MethodBody $rtDesktop 'internal static bool IsSurfaceCovered(' $rtMethodEnd
Assert-True ($rtDesktop -cmatch 'internal const int MaximumSurfaceWalkHandles = 4096;' -and
    $rtSurface -cmatch 'for \(int visited = 0; visited < MaximumSurfaceWalkHandles; visited\+\+\)\s*\{\s*window = nextWindow\(window\);\s*if \(window == IntPtr\.Zero \|\| window == surface\) return false;\s*if \(covers\(window\)\) return true;\s*\}') (
    'w2-hostrt-a: the surface scan examines up to 4096 handles and stops at the surface or an occluder')
Assert-True ($rtSurface -cmatch 'if \(covers\(window\)\) return true;\s*\}\s*if \(System\.Threading\.Interlocked\.Exchange\(ref _surfaceWalkLimitReported, 1\) == 0\)\s*DiagnosticLog\.Write\(LogCategory\.App, "warn", null,\s*"Surface scan stopped after " \+ MaximumSurfaceWalkHandles \+ "[^"]+"\);\s*return false;') (
    'w2-hostrt-a: surface walk exhaustion logs one warning and leaves the pet on its surface')

# A same-value reapply can read back the requested value even when the durable write failed.
$rtActions = Get-MethodBody $modalSource 'private static List<PaneAction> BuildPreferencesActions()' $rtMethodEnd
$rtBuiltIn = Get-MethodBody $rtActions 'useBuiltIn.InvokeAsync = delegate' @('PaneAction reset =')
Assert-True ($rtBuiltIn -cmatch 'bool saved = data\.SetNotificationSoundPath\(""\);' -and
    $rtBuiltIn -cmatch 'if \(!saved \|\| !string\.IsNullOrEmpty\(data\.GetNotificationSoundPath\(\)\)\)\s*return System\.Threading\.Tasks\.Task\.FromResult\(\s*(?:data\.DescribeSaveFailure\(\s*)?"[^"]*couldn''t be saved;[^"]*"\)') (
    'w2-hostrt-a: the built-in sound action reports a refused save even if its readback is already empty')
$rtSoundChoice = Get-MethodBody $modalSource 'internal static string ApplyNotificationSoundChoice(' $rtMethodEnd
Assert-True ($rtSoundChoice -cmatch 'bool persisted = data\.SetNotificationSoundPath\(path\);\s*string saved = data\.GetNotificationSoundPath\(\);\s*if \(!persisted \|\| !string\.Equals\(saved, \(path \?\? ""\)\.Trim\(\), StringComparison\.OrdinalIgnoreCase\)\)\s*return (?:data\.DescribeSaveFailure\()?"[^"]*couldn''t be saved\."\)?;' ) (
    'w2-hostrt-a: the notification sound choice reports a refused save even when its normalized path matches')
Assert-True ($companionsPaneCodeHost -cmatch 'SavePetSound \{ get; set; \} =\s*\(id, enabled\) => Program\.Mainthread != null && Program\.Mainthread\.SetPetSound\(id, enabled\);' -and
    $soundClick -cmatch 'saved = SavePetSound\(addId, wanted\);' -and
    $soundClick -cmatch '_status\.Text = !saved \|\| stored != wanted\s*\? UnconfirmedSetting\("the sound setting", displayName, observed\)') (
    'w2-hostrt-a: the per-pet sound link reports refusal even when the stored toggle matches')
Assert-True ($monitorRowBody -cmatch 'saved = Program\.MyData\.SetPetMonitor\(addId, choice\);' -and
    $monitorRowBody -cmatch 'if \(!saved \|\| storedChoice != choice\)\s*\{\s*_status\.Text = UnconfirmedSetting\("the screen", displayName, observed\);') (
    'w2-hostrt-a: the monitor selector reports refusal even when the stored monitor matches')
Assert-True ($usePetBody -cmatch 'if \(!ok && data != null && !data\.SetActivePetId\(previousId\)\)\s*return OpResult\.Fail\("Couldn''t apply the companion or restore the previous active companion choice\."\);') (
    'w2-hostrt-a: UsePet distinguishes a refused rollback of the previous active companion')
# F361 independently covers taking the Commit result and ordering it after every setter.
Assert-True ($prefsSaveBody -cmatch 'if \(ok\) (?:ok &= )?batch\.Commit\(\);' -and
    [regex]::Matches($prefsSaveBody, '\bbatch\.Commit\(').Count -eq 1) (
    'w2-hostrt-a: Preferences Apply commits only when every setter succeeded')

# Both type controls read back their actual stored choice. A refused reapply can read back the
# requested value from this instance, so its save result must also gate the success message.
$rtCardChoices = @(
    @{ Name = 'egg arrival'; Method = 'internal FrameworkElement BuildEggArrivalRow('; Set = 'Program.MyData.SetArriveAsEgg(addId, wanted)'; Read = 'Program.MyData.GetArriveAsEgg(addId)' }
    @{ Name = 'type switch'; Method = 'internal FrameworkElement BuildTickSwitchRows('; Set = 'Program.MyData != null && Program.MyData.SetCompanionSwitch(addId, r.Key, wanted)'; Read = 'Shimeji.TickTypeSwitches.IsOn(Shimeji.LocalDataSwitchStore.Instance, addId, r)' }
)
foreach ($choice in $rtCardChoices) {
    $body = Get-MethodBody $companionsPaneCodeHost $choice.Method $rtMethodEnd
    $writeRead = 'bool saved = false;\s*try \{ saved = ' + [regex]::Escape($choice.Set) + '; \} catch \{ \}\s*bool stored = ' + [regex]::Escape($choice.Read) + ';'
    Assert-True ($body -cmatch ($writeRead + '\s*if \(!saved \|\| stored != wanted\)\s*\{\s*_status\.Text = UnconfirmedSetting\([^\r\n;]+\);\s*syncing = true;\s*try \{ box\.IsChecked = stored; \}\s*finally \{ syncing = false; \}\s*return;')) (
        'w2-hostrt-a: a refused ' + $choice.Name + ' save restores the stored checkbox before success')
}

$saveMerged = [regex]::Match($settingsStoreCodeCore, '(?ms)^        private bool SaveMerged\(.*?^        \}').Value
$primaryRead = $saveMerged.IndexOf('ReadResult result = TryRead(_filePath, out existing, out changed);')
$unreadableRefusal = $saveMerged.IndexOf('if (result == ReadResult.Unreadable) return false;')
$firstSaveWork = [regex]::Match($saveMerged, '\b(?:settings\.Normalize|Clone|MergeChangedFields|SaveCore)\(')
Assert-True ($primaryRead -ge 0 -and $unreadableRefusal -gt $primaryRead -and $firstSaveWork.Success -and
    $unreadableRefusal -lt $firstSaveWork.Index) 'F-C22: SaveMerged refuses an unreadable primary before changing settings'

$intentMerge = [regex]::Match($settingsStoreCodeCore, '(?ms)^        private static void MergeChangedFields\(.*?^        \}').Value
$intentBranches = [regex]::Matches($intentMerge, '(?m)^            if \(all \|\| ([^\r\n]+)\)\r?\n                target\.(\w+) =')
$intentExceptions = @('SchemaVersion', 'ScalePercent')
# The screen's observed pet counts merge only their delta. The six-argument call leaves other writers' keys alone.
$intentPetsDeltaCall = ':\s*MergeKeyedList\(current\.Pets, baseline\.Pets, target\.Pets,\s*' +
    'e => \(e\.Id \?\? ""\)\.ToUpperInvariant\(\), \(x, y\) => x\.Count == y\.Count,\s*' +
    'e => new CompanionCountEntry \{ Id = e\.Id, Count = e\.Count \}\);'
$intentBadFields = @()
foreach ($branch in $intentBranches) {
    $field = $branch.Groups[2].Value
    $condition = $branch.Groups[1].Value
    if ($intentExceptions -ccontains $field) {
        if ($condition -cne "current.$field != baseline.$field") { $intentBadFields += $field }
    } elseif ($field -ceq 'Pets') {
        # Write-intent keys can use a qualified nameof expression or a literal field name.
        if ($condition -cne '!AppSettingsDocument.PetMixEquals(current.Pets, baseline.Pets)' -or
            $intentMerge -cnotmatch $intentPetsDeltaCall -or $intentMerge -cmatch '\bnameof\s*\([^();]*\.\s*@?Pets\s*\)|"Pets"') {
            $intentBadFields += $field
        }
    } elseif (!$condition.StartsWith("Wrote(nameof(current.$field)) || ", [StringComparison]::Ordinal)) {
        $intentBadFields += $field
    }
}
$intentTargets = @($intentBranches | ForEach-Object { $_.Groups[2].Value })
# ActivePetId also ends the previous selection's notice episode. Match the scoped branch before counting its field.
$intentActiveBranch = '(?m)^            bool activePetChanged = all \|\| !string\.Equals\(current\.ActivePetId, baseline\.ActivePetId, StringComparison\.OrdinalIgnoreCase\);\s*' +
    'if \(activePetChanged \|\| Wrote\(nameof\(current\.ActivePetId\)\)\)\s*\{\s*' +
    'if \(activePetChanged \|\| !string\.Equals\(target\.ActivePetId, current\.ActivePetId, StringComparison\.OrdinalIgnoreCase\)\)\s*' +
    'target\.StartupNoticeCauses = null;\s*target\.ActivePetId = current\.ActivePetId;\s*\}'
if ([regex]::Matches($intentMerge, $intentActiveBranch).Count -eq 1 -and
    [regex]::Matches($intentMerge, '\bif\s*\(\s*activePetChanged\s*\|\|\s*Wrote\b').Count -eq 1 -and
    [regex]::Matches($intentMerge, '\btarget\.ActivePetId\s*=(?!=)').Count -eq 1 -and
    [regex]::Matches($intentMerge, '\btarget\.StartupNoticeCauses\s*=\s*null\s*;').Count -eq 1) {
    $intentTargets += 'ActivePetId'
} else {
    $intentBadFields += 'ActivePetId'
}
Assert-True ($intentTargets.Count -ge 45 -and
    $intentTargets.Count -eq @($intentTargets | Sort-Object -Unique).Count -and
    $intentBranches.Count -eq [regex]::Matches($intentMerge, '(?m)^            if \(all \|\| ').Count -and
    $intentTargets -ccontains 'SchemaVersion' -and $intentTargets -ccontains 'ScalePercent' -and $intentTargets -ccontains 'Pets' -and $intentBadFields.Count -eq 0
) ('w2-hostrt-a: settings merge checks write intent for its assigned field. Mismatches: ' + ($intentBadFields -join ', '))

$intentMethods = [regex]::Matches($legacyCandidatesCode, '(?ms)^        (?:public|internal|private) bool (\w+)\([^\r\n]*\)\r?\n        \{(.*?)^        \}')
$intentBadSetters = @()
$intentChecked = 0
foreach ($method in $intentMethods) {
    $body = $method.Groups[2].Value
    if ($body -cnotmatch '\breturn Update\(') { continue }
    $intentChecked++
    if ($method.Groups[1].Value -ceq 'SetActivePetId') { continue }
    $delegates = [regex]::Matches($body, '(?m)^                delegate\b')
    if ($delegates.Count -ne 2) { $intentBadSetters += $method.Groups[1].Value; continue }
    $mark = $body.Substring(0, $delegates[0].Index)
    $apply = $body.Substring($delegates[1].Index)
    $marked = @([regex]::Matches($mark, 'nameof\(AppSettingsDocument\.(\w+)\)') |
        ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
    $written = @([regex]::Matches($apply, '_settings\.(\w+)\s*(?:=(?!=)|\.(?:Add|Remove|RemoveAll|Clear)\()') |
        ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
    if ($marked.Count -eq 0 -or ($marked -join ',') -cne ($written -join ',')) { $intentBadSetters += $method.Groups[1].Value }
}
# Choosing a different pet clears the associated notices. Only the selected ID is an explicit choice.
$intentActiveSetters = @($intentMethods | Where-Object { $_.Groups[1].Value -ceq 'SetActivePetId' })
$intentActiveSetterBody = 'string value = AppSettingsDocument.NormalizeActivePetId(id); ' +
    'return Update(writes => writes.AddFields(nameof(AppSettingsDocument.ActivePetId)), ' +
    'delegate { return !string.Equals(AppSettingsDocument.NormalizeActivePetId(_settings.ActivePetId), value, StringComparison.OrdinalIgnoreCase); }, ' +
    'delegate { _settings.ActivePetId = value; _settings.StartupNoticeCauses = null; _startupNoticeGeneration++; });'
if ($intentActiveSetters.Count -ne 1 -or
    ($intentActiveSetters[0].Groups[2].Value.Trim() -replace '\s+', ' ') -cne $intentActiveSetterBody) {
    $intentBadSetters += 'SetActivePetId'
}
# A notice update uses a three-way merge, but its write mark still removes the same field
# from an overlapping batch after a successful write-through.
foreach ($noticeMethod in @('internal void ClearStartupNotices()', 'internal Action PrepareStartupNotice(')) {
    $body = Get-MethodBody $legacyCandidatesCode $noticeMethod $rtMethodEnd
    $mark = [regex]::Matches($body, 'Update\(writes => writes\.AddFields\(nameof\(AppSettingsDocument\.(\w+)\)\),')
    $written = @([regex]::Matches($body, '_settings\.(\w+)\s*(?:=(?!=)|\.(?:Add|Remove|RemoveAll|Clear)\()') |
        ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
    $methodName = [regex]::Match($noticeMethod, '(\w+)\(').Groups[1].Value
    Assert-True ($mark.Count -eq 1 -and $mark[0].Groups[1].Value -ceq 'StartupNoticeCauses' -and
        $written.Count -eq 1 -and $written[0] -ceq $mark[0].Groups[1].Value -and
        $body -cmatch 'reapplyUnchanged: false\);') ("guards-1207: $methodName marks the notice field it updates")
}
$intentAssets = @($intentMethods | Where-Object { $_.Groups[1].Value -ceq 'TrySetPetAssets' })
if ($intentAssets.Count -eq 1) {
    $assetBody = $intentAssets[0].Groups[2].Value
    $assetMark = @([regex]::Matches($assetBody, 'nameof\(AppSettingsDocument\.(\w+)\)') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
    $assetWrite = @([regex]::Matches($assetBody, '_settings\.(\w+)\s*=(?!=)') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
    if ($assetMark.Count -ne 4 -or ($assetMark -join ',') -cne ($assetWrite -join ',')) { $intentBadSetters += 'TrySetPetAssets' }
}
Assert-True ($intentChecked -ge 37 -and $intentChecked -eq [regex]::Matches($legacyCandidatesCode, '\breturn Update\(').Count -and
    $intentAssets.Count -eq 1 -and $intentBadSetters.Count -eq 0
) ('w2-hostrt-a: settings setters mark the fields their apply writes. Mismatches: ' + ($intentBadSetters -join ', '))

$intentUpdate = [regex]::Match($legacyCandidatesCode, '(?ms)^        private bool Update\([^\r\n]*\)\r?\n        \{.*?^        \}').Value
Assert-True ($intentUpdate -cmatch 'if \(SaveToStore\(_batchBefore, mergeWrites\)\)\s*\{\s*_batchWrites\.Except\(writes\);\s*return true;\s*\}\s*_settings = liveBefore;\s*_batchBefore = pointBefore;\s*return false;'
) 'w2-hostrt-a: a successful write-through retires its matching batch field intent and a refusal preserves it'
Assert-True ($persistMixBody -cmatch 'if \(!Program\.MyData\.PersistObservedPetMix\(OnScreenMix\(\)\)\)\s*AddDebugInfo' -and
    $persistMixBody -cnotmatch '\bSetPetMix\('
) 'w2-hostrt-a: lifecycle persistence submits the observed screen mix and reports a refused save'

$traySpeechStops = @(([char]10 + '        private '), ([char]10 + '        internal '), ([char]10 + '        public '))
$traySpeechCode = Remove-LineComments $contextMenuSource
$traySpeechMenu = Get-MethodBody $traySpeechCode 'private static ToolStripMenuItem BuildSpeechSourceMenu(' $traySpeechStops
$traySpeechSave = Get-MethodBody $traySpeechCode 'private static string SavePetSpeech(Func<LocalData, bool> save)' $traySpeechStops
$traySpeechReset = Get-MethodBody $traySpeechCode 'private static string ResetAllPetSpeech()' $traySpeechStops
Assert-True ($traySpeechMenu -cmatch 'child\.Click \+= delegate \{ SavePetSpeech\(data => data\.SetTriggerSpeechModule\(key, chosen\)\); \};'
) 'w2-hostrt-a: the tray speech choice passes the setter result to its status handler'
Assert-True ($traySpeechSave -cmatch 'if \(data != null && save\(data\)\) return null;\s*\}\s*catch \(Exception ex\) \{ failure \+= " " \+ ex\.Message; \}\s*failure = [^;\r\n]+;\s*StartUp\.AddDebugInfo\(StartUp\.DEBUG_TYPE\.error, failure\);' -and
    $traySpeechSave -cnotmatch 'MessageBox|ShowBalloon|ShowDialog'
) 'w2-hostrt-a: a refused tray speech save reports the existing diagnostic'
Assert-True ($traySpeechReset -cmatch 'SavePetSpeech\(data =>\s*\{\s*using \(LocalData\.Batch batch = data\.BeginBatch\(reapplyUnchanged: true\)\)\s*\{\s*foreach \(string key in data\.TriggerSpeechPetIds\(\)\)\s*if \(!data\.SetTriggerSpeechModule\(key, ""\)\) return false;\s*return data\.SetTriggerSpeechModule\("", ""\) && batch\.Commit\(\);'
) 'w2-hostrt-a: resetting tray speech reports any refused setting or commit'

# ---- marathon-1201 lane w2-hostrt-b: Preferences selections ----
# Save may roll a batch back. Only a successful commit advances the displayed comparison points.
$prefsSource = Remove-LineComments $optionsShellSource
Assert-True ($prefsSource -cmatch ('if\s*\(ok\)\s*ok\s*&=\s*batch\.Commit\(\);\s*\}\s*if\s*\(ok\)\s*\{\s*' +
    'shownSpeaker\s*=\s*nextSpeaker;\s*shownModule\s*=\s*nextModule;\s*shownDevice\s*=\s*nextDevice;\s*\}')) (
    'preferences advances the three displayed choices only after the batch commits successfully')

# The narrow mutation route must exit with the same fixture's result before Windows UI setup.
$preferencesProgram = Remove-LineComments $programSource
$preferencesDispatch = [regex]::Match($preferencesProgram,
    'if\s*\(args\s*!=\s*null\s*&&\s*Array\.IndexOf\(args,\s*WpfOptionsSelfTest\.PreferencesSelectionFlag\)\s*>=\s*0\)\s*\{\s*Environment\.Exit\(WpfOptionsSelfTest\.RunPreferencesSelection\(\)\s*\?\s*0\s*:\s*1\);\s*return;\s*\}')
$firstUi = $preferencesProgram.IndexOf('Application.SetHighDpiMode(')
$stockCases = Get-MethodBody $wpfRunCode 'private static bool RunCases(StringBuilder sb, string startupRunKey)'
$stockPreferencesCalls = [regex]::Matches($stockCases,
    '(?m)^[ \t]*ok\s*&=\s*PreferencesSelectionChecks\(sb,\s*startupRunKey\);')
$stockGradesPreferences = $false
if ($stockPreferencesCalls.Count -eq 1) {
    $call = $stockPreferencesCalls[0]
    $beforeCall = $stockCases.Substring(0, $call.Index)
    $afterCall = $stockCases.Substring($call.Index + $call.Length)
    # As for the other nested selectors, the call must be a direct statement in the stock try block.
    $depth = [regex]::Matches($beforeCall, '\{').Count - [regex]::Matches($beforeCall, '\}').Count
    # A return from a fixture callback or local function cannot exit RunCases. Skip its full body,
    # balancing nested braces in the already tokenized code. Keep ordinary control blocks visible.
    $nestedCallable = '(?x)
        (?: \bdelegate\s*(?:\([^(){};]*\))? | =>
          | \b[\w.<>?,\[\]]+\s+(?!(?:if|for|foreach|while|switch|using|lock|fixed|catch|when)\b)\w+\s*\([^(){};]*\)
        ) \s* \{ (?> [^{}]+ | (?<brace>\{) | (?<-brace>\}) )* (?(brace)(?!)) \}'
    $beforeOnStockPath = $beforeCall.Substring($beforeCall.IndexOf('{') + 1) -creplace $nestedCallable, ' '
    # The statement must be compiled regardless of build symbols. Completed conditional regions
    # elsewhere in RunCases do not affect it, including regions with an #else or #elif branch.
    $openConditionals = [regex]::Matches($beforeCall, '(?m)^[ \t]*#[ \t]*if\b').Count -
        [regex]::Matches($beforeCall, '(?m)^[ \t]*#[ \t]*endif\b').Count
    # A goto can skip the fixture if its target is past the call in this method. Labels and jumps
    # inside callbacks are local to those callbacks, and a jump within the prefix is harmless here.
    $afterOnStockPath = $afterCall -creplace $nestedCallable, ' '
    $jumpPastCall = $false
    foreach ($jump in [regex]::Matches($beforeOnStockPath, '\bgoto\s+(?!default\b)@?(\w+)\s*;')) {
        $target = [regex]::Escape($jump.Groups[1].Value)
        if ($afterOnStockPath -cmatch ('(?m)(?:^|[;{}:])[ \t\r\n]*@?' + $target + '\s*:(?!:)')) {
            $jumpPastCall = $true
            break
        }
    }
    # Later cases may accumulate failures, and the catch may force failure. Return that same verdict.
    $stockGradesPreferences = $openConditionals -eq 0 -and !$jumpPastCall -and
        $depth -eq 2 -and $beforeCall -cmatch '(?:;|\btry\s*\{)\s*$' -and
        $beforeOnStockPath -cnotmatch '\breturn\b(?!\s+false\s*;)' -and
        $afterCall -cnotmatch '\bok\s*(?:[|^]=|=(?!=)(?!\s*false\s*;))|\breturn\b(?!\s+ok\s*;)' -and
        $afterCall -cmatch '\breturn\s+ok\s*;\s*\}\s*\z'
}
$headlessDispatches = $preferencesDispatch.Success -and $firstUi -ge $preferencesDispatch.Index + $preferencesDispatch.Length
$preferencesLabel = 'the headless preferences selector exits before UI startup and the stock WPF suite grades the same checks'
if (!$headlessDispatches) { $preferencesLabel = "[headless dispatch] $preferencesLabel" }
if (!$stockGradesPreferences) { $preferencesLabel = "[stock RunCases] $preferencesLabel" }
Assert-True ($headlessDispatches -and $stockGradesPreferences) $preferencesLabel

# ---- marathon-1201 lane w2-hostmods ----
# F-C11 and N-docs-double-summary-01. Include tracked sources and new, nonignored sources
# in every project. Consecutive XML documentation lines belong to one block.
# The capture unittest runner creates untracked stand-ins under tests/capture-checks-<guid>.
$summaryFiles = @(Get-TrackedFiles -GitArguments '-c', 'core.quotepath=false', 'ls-files', '-co', '--exclude-standard', '--exclude=/tests/capture-checks-*/', '--', ':(icase)*.cs')
$docRun = [regex]::new(
    '(?m)^[^\S\r\n]*///(?!/)[^\r\n]*(?:\r?\n[^\S\r\n]*///(?!/)[^\r\n]*)*',
    [Text.RegularExpressions.RegexOptions]::Compiled)
$summaryTag = [regex]::new('<summary(?=[\s/>])', [Text.RegularExpressions.RegexOptions]::Compiled)
$doubleSummaries = New-Object 'System.Collections.Generic.List[string]'
$docBlockCount = 0
foreach ($summaryFile in $summaryFiles) {
    $docSource = [IO.File]::ReadAllText((Join-Path $repoRoot $summaryFile))
    foreach ($docBlock in $docRun.Matches($docSource)) {
        $docBlockCount++
        if ($summaryTag.Matches($docBlock.Value).Count -gt 1) {
            $docLine = 1 + [regex]::Matches($docSource.Substring(0, $docBlock.Index), '\n').Count
            $doubleSummaries.Add("$($summaryFile):$docLine")
        }
    }
}
Assert-True ($docBlockCount -gt 100 -and $summaryFiles.Count -gt 100) (
    "lane w2-hostmods: WITNESS the C# sources were read and hold doc comments ($docBlockCount blocks in $($summaryFiles.Count) files)")
Assert-True ($doubleSummaries.Count -eq 0) (
    'lane w2-hostmods: no member of the module host carries two summary elements (N-audit-1201-F-C11). The same rule covers every C# source (N-docs-double-summary-01)' +
    $(if ($doubleSummaries.Count -gt 0) { ' -- ' + ($doubleSummaries -join ', ') } else { '' }))

# ---- marathon-1201 lane w2-hostmods, round 2 (the Codex review of 71ecc188) ----
# The behaviour of each fix is --module-host-selftest's and --wpf-options-selftest's; the pane runs there over fakes and Main
# cannot run at all, so the SHIPPED wiring each of them stands on is pinned here, by its arguments and order.
$w2r2Stops = @("`n        internal ", "`n        private ", "`n        public ")
$w2r2Program = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Program.cs') -Raw)
$w2r2Pane = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\Portable\Wpf\ModulesPaneControl.cs') -Raw)
$w2r2StartUpSource = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\StartUp.cs') -Raw)
$w2r2Updates = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Plugins\PendingModuleUpdates.cs') -Raw)
$w2r2Live = Get-MethodBody $w2r2Pane 'internal static ModulesPaneSeams Live()' $w2r2Stops

# N-audit-1201-F-C29: the value Main parses reaches the one-shot consumer (the review: the assignment in Main fed nothing a
# check read). Stored in the very field WaitForReplacedProcess exchanges, and BEFORE the StartUp whose constructor runs the
# wait; --module-host-selftest proves ReplacesProcessFrom's parse and that the consumer reads the field once.
$w2r2Main = Get-MethodBody $w2r2Program 'static void Main(string[] args)' $w2r2Stops
$w2r2StoreAt = $w2r2Main.IndexOf('ReplacesProcessArgument = ReplacesProcessFrom(args);')
$w2r2StartUpAt = $w2r2Main.IndexOf('Mainthread = new StartUp(pi);')
$w2r2Consumer = Get-MethodBody $w2r2Program 'internal static void WaitForReplacedProcess(Action<string> log)' $w2r2Stops
Assert-True ($w2r2Main.Length -gt 0 -and $w2r2StoreAt -ge 0 -and $w2r2StartUpAt -gt $w2r2StoreAt -and
    $w2r2Consumer -cmatch 'string argument = Interlocked\.Exchange\(ref ReplacesProcessArgument, null\);') (
    'lane w2-hostmods: Main stores the --replaces-process value it parses where the one-shot wait reads it, before the StartUp that waits (N-audit-1201-F-C29)' +
    " -- stored at $w2r2StoreAt, StartUp at $w2r2StartUpAt")

# N-audit-1201-F-C01 follow-through: the update question's baseline is the loader's per-folder admission, through the shipped
# seam down to the loader's record (whose answer --module-host-selftest checks), and the consent reads no Info.
$w2r2LiveAdmitted = Get-MethodBody $w2r2Pane 'internal static ModulePermissions? LiveAdmittedPermissions(string folder)' $w2r2Stops
$w2r2Confirm = Get-MethodBody $w2r2Pane 'private bool ConfirmUpdatePermissions(CatalogModule module, string folder, out ModulePermissions added)' $w2r2Stops
Assert-True ($w2r2Confirm.Length -gt 0 -and
    $w2r2Live -cmatch 'AdmittedPermissionsOf = ModulesPaneControl\.LiveAdmittedPermissions,' -and
    $w2r2LiveAdmitted -cmatch 'return Program\.Mainthread\.AdmittedModulePermissionsOf\(folder\);' -and
    $w2r2StartUpSource -cmatch 'return moduleHost != null \? moduleHost\.AdmittedPermissionsOf\(folder\) : null;' -and
    $w2r2Confirm -cmatch 'added = DesktopAICompanion\.Plugins\.ModulePermissionConsent\.NewlyRequested\(AdmittedPermissions\(folder\), module\.Permissions\);' -and
    $w2r2Confirm -cnotmatch 'LoadedInfo|SafeInfo|installed') (
    "lane w2-hostmods: the shipped update question compares an offered build with the loader's admission of its folder, never the module's Info (N-audit-1201-F-C01)")

# N-audit-1201-F-V02: a new hand-over supersedes this start's notice for the folder, in the very dictionary the rows read.
$w2r2Supersede = Get-MethodBody $w2r2StartUpSource 'internal void SupersedeModuleUpdateNotice(string folder)' $w2r2Stops
Assert-True ($w2r2Live -cmatch 'SupersedeUpdateNotice = folder => Program\.Mainthread\?\.SupersedeModuleUpdateNotice\(folder\),' -and
    $w2r2Live -cmatch 'UpdateNotices = \(\) => Program\.Mainthread\?\.ModuleUpdateNotices,' -and
    $w2r2Supersede -cmatch 'if \(!string\.IsNullOrEmpty\(folder\)\) moduleUpdateNotices\.Remove\(folder\);' -and
    $w2r2StartUpSource -cmatch 'internal IReadOnlyDictionary<string, string> ModuleUpdateNotices => moduleUpdateNotices;') (
    "lane w2-hostmods: the shipped pane lets go of a folder's update notice in the dictionary its rows read (N-audit-1201-F-V02)")

# N-audit-1201-F-C04: every pane attempt unpacks into a folder of its own, never the shared one PrepareStagingDirectory empties,
# and the shipped publication writes the real marker and staging root BEFORE it forgets a pending removal (F352).
# Re-pointed by round 3 (the review's fifth point): the shipped publication hands on the revision the press reviewed with the
# real removal marker, and PublishUnlessRemovedSince refuses over any other, then publishes, then removes the reviewed line, all
# under the removal marker's lease. The order is the assertion: a refusal after the publication, or a removal before it, fails.
$w2r2Publish = Get-MethodBody $w2r2Updates 'internal static void PublishStaged(string folder, string attempt, string reviewedRemoval)' $w2r2Stops
$w2r3Removals = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\Plugins\PendingModuleRemovals.cs') -Raw)
# Re-pointed by round 4 (the review's third point): the publication and a new module's placement share one core under the
# lease, HandOverUnlessRemovedSince, so the order is read there, and both shipped entry points must hand their step to it.
$w2r3Publication = Get-MethodBody $w2r3Removals 'internal static void PublishUnlessRemovedSince(string folder, string reviewed, string markerPath, Action beforeReRead, Action publish)' $w2r2Stops
# Re-pointed by round 5 (the review's first and second points): the placement has a core of its own, PlaceUnlessRemovedSince,
# which writes the cancel BEFORE the move, and both cores make the same first check (ReviewedLines) under the lease. The order
# in each core is the assertion: the publication publishes and then cancels, the placement cancels and then places.
$w2r4Placement = Get-MethodBody $w2r3Removals 'internal static void InstallUnlessRemovedSince(string folder, string reviewed, bool replacing, string markerPath, Action place)' $w2r2Stops
$w2r3Guarded = Get-MethodBody $w2r3Removals 'private static void HandOverUnlessRemovedSince(string folder, string reviewed, string markerPath, Action beforeReRead, Action publish,' $w2r2Stops
$w2r5Placing = Get-MethodBody $w2r3Removals 'private static void PlaceUnlessRemovedSince(string folder, string reviewed, bool replacing, string markerPath, Action beforeReRead,' $w2r2Stops
$w2r5Reviewed = Get-MethodBody $w2r3Removals 'private static List<string> ReviewedLines(string folder, string reviewed, string markerPath, Action beforeReRead, string refused,' $w2r2Stops
$w2r3LeaseAt = $w2r3Guarded.IndexOf('using (Locked(markerPath, ')
$w2r3RefuseAt = $w2r3Guarded.IndexOf('ReviewedLines(folder, reviewed, markerPath, beforeReRead, refused, out mine);')
$w2r2PublishAt = $w2r3Guarded.IndexOf('publish();')
$w2r2UnmarkAt = $w2r3Guarded.IndexOf('WriteIds(markerPath, marked);')
$w2r5LeaseAt = $w2r5Placing.IndexOf('using (Locked(markerPath, ')
$w2r5RefuseAt = $w2r5Placing.IndexOf('ReviewedLines(folder, reviewed, markerPath, beforeReRead, refused, out mine);')
$w2r5CancelAt = $w2r5Placing.IndexOf('try { WriteIds(markerPath, others); }')
$w2r5PlaceAt = $w2r5Placing.IndexOf('try { place(); }')
# Round 6 (the review's first point): the placement's intent, which a start after a stop puts the uninstall back from, is
# written before the cancel. The self-test's stop seam runs after both, so only this order sees an intent written late.
$w2r6IntentAt = $w2r5Placing.IndexOf('AtomicFile.TryWriteAllText(intent, ')
$w2r5Refuses = $w2r5Reviewed -cmatch 'if \(mine\.Exists\(line => !string\.Equals\(line, reviewed, StringComparison\.Ordinal\)\)\)\s+throw new RemovalConfirmedSinceException\(wanted\);'
$w2r4PublicationHands = $w2r3Publication -cmatch 'HandOverUnlessRemovedSince\(folder, reviewed, markerPath, beforeReRead, publish, "this update was not queued"\);'
$w2r4PlacementHands = $w2r4Placement -cmatch 'PlaceUnlessRemovedSince\(folder, reviewed, replacing, markerPath, PauseBeforeReRead, place\);'
Assert-True ($w2r2Pane -cmatch 'PendingModuleUpdates\.PrepareAttemptDirectory\(folder, _seams\.StagingRoot\)' -and
    ([regex]::Matches($w2r2Pane, 'PendingModuleUpdates\.PrepareAttemptDirectory\(module\.Id, _seams\.StagingRoot\)')).Count -eq 2 -and
    $w2r2Pane -cnotmatch 'PrepareStagingDirectory\(') (
    'lane w2-hostmods: every Modules pane attempt unpacks into a folder of its own, never the shared staging folder (N-audit-1201-F-C04)')
Assert-True ($w2r2Publish -cmatch 'PublishStaged\(folder, attempt, reviewedRemoval, DefaultStagingRoot, FilePath, PendingModuleRemovals\.FilePath, pause\);' -and
    $w2r4PublicationHands -and $w2r4PlacementHands -and $w2r5Refuses -and
    $w2r3LeaseAt -ge 0 -and $w2r3RefuseAt -gt $w2r3LeaseAt -and $w2r2PublishAt -gt $w2r3RefuseAt -and $w2r2UnmarkAt -gt $w2r2PublishAt -and
    $w2r5LeaseAt -ge 0 -and $w2r5RefuseAt -gt $w2r5LeaseAt -and $w2r6IntentAt -gt $w2r5RefuseAt -and $w2r5CancelAt -gt $w2r6IntentAt -and $w2r5PlaceAt -gt $w2r5CancelAt) (
    'lane w2-hostmods: the shipped publication writes the real marker and staging root, then forgets the pending removal it reviewed, under the removal lease, and a placement records its intent, then cancels the uninstall it reviewed before the move, the intent kept through the move (N-audit-1201-F-C04)' +
    " -- lease at $w2r3LeaseAt, refusal at $w2r3RefuseAt, publication at $w2r2PublishAt, removal at $w2r2UnmarkAt" +
    "; placement lease at $w2r5LeaseAt, refusal at $w2r5RefuseAt, intent at $w2r6IntentAt, removal at $w2r5CancelAt, move at $w2r5PlaceAt" +
    ", update hands over $w2r4PublicationHands, placement hands over $w2r4PlacementHands, refusal checked $w2r5Refuses")

# The headless probe calls AdmitPet with real forms. Pin the two installed paths that hand it those forms.
$c20Add = Get-MethodBody $w2r2StartUpSource 'private FormCompanion AddSheepCore(' $w2r2Stops
$c20Born = Get-MethodBody $w2r2StartUpSource 'private FormCompanion OpenBornTickPet(' $w2r2Stops
$c20Admit = Get-MethodBody $w2r2StartUpSource 'private void AdmitPet(' $w2r2Stops
Assert-True ($c20Add -cmatch 'if \(newSheep == null\)\s*\{[^{}]*return null;\s*\}\s*AdmitPet\(newSheep, entry\);' -and
    $c20Born -cmatch 'bornPets\.Add\(pet\);\s*AdmitPet\(pet, entry\);\s*return pet;' -and
    $c20Admit -cmatch 'sheeps\[iSheeps\+\+\] = pet;\s*if \(entry != null\)\s*\{\s*petEntries\.Add\(pet, entry\);\s*registry\.Increment\(entry\);\s*\}\s*pet\.Disposed \+= RosterPetDisposed;') (
    'w2-hostrt-b C20: classic and tick roots and births register disposal for default and extra pets')

# Either Kill or Close can dispose synchronously. Registry ownership continues until disposal.
$c20Tick = Get-MethodBody $w2r2StartUpSource 'private void RetireTickPet(' $w2r2Stops
$c20Shutdown = Get-MethodBody $w2r2StartUpSource 'public void KillSheeps()' $w2r2Stops
$c20RetireAll = Get-MethodBody $w2r2StartUpSource 'private void RetireAllPets()' $w2r2Stops
$c20Farewell = Get-MethodBody $w2r2StartUpSource 'private void BeginFarewell(' $w2r2Stops
Assert-True ($c20Tick -cmatch 'if \(pet == null\) return;\s*DetachPet\(pet\);\s*try \{ if \(!pet\.IsDisposed\) pet\.Close\(\); \}' -and
    $c20Shutdown.IndexOf('shuttingDown = true;') -ge 0 -and
    $c20Shutdown.IndexOf('if (iSheeps > 0)') -gt $c20Shutdown.IndexOf('shuttingDown = true;') -and
    $c20Shutdown -cmatch 'if \(iSheeps > 0\)\s*\{\s*RetireAllPets\(\);' -and
    $c20RetireAll -cmatch 'while \(iSheeps > 0\)\s*\{\s*FormCompanion pet = sheeps\[0\];\s*DetachPet\(pet\);\s*BeginFarewell\(pet\);' -and
    $c20Farewell -cmatch 'retiringPets\.Add\(pet\);\s*pet\.Kill\(\);') (
    'w2-hostrt-b C20: tick retirement and shutdown detach before a synchronous close or farewell')

# Only the mouse handler knows which pet received the click. Scope both checks to its normal right-button branch.
$rtMouseDown = Get-MethodBody $formPetCodeCore 'private void PictureBox1_MouseDown(object sender, MouseEventArgs e)' $coreMemberStops
$rtNormalRight = [regex]::Match($rtMouseDown, '(?s)else if \(e\.Button == MouseButtons\.Right && !RightPressOpensDebugMenu\(\)\)\s*\{([^}]+)\}').Groups[1].Value
$rtPokeDispatch = [regex]::Match($rtNormalRight, '^\s*if \(Name\.IndexOf\("child"\) >= 0\) return;\s*ReportPoke\(([^();]+)\);\s*$')
Assert-True ($rtPokeDispatch.Groups[1].Value -ceq 'this' -and
    $formPetCodeCore -cnotmatch 'OnPetPoked\(\s*\)') (
    'a poke is attributed to the pet that was actually clicked')
Assert-True ($rtPokeDispatch.Success -and
    $formPetCodeCore -cmatch 'ReportPoke = ReportPokeToHost;' -and
    $formPetCodeCore -cmatch 'ReportPokeToHost\(FormCompanion pet\)\s*\{\s*if \(Program\.Mainthread != null\) Program\.Mainthread\.OnPetPoked\(pet\);') (
    'w2-hostrt-b C28: the normal right branch rejects child effects before forwarding the clicked pet')

# The headless child enters OnUnhandled directly. Check the actual subscription and the two resources
# supplied only on the normal launch path, which this fixture deliberately never creates.
$c25Crash = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $repoRoot 'src/dotNet/LastChance.cs')))
$c25Program = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $repoRoot 'src/dotNet/Program.cs')))
$c25Tray = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $repoRoot 'src/dotNet/ProcessIcon.cs')))
$c25Shell = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $repoRoot 'src/dotNet/TrayIconPresence.cs')))
Assert-True ($c25Program -cmatch 'static void Main\(string\[\] args\)\s*\{\s*LastChance\.Install\(\);' -and
    $c25Crash -cmatch 'static void Install\(\)\s*\{\s*AppDomain\.CurrentDomain\.UnhandledException \+= OnUnhandled;' -and
    $c25Crash -cmatch 'static void OnUnhandled\([^)]+\)\s*\{\s*Handle\(e == null \? null : e\.ExceptionObject as Exception, Console\.Error,\s*delegate \(string line\) \{ DiagnosticLog\.Write\(LogCategory\.App, "error", null, line\); \}, Environment\.Exit\);\s*\}' -and
    $c25Crash -cmatch 'try \{ if \(log != null\) log\([^\r\n]+\); \} catch \{ \}\s*RunExitStep\(\);\s*exit\(ExitCode\);') 'w2-hostrt-b C25: the subscribed unhandled event logs and enters the fatal step before exit'
Assert-True ($c25Program -cmatch 'using \(ProcessIcon pi = new ProcessIcon\(\)\)\s*\{\s*RegisterFatalExit\(pi\.RemoveForFatalExit, StartReplacement\);\s*pi\.Display\(\);' -and
    $c25Tray -cmatch 'void RemoveForFatalExit\(\)\s*\{\s*RemoveForFatalExitWithin\(FatalGateWaitMilliseconds\);\s*\}' -and
    $c25Tray -cmatch 'bool RemoveForFatalExitWithin\(int gateWaitMilliseconds\)\s*\{[^{}]*\btry\s*\{[^{}]*\bTrayIconPresence\.TryDeleteBehindWinForms\(ni\);' -and
    $c25Shell -cmatch 'return Shell_NotifyIconW\(NimDelete, ref data\);' -and
    $c25Program -cmatch 'void RegisterFatalExit\(Action removeTray, Action<string> startReplacement\)\s*\{\s*LastChance\.RegisterExitStep\(delegate\s*\{\s*try \{ removeTray\(\); \}\s*catch \(Exception failure\) \{ LastChance\.ReportExitFailure\(failure\); \}\s*LaunchRequestedReplacement\(startReplacement\);\s*\}\);\s*\}' -and
    $c25Program -cmatch 'void RequestRestart\(string reopenPane = null\)\s*\{\s*Interlocked\.Exchange\(ref pendingRestart, new RestartRequest\(reopenPane\)\);\s*\}' -and
    $c25Program -cmatch 'void LaunchRequestedReplacement\(Action<string> startReplacement\)\s*\{\s*RestartRequest request = Interlocked\.Exchange\(ref pendingRestart, null\);\s*if \(request != null\) startReplacement\(request\.ReopenPane\);\s*\}' -and
    $c25Program -cmatch 'instanceLease\.Dispose\(\);\s*LaunchRequestedReplacement\(launchReplacement\);' -and
    $c25Program -cmatch 'void StartReplacement\(string reopenPane\)\s*\{\s*ProcessStartInfo info;\s*using \(Process self = Process\.GetCurrentProcess\(\)\)\s*info = ReplacementStartInfo\(Application\.ExecutablePath, reopenPane, self\.Id, StartTicksOf\(self\)\);\s*using \(Process replacement = Process\.Start\(info\)\)\s*\{\s*\}\s*\}') 'w2-hostrt-b C25: the live tray and predecessor-aware launcher supply the fatal step'

# H4 (cross-family review of 2105ea92). --fatal-exit-selftest grades the mark, the bound, reentrancy and every flush and
# submission path on a headless tray. These three are the parts a headless tray cannot reach: the native delete (no
# shell icon exists) and the two repair paths, which return at once when the NotifyIcon field is null. Each asserts
# the ORDER from the start of its member, so a check moved below the action it guards fails here.
$h4Stops = @("`n        private ", "`n        internal ", "`n        public ")
$h4Removal = Get-MethodBody $c25Tray 'internal bool RemoveForFatalExitWithin(int gateWaitMilliseconds)' $h4Stops
Assert-True ($h4Removal -cmatch '\Ainternal bool RemoveForFatalExitWithin\(int gateWaitMilliseconds\)\s*\{\s*fatalRemoval = true;\s*bool gateTaken = false;\s*try\s*\{\s*System\.Threading\.Monitor\.TryEnter\(trayGate, gateWaitMilliseconds, ref gateTaken\);\s*TrayIconPresence\.TryDeleteBehindWinForms\(ni\);\s*\}\s*finally\s*\{\s*if \(gateTaken\) System\.Threading\.Monitor\.Exit\(trayGate\);\s*\}\s*return gateTaken;\s*\}') (
    'w2-hostrt-b H4: fatal tray removal marks the tray, waits a bounded time for the gate and deletes whether or not it got it')
$h4Reassert = Get-MethodBody $c25Tray 'private void ReassertIcon(string reason)' $h4Stops
Assert-True ($h4Reassert -cmatch '\Aprivate void ReassertIcon\(string reason\)\s*\{\s*lock \(trayGate\)\s*\{\s*if \(fatalRemoval\) return;\s*NotifyIcon icon = ni;\s*if \(icon == null\) return;\s*try\s*\{[^{}]*?\bReassertSequence\(new NotifyIconVisibility\(icon\)\);\s*FlushPendingBalloon\(\);') (
    'w2-hostrt-b H4: the tray re-add checks the fatal mark inside the gate before it re-adds or flushes')
$h4Tick = Get-MethodBody $c25Tray 'private void PresenceTimer_Tick(object sender, EventArgs e)' $h4Stops
Assert-True ($h4Tick -cmatch '\Aprivate void PresenceTimer_Tick\(object sender, EventArgs e\)\s*\{\s*presenceAttempt\+\+;\s*NotifyIcon icon = ni;\s*if \(icon == null \|\| fatalRemoval\) \{ StopPresenceVerification\(\); return; \}\s*bool\? present = TrayIconPresence\.TryIsPresent\(icon\);') (
    'w2-hostrt-b H4: the presence timer stops on the fatal mark before it probes, flushes or repairs')

$questionMenuC33 = Get-MethodBody $contextMenusCodeCore 'private void QuestionTray_Opening(object sender, System.ComponentModel.CancelEventArgs e)' $coreMemberStops
Assert-True ($questionMenuC33 -match 'Text\s*=\s*"Answer: "\s*\+\s*TrayQuestionRules\.ShortQuestionText\(current\.Text\)\.Replace\("&", "&&"\)' -and
    $questionMenuC33 -match 'string line\s*=\s*u\.EndedLocal\.ToString\([^;]+?\+\s*TrayQuestionRules\.ShortQuestionText\(u\.Text\)\s*\+' -and
    $questionMenuC33.Contains('Text = line.Replace("&", "&&")')) 'w2-hostrt-b C33: Answer and No answer render the bounded tray question'

# Both session-ending sources must close WPF windows on their UI thread before stopping the WinForms loop.
$exitStops = @("`n        private ", "`n        internal ", "`n        public ", "`n        protected ")
$iconExitCode = Remove-LineComments $processIconSource
$displayForExit = Get-MethodBody $iconExitCode 'public void Display()' $exitStops
$sessionEndExit = Get-MethodBody $iconExitCode 'internal void RequestSessionEndExit()' $exitStops
Assert-True ($displayForExit -cmatch 'new TaskbarWatcher\(\s*ReassertIcon,\s*RequestOrderlyExit,\s*RequestSessionEndExit\);' -and
    $sessionEndExit -cmatch 'if \(main != null\) main\.RemoveTrayIconForSessionEnd\(\);' -and
    $sessionEndExit -cmatch 'try\s*\{\s*Wpf\.OptionsShell\.CloseOpenWindow\(\);\s*\}\s*finally\s*\{\s*try\s*\{\s*Application\.Exit\(\);') 'w2-hostrt-b C24: tray session end closes open WPF windows before exit'
$lifetimeCode = Remove-LineComments (Get-Content -LiteralPath (Join-Path $repoRoot 'src\dotNet\AppLifetime.cs') -Raw)
$lifetimeCtor = Get-MethodBody $lifetimeCode 'internal AppLifetime(MethodInvoker sessionEnd)' $exitStops
$lifetimeEvent = Get-MethodBody $lifetimeCode 'internal void OnSessionEnding(' $exitStops
$startupExitCode = Remove-LineComments $programSource
$startupPhases = Get-MethodBody $startupExitCode 'internal static void RunHostStartup(' $exitStops
Assert-True ($startupPhases -cmatch 'new AppLifetime\(pi\.RequestSessionEndExit\)' -and
    $lifetimeCtor -cmatch 'this\.sessionEnd = sessionEnd;' -and
    $lifetimeCtor -cmatch 'CreateHandle\(\);\s*Microsoft\.Win32\.SystemEvents\.SessionEnding \+= OnSessionEnding;' -and
    $lifetimeEvent -cmatch 'if \(!IsHandleCreated\) return;\s*if \([^()\r\n]+\) BeginInvoke\(sessionEnd\);\s*else sessionEnd\(\);') 'w2-hostrt-b C24: SystemEvents dispatches complete session end to the form owner'
Assert-True ($lifetimeCode -cmatch 'private readonly int ownerThreadId;' -and
    $lifetimeCtor -cmatch 'ownerThreadId = Environment\.CurrentManagedThreadId;[\s\S]*?CreateHandle\(\);\s*Microsoft\.Win32\.SystemEvents\.SessionEnding \+= OnSessionEnding;' -and
    $lifetimeEvent -cmatch 'if \(!IsHandleCreated\) return;\s*if \(Environment\.CurrentManagedThreadId != ownerThreadId\) BeginInvoke\(') "w2-hostrt-b C24: session end compares the caller with the constructor's UI thread"
$startupMainExit = Get-MethodBody $startupExitCode 'static void Main(string[] args)' $exitStops
Assert-True ($startupMainExit -cmatch 'RunHostStartup\(pi,\s*delegate\s*\{\s*Mainthread = new StartUp\(pi\);\s*\},' -and
    $startupMainExit -cmatch 'delegate\(AppLifetime lifetime\)\s*\{\s*Application\.Run\(lifetime\);\s*\}\);' -and
    $startupMainExit -cmatch 'finally\s*\{\s*if \(openTimer != null\) openTimer\.Dispose\(\);[\s\S]+?if \(Mainthread != null\) Mainthread\.Dispose\(\);') 'w2-hostrt-b C31: normal startup uses the guarded main loop and cleans up on return'

# LAST, and deliberately: this is the one assertion a BRANCH is expected to fail. Adding a source
# invariant changes the count here, while SMOKETEST.md is updated at the merge -- so any branch that
# adds one carries this failure until then. The self-test aborts at its first failure, so whatever
# stands here masks every assertion after it: mutate-hardening-guards.py scored a real case as
# SURVIVED when the self-test-count block sat below this one and was never reached. Nothing that
# needs to be reachable on a branch may be placed after this point.
$documentedInvariants = [regex]::Match($smokeSource, '(\d+) source invariants')
Assert-True ($documentedInvariants.Success) 'SMOKETEST.md states a source-invariant count'
Assert-True ([int] $documentedInvariants.Groups[1].Value -eq $assertSiteCount) (
    "SMOKETEST.md's source-invariant count matches this file" +
    $(if ([int] $documentedInvariants.Groups[1].Value -ne $assertSiteCount) {
        " -- it says $($documentedInvariants.Groups[1].Value), there are $assertSiteCount" } else { '' }))

Write-Host 'PASS: runtime hardening source invariants.'
# The passing run's half of the PSModulePath restore; the trap at the top is the failing run's (RA-358).
$env:PSModulePath = $originalModulePath
# This script reports failure only by throwing. Some checks run a script in process that ends with a deliberate exit
# code (the F-L03 caption probe's refusals exit 2 and 3), and that code stays in $LASTEXITCODE. build.yml calls this
# script in process, and the Actions pwsh wrapper ends the step with `exit $LASTEXITCODE`, so a passing run failed
# master's CI at 14539a50 (run 47533989131). A passing run therefore leaves 0 behind.
$global:LASTEXITCODE = 0

