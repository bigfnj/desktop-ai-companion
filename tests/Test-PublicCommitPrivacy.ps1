#requires -Version 7
<#
.SYNOPSIS
    Check indexed text, or a commit range, for workstation-specific identifiers before a public push.
.DESCRIPTION
    Refuses protected paths before reading any contents. Git grep, which chooses the indexed
    text files to read, also receives explicit case-insensitive exclusions. During an unresolved
    merge every stage of a conflicted text file (base, ours and theirs) is read too. A symbolic
    link is read as the text of its target, as -Range reads it, resolved or at each unmerged
    stage, unless its path has a protected shape. Both modes compare with one matcher,
    case-insensitively in every script. Only offending file paths, commits and counts are
    printed, never the matched text.

    Identifiers come from the run, never from this file: -Identifier and -EmployerName, plus
    the business OneDrive folder and the employer it names when OneDriveCommercial is set.
    Supply each -Identifier or -EmployerName value without commas. For a name containing a
    comma, pass its distinctive part without the comma. Matching is by case-insensitive
    substring. For multiple identifiers, pass an array in-process or with pwsh -Command.
    OneDrive is optional once an identifier is given. The user name is matched only as a
    profile path (\Users\<name>, /Users/<name> and the doubled-backslash form of the first),
    because a common profile name such as a dictionary word matches everywhere as a bare word.
    The name must end there: at a separator, a quote, a space, the end of the line or any
    other character that cannot continue a name (a letter, mark or number of any script, or
    _ . $ - can), so the profile root itself is found, and a longer name that merely starts
    with this one is not.

    Index mode reads one Git blob at a time, with a 256 MiB per-file limit. A larger file refuses the
    check explicitly. The total size of the selected batch is not held in one array or string.

    -Range scans the commits of a revision range instead of the index: every added line of
    every commit (so a value added and later removed is still found), each commit message,
    and the author and committer lines. A merge is diffed against its first parent, so a line
    written while resolving a conflict, and a path only the merge adds, are read too. A rename
    is read as a deletion and an addition, so its old path is checked against the protected
    shapes before any contents are read.
.EXAMPLE
    pwsh -NoProfile -File tests/Test-PublicCommitPrivacy.ps1
.EXAMPLE
    & ./tests/Test-PublicCommitPrivacy.ps1 -Identifier '<employer>','<work-domain>'
.EXAMPLE
    pwsh -NoProfile -Command "& ./tests/Test-PublicCommitPrivacy.ps1 -Identifier '<employer>','<work-domain>' -Range 'origin/master..HEAD'"
.EXAMPLE
    pwsh -NoProfile -File tests/Test-PublicCommitPrivacy.ps1 -Identifier '<employer>' -Range origin/master..HEAD
.EXAMPLE
    pwsh -NoProfile -File tests/Test-PublicCommitPrivacy.ps1 -SelfTest
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [string]$EmployerName = '',
    [string[]]$Identifier = @(),
    [string]$Range = '',
    [switch]$SelfTest,
    [Parameter(ValueFromRemainingArguments)]
    [string[]]$UnexpectedArgument = @()
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($UnexpectedArgument.Count -gt 0) {
    throw 'Unexpected privacy-check argument. Use named parameters for all inputs.'
}
if (@($Identifier -like '*,*').Count -gt 0) {
    throw 'Comma in -Identifier. Pass the distinctive part without the comma. For multiple identifiers, pass an array in-process or with pwsh -Command as shown in the examples.'
}
if ($EmployerName -like '*,*') {
    throw 'Comma in -EmployerName. Pass the distinctive part without the comma. For multiple identifiers, use -Identifier with an array in-process or with pwsh -Command as shown in the examples.'
}
$repoRoot = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))

function Get-ProtectedPattern([string]$Path) {
    $segments = $Path.Replace('\', '/').Split('/')
    $previous = ''
    foreach ($raw in $segments) {
        # Account for ordinary Win32 trailing-name normalization and alternate streams too.
        $segment = $raw.Split(':')[0].TrimEnd(' ', '.')
        if ($segment.EndsWith('.env', [StringComparison]::OrdinalIgnoreCase)) { return 'W01' }
        if ($segment.StartsWith('.env.', [StringComparison]::OrdinalIgnoreCase)) { return 'W02' }
        if ($segment.Equals('.npmrc', [StringComparison]::OrdinalIgnoreCase)) { return 'W03' }
        if ($previous.Equals('.git', [StringComparison]::OrdinalIgnoreCase) -and
            $segment.Equals('credentials', [StringComparison]::OrdinalIgnoreCase)) { return 'W04' }
        foreach ($entry in @(@('.pem', 'W05'), @('.key', 'W06'), @('.p12', 'W07'),
                              @('.pfx', 'W08'), @('.keystore', 'W09'))) {
            if ($segment.EndsWith($entry[0], [StringComparison]::OrdinalIgnoreCase)) { return $entry[1] }
        }
        if ($segment.StartsWith('privatekey', [StringComparison]::OrdinalIgnoreCase)) { return 'W10' }
        $previous = $segment
    }
    return $null
}

function Get-PrivacyIdentifiers([string[]]$Explicit, [string]$Employer, [string]$Commercial) {
    # A business OneDrive adds its folder name and the employer it names; it is optional
    # once the run names an identifier, so a workstation without one can still be checked.
    $identifiers = New-Object 'Collections.Generic.List[string]'
    foreach ($value in @($Explicit) + @($Employer)) {
        if (-not [string]::IsNullOrWhiteSpace($value)) { $identifiers.Add($value.Trim()) }
    }
    if (-not [string]::IsNullOrWhiteSpace($Commercial)) {
        $businessFolder = [IO.Path]::GetFileName([IO.Path]::GetFullPath($Commercial).TrimEnd('\', '/'))
        $identifiers.Add($businessFolder)
        if ([string]::IsNullOrWhiteSpace($Employer)) {
            if ($businessFolder -match '^OneDrive\s*-\s*(.+)$') { $identifiers.Add($Matches[1].Trim()) }
            elseif ($identifiers.Count -eq 1) { throw 'Provide -EmployerName or -Identifier because the business OneDrive folder does not identify the employer.' }
        }
    } elseif ($identifiers.Count -eq 0) {
        throw 'No business OneDrive location is set here: pass the identifiers to refuse with -Identifier (or -EmployerName).'
    }
    return ,$identifiers.ToArray()
}

function Get-PrivacyNeedles([string[]]$Identifiers, [string]$UserName) {
    # Identifiers are fixed strings; the user name only ever as a profile path. Test-PrivacyText alone compares them,
    # case-insensitively, in BOTH modes (see Get-IndexedPrivacyOffenders).
    # Fixed strings cannot say where a name ENDS, and a trailing separator on each needle missed the profile root
    # itself, at the end of a line or before a quote (Codex review 2026-11-02), while dropping the separator would
    # match a longer name too. So a .NET pattern locates a separator, Users, one or more separators (the
    # doubled-backslash form too), and the name; the matcher checks the next scalar. It must not go on with a letter, mark or
    # number of any script, a connector such as _, or . $ - (Codex recheck 2026-11-02: an ASCII-only class let an
    # accented, CJK or combining-mark continuation end the name, so a different, longer name matched). A single
    # trailing dot is allowed before it, as Win32 drops one and a sentence ends with one, but a dot that continues a
    # name does not end it. The prefix is required, so the bare word never matches.
    # Each value is kept as given AND composed (NFC), so a name stored one way still matches text written the other way
    # (N-codex-1102-01): Test-PrivacyText reads the text as given and composed too.
    # A CONFIGURED value that Normalize refuses (a lone surrogate) is refused here with a fixed diagnostic, as master's version
    # did (N-bd-int-w3-18): matched in its raw form it could only find text holding the same malformed sequence. The TEXT
    # scanned is still read as given (ConvertTo-ComposedPrivacyText), which finds strictly more.
    $fixed = New-Object 'Collections.Generic.List[string]'
    foreach ($value in $Identifiers) {
        foreach ($form in @($value, (ConvertTo-ComposedPrivacyNeedle $value))) { if (-not $fixed.Contains($form)) { $fixed.Add($form) } }
    }
    $profileRoot = ''
    if (-not [string]::IsNullOrEmpty($UserName)) {
        $names = @([regex]::Escape($UserName))
        $composedName = ConvertTo-ComposedPrivacyNeedle $UserName
        if (-not [string]::Equals($composedName, $UserName, [StringComparison]::Ordinal)) { $names += [regex]::Escape($composedName) }
        $profileRoot = '[\\/]Users[\\/]+(?:' + ($names -join '|') + ')\.?(?![\p{L}\p{M}\p{N}\p{Pc}.$-])'
    }
    return [pscustomobject]@{ Fixed = $fixed.ToArray(); Profile = $profileRoot }
}

# The composed (NFC) form, or the text unchanged when it holds a lone surrogate, which Normalize refuses.
function ConvertTo-ComposedPrivacyText([string]$Text) {
    try { return $Text.Normalize([Text.NormalizationForm]::FormC) } catch [ArgumentException] { return $Text }
}

# The composed form of a configured identifier or user name; one that Normalize refuses is refused (N-bd-int-w3-18).
function ConvertTo-ComposedPrivacyNeedle([string]$Value) {
    try { return $Value.Normalize([Text.NormalizationForm]::FormC) }
    catch [ArgumentException] { throw 'The privacy check cannot normalize malformed Unicode text.' }
}

# The categories that continue a name, the profile pattern's lookahead class: a letter, mark or number of any script, or
# a connector such as _.
$script:PrivacyNameCategories = [Collections.Generic.HashSet[Globalization.UnicodeCategory]]::new([Globalization.UnicodeCategory[]]@(
    'UppercaseLetter', 'LowercaseLetter', 'TitlecaseLetter', 'ModifierLetter', 'OtherLetter',
    'NonSpacingMark', 'SpacingCombiningMark', 'EnclosingMark',
    'DecimalDigitNumber', 'LetterNumber', 'OtherNumber', 'ConnectorPunctuation'))

function Test-PrivacyText([string]$Text, [psobject]$Needles) {
    # The text as given, then composed (NFC) when that differs (N-codex-1102-01): a user name stored composed did not match
    # the same name written decomposed, in either mode. Both forms, not the composed one alone, so nothing the old matcher
    # found is lost: composing folds a combining mark into the letter before it, and an identifier followed by one (no
    # boundary applies to identifiers) matched as given and would not once composed.
    $forms = @($Text)
    $composed = ConvertTo-ComposedPrivacyText $Text
    # Ordinal: -cne compares culture-aware, which calls the two spellings EQUAL, so the composed form was never read.
    if (-not [string]::Equals($composed, $Text, [StringComparison]::Ordinal)) { $forms += $composed }
    foreach ($form in $forms) {
        foreach ($needle in $Needles.Fixed) {
            if ($form.IndexOf($needle, [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
        }
        if (-not $Needles.Profile) { continue }
        foreach ($match in [regex]::Matches($form, $Needles.Profile, [Text.RegularExpressions.RegexOptions]'IgnoreCase, CultureInvariant')) {
            # The lookahead's classes see one UTF-16 unit, so a letter outside the Basic Multilingual Plane (a surrogate
            # pair) after the name ended it, and a longer name matched (N-codex-1102-01). The character after the match is
            # classified whole here; a lone or reversed surrogate is no letter and still ends the name.
            $end = $match.Index + $match.Length
            if ($end -lt $form.Length -and [char]::IsHighSurrogate($form[$end]) -and
                $script:PrivacyNameCategories.Contains([Globalization.CharUnicodeInfo]::GetUnicodeCategory($form, $end))) { continue }
            return $true
        }
    }
    return $false
}

function Invoke-IndexedGit([string[]]$Arguments, [string]$Repository = $repoRoot, [switch]$Lenient) {
    $start = [Diagnostics.ProcessStartInfo]::new('git')
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    # Patches can carry text in any encoding; names and grep output must be exact UTF-8.
    $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false, (-not $Lenient.IsPresent))
    $start.StandardErrorEncoding = [Text.UTF8Encoding]::new($false, $false)
    foreach ($argument in @('-c', 'core.fsmonitor=false', '-c', 'core.quotePath=false', '-C', $Repository) + $Arguments) {
        $start.ArgumentList.Add($argument)
    }
    return Invoke-IndexedGitProcess $start
}

# One git call, bounded as a whole, its reads included (audit-1150 A7). The direct child's exit does not end its output: a
# process it started can still hold an inherited stdout or stderr pipe, and the reads after WaitForExit had no bound, so a
# range check waited for as long as that process lived (Codex A measured 70 s under the 60-second bound, with exit 0).
# Both reads now get what is left of the same deadline and refuse with the bound's message, as Invoke-IndexedBlobProcess
# does. WaitAny observes a read without throwing, so a read that failed (a strict UTF-8 decode) still raises its own error
# from GetResult, as before. -Bytes copies stdout's raw bytes instead of decoding it, for Read-IndexedBlobBytes, which
# had the same unbounded reads (lead review of 1201-a1150-tools). The boundary lets the self-test drive real children
# with a short bound; production always uses the 60-second default.
function Invoke-IndexedGitProcess([Diagnostics.ProcessStartInfo]$Start, [ValidateRange(1, 60000)][int]$TimeoutMilliseconds = 60000,
                                  [switch]$Bytes) {
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $Start
    $timer = [Diagnostics.Stopwatch]::StartNew()
    try { [void]$process.Start() }
    catch { $process.Dispose(); throw }
    return Complete-IndexedGitProcess $process $timer $TimeoutMilliseconds -Bytes:$Bytes
}

# Owns the started child and its redirected pipes. Production charges process startup to the same deadline.
function Complete-IndexedGitProcess([Diagnostics.Process]$Process, [Diagnostics.Stopwatch]$Timer,
                                    [int]$TimeoutMilliseconds, [switch]$Bytes) {
    $memory = [IO.MemoryStream]::new()
    try {
        if ($Bytes) {
            $stdout = $process.StandardOutput.BaseStream.CopyToAsync($memory)
        }
        else {
            $stdout = $process.StandardOutput.ReadToEndAsync()
        }
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit([int][Math]::Max(1, $TimeoutMilliseconds - $timer.ElapsedMilliseconds))) {
            throw 'The privacy check exceeded its 60-second git bound.'
        }
        foreach ($read in @($stdout, $stderr)) {
            $left = [int][Math]::Max(1, $TimeoutMilliseconds - $timer.ElapsedMilliseconds)
            if ([Threading.Tasks.Task]::WaitAny([Threading.Tasks.Task[]]@($read), $left) -ne 0) {
                throw 'The privacy check exceeded its 60-second git bound.'
            }
        }
        [void]$stderr.GetAwaiter().GetResult()
        if ($Bytes) {
            # [void]: the copy's task can be a Task<VoidTaskResult> at run time, whose result would join the output.
            [void]$stdout.GetAwaiter().GetResult()
            return [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $memory.ToArray() }
        }
        return [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $stdout.GetAwaiter().GetResult() }
    }
    finally {
        # The process is disposed even when its kill fails, and that failure still throws.
        try {
            if (-not $process.HasExited) {
                $process.Kill()
                if (-not $process.WaitForExit(5000)) { throw 'The privacy check could not stop its owned Git child.' }
            }
        }
        finally {
            $process.Dispose()
            $memory.Dispose()
        }
    }
}

# Paths without repeats, in ordinal order (N-bd-w11-tests-scripts-1-02). Sort-Object -Unique compares culture-aware even
# with -CaseSensitive, so two names that differ only in Unicode normalization (a composed and a decomposed letter), two
# files to git, were listed and counted as one; measured under Windows PowerShell 5.1 and PowerShell 7 alike. The ordinal
# comparer also keeps N-audit-infra-01's rule: two names that differ only in case stay two. Ordinal order lists upper
# case before lower case, where the culture order it replaces listed lower case first.
function Select-UniquePrivacyPath([string[]]$Paths) {
    $unique = [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
    foreach ($path in $Paths) { [void]$unique.Add($path) }
    return $unique
}

function Get-RangePrivacyFindings([string]$Range, [psobject]$Needles, [string]$Repository = $repoRoot) {
    if ($Range -notmatch '^[A-Za-z0-9_][A-Za-z0-9_./~^@{}-]*(\.\.\.?[A-Za-z0-9_][A-Za-z0-9_./~^@{}-]*)?$') {
        throw 'The range must be a plain revision range such as origin/master..HEAD.'
    }
    # Names first: a protected path anywhere in the range refuses before any content is read.
    # Both log calls name a merge format (N-audit-20261029-14): with none, git log prints NO names and
    # NO diff for a merge commit, so a line written only while resolving a conflict, or a path a merge
    # alone adds, was never read. --diff-merges=first-parent diffs a merge against the branch it was
    # made on, which keeps the plain "diff --git" / "+++ b/" shape the parser below reads; -m would too
    # but repeats the merge once per parent, and --cc prints a combined format the parser cannot read.
    # The price is a superset, never a gap: a merge repeats the lines its side branch brought in, so
    # a value on that branch is reported at its own commit AND at the merge.
    # Both also pass --no-renames (Codex review 2026-11-02). With rename detection, the git default, --name-only
    # prints only a rename's NEW path, so a protected file renamed to an ordinary name passed this check and the
    # patch read below printed its old path and context; finding the rename also compares contents. Without it a
    # rename is a deletion plus an addition in both passes: both paths are named here, and the patch reads every
    # line of the new path as added (again a superset: the index mode reads that whole file too).
    $names = Invoke-IndexedGit @('log', '--no-color', '--no-renames', '--diff-merges=first-parent', '--format=', '--name-only', '-z', '--end-of-options', $Range, '--') $Repository
    if ($names.ExitCode -ne 0) { throw 'Could not list the paths the range changes. No commit contents were scanned.' }
    # Ordinal (N-audit-infra-01, N-bd-w11-tests-scripts-1-02): Sort-Object -Unique alone compared ignoring case, and with
    # -CaseSensitive still culture-aware, so two paths that differ only in case, or only in Unicode normalization, two
    # files to git and to any case-sensitive checkout, were listed and counted as one.
    $protectedPaths = @($names.Output.Split([char]0, [StringSplitOptions]::RemoveEmptyEntries) | ForEach-Object { $_.Trim("`n") } |
        Where-Object { $_.Length -gt 0 -and (Get-ProtectedPattern $_) })
    $protected = @(Select-UniquePrivacyPath $protectedPaths |
        ForEach-Object { [pscustomobject]@{ Path = $_; Pattern = (Get-ProtectedPattern $_) } })
    $findings = New-Object 'Collections.Generic.List[object]'
    if ($protected.Count -gt 0) { return [pscustomobject]@{ Protected = $protected; Findings = @(); Commits = 0 } }
    $log = Invoke-IndexedGit @('log', '--no-color', '--no-renames', '--no-ext-diff', '--no-textconv', '-p', '--diff-merges=first-parent',
        '--format=%x00%x01%H%n%an <%ae>%n%cn <%ce>%n%B%x00%x02', '--end-of-options', $Range, '--') $Repository -Lenient
    if ($log.ExitCode -ne 0) { throw 'Could not read the range. No findings were printed.' }
    $commits = 0
    # The format brackets each header with NUL+SOH and NUL+STX, which no commit text contains.
    $headerStart = [string][char]0 + [char]1
    $headerEnd = [string][char]0 + [char]2
    foreach ($chunk in $log.Output.Split($headerStart, [StringSplitOptions]::RemoveEmptyEntries)) {
        $split = $chunk.IndexOf($headerEnd, [StringComparison]::Ordinal)
        if ($split -lt 0) { continue }
        $commits++
        $header = $chunk.Substring(0, $split).Split("`n")
        $commit = $header[0].Trim().Substring(0, 12)
        if (Test-PrivacyText $header[1] $Needles) { $findings.Add([pscustomobject]@{ Commit = $commit; Kind = 'author'; Path = ''; Count = 1 }) }
        if (Test-PrivacyText $header[2] $Needles) { $findings.Add([pscustomobject]@{ Commit = $commit; Kind = 'committer'; Path = ''; Count = 1 }) }
        if ($header.Count -gt 3 -and (Test-PrivacyText (($header[3..($header.Count - 1)]) -join "`n") $Needles)) {
            $findings.Add([pscustomobject]@{ Commit = $commit; Kind = 'message'; Path = ''; Count = 1 })
        }
        # Added lines only, inside hunks, so a "+++ b/path" header is never read as content. Ordinal keys: [ordered]@{}
        # ignores case, so two added paths differing only in case were reported as one path counted twice (found by the
        # both-modes self-test case below, as N-audit-infra-01 found for protected paths).
        $path = ''; $inHunk = $false; $counts = [Collections.Specialized.OrderedDictionary]::new([StringComparer]::Ordinal)
        foreach ($line in $chunk.Substring($split + 2).Split("`n")) {
            if ($line.StartsWith('diff --git ')) { $inHunk = $false; $path = ''; continue }
            if (-not $inHunk) {
                if ($line.StartsWith('+++ b/')) { $path = $line.Substring(6).TrimEnd("`r") }
                elseif ($line.StartsWith('@@')) { $inHunk = $true }
                continue
            }
            if ($line.StartsWith('@@')) { continue }
            if ($line.StartsWith('+') -and (Test-PrivacyText $line.Substring(1) $Needles)) {
                if (-not $counts.Contains($path)) { $counts[$path] = 0 }
                $counts[$path]++
            }
        }
        foreach ($entry in $counts.GetEnumerator()) {
            $findings.Add([pscustomobject]@{ Commit = $commit; Kind = 'added-line'; Path = $entry.Key; Count = $entry.Value })
        }
    }
    return [pscustomobject]@{ Protected = @(); Findings = $findings.ToArray(); Commits = $commits }
}

# The default mode reads the index. Listing names does not open their contents, so protected paths are
# refused first, even when one was already tracked before this change, rather than silently declared safe.
# During an unresolved merge git ls-files --cached names a conflicted path once per stage, so a conflicted key was
# listed and counted up to three times (N-bd-w12-review-05); the listing goes through the ordinal de-duplication the
# range mode uses, which keeps two paths that differ only in case or in normalization apart.
function Get-IndexedProtectedPaths([string]$Repository = $repoRoot) {
    $listed = Invoke-IndexedGit @('ls-files', '--cached', '-z') $Repository
    if ($listed.ExitCode -ne 0) { throw 'Could not enumerate indexed paths. No indexed contents were scanned.' }
    $indexedNames = @($listed.Output.Split([char]0, [StringSplitOptions]::RemoveEmptyEntries) | Where-Object { Get-ProtectedPattern $_ })
    $protected = @()
    foreach ($path in (Select-UniquePrivacyPath $indexedNames)) {
        $protected += [pscustomobject]@{ Path = $path; Pattern = (Get-ProtectedPattern $path) }
    }
    return ,$protected
}

# The default mode's matcher is Test-PrivacyText, the one the range mode applies to every added line, so the two
# modes cannot disagree about case or about where a name ends (Codex recheck 2026-11-02: git grep -i folds only ASCII
# here, so an upper-case accented profile name passed the index mode that the range mode refused, and its extended
# regex has no Unicode classes). git chooses WHICH files: every indexed text file (-I; the empty pattern matches any
# line), names only, NUL-separated, with every protected shape excluded again as a second line behind the refusal
# above. One git cat-file then reads exactly those blobs, and only the offending paths leave this function.
# git grep --cached reads resolved (stage 0) entries only and skips every stage of an unmerged path, so during an
# unresolved merge a conflicted file was never read and the check passed whatever its stages held (N-bd-w12-review-05).
# Those stages are read too: git grep picks the text ones (Select-IndexedTextStages), the same cat-file reads them, and
# a conflicted path is one offender however many of its stages match.
function Get-IndexedPrivacyOffenders([psobject]$Needles, [string]$Repository = $repoRoot) {
    $arguments = @('grep', '--cached', '--no-textconv', '-I', '-l', '-z', '-e', '', '--', '.')
    foreach ($glob in @('*.env', '.env.*', '.npmrc', '*.pem', '*.key', '*.p12', '*.pfx',
                         '*.keystore', 'privatekey*', '.git/credentials')) {
        $arguments += ":(top,glob,icase,exclude)**/$glob"
        $arguments += ":(top,glob,icase,exclude)**/$glob/**"
    }
    $listed = Invoke-IndexedGit $arguments $Repository
    if ($listed.ExitCode -gt 1) { throw 'Indexed git grep failed. No matching contents were printed.' }
    $paths = @($listed.Output.Split([char]0, [StringSplitOptions]::RemoveEmptyEntries))
    $offenders = New-Object 'Collections.Generic.List[string]'
    $staged = Invoke-IndexedGit @('ls-files', '--cached', '-s', '-z') $Repository
    if ($staged.ExitCode -ne 0) { throw 'Could not enumerate indexed paths. No indexed contents were scanned.' }
    # Ordinal keys (N-audit-infra-01): two indexed paths differing only in case are two files. Each record is
    # "<mode> <blob> <stage>" TAB path. A resolved path has its one stage-0 entry, which the grep above may name. An
    # unmerged path has one entry per stage (1 base, 2 ours, 3 theirs) and no stage 0; each stage of a regular file is
    # named to git grep as :<stage>:<path>, unless the path has a protected shape, which the grep's own exclusions do not
    # reach in that form (the refusal before this function already stops a protected path, unmerged or not).
    # A symbolic link (mode 120000) is a blob holding its target's text, which the range mode reads as an added line, but
    # git grep --cached reads regular files only, so a link whose target carried an identifier or a profile path passed
    # this mode and failed -Range (N-bd-w13-review-07). Every stage of a link is named the same way, :0:<path> once it is
    # resolved, so git grep applies its text rule to the link's blob as to any stage, and the one cat-file reads it.
    $resolved = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    $stages = [Collections.Generic.Dictionary[string, string[]]]::new([StringComparer]::Ordinal)
    foreach ($record in $staged.Output.Split([char]0, [StringSplitOptions]::RemoveEmptyEntries)) {
        $tab = $record.IndexOf("`t")
        $entry = $record.Substring(0, $tab).Split(' ')
        $path = $record.Substring($tab + 1)
        if ($entry[2] -ceq '0') { $resolved[$path] = $entry[1] }
        elseif ($entry[0].StartsWith('100') -and -not (Get-ProtectedPattern $path)) { $stages[':' + $entry[2] + ':' + $path] = @($path, $entry[1]) }
        if ($entry[0] -ceq '120000' -and -not (Get-ProtectedPattern $path)) { $stages[':' + $entry[2] + ':' + $path] = @($path, $entry[1]) }
    }
    # (path, blob) pairs to read: the resolved text files the grep named, then the unmerged stages and links it calls text.
    $candidates = New-Object 'Collections.Generic.List[string[]]'
    foreach ($path in $paths) {
        if (-not $resolved.ContainsKey($path)) { throw 'An indexed text file had no index entry. No matching contents were printed.' }
        $candidates.Add(@($path, $resolved[$path]))
    }
    foreach ($name in (Select-IndexedTextStages ([string[]]@($stages.Keys)) $Repository)) {
        if (-not $stages.ContainsKey($name)) { throw 'An unmerged text stage or a symbolic link had no index entry. No matching contents were printed.' }
        $candidates.Add($stages[$name])
    }
    if ($candidates.Count -gt 0) {
        $blobs = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($candidate in $candidates) { [void]$blobs.Add($candidate[1]) }
        $matched = Get-MatchingIndexedBlobs ([string[]]@($blobs)) $Needles $Repository
        foreach ($candidate in $candidates) { if ($matched.Contains($candidate[1])) { $offenders.Add($candidate[0]) } }
    }
    # Ordinal, as in the range mode (N-audit-infra-01, N-bd-w11-tests-scripts-1-02): two indexed paths differing only in
    # case, or only in Unicode normalization, are two offenders.
    return [pscustomobject]@{
        Matched = ($offenders.Count -gt 0)
        Offenders = @(Select-UniquePrivacyPath $offenders)
    }
}

# The unmerged stages, and the stages of symbolic links (N-bd-w13-review-07), named :<stage>:<path>, that git grep -I
# calls text (N-bd-w12-review-05). Given such a name, git grep reads that stage as a blob under its path, so it applies
# the rule it applies to a resolved file (the path's diff attributes, then a NUL byte near the start) and the two cannot
# disagree about which files are text. Names go in batches, as one command line cannot hold every stage of a large merge.
function Select-IndexedTextStages([string[]]$Names, [string]$Repository) {
    $text = New-Object 'Collections.Generic.List[string]'
    $next = 0
    while ($next -lt $Names.Count) {
        $batch = New-Object 'Collections.Generic.List[string]'
        $length = 0
        while ($next -lt $Names.Count -and ($batch.Count -eq 0 -or $length + $Names[$next].Length -lt 16000)) {
            $batch.Add($Names[$next])
            $length += $Names[$next].Length + 3
            $next++
        }
        $listed = Invoke-IndexedGit (@('grep', '--no-textconv', '-I', '-l', '-z', '-e', '', '--end-of-options') + $batch) $Repository
        if ($listed.ExitCode -gt 1) { throw 'Indexed git grep failed on the unmerged stages or the symbolic links. No matching contents were printed.' }
        $text.AddRange([string[]]$listed.Output.Split([char]0, [StringSplitOptions]::RemoveEmptyEntries))
    }
    return ,$text.ToArray()
}

# Read one exact cat-file response at a time. The aggregate batch has no array-size limit; a single text file
# is bounded before allocation. UTF-8 is decoded only after its complete payload arrives, so a split multibyte
# sequence or combining sequence has the same normalization and matching semantics as the range mode.
function Read-IndexedBlobText([IO.Stream]$Stream, [string]$Blob,
        [Threading.CancellationToken]$CancellationToken, [long]$MaximumBlobBytes = 256MB) {
    $headerBytes = [byte[]]::new(128)
    $single = [byte[]]::new(1)
    $headerLength = 0
    while ($true) {
        $read = $Stream.ReadAsync($single, 0, 1, $CancellationToken).GetAwaiter().GetResult()
        if ($read -ne 1) { throw 'Could not read an indexed text file header. No matching contents were printed.' }
        if ($single[0] -eq 10) { break }
        if ($headerLength -eq $headerBytes.Length -or $single[0] -gt 127) {
            throw 'An indexed text file header was invalid. No matching contents were printed.'
        }
        $headerBytes[$headerLength++] = $single[0]
    }
    $header = [Text.Encoding]::ASCII.GetString($headerBytes, 0, $headerLength).Split(' ')
    $size = 0L
    if ($header.Count -ne 3 -or $header[0] -cne $Blob -or $header[1] -cne 'blob' -or
        $header[2] -cnotmatch '^(0|[1-9][0-9]*)$' -or
        -not [long]::TryParse($header[2], [Globalization.NumberStyles]::None,
            [Globalization.CultureInfo]::InvariantCulture, [ref]$size)) {
        throw 'An indexed text file header was invalid. No matching contents were printed.'
    }
    if ($size -gt $MaximumBlobBytes -or $size -gt [int]::MaxValue) {
        throw 'An indexed text file exceeds the privacy check per-file limit. No matching contents were printed.'
    }
    $bytes = [byte[]]::new([int]$size)
    $position = 0
    while ($position -lt $bytes.Length) {
        $read = $Stream.ReadAsync($bytes, $position, [Math]::Min(65536, $bytes.Length - $position),
            $CancellationToken).GetAwaiter().GetResult()
        if ($read -eq 0) { throw 'An indexed text file payload was incomplete. No matching contents were printed.' }
        $position += $read
    }
    if ($Stream.ReadAsync($single, 0, 1, $CancellationToken).GetAwaiter().GetResult() -ne 1 -or $single[0] -ne 10) {
        throw 'An indexed text file terminator was invalid. No matching contents were printed.'
    }
    return ([Text.UTF8Encoding]::new($false, $false)).GetString($bytes)
}

function Get-MatchingIndexedBlobs([string[]]$Blobs, [psobject]$Needles, [string]$Repository) {
    $start = [Diagnostics.ProcessStartInfo]::new('git')
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in @('-c', 'core.fsmonitor=false', '-C', $Repository, 'cat-file', '--batch')) {
        $start.ArgumentList.Add($argument)
    }
    return ,(Invoke-IndexedBlobProcess $start $Blobs $Needles)
}

# The process I/O has its own boundary so the self-test can exercise real failed and blocked children without
# substituting Git behavior or waiting a full production deadline. Production always uses the 60-second default.
function Invoke-IndexedBlobProcess([Diagnostics.ProcessStartInfo]$Start, [string[]]$Blobs, [psobject]$Needles,
        [ValidateRange(1, 60000)][int]$TimeoutMilliseconds = 60000) {
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $Start
    $deadline = [Threading.CancellationTokenSource]::new()
    $started = $false
    $matched = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    try {
        [void]$process.Start()
        $started = $true
        $stderr = $process.StandardError.ReadToEndAsync()
        foreach ($blob in $Blobs) {
            # One request, then one response: stdin cannot fill while stdout waits to be drained.
            $request = [Text.Encoding]::ASCII.GetBytes($blob + "`n")
            $deadline.CancelAfter($TimeoutMilliseconds)
            [void]$process.StandardInput.BaseStream.WriteAsync($request, 0, $request.Length, $deadline.Token).GetAwaiter().GetResult()
            [void]$process.StandardInput.BaseStream.FlushAsync($deadline.Token).GetAwaiter().GetResult()
            $text = Read-IndexedBlobText $process.StandardOutput.BaseStream $blob $deadline.Token
            # Git has delivered the complete frame. Matching it can be CPU-bound on a busy host.
            $deadline.CancelAfter([Threading.Timeout]::Infinite)
            if (Test-PrivacyText $text $Needles) { [void]$matched.Add($blob) }
            $text = $null
        }
        # EOF, the exit status and the stderr drain share one fresh shutdown deadline.
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $deadline.CancelAfter($TimeoutMilliseconds)
        $process.StandardInput.Close()
        $extra = [byte[]]::new(1)
        if ($process.StandardOutput.BaseStream.ReadAsync($extra, 0, 1, $deadline.Token).GetAwaiter().GetResult() -ne 0) {
            throw 'Unexpected indexed text file response data. No matching contents were printed.'
        }
        if (-not $process.WaitForExit([int][Math]::Max(1, $TimeoutMilliseconds - $timer.ElapsedMilliseconds))) {
            throw 'The privacy check exceeded its 60-second git bound.'
        }
        $stderr.Wait($deadline.Token)
        if ($process.ExitCode -ne 0) { throw 'Could not read the indexed text files. No matching contents were printed.' }
    }
    catch {
        if ($deadline.IsCancellationRequested) { throw 'The privacy check exceeded its 60-second git bound.' }
        throw
    }
    finally {
        if ($started -and -not $process.HasExited) {
            $process.Kill()
            if (-not $process.WaitForExit(5000)) { throw 'The privacy check could not stop its owned Git child.' }
        }
        $deadline.Dispose()
        $process.Dispose()
    }
    return ,$matched
}

function Get-IndexPrivacyFindings([psobject]$Needles, [string]$Repository = $repoRoot) {
    $protected = Get-IndexedProtectedPaths $Repository
    if (@($protected).Count -gt 0) {
        return [pscustomobject]@{ Protected = $protected; Scanned = $false; Matched = $false; Offenders = @() }
    }
    $grep = Get-IndexedPrivacyOffenders $Needles $Repository
    return [pscustomobject]@{ Protected = @(); Scanned = $true; Matched = $grep.Matched; Offenders = $grep.Offenders }
}

# ---- lane bl/e ----
# COMMITTED MODULE ZIPS, READ AS BINARIES (N-bd-w13-contracts-1-02). git grep -I calls a zip binary and skips it, a zip's
# DLLs keep their text deflated, and an embedded PDB is deflated again inside the DLL, so an identifier or a profile path
# inside a published module binary passed every text read here; the build-identity scan (packaging\EmbeddedPortablePdb.ps1)
# reads the same bytes but only for profile and UNC paths, never for these configured identifiers. Each modules-dist/*.zip
# in the index is read from its blob, and every entry that is one of this repository's assemblies (the same set the
# freshness check judges: each tracked project's AssemblyName, else its file name) is read as its bytes and as each
# embedded PDB inflated, each as Latin-1 and as UTF-16 at both alignments, through Test-PrivacyText. An offender is named by
# zip and entry, never by what matched. Fail closed: a blob or an assembly that cannot be read stops the check.
. (Join-Path $repoRoot 'packaging\EmbeddedPortablePdb.ps1')

function Read-IndexedBlobBytes([string]$Blob, [string]$Repository) {
    $start = [Diagnostics.ProcessStartInfo]::new('git')
    $start.UseShellExecute = $false; $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
    foreach ($argument in @('-c', 'core.fsmonitor=false', '-C', $Repository, 'cat-file', 'blob', $Blob)) { $start.ArgumentList.Add($argument) }
    # Through the one bounded boundary, its reads included: the copy and the stderr read after WaitForExit had no bound.
    $done = Invoke-IndexedGitProcess $start -Bytes
    if ($done.ExitCode -ne 0) { throw 'A committed module zip could not be read. No module binary was judged.' }
    return ,$done.Output
}

# Every tracked project, read from the SAME index as the packages (Codex's round-2 review, c85e1e74): its assembly file name
# (AssemblyName, else the project's file name) and, for a project directly under modules\<Folder>\, that folder, which names
# the package modules-dist\<folder>.zip. Read from the working tree, an unstaged rename could drop a staged assembly from
# the scan while another assembly kept the check green.
function Get-IndexedProjectAssemblies([string]$Repository) {
    $listed = Invoke-IndexedGit @('ls-files', '-s', '-z', '--', '*.csproj') $Repository
    if ($listed.ExitCode -ne 0) { throw 'Could not list the project files. No module binary was judged.' }
    $projects = New-Object 'Collections.Generic.List[object]'
    foreach ($record in $listed.Output.Split([char]0, [StringSplitOptions]::RemoveEmptyEntries)) {
        $tab = $record.IndexOf("`t")
        $fields = $record.Substring(0, $tab).Split(' ')
        $path = $record.Substring($tab + 1)
        if ($fields[2] -cne '0') { throw ('An unmerged project file cannot name its assembly: ' + $path + '. No module binary was judged.') }
        $text = [Text.UTF8Encoding]::new($false, $true).GetString((Read-IndexedBlobBytes $fields[1] $Repository)).TrimStart([char]0xFEFF)
        $match = [regex]::Match([regex]::Replace($text, '(?s)<!--.*?-->', ''), '<AssemblyName>\s*([^<\s]+)\s*</AssemblyName>')
        $name = if ($match.Success) { $match.Groups[1].Value } else { [IO.Path]::GetFileNameWithoutExtension($path) }
        $segments = $path.Split('/')
        $folder = if ($segments.Count -eq 3 -and $segments[0] -ceq 'modules') { $segments[1] } else { '' }
        foreach ($file in @(($name + '.dll'), ($name + '.exe'))) {
            $projects.Add([pscustomobject]@{ Folder = $folder; Assembly = $file })
        }
    }
    return $projects.ToArray()
}

# The texts one assembly's bytes hold: the bytes as Latin-1, as UTF-16 at both alignments and as UTF-8 (an accented letter is
# two bytes there); then for each embedded PDB, the same four views of the inflated PDB, every document name DECODED (its
# UTF-8 components joined by the separator, so a path stored in segments is whole again). Codex's round-2 review found the
# byte views blind to an accented identifier in a document component and to a profile path stored as a segmented document
# name; the byte views stay for everything else (a custom debug record's value is read by the PDB's own UTF-8 and UTF-16
# views, so it needs no decoder of its own).
function Get-AssemblyPrivacyTexts([byte[]]$Bytes) {
    $texts = New-Object 'Collections.Generic.List[string]'
    $addViews = {
        param([byte[]]$Blob)
        foreach ($view in @(Get-ByteTextViews -Bytes $Blob)) { $texts.Add($view.Text) }
        $texts.Add([Text.Encoding]::UTF8.GetString($Blob))
    }
    & $addViews $Bytes
    $content = Get-EmbeddedPortablePdbContent -Image $Bytes
    foreach ($pdb in @($content.Pdbs)) { & $addViews ([byte[]]$pdb) }
    if (@($content.DocumentNames).Count -gt 0) { $texts.Add((@($content.DocumentNames) -join "`n")) }
    return $texts.ToArray()
}

# The entries of one zip's bytes whose name is in OurNames and whose texts hold a needle (Hits), and the names of every entry
# of ours that was read (Judged), so coverage is checked per package and a reader that went blind cannot pass in silence.
function Find-ZipBinaryPrivacyHits([byte[]]$ZipBytes, [string[]]$OurNames, [psobject]$Needles) {
    $hits = New-Object 'Collections.Generic.List[string]'
    $judged = New-Object 'Collections.Generic.List[string]'
    $archive = [IO.Compression.ZipArchive]::new([IO.MemoryStream]::new($ZipBytes), [IO.Compression.ZipArchiveMode]::Read)
    try {
        foreach ($entry in $archive.Entries) {
            if (@($OurNames | Where-Object { $_ -ieq $entry.Name }).Count -eq 0) { continue }
            $stream = $entry.Open()
            $memory = [IO.MemoryStream]::new()
            try { $stream.CopyTo($memory) } finally { $stream.Dispose() }
            $judged.Add($entry.Name)
            foreach ($text in @(Get-AssemblyPrivacyTexts $memory.ToArray())) {
                if (Test-PrivacyText $text $Needles) { $hits.Add($entry.FullName); break }
            }
        }
    }
    finally { $archive.Dispose() }
    return [pscustomobject]@{ Hits = $hits.ToArray(); Judged = $judged.ToArray() }
}

# Per-package coverage: modules-dist\<id>.zip must hold its own module's assembly (the project directly under modules\<id>\,
# matched case-insensitively) and ModuleKit, and every package must have such a project. One sentence per gap.
function Get-ModuleZipCoverageFaults([string]$ZipPath, [string[]]$Judged, [object[]]$Projects) {
    $faults = New-Object 'Collections.Generic.List[string]'
    $id = [IO.Path]::GetFileNameWithoutExtension($ZipPath)
    $own = @($Projects | Where-Object { $_.Folder -ieq $id -and $_.Assembly -like '*.dll' } | ForEach-Object { $_.Assembly })
    if ($own.Count -eq 0) { $faults.Add($ZipPath + ': no project under modules\' + $id + '\ names its assembly') }
    foreach ($required in @($own) + @('DesktopAICompanion.ModuleKit.dll')) {
        if (@($Judged | Where-Object { $_ -ieq $required }).Count -eq 0) { $faults.Add($ZipPath + ': ' + $required + ' was not read from it') }
    }
    return $faults.ToArray()
}

# THE PACKAGES THAT SHIP (Codex's round-3 review, 4ff79e4a): modules-dist\modules.json, read from the same index as the
# zips, lists every module the host offers, and each must have its committed modules-dist\<id>.zip, so a whole missing
# package is named, not only a missing entry inside a present one. Not one merged entry, or an empty list, is refused.
function Get-IndexedModuleInventory([string]$Repository) {
    $listed = Invoke-IndexedGit @('ls-files', '-s', '-z', '--', 'modules-dist/modules.json') $Repository
    if ($listed.ExitCode -ne 0) { throw 'Could not list modules-dist/modules.json. No module binary was judged.' }
    $records = @($listed.Output.Split([char]0, [StringSplitOptions]::RemoveEmptyEntries))
    if ($records.Count -ne 1 -or $records[0].Substring(0, $records[0].IndexOf("`t")).Split(' ')[2] -cne '0') {
        throw ('modules-dist/modules.json is not one merged entry in the index (' + $records.Count + ' found), so the packages ' +
               'that ship are unknown. No module binary was judged.')
    }
    $inventoryBlob = $records[0].Substring(0, $records[0].IndexOf("`t")).Split(' ')[1]
    $inventoryText = [Text.UTF8Encoding]::new($false, $true).GetString((Read-IndexedBlobBytes $inventoryBlob $Repository)).TrimStart([char]0xFEFF)
    $ids = @(@(($inventoryText | ConvertFrom-Json).modules) | ForEach-Object { [string]$_.id } | Where-Object { $_.Length -gt 0 })
    if ($ids.Count -eq 0) { throw 'modules-dist/modules.json lists no module, so the packages that ship are unknown. No module binary was judged.' }
    return $ids
}

function Get-ModuleZipPrivacyOffenders([psobject]$Needles, [string]$Repository = $repoRoot) {
    $inventory = @(Get-IndexedModuleInventory $Repository)
    $projects = @(Get-IndexedProjectAssemblies $Repository)
    $ours = @($projects | ForEach-Object { $_.Assembly } | Select-Object -Unique)
    if ($ours.Count -eq 0) { throw 'No tracked project names an assembly, so the module zip scan would judge nothing.' }
    $listed = Invoke-IndexedGit @('ls-files', '-s', '-z', '--', 'modules-dist/*.zip') $Repository
    if ($listed.ExitCode -ne 0) { throw 'Could not list the committed module zips. No module binary was judged.' }
    $offenders = New-Object 'Collections.Generic.List[string]'
    $coverage = New-Object 'Collections.Generic.List[string]'
    $zips = 0
    $judged = 0
    # Every index record the pathspec lists is scanned (nested paths and every stage included, so nothing listed goes
    # unread), and each is kept with its exact path and stage for the inventory below.
    $zipRecords = New-Object 'Collections.Generic.List[object]'
    foreach ($record in $listed.Output.Split([char]0, [StringSplitOptions]::RemoveEmptyEntries)) {
        $tab = $record.IndexOf("`t")
        $entry = $record.Substring(0, $tab).Split(' ')
        $path = $record.Substring($tab + 1)
        $zips++
        $zipRecords.Add([pscustomobject]@{ Path = $path; Stage = $entry[2] })
        $found = Find-ZipBinaryPrivacyHits (Read-IndexedBlobBytes $entry[1] $Repository) $ours $Needles
        $judged += @($found.Judged).Count
        foreach ($hit in @($found.Hits)) { $offenders.Add($path + ' -> ' + $hit) }
        foreach ($fault in @(Get-ModuleZipCoverageFaults $path @($found.Judged) $projects)) { $coverage.Add($fault) }
    }
    # NOTHING READ is its own refusal (restored from 16900edf; Codex's round-3 review): no zip, or not one assembly judged.
    if ($zips -eq 0 -or $judged -eq 0) {
        throw ('Coverage narrowed silently: no committed module zip was read, or not one assembly of this repository in one (' +
               $zips + ' zip(s), ' + $judged + ' assembly file(s) judged), while modules-dist/modules.json lists ' + $inventory.Count + '.')
    }
    # A listed package is satisfied only by ONE stage-0 entry at exactly modules-dist/<id>.zip (Codex's review d6cc3f1d): the
    # pathspec also matches nested paths, and a basename match let modules-dist/archive/kit.zip alone, or a sole stage-2
    # modules-dist/kit.zip, stand for kit.zip.
    foreach ($id in $inventory) {
        $expected = 'modules-dist/' + $id + '.zip'
        $atPath = @($zipRecords | Where-Object { $_.Path -ceq $expected })
        if ($atPath.Count -eq 0) {
            $coverage.Add($expected + ': listed in modules-dist/modules.json, not committed')
        }
        elseif ($atPath.Count -ne 1 -or $atPath[0].Stage -cne '0') {
            $coverage.Add($expected + ': ' + $atPath.Count + ' index ' + $(if ($atPath.Count -eq 1) { 'entry' } else { 'entries' }) + ' at stage ' +
                          (@($atPath | ForEach-Object { $_.Stage }) -join ',') + ', not one merged entry')
        }
    }
    if ($coverage.Count -gt 0) {
        throw ('Coverage narrowed silently: the module zip scan did not read every package''s own assemblies -- ' + ($coverage -join '; '))
    }
    return [pscustomobject]@{ Zips = $zips; Judged = $judged; Offenders = $offenders.ToArray() }
}

# Every fixture root holds this marker file, which only this script writes (N-bd-w12-review-06). The run that made the
# root keeps it open, shared for deletion alone, until the root is gone; a later run removes a root that holds the marker
# once it can open the marker the same way, which the open claim of a live run refuses (and a run that was killed, or a
# mutant of this script that skipped its removal, releases with its process). A root without the marker is never removed.
$script:PrivacyFixtureMarker = '.privacy-selftest-fixture'

# The self-test's fixture root under Parent, claimed by its marker, with every folder this run had to create for it,
# deepest first (N-bd-w11-tests-scripts-1-03). The root is new on every run; its build\privacy-selftest parent, and build
# itself, may already be there. What earlier runs left under Parent is cleared first (N-bd-w12-review-06), here rather
# than at the call site, so the synthetic cases below run the same path as the real fixture. The record is taken before
# anything is created, so Remove-PrivacyFixtureRoot never takes a folder above the parent that was already there.
function New-PrivacyFixtureRoot([string]$Parent) {
    Clear-StalePrivacyFixtures $Parent
    $root = Join-Path $Parent ([Guid]::NewGuid().ToString('N'))
    $created = New-Object 'Collections.Generic.List[string]'
    for ($dir = $root; $dir -and -not [IO.Directory]::Exists($dir); $dir = [IO.Path]::GetDirectoryName($dir)) { $created.Add($dir) }
    [void][IO.Directory]::CreateDirectory($root)
    $claim = [IO.FileStream]::new((Join-Path $root $script:PrivacyFixtureMarker), [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::Delete)
    $note = [Text.Encoding]::ASCII.GetBytes("A fixture root of tests/Test-PublicCommitPrivacy.ps1 -SelfTest. A later run removes it once no run holds this file open.`n")
    $claim.Write($note, 0, $note.Length)
    $claim.Flush()
    return [pscustomobject]@{ Root = $root; Parent = [IO.Path]::GetDirectoryName($root); Created = $created.ToArray(); Claim = $claim; Removed = $false
        Waited = [TimeSpan]::Zero; RemovalError = $null }
}

# Removes everything inside Path, deepest first, except the top-level entry named Keep. A reparse point is removed as a
# link and never entered, so a junction or symbolic link inside a fixture root cannot take what it points at. Anything
# else is made writable first, as git writes its objects read-only.
function Remove-PrivacyFixtureContents([string]$Path, [string]$Keep = '') {
    foreach ($entry in [IO.DirectoryInfo]::new($Path).GetFileSystemInfos()) {
        if ($entry.Name -ceq $Keep) { continue }
        if (-not ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReadOnly) { $entry.Attributes = $entry.Attributes -bxor [IO.FileAttributes]::ReadOnly }
            if ($entry -is [IO.DirectoryInfo]) { Remove-PrivacyFixtureContents $entry.FullName }
        }
        $entry.Delete()
    }
}

# How long a fixture removal waits for another process to let go of what it is deleting (Remove-ClaimedPrivacyFixture).
$script:PrivacyFixturePatience = [TimeSpan]::FromSeconds(15)

# Removes a fixture root whose marker the caller holds open as Claim: the contents, then the marker, then the root. The
# marker is deleted while the claim is still open (it is shared for deletion), so no other run can claim the root between
# this run's last use of it and its removal. Returns how long it waited for another process, zero when it did not.
# The contents wait out another process for up to PrivacyFixturePatience (wave-14 review). An editor open on a folder
# above the checkout found each synthetic repository as it appeared, and its git integration ran git with that repository
# as the working directory, which refuses the folder's deletion with a sharing violation; git writing a lock file in the
# meantime leaves a folder not empty. With VS Code open on the parent workspace two runs in three failed so, after every
# case had passed. Each try lists what is left again, as a lock file can appear after the listing. Only a sharing or lock
# violation and a folder not empty wait; anything else fails at once, as before. A hold that outlasts the patience fails
# as an IOException naming the cause, and the root keeps its marker for the next run's sweep. Rejected: keeping the
# repositories out of an editor's reach (a git folder not named .git) would change how every fixture command finds its
# repository, and a slow editor would still meet the rest of the fixture.
function Remove-ClaimedPrivacyFixture([string]$Root, [IO.FileStream]$Claim) {
    $waited = [Diagnostics.Stopwatch]::new()
    try {
        for ($pause = 50; ; $pause = [Math]::Min(2 * $pause, 400)) {
            try { Remove-PrivacyFixtureContents $Root $script:PrivacyFixtureMarker; break }
            catch [IO.IOException] {
                # ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION and ERROR_DIR_NOT_EMPTY, in the HRESULT's low word.
                $cause = $_.Exception.GetBaseException()
                if (($cause.HResult -band 0xFFFF) -notin @(32, 33, 145)) { throw }
                if ($waited.Elapsed -ge $script:PrivacyFixturePatience) {
                    throw [IO.IOException]::new(('Another process kept part of the fixture root ' + $Root + ' in use for ' +
                        [Math]::Round($waited.Elapsed.TotalSeconds, 1) + ' s, so it stays, marked, for the next run to remove (an ' +
                        'editor whose git integration opened a synthetic repository there, usually): ' + $cause.Message), $cause)
                }
                $waited.Start()
                Start-Sleep -Milliseconds $pause
            }
        }
        [IO.File]::Delete($Claim.Name)
    } finally { $Claim.Dispose() }
    [IO.Directory]::Delete($Root, $false)
    return $waited.Elapsed
}

# Removes the fixture roots earlier runs left under Parent (N-bd-w12-review-06): a run that was killed, or a firing mutant
# that skipped the removal, left its whole root there, one more per harness run, and no later run took any back. A folder
# goes only when it is no reparse point, holds the marker, and that marker can be claimed; a live run's root, a folder
# without the marker and a link stay, and so does a root whose removal fails here (it is counted in the line after the
# summary). New-PrivacyFixtureRoot runs it before it makes its own root.
function Clear-StalePrivacyFixtures([string]$Parent) {
    # A missing parent has nothing to clear. Caught rather than tested first (N-bd-w13-review-08): another run can delete
    # the emptied parent between a test and the listing, and a junction whose target is gone passes Directory.Exists and
    # then fails the listing the same way, both as an uncaught DirectoryNotFoundException.
    try { $dirs = [IO.DirectoryInfo]::new($Parent).GetDirectories() } catch [IO.DirectoryNotFoundException] { return }
    foreach ($dir in $dirs) {
        if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
        $marker = Join-Path $dir.FullName $script:PrivacyFixtureMarker
        if (-not [IO.File]::Exists($marker)) { continue }
        try { $claim = [IO.FileStream]::new($marker, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Delete) }
        catch [IO.IOException], [UnauthorizedAccessException] { continue }
        try { [void](Remove-ClaimedPrivacyFixture $dir.FullName $claim) } catch [IO.IOException], [UnauthorizedAccessException] { continue }
    }
}

# Removes the fixture root, then its build\privacy-selftest parent once that is empty, whoever made it, since that folder
# is this script's alone (N-bd-w12-review-06: one that was already there used to stay, so a leftover never cleared), then
# each folder above the parent that this run created, deepest first, once it is empty; a folder above it that was
# already there stays. Each delete is not recursive, so a parent that another run's fixture is still inside refuses it
# and stays, with everything above it; testing for emptiness first instead would race that run between the test and the
# delete. A junction or symbolic link is never deleted, and everything above it stays (N-bd-w13-review-08): a
# non-recursive delete of a link removes the link however full its target is, so a build\privacy-selftest junction went
# while another run's fixture lived in its target, and that run lost the path to it. A link is someone's redirection of
# the folder, not this script's folder.
# A root that cannot be removed is recorded as RemovalError, never thrown, and everything above it stays (wave-14 review):
# the real fixture is removed in a finally, where a thrown removal error replaced the verdict of the case that failed, so a
# firing mutant reported the removal instead of its case. The self-test reports RemovalError itself.
function Remove-PrivacyFixtureRoot([psobject]$Fixture) {
    $Fixture.Removed = $true
    if ([IO.Directory]::Exists($Fixture.Root)) {
        try { $Fixture.Waited = Remove-ClaimedPrivacyFixture $Fixture.Root $Fixture.Claim }
        catch [IO.IOException], [UnauthorizedAccessException] { $Fixture.RemovalError = $_.Exception.Message; return }
    } else { $Fixture.Claim.Dispose() }
    $above = @($Fixture.Created | Where-Object { $_.Length -lt $Fixture.Parent.Length })
    foreach ($dir in @($Fixture.Parent) + $above) {
        if (-not [IO.Directory]::Exists($dir)) { continue }
        if (Test-PrivacyReparsePoint $dir) { return }
        try { [IO.Directory]::Delete($dir, $false) } catch [IO.IOException], [UnauthorizedAccessException] { return }
    }
}

# True when Path is a junction or symbolic link, a dangling one included. DirectoryInfo reads its state once, so Exists
# and Attributes describe the same moment; a missing path reports every attribute bit set, which is why Exists comes first.
function Test-PrivacyReparsePoint([string]$Path) {
    $info = [IO.DirectoryInfo]::new($Path)
    return ($info.Exists -and [bool]($info.Attributes -band [IO.FileAttributes]::ReparsePoint))
}

# What a removed fixture left that it owns: its root, or an emptied folder among its parent and the folders above it that
# the run made. A junction or symbolic link is not counted (N-bd-w13-review-08): Remove-PrivacyFixtureRoot never deletes
# one, so a build\privacy-selftest junction whose target the run left empty stays, as it must.
function Get-PrivacyFixtureLeftovers([psobject]$Fixture) {
    $left = @(@($Fixture.Root) | Where-Object { [IO.Directory]::Exists($_) })
    $left += @(@($Fixture.Parent) + @($Fixture.Created) | Where-Object {
        -not (Test-PrivacyReparsePoint $_) -and (Get-PrivacyFolderEntryCount $_) -eq 0 })
    return $left
}

# How many entries the folder holds, or -1 once it is gone. Caught rather than tested first (wave-14 review, as
# N-bd-w13-review-08 did for the clearing): when two runs overlap, the other one can delete an emptied
# build\privacy-selftest between a test and the listing, which threw after every case of this run had passed.
function Get-PrivacyFolderEntryCount([string]$Path) {
    try { return @([IO.Directory]::GetFileSystemEntries($Path)).Count } catch [IO.DirectoryNotFoundException] { return -1 }
}

# The line after the summary when the build\privacy-selftest folder stays, or nothing once it is gone.
function Get-PrivacyFixtureParentNote([psobject]$Fixture) {
    if (Test-PrivacyReparsePoint $Fixture.Parent) {
        return 'Its build\privacy-selftest folder stays: it is a junction or symbolic link, which the self-test never removes.'
    }
    $entries = Get-PrivacyFolderEntryCount $Fixture.Parent
    if ($entries -lt 0) { return $null }
    return ('Its build\privacy-selftest folder stays: it holds ' + $entries +
        ' item(s) this run did not remove (a fixture another run still holds, anything without the fixture marker, or a fixture whose removal failed).')
}

if ($SelfTest) {
    $syntheticRemovalErrors = [Collections.Generic.List[string]]::new()
    function Remove-SyntheticPrivacyFixture([psobject]$Fixture, [string]$Name) {
        try {
            Remove-PrivacyFixtureRoot $Fixture
            $problem = $Fixture.RemovalError
        } catch { $problem = $_.Exception.Message }
        if ($problem) {
            $syntheticRemovalErrors.Add('Public privacy fixture self-test failed: synthetic removal of ' + $Name + ' failed: ' + $problem)
        }
    }
    function Assert-SyntheticPrivacyRemovals {
        if ($syntheticRemovalErrors.Count) {
            throw ($syntheticRemovalErrors -join [Environment]::NewLine)
        }
    }
    $count = 0
    # Exercise the script binder itself. The invalid revision stops a mutant before Git reads anything.
    foreach ($case in @(
        @{ Arguments = @{ Identifier = @('ExampleAlpha,ExampleBeta') }; Tail = @(); Diagnostic = 'Comma in -Identifier. Pass the distinctive part without the comma.*'; Label = 'a collapsed identifier list' },
        @{ Arguments = @{ Identifier = @('ExampleAlpha', 'ExampleBeta,ExampleGamma', 'ExampleDelta') }; Tail = @(); Diagnostic = 'Comma in -Identifier. Pass the distinctive part without the comma.*'; Label = 'a comma inside an identifier array' },
        @{ Arguments = @{ EmployerName = 'ExampleAlpha,ExampleBeta' }; Tail = @(); Diagnostic = 'Comma in -EmployerName. Pass the distinctive part without the comma.*'; Label = 'a collapsed employer list' },
        @{ Arguments = @{ Identifier = @('ExampleAlpha') }; Tail = @('ExampleExtra'); Diagnostic = 'Unexpected privacy-check argument.*'; Label = 'an unbound argument' }
    )) {
        $tail = $case.Tail
        $arguments = $case.Arguments
        $diagnostic = ''
        try { & $PSCommandPath @arguments -Range ':invalid:' @tail }
        catch { $diagnostic = $_.Exception.Message }
        if ($diagnostic -notlike $case.Diagnostic -or $diagnostic.Contains('Example')) {
            throw ('Public privacy invocation self-test failed: ' + $case.Label + '.')
        }
        $count++
    }
    foreach ($case in @(
        @('nested/config.env', 'W01'), @('nested/.ENV.local', 'W02'), @('.npmrc', 'W03'),
        @('nested/.GIT/credentials', 'W04'), @('nested/CERT.PEM', 'W05'), @('nested/test.KEY', 'W06'),
        @('nested/test.p12', 'W07'), @('nested/test.pfx', 'W08'), @('nested/test.keystore', 'W09'),
        @('nested/PrivateKeyFixture/source.cs', 'W10'), @('nested/test.key/source.cs', 'W06'),
        @('nested\.env.settings', 'W02'), @('nested/test.key. ', 'W06'), @('nested/test.key:stream', 'W06'),
        @('nested/.npmrc/child.txt', 'W03'), @('nested/.git/credentials/child.txt', 'W04'),
        @('src/Worker.cs', ''), @('docs/credential-policy.md', ''), @('src/KeyPolicy.cs', '')
    )) {
        if ([string](Get-ProtectedPattern $case[0]) -cne $case[1]) { throw 'Public privacy path-policy self-test failed.' }
        $count++
    }
    # Identifier sources: OneDrive is optional once the run names an identifier.
    foreach ($case in @(
        @(@('Contoso'), '', '', 'Contoso', 'an explicit identifier without OneDrive'),
        @(@(), 'Contoso', '', 'Contoso', 'an employer name without OneDrive'),
        @(@(), '', 'C:\Synthetic\OneDrive - Contoso Ltd', 'OneDrive - Contoso Ltd|Contoso Ltd', 'the employer a business OneDrive names'),
        @(@('Fabrikam'), '', 'C:\Synthetic\OneDrive Work', 'Fabrikam|OneDrive Work', 'an identifier beside an unnamed OneDrive'),
        @(@(), '', '', 'THROWS', 'nothing to refuse'),
        @(@(), '', 'C:\Synthetic\OneDrive Work', 'THROWS', 'an unnamed OneDrive and no identifier')
    )) {
        try { $got = (Get-PrivacyIdentifiers $case[0] $case[1] $case[2]) -join '|' } catch { $got = 'THROWS' }
        if ($got -cne $case[3]) { throw ('Public privacy identifier self-test failed: ' + $case[4] + '.') }
        $count++
    }
    # Matchers, with synthetic identifiers only, never a real account's (a range scan of this file
    # would rightly report one): a profile name matches as a profile path, never as a bare word.
    $needles = Get-PrivacyNeedles @('Contoso') 'ExampleProfile'
    foreach ($case in @(
        @('C:\Users\ExampleProfile\AppData\Local\file.txt', $true, 'a Windows profile path'),
        @('/c/Users/exampleprofile/source', $true, 'a POSIX profile path, any case'),
        @('"C:\\Users\\ExampleProfile\\AppData"', $true, 'an escaped profile path in a string literal'),
        # The profile root itself, where the name ends the path (Codex review 2026-11-02): every form used to pass.
        @('cache=C:\Users\ExampleProfile', $true, 'a Windows profile root at the end of the line'),
        @('"C:\Users\ExampleProfile"', $true, 'a quoted Windows profile root'),
        @('home is /c/Users/EXAMPLEPROFILE', $true, 'a POSIX profile root at the end of the line, any case'),
        @('"C:\\Users\\ExampleProfile"', $true, 'a quoted escaped profile root'),
        @('cd /Users/ExampleProfile && ls', $true, 'a profile root before a space'),
        @(('C:\Users\ExampleProfile' + "`r"), $true, 'a profile root before a carriage return'),
        @('The cache is under C:\Users\ExampleProfile.', $true, 'a profile root ending a sentence'),
        @('Run as ExampleProfile, then open the ExampleProfile panel.', $false, 'the bare user name'),
        @('open the panel as "ExampleProfile"', $false, 'the bare user name, quoted at the end of the line'),
        @('C:\Users\ExampleProfiles\file.txt', $false, 'a longer name sharing the prefix'),
        @('"C:\Users\ExampleProfiles"', $false, 'a longer name sharing the prefix, as a quoted root'),
        @('/c/Users/ExampleProfile.Old/cache', $false, 'a dotted longer name sharing the prefix'),
        # A longer name in any script is still a longer name (Codex recheck 2026-11-02): these all used to match.
        @(('C:\Users\ExampleProfile' + [char]0x00E9), $false, 'a longer name ending in an accented letter'),
        @(('/c/Users/ExampleProfile' + [char]0x5F20 + '/cache'), $false, 'a longer name ending in a CJK letter'),
        @(('"C:\Users\ExampleProfile' + [char]0x0301 + '"'), $false, 'a longer name ending in a combining mark'),
        @(('C:\Users\ExampleProfile' + [char]0x0663), $false, 'a longer name ending in a non-ASCII digit'),
        # Outside the Basic Multilingual Plane the next character is a surrogate pair (N-codex-1102-01): a letter there
        # continues the name, which the lookahead alone let end it. WITNESS: a symbol there still ends it.
        @(('C:\Users\ExampleProfile' + [char]::ConvertFromUtf32(0x10400)), $false, 'a longer name ending in a letter outside the Basic Multilingual Plane'),
        @(('"/c/Users/ExampleProfile' + [char]::ConvertFromUtf32(0x1D7CE) + '"'), $false, 'a longer name ending in a digit outside the Basic Multilingual Plane'),
        @(('C:\Users\ExampleProfile' + [char]::ConvertFromUtf32(0x1F600)), $true, 'a profile root before a symbol outside the Basic Multilingual Plane'),
        @(('C:\Users\ExampleProfile.' + [char]::ConvertFromUtf32(0x10400)), $false, 'a dotted longer name ending in a supplementary letter'),
        @('Built for CONTOSO by its team', $true, 'an explicit identifier, any case'),
        # Composing must not lose what the text as given matched: the o and the mark compose into one letter.
        @(('Built for Contoso' + [char]0x0301 + ' by its team'), $true, 'an explicit identifier followed by a combining mark'),
        @('nothing here identifies anyone', $false, 'unrelated text')
    )) {
        if ((Test-PrivacyText $case[0] $needles) -ne $case[1]) { throw ('Public privacy matcher self-test failed: ' + $case[2] + '.') }
        $count++
    }
    # A user name outside ASCII: its other case is the same profile, and a longer name in any script is not.
    $accentName = 'L' + [char]0x00E9 + 'a'
    $accentNeedles = Get-PrivacyNeedles @('Fabrikam') $accentName
    foreach ($case in @(
        @(('C:\Users\' + $accentName), $true, 'a non-ASCII profile root'),
        @(('C:\Users\L' + [char]0x00C9 + 'A'), $true, 'a non-ASCII profile root in another case'),
        @(('/c/Users/' + $accentName + 'x'), $false, 'a longer non-ASCII name ending in an ASCII letter'),
        @(('C:\Users\' + $accentName + [char]0x00E9), $false, 'a longer non-ASCII name ending in an accented letter'),
        # Composed and decomposed spellings are one name (N-codex-1102-01): neither matched the other.
        @(('C:\Users\Le' + [char]0x0301 + 'a'), $true, 'a decomposed spelling of a composed profile name'),
        @(('/c/Users/LE' + [char]0x0301 + 'A/cache'), $true, 'a decomposed spelling of a composed profile name in another case'),
        @(('C:\Users\Le' + [char]0x0301 + 'ax'), $false, 'a longer decomposed name')
    )) {
        if ((Test-PrivacyText $case[0] $accentNeedles) -ne $case[1]) { throw ('Public privacy matcher self-test failed: ' + $case[2] + '.') }
        $count++
    }
    $decomposedSpellingNeedles = Get-PrivacyNeedles @('Fabrik' + 'a' + [char]0x0301 + 'm') ('Le' + [char]0x0301 + 'a')
    foreach ($case in @(
        @(('C:\Users\' + $accentName), $true, 'a composed spelling of a decomposed profile name'),
        @(('C:\Users\Le' + [char]0x0301 + 'a'), $true, 'a decomposed profile name as given'),
        @(('/c/Users/' + $accentName + 'x'), $false, 'a longer composed spelling of a decomposed profile name'),
        @(('Built for Fabrik' + [char]0x00E1 + 'm'), $true, 'a composed spelling of a decomposed identifier'),
        @('Built for Fabrikam', $false, 'the identifier without its accent')
    )) {
        if ((Test-PrivacyText $case[0] $decomposedSpellingNeedles) -ne $case[1]) { throw ('Public privacy matcher self-test failed: ' + $case[2] + '.') }
        $count++
    }
    $decomposedName = 'Le' + [char]0x0301 + 'a'
    $composedIdentifier = 'Syntheti' + [char]0x00E9 + 'c'
    $decomposedIdentifier = 'Synthetie' + [char]0x0301 + 'c'
    $composedNeedles = Get-PrivacyNeedles @($composedIdentifier) $accentName
    $decomposedNeedles = Get-PrivacyNeedles @($decomposedIdentifier) $decomposedName
    foreach ($normalizedNeedles in @($composedNeedles, $decomposedNeedles)) {
        foreach ($normalizedText in @($composedIdentifier, $decomposedIdentifier,
                ('C:\Users\' + $accentName), ('C:\Users\' + $decomposedName))) {
            if (-not (Test-PrivacyText $normalizedText $normalizedNeedles)) {
                throw 'Public privacy NFC self-test failed: canonically equivalent identifiers or profile names did not match.'
            }
            $count++
        }
        if (Test-PrivacyText ('C:\Users\' + $decomposedName + 'x') $normalizedNeedles) {
            throw 'Public privacy NFC self-test failed: normalization matched a different longer profile name.'
        }
        $count++
    }
    # A configured identifier or user name holding a lone surrogate is refused with the fixed diagnostic (N-bd-int-w3-18).
    # WITNESS: SCANNED text holding one is still read, and an identifier inside it is still found.
    foreach ($malformed in @({ Get-PrivacyNeedles @('Synthetic' + [char]0xD800) 'SyntheticProfile' },
                             { Get-PrivacyNeedles @('SyntheticIdentifier') ('Synthetic' + [char]0xD800) })) {
        $refusal = ''
        try { [void](& $malformed) } catch { $refusal = $_.Exception.Message }
        if ($refusal -cne 'The privacy check cannot normalize malformed Unicode text.') {
            throw 'Public privacy Unicode self-test failed: a configured identifier or user name holding a lone surrogate was not refused.'
        }
        $count++
    }
    if (-not (Test-PrivacyText ('Built for Contoso ' + [char]0xD800) (Get-PrivacyNeedles @('Contoso') ''))) {
        throw 'Public privacy Unicode self-test failed: scanned text holding a lone surrogate was no longer read.'
    }
    $count++

    # ---- lane bl/e ----
    # Module zip binaries (N-bd-w13-contracts-1-02; Codex's round-2 review, c85e1e74), on synthetic PE images with an embedded
    # PDB in an in-memory zip: an identifier in the DLL's UTF-16 bytes, an identifier only inside the embedded PDB, a profile
    # path in the DLL bytes, an ACCENTED identifier only in a PDB document name's UTF-8 component, a profile path stored
    # as a SEGMENTED PDB document name (its components are separate blobs, joined only when the name is decoded), an
    # identifier stored UTF-16 inside a PDB record (only the inflated PDB's UTF-16 view reaches it) and an accented identifier
    # in the DLL's own UTF-8 bytes (a namespace name lives there) are each reported by entry; WITNESS a clean image of ours and a dirty one that is not ours are not, and all six of ours are
    # named as judged. Then per-package coverage: a package that does not hold its own module's assembly, or ModuleKit, is
    # named, and one that holds both is not.
    $zipNeedles = Get-PrivacyNeedles @('Contoso', ('Fabrik' + [char]0x00E1 + 'm')) 'SyntheticProfile'
    $zipRecords = @(@{ Kind = $script:CompilationOptionsRecordKind; Text = "language`0C#" })
    $zipMemory = [IO.MemoryStream]::new()
    $zipArchive = [IO.Compression.ZipArchive]::new($zipMemory, [IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        foreach ($zipItem in @(
                @('Bytes.dll', (New-PortablePdbTestImage -Documents @('/_/src/Kit/A.cs') -Records $zipRecords -Utf16Tail 'Built for Contoso')),
                @('Pdb.dll', (New-PortablePdbTestImage -Documents @('/_/src/Contoso/A.cs') -Records $zipRecords)),
                @('Profile.dll', (New-PortablePdbTestImage -Documents @('/_/src/Kit/A.cs') -Records $zipRecords -AsciiTail 'C:\Users\SyntheticProfile\obj')),
                @('Accent.dll', (New-PortablePdbTestImage -Documents @('/_/src/Fabrik' + [char]0x00E1 + 'm/A.cs') -Records $zipRecords)),
                @('Segment.dll', (New-PortablePdbTestImage -Documents @('C:\Users\SyntheticProfile\src\A.cs') -Records $zipRecords)),
                @('Record16.dll', (New-PortablePdbTestImage -Documents @('/_/src/Kit/A.cs') -Records @($zipRecords[0],
                    @{ Kind = [Guid]'7E4D4708-096E-4C5C-AEDA-CB10BA6A740D'; Text = ((@('C', 'o', 'n', 't', 'o', 's', 'o') | ForEach-Object { $_ + [char]0 }) -join '') }))),
                @('Utf8.dll', [byte[]]((New-PortablePdbTestImage -Documents @('/_/src/Kit/A.cs') -Records $zipRecords) +
                    [Text.Encoding]::UTF8.GetBytes('namespace Fabrik' + [char]0x00E1 + 'm'))),
                @('Clean.dll', (New-PortablePdbTestImage -Documents @('/_/src/Kit/A.cs') -Records $zipRecords)),
                @('Theirs.dll', (New-PortablePdbTestImage -Documents @('/_/src/Kit/A.cs') -Records $zipRecords -Utf16Tail 'Built for Contoso')))) {
            $zipStream = $zipArchive.CreateEntry($zipItem[0]).Open()
            try { $zipStream.Write($zipItem[1], 0, $zipItem[1].Length) } finally { $zipStream.Dispose() }
        }
    }
    finally { $zipArchive.Dispose() }
    $zipOurs = @('Bytes.dll', 'Pdb.dll', 'Profile.dll', 'Accent.dll', 'Segment.dll', 'Record16.dll', 'Utf8.dll', 'Clean.dll')
    $zipFound = Find-ZipBinaryPrivacyHits $zipMemory.ToArray() $zipOurs $zipNeedles
    $zipHits = @($zipFound.Hits)
    if (($zipHits -join '|') -cne 'Bytes.dll|Pdb.dll|Profile.dll|Accent.dll|Segment.dll|Record16.dll|Utf8.dll' -or
        (@($zipFound.Judged) -join '|') -cne ($zipOurs -join '|')) {
        throw ('Public privacy module zip self-test failed: the identifier in the DLL bytes, the identifier inside the embedded PDB, ' +
               'the profile path, the accented identifier in a PDB document name, the segmented profile path, the UTF-16 ' +
               'identifier in a PDB record and the UTF-8 identifier in the DLL bytes were not each ' +
               'reported, or a clean or foreign entry was: ' + ($zipHits -join '|') + ' (judged ' + (@($zipFound.Judged) -join '|') + ')')
    }
    $zipProjects = @([pscustomobject]@{ Folder = 'Kit'; Assembly = 'Kit.dll' }, [pscustomobject]@{ Folder = 'Other'; Assembly = 'Other.dll' })
    $zipCovered = @(Get-ModuleZipCoverageFaults 'modules-dist/kit.zip' @('Kit.dll', 'DesktopAICompanion.ModuleKit.dll') $zipProjects)
    $zipMissing = @(Get-ModuleZipCoverageFaults 'modules-dist/kit.zip' @('DesktopAICompanion.ModuleKit.dll') $zipProjects)
    $zipNoKit = @(Get-ModuleZipCoverageFaults 'modules-dist/kit.zip' @('Kit.dll') $zipProjects)
    $zipUnknown = @(Get-ModuleZipCoverageFaults 'modules-dist/nothing.zip' @('Kit.dll', 'DesktopAICompanion.ModuleKit.dll') $zipProjects)
    if ($zipCovered.Count -ne 0 -or $zipMissing.Count -ne 1 -or $zipMissing[0] -notlike '*Kit.dll*' -or $zipNoKit.Count -ne 1 -or
        $zipNoKit[0] -notlike '*DesktopAICompanion.ModuleKit.dll*' -or $zipUnknown.Count -ne 1) {
        throw ('Public privacy module zip self-test failed: per-package coverage did not name exactly a package missing its own ' +
               'assembly, one missing ModuleKit and one with no project (covered ' + $zipCovered.Count + ', missing ' + $zipMissing.Count +
               ', no ModuleKit ' + $zipNoKit.Count + ', unknown ' + $zipUnknown.Count + ')')
    }
    $count += 13
    Write-Host 'PASS: privacy Unicode scalar boundaries and NFC in both directions'
    if (-not ('PrivacyChunkedStream' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
public sealed class PrivacyChunkedStream : MemoryStream {
    private readonly int maximumRead;
    public PrivacyChunkedStream(byte[] value, int maximumRead) : base(value, false) { this.maximumRead = maximumRead; }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        return base.ReadAsync(buffer, offset, Math.Min(count, maximumRead), token);
    }
}
'@
    }
    function Blob-Frame([string]$Value) {
        $payload = [Text.Encoding]::UTF8.GetBytes($Value)
        $header = [Text.Encoding]::ASCII.GetBytes('abc blob ' + $payload.Length + [char]10)
        return ,([byte[]](@($header) + @($payload) + @(10)))
    }
    function Frame-Refuses([string]$Name, [string]$Response, [string]$Expected, [long]$Maximum = 256MB) {
        $stream = [PrivacyChunkedStream]::new([Text.Encoding]::UTF8.GetBytes($Response), 1)
        $refusal = ''
        try { [void](Read-IndexedBlobText $stream 'abc' ([Threading.CancellationToken]::None) $Maximum) }
        catch { $refusal = $_.Exception.Message }
        finally { $stream.Dispose() }
        if ($refusal -cne $Expected) { throw ('Public privacy blob-frame self-test failed: ' + $Name + '.') }
        $script:count++
    }
    $frameText = 'C:\Users\' + $decomposedName + [char]::ConvertFromUtf32(0x1F600)
    $frames = [byte[]]((Blob-Frame $frameText) + (Blob-Frame '') + (Blob-Frame 'neutral'))
    foreach ($chunkSize in @(1, 3, 65536)) {
        $stream = [PrivacyChunkedStream]::new($frames, $chunkSize)
        try {
            $first = Read-IndexedBlobText $stream 'abc' ([Threading.CancellationToken]::None)
            $empty = Read-IndexedBlobText $stream 'abc' ([Threading.CancellationToken]::None)
            $last = Read-IndexedBlobText $stream 'abc' ([Threading.CancellationToken]::None)
            if ($first -cne $frameText -or $empty -cne '' -or $last -cne 'neutral' -or
                -not (Test-PrivacyText $first $accentNeedles) -or $stream.Position -ne $frames.Length) {
                throw 'Public privacy blob-frame self-test failed: split UTF-8, empty payload, or sequential frames changed.'
            }
            $count++
        }
        finally { $stream.Dispose() }
    }
    $lf = [string][char]10
    $headerFailure = 'An indexed text file header was invalid. No matching contents were printed.'
    foreach ($case in @(
            @('wrong object id', ('other blob 0' + $lf + $lf)),
            @('wrong object type', ('abc tree 0' + $lf + $lf)),
            @('negative size', ('abc blob -1' + $lf)),
            @('nondecimal size', ('abc blob 1x' + $lf)),
            @('noncanonical size', ('abc blob 01' + $lf)),
            @('overflowing size', ('abc blob 9223372036854775808' + $lf)),
            @('overlong header', (('a' * 129) + $lf)),
            @('non-ASCII header', ('abc bl' + [char]0x00E9 + 'b 0' + $lf)))) {
        Frame-Refuses $case[0] $case[1] $headerFailure
    }
    Frame-Refuses 'missing header newline' 'abc blob 0' 'Could not read an indexed text file header. No matching contents were printed.'
    Frame-Refuses 'short payload' ('abc blob 3' + $lf + 'ab') 'An indexed text file payload was incomplete. No matching contents were printed.'
    Frame-Refuses 'missing terminator' ('abc blob 3' + $lf + 'abc') 'An indexed text file terminator was invalid. No matching contents were printed.'
    Frame-Refuses 'wrong terminator' ('abc blob 3' + $lf + 'abcX') 'An indexed text file terminator was invalid. No matching contents were printed.'
    Frame-Refuses 'size checked before allocation' ('abc blob 5' + $lf) 'An indexed text file exceeds the privacy check per-file limit. No matching contents were printed.' 4
    Frame-Refuses 'oversized blob' ('abc blob 268435457' + $lf) 'An indexed text file exceeds the privacy check per-file limit. No matching contents were printed.'
    $canceled = [Threading.CancellationTokenSource]::new()
    $canceled.Cancel()
    $stream = [PrivacyChunkedStream]::new((Blob-Frame 'neutral'), 1)
    $cancelObserved = $false
    try { [void](Read-IndexedBlobText $stream 'abc' $canceled.Token) }
    catch { $cancelObserved = $_.Exception.InnerException -is [OperationCanceledException] -or $_.Exception -is [OperationCanceledException] }
    finally { $stream.Dispose(); $canceled.Dispose() }
    if (-not $cancelObserved) { throw 'Public privacy blob-frame self-test failed: a canceled read did not stop.' }
    $count++
    Write-Host 'PASS: privacy bounded blob frames, split UTF-8, framing refusals, and canceled reads'
    # Range mode, then the default index mode, each on a synthetic repository this self-test creates under
    # build\privacy-selftest\ and removes again, with that folder once it is empty and every folder above it that the run
    # created. What earlier runs left there goes first, when it is theirs and they are over (N-bd-w12-review-06).
    $fixture = New-PrivacyFixtureRoot (Join-Path $repoRoot 'build\privacy-selftest')
    $fixtureRoot = $fixture.Root
    $synthetic = Join-Path $fixtureRoot 'range'
    $indexRepo = Join-Path $fixtureRoot 'index'
    [void][IO.Directory]::CreateDirectory($synthetic)
    [void][IO.Directory]::CreateDirectory($indexRepo)
    $casesPassed = $false
    try {
        # The fixture's own removal (N-bd-w11-tests-scripts-1-03, N-bd-w12-review-06), on synthetic folders inside this
        # run's root: the build\privacy-selftest parent goes once it is empty, even when it was already there, and a folder
        # above it that was already there stays; one this run created goes once it is empty, with build above it; and one
        # that another run's fixture is still inside stays, with that fixture untouched, until the last of them goes.
        $cleanup = Join-Path $fixtureRoot 'cleanup'
        $kept = Join-Path $cleanup 'kept\build\privacy-selftest'
        [void][IO.Directory]::CreateDirectory($kept)
        Remove-SyntheticPrivacyFixture (New-PrivacyFixtureRoot $kept) 'pre-existing parent fixture'
        if ([IO.Directory]::Exists($kept)) {
            throw 'Public privacy fixture self-test failed: an emptied build\privacy-selftest folder stayed because it was there before the run.'
        }
        if (-not [IO.Directory]::Exists((Split-Path $kept -Parent))) {
            throw 'Public privacy fixture self-test failed: a folder above build\privacy-selftest that the run did not create was removed.'
        }
        Assert-SyntheticPrivacyRemovals
        $count++
        $fresh = Join-Path $cleanup 'fresh'
        [void][IO.Directory]::CreateDirectory($fresh)
        Remove-SyntheticPrivacyFixture (New-PrivacyFixtureRoot (Join-Path $fresh 'build\privacy-selftest')) 'fresh parent fixture'
        if (@([IO.Directory]::GetFileSystemEntries($fresh)).Count -ne 0) {
            throw 'Public privacy fixture self-test failed: an emptied parent folder the run created was left behind.'
        }
        Assert-SyntheticPrivacyRemovals
        $count++
        $shared = Join-Path $cleanup 'shared\build\privacy-selftest'
        $first = New-PrivacyFixtureRoot $shared
        $second = New-PrivacyFixtureRoot $shared
        Remove-SyntheticPrivacyFixture $first 'first overlapping fixture'
        $overlapKept = -not [IO.Directory]::Exists($first.Root) -and [IO.File]::Exists((Join-Path $second.Root $script:PrivacyFixtureMarker))
        Remove-SyntheticPrivacyFixture $second 'second overlapping fixture'
        if (-not $overlapKept) {
            throw 'Public privacy fixture self-test failed: removing a fixture took the fixture of another run still inside its parent.'
        }
        if ([IO.Directory]::Exists($shared)) {
            throw 'Public privacy fixture self-test failed: the build\privacy-selftest folder stayed after the last of two overlapping runs left it empty.'
        }
        Assert-SyntheticPrivacyRemovals
        $count++
        # What earlier runs left (N-bd-w12-review-06), on a synthetic parent, cleared as each new fixture is made there. A
        # root whose run is over (its claim released, as a killed run's is) goes, with a read-only file and a junction
        # inside it, and the junction's target is never entered. A root a live run still claims stays, and so do a folder
        # without the marker and a junction under the parent whose target holds one.
        $sweep = Join-Path $cleanup 'sweep\build\privacy-selftest'
        $outsideInner = Join-Path $cleanup 'outside-inner'
        $outsideLinked = Join-Path $cleanup 'outside-linked'
        foreach ($dir in @($outsideInner, $outsideLinked)) {
            [void][IO.Directory]::CreateDirectory($dir)
            [IO.File]::WriteAllText((Join-Path $dir $script:PrivacyFixtureMarker), "synthetic`n")
        }
        $stale = New-PrivacyFixtureRoot $sweep
        $readOnly = Join-Path $stale.Root 'object'
        [IO.File]::WriteAllText($readOnly, "synthetic`n")
        [IO.File]::SetAttributes($readOnly, [IO.FileAttributes]::ReadOnly)
        [void](New-Item -ItemType Junction -Path (Join-Path $stale.Root 'link') -Target $outsideInner)
        $stale.Claim.Dispose()
        $live = New-PrivacyFixtureRoot $sweep
        $unmarked = Join-Path $sweep 'unmarked'
        [void][IO.Directory]::CreateDirectory($unmarked)
        $linked = Join-Path $sweep 'linked'
        [void](New-Item -ItemType Junction -Path $linked -Target $outsideLinked)
        $later = New-PrivacyFixtureRoot $sweep
        # Observed first, and the junction under the parent removed as a link before any verdict: a failing case throws,
        # and the removal in the finally below must not meet a junction that a defect left dangling, whose error would
        # replace the verdict.
        $innerKept = [IO.File]::Exists((Join-Path $outsideInner $script:PrivacyFixtureMarker))
        $linkedKept = [IO.File]::Exists((Join-Path $outsideLinked $script:PrivacyFixtureMarker))
        $staleLeft = [IO.Directory]::Exists($stale.Root)
        $liveKept = [IO.File]::Exists((Join-Path $live.Root $script:PrivacyFixtureMarker))
        $othersKept = [IO.Directory]::Exists($unmarked) -and [IO.Directory]::Exists($linked)
        try {
            Remove-SyntheticPrivacyFixture $later 'later sweep fixture'
            Remove-SyntheticPrivacyFixture $live 'live sweep fixture'
        } finally {
            if ([IO.Directory]::Exists($linked)) { [IO.Directory]::Delete($linked, $false) }
        }
        if (-not $innerKept) {
            throw 'Public privacy fixture self-test failed: removing a finished run''s fixture went through a junction inside it.'
        }
        if (-not $linkedKept) {
            throw 'Public privacy fixture self-test failed: the sweep removed a fixture through a junction.'
        }
        if ($staleLeft) {
            throw 'Public privacy fixture self-test failed: a fixture root a finished run left was not removed.'
        }
        if (-not $liveKept) {
            throw 'Public privacy fixture self-test failed: the sweep removed the fixture of a run still holding it.'
        }
        if (-not $othersKept) {
            throw 'Public privacy fixture self-test failed: the sweep removed a folder without the fixture marker, or a junction.'
        }
        Assert-SyntheticPrivacyRemovals
        $count++
        # A build\privacy-selftest that is a junction (N-bd-w13-review-08). Its removal deleted the link however full the
        # target was, so a run whose fixture lived there lost the path to it. The link now stays, after the last run too,
        # and a run that left its target empty does not count it as left behind; the link staying is what makes that
        # last check able to fail. Observed first and the link removed before any verdict, as in the sweep case above.
        $linkTarget = Join-Path $cleanup 'junction-target'
        $linkParent = Join-Path $cleanup 'junction\build\privacy-selftest'
        [void][IO.Directory]::CreateDirectory($linkTarget)
        [void][IO.Directory]::CreateDirectory((Split-Path $linkParent -Parent))
        [void](New-Item -ItemType Junction -Path $linkParent -Target $linkTarget)
        $other = New-PrivacyFixtureRoot $linkParent
        Remove-SyntheticPrivacyFixture (New-PrivacyFixtureRoot $linkParent) 'junction parent fixture'
        $otherKept = [IO.File]::Exists((Join-Path $other.Root $script:PrivacyFixtureMarker))
        Remove-SyntheticPrivacyFixture $other 'other junction fixture'
        $linkKept = Test-PrivacyReparsePoint $linkParent
        $linkCounted = @(Get-PrivacyFixtureLeftovers $other).Count -ne 0
        if ($linkKept) { [IO.Directory]::Delete($linkParent, $false) }
        if (-not $otherKept) {
            throw 'Public privacy fixture self-test failed: removing a fixture deleted a build\privacy-selftest junction while another run''s fixture was inside its target.'
        }
        if (-not $linkKept) {
            throw 'Public privacy fixture self-test failed: a build\privacy-selftest junction was deleted once its target was empty.'
        }
        if ($linkCounted) {
            throw 'Public privacy fixture self-test failed: a build\privacy-selftest junction the removal keeps was counted as left behind.'
        }
        Assert-SyntheticPrivacyRemovals
        $count++
        # A parent that goes away after its existence is tested (N-bd-w13-review-08), as another run deleting the emptied
        # parent does, is cleared as a missing one. A junction whose target is gone stands in for that run, as it passes
        # Directory.Exists and then fails the listing the same way; the clearing used to throw there, uncaught.
        $goneTarget = Join-Path $cleanup 'gone-target'
        $dangling = Join-Path $cleanup 'dangling'
        [void][IO.Directory]::CreateDirectory($goneTarget)
        [void](New-Item -ItemType Junction -Path $dangling -Target $goneTarget)
        [IO.Directory]::Delete($goneTarget, $false)
        if (-not [IO.Directory]::Exists($dangling)) { throw 'Synthetic step failed: a junction whose target is gone no longer passes Directory.Exists.' }
        try { Clear-StalePrivacyFixtures $dangling; $raced = $false } catch { $raced = $true }
        [IO.Directory]::Delete($dangling, $false)
        if ($raced) {
            throw 'Public privacy fixture self-test failed: clearing a build\privacy-selftest folder that went away after its existence was tested threw.'
        }
        $count++
        # Another process holding part of a fixture for a moment (wave-14 review), as an editor's git integration does when
        # it runs git in a synthetic repository it found: the removal waits and then finishes, where the first refusal used
        # to throw. A child process whose working directory is a folder of the fixture stands in for that git, and it says
        # when it holds the folder, so the removal meets the hold; Waited is the WITNESS that it did.
        $heldFixture = New-PrivacyFixtureRoot (Join-Path $cleanup 'held\build\privacy-selftest')
        $heldDir = Join-Path $heldFixture.Root 'repository'
        [void][IO.Directory]::CreateDirectory($heldDir)
        $holdStart = [Diagnostics.ProcessStartInfo]::new([Diagnostics.Process]::GetCurrentProcess().MainModule.FileName)
        $holdStart.UseShellExecute = $false
        $holdStart.CreateNoWindow = $true
        $holdStart.RedirectStandardOutput = $true
        $holdStart.WorkingDirectory = $heldDir
        foreach ($argument in @('-NoProfile', '-NonInteractive', '-Command', "[Console]::Out.WriteLine('held'); [Console]::Out.Flush(); Start-Sleep -Milliseconds 800")) {
            $holdStart.ArgumentList.Add($argument)
        }
        $holder = [Diagnostics.Process]::Start($holdStart)
        try {
            $signal = $holder.StandardOutput.ReadLineAsync()
            if (-not $signal.Wait(30000) -or $signal.Result -cne 'held') { throw 'Synthetic step failed: the process that holds a fixture folder did not start.' }
            try { Remove-PrivacyFixtureRoot $heldFixture; $heldThrew = $false } catch { $heldThrew = $true }
        } finally {
            [void]$holder.WaitForExit(30000)
            $holder.Dispose()
        }
        if ($heldThrew -or $heldFixture.RemovalError -or [IO.Directory]::Exists($heldFixture.Root)) {
            throw 'Public privacy fixture self-test failed: a fixture folder another process held for a moment stopped the removal.'
        }
        if ($heldFixture.Waited -le [TimeSpan]::Zero) { throw 'Synthetic step failed: the fixture removal never met the hold the wait case needs.' }
        # A hold that outlasts the patience: the removal fails and says why, as RemovalError rather than as a throw, since the
        # real fixture is removed in a finally where a throw replaced the failing case's verdict; and the root keeps its
        # marker, so a later run's sweep removes it. A file this run holds open, unshared for deletion, stands in for the
        # other process, with a short patience.
        $stuckFixture = New-PrivacyFixtureRoot (Join-Path $cleanup 'stuck\build\privacy-selftest')
        $stuckFile = Join-Path $stuckFixture.Root 'locked'
        [IO.File]::WriteAllText($stuckFile, "synthetic`n")
        $lock = [IO.FileStream]::new($stuckFile, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        $patience = $script:PrivacyFixturePatience
        $script:PrivacyFixturePatience = [TimeSpan]::FromMilliseconds(300)
        try { Remove-PrivacyFixtureRoot $stuckFixture; $stuckThrew = $false } catch { $stuckThrew = $true }
        finally { $script:PrivacyFixturePatience = $patience; $lock.Dispose() }
        if ($stuckThrew) {
            throw 'Public privacy fixture self-test failed: a fixture removal that could not finish threw, which replaces a failing case''s verdict.'
        }
        if (-not ([string]$stuckFixture.RemovalError).StartsWith('Another process kept part of the fixture root ' + $stuckFixture.Root + ' in use', [StringComparison]::Ordinal)) {
            throw 'Public privacy fixture self-test failed: a fixture removal that could not finish did not say why.'
        }
        if (-not [IO.File]::Exists((Join-Path $stuckFixture.Root $script:PrivacyFixtureMarker))) {
            throw 'Public privacy fixture self-test failed: a fixture removal that could not finish took the marker, so no later run removes the root.'
        }
        $count++
        # The leftover check and the line after the summary, on a build\privacy-selftest that another run deletes while this
        # one looks at it (wave-14 review): after this run tested the folder and before it listed it, the other run removed
        # its root and the emptied folder, and the listing threw after every case had passed. A Test-PrivacyReparsePoint that
        # deletes the folder and then answers stands in for that run, in a scope of its own. A folder that is gone stays
        # nowhere, and is no junction either, though a missing path reports every attribute bit, the reparse point's among
        # them. WITNESS: while the folder stays, the line counts what is inside it.
        $raceParent = Join-Path $cleanup 'race\build\privacy-selftest'
        $raceOther = Join-Path $raceParent 'other'
        [void][IO.Directory]::CreateDirectory($raceOther)
        $raceFixture = New-PrivacyFixtureRoot $raceParent
        Remove-SyntheticPrivacyFixture $raceFixture 'concurrent parent removal fixture'
        $raceNote = [string](Get-PrivacyFixtureParentNote $raceFixture)
        $raceSeen = @(& {
            function Test-PrivacyReparsePoint([string]$Path) {
                if ([IO.Directory]::Exists($raceOther)) { [IO.Directory]::Delete($raceOther, $false); [IO.Directory]::Delete($raceParent, $false) }
                return $false
            }
            try { 'left ' + @(Get-PrivacyFixtureLeftovers $raceFixture).Count } catch { 'threw' }
            [void][IO.Directory]::CreateDirectory($raceOther)
            try { 'note ' + [string](Get-PrivacyFixtureParentNote $raceFixture) } catch { 'threw' }
        })
        if (-not $raceNote.StartsWith('Its build\privacy-selftest folder stays: it holds 1 item(s) ', [StringComparison]::Ordinal)) {
            throw 'Public privacy fixture self-test failed: WITNESS the line after the summary did not count the one item a build\privacy-selftest folder kept.'
        }
        if ($raceSeen[0] -cne 'left 0') {
            throw 'Public privacy fixture self-test failed: the leftover check threw on a build\privacy-selftest folder another run deleted while it looked.'
        }
        if ($raceSeen[1] -cne 'note ') {
            throw 'Public privacy fixture self-test failed: the line after the summary threw on a build\privacy-selftest folder another run deleted while it looked.'
        }
        # Read only after the verdicts above, as a listing that throws here would replace them.
        $goneNote = [string](Get-PrivacyFixtureParentNote $raceFixture)
        if ($goneNote -cne '') {
            throw 'Public privacy fixture self-test failed: a build\privacy-selftest folder that is gone was reported as staying.'
        }
        Assert-SyntheticPrivacyRemovals
        $count++
        function Child-Start([string]$Command) {
            $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME ('pwsh' + $(if ($IsWindows) { '.exe' } else { '' }))))
            $start.UseShellExecute = $false
            $start.CreateNoWindow = $true
            $start.RedirectStandardInput = $true
            $start.RedirectStandardOutput = $true
            $start.RedirectStandardError = $true
            foreach ($argument in @('-NoProfile', '-NonInteractive', '-Command', $Command)) { $start.ArgumentList.Add($argument) }
            return $start
        }
        foreach ($childCase in @(
                @('failed child', '[Console]::Error.WriteLine("synthetic-private-content"); exit 23',
                    'Could not read the indexed text files. No matching contents were printed.'),
                @('unexpected output', '[Console]::Out.Write("synthetic-private-content")',
                    'Unexpected indexed text file response data. No matching contents were printed.'))) {
            $refusal = ''
            try { [void](Invoke-IndexedBlobProcess (Child-Start $childCase[1]) @() $needles 5000) }
            catch { $refusal = $_.Exception.Message }
            if ($refusal -cne $childCase[2]) {
                throw ('Public privacy process self-test failed: ' + $childCase[0] + ' did not produce its fixed refusal.')
            }
            $count++
        }
        $ready = Join-Path $fixtureRoot 'blocked-child-ready.txt'
        $blockedCommand = '[IO.File]::WriteAllText(''{0}'',[string]$PID); [Console]::Out.Write(''abc blob 4'' + [char]10 + ''ab''); [Console]::Out.Flush(); Start-Sleep -Seconds 12' -f $ready.Replace("'", "''")
        $refusal = ''
        $blockedTimer = [Diagnostics.Stopwatch]::StartNew()
        try { [void](Invoke-IndexedBlobProcess (Child-Start $blockedCommand) @('abc') $needles 5000) }
        catch { $refusal = $_.Exception.Message }
        if ($refusal -cne 'The privacy check exceeded its 60-second git bound.' -or
            -not [IO.File]::Exists($ready) -or $blockedTimer.ElapsedMilliseconds -gt 10000) {
            throw 'Public privacy process self-test failed: an admitted child blocked inside a payload did not time out.'
        }
        $childAlive = $false
        try {
            $ownedChild = [Diagnostics.Process]::GetProcessById([int][IO.File]::ReadAllText($ready))
            try { $childAlive = -not $ownedChild.HasExited } finally { $ownedChild.Dispose() }
        }
        catch [ArgumentException] { }
        if ($childAlive) { throw 'Public privacy process self-test failed: its timed-out child remained alive.' }
        $count++
        Write-Host 'PASS: privacy failed child, unexpected output, and blocked-child timeout with process cleanup'
        $quickBatch = @'
foreach ($body in 'Contoso', 'plain') {
    $id = [Console]::ReadLine()
    [Console]::Write($id + ' blob ' + $body.Length + [char]10 + $body + [char]10)
    [Console]::Out.Flush()
}
'@
        $realMatcher = ${function:Test-PrivacyText}
        & {
            # Only this synthetic run slows the real matcher. Git has already supplied the first frame.
            function Test-PrivacyText([string]$Text, [psobject]$Needles) {
                if ($Text -ceq 'Contoso') { Start-Sleep -Milliseconds 5500 }
                & $realMatcher $Text $Needles
            }
            try { $hits = Invoke-IndexedBlobProcess (Child-Start $quickBatch) @('first', 'second') $needles 5000 }
            catch { throw ('Public privacy slow matcher self-test failed: ' + $_.Exception.Message) }
            if ($hits.Count -ne 1 -or -not $hits.Contains('first')) {
                throw 'Public privacy slow matcher self-test failed: expected only the first blob to match.'
            }
        }
        $count++
        Write-Host 'PASS: local text matching may outlast a Git request deadline without losing the next response'
        function Assert-BatchTimeout([string]$Name, [string]$Command, [string[]]$Requests, [int]$MaximumMs) {
            $marker = Join-Path $fixtureRoot ($Name + '.ready')
            $start = Child-Start $Command
            $start.Environment['PRIVACY_TEST_MARKER'] = $marker
            $timer = [Diagnostics.Stopwatch]::StartNew()
            $refusal = ''
            try { [void](Invoke-IndexedBlobProcess $start $Requests $needles 5000) }
            catch { $refusal = $_.Exception.Message }
            finally { [IO.File]::WriteAllText($marker + '.release', 'done') }
            if (-not [IO.File]::Exists($marker) -or $refusal -cne 'The privacy check exceeded its 60-second git bound.' -or
                $timer.ElapsedMilliseconds -gt $MaximumMs) {
                throw "Public privacy process self-test failed: $Name did not reach its bounded refusal."
            }
            Write-Host "PASS: $Name"
        }
        $firstFrame = @'
$id = [Console]::ReadLine()
[Console]::Write($id + ' blob 7' + [char]10 + 'Contoso' + [char]10)
[Console]::Out.Flush()
'@
        # After a complete frame, this read observes EOF at shutdown or the next request in a two-blob batch.
        $stall = @'
[void][Console]::ReadLine()
[IO.File]::WriteAllText($env:PRIVACY_TEST_MARKER, 'ready')
Start-Sleep -Seconds 18
'@
        Assert-BatchTimeout 'GIT_SHUTDOWN_STDOUT_BOUND' ($firstFrame + [Environment]::NewLine + $stall) @('first') 12000
        $count++
        & {
            function Test-PrivacyText([string]$Text, [psobject]$Needles) {
                if ($Text -ceq 'Contoso') { Start-Sleep -Milliseconds 5500 }
                & $realMatcher $Text $Needles
            }
            Assert-BatchTimeout 'GIT_REQUEST_AFTER_SLOW_MATCH_BOUND' ($firstFrame + [Environment]::NewLine + $stall) @('first','second') 16500
        }
        $count++
        # The direct child exits. Its helper inherits stderr and has private stdin and stdout.
        $holdStderr = @'
if ($IsWindows) {
    # Redirecting the helper's stdout gives it a new standard handle. Explicitly clear
    # inheritance on the old pipe as well so the parent's EOF arrives before stderr closes.
    Add-Type -Namespace PrivacyFixture -Name StdoutHandle -MemberDefinition '
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        public static extern System.IntPtr GetStdHandle(int id);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        public static extern bool SetHandleInformation(System.IntPtr handle, uint mask, uint flags);'
    if (-not [PrivacyFixture.StdoutHandle]::SetHandleInformation([PrivacyFixture.StdoutHandle]::GetStdHandle(-11), 1, 0)) {
        throw 'Could not isolate the synthetic stdout pipe.'
    }
}
$helper = [Diagnostics.ProcessStartInfo]::new([Environment]::ProcessPath)
$helper.UseShellExecute = $false
$helper.CreateNoWindow = $true
$helper.RedirectStandardInput = $true
$helper.RedirectStandardOutput = $true
$helperCommand = {
    [IO.File]::WriteAllText($env:PRIVACY_TEST_MARKER, 'ready')
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (-not [IO.File]::Exists($env:PRIVACY_TEST_MARKER + '.release') -and $timer.Elapsed.TotalSeconds -lt 18) {
        Start-Sleep -Milliseconds 50
    }
    [IO.File]::WriteAllText($env:PRIVACY_TEST_MARKER + '.done', 'done')
}.ToString()
foreach ($arg in '-NoProfile','-NonInteractive','-Command',$helperCommand) { $helper.ArgumentList.Add($arg) }
[Diagnostics.Process]::Start($helper).Dispose()
'@
        try {
            Assert-BatchTimeout 'GIT_STDERR_AFTER_EXIT_BOUND' ($firstFrame + [Environment]::NewLine + $holdStderr) @('first') 12000
        } finally {
            $helperMarker = Join-Path $fixtureRoot 'GIT_STDERR_AFTER_EXIT_BOUND.ready'
            if ([IO.File]::Exists($helperMarker)) {
                $helperDone = $helperMarker + '.done'
                $join = [Diagnostics.Stopwatch]::StartNew()
                while (-not [IO.File]::Exists($helperDone) -and $join.ElapsedMilliseconds -lt 5000) { Start-Sleep -Milliseconds 50 }
                if (-not [IO.File]::Exists($helperDone)) { throw 'Public privacy stderr fixture did not finish.' }
            }
        }
        $count++
        # The range mode's git calls too (audit-1150 A7): Invoke-IndexedGit's call ends inside its one deadline after the
        # direct child exits while a helper it started still holds ONE inherited pipe, stderr in the first case and stdout in
        # the second. The child isolates its other standard pipe from the helper, as the fixture above does, and writes its
        # .exited marker after starting the helper, so the bound met is the reads' and not the exit's. Unbounded, each read
        # waited for the helper, which gives up after 18 seconds, and the call returned success.
        $holdGitPipe = @'
if ($IsWindows) {
    Add-Type -Namespace PrivacyFixture -Name GitCallHandle -MemberDefinition '
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        public static extern System.IntPtr GetStdHandle(int id);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        public static extern bool SetHandleInformation(System.IntPtr handle, uint mask, uint flags);'
    if (-not [PrivacyFixture.GitCallHandle]::SetHandleInformation([PrivacyFixture.GitCallHandle]::GetStdHandle(ISOLATED_HANDLE), 1, 0)) {
        throw 'Could not isolate the synthetic pipe the helper must not hold.'
    }
}
$helper = [Diagnostics.ProcessStartInfo]::new([Environment]::ProcessPath)
$helper.UseShellExecute = $false
$helper.CreateNoWindow = $true
$helper.RedirectStandardInput = $true
$helper.ISOLATED_STREAM = $true
$helperCommand = {
    $ErrorActionPreference = 'Stop'
    $fixtureDirectory = [IO.Path]::GetDirectoryName($env:PRIVACY_TEST_MARKER)
    if (-not [IO.Directory]::Exists($fixtureDirectory)) { return }
    [IO.File]::WriteAllText($env:PRIVACY_TEST_MARKER, 'ready')
    # Startup and pipe holding have independent finite lifetimes. A slow direct-child exit must
    # not spend the watchdog that keeps the pipe open during the measured read.
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $go = $env:PRIVACY_TEST_MARKER + '.measure'
    $release = $env:PRIVACY_TEST_MARKER + '.release'
    while ([IO.Directory]::Exists($fixtureDirectory) -and -not [IO.File]::Exists($go) -and -not [IO.File]::Exists($release) -and $timer.Elapsed.TotalSeconds -lt 45) {
        Start-Sleep -Milliseconds 50
    }
    $timer.Restart()
    while ([IO.Directory]::Exists($fixtureDirectory) -and [IO.File]::Exists($go) -and -not [IO.File]::Exists($release) -and $timer.ElapsedMilliseconds -lt [int]$env:PRIVACY_TEST_HOLD_MS) {
        Start-Sleep -Milliseconds 50
    }
    if ([IO.Directory]::Exists($fixtureDirectory)) { [IO.File]::WriteAllText($env:PRIVACY_TEST_MARKER + '.done', 'done') }
}.ToString()
foreach ($arg in '-NoProfile','-NonInteractive','-Command',$helperCommand) { $helper.ArgumentList.Add($arg) }
[Diagnostics.Process]::Start($helper).Dispose()
[IO.File]::WriteAllText($env:PRIVACY_TEST_MARKER + '.spawned', 'started')
if ([int]$env:PRIVACY_TEST_EXIT_DELAY_MS -gt 0) {
    $readyWait = [Diagnostics.Stopwatch]::StartNew()
    while (-not [IO.File]::Exists($env:PRIVACY_TEST_MARKER) -and $readyWait.Elapsed.TotalSeconds -lt 30) {
        Start-Sleep -Milliseconds 50
    }
    Start-Sleep -Milliseconds ([int]$env:PRIVACY_TEST_EXIT_DELAY_MS)
}
[IO.File]::WriteAllText($env:PRIVACY_TEST_MARKER + '.exited', 'exited')
'@
        function Assert-GitCallBound([string]$Name, [int]$IsolatedHandle, [string]$IsolatedStream, [switch]$Bytes,
                                     [int]$BoundMs = 5000, [int]$DelayMs = 0) {
            $marker = Join-Path $fixtureRoot ($Name + '.ready')
            $command = $holdGitPipe.Replace('ISOLATED_HANDLE', [string]$IsolatedHandle).Replace('ISOLATED_STREAM', $IsolatedStream)
            $start = Child-Start $command
            # As Invoke-IndexedGit starts git: stdin inherited, stdout and stderr redirected.
            $start.RedirectStandardInput = $false
            $start.Environment['PRIVACY_TEST_MARKER'] = $marker
            $start.Environment['PRIVACY_TEST_EXIT_DELAY_MS'] = [string]$DelayMs
            # The slow-start hold outlasts the read bound but expires during the delay if the helper forgets its restart.
            $start.Environment['PRIVACY_TEST_HOLD_MS'] = if ($DelayMs) { '6000' } else { '18000' }
            $refusal = ''
            $process = [Diagnostics.Process]::Start($start)
            try {
                $startup = [Diagnostics.Stopwatch]::StartNew()
                while (-not ([IO.File]::Exists($marker) -and [IO.File]::Exists($marker + '.exited') -and $process.HasExited)) {
                    if ($startup.Elapsed.TotalSeconds -ge 30) { throw "Fixture startup timed out for $Name before pipe timing began." }
                    Start-Sleep -Milliseconds 50
                }
                $readyAt = $startup.ElapsedMilliseconds
                $timer = [Diagnostics.Stopwatch]::StartNew()
                [IO.File]::WriteAllText($marker + '.measure', 'start')
                try { [void](Complete-IndexedGitProcess $process $timer $BoundMs -Bytes:$Bytes) }
                catch { $refusal = $_.Exception.Message }
                # Complete-IndexedGitProcess disposed the child.
                $process = $null
                $elapsed = $startup.ElapsedMilliseconds - $readyAt
            } finally {
                [IO.File]::WriteAllText($marker + '.release', 'done')
                if ($null -ne $process) {
                    try { if (-not $process.HasExited) { $process.Kill(); [void]$process.WaitForExit(5000) } }
                    finally { $process.Dispose() }
                }
                if ([IO.File]::Exists($marker) -or [IO.File]::Exists($marker + '.spawned') -or [IO.File]::Exists($marker + '.exited')) {
                    $join = [Diagnostics.Stopwatch]::StartNew()
                    while (-not [IO.File]::Exists($marker + '.done') -and $join.ElapsedMilliseconds -lt 5000) { Start-Sleep -Milliseconds 50 }
                    if (-not [IO.File]::Exists($marker + '.done')) { throw "Public privacy $Name fixture did not finish." }
                }
            }
            if ($refusal -cne 'The privacy check exceeded its 60-second git bound.' -or $elapsed -gt ($BoundMs + 7000) -or
                ($DelayMs -and $elapsed -lt ($BoundMs - 50))) {
                throw "Public privacy process self-test failed: $Name did not reach its bounded refusal."
            }
            Write-Host "PASS: $Name (fixture ready in $readyAt ms; pipe refused after $elapsed ms under a $BoundMs ms bound)"
        }
        Assert-GitCallBound 'GIT_CALL_STDERR_AFTER_EXIT_BOUND' -11 'RedirectStandardOutput'
        $count++
        Assert-GitCallBound 'GIT_CALL_STDOUT_AFTER_EXIT_BOUND' -12 'RedirectStandardError'
        $count++
        # The module zip scan's blob read copies stdout's raw bytes (-Bytes), a read of its own: the helper holds stdout.
        Assert-GitCallBound 'BLOB_CALL_STDOUT_AFTER_EXIT_BOUND' -12 'RedirectStandardError' -Bytes
        $count++
        Assert-GitCallBound 'GIT_CALL_SLOW_FIXTURE_START' -11 'RedirectStandardOutput' -BoundMs 500 -DelayMs 8000
        $count++
        # Exercise the entry point that starts the child and forwards its deadline. The sleeper also exits on its own
        # if a regression gives it the default 60 seconds, so that failure leaves no helper behind.
        function Assert-GitEntryBound {
            $start = Child-Start 'Start-Sleep -Seconds 10'
            $refusal = ''
            try { [void](Invoke-IndexedGitProcess $start -TimeoutMilliseconds 1000) }
            catch { $refusal = $_.Exception.Message }
            if ($refusal -cne 'The privacy check exceeded its 60-second git bound.') {
                throw 'Public privacy process self-test failed: GIT_CALL_ENTRY_BOUND did not refuse the short deadline.'
            }
            Write-Host 'PASS: GIT_CALL_ENTRY_BOUND'
        }
        Assert-GitEntryBound
        $count++
        # And every git call of both modes reaches that bounded boundary: Invoke-IndexedGit, run where a stand-in records
        # the start it is given instead of running it, must hand over its git command line.
        $routed = @(& {
            function Invoke-IndexedGitProcess([Diagnostics.ProcessStartInfo]$Start, [int]$TimeoutMilliseconds = 60000) {
                return [pscustomobject]@{ Routed = $Start.FileName + ' ' + ($Start.ArgumentList -join ' ') }
            }
            Invoke-IndexedGit @('version') 'synthetic-repository'
        })
        if ($routed.Count -ne 1 -or $null -eq $routed[0].PSObject.Properties['Routed'] -or
            $routed[0].Routed -cne 'git -c core.fsmonitor=false -c core.quotePath=false -C synthetic-repository version') {
            throw 'Public privacy process self-test failed: GIT_CALL_ROUTED a git call did not go through the bounded Invoke-IndexedGitProcess.'
        }
        $count++
        Write-Host 'PASS: GIT_CALL_ROUTED'
        # The same for Read-IndexedBlobBytes, in bytes mode: the stand-in answers with its command line as the blob.
        $blobRouted = $null
        try {
            $blobRouted = & {
                function Invoke-IndexedGitProcess([Diagnostics.ProcessStartInfo]$Start, [int]$TimeoutMilliseconds = 60000, [switch]$Bytes) {
                    $line = $Start.FileName + ' ' + ($Start.ArgumentList -join ' ') + ' bytes=' + $Bytes.IsPresent
                    return [pscustomobject]@{ ExitCode = 0; Output = [Text.Encoding]::UTF8.GetBytes($line) }
                }
                Read-IndexedBlobBytes 'synthetic-blob' 'synthetic-repository'
            }
        }
        catch { $blobRouted = $null }
        if ($blobRouted -isnot [byte[]] -or
            [Text.Encoding]::UTF8.GetString($blobRouted) -cne 'git -c core.fsmonitor=false -C synthetic-repository cat-file blob synthetic-blob bytes=True') {
            throw 'Public privacy process self-test failed: BLOB_CALL_ROUTED a blob read did not go through the bounded Invoke-IndexedGitProcess in bytes mode.'
        }
        $count++
        Write-Host 'PASS: BLOB_CALL_ROUTED'
        function Step([string[]]$Arguments, [string]$Repository = $synthetic) {
            $done = Invoke-IndexedGit $Arguments $Repository
            if ($done.ExitCode -ne 0) { throw ('Synthetic repository step failed: git ' + ($Arguments -join ' ')) }
            return $done.Output.Trim()
        }
        function Commit([string]$Line, [string]$Message, [string]$Author = 'Synthetic Author', [string]$File = 'notes.txt') {
            [IO.File]::AppendAllText((Join-Path $synthetic $File), $Line + "`n")
            [void](Step @('add', '--', $File))
            [void](Step @('-c', ('user.name=' + $Author), '-c', 'user.email=synthetic@example.invalid', 'commit', '-q', '-m', $Message))
            return (Step @('rev-parse', 'HEAD')).Substring(0, 12)
        }
        [void](Step @('init', '-q'))
        [void](Commit 'base' 'base')
        $base = Step @('rev-parse', 'HEAD')
        $pathCommit = Commit 'cache at C:\Users\ExampleProfile\AppData\Local\cache' 'record a cache path'
        $bareCommit = Commit 'ExampleProfile can open the panel' 'mention the role'
        $messageCommit = Commit 'neutral line' 'built for Contoso'
        $authorCommit = Commit 'another neutral line' 'neutral subject' 'Contoso Builder'
        $addedCommit = Commit 'contoso was here' 'add a line'
        [IO.File]::WriteAllText((Join-Path $synthetic 'notes.txt'), ([IO.File]::ReadAllText((Join-Path $synthetic 'notes.txt'))).Replace("contoso was here`n", ''))
        [void](Step @('add', '--', 'notes.txt'))
        [void](Step @('-c', 'user.name=Synthetic Author', '-c', 'user.email=synthetic@example.invalid', 'commit', '-q', '-m', 'remove the line'))
        $removeCommit = (Step @('rev-parse', 'HEAD')).Substring(0, 12)
        $scan = Get-RangePrivacyFindings ($base + '..HEAD') $needles $synthetic
        $seen = @($scan.Findings | ForEach-Object { $_.Commit + ' ' + $_.Kind + ' ' + $_.Path + ' ' + $_.Count })
        $expected = @(($pathCommit + ' added-line notes.txt 1'), ($messageCommit + ' message  1'), ($authorCommit + ' author  1'),
            ($authorCommit + ' committer  1'), ($addedCommit + ' added-line notes.txt 1'))
        if ($scan.Commits -ne 6 -or (@($seen | Sort-Object) -join '|') -cne (@($expected | Sort-Object) -join '|')) {
            throw 'Public privacy range self-test failed: the findings were not exactly the path, message, author, committer and later-removed added line.'
        }
        if (@($scan.Findings | Where-Object { $_.Commit -in @($bareCommit, $removeCommit) }).Count -ne 0) {
            throw 'Public privacy range self-test failed: a bare user name or a removed line was reported.'
        }
        $count += 2
        $protectedCommit = Commit 'TOKEN=synthetic' 'add a settings file' 'Synthetic Author' 'local.env'
        $refused = Get-RangePrivacyFindings ($removeCommit + '..HEAD') $needles $synthetic
        if (@($refused.Protected).Count -ne 1 -or $refused.Protected[0].Pattern -cne 'W01' -or $refused.Commits -ne 0) {
            throw ('Public privacy range self-test failed: a protected path in the range was not refused before reading (' + $protectedCommit + ').')
        }
        $count++
        # Merges (N-audit-20261029-14): a conflict resolved with a line new to BOTH parents, and a path
        # only a merge adds. With no merge format git log prints neither, so both used to pass unread.
        $identity = @('-c', 'user.name=Synthetic Author', '-c', 'user.email=synthetic@example.invalid')
        [void](Commit 'shared line' 'add the merge file' 'Synthetic Author' 'merge.txt')
        $mergeBase = Step @('rev-parse', 'HEAD')
        $trunk = Step @('symbolic-ref', '--short', 'HEAD')
        [void](Step @('checkout', '-q', '-b', 'side'))
        [void](Commit 'side wording' 'side edit' 'Synthetic Author' 'merge.txt')
        [void](Step @('checkout', '-q', $trunk))
        [void](Commit 'trunk wording' 'trunk edit' 'Synthetic Author' 'merge.txt')
        $conflict = Invoke-IndexedGit ($identity + @('merge', '-q', '--no-ff', '--no-edit', 'side')) $synthetic
        if ($conflict.ExitCode -eq 0) { throw 'Synthetic repository step failed: the side branch merged without the conflict the merge case needs.' }
        [IO.File]::WriteAllText((Join-Path $synthetic 'merge.txt'), "shared line`ntrunk wording`nside wording`nresolved for Contoso`n")
        [void](Step @('add', '--', 'merge.txt'))
        [void](Step ($identity + @('commit', '-q', '-m', 'merge the side branch')))
        $resolution = (Step @('rev-parse', 'HEAD')).Substring(0, 12)
        $merged = Get-RangePrivacyFindings ($mergeBase + '..HEAD') $needles $synthetic
        $mergeSeen = @($merged.Findings | ForEach-Object { $_.Commit + ' ' + $_.Kind + ' ' + $_.Path + ' ' + $_.Count }) -join '|'
        if ($merged.Commits -ne 3 -or $mergeSeen -cne ($resolution + ' added-line merge.txt 1')) {
            throw 'Public privacy range self-test failed: a line written only in a merge conflict resolution was not reported at the merge.'
        }
        $count++
        [void](Step @('checkout', '-q', '-b', 'side-two'))
        [void](Commit 'side two wording' 'side two edit' 'Synthetic Author' 'merge.txt')
        [void](Step @('checkout', '-q', $trunk))
        [void](Step ($identity + @('merge', '-q', '--no-ff', '--no-commit', 'side-two')))
        [IO.File]::WriteAllText((Join-Path $synthetic 'merge-only.pem'), "synthetic`n")
        [void](Step @('add', '--', 'merge-only.pem'))
        [void](Step ($identity + @('commit', '-q', '-m', 'merge the second side branch')))
        $mergeRefused = Get-RangePrivacyFindings ($resolution + '..HEAD') $needles $synthetic
        if (@($mergeRefused.Protected).Count -ne 1 -or $mergeRefused.Protected[0].Path -cne 'merge-only.pem' -or
            $mergeRefused.Protected[0].Pattern -cne 'W05' -or $mergeRefused.Commits -ne 0) {
            throw 'Public privacy range self-test failed: a protected path added only by a merge was not refused before reading.'
        }
        $count++
        # Two protected paths that differ only in case (N-audit-infra-01) are two refusals, not one. Staged straight into
        # the index, since this file system cannot hold both names, with core.ignorecase off so git keeps both entries.
        [void](Step @('config', 'core.ignorecase', 'false'))
        $variantBlob = Step @('hash-object', '-w', '--', 'notes.txt')
        $beforeVariants = Step @('rev-parse', 'HEAD')
        foreach ($variant in @('keys/Site.PEM', 'keys/site.pem')) {
            [void](Step @('update-index', '--add', '--cacheinfo', ('100644,' + $variantBlob + ',' + $variant)))
        }
        [void](Step ($identity + @('commit', '-q', '-m', 'add two keys whose names differ only in case')))
        $variantRefused = Get-RangePrivacyFindings ($beforeVariants + '..HEAD') $needles $synthetic
        $variantPaths = (@($variantRefused.Protected | ForEach-Object { $_.Path } | Sort-Object -CaseSensitive)) -join '|'
        if (@($variantRefused.Protected).Count -ne 2 -or $variantPaths -cne ((@('keys/Site.PEM', 'keys/site.pem') | Sort-Object -CaseSensitive) -join '|') -or
            $variantRefused.Commits -ne 0) {
            throw ('Public privacy range self-test failed: two protected paths differing only in case were not both refused: ' + $variantPaths)
        }
        $count++
        # Two protected paths that differ only in Unicode normalization (N-bd-w11-tests-scripts-1-02), a composed and a
        # decomposed letter, are two names to git and two refusals; Sort-Object -Unique -CaseSensitive called them one.
        # Compared ordinally, since -ceq calls the two spellings equal too.
        $composedKey = 'keys/caf' + [char]0x00E9 + '.pem'
        $decomposedKey = 'keys/cafe' + [char]0x0301 + '.pem'
        $beforeForms = Step @('rev-parse', 'HEAD')
        foreach ($form in @($composedKey, $decomposedKey)) {
            [void](Step @('update-index', '--add', '--cacheinfo', ('100644,' + $variantBlob + ',' + $form)))
        }
        [void](Step ($identity + @('commit', '-q', '-m', 'add two keys whose names differ only in normalization')))
        $formRefused = Get-RangePrivacyFindings ($beforeForms + '..HEAD') $needles $synthetic
        $formPaths = (@($formRefused.Protected | ForEach-Object { $_.Path })) -join '|'
        if (@($formRefused.Protected).Count -ne 2 -or $formRefused.Commits -ne 0 -or
            -not [string]::Equals($formPaths, ($decomposedKey + '|' + $composedKey), [StringComparison]::Ordinal)) {
            throw 'Public privacy range self-test failed: two protected paths differing only in normalization were not both refused.'
        }
        $count++
        # Renames (Codex review 2026-11-02). With rename detection the names pass printed only a rename's new path, so a
        # protected file renamed to an ordinary name reached the patch read. Detection is forced on in this repository,
        # and proven to happen, so a global diff.renames=false cannot make the case pass without testing anything.
        [void](Step @('config', 'diff.renames', 'true'))
        $renameText = ((1..20 | ForEach-Object { 'neutral line ' + $_ }) -join "`n") + "`n"
        [IO.File]::WriteAllText((Join-Path $synthetic 'renamed-from.pem'), $renameText)
        [void](Step @('add', '-f', '--', 'renamed-from.pem'))
        [void](Step ($identity + @('commit', '-q', '-m', 'add a key')))
        $beforeRename = Step @('rev-parse', 'HEAD')
        [void](Step @('mv', '--', 'renamed-from.pem', 'renamed-to.txt'))
        [IO.File]::AppendAllText((Join-Path $synthetic 'renamed-to.txt'), "one more neutral line`n")
        [void](Step @('add', '--', 'renamed-to.txt'))
        [void](Step ($identity + @('commit', '-q', '-m', 'rename the key')))
        if ((Step @('log', '-M', '--format=', '--name-only', ($beforeRename + '..HEAD'))) -cne 'renamed-to.txt') {
            throw 'Synthetic repository step failed: git did not detect the rename the rename case needs.'
        }
        $renameRefused = Get-RangePrivacyFindings ($beforeRename + '..HEAD') $needles $synthetic
        if (@($renameRefused.Protected).Count -ne 1 -or $renameRefused.Protected[0].Path -cne 'renamed-from.pem' -or
            $renameRefused.Protected[0].Pattern -cne 'W05' -or $renameRefused.Commits -ne 0) {
            throw 'Public privacy range self-test failed: a protected path renamed to an ordinary one was not refused before reading.'
        }
        $count++
        # The patch pass reads a rename the same way, as a deletion plus an addition: a file carried into the range under
        # a new name is read whole at the rename. Under rename detection a pure rename printed no lines at all.
        [IO.File]::WriteAllText((Join-Path $synthetic 'carried.txt'), $renameText + "kept for Contoso`n")
        [void](Step @('add', '--', 'carried.txt'))
        [void](Step ($identity + @('commit', '-q', '-m', 'add a carried file')))
        $beforeCarry = Step @('rev-parse', 'HEAD')
        [void](Step @('mv', '--', 'carried.txt', 'carried-renamed.txt'))
        [void](Step ($identity + @('commit', '-q', '-m', 'rename the carried file')))
        $carryCommit = (Step @('rev-parse', 'HEAD')).Substring(0, 12)
        $carried = Get-RangePrivacyFindings ($beforeCarry + '..HEAD') $needles $synthetic
        $carriedSeen = @($carried.Findings | ForEach-Object { $_.Commit + ' ' + $_.Kind + ' ' + $_.Path + ' ' + $_.Count }) -join '|'
        if ($carried.Commits -ne 1 -or $carriedSeen -cne ($carryCommit + ' added-line carried-renamed.txt 1')) {
            throw ('Public privacy range self-test failed: a renamed file was not read whole at the rename: ' + $carriedSeen)
        }
        $count++
        # The DEFAULT mode (N-audit-20261029-15). git grep chooses the files it reads and cat-file reads them, so
        # nothing above vouches for it. This index holds the identifier in another case, a profile path, a profile
        # root at the end of a line and another quoted, a longer name, a dotted longer name and longer names in
        # other scripts as roots, a bare user name, quoted or not, clean text, a non-ASCII user name's root in both
        # cases and decomposed and two longer forms of it, a longer name ending in a letter outside the Basic
        # Multilingual Plane and a root before a symbol there, and the identifier inside a path of each protected shape the grep
        # excludes, in mixed case (icase) and once as a directory (the /** form). The policy refuses those paths
        # before the grep runs, so the grep is also driven directly to prove its own exclusions. .git/credentials
        # has no case: git refuses to index any path with a .git component.
        $indexFiles = @(
            @('docs/Notes.txt', 'Built for CONTOSO by its team', 'found'),
            @('src/Cache.txt', 'cache at /c/Users/ExampleProfile/source', 'found'),
            @('src/Root.txt', 'home=C:\Users\exampleprofile', 'found'),
            @('src/Quoted.txt', 'home: "/c/Users/ExampleProfile"', 'found'),
            @('src/Longer.txt', 'home="C:\Users\ExampleProfiles"', 'clean'),
            @('src/Dotted.txt', 'cache at /c/Users/ExampleProfile.Old/source', 'clean'),
            @('src/QuotedRole.txt', 'open the panel as "ExampleProfile"', 'clean'),
            @('src/LongerAccented.txt', ('home=C:\Users\ExampleProfile' + [char]0x00E9), 'clean'),
            @('src/LongerCjk.txt', ('cache at /c/Users/ExampleProfile' + [char]0x5F20 + '/source'), 'clean'),
            @('src/LongerMark.txt', ('home="C:\Users\ExampleProfile' + [char]0x0301 + '"'), 'clean'),
            @('src/LongerSupplementary.txt', ('home=C:\Users\ExampleProfile' + [char]::ConvertFromUtf32(0x10400)), 'clean'),
            @('src/SymbolBoundary.txt', ('home=C:\Users\ExampleProfile' + [char]::ConvertFromUtf32(0x1F600)), 'found'),
            @('src/AccentRoot.txt', ('home=C:\Users\' + $accentName), 'clean'),
            @('src/AccentUpper.txt', ('home="C:\Users\L' + [char]0x00C9 + 'A"'), 'clean'),
            @('src/AccentNfd.txt', ('home=C:\Users\' + $decomposedName), 'clean'),
            @('src/AccentLonger.txt', ('home=/c/Users/' + $accentName + 'x'), 'clean'),
            @('src/AccentLongerAccented.txt', ('home=C:\Users\' + $accentName + [char]0x00E9), 'clean'),
            @('src/IdentifierNfc.txt', $composedIdentifier, 'clean'),
            @('src/IdentifierNfd.txt', $decomposedIdentifier, 'clean'),
            @('src/Late.txt', (('x' * (1MB + 3)) + 'Contoso'), 'found'),
            @('src/LargeClean.txt', ('y' * (1MB + 7)), 'clean'),
            @('src/Role.txt', 'ExampleProfile can open the panel', 'clean'),
            @('src/Clean.txt', 'nothing here identifies anyone', 'clean'),
            @('config/LOCAL.ENV', 'owner=Contoso', 'protected'),
            @('config/.Env.Production', 'owner=Contoso', 'protected'),
            @('.NPMRC', 'owner=Contoso', 'protected'),
            @('certs/Site.PEM', 'owner=Contoso', 'protected'),
            @('certs/Site.KEY', 'owner=Contoso', 'protected'),
            @('certs/Site.P12', 'owner=Contoso', 'protected'),
            @('certs/Site.PFX', 'owner=Contoso', 'protected'),
            @('certs/App.KeyStore', 'owner=Contoso', 'protected'),
            @('certs/PrivateKey-Backup.txt', 'owner=Contoso', 'protected'),
            @('vault/old.pem/readme.txt', 'owner=Contoso', 'protected')
        )
        # Two symbolic links (mode 120000) too (N-bd-w13-review-07): git grep --cached reads regular files only, so the
        # default mode passed a link whose target is a profile path, which -Range reads as an added line and refused. The
        # protected one is the WITNESS that a link's protected shape still keeps it unread when it is named by its stage,
        # where the grep's exclusions do not reach. Each is staged straight into the index, as this file system may refuse
        # to make a link, with core.symlinks off, so the working file holds the target's text as git writes it then.
        $indexLinks = @(
            @('src/ProfileLink', 'C:\Users\ExampleProfile\AppData', 'found'),
            @('certs/Link.PEM', 'owner=Contoso', 'protected')
        )
        [void](Step @('init', '-q') $indexRepo)
        [void](Step @('config', 'core.symlinks', 'false') $indexRepo)
        foreach ($entry in $indexFiles) {
            $file = Join-Path $indexRepo $entry[0]
            [void][IO.Directory]::CreateDirectory((Split-Path $file -Parent))
            [IO.File]::WriteAllText($file, $entry[1] + "`n")
            # -f: a global excludes file that ignores *.pem or .env must not shrink the fixture.
            [void](Step @('add', '-f', '--', $entry[0]) $indexRepo)
        }
        foreach ($entry in $indexLinks) {
            [IO.File]::WriteAllText((Join-Path $indexRepo $entry[0]), $entry[1])
            $linkBlob = Step @('hash-object', '-w', '--', $entry[0]) $indexRepo
            [void](Step @('update-index', '--add', '--cacheinfo', ('120000,' + $linkBlob + ',' + $entry[0])) $indexRepo)
        }
        $protectedFixture = @(@($indexFiles) + @($indexLinks) | Where-Object { $_[2] -ceq 'protected' } | ForEach-Object { $_[0] } | Sort-Object)
        $foundFixture = (@(@($indexFiles) + @($indexLinks) | Where-Object { $_[2] -ceq 'found' } | ForEach-Object { $_[0] } | Sort-Object)) -join '|'
        if ((Step @('ls-files', '-s', '--', 'src/ProfileLink') $indexRepo) -cnotlike '120000 *') {
            throw 'Synthetic repository step failed: the link the index case needs was not staged as a symbolic link.'
        }
        $blocked = Get-IndexPrivacyFindings $needles $indexRepo
        if ($blocked.Scanned -or (@($blocked.Protected | ForEach-Object { $_.Path } | Sort-Object) -join '|') -cne ($protectedFixture -join '|')) {
            throw 'Public privacy index self-test failed: the protected indexed paths were not all refused before the grep.'
        }
        $count++
        $grep = Get-IndexedPrivacyOffenders $needles $indexRepo
        if (-not (@($grep.Offenders) -ccontains 'src/ProfileLink')) {
            throw 'Public privacy index self-test failed: a symbolic link whose target is a profile path was not read.'
        }
        if (@($grep.Offenders) -ccontains 'certs/Link.PEM') {
            throw 'Public privacy index self-test failed: a symbolic link with a protected shape was read.'
        }
        if (-not $grep.Matched -or (@($grep.Offenders) -join '|') -cne $foundFixture) {
            throw ('Public privacy index self-test failed: git grep did not report exactly the identifier in another case and the profile paths and roots, nothing excluded, no longer name and no bare user name: ' +
                (@($grep.Offenders) -join ', '))
        }
        $count++
        # The non-ASCII user name in the index (Codex recheck 2026-11-02): git grep -i missed its upper-case root here.
        $accentGrep = Get-IndexedPrivacyOffenders $accentNeedles $indexRepo
        $accentExpected = 'src/AccentNfd.txt|src/AccentRoot.txt|src/AccentUpper.txt'
        if ((@($accentGrep.Offenders) -join '|') -cne $accentExpected) {
            throw ('Public privacy index self-test failed: the index mode did not report exactly the non-ASCII profile root in both cases, and neither longer name: ' +
                (@($accentGrep.Offenders) -join ', '))
        }
        $count++
        [void](Step (@('rm', '-q', '--cached', '--') + $protectedFixture) $indexRepo)
        $scanned = Get-IndexPrivacyFindings $needles $indexRepo
        if (-not $scanned.Scanned -or @($scanned.Protected).Count -ne 0 -or -not $scanned.Matched -or (@($scanned.Offenders) -join '|') -cne $foundFixture) {
            throw 'Public privacy index self-test failed: the default mode did not grep, and report the same files, once nothing protected was indexed.'
        }
        $count++
        # Two indexed paths that differ only in case (N-audit-infra-01) are two offenders, listed and counted apart. The
        # second name is staged straight into the index with the first one's text, as the range case above stages its pair.
        [void](Step @('config', 'core.ignorecase', 'false') $indexRepo)
        $variantText = Step @('hash-object', '-w', '--', 'docs/Notes.txt') $indexRepo
        [void](Step @('update-index', '--add', '--cacheinfo', ('100644,' + $variantText + ',docs/NOTES.txt')) $indexRepo)
        $variantScan = Get-IndexPrivacyFindings $needles $indexRepo
        $variantExpected = (@(@('docs/NOTES.txt') + @($foundFixture.Split('|')) | Sort-Object -CaseSensitive)) -join '|'
        $variantSeen = (@($variantScan.Offenders | Sort-Object -CaseSensitive)) -join '|'
        if (-not $variantScan.Scanned -or @($variantScan.Offenders).Count -ne (1 + $foundFixture.Split('|').Count) -or $variantSeen -cne $variantExpected) {
            throw ('Public privacy index self-test failed: two indexed paths differing only in case were not both reported: ' + $variantSeen)
        }
        $count++
        # Two indexed paths that differ only in Unicode normalization (N-bd-w11-tests-scripts-1-02) are two offenders too,
        # staged the same way. The expected listing is ordered here by Array.Sort with the ordinal comparer, not by the
        # function under test, and compared ordinally.
        $composedNote = 'docs/Caf' + [char]0x00E9 + '.txt'
        $decomposedNote = 'docs/Cafe' + [char]0x0301 + '.txt'
        foreach ($form in @($composedNote, $decomposedNote)) {
            [void](Step @('update-index', '--add', '--cacheinfo', ('100644,' + $variantText + ',' + $form)) $indexRepo)
        }
        $formIndexed = [string[]](@($variantExpected.Split('|')) + @($composedNote, $decomposedNote))
        [Array]::Sort($formIndexed, [StringComparer]::Ordinal)
        $formExpected = $formIndexed -join '|'
        $formScan = Get-IndexPrivacyFindings $needles $indexRepo
        if (-not $formScan.Scanned -or @($formScan.Offenders).Count -ne $formIndexed.Count -or
            -not [string]::Equals((@($formScan.Offenders) -join '|'), $formExpected, [StringComparison]::Ordinal)) {
            throw 'Public privacy index self-test failed: two indexed paths differing only in normalization were not both reported.'
        }
        $count++
        # Both modes on the SAME content (Codex recheck 2026-11-02): once committed, the range mode must report exactly
        # the files the index mode reports, for both user names. log.showRoot is set so a global false cannot hide the
        # root commit's lines.
        [void](Step @('config', 'log.showRoot', 'true') $indexRepo)
        [void](Step ($identity + @('commit', '-q', '-m', 'commit the index fixture')) $indexRepo)
        # The listings are ordered by the ordinal comparer and compared ordinally, as the normalization pair above needs.
        $normalizedExpected = $accentExpected + '|src/IdentifierNfc.txt|src/IdentifierNfd.txt'
        foreach ($pair in @(@($needles, $formExpected), @($accentNeedles, $accentExpected),
                @($composedNeedles, $normalizedExpected), @($decomposedNeedles, $normalizedExpected))) {
            $indexSeen = (@((Get-IndexPrivacyFindings $pair[0] $indexRepo).Offenders)) -join '|'
            $rangeSeen = (@(Select-UniquePrivacyPath @((Get-RangePrivacyFindings 'HEAD' $pair[0] $indexRepo).Findings |
                ForEach-Object { $_.Path }))) -join '|'
            if (-not [string]::Equals($indexSeen, $pair[1], [StringComparison]::Ordinal) -or
                -not [string]::Equals($rangeSeen, $pair[1], [StringComparison]::Ordinal)) {
                throw ('Public privacy self-test failed: both modes did not report the same files on the same content. Index: ' +
                    $indexSeen + '; range: ' + $rangeSeen)
            }
            $count++
        }
        # The default mode during an unresolved merge (N-bd-w12-review-05). git grep --cached skips every stage of a
        # conflicted path, so these stages were never read and the check passed, and git ls-files names a path once per
        # stage, so the conflicted key was refused three times. Every file but resolved.txt changes on both sides of a
        # merge left unresolved: only theirs (stage 3) carries the identifier in theirs.txt, only ours (stage 2) in
        # ours.txt, only the merge base (stage 1) in base.txt, both sides do in both.txt and neither does in clean.txt.
        # Each stage alone carries it in one file (N-bd-w13-review-06): with theirs.txt and both.txt alone, a reader of
        # stage 3 only, or one that kept the stages by path so the last one listed replaced the others, passed every check
        # here. blob.bin's stage 3 carries it after a NUL byte, so git grep -I calls that stage binary, as it would the
        # same file resolved (the WITNESS that git still picks the text files), and site.pem has a protected shape.
        # resolved.txt changes on one side only, so it merges cleanly, at stage 0. link is a symbolic link whose target
        # changes on both sides and only theirs names the identifier (N-bd-w13-review-07): the index case above reads a
        # resolved link, so a mode that named a link by stage 0 only passed there. It is staged as that case stages its links.
        $conflictRepo = Join-Path $fixtureRoot 'conflict'
        [void][IO.Directory]::CreateDirectory($conflictRepo)
        $conflictFiles = @('theirs.txt', 'ours.txt', 'base.txt', 'both.txt', 'clean.txt', 'blob.bin', 'site.pem')
        $conflictSides = @(
            @('shared line', 'shared line', 'shared line for Contoso', 'shared line', 'shared line', "shared`0", 'shared line'),
            @('trunk wording', 'trunk wording for Contoso', 'trunk wording', 'trunk wording for CONTOSO', 'trunk wording', "trunk`0", 'trunk wording'),
            @('side wording for Contoso', 'side wording', 'side wording', 'side wording for Contoso', 'side wording', "side`0 for Contoso", 'side for Contoso'))
        $conflictLinks = @('shared target', 'trunk target', 'side target for Contoso')
        function Save-ConflictSide([int]$Side, [string]$Message) {
            for ($i = 0; $i -lt $conflictFiles.Count; $i++) {
                [IO.File]::WriteAllText((Join-Path $conflictRepo $conflictFiles[$i]), $conflictSides[$Side][$i] + "`n")
            }
            [void](Step (@('add', '-f', '--') + $conflictFiles + @('resolved.txt')) $conflictRepo)
            [IO.File]::WriteAllText((Join-Path $conflictRepo 'link'), $conflictLinks[$Side])
            $linkBlob = Step @('hash-object', '-w', '--', 'link') $conflictRepo
            [void](Step @('update-index', '--add', '--cacheinfo', ('120000,' + $linkBlob + ',link')) $conflictRepo)
            [void](Step ($identity + @('commit', '-q', '-m', $Message)) $conflictRepo)
        }
        [void](Step @('init', '-q') $conflictRepo)
        [void](Step @('config', 'core.symlinks', 'false') $conflictRepo)
        [IO.File]::WriteAllText((Join-Path $conflictRepo 'resolved.txt'), "shared line`n")
        Save-ConflictSide 0 'base'
        $conflictTrunk = Step @('symbolic-ref', '--short', 'HEAD') $conflictRepo
        [void](Step @('checkout', '-q', '-b', 'side') $conflictRepo)
        [IO.File]::WriteAllText((Join-Path $conflictRepo 'resolved.txt'), "shared line`nresolved for Contoso`n")
        Save-ConflictSide 2 'side edit'
        [void](Step @('checkout', '-q', $conflictTrunk) $conflictRepo)
        Save-ConflictSide 1 'trunk edit'
        if ((Invoke-IndexedGit ($identity + @('merge', '-q', '--no-edit', 'side')) $conflictRepo).ExitCode -eq 0 -or
            @((Step @('ls-files', '-u') $conflictRepo).Split("`n")).Count -ne 3 * ($conflictFiles.Count + 1) -or
            @((Step @('ls-files', '-u', '--', 'link') $conflictRepo).Split("`n") | Where-Object { $_ -clike '120000 *' }).Count -ne 3) {
            throw 'Synthetic repository step failed: the merge did not leave every conflicting file and the link unmerged at three stages.'
        }
        $conflictBlocked = Get-IndexPrivacyFindings $needles $conflictRepo
        if ($conflictBlocked.Scanned -or @($conflictBlocked.Protected).Count -ne 1 -or $conflictBlocked.Protected[0].Path -cne 'site.pem') {
            throw ('Public privacy index self-test failed: an unmerged protected path was not refused exactly once: ' + @($conflictBlocked.Protected).Count)
        }
        $count++
        $conflictGrep = Get-IndexedPrivacyOffenders $needles $conflictRepo
        $conflictSeen = (@($conflictGrep.Offenders)) -join '|'
        if (@($conflictGrep.Offenders) -ccontains 'blob.bin') {
            throw 'Public privacy index self-test failed: an unmerged stage git calls binary was read as text.'
        }
        if (@($conflictGrep.Offenders) -ccontains 'site.pem') {
            throw 'Public privacy index self-test failed: an unmerged stage of a protected path was read.'
        }
        if (-not (@($conflictGrep.Offenders) -ccontains 'ours.txt')) {
            throw 'Public privacy index self-test failed: an unmerged file whose identifier only ours (stage 2) carries was not reported.'
        }
        if (-not (@($conflictGrep.Offenders) -ccontains 'base.txt')) {
            throw 'Public privacy index self-test failed: an unmerged file whose identifier only the merge base (stage 1) carries was not reported.'
        }
        if (-not (@($conflictGrep.Offenders) -ccontains 'link')) {
            throw 'Public privacy index self-test failed: an unmerged symbolic link whose target only theirs (stage 3) gives carries the identifier was not reported.'
        }
        if (-not $conflictGrep.Matched -or $conflictSeen -cne 'base.txt|both.txt|link|ours.txt|resolved.txt|theirs.txt') {
            throw ('Public privacy index self-test failed: the unmerged text files were not each reported once from their stages: ' + $conflictSeen)
        }
        $count++
        [void](Step @('rm', '-q', '--cached', '--', 'site.pem') $conflictRepo)
        $conflictScan = Get-IndexPrivacyFindings $needles $conflictRepo
        if (-not $conflictScan.Scanned -or ((@($conflictScan.Offenders)) -join '|') -cne 'base.txt|both.txt|link|ours.txt|resolved.txt|theirs.txt') {
            throw 'Public privacy index self-test failed: the default mode did not read the unmerged stages once nothing protected was indexed.'
        }
        $count++
        # ---- lane bl/e ---- The project names come from the INDEX (Codex's round-2 review, c85e1e74): a staged
        # modules/Kit/Kit.csproj naming AssemblyName Kit, its working copy renamed to Renamed and left unstaged, must still
        # give Kit.dll under folder Kit; read from the working tree, the staged assembly would drop out of the scan.
        $kitRepo = Join-Path $fixtureRoot 'kit'
        [void][IO.Directory]::CreateDirectory((Join-Path $kitRepo 'modules\Kit'))
        [void](Step @('init', '-q') $kitRepo)
        $kitProject = Join-Path $kitRepo 'modules\Kit\Kit.csproj'
        [IO.File]::WriteAllText($kitProject, "<Project><PropertyGroup><AssemblyName>Kit</AssemblyName></PropertyGroup></Project>`n")
        [void](Step @('add', '--', 'modules/Kit/Kit.csproj') $kitRepo)
        [IO.File]::WriteAllText($kitProject, "<Project><PropertyGroup><AssemblyName>Renamed</AssemblyName></PropertyGroup></Project>`n")
        $kitSeen = (@(Get-IndexedProjectAssemblies $kitRepo | ForEach-Object { $_.Folder + '/' + $_.Assembly }) -join '|')
        if ($kitSeen -cne 'Kit/Kit.dll|Kit/Kit.exe') {
            throw ('Public privacy module zip self-test failed: the project names were not read from the index: ' + $kitSeen)
        }
        $count++
        # ---- lane bl/e ---- THE PACKAGES THAT SHIP (Codex's round-3 review, 4ff79e4a). A synthetic repository whose index
        # holds modules/Kit/Kit.csproj, ModuleKit's project, modules-dist/kit.zip (Kit.dll and ModuleKit, both clean) and
        # modules-dist/modules.json:
        # listing kit alone, the scan passes with 1 zip and 2 assemblies; listing kit and other, it is refused naming
        # modules-dist/other.zip, a whole package missing; with no zip staged at all, it is refused as having read nothing.
        $pkgRepo = Join-Path $fixtureRoot 'packages'
        [void][IO.Directory]::CreateDirectory((Join-Path $pkgRepo 'modules\Kit'))
        [void][IO.Directory]::CreateDirectory((Join-Path $pkgRepo 'modules-dist'))
        [void][IO.Directory]::CreateDirectory((Join-Path $pkgRepo 'src\DesktopAICompanion.ModuleKit'))
        [IO.File]::WriteAllText((Join-Path $pkgRepo 'src\DesktopAICompanion.ModuleKit\DesktopAICompanion.ModuleKit.csproj'), "<Project />`n")
        [void](Step @('init', '-q') $pkgRepo)
        [IO.File]::WriteAllText((Join-Path $pkgRepo 'modules\Kit\Kit.csproj'), "<Project><PropertyGroup><AssemblyName>Kit</AssemblyName></PropertyGroup></Project>`n")
        $pkgZip = [IO.Compression.ZipArchive]::new([IO.File]::Create((Join-Path $pkgRepo 'modules-dist\kit.zip')), [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($pkgName in @('Kit.dll', 'DesktopAICompanion.ModuleKit.dll')) {
                $pkgBytes = [byte[]](New-PortablePdbTestImage -Documents @('/_/src/Kit/A.cs') -Records $zipRecords)
                $pkgStream = $pkgZip.CreateEntry($pkgName).Open()
                try { $pkgStream.Write($pkgBytes, 0, $pkgBytes.Length) } finally { $pkgStream.Dispose() }
            }
        }
        finally { $pkgZip.Dispose() }
        $pkgInventory = Join-Path $pkgRepo 'modules-dist\modules.json'
        [IO.File]::WriteAllText($pkgInventory, '{ "modules": [ { "id": "kit" } ] }')
        [void](Step @('add', '--', 'modules/Kit/Kit.csproj', 'src/DesktopAICompanion.ModuleKit/DesktopAICompanion.ModuleKit.csproj',
                      'modules-dist/kit.zip', 'modules-dist/modules.json') $pkgRepo)
        $pkgCovered = Get-ModuleZipPrivacyOffenders $zipNeedles $pkgRepo
        [IO.File]::WriteAllText($pkgInventory, '{ "modules": [ { "id": "kit" }, { "id": "other" } ] }')
        [void](Step @('add', '--', 'modules-dist/modules.json') $pkgRepo)
        $pkgMissing = ''
        try { $null = Get-ModuleZipPrivacyOffenders $zipNeedles $pkgRepo } catch { $pkgMissing = $_.Exception.Message }
        [void](Step @('rm', '-q', '--cached', '--', 'modules-dist/kit.zip') $pkgRepo)
        $pkgNone = ''
        try { $null = Get-ModuleZipPrivacyOffenders $zipNeedles $pkgRepo } catch { $pkgNone = $_.Exception.Message }
        if ($pkgCovered.Zips -ne 1 -or $pkgCovered.Judged -ne 2 -or @($pkgCovered.Offenders).Count -ne 0 -or
            -not $pkgMissing.StartsWith('Coverage narrowed silently: ', [StringComparison]::Ordinal) -or
            -not $pkgMissing.Contains('modules-dist/other.zip: listed in modules-dist/modules.json') -or $pkgMissing.Contains('modules-dist/kit.zip') -or
            -not $pkgNone.StartsWith('Coverage narrowed silently: no committed module zip was read', [StringComparison]::Ordinal)) {
            throw ('Public privacy module zip self-test failed: the package inventory did not pass a covered repository, name a whole ' +
                   'missing package and refuse a repository with no zip (covered ' + $pkgCovered.Zips + ' zip(s), ' + $pkgCovered.Judged +
                   ' assembly file(s); missing: ' + $pkgMissing + '; none: ' + $pkgNone + ')')
        }
        $count++
        # ---- lane bl/e ---- ONLY THE EXACT, MERGED PATH COUNTS (Codex's review d6cc3f1d). The pathspec modules-dist/*.zip
        # also lists nested paths and every index stage, and a basename match let modules-dist/archive/kit.zip alone, or a
        # sole stage-2 modules-dist/kit.zip, satisfy the inventory's kit. With modules.json listing kit alone: the nested
        # copy alone is refused as kit.zip not committed; a stage-2 kit.zip alone (staged through update-index --index-info)
        # is refused as not one merged entry.
        [IO.File]::WriteAllText($pkgInventory, '{ "modules": [ { "id": "kit" } ] }')
        [void](Step @('add', '--', 'modules-dist/modules.json') $pkgRepo)
        [void][IO.Directory]::CreateDirectory((Join-Path $pkgRepo 'modules-dist\archive'))
        [IO.File]::Copy((Join-Path $pkgRepo 'modules-dist\kit.zip'), (Join-Path $pkgRepo 'modules-dist\archive\kit.zip'))
        [void](Step @('add', '--', 'modules-dist/archive/kit.zip') $pkgRepo)
        $pkgNested = ''
        try { $null = Get-ModuleZipPrivacyOffenders $zipNeedles $pkgRepo } catch { $pkgNested = $_.Exception.Message }
        [void](Step @('rm', '-q', '--cached', '--', 'modules-dist/archive/kit.zip') $pkgRepo)
        $pkgBlob = Step @('hash-object', '-w', '--', 'modules-dist/kit.zip') $pkgRepo
        $stageStart = [Diagnostics.ProcessStartInfo]::new('git')
        $stageStart.UseShellExecute = $false; $stageStart.CreateNoWindow = $true
        $stageStart.RedirectStandardInput = $true; $stageStart.RedirectStandardOutput = $true; $stageStart.RedirectStandardError = $true
        foreach ($argument in @('-C', $pkgRepo, 'update-index', '--index-info')) { $stageStart.ArgumentList.Add($argument) }
        $stageProcess = [Diagnostics.Process]::Start($stageStart)
        try {
            $stageProcess.StandardInput.Write("100644 " + $pkgBlob + " 2`tmodules-dist/kit.zip`n")
            $stageProcess.StandardInput.Close()
            [void]$stageProcess.StandardOutput.ReadToEnd(); [void]$stageProcess.StandardError.ReadToEnd()
            if (-not $stageProcess.WaitForExit(30000) -or $stageProcess.ExitCode -ne 0) { throw 'Synthetic repository step failed: git update-index --index-info' }
        }
        finally { $stageProcess.Dispose() }
        $pkgStages = Step @('ls-files', '-s', '--', 'modules-dist/kit.zip') $pkgRepo
        $pkgUnmerged = ''
        try { $null = Get-ModuleZipPrivacyOffenders $zipNeedles $pkgRepo } catch { $pkgUnmerged = $_.Exception.Message }
        if (-not $pkgNested.Contains('modules-dist/kit.zip: listed in modules-dist/modules.json, not committed') -or
            $pkgStages -notmatch ' 2\tmodules-dist/kit\.zip$' -or
            -not $pkgUnmerged.Contains('modules-dist/kit.zip: 1 index entry at stage 2, not one merged entry')) {
            throw ('Public privacy module zip self-test failed: a nested or unmerged zip satisfied the inventory (nested: ' + $pkgNested +
                   '; staged as ' + $pkgStages + '; unmerged: ' + $pkgUnmerged + ')')
        }
        $count++
        $casesPassed = $true
    } finally {
        Remove-PrivacyFixtureRoot $fixture
        # A failing case's verdict goes on past this finally, as the removal records its own failure rather than throwing
        # it in the verdict's place (wave-14 review); it is said here, and when every case passed the run fails on it below.
        if ($fixture.RemovalError -and -not $casesPassed) { Write-Host ('The fixture removal failed too: ' + $fixture.RemovalError) }
    }
    # The real fixture went through that removal, and what this run made is gone (N-bd-w11-tests-scripts-1-03,
    # N-bd-w12-review-06): the root, the build\privacy-selftest parent once it is empty, whoever made it, and each folder
    # above it that the run made, unless another run's fixture is inside now. Read after the finally, so it sees what the
    # finally left. When the parent stays, the line after the summary says how much is inside it.
    if (-not $fixture.Removed) { throw 'Public privacy fixture self-test failed: the real fixture was not removed by Remove-PrivacyFixtureRoot.' }
    if ($fixture.RemovalError) { throw ('Public privacy fixture self-test failed: the real fixture could not be removed. ' + $fixture.RemovalError) }
    if (@(Get-PrivacyFixtureLeftovers $fixture).Count -gt 0) {
        throw 'Public privacy fixture self-test failed: the run left its fixture root, or an emptied folder it owns, behind.'
    }
    Write-Host "Public privacy self-test passed: $count cases (path policy, matchers, range mode with merges and the default index mode on synthetic repositories, removed again)."
    if ($fixture.Waited -gt [TimeSpan]::Zero) {
        Write-Host ('Its removal waited ' + [Math]::Round($fixture.Waited.TotalSeconds, 1) +
            ' s for another process to let go of part of the fixture (an editor whose git integration opened a synthetic repository, usually).')
    }
    $parentNote = Get-PrivacyFixtureParentNote $fixture
    if ($parentNote) { Write-Host $parentNote }
    exit 0
}

$identifiers = Get-PrivacyIdentifiers $Identifier $EmployerName ([Environment]::GetEnvironmentVariable('OneDriveCommercial'))
$username = [Environment]::GetEnvironmentVariable('USERNAME')
if ([string]::IsNullOrWhiteSpace($username)) { throw 'The user name must be available for the profile-path check.' }
foreach ($value in @($identifiers) + @($username)) {
    if ($value.Length -lt 2) { throw 'Privacy identifiers must each contain at least two characters.' }
}
$needles = Get-PrivacyNeedles $identifiers $username
$described = "$($identifiers.Count) identifier(s) and the profile path"

if (-not [string]::IsNullOrWhiteSpace($Range)) {
    $scan = Get-RangePrivacyFindings $Range $needles
    if (@($scan.Protected).Count -gt 0) {
        Write-Host "Public privacy range check blocked: $(@($scan.Protected).Count) protected path(s) in the range. No commit contents were scanned."
        foreach ($entry in $scan.Protected) { Write-Host ($entry.Pattern + ' ' + ($entry.Path | ConvertTo-Json -Compress)) }
        exit 1
    }
    if (@($scan.Findings).Count -gt 0) {
        Write-Host "Public privacy range check failed: $(@($scan.Findings).Count) finding(s) in $($scan.Commits) commit(s)."
        foreach ($finding in $scan.Findings) {
            Write-Host ($finding.Commit + ' ' + $finding.Kind + $(if ($finding.Path) { ' ' + ($finding.Path | ConvertTo-Json -Compress) } else { '' }) + ' x' + $finding.Count)
        }
        exit 1
    }
    Write-Host "Public privacy range check passed: $described checked across $($scan.Commits) commit(s): added lines, messages, author and committer lines."
    exit 0
}

$index = Get-IndexPrivacyFindings $needles
if (@($index.Protected).Count -gt 0) {
    Write-Host "Public privacy check blocked: $(@($index.Protected).Count) protected indexed path(s). No indexed contents were scanned."
    foreach ($entry in $index.Protected) { Write-Host ($entry.Pattern + ' ' + ($entry.Path | ConvertTo-Json -Compress)) }
    exit 1
}
if ($index.Matched) {
    Write-Host "Public privacy check failed: $(@($index.Offenders).Count) indexed text file(s) contain a workstation identifier."
    foreach ($path in $index.Offenders) { Write-Host ($path | ConvertTo-Json -Compress) }
    exit 1
}
$zipScan = Get-ModuleZipPrivacyOffenders $needles
if (@($zipScan.Offenders).Count -gt 0) {
    Write-Host ("Public privacy check failed: $(@($zipScan.Offenders).Count) module binary file(s) in committed modules-dist zips " +
                'contain a workstation identifier.')
    foreach ($path in $zipScan.Offenders) { Write-Host ($path | ConvertTo-Json -Compress) }
    exit 1
}
Write-Host ("Public privacy check passed: $described checked across indexed text files and $($zipScan.Judged) assembly file(s) " +
            "in $($zipScan.Zips) committed module zip(s).")
