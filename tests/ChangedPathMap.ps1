#requires -Version 5.1
<#
.SYNOPSIS
    The changed-path map: for every tracked path, the suites that exercise it (N-tests-changed-path-map-01).

.DESCRIPTION
    Dot-sourced by tests\Invoke-ChangedPathSuites.ps1 (the runner) and tests\Test-ChangedPathMap.ps1 (its checks). A
    lane in progress runs only the suites its change can affect; release qualification, the gate and CI keep running
    everything. Selecting too little is the only real failure, so whatever this file cannot place selects the full set.

    The suites, the hand rules and the MSBuild properties the derivation may resolve live in
    tests\changed-path-suites.psd1. The map is DERIVED, in two ways, and hand rules cover only what neither reaches:

      PROJECT FILES. Every tracked .csproj owns every tracked file under its folder (nested projects included, which
      over-selects and never misses). Its Include and Import items, its implicit Directory.Build.props,
      Directory.Build.targets and Directory.Packages.props walked up to the root (packaging\ModuleWatchSet.ps1's rule),
      global.json, and property values naming a tracked file are its inputs. ProjectReference and ModulePayloadProject
      are followed transitively, Private="false" included: a Contracts change must select what compiles against it. A
      suite that builds a project is selected by everything in that project's closure.

      SCRIPT REFERENCES. A suite's entry scripts are read with their comments removed and split into code and prose
      (the PowerShell tokenizer for .ps1, .psm1 and .psd1, where prose is a string literal holding whitespace; the
      literal grammar for .py; other languages lose whole-line comments and are all code). A tracked path either part
      names maps to the suite, but only a path named in code is followed: a named script is read in turn and a named
      project brings its closure, while a script an error message mentions is not. A name is tried as written and by
      every tail of it, from the root and from the script's folder, in either slash style, so "$RepoRoot\tests\x.ps1"
      and "$PSScriptRoot\..\y.ps1" both resolve. A quoted segment chain such as os.path.join(REPO, "src", "x.cs") or
      ROOT / "tools" / "y.ps1" and a Python import of a sibling module are names too. A folder named in code maps
      everything under it when it is at least two segments deep, or when it is a content folder: a top-level folder
      holding no script and no project file (Companions, packs), which scripts read whole by its bare name. A bare name
      of any other top-level folder ('src', 'tests', 'tools') is ignored.

    HAND RULES in the table cover what neither reaches, each with its reason: FULL (the selection's own files, the SDK
    pin), ALWAYS-ONLY (prose, artwork and probes no suite runs), named suites, or ReadBy, for files a named script reads
    by a glob or a directory walk: a ReadBy rule selects every suite that runs one of its readers, so it follows the
    scripts rather than naming suites. A deleted path is placed by the same rules: the projects whose folder held it,
    the scripts that still name it, and the hand rules.

    The committed rendering, tests\changed-path-map.tsv, names every tracked path with its suites and what derived
    them. The runner re-derives the map on every run and refuses to select from a committed map that differs.

    Windows PowerShell 5.1 and PowerShell 7. Reads files and runs git; writes nothing.
#>

$script:PathMapTableRelative = 'tests/changed-path-suites.psd1'
$script:PathMapFileRelative = 'tests/changed-path-map.tsv'
$script:PathMapGateRelative = 'tests/run-gate.ps1'
$script:PathMapScriptExtensions = @('.ps1', '.psm1', '.psd1', '.py', '.mjs', '.cjs', '.js', '.sh')
$script:PathMapImplicitImports = @('Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props')
# Every tracked path must be plain: git quotes a path with control or non-ASCII bytes under core.quotePath, and a space
# or other punctuation would be invisible to the script-reference tokens below. Such a path degrades the whole map.
$script:PathMapPlainPath = '\A[A-Za-z0-9_.\-]+(?:/[A-Za-z0-9_.\-]+)*\z'
$script:PathMapSplitRegex = New-Object Text.RegularExpressions.Regex('[^A-Za-z0-9_.\-/\\]+')
$script:PathMapWhitespace = [char[]]@(' ', "`t", "`r", "`n")
# Python's comments and string literals, in three groups: comment; prose, a triple-quoted literal or one holding a space
# or tab; code, any other literal. Triple quotes come first so '""' is not read as an empty string. Two native replaces
# split a script with these (a PowerShell loop over the literals of the largest script here took six seconds). The
# apostrophe is built from its code point so the pattern needs no PowerShell quote escaping.
function New-PathMapPythonRegex([bool]$KeepOnlyProse) {
    $q = [string][char]39
    $parts = @()
    foreach ($d in @('"', $q)) {
        $parts += , @(($d + '(?:[^' + $d + '\\\r\n \t]|\\.)*[ \t](?:[^' + $d + '\\\r\n]|\\.)*' + $d), ($d + '(?:[^' + $d + '\\\r\n]|\\.)*' + $d))
    }
    $literals = '(?<comment>#[^\r\n]*)' +
        '|(?<prose>""".*?"""|' + $q + $q + $q + '.*?' + $q + $q + $q + '|' + $parts[0][0] + '|' + $parts[1][0] + ')' +
        '|(?<code>' + $parts[0][1] + '|' + $parts[1][1] + ')'
    # With every other character matched too, a replace keeps only the prose.
    if ($KeepOnlyProse) { $literals += '|[^"#' + $q + ']+|.' }
    return New-Object Text.RegularExpressions.Regex('(?s)' + $literals)
}
$script:PathMapPythonCodeRegex = New-PathMapPythonRegex $false
$script:PathMapPythonProseRegex = New-PathMapPythonRegex $true
$script:PathMapChainRegex = New-Object Text.RegularExpressions.Regex(
    '["''][A-Za-z0-9_.\-]+["''](?:\s*[,/]\s*["''][A-Za-z0-9_.\-]+["''])+')
$script:PathMapChainJoinRegex = New-Object Text.RegularExpressions.Regex('["'']\s*[,/]\s*["'']')
$script:PathMapPythonImportRegex = New-Object Text.RegularExpressions.Regex(
    '(?m)^[ \t]*(?:from[ \t]+(?<from>[A-Za-z_][A-Za-z0-9_.]*)[ \t]+import\b|import[ \t]+(?<import>[A-Za-z_][A-Za-z0-9_.]*(?:[ \t]*,[ \t]*[A-Za-z_][A-Za-z0-9_.]*)*))')
$script:PathMapPropertyRegex = New-Object Text.RegularExpressions.Regex('\$\((?<name>[A-Za-z_][A-Za-z0-9_.\-]*)\)')

function Invoke-PathMapGit([string]$RepoRoot, [string[]]$Arguments) {
    # stdout lines; stderr discarded; any exit code but 0 throws. Under Continue for the one native call, so a git
    # warning on stderr is not a terminating error under Windows PowerShell 5.1 (Get-ChangeScope.ps1's shape).
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $lines = @(& git -C $RepoRoot -c core.quotePath=true @Arguments 2>$null | ForEach-Object { "$_" })
        $code = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $saved }
    if ($code -ne 0) { throw ('git ' + ($Arguments -join ' ') + ' exited ' + $code) }
    return , $lines
}

function Get-PathMapValue($Table, [string]$Key, $Default) {
    if ($Table -is [Collections.IDictionary] -and $Table.Contains($Key)) { return $Table[$Key] }
    return $Default
}

function ConvertTo-PathMapGlobRegex([string]$Glob) {
    # '**/' any number of folders, '**' anything, '*' within one segment, '?' one character. Case-sensitive, as git is.
    $builder = New-Object Text.StringBuilder
    [void]$builder.Append('\A')
    for ($index = 0; $index -lt $Glob.Length; $index++) {
        $char = $Glob[$index]
        if ($char -eq '*') {
            if ($index + 1 -lt $Glob.Length -and $Glob[$index + 1] -eq '*') {
                if ($index + 2 -lt $Glob.Length -and $Glob[$index + 2] -eq '/') { [void]$builder.Append('(?:[^/]+/)*'); $index += 2 }
                else { [void]$builder.Append('.*'); $index += 1 }
            }
            else { [void]$builder.Append('[^/]*') }
        }
        elseif ($char -eq '?') { [void]$builder.Append('[^/]') }
        else { [void]$builder.Append([Text.RegularExpressions.Regex]::Escape([string]$char)) }
    }
    [void]$builder.Append('\z')
    return New-Object Text.RegularExpressions.Regex($builder.ToString())
}

function Resolve-PathMapRelative([string]$BaseDirectory, [string]$Value) {
    # A repository-relative, forward-slash path with '.' and '..' collapsed, or $null when it is rooted or climbs out.
    $text = $Value.Replace('\', '/')
    if ($text -match '\A[A-Za-z]:' -or $text.StartsWith('/')) { return $null }
    $stack = New-Object 'Collections.Generic.List[string]'
    $all = @()
    if ($BaseDirectory) { $all += $BaseDirectory.Split('/') }
    $all += $text.Split('/')
    foreach ($segment in $all) {
        if ($segment -eq '' -or $segment -eq '.') { continue }
        if ($segment -eq '..') {
            if ($stack.Count -eq 0) { return $null }
            $stack.RemoveAt($stack.Count - 1)
            continue
        }
        $stack.Add($segment)
    }
    return ($stack -join '/')
}

function Get-PathMapParent([string]$Path) {
    $slash = $Path.LastIndexOf('/')
    if ($slash -lt 0) { return '' }
    return $Path.Substring(0, $slash)
}

function Test-PathMapScript([string]$Path) {
    $extension = [IO.Path]::GetExtension($Path).ToLowerInvariant()
    return ($script:PathMapScriptExtensions -contains $extension)
}

function Read-PathMapTable([string]$RepoRoot) {
    # The data file is parsed, never run: SafeGetValue accepts literals only, the rule Import-PowerShellDataFile applies,
    # without autoloading a module (a Windows PowerShell child of pwsh can autoload PowerShell 7's Utility manifest).
    $path = Join-Path $RepoRoot ($script:PathMapTableRelative.Replace('/', '\'))
    if (-not [IO.File]::Exists($path)) { throw ('the suite table is missing: ' + $script:PathMapTableRelative) }
    $tokens = $null
    $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseInput([IO.File]::ReadAllText($path), [ref]$tokens, [ref]$errors)
    if ($errors.Count -gt 0) { throw ('the suite table does not parse: ' + $errors[0].Message) }
    $hashtable = $ast.Find({ param($node) $node -is [Management.Automation.Language.HashtableAst] }, $false)
    if ($null -eq $hashtable) { throw 'the suite table holds no hashtable' }
    $data = $hashtable.SafeGetValue()

    $suites = New-Object 'Collections.Generic.List[object]'
    $ids = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    $order = 0
    foreach ($raw in @(Get-PathMapValue $data 'Suites' @())) {
        $id = [string](Get-PathMapValue $raw 'Id' '')
        if ($id -cnotmatch '\A[a-z0-9]+(?:-[a-z0-9]+)*\z') { throw ("a suite id is not lower-case words joined by hyphens: '" + $id + "'") }
        if (-not $ids.Add($id)) { throw ('the suite id ' + $id + ' appears twice') }
        $entries = @(Get-PathMapValue $raw 'Entries' @() | ForEach-Object { [string]$_ })
        $run = @(Get-PathMapValue $raw 'Run' @())
        if ($entries.Count -eq 0) { throw ('suite ' + $id + ' names no entries') }
        if ($run.Count -eq 0) { throw ('suite ' + $id + ' has no run steps') }
        $suites.Add([pscustomobject]@{
            Id      = $id
            Order   = $order
            Gate    = [string](Get-PathMapValue $raw 'Gate' '')
            InGate  = [bool](Get-PathMapValue $raw 'InGate' $true)
            Always  = [bool](Get-PathMapValue $raw 'Always' $false)
            Needs   = @(Get-PathMapValue $raw 'Needs' @() | ForEach-Object { [string]$_ })
            Entries = $entries
            Run     = $run
            Reason  = [string](Get-PathMapValue $raw 'Reason' '')
        })
        $order++
    }
    if ($suites.Count -eq 0) { throw 'the suite table names no suites' }
    foreach ($suite in $suites) {
        foreach ($need in $suite.Needs) {
            if (-not $ids.Contains($need)) { throw ('suite ' + $suite.Id + ' needs ' + $need + ', which is not a suite') }
        }
        if ($suite.Always -and -not $suite.Reason) { throw ('suite ' + $suite.Id + ' runs on every range but gives no reason') }
    }

    $rules = New-Object 'Collections.Generic.List[object]'
    $ruleNames = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($raw in @(Get-PathMapValue $data 'HandRules' @())) {
        $name = [string](Get-PathMapValue $raw 'Name' '')
        if ($name -cnotmatch '\A[a-z0-9]+(?:-[a-z0-9]+)*\z') { throw ("a hand rule name is not lower-case words joined by hyphens: '" + $name + "'") }
        if (-not $ruleNames.Add($name)) { throw ('the hand rule ' + $name + ' appears twice') }
        $reason = [string](Get-PathMapValue $raw 'Reason' '')
        if ($reason.Trim().Length -eq 0) { throw ('hand rule ' + $name + ' gives no reason') }
        $paths = @(Get-PathMapValue $raw 'Paths' @() | ForEach-Object { [string]$_ })
        if ($paths.Count -eq 0) { throw ('hand rule ' + $name + ' names no paths') }
        $select = @(Get-PathMapValue $raw 'Select' @() | ForEach-Object { [string]$_ })
        $readBy = @(Get-PathMapValue $raw 'ReadBy' @() | ForEach-Object { [string]$_ })
        $kind = 'suites'
        if ($readBy.Count -gt 0) {
            # The paths are read by these scripts in a way no name shows (a glob, a directory walk): every suite that
            # runs one of the scripts is selected, so the rule follows the scripts rather than naming suites.
            if ($select.Count -gt 0) { throw ('hand rule ' + $name + ' gives both Select and ReadBy') }
            $kind = 'readby'
        }
        elseif ($select.Count -eq 1 -and $select[0] -ceq 'FULL') { $kind = 'full'; $select = @() }
        elseif ($select.Count -eq 1 -and $select[0] -ceq 'ALWAYS-ONLY') { $kind = 'inert'; $select = @() }
        elseif ($select.Count -eq 0) { throw ('hand rule ' + $name + ' selects nothing; use FULL or ALWAYS-ONLY to say so') }
        foreach ($suiteId in $select) {
            if (-not $ids.Contains($suiteId)) { throw ('hand rule ' + $name + ' selects ' + $suiteId + ', which is not a suite') }
        }
        $rules.Add([pscustomobject]@{
            Name    = $name
            Paths   = $paths
            Regexes = @($paths | ForEach-Object { ConvertTo-PathMapGlobRegex $_ })
            Kind    = $kind
            Suites  = $select
            ReadBy  = $readBy
            Reason  = $reason
        })
    }

    $properties = @{}
    $rawProperties = Get-PathMapValue $data 'MSBuildProperties' @{}
    foreach ($key in @($rawProperties.Keys)) {
        $entry = $rawProperties[$key]
        $reason = [string](Get-PathMapValue $entry 'Reason' '')
        if ($reason.Trim().Length -eq 0) { throw ('MSBuild property ' + $key + ' gives no reason') }
        $value = Get-PathMapValue $entry 'Value' $null
        $skip = [bool](Get-PathMapValue $entry 'Skip' $false)
        $prefix = [bool](Get-PathMapValue $entry 'Prefix' $false)
        if ($skip -eq ($null -ne $value)) { throw ('MSBuild property ' + $key + ' must give exactly one of Value and Skip') }
        if ($null -ne $value -and [string]$value -cne '{RepoRoot}') { throw ('MSBuild property ' + $key + ' may only resolve to {RepoRoot}') }
        $properties[[string]$key] = [pscustomobject]@{ Name = [string]$key; Skip = $skip; Prefix = $prefix; Reason = $reason }
    }

    $tokens = @{}
    $rawTokens = Get-PathMapValue $data 'RunTokens' @{}
    foreach ($key in @($rawTokens.Keys)) { $tokens[[string]$key] = [string]$rawTokens[$key] }

    return [pscustomobject]@{
        Suites     = $suites.ToArray()
        SuiteIds   = $ids
        HandRules  = $rules.ToArray()
        Properties = $properties
        RunTokens  = $tokens
    }
}

function Get-PathMapStepPaths($Suite) {
    # Every repository path a suite's run steps name, for the gate-coverage check: Ps1, Helper, a Native command given as
    # a repository path, and every argument that starts with {RepoRoot}.
    $paths = New-Object 'Collections.Generic.List[string]'
    foreach ($step in $Suite.Run) {
        foreach ($key in @('Ps1', 'Helper')) {
            $value = [string](Get-PathMapValue $step $key '')
            if ($value) { $paths.Add((Resolve-PathMapRelative '' $value)) }
        }
        $values = @([string](Get-PathMapValue $step 'Native' '')) + @(Get-PathMapValue $step 'Args' @() | ForEach-Object { [string]$_ })
        foreach ($value in $values) {
            if ($value.StartsWith('{RepoRoot}')) {
                $paths.Add((Resolve-PathMapRelative '' $value.Substring('{RepoRoot}'.Length).TrimStart('\', '/')))
            }
        }
    }
    return , $paths.ToArray()
}

function Split-PathMapScriptText([string]$Text, [string]$Path) {
    # A script's text in two parts, comments dropped. Code: what the script runs or reads by name. Prose: string
    # literals that hold whitespace (messages, help text, here-strings). A path named only in prose maps to the suite
    # but is not followed: error text such as '(run by tests\run-gate.ps1 and build.yml)' otherwise pulled every gate
    # step into every suite. PowerShell is split by its own tokenizer and Python by its literal grammar; other
    # languages lose whole-line comments only and are all code, which follows more and never less.
    $extension = [IO.Path]::GetExtension($Path).ToLowerInvariant()
    $code = New-Object Text.StringBuilder
    $prose = New-Object Text.StringBuilder
    $cuts = New-Object 'Collections.Generic.List[int[]]'
    if (@('.ps1', '.psm1', '.psd1') -contains $extension) {
        $tokens = $null
        $errors = $null
        [void][Management.Automation.Language.Parser]::ParseInput($Text, [ref]$tokens, [ref]$errors)
        $commentKind = [Management.Automation.Language.TokenKind]::Comment
        foreach ($token in $tokens) {
            if ($token.Kind -ne $commentKind) {
                if ($token -isnot [Management.Automation.Language.StringToken]) { continue }
                $tokenText = $token.Text
                if ($tokenText.IndexOfAny($script:PathMapWhitespace) -lt 0) { continue }
                [void]$prose.Append($tokenText).Append("`n")
            }
            $cuts.Add([int[]]@($token.Extent.StartOffset, $token.Extent.EndOffset))
        }
    }
    elseif ($extension -eq '.py') {
        return [pscustomobject]@{
            Code  = $script:PathMapPythonCodeRegex.Replace($Text, '${code} ')
            Prose = $script:PathMapPythonProseRegex.Replace($Text, '${prose} ')
        }
    }
    else {
        $pattern = if (@('.mjs', '.cjs', '.js') -contains $extension) { '(?m)^[ \t]*(?://|/\*|\*).*$' } else { '(?m)^[ \t]*#.*$' }
        return [pscustomobject]@{ Code = [Text.RegularExpressions.Regex]::Replace($Text, $pattern, ''); Prose = '' }
    }
    # Substring, not Append(string, int, int): PowerShell binds that call to the char[] overload and copies the whole
    # text once per cut, which on the largest script here ran for minutes.
    $cursor = 0
    foreach ($cut in $cuts) {
        if ($cut[0] -gt $cursor) { [void]$code.Append($Text.Substring($cursor, $cut[0] - $cursor)) }
        [void]$code.Append(' ')
        $cursor = $cut[1]
    }
    if ($cursor -lt $Text.Length) { [void]$code.Append($Text.Substring($cursor)) }
    return [pscustomobject]@{ Code = $code.ToString(); Prose = $prose.ToString() }
}

function Get-PathMapWords([string]$Text) {
    # Every run of path characters, once: one native split and one native union, because a PowerShell loop over the
    # regex matches of the largest script here (2.7 MB) took five seconds.
    $words = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    $words.UnionWith([string[]]$script:PathMapSplitRegex.Split($Text))
    [void]$words.Remove('')
    return , $words
}

function New-PathMapContext([string]$RepoRoot, $Table) {
    $root = [IO.Path]::GetFullPath($RepoRoot).TrimEnd('\', '/')
    $listed = Invoke-PathMapGit $root @('ls-files')
    $tracked = New-Object 'Collections.Generic.List[string]'
    $degraded = New-Object 'Collections.Generic.List[string]'
    # ls-files lists an unmerged path once per stage, which is how this file knows a path is unmerged: git diff against
    # a commit reports a conflicted file as modified, not as unmerged.
    $listedOnce = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    $unmerged = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($line in $listed) {
        if ($line.Length -eq 0) { continue }
        if (-not $listedOnce.Add($line)) { [void]$unmerged.Add($line); continue }
        if ($line -cnotmatch $script:PathMapPlainPath) {
            $degraded.Add('a tracked path is not plain letters, digits, dot, hyphen, underscore and slash: ' + $line)
            continue
        }
        # Tracked means present in the working tree: the suites test the working tree, and a path deleted from it but
        # still in the index is a deletion.
        if ([IO.File]::Exists((Join-Path $root $line.Replace('/', '\')))) { $tracked.Add($line) }
    }
    $tracked.Sort([StringComparer]::Ordinal)
    $trackedSet = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    $leafNames = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    $under = New-Object 'Collections.Generic.Dictionary[string,Collections.Generic.List[string]]' ([StringComparer]::Ordinal)
    $topDirs = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    $codeTopDirs = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($path in $tracked) {
        [void]$trackedSet.Add($path)
        $leafNames.UnionWith([string[]]$path.Split('/'))
        $slash = $path.LastIndexOf('/')
        while ($slash -gt 0) {
            $parent = $path.Substring(0, $slash)
            if (-not $under.ContainsKey($parent)) { $under[$parent] = New-Object 'Collections.Generic.List[string]' }
            $under[$parent].Add($path)
            $slash = $parent.LastIndexOf('/')
        }
        $first = $path.IndexOf('/')
        if ($first -gt 0) {
            $top = $path.Substring(0, $first)
            [void]$topDirs.Add($top)
            if ((Test-PathMapScript $path) -or (Test-PathMapProjectFile $path)) { [void]$codeTopDirs.Add($top) }
        }
    }
    # A content folder: a top-level folder that holds no script and no project file (Companions, packs, modules-dist).
    # Scripts read one whole by its bare name (Join-Path $RepoRoot 'Companions'), so a bare name in code maps all of it.
    # A bare name of any other top-level folder ('src', 'tests', 'tools') is ignored: its files are placed by projects
    # and scripts, and a script that names it is as likely to build a path elsewhere as to read the folder whole.
    $topDirs.ExceptWith($codeTopDirs)
    return [pscustomobject]@{
        Root        = $root
        Table       = $Table
        Tracked     = $tracked.ToArray()
        TrackedSet  = $trackedSet
        LeafNames   = $leafNames
        ContentDirs = $topDirs
        Under       = $under
        Degraded    = $degraded
        Unmerged    = $unmerged
        Projects    = (New-Object 'Collections.Generic.Dictionary[string,object]' ([StringComparer]::Ordinal))
        Closures    = (New-Object 'Collections.Generic.Dictionary[string,object]' ([StringComparer]::Ordinal))
        ScriptRefs  = (New-Object 'Collections.Generic.Dictionary[string,object]' ([StringComparer]::Ordinal))
        TopDirNames = (New-Object 'Collections.Generic.SortedSet[string]' ([StringComparer]::Ordinal))
    }
}

function Resolve-PathMapMsbuildValue($Context, [string]$Value, [string]$ProjectDirectory, [string]$FileDirectory, [bool]$IsItem) {
    # One item or import value. Status: file, dir, skip (known not to be repository input), outside, untracked (a
    # repository path git does not track), or degraded (a property this table cannot resolve, for an item or import).
    $text = $Value.Trim()
    if ($text.Length -eq 0) { return @{ Status = 'skip' } }
    if ($text -match '[@%]\(') { return @{ Status = 'skip' } }
    $base = $ProjectDirectory
    $property = $script:PathMapPropertyRegex.Match($text)
    if ($property.Success) {
        $name = $property.Groups['name'].Value
        if ($property.Index -eq 0 -and ($name -ieq 'MSBuildThisFileDirectory' -or $name -ieq 'MSBuildProjectDirectory' -or
                ($Context.Table.Properties.ContainsKey($name) -and -not $Context.Table.Properties[$name].Skip))) {
            if ($name -ieq 'MSBuildThisFileDirectory') { $base = $FileDirectory }
            elseif ($name -ieq 'MSBuildProjectDirectory') { $base = $ProjectDirectory }
            else { $base = '' }
            $text = $text.Substring($property.Length).TrimStart('\', '/')
        }
        $remaining = $script:PathMapPropertyRegex.Matches($text)
        foreach ($match in $remaining) {
            $rest = $match.Groups['name'].Value
            $known = $Context.Table.Properties.ContainsKey($rest) -and $Context.Table.Properties[$rest].Skip
            if (-not $known) {
                foreach ($candidate in $Context.Table.Properties.Values) {
                    if ($candidate.Prefix -and $candidate.Skip -and $rest.StartsWith($candidate.Name, [StringComparison]::Ordinal)) { $known = $true; break }
                }
            }
            if ($known) { return @{ Status = 'skip' } }
            if ($IsItem) { return @{ Status = 'degraded'; Name = $rest } }
            return @{ Status = 'skip' }
        }
    }
    if ($text -match '[\*\?]') {
        # A wildcard names a set: watch the deepest wildcard-free folder, a superset of the glob (ModuleWatchSet.ps1's rule).
        $keep = New-Object 'Collections.Generic.List[string]'
        foreach ($segment in ($text -split '[\\/]')) {
            if ($segment -match '[\*\?]') { break }
            $keep.Add($segment)
        }
        $relative = Resolve-PathMapRelative $base ($keep -join '/')
        if ($null -eq $relative) { return @{ Status = 'outside' } }
        if ($relative -eq '' -or $Context.Under.ContainsKey($relative)) { return @{ Status = 'dir'; Path = $relative } }
        return @{ Status = 'untracked'; Path = $relative }
    }
    $relative = Resolve-PathMapRelative $base $text
    if ($null -eq $relative -or $relative -eq '') { return @{ Status = 'outside' } }
    if ($Context.TrackedSet.Contains($relative)) { return @{ Status = 'file'; Path = $relative } }
    if ($Context.Under.ContainsKey($relative)) { return @{ Status = 'dir'; Path = $relative } }
    return @{ Status = 'untracked'; Path = $relative }
}

function Add-PathMapMsbuildFile($Context, $Project, [string]$FileRelative, $Visited) {
    if (-not $Visited.Add($FileRelative)) { return }
    $full = Join-Path $Context.Root $FileRelative.Replace('/', '\')
    $document = New-Object Xml.XmlDocument
    $document.XmlResolver = $null
    try { $document.LoadXml([IO.File]::ReadAllText($full)) }
    catch {
        $Context.Degraded.Add('could not parse ' + $FileRelative + ': ' + $_.Exception.Message)
        return
    }
    $fileDirectory = Get-PathMapParent $FileRelative
    foreach ($node in @($document.SelectNodes('//*'))) {
        $name = $node.LocalName
        if ($name -ceq 'Import') {
            $value = [string]$node.GetAttribute('Project')
            if (-not $value) { continue }
            $resolved = Resolve-PathMapMsbuildValue $Context $value $fileDirectory $fileDirectory $true
            if ($resolved.Status -eq 'file') {
                [void]$Project.Direct.Add($resolved.Path)
                Add-PathMapMsbuildFile $Context $Project $resolved.Path $Visited
            }
            elseif ($resolved.Status -eq 'degraded') {
                $Context.Degraded.Add($FileRelative + ': unresolved MSBuild property $(' + $resolved.Name + ') in Import ' + $value)
            }
            elseif ($resolved.Status -eq 'untracked') { [void]$Project.Mentions.Add($resolved.Path) }
            continue
        }
        $include = [string]$node.GetAttribute('Include')
        if ($include) {
            foreach ($part in $include.Split(';')) {
                $resolved = Resolve-PathMapMsbuildValue $Context $part $Project.Directory $fileDirectory $true
                $isReference = ($name -ceq 'ProjectReference' -or $name -ceq 'ModulePayloadProject')
                switch ($resolved.Status) {
                    'file' {
                        [void]$Project.Direct.Add($resolved.Path)
                        if ($isReference) { [void]$Project.References.Add($resolved.Path) }
                        elseif (Test-PathMapScript $resolved.Path) { [void]$Project.Scripts.Add($resolved.Path) }
                    }
                    'dir' {
                        if ($resolved.Path -eq '') { $Context.Degraded.Add($FileRelative + ': ' + $name + " '" + $part + "' names the whole repository") }
                        else { foreach ($path in $Context.Under[$resolved.Path]) { [void]$Project.Direct.Add($path) } }
                    }
                    'degraded' { $Context.Degraded.Add($FileRelative + ': unresolved MSBuild property $(' + $resolved.Name + ') in ' + $name + " '" + $part.Trim() + "'") }
                    'untracked' {
                        [void]$Project.Mentions.Add($resolved.Path)
                        # A reference to a project git does not track: the project it builds cannot be read, so the map
                        # cannot say what the reference brings in (ModuleWatchSet.ps1 reports the same case as degraded).
                        if ($isReference) { $Context.Degraded.Add($FileRelative + ': ' + $name + ' names a project git does not track: ' + $resolved.Path) }
                    }
                }
            }
            continue
        }
        if ($node.HasChildNodes -and $node.ChildNodes.Count -eq 1 -and $node.FirstChild.NodeType -eq [Xml.XmlNodeType]::Text) {
            # A property value naming a tracked file (ApplicationIcon, ApplicationManifest and the like).
            foreach ($part in $node.InnerText.Split(';')) {
                $resolved = Resolve-PathMapMsbuildValue $Context $part $Project.Directory $fileDirectory $false
                if ($resolved.Status -eq 'file') {
                    [void]$Project.Direct.Add($resolved.Path)
                    if (Test-PathMapScript $resolved.Path) { [void]$Project.Scripts.Add($resolved.Path) }
                }
            }
        }
    }
}

function Get-PathMapProject($Context, [string]$ProjectRelative) {
    if ($Context.Projects.ContainsKey($ProjectRelative)) { return $Context.Projects[$ProjectRelative] }
    $directory = Get-PathMapParent $ProjectRelative
    $project = [pscustomobject]@{
        Path       = $ProjectRelative
        Directory  = $directory
        Direct     = (New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal))
        Scripts    = (New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal))
        References = (New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal))
        Mentions   = (New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal))
    }
    $Context.Projects[$ProjectRelative] = $project
    # Ownership: every tracked file under the project's folder, nested projects included.
    if ($directory -and $Context.Under.ContainsKey($directory)) {
        foreach ($path in $Context.Under[$directory]) { [void]$project.Direct.Add($path) }
    }
    $visited = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    Add-PathMapMsbuildFile $Context $project $ProjectRelative $visited
    # Implicit imports, from the project's folder up to the root, and the SDK pin every project builds under.
    $walk = $directory
    while ($true) {
        foreach ($implicit in $script:PathMapImplicitImports) {
            $candidate = if ($walk) { $walk + '/' + $implicit } else { $implicit }
            if ($Context.TrackedSet.Contains($candidate)) {
                [void]$project.Direct.Add($candidate)
                Add-PathMapMsbuildFile $Context $project $candidate $visited
            }
        }
        if (-not $walk) { break }
        $walk = Get-PathMapParent $walk
    }
    if ($Context.TrackedSet.Contains('global.json')) { [void]$project.Direct.Add('global.json') }
    return $project
}

function Get-PathMapClosure($Context, [string]$ProjectRelative, $Stack) {
    if ($Context.Closures.ContainsKey($ProjectRelative)) { return $Context.Closures[$ProjectRelative] }
    if ($null -eq $Stack) { $Stack = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal) }
    if (-not $Stack.Add($ProjectRelative)) {
        $Context.Degraded.Add('project reference cycle through ' + $ProjectRelative)
        return $null
    }
    $project = Get-PathMapProject $Context $ProjectRelative
    $closure = [pscustomobject]@{
        Files    = (New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal))
        Scripts  = (New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal))
        Projects = (New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal))
        Mentions = (New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal))
    }
    $closure.Files.UnionWith($project.Direct)
    $closure.Scripts.UnionWith($project.Scripts)
    $closure.Mentions.UnionWith($project.Mentions)
    [void]$closure.Projects.Add($ProjectRelative)
    foreach ($reference in $project.References) {
        $inner = Get-PathMapClosure $Context $reference $Stack
        if ($null -eq $inner) { continue }
        $closure.Files.UnionWith($inner.Files)
        $closure.Scripts.UnionWith($inner.Scripts)
        $closure.Projects.UnionWith($inner.Projects)
        $closure.Mentions.UnionWith($inner.Mentions)
    }
    [void]$Stack.Remove($ProjectRelative)
    $Context.Closures[$ProjectRelative] = $closure
    return $closure
}

function Get-PathMapTokenCandidates([string]$Directory, [string]$Token) {
    # The repository paths one normalized token can name. A token that starts with ./ or ../ is relative to the
    # script's folder. Any other token, and every tail of it, is tried from the root and from the script's folder: a
    # variable is not a path character, so "$RepoRoot\tests\x.ps1" reaches here as RepoRoot/tests/x.ps1, whose tail
    # tests/x.ps1 is the path. A tail that starts with ../ is relative to the script's folder, as $PSScriptRoot\..\y is.
    $candidates = New-Object 'Collections.Generic.List[string]'
    if ($Token.StartsWith('./') -or $Token.StartsWith('../')) {
        $candidates.Add((Resolve-PathMapRelative $Directory $Token))
        return , $candidates
    }
    $segments = $Token.Split('/')
    if ($Token -cmatch $script:PathMapPlainPath -and $Token -cnotmatch '(?:\A|/)\.\.?(?:/|\z)') {
        # The common case, no empty, '.' or '..' segment: every tail as it is, from the root and from the folder.
        for ($start = 0; $start -lt $segments.Length; $start++) {
            $tail = [string]::Join('/', $segments, $start, $segments.Length - $start)
            $candidates.Add($tail)
            if ($Directory) { $candidates.Add($Directory + '/' + $tail) }
        }
        return , $candidates
    }
    for ($start = 0; $start -lt $segments.Length; $start++) {
        $tail = [string]::Join('/', $segments, $start, $segments.Length - $start)
        if ($tail.Length -eq 0) { continue }
        if ($segments[$start] -eq '..') { $candidates.Add((Resolve-PathMapRelative $Directory $tail)); continue }
        if ($segments[$start] -eq '' -or $segments[$start] -eq '.') { continue }
        $candidates.Add((Resolve-PathMapRelative '' $tail))
        if ($Directory) { $candidates.Add((Resolve-PathMapRelative $Directory $tail)) }
    }
    return , $candidates
}

function Get-PathMapScriptRefs($Context, [string]$ScriptRelative) {
    # What one script names. Files: every tracked file it names, in code or in prose. Code: the files it names in code,
    # which are the only ones followed (a named script is read in turn, a named project brings its closure). Dirs: the
    # tracked folders at least two segments deep it names in code. Words: every token, for a deleted path the script
    # may still name (Test-PathMapScriptNames indexes them by last segment on first use).
    if ($Context.ScriptRefs.ContainsKey($ScriptRelative)) { return $Context.ScriptRefs[$ScriptRelative] }
    $directory = Get-PathMapParent $ScriptRelative
    $refs = [pscustomobject]@{
        Path      = $ScriptRelative
        Directory = $directory
        Files     = (New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal))
        Code      = (New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal))
        Dirs      = (New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal))
        TopDirs   = (New-Object 'Collections.Generic.SortedSet[string]' ([StringComparer]::Ordinal))
        Words     = (New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal))
        ByLeaf    = $null
    }
    $Context.ScriptRefs[$ScriptRelative] = $refs
    $full = Join-Path $Context.Root $ScriptRelative.Replace('/', '\')
    try { $text = [IO.File]::ReadAllText($full) }
    catch { $Context.Degraded.Add('could not read ' + $ScriptRelative + ': ' + $_.Exception.Message); return $refs }
    $parts = Split-PathMapScriptText $text $ScriptRelative
    $codeWords = Get-PathMapWords $parts.Code
    foreach ($match in $script:PathMapChainRegex.Matches($parts.Code)) {
        [void]$codeWords.Add($script:PathMapChainJoinRegex.Replace($match.Value, '/').Trim('"', [char]39))
    }
    if ([IO.Path]::GetExtension($ScriptRelative) -ieq '.py') {
        foreach ($match in $script:PathMapPythonImportRegex.Matches($parts.Code)) {
            $names = if ($match.Groups['from'].Success) { @($match.Groups['from'].Value) } else { @($match.Groups['import'].Value -split '\s*,\s*') }
            foreach ($moduleName in $names) { [void]$codeWords.Add($moduleName.Replace('.', '/') + '.py') }
        }
    }
    $proseWords = Get-PathMapWords $parts.Prose
    $proseWords.ExceptWith($codeWords)
    $refs.Words.UnionWith($codeWords)
    $refs.Words.UnionWith($proseWords)
    $leafNames = $Context.LeafNames
    $tracked = $Context.TrackedSet
    $under = $Context.Under
    foreach ($inCode in @($true, $false)) {
        $words = if ($inCode) { $codeWords } else { $proseWords }
        foreach ($rawToken in $words) {
            $token = $rawToken.Replace('\', '/').TrimEnd('.').TrimEnd('/')
            $leaf = $token.Substring($token.LastIndexOf('/') + 1)
            # Only a token ending in the name of some tracked file or folder can name one.
            if (-not $leafNames.Contains($leaf)) { continue }
            foreach ($candidate in (Get-PathMapTokenCandidates $directory $token)) {
                if ($null -eq $candidate -or $candidate.Length -eq 0) { continue }
                if ($tracked.Contains($candidate)) {
                    [void]$refs.Files.Add($candidate)
                    if ($inCode) { [void]$refs.Code.Add($candidate) }
                }
                elseif ($inCode -and $under.ContainsKey($candidate)) {
                    if ($candidate.IndexOf('/') -ge 0) { [void]$refs.Dirs.Add($candidate) }
                    else { [void]$refs.TopDirs.Add($candidate); [void]$Context.TopDirNames.Add($candidate) }
                }
            }
        }
    }
    return $refs
}

function Test-PathMapScriptNames($Refs, [string]$Path, $ContentDirs) {
    # Whether a scanned script names $Path, which need not be tracked: by a kept token, or by a named folder holding it.
    foreach ($directory in $Refs.Dirs) {
        if ($Path.StartsWith($directory + '/', [StringComparison]::Ordinal)) { return $true }
    }
    $first = $Path.IndexOf('/')
    if ($first -gt 0 -and $Refs.TopDirs.Contains($Path.Substring(0, $first)) -and $ContentDirs.Contains($Path.Substring(0, $first))) { return $true }
    if ($null -eq $Refs.ByLeaf) {
        $index = New-Object 'Collections.Generic.Dictionary[string,Collections.Generic.List[string]]' ([StringComparer]::Ordinal)
        foreach ($rawToken in $Refs.Words) {
            $token = $rawToken.Replace('\', '/').TrimEnd('.').TrimEnd('/')
            $tokenLeaf = $token.Substring($token.LastIndexOf('/') + 1)
            if (-not $index.ContainsKey($tokenLeaf)) { $index[$tokenLeaf] = New-Object 'Collections.Generic.List[string]' }
            $index[$tokenLeaf].Add($token)
        }
        $Refs.ByLeaf = $index
    }
    $leaf = $Path.Substring($Path.LastIndexOf('/') + 1)
    if (-not $Refs.ByLeaf.ContainsKey($leaf)) { return $false }
    foreach ($token in $Refs.ByLeaf[$leaf]) {
        foreach ($candidate in (Get-PathMapTokenCandidates $Refs.Directory $token)) {
            if ($candidate -ceq $Path) { return $true }
        }
    }
    return $false
}

function Add-PathMapSuiteFile($Inputs, [string]$Path, [string]$Basis) {
    $files = $Inputs.Files
    if (-not $files.ContainsKey($Path)) { $files[$Path] = $Basis }
    elseif ($files[$Path] -cne $Basis) { $files[$Path] = 'project+script' }
}

function Add-PathMapSuiteProject($Context, $Inputs, [string]$ProjectPath) {
    if ($Inputs.Projects.Contains($ProjectPath)) { return }
    $closure = Get-PathMapClosure $Context $ProjectPath $null
    if ($null -eq $closure) { return }
    $files = $Inputs.Files
    foreach ($path in $closure.Files) {
        if (-not $files.ContainsKey($path)) { $files[$path] = 'project' }
        elseif ($files[$path] -ceq 'script') { $files[$path] = 'project+script' }
    }
    foreach ($path in $closure.Scripts) { if ($Inputs.Queued.Add($path)) { $Inputs.Queue.Enqueue($path) } }
    $Inputs.Projects.UnionWith($closure.Projects)
    $Inputs.Mentions.UnionWith($closure.Mentions)
}

function Get-PathMapSuiteInputs($Context, $Suite) {
    $inputs = [pscustomobject]@{
        Files    = (New-Object 'Collections.Generic.Dictionary[string,string]' ([StringComparer]::Ordinal))
        Projects = (New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal))
        Mentions = (New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal))
        Scripts  = (New-Object 'Collections.Generic.List[string]')
        Queue    = (New-Object 'Collections.Generic.Queue[string]')
        Queued   = (New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal))
    }
    $queue = $inputs.Queue
    $queued = $inputs.Queued
    foreach ($entry in $Suite.Entries) {
        if ($entry -match '[\*\?]') {
            $regex = ConvertTo-PathMapGlobRegex $entry
            $matched = @($Context.Tracked | Where-Object { $regex.IsMatch($_) })
        }
        elseif ($Context.TrackedSet.Contains($entry)) { $matched = @($entry) }
        else { $matched = @() }
        if ($matched.Count -eq 0) { $Context.Degraded.Add('suite ' + $Suite.Id + ' entry ' + $entry + ' matches no tracked file'); continue }
        foreach ($path in $matched) {
            if ($path.EndsWith('.csproj', [StringComparison]::OrdinalIgnoreCase)) { Add-PathMapSuiteProject $Context $inputs $path }
            else {
                Add-PathMapSuiteFile $inputs $path 'script'
                if ((Test-PathMapScript $path) -and $queued.Add($path)) { $queue.Enqueue($path) }
            }
        }
    }
    while ($queue.Count -gt 0) {
        $scriptPath = $queue.Dequeue()
        $inputs.Scripts.Add($scriptPath)
        $refs = Get-PathMapScriptRefs $Context $scriptPath
        foreach ($path in $refs.Files) { Add-PathMapSuiteFile $inputs $path 'script' }
        foreach ($path in $refs.Code) {
            if ($path.EndsWith('.csproj', [StringComparison]::OrdinalIgnoreCase)) { Add-PathMapSuiteProject $Context $inputs $path }
            elseif ((Test-PathMapScript $path) -and $queued.Add($path)) { $queue.Enqueue($path) }
        }
        foreach ($directory in $refs.Dirs) {
            foreach ($path in $Context.Under[$directory]) { Add-PathMapSuiteFile $inputs $path 'script' }
        }
        foreach ($directory in $refs.TopDirs) {
            if (-not $Context.ContentDirs.Contains($directory)) { continue }
            foreach ($path in $Context.Under[$directory]) { Add-PathMapSuiteFile $inputs $path 'script' }
        }
    }
    return $inputs
}

function Get-PathMapGateGaps($Context) {
    # The table and tests\run-gate.ps1 must agree, both ways. Every tracked script or project the gate's code names must
    # be run by some suite, or a partial selection could leave out a step the gate has and the table does not. Every
    # tracked script or project an in-gate suite runs must be named by the gate's code, or a full run, which delegates to
    # the gate, would leave the suite out. Read from run-gate.ps1's code: comments and messages removed.
    $gaps = New-Object 'Collections.Generic.List[string]'
    if (-not $Context.TrackedSet.Contains($script:PathMapGateRelative)) {
        $Context.Degraded.Add('the gate script ' + $script:PathMapGateRelative + ' is not tracked, so the full set is undefined')
        return , $gaps.ToArray()
    }
    $named = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($suite in $Context.Table.Suites) { foreach ($path in (Get-PathMapStepPaths $suite)) { [void]$named.Add($path) } }
    $refs = Get-PathMapScriptRefs $Context $script:PathMapGateRelative
    foreach ($path in ($refs.Code | Sort-Object)) {
        $extension = [IO.Path]::GetExtension($path).ToLowerInvariant()
        if (@('.ps1', '.py', '.csproj') -notcontains $extension) { continue }
        if (-not $named.Contains($path)) { $gaps.Add($script:PathMapGateRelative + ' runs ' + $path + ', which no suite in the table runs') }
    }
    foreach ($suite in $Context.Table.Suites) {
        if (-not $suite.InGate) { continue }
        foreach ($path in (Get-PathMapStepPaths $suite)) {
            if (-not $path -or -not $Context.TrackedSet.Contains($path)) { continue }
            if (-not $refs.Code.Contains($path)) { $gaps.Add('suite ' + $suite.Id + ' runs ' + $path + ', which ' + $script:PathMapGateRelative + ' does not name, so a full run would leave it out') }
        }
    }
    return , $gaps.ToArray()
}

function Get-ChangedPathMap([string]$RepoRoot) {
    # The map of the working tree: per tracked path, its suites, whether it selects the full set or only the suites
    # every range runs, and what derived it. Throws only when the suite table cannot be read; every other problem is a
    # Degraded entry, which the runner answers with the full set.
    $table = Read-PathMapTable $RepoRoot
    $context = New-PathMapContext $RepoRoot $table
    $suiteInputs = @{}
    foreach ($suite in $table.Suites) {
        foreach ($path in (Get-PathMapStepPaths $suite)) {
            # A built executable under a bin folder is an output; every other path a step runs must be tracked.
            if ($path -and -not $context.TrackedSet.Contains($path) -and $path -cnotmatch '(?:\A|/)bin/') {
                $context.Degraded.Add('suite ' + $suite.Id + ' runs ' + $path + ', which is not tracked')
            }
        }
        $suiteInputs[$suite.Id] = Get-PathMapSuiteInputs $context $suite
    }
    $gateGaps = Get-PathMapGateGaps $context

    $entries = New-Object 'Collections.Generic.Dictionary[string,object]' ([StringComparer]::Ordinal)
    foreach ($path in $context.Tracked) {
        $entries[$path] = [pscustomobject]@{
            Path   = $path
            Suites = (New-Object 'Collections.Generic.List[string]')
            Basis  = (New-Object 'Collections.Generic.SortedSet[string]' ([StringComparer]::Ordinal))
            Full   = $false
            Inert  = $false
        }
    }
    foreach ($suite in $table.Suites) {
        foreach ($pair in $suiteInputs[$suite.Id].Files.GetEnumerator()) {
            if (-not $entries.ContainsKey($pair.Key)) { continue }
            $entry = $entries[$pair.Key]
            if (-not $entry.Suites.Contains($suite.Id)) { $entry.Suites.Add($suite.Id) }
            foreach ($basis in $pair.Value.Split('+')) { [void]$entry.Basis.Add($basis) }
        }
    }
    # The suites each hand rule selects. A ReadBy rule selects every suite that runs one of its scripts; a reader no
    # suite runs is a problem the check names, and the rule then selects nothing, so its paths stay unmapped.
    $ruleSuites = @{}
    $idleReaders = New-Object 'Collections.Generic.List[string]'
    foreach ($rule in $table.HandRules) {
        if ($rule.Kind -ne 'readby') { $ruleSuites[$rule.Name] = @($rule.Suites); continue }
        $selected = New-Object 'Collections.Generic.List[string]'
        foreach ($reader in $rule.ReadBy) {
            if (-not $context.TrackedSet.Contains($reader)) { $context.Degraded.Add('hand rule ' + $rule.Name + ' names the reader ' + $reader + ', which is not tracked'); continue }
            $running = @($table.Suites | Where-Object { $suiteInputs[$_.Id].Scripts.Contains($reader) } | ForEach-Object { $_.Id })
            if ($running.Count -eq 0) { $idleReaders.Add($rule.Name + ' ' + $reader) }
            foreach ($suiteId in $running) { if (-not $selected.Contains($suiteId)) { $selected.Add($suiteId) } }
        }
        $ruleSuites[$rule.Name] = $selected.ToArray()
    }
    $ruleHits = @{}
    foreach ($rule in $table.HandRules) {
        $hits = 0
        foreach ($path in $context.Tracked) {
            $matched = $false
            foreach ($regex in $rule.Regexes) { if ($regex.IsMatch($path)) { $matched = $true; break } }
            if (-not $matched) { continue }
            $hits++
            Add-PathMapRuleToEntry $entries[$path] $rule $ruleSuites[$rule.Name]
        }
        $ruleHits[$rule.Name] = $hits
    }
    return [pscustomobject]@{
        Root        = $context.Root
        Table       = $table
        Context     = $context
        Entries     = $entries
        SuiteInputs = $suiteInputs
        Degraded    = $context.Degraded.ToArray()
        GateGaps    = $gateGaps
        RuleHits    = $ruleHits
        RuleSuites  = $ruleSuites
        IdleReaders = $idleReaders.ToArray()
    }
}

function Add-PathMapRuleToEntry($Entry, $Rule, $Suites) {
    [void]$Entry.Basis.Add('hand:' + $Rule.Name)
    if ($Rule.Kind -eq 'full') { $Entry.Full = $true }
    elseif ($Rule.Kind -eq 'inert') { $Entry.Inert = $true }
    else {
        foreach ($suiteId in $Suites) { if (-not $Entry.Suites.Contains($suiteId)) { $Entry.Suites.Add($suiteId) } }
    }
}

function Get-PathMapEntryStatus($Entry) {
    if ($Entry.Full) { return 'FULL' }
    if ($Entry.Suites.Count -gt 0) { return 'SUITES' }
    if ($Entry.Inert) { return 'ALWAYS-ONLY' }
    return 'UNMAPPED'
}

function Get-PathMapOrderedSuites($Table, $Ids) {
    $set = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($id in $Ids) { [void]$set.Add($id) }
    return , @($Table.Suites | Where-Object { $set.Contains($_.Id) } | ForEach-Object { $_.Id })
}

function ConvertTo-ChangedPathMapText($Map) {
    $builder = New-Object Text.StringBuilder
    $always = @($Map.Table.Suites | Where-Object { $_.Always } | ForEach-Object { $_.Id })
    [void]$builder.Append("# The changed-path map (N-tests-changed-path-map-01): every tracked path and the suites that exercise it.`n")
    [void]$builder.Append("# Generated by: pwsh -NoProfile -File tests/Invoke-ChangedPathSuites.ps1 -UpdateMap. Do not edit by hand: change`n")
    [void]$builder.Append("# the project files, the scripts or tests/changed-path-suites.psd1 and regenerate. The runner re-derives this map`n")
    [void]$builder.Append("# on every run and selects the full set when this file differs from it.`n")
    [void]$builder.Append("# Columns: path, suites, basis. Suites: FULL selects the full set; ALWAYS-ONLY selects only the suites every range`n")
    [void]$builder.Append("# runs; UNMAPPED is a path no rule places, which selects the full set and fails tests/Test-ChangedPathMap.ps1.`n")
    [void]$builder.Append("# Basis: project (a project file's closure), script (named by a suite's scripts), hand:<rule> (the table).`n")
    [void]$builder.Append('# Every range also runs: ' + ($always -join ', ') + "`n")
    foreach ($path in $Map.Context.Tracked) {
        $entry = $Map.Entries[$path]
        $status = Get-PathMapEntryStatus $entry
        $suites = if ($status -eq 'SUITES') { (Get-PathMapOrderedSuites $Map.Table $entry.Suites) -join ',' } else { $status }
        $basis = if ($entry.Basis.Count -gt 0) { @($entry.Basis) -join ',' } else { 'none' }
        [void]$builder.Append($path).Append("`t").Append($suites).Append("`t").Append($basis).Append("`n")
    }
    return $builder.ToString()
}

function Read-ChangedPathMapFile([string]$RepoRoot) {
    $path = Join-Path $RepoRoot ($script:PathMapFileRelative.Replace('/', '\'))
    if (-not [IO.File]::Exists($path)) { throw ('the committed map is missing: ' + $script:PathMapFileRelative) }
    return ([IO.File]::ReadAllText($path, [Text.Encoding]::UTF8)).Replace("`r`n", "`n")
}

function Compare-ChangedPathMapText([string]$Committed, [string]$Live) {
    # The lines that differ, as '-<committed>' and '+<live>', in path order. Empty when the two are equal.
    $differences = New-Object 'Collections.Generic.List[string]'
    if ($Committed -ceq $Live) { return , $differences.ToArray() }
    $old = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    $new = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($line in $Committed.Split("`n")) { [void]$old.Add($line) }
    foreach ($line in $Live.Split("`n")) { [void]$new.Add($line) }
    foreach ($line in $Committed.Split("`n")) { if (-not $new.Contains($line)) { $differences.Add('-' + $line) } }
    foreach ($line in $Live.Split("`n")) { if (-not $old.Contains($line)) { $differences.Add('+' + $line) } }
    if ($differences.Count -eq 0) { $differences.Add('(the same lines in a different order or with different blank lines)') }
    return , $differences.ToArray()
}

function Get-ChangedPathMapProblems($Map, [string]$Committed) {
    # What tests\Test-ChangedPathMap.ps1 fails on, one line each, every one naming its path, rule or step: a degraded
    # derivation, a tracked path no rule places, a gate step no suite runs, a hand rule that matches nothing, and a
    # committed map that is not the derived one.
    $problems = New-Object 'Collections.Generic.List[string]'
    foreach ($item in $Map.Degraded) { $problems.Add('DEGRADED ' + $item) }
    foreach ($path in $Map.Context.Tracked) {
        if ((Get-PathMapEntryStatus $Map.Entries[$path]) -eq 'UNMAPPED') { $problems.Add('UNMAPPED ' + $path + ' (no project, script or hand rule places it)') }
    }
    foreach ($gap in $Map.GateGaps) { $problems.Add('GATE-AND-TABLE-DISAGREE ' + $gap) }
    foreach ($rule in $Map.Table.HandRules) {
        if ($Map.RuleHits[$rule.Name] -eq 0) { $problems.Add('UNUSED-HAND-RULE ' + $rule.Name + ' matches no tracked path') }
    }
    foreach ($idle in $Map.IdleReaders) { $problems.Add('HAND-RULE-READER-IN-NO-SUITE ' + $idle + ' (no suite runs this reader, so the rule selects nothing for it)') }
    if ($null -ne $Committed) {
        foreach ($difference in (Compare-ChangedPathMapText $Committed (ConvertTo-ChangedPathMapText $Map))) {
            $problems.Add('STALE-MAP ' + $difference)
        }
    }
    return , $problems.ToArray()
}

function Resolve-PathMapAbsentPath($Map, [string]$Path) {
    # A changed path the working tree no longer has (deleted, or the old side of a rename), placed by the live rules:
    # projects whose folder holds it, suites whose scripts or project files still name it, and hand rules.
    $result = [pscustomobject]@{
        Suites = (New-Object 'Collections.Generic.List[string]')
        Basis  = (New-Object 'Collections.Generic.SortedSet[string]' ([StringComparer]::Ordinal))
        Full   = $false
        Inert  = $false
    }
    foreach ($suite in $Map.Table.Suites) {
        $inputs = $Map.SuiteInputs[$suite.Id]
        $hit = $inputs.Mentions.Contains($Path)
        if (-not $hit) {
            foreach ($project in $inputs.Projects) {
                $directory = Get-PathMapParent $project
                if ($directory -and $Path.StartsWith($directory + '/', [StringComparison]::Ordinal)) { $hit = $true; break }
            }
        }
        if (-not $hit) {
            foreach ($scriptPath in $inputs.Scripts) {
                if (Test-PathMapScriptNames $Map.Context.ScriptRefs[$scriptPath] $Path $Map.Context.ContentDirs) { $hit = $true; break }
            }
        }
        if ($hit -and -not $result.Suites.Contains($suite.Id)) { $result.Suites.Add($suite.Id); [void]$result.Basis.Add('derived') }
    }
    foreach ($rule in $Map.Table.HandRules) {
        foreach ($regex in $rule.Regexes) {
            if ($regex.IsMatch($Path)) { Add-PathMapRuleToEntry $result $rule $Map.RuleSuites[$rule.Name]; break }
        }
    }
    return $result
}

function Test-PathMapProjectFile([string]$Path) {
    $leaf = $Path.Substring($Path.LastIndexOf('/') + 1)
    if ($script:PathMapImplicitImports -contains $leaf -or $leaf -ceq 'global.json' -or $leaf -ieq 'nuget.config') { return $true }
    $extension = [IO.Path]::GetExtension($leaf).ToLowerInvariant()
    return (@('.csproj', '.vcxproj', '.wixproj', '.props', '.targets', '.sln', '.templateproj') -contains $extension)
}

function Get-PathMapChanges([string]$RepoRoot, [string]$Base) {
    # The paths that differ between -Base and the working tree, which is what the suites test: tracked changes
    # (staged or not) with their status, and untracked files git does not ignore. Throws on any git failure.
    $resolved = @(Invoke-PathMapGit $RepoRoot @('rev-parse', '--verify', '--quiet', ($Base + '^{commit}')))
    if ($resolved.Count -ne 1 -or $resolved[0] -cnotmatch '\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z') { throw ("'" + $Base + "' does not name a commit") }
    $changed = New-Object 'Collections.Generic.List[object]'
    foreach ($line in (Invoke-PathMapGit $RepoRoot @('diff', '--name-status', '--no-renames', '--no-ext-diff', $resolved[0], '--'))) {
        if ($line.Length -eq 0) { continue }
        $tab = $line.IndexOf("`t")
        if ($tab -lt 1) { throw ('git diff printed a line this script cannot read: ' + $line) }
        $changed.Add([pscustomobject]@{ Status = $line.Substring(0, 1); Path = $line.Substring($tab + 1) })
    }
    foreach ($line in (Invoke-PathMapGit $RepoRoot @('ls-files', '--others', '--exclude-standard'))) {
        if ($line.Length -gt 0) { $changed.Add([pscustomobject]@{ Status = '?'; Path = $line }) }
    }
    return [pscustomobject]@{ Base = $resolved[0]; Changes = $changed.ToArray() }
}

function New-PathMapDecision($Map, [string]$Scope, [string]$Reason) {
    $all = @()
    if ($null -ne $Map) { $all = @($Map.Table.Suites | ForEach-Object { $_.Id }) }
    return [pscustomobject]@{
        Scope    = $Scope
        Reason   = $Reason
        Base     = ''
        Selected = $(if ($Scope -eq 'full') { $all } else { @() })
        Why      = @{}
        Paths    = (New-Object 'Collections.Generic.List[string]')
        Stale    = @()
        Map      = $Map
    }
}

function Get-PathMapDecision([string]$RepoRoot, [string]$Base) {
    # Never throws: whatever cannot be decided is the full set, with the reason.
    $map = $null
    try { $map = Get-ChangedPathMap $RepoRoot }
    catch { return (New-PathMapDecision $null 'full' ('the map could not be derived: ' + $_.Exception.Message)) }
    if ($map.Degraded.Count -gt 0) {
        return (New-PathMapDecision $map 'full' ('the map is degraded (' + $map.Degraded.Count + ' problem(s)), first: ' + $map.Degraded[0]))
    }
    if ($map.GateGaps.Count -gt 0) {
        return (New-PathMapDecision $map 'full' ('the gate and the suite table disagree: ' + $map.GateGaps[0]))
    }
    try { $committed = Read-ChangedPathMapFile $map.Root }
    catch { return (New-PathMapDecision $map 'full' ('the committed map could not be read: ' + $_.Exception.Message)) }
    $stale = Compare-ChangedPathMapText $committed (ConvertTo-ChangedPathMapText $map)
    if ($stale.Count -gt 0) {
        $decision = New-PathMapDecision $map 'full' ('the committed map is stale (' + $stale.Count + ' line(s) differ); run tests/Invoke-ChangedPathSuites.ps1 -UpdateMap')
        $decision.Stale = $stale
        return $decision
    }
    if ([string]::IsNullOrWhiteSpace($Base)) { return (New-PathMapDecision $map 'full' 'no -Base was given, so there is no range') }
    try { $changes = Get-PathMapChanges $map.Root $Base }
    catch { return (New-PathMapDecision $map 'full' ('the range could not be read: ' + $_.Exception.Message)) }
    return (Select-PathMapSuites $map $changes)
}

function Select-PathMapSuites($Map, $Changes) {
    $table = $Map.Table
    $selected = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    $why = @{}
    $lines = New-Object 'Collections.Generic.List[string]'
    $note = {
        param([string]$SuiteId, [string]$Reason)
        [void]$selected.Add($SuiteId)
        if (-not $why.ContainsKey($SuiteId)) { $why[$SuiteId] = New-Object 'Collections.Generic.List[string]' }
        if ($why[$SuiteId].Count -lt 3) { $why[$SuiteId].Add($Reason) }
        elseif ($why[$SuiteId].Count -eq 3) { $why[$SuiteId].Add('...') }
    }
    $full = $null
    if ($Changes.Changes.Count -eq 0) { $full = 'the range changes no path (the base equals the working tree)' }
    foreach ($change in $Changes.Changes) {
        $path = $change.Path
        if ($path -cnotmatch $script:PathMapPlainPath) {
            $lines.Add($path + ' -> FULL (not a plain path)')
            if ($null -eq $full) { $full = 'a changed path is not a plain path: ' + $path }
            continue
        }
        if ($change.Status -ceq '?') {
            $lines.Add($path + ' -> FULL (untracked)')
            if ($null -eq $full) { $full = 'a new file git does not track yet, which the map cannot place: ' + $path + ' (git add it and run -UpdateMap)' }
            continue
        }
        if ($change.Status -ceq 'U' -or $Map.Context.Unmerged.Contains($path)) {
            $lines.Add($path + ' -> FULL (unmerged)')
            if ($null -eq $full) { $full = 'an unmerged path: ' + $path }
            continue
        }
        if ($Map.Entries.ContainsKey($path)) {
            $entry = $Map.Entries[$path]
            $status = Get-PathMapEntryStatus $entry
        }
        else {
            if (Test-PathMapProjectFile $path) {
                $lines.Add($path + ' -> FULL (a deleted or renamed project file)')
                if ($null -eq $full) { $full = 'a project file was deleted or renamed: ' + $path }
                continue
            }
            $entry = Resolve-PathMapAbsentPath $Map $path
            $status = Get-PathMapEntryStatus $entry
            if ($status -eq 'UNMAPPED') {
                $lines.Add($path + ' -> FULL (deleted, and no rule places it)')
                if ($null -eq $full) { $full = 'a deleted path no project, script or hand rule places: ' + $path }
                continue
            }
        }
        if ($status -eq 'FULL') {
            $lines.Add($path + ' -> FULL (' + (@($entry.Basis) -join ',') + ')')
            if ($null -eq $full) { $full = $path + ' selects the full set (' + (@($entry.Basis) -join ',') + ')' }
            continue
        }
        if ($status -eq 'UNMAPPED') {
            $lines.Add($path + ' -> FULL (unmapped)')
            if ($null -eq $full) { $full = 'a changed path the map does not place: ' + $path }
            continue
        }
        if ($status -eq 'ALWAYS-ONLY') { $lines.Add($path + ' -> ALWAYS-ONLY'); continue }
        $ordered = Get-PathMapOrderedSuites $table $entry.Suites
        $lines.Add($path + ' -> ' + ($ordered -join ','))
        foreach ($suiteId in $ordered) { & $note $suiteId ('changed ' + $path) }
    }
    if ($null -ne $full) {
        $decision = New-PathMapDecision $Map 'full' $full
        $decision.Base = $Changes.Base
        $decision.Paths = $lines
        return $decision
    }
    foreach ($suite in $table.Suites) { if ($suite.Always) { & $note $suite.Id 'runs on every range' } }
    # Prerequisites, to a fixed point: a suite that reads the build's output needs the build.
    $grew = $true
    while ($grew) {
        $grew = $false
        foreach ($suite in $table.Suites) {
            if (-not $selected.Contains($suite.Id)) { continue }
            foreach ($need in $suite.Needs) {
                if (-not $selected.Contains($need)) { & $note $need ('needed by ' + $suite.Id); $grew = $true }
            }
        }
    }
    $decision = New-PathMapDecision $Map 'partial' ('' + $Changes.Changes.Count + ' changed path(s) map to ' + $selected.Count + ' of ' + $table.Suites.Count + ' suites')
    $decision.Base = $Changes.Base
    $decision.Selected = Get-PathMapOrderedSuites $table $selected
    $decision.Why = $why
    $decision.Paths = $lines
    return $decision
}
