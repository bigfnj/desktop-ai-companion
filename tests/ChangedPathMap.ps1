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

      BUILT NAMES. A PowerShell script's paths are also read from its syntax tree: Join-Path (nested too),
      Split-Path to the parent, [IO.Path]::Combine and expandable strings, with each variable the script assigns
      replaced by the values it is given, so "$sourceRoot = Join-Path $repoRoot 'src'" and then
      "Join-Path $sourceRoot 'X.csproj'" names src\X.csproj. A base the script does not assign (a parameter,
      $PSScriptRoot) is left out, and the rest is tried from the root and from the script's folder as above. In Python
      code, a quoted dotted name is tried as a module beside the script and at the root, which is how
      unittest's loadTestsFromNames, importlib.import_module and runpy.run_module load one, and "from pkg import sub"
      names pkg\sub.py as well as pkg.py.

    HAND RULES in the table cover what neither reaches, each with its reason: FULL (the selection's own files, the SDK
    pin), ALWAYS-ONLY (prose, artwork and probes no suite runs), named suites, or ReadBy, for files a named script reads
    by a glob or a directory walk: a ReadBy rule selects every suite that runs one of its readers, so it follows the
    scripts rather than naming suites. A deleted path is placed by the same rules: the projects whose folder held it,
    the scripts that still name it, and the hand rules. A rule marked Blanket places a whole file type; a path placed
    by blanket rules alone must be listed in the table's BlanketOnly list, so a new one is placed on purpose. Expect
    pins placements that must hold (a path and the suites it selects, or FULL): the map stays consistent with itself
    when a placement silently disappears, and only a pinned pair notices.

    Nothing is committed: the runner derives the map on every run, and -PrintMap or -Explain shows it to a person.
    Every decision also lists the map's problems (an unplaced path, an unlisted blanket-only path, a lost pinned
    placement and the rest of what the check fails on), so the runner fails the lane that causes one.

    Windows PowerShell 5.1 and PowerShell 7. Reads files and runs git; writes nothing.
#>

$script:PathMapTableRelative = 'tests/changed-path-suites.psd1'
$script:PathMapGateRelative = 'tests/run-gate.ps1'
# A built name holds at most this many values: a variable assigned in a loop or in several branches gets each.
$script:PathMapPsValueLimit = 8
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
    '(?m)^[ \t]*(?:from[ \t]+(?<from>[A-Za-z_][A-Za-z0-9_.]*)[ \t]+import[ \t]+\(?[ \t]*(?<names>[A-Za-z_][A-Za-z0-9_]*(?:[ \t]+as[ \t]+[A-Za-z_][A-Za-z0-9_]*)?(?:[ \t]*,[ \t]*[A-Za-z_][A-Za-z0-9_]*(?:[ \t]+as[ \t]+[A-Za-z_][A-Za-z0-9_]*)?)*)?|import[ \t]+(?<import>[A-Za-z_][A-Za-z0-9_.]*(?:[ \t]*,[ \t]*[A-Za-z_][A-Za-z0-9_.]*)*))')
# A quoted dotted name in Python code: a module a loader takes by name (loadTestsFromNames, import_module, run_module).
$script:PathMapPythonNameRegex = New-Object Text.RegularExpressions.Regex(
    '["''](?<name>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*)["'']')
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
            Id            = $id
            Order         = $order
            Gate          = [string](Get-PathMapValue $raw 'Gate' '')
            InGate        = [bool](Get-PathMapValue $raw 'InGate' $true)
            Always        = [bool](Get-PathMapValue $raw 'Always' $false)
            FollowEntries = [bool](Get-PathMapValue $raw 'FollowEntries' $true)
            Needs         = @(Get-PathMapValue $raw 'Needs' @() | ForEach-Object { [string]$_ })
            Entries       = $entries
            Run           = $run
            Reason        = [string](Get-PathMapValue $raw 'Reason' '')
        })
        $order++
    }
    if ($suites.Count -eq 0) { throw 'the suite table names no suites' }
    foreach ($suite in $suites) {
        foreach ($need in $suite.Needs) {
            if (-not $ids.Contains($need)) { throw ('suite ' + $suite.Id + ' needs ' + $need + ', which is not a suite') }
            if ($need -ceq $suite.Id) { throw ('suite ' + $suite.Id + ' needs itself') }
        }
        if ($suite.Always -and -not $suite.Reason) { throw ('suite ' + $suite.Id + ' runs on every range but gives no reason') }
        if (-not $suite.FollowEntries -and -not $suite.Reason) { throw ('suite ' + $suite.Id + ' does not follow its entries but gives no reason') }
    }
    # The runner runs a partial selection in table order and holds a suite back only when a prerequisite has already
    # failed, so a prerequisite listed after the suite that needs it, or in a cycle, would let that suite run first
    # (review D3). A cycle is named before the order is checked, since every cycle also lists one prerequisite late.
    $cycle = Find-PathMapNeedsCycle $suites
    if ($cycle.Count -gt 0) { throw ('suite ' + $cycle[0] + ' is in a prerequisite cycle: ' + ($cycle -join ' needs ')) }
    $position = @{}
    foreach ($suite in $suites) { $position[$suite.Id] = $suite.Order }
    foreach ($suite in $suites) {
        foreach ($need in $suite.Needs) {
            if ($position[$need] -gt $suite.Order) {
                throw ('suite ' + $suite.Id + ' needs ' + $need + ', which comes after it in the table; list a prerequisite before the suites that need it, since they run in table order')
            }
        }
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
            Blanket = [bool](Get-PathMapValue $raw 'Blanket' $false)
            Reason  = $reason
        })
    }

    # Paths placed by blanket rules alone, as the table records them. The check fails on any other such path.
    $blanketOnly = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($path in @(Get-PathMapValue $data 'BlanketOnly' @())) { [void]$blanketOnly.Add([string]$path) }

    # Placements that must hold: a path and the suites it must select, or FULL.
    $expect = New-Object 'Collections.Generic.List[object]'
    foreach ($raw in @(Get-PathMapValue $data 'Expect' @())) {
        $path = [string](Get-PathMapValue $raw 'Path' '')
        $reason = [string](Get-PathMapValue $raw 'Reason' '')
        $expectSuites = @(Get-PathMapValue $raw 'Suites' @() | ForEach-Object { [string]$_ })
        $expectSelect = [string](Get-PathMapValue $raw 'Select' '')
        if (-not $path) { throw 'an Expect entry names no path' }
        if ($reason.Trim().Length -eq 0) { throw ('the Expect entry for ' + $path + ' gives no reason') }
        if ($expectSelect -and $expectSelect -cne 'FULL') { throw ('the Expect entry for ' + $path + ' may only Select FULL') }
        if ($expectSuites.Count -eq 0 -and -not $expectSelect) { throw ('the Expect entry for ' + $path + ' names no suite and not FULL') }
        foreach ($suiteId in $expectSuites) {
            if (-not $ids.Contains($suiteId)) { throw ('the Expect entry for ' + $path + ' names ' + $suiteId + ', which is not a suite') }
        }
        $expect.Add([pscustomobject]@{ Path = $path; Suites = $expectSuites; Full = ($expectSelect -ceq 'FULL'); Reason = $reason })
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
        Suites      = $suites.ToArray()
        SuiteIds    = $ids
        HandRules   = $rules.ToArray()
        BlanketOnly = $blanketOnly
        Expect      = $expect.ToArray()
        Properties  = $properties
        RunTokens   = $tokens
    }
}

function Find-PathMapNeedsCycle($Suites) {
    # The first prerequisite cycle, walking the suites in table order: the suites along it with the first one repeated
    # at the end (app, needer, app), or an empty array. A suite that needs itself is refused before this runs.
    $needs = @{}
    foreach ($suite in $Suites) { $needs[$suite.Id] = @($suite.Needs) }
    # 1: on the path being walked; 2: walked to the end, no cycle through it.
    $state = @{}
    foreach ($suite in $Suites) {
        if ($state.ContainsKey($suite.Id)) { continue }
        $path = New-Object 'Collections.Generic.List[string]'
        $cycle = Find-PathMapNeedsCycleFrom $suite.Id $needs $state $path
        if ($cycle.Count -gt 0) { return , $cycle }
    }
    return , @()
}

function Find-PathMapNeedsCycleFrom([string]$Id, $Needs, $State, $Path) {
    $State[$Id] = 1
    $Path.Add($Id)
    foreach ($need in $Needs[$Id]) {
        if ($State.ContainsKey($need) -and $State[$need] -eq 1) {
            $start = $Path.IndexOf($need)
            return , (@($Path.GetRange($start, $Path.Count - $start)) + @($need))
        }
        if (-not $State.ContainsKey($need)) {
            $found = Find-PathMapNeedsCycleFrom $need $Needs $State $Path
            if ($found.Count -gt 0) { return , $found }
        }
    }
    $State[$Id] = 2
    $Path.RemoveAt($Path.Count - 1)
    return , @()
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
    $built = @()
    if (@('.ps1', '.psm1', '.psd1') -contains $extension) {
        $tokens = $null
        $errors = $null
        $ast = [Management.Automation.Language.Parser]::ParseInput($Text, [ref]$tokens, [ref]$errors)
        $built = Get-PathMapPowerShellNames $ast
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
    # Built names follow the split's rule: one holding whitespace came from a message, so it is prose.
    [void]$code.Append("`n")
    foreach ($name in $built) {
        if ($name.IndexOfAny($script:PathMapWhitespace) -ge 0) { [void]$prose.Append($name).Append("`n") }
        else { [void]$code.Append($name).Append(' ') }
    }
    return [pscustomobject]@{ Code = $code.ToString(); Prose = $prose.ToString() }
}

function Get-PathMapPsVariableName($Variable) {
    # The variable's name without a scope or drive: $script:root and $root are one variable here.
    $name = [string]$Variable.VariablePath.UserPath
    $colon = $name.IndexOf(':')
    if ($colon -ge 0) { $name = $name.Substring($colon + 1) }
    return $name
}

function Join-PathMapPsPath([string]$Parent, [string]$Child) {
    # Join-Path as text. An empty parent is a base this reading does not know, so the child stands as written.
    if ($Parent.Length -eq 0) { return $Child }
    if ($Child.Length -eq 0) { return $Parent }
    return $Parent.TrimEnd('\', '/') + '\' + $Child.TrimStart('\', '/')
}

function Add-PathMapPsValues($List, $Values) {
    foreach ($value in $Values) {
        if ($List.Count -ge $script:PathMapPsValueLimit) { return }
        if (-not $List.Contains([string]$value)) { $List.Add([string]$value) }
    }
}

function Get-PathMapPsArgument($Command, [string[]]$Parameters, [string[]]$Switches) {
    # A cmdlet call's arguments by parameter: named ones under the full parameter name a prefix matches, positional
    # ones in order under '#0', '#1' and so on. A switch takes no argument. $null when a name matches nothing known.
    $result = @{}
    $position = 0
    $elements = $Command.CommandElements
    for ($index = 1; $index -lt $elements.Count; $index++) {
        $element = $elements[$index]
        if ($element -isnot [Management.Automation.Language.CommandParameterAst]) {
            $result['#' + $position] = $element
            $position++
            continue
        }
        $given = $element.ParameterName
        $full = $null
        foreach ($candidate in ($Parameters + $Switches)) {
            if ($candidate -ieq $given) { $full = $candidate; break }
            if ($candidate.StartsWith($given, [StringComparison]::OrdinalIgnoreCase)) { if ($null -eq $full) { $full = $candidate } else { return $null } }
        }
        if ($null -eq $full) { return $null }
        if ($Switches -contains $full) { $result['-' + $full] = $true; continue }
        if ($null -ne $element.Argument) { $result[$full] = $element.Argument; continue }
        if ($index + 1 -lt $elements.Count) { $index++; $result[$full] = $elements[$index] }
    }
    return $result
}

function Resolve-PathMapPsCommand($Command, $Variables, [int]$Depth) {
    # Join-Path and Split-Path (to the parent) as text; any other command, or a form this cannot read, is unknown.
    $values = New-Object 'Collections.Generic.List[string]'
    $name = $Command.GetCommandName()
    if ($null -eq $name) { return , $values }
    $name = $name.Substring($name.LastIndexOf('\') + 1)
    if ($name -ieq 'Join-Path') {
        $arguments = Get-PathMapPsArgument $Command @('Path', 'ChildPath', 'AdditionalChildPath', 'Credential') @('Resolve')
        if ($null -eq $arguments) { return , $values }
        # Positions fill Path, then ChildPath, then AdditionalChildPath, skipping whichever is named.
        $next = 0
        if ($arguments.ContainsKey('Path')) { $pathNode = $arguments['Path'] } else { $pathNode = $arguments['#' + $next]; $next++ }
        if ($arguments.ContainsKey('ChildPath')) { $childNode = $arguments['ChildPath'] } else { $childNode = $arguments['#' + $next]; $next++ }
        if ($null -eq $childNode) { return , $values }
        $parts = New-Object 'Collections.Generic.List[object]'
        $parts.Add($childNode)
        $extra = if ($arguments.ContainsKey('AdditionalChildPath')) { $arguments['AdditionalChildPath'] } else { $null }
        if ($extra -is [Management.Automation.Language.ArrayLiteralAst]) { foreach ($element in $extra.Elements) { $parts.Add($element) } }
        elseif ($null -ne $extra) { $parts.Add($extra) }
        while ($arguments.ContainsKey('#' + $next)) { $parts.Add($arguments['#' + $next]); $next++ }
        $current = Resolve-PathMapPsValue $pathNode $Variables ($Depth + 1)
        if ($current.Count -eq 0) { $current.Add('') }
        foreach ($part in $parts) {
            $childValues = Resolve-PathMapPsValue $part $Variables ($Depth + 1)
            if ($childValues.Count -eq 0) { return , $values }
            $joined = New-Object 'Collections.Generic.List[string]'
            foreach ($parent in $current) { Add-PathMapPsValues $joined @($childValues | ForEach-Object { Join-PathMapPsPath $parent $_ }) }
            $current = $joined
        }
        Add-PathMapPsValues $values $current
        return , $values
    }
    if ($name -ieq 'Split-Path') {
        $arguments = Get-PathMapPsArgument $Command @('Path', 'LiteralPath', 'Credential') @('Parent', 'Leaf', 'LeafBase', 'Extension', 'Qualifier', 'NoQualifier', 'IsAbsolute', 'Resolve')
        if ($null -eq $arguments) { return , $values }
        foreach ($other in @('Leaf', 'LeafBase', 'Extension', 'Qualifier', 'NoQualifier', 'IsAbsolute')) {
            if ($arguments.ContainsKey('-' + $other)) { return , $values }
        }
        $pathNode = if ($arguments.ContainsKey('Path')) { $arguments['Path'] } elseif ($arguments.ContainsKey('LiteralPath')) { $arguments['LiteralPath'] } else { $arguments['#0'] }
        if ($null -eq $pathNode) { return , $values }
        $bases = Resolve-PathMapPsValue $pathNode $Variables ($Depth + 1)
        if ($bases.Count -eq 0) { $bases.Add('') }
        Add-PathMapPsValues $values @($bases | ForEach-Object { Join-PathMapPsPath $_ '..' })
    }
    return , $values
}

function Resolve-PathMapPsPathCall($Call, $Variables, [int]$Depth) {
    # [IO.Path]::Combine as Join-Path; GetFullPath as its argument; GetDirectoryName as the parent.
    $values = New-Object 'Collections.Generic.List[string]'
    if (-not $Call.Static -or $Call.Expression -isnot [Management.Automation.Language.TypeExpressionAst]) { return , $values }
    $type = $Call.Expression.TypeName.FullName
    if ($type -ine 'IO.Path' -and $type -ine 'System.IO.Path') { return , $values }
    if ($Call.Member -isnot [Management.Automation.Language.StringConstantExpressionAst]) { return , $values }
    $member = $Call.Member.Value
    if ($null -eq $Call.Arguments) { return , $values }
    $arguments = @($Call.Arguments)
    if ($arguments.Count -eq 0) { return , $values }
    $current = Resolve-PathMapPsValue $arguments[0] $Variables ($Depth + 1)
    if ($current.Count -eq 0) { $current.Add('') }
    if ($member -ieq 'Combine') {
        for ($index = 1; $index -lt $arguments.Count; $index++) {
            $childValues = Resolve-PathMapPsValue $arguments[$index] $Variables ($Depth + 1)
            if ($childValues.Count -eq 0) { return , $values }
            $joined = New-Object 'Collections.Generic.List[string]'
            foreach ($parent in $current) { Add-PathMapPsValues $joined @($childValues | ForEach-Object { Join-PathMapPsPath $parent $_ }) }
            $current = $joined
        }
        Add-PathMapPsValues $values $current
    }
    elseif ($member -ieq 'GetFullPath') { Add-PathMapPsValues $values $current }
    elseif ($member -ieq 'GetDirectoryName') { Add-PathMapPsValues $values @($current | ForEach-Object { Join-PathMapPsPath $_ '..' }) }
    return , $values
}

function Expand-PathMapPsString($Node, $Variables) {
    # An expandable string with each variable the script assigns replaced by its values. Only a string holding at least
    # one such variable gives a value; the rest are read as written.
    # Loops, not pipelines: the largest script here holds thousands of expandable strings.
    $values = New-Object 'Collections.Generic.List[string]'
    $known = New-Object 'Collections.Generic.List[object]'
    foreach ($nested in $Node.NestedExpressions) {
        if ($nested -is [Management.Automation.Language.VariableExpressionAst] -and $Variables.ContainsKey((Get-PathMapPsVariableName $nested))) { $known.Add($nested) }
    }
    if ($known.Count -eq 0) { return , $values }
    # Longest first, so replacing $r cannot cut into $root.
    $ordered = @($known | Sort-Object { $_.Extent.Text.Length } -Descending)
    $texts = New-Object 'Collections.Generic.List[string]'
    $texts.Add([string]$Node.Value)
    foreach ($variable in $ordered) {
        $marker = $variable.Extent.Text
        $next = New-Object 'Collections.Generic.List[string]'
        foreach ($text in $texts) {
            foreach ($value in $Variables[(Get-PathMapPsVariableName $variable)]) { Add-PathMapPsValues $next @($text.Replace($marker, $value)) }
        }
        $texts = $next
    }
    Add-PathMapPsValues $values $texts
    return , $values
}

function Resolve-PathMapPsValue($Node, $Variables, [int]$Depth) {
    # The strings an expression can hold, as far as a reading of the source can tell. Empty when nothing is known.
    $values = New-Object 'Collections.Generic.List[string]'
    if ($null -eq $Node -or $Depth -gt 12) { return , $values }
    if ($Node -is [Management.Automation.Language.StringConstantExpressionAst]) { $values.Add([string]$Node.Value); return , $values }
    if ($Node -is [Management.Automation.Language.VariableExpressionAst]) {
        $name = Get-PathMapPsVariableName $Node
        if ($Variables.ContainsKey($name)) { Add-PathMapPsValues $values $Variables[$name] }
        return , $values
    }
    if ($Node -is [Management.Automation.Language.ExpandableStringExpressionAst]) { return , (Expand-PathMapPsString $Node $Variables) }
    if ($Node -is [Management.Automation.Language.ParenExpressionAst]) { return , (Resolve-PathMapPsValue $Node.Pipeline $Variables ($Depth + 1)) }
    if ($Node -is [Management.Automation.Language.SubExpressionAst]) {
        $statements = $Node.SubExpression.Statements
        if ($statements.Count -eq 1) { return , (Resolve-PathMapPsValue $statements[0] $Variables ($Depth + 1)) }
        return , $values
    }
    if ($Node -is [Management.Automation.Language.PipelineAst]) {
        if ($Node.PipelineElements.Count -eq 1) { return , (Resolve-PathMapPsValue $Node.PipelineElements[0] $Variables ($Depth + 1)) }
        return , $values
    }
    if ($Node -is [Management.Automation.Language.CommandExpressionAst]) { return , (Resolve-PathMapPsValue $Node.Expression $Variables ($Depth + 1)) }
    if ($Node -is [Management.Automation.Language.ConvertExpressionAst]) { return , (Resolve-PathMapPsValue $Node.Child $Variables ($Depth + 1)) }
    if ($Node -is [Management.Automation.Language.CommandAst]) { return , (Resolve-PathMapPsCommand $Node $Variables $Depth) }
    if ($Node -is [Management.Automation.Language.InvokeMemberExpressionAst]) { return , (Resolve-PathMapPsPathCall $Node $Variables $Depth) }
    return , $values
}

function Get-PathMapPowerShellNames($Ast) {
    # The paths a script builds rather than writes. Variables first: every '$name = <value>' and parameter default the
    # values can be read from, in three passes so a variable built from another one assigned later in the file is
    # still resolved. Then every Join-Path, Split-Path, [IO.Path] call and expandable string, and each variable's values.
    # One FindAll with a type test, because a PowerShell walk over every node of the largest script here is slow.
    $names = New-Object 'Collections.Generic.List[string]'
    $nodes = $Ast.FindAll({
            param($node)
            $node -is [Management.Automation.Language.AssignmentStatementAst] -or $node -is [Management.Automation.Language.ParameterAst] -or
            $node -is [Management.Automation.Language.CommandAst] -or $node -is [Management.Automation.Language.InvokeMemberExpressionAst] -or
            $node -is [Management.Automation.Language.ExpandableStringExpressionAst]
        }, $true)
    $assignments = New-Object 'Collections.Generic.List[object]'
    $sites = New-Object 'Collections.Generic.List[object]'
    foreach ($node in $nodes) {
        if ($node -is [Management.Automation.Language.AssignmentStatementAst]) {
            if ($node.Operator -ne [Management.Automation.Language.TokenKind]::Equals) { continue }
            $left = $node.Left
            if ($left -is [Management.Automation.Language.ConvertExpressionAst]) { $left = $left.Child }
            if ($left -is [Management.Automation.Language.VariableExpressionAst]) { $assignments.Add(@((Get-PathMapPsVariableName $left), $node.Right)) }
        }
        elseif ($node -is [Management.Automation.Language.ParameterAst]) {
            if ($null -ne $node.DefaultValue) { $assignments.Add(@((Get-PathMapPsVariableName $node.Name), $node.DefaultValue)) }
        }
        elseif ($node -is [Management.Automation.Language.CommandAst]) {
            $commandName = $node.GetCommandName()
            if ($null -ne $commandName -and $commandName -match '(?i)(?:\A|\\)(?:Join|Split)-Path\z') { $sites.Add($node) }
        }
        else { $sites.Add($node) }
    }
    $variables = New-Object 'Collections.Generic.Dictionary[string,Collections.Generic.List[string]]' ([StringComparer]::OrdinalIgnoreCase)
    for ($pass = 0; $pass -lt 3; $pass++) {
        $grew = $false
        foreach ($assignment in $assignments) {
            $resolved = Resolve-PathMapPsValue $assignment[1] $variables 0
            if ($resolved.Count -eq 0) { continue }
            if (-not $variables.ContainsKey($assignment[0])) { $variables[$assignment[0]] = New-Object 'Collections.Generic.List[string]' }
            $before = $variables[$assignment[0]].Count
            Add-PathMapPsValues $variables[$assignment[0]] $resolved
            if ($variables[$assignment[0]].Count -gt $before) { $grew = $true }
        }
        if (-not $grew) { break }
    }
    foreach ($site in $sites) {
        $resolved = if ($site -is [Management.Automation.Language.ExpandableStringExpressionAst]) { Expand-PathMapPsString $site $variables }
            else { Resolve-PathMapPsValue $site $variables 0 }
        foreach ($value in $resolved) { if ($value) { $names.Add($value) } }
    }
    foreach ($list in $variables.Values) { foreach ($value in $list) { if ($value) { $names.Add($value) } } }
    return , $names.ToArray()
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

function Resolve-PathMapMsbuildValue($Context, [string]$Value, [string]$RelativeBase, [string]$ProjectDirectory, [string]$FileDirectory, [bool]$IsItem) {
    # One item or import value. Status: file, dir, skip (known not to be repository input), outside, untracked (a
    # repository path git does not track), or degraded (a property this table cannot resolve, for an item or import).
    # Three folders, by MSBuild's rules: a path with no leading property is relative to $RelativeBase (the importing
    # file's folder for an Import, the project's folder for an item or a property value); $(MSBuildProjectDirectory) is
    # the folder of the project being built, inside a file it imports too; $(MSBuildThisFileDirectory) is the folder of
    # the file the value is written in (review D2-R2).
    $text = $Value.Trim()
    if ($text.Length -eq 0) { return @{ Status = 'skip' } }
    if ($text -match '[@%]\(') { return @{ Status = 'skip' } }
    $base = $RelativeBase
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
            # A bare path is relative to this file, as MSBuild reads an Import; $(MSBuildProjectDirectory) stays the folder
            # of the project being built, also inside a file that project imports (review D2-R2).
            $resolved = Resolve-PathMapMsbuildValue $Context $value $fileDirectory $Project.Directory $fileDirectory $true
            if ($resolved.Status -eq 'file') {
                [void]$Project.Direct.Add($resolved.Path)
                Add-PathMapMsbuildFile $Context $Project $resolved.Path $Visited
            }
            elseif ($resolved.Status -eq 'degraded') {
                $Context.Degraded.Add($FileRelative + ': unresolved MSBuild property $(' + $resolved.Name + ') in Import ' + $value)
            }
            elseif ($resolved.Status -eq 'dir' -or ($resolved.Status -eq 'untracked' -and $value -match '[\*\?]')) {
                # A wildcard or a folder names a set of files, and an Import's set is not expanded here: what the project
                # imports, and so what selects its suite, is unknown. Degraded, so the runner takes the full set rather
                # than drop the importing project's suite (review D2).
                $Context.Degraded.Add($FileRelative + ': Import ' + $value + ' names a wildcard or a folder, not one tracked file, so what it imports is unknown')
            }
            elseif ($resolved.Status -eq 'untracked') { [void]$Project.Mentions.Add($resolved.Path) }
            continue
        }
        $include = [string]$node.GetAttribute('Include')
        if ($include) {
            foreach ($part in $include.Split(';')) {
                $resolved = Resolve-PathMapMsbuildValue $Context $part $Project.Directory $Project.Directory $fileDirectory $true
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
                $resolved = Resolve-PathMapMsbuildValue $Context $part $Project.Directory $Project.Directory $fileDirectory $false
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
            if ($match.Groups['from'].Success) {
                # from pkg import sub: pkg.py, and pkg\sub.py for each name, since a name may be a submodule.
                $package = $match.Groups['from'].Value.Replace('.', '/')
                [void]$codeWords.Add($package + '.py')
                foreach ($imported in ($match.Groups['names'].Value -split ',')) {
                    $first = @($imported.Trim() -split '\s+')[0]
                    if ($first) { [void]$codeWords.Add($package + '/' + $first + '.py') }
                }
            }
            else {
                foreach ($moduleName in @($match.Groups['import'].Value -split '\s*,\s*')) { [void]$codeWords.Add($moduleName.Replace('.', '/') + '.py') }
            }
        }
        # A quoted dotted name is a module a loader may take by name.
        foreach ($match in $script:PathMapPythonNameRegex.Matches($parts.Code)) {
            [void]$codeWords.Add($match.Groups['name'].Value.Replace('.', '/') + '.py')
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
                # FollowEntries = $false: the entry maps to the suite and is not read for names (the table says why).
                if ($Suite.FollowEntries -and (Test-PathMapScript $path) -and $queued.Add($path)) { $queue.Enqueue($path) }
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
    # Paths placed by blanket rules alone: nothing derived them and no rule names them on purpose.
    $blanketRules = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($rule in $table.HandRules) { if ($rule.Blanket) { [void]$blanketRules.Add('hand:' + $rule.Name) } }
    $blanketOnly = New-Object 'Collections.Generic.SortedDictionary[string,string]' ([StringComparer]::Ordinal)
    foreach ($path in $context.Tracked) {
        $basis = $entries[$path].Basis
        if ($basis.Count -eq 0) { continue }
        $only = $true
        foreach ($item in $basis) { if (-not $blanketRules.Contains($item)) { $only = $false; break } }
        if ($only) { $blanketOnly[$path] = (@($basis) -join ',') }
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
        BlanketOnly = $blanketOnly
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
    [void]$builder.Append("# The changed-path map (N-tests-changed-path-map-01): every tracked path and the suites that exercise it,`n")
    [void]$builder.Append("# derived from the working tree by tests/Invoke-ChangedPathSuites.ps1 -PrintMap. It is not committed: the runner`n")
    [void]$builder.Append("# derives it on every run.`n")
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

function Get-ChangedPathMapProblems($Map) {
    # What tests\Test-ChangedPathMap.ps1 fails on and every decision carries (the runner fails on any of them), one line
    # each, every one naming its path, rule or step: a degraded
    # derivation, a tracked path no rule places, a gate step no suite runs, a hand rule that matches nothing or whose
    # reader no suite runs, a path placed by blanket rules alone that the table does not list, and a pinned placement
    # that no longer holds.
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
    foreach ($pair in $Map.BlanketOnly.GetEnumerator()) {
        if ($Map.Table.BlanketOnly.Contains($pair.Key)) { continue }
        $problems.Add('BLANKET-ONLY-UNLISTED ' + $pair.Key + ' (placed only by ' + $pair.Value + '; derive it, give it a hand rule, or add it to BlanketOnly in ' +
            $script:PathMapTableRelative + ')')
    }
    foreach ($expect in $Map.Table.Expect) {
        if (-not $Map.Entries.ContainsKey($expect.Path)) {
            $problems.Add('EXPECTED-PLACEMENT-LOST ' + $expect.Path + ' is not a tracked path (' + $expect.Reason + ')')
            continue
        }
        $entry = $Map.Entries[$expect.Path]
        if ($expect.Full -and -not $entry.Full) { $problems.Add('EXPECTED-PLACEMENT-LOST ' + $expect.Path + ' no longer selects the full set (' + $expect.Reason + ')') }
        foreach ($suiteId in $expect.Suites) {
            if (-not $entry.Suites.Contains($suiteId)) { $problems.Add('EXPECTED-PLACEMENT-LOST ' + $expect.Path + ' no longer selects ' + $suiteId + ' (' + $expect.Reason + ')') }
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

function Get-PathMapGitExit([string]$RepoRoot, [string[]]$Arguments) {
    # Only the exit code, for git commands that answer with it (merge-base --is-ancestor: 0 yes, 1 no).
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $null = & git -C $RepoRoot @Arguments 2>$null
        return $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $saved }
}

function Resolve-PathMapCommit([string]$RepoRoot, [string]$Name) {
    # Invoke-PathMapGit returns its lines as one array: assign it, never wrap the call in @() (that nests the array).
    $resolved = Invoke-PathMapGit $RepoRoot @('rev-parse', '--verify', '--quiet', ($Name + '^{commit}'))
    if ($resolved.Count -ne 1 -or $resolved[0] -cnotmatch '\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z') { throw ("'" + $Name + "' does not name a commit") }
    return $resolved[0]
}

function Get-PathMapRange([string]$RepoRoot, [string]$Base) {
    # -Base resolved, HEAD, and the commits between them, for the runner to print on every run. Warning: -Base is not an
    # ancestor of the merge-base of HEAD and origin/master (origin/main when there is no master): inside the lane the
    # range leaves out commits the lane made since it branched, and off the lane it holds changes the lane did not make.
    # A base that is too old only selects more. Note: there is no such branch here, so the base was not checked. Throws
    # when -Base names no commit.
    $baseSha = Resolve-PathMapCommit $RepoRoot $Base
    $headSha = Resolve-PathMapCommit $RepoRoot 'HEAD'
    $countLines = Invoke-PathMapGit $RepoRoot @('rev-list', '--count', ($baseSha + '..' + $headSha))
    if ($countLines.Count -ne 1 -or $countLines[0] -cnotmatch '\A[0-9]+\z') { throw ('git rev-list --count answered ' + ($countLines -join ' ')) }
    $commits = [int]$countLines[0]
    $warning = ''
    $note = ''
    $upstream = $null
    foreach ($candidate in @('refs/remotes/origin/master', 'refs/remotes/origin/main')) {
        try { $upstream = Resolve-PathMapCommit $RepoRoot $candidate; $upstreamName = $candidate.Substring('refs/remotes/'.Length); break }
        catch { $upstream = $null }
    }
    if ($null -eq $upstream) { $note = 'no origin/master or origin/main here, so -Base was not checked against the lane''s merge-base' }
    else {
        $mergeBase = $null
        try {
            $mergeLines = Invoke-PathMapGit $RepoRoot @('merge-base', $headSha, $upstream)
            if ($mergeLines.Count -ne 1) { throw 'no single merge-base' }
            $mergeBase = $mergeLines[0]
        }
        catch { $warning = 'HEAD shares no history with ' + $upstreamName + ', so the range may leave out lane commits' }
        if ($null -ne $mergeBase) {
            $answer = Get-PathMapGitExit $RepoRoot @('merge-base', '--is-ancestor', $baseSha, $mergeBase)
            if ($answer -eq 1) {
                # Inside the lane (an ancestor of HEAD past the merge-base) the range leaves commits out; on another line of
                # commits it compares against changes the lane did not make, which selects more (review R4).
                $inLane = Get-PathMapGitExit $RepoRoot @('merge-base', '--is-ancestor', $baseSha, $headSha)
                if ($inLane -eq 0) {
                    $warning = '-Base ' + $baseSha + ' is not an ancestor of ' + $mergeBase + ', the merge-base of HEAD and ' + $upstreamName +
                        ', so the range leaves out lane commits; pass the merge-base to test the whole lane'
                }
                else {
                    $warning = '-Base ' + $baseSha + ' is not on this lane''s history (not an ancestor of HEAD), so the range also holds changes ' +
                        'the lane did not make and may select more; pass ' + $mergeBase + ', the merge-base of HEAD and ' + $upstreamName
                }
            }
            elseif ($answer -ne 0) { $warning = 'git merge-base --is-ancestor exited ' + $answer + ', so -Base could not be checked against ' + $upstreamName }
        }
    }
    return [pscustomobject]@{ Base = $baseSha; Head = $headSha; Commits = $commits; Warning = $warning; Note = $note }
}

function Get-PathMapChanges([string]$RepoRoot, [string]$BaseSha) {
    # The paths that differ between the base commit and the working tree, which is what the suites test: tracked
    # changes (staged or not) with their status, and untracked files git does not ignore. Throws on any git failure.
    $changed = New-Object 'Collections.Generic.List[object]'
    foreach ($line in (Invoke-PathMapGit $RepoRoot @('diff', '--name-status', '--no-renames', '--no-ext-diff', $BaseSha, '--'))) {
        if ($line.Length -eq 0) { continue }
        $tab = $line.IndexOf("`t")
        if ($tab -lt 1) { throw ('git diff printed a line this script cannot read: ' + $line) }
        $changed.Add([pscustomobject]@{ Status = $line.Substring(0, 1); Path = $line.Substring($tab + 1) })
    }
    foreach ($line in (Invoke-PathMapGit $RepoRoot @('ls-files', '--others', '--exclude-standard'))) {
        if ($line.Length -gt 0) { $changed.Add([pscustomobject]@{ Status = '?'; Path = $line }) }
    }
    return [pscustomobject]@{ Base = $BaseSha; Changes = $changed.ToArray() }
}

function New-PathMapDecision($Map, [string]$Scope, [string]$Reason) {
    $all = @()
    if ($null -ne $Map) { $all = @($Map.Table.Suites | ForEach-Object { $_.Id }) }
    return [pscustomobject]@{
        Scope    = $Scope
        Reason   = $Reason
        Base     = ''
        Range    = $null
        Selected = $(if ($Scope -eq 'full') { $all } else { @() })
        Why      = @{}
        Paths    = (New-Object 'Collections.Generic.List[string]')
        Map      = $Map
        Problems = @()
    }
}

function Get-PathMapDecision([string]$RepoRoot, [string]$Base) {
    # Never throws: whatever cannot be decided is the full set, with the reason. The range is read before the map, so the
    # runner prints it whatever the answer, and a full answer for a map reason still lists where each changed path goes.
    # Problems: what tests\Test-ChangedPathMap.ps1's live case fails on, listed from the map already derived here, so the
    # lane that causes one is the run that reports it (review R1). They do not change the selection; the runner prints
    # them and fails after the selected suites.
    $range = $null
    $rangeError = $null
    if (-not [string]::IsNullOrWhiteSpace($Base)) {
        try { $range = Get-PathMapRange $RepoRoot $Base }
        catch { $rangeError = $_.Exception.Message }
    }
    $map = $null
    try { $map = Get-ChangedPathMap $RepoRoot }
    catch {
        $message = [string]$_.Exception.Message
        $decision = New-PathMapDecision $null 'full' ('the map could not be derived: ' + $message)
        $decision.Range = $range
        # A map that was not derived was not checked, so it is a problem: the run fails, -ListOnly included, rather than
        # passing on a map it could not judge.
        $decision.Problems = @('MAP-NOT-DERIVED the map could not be derived, so it was not checked: ' + $message.Split([char]10)[0].TrimEnd([char]13))
        return $decision
    }
    # Assigned, not wrapped in @(): the function returns its list as one object.
    $problems = @()
    try { $problems = Get-ChangedPathMapProblems $map }
    catch { $problems = @('PROBLEMS-NOT-LISTED the map''s problems could not be listed: ' + $_.Exception.Message) }
    $full = $null
    if ($map.Degraded.Count -gt 0) { $full = 'the map is degraded (' + $map.Degraded.Count + ' problem(s)), first: ' + $map.Degraded[0] }
    elseif ($map.GateGaps.Count -gt 0) { $full = 'the gate and the suite table disagree: ' + $map.GateGaps[0] }
    elseif ([string]::IsNullOrWhiteSpace($Base)) { $full = 'no -Base was given, so there is no range' }
    elseif ($null -ne $rangeError) { $full = 'the range could not be read: ' + $rangeError }
    $changes = $null
    if ($null -ne $range) {
        try { $changes = Get-PathMapChanges $map.Root $range.Base }
        catch { if ($null -eq $full) { $full = 'the range could not be read: ' + $_.Exception.Message } }
    }
    # No reason for the full set yet implies the range was read; this holds that, so an edit that breaks it selects the
    # full set with a reason instead of throwing in Select-PathMapSuites (review R7).
    if ($null -eq $full -and $null -eq $changes) { $full = 'the range was not read' }
    if ($null -eq $full) {
        $decision = Select-PathMapSuites $map $changes
        $decision.Range = $range
        $decision.Problems = $problems
        return $decision
    }
    $decision = New-PathMapDecision $map 'full' $full
    $decision.Range = $range
    $decision.Problems = $problems
    if ($null -ne $range) { $decision.Base = $range.Base }
    if ($null -ne $changes) {
        try { $decision.Paths = (Select-PathMapSuites $map $changes).Paths }
        catch { $decision.Paths.Add('(the changed paths could not be placed: ' + $_.Exception.Message + ')') }
    }
    return $decision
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
            if ($null -eq $full) { $full = 'a new file git does not track yet, which the map cannot place: ' + $path + ' (git add it)' }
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
