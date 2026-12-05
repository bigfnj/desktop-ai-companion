#requires -Version 5.1
#
# Describes the SHAPE of Microsoft Teams' live captions in a running meeting, and nothing of what they say, so that
# Remembrance's caption reader can be given the selectors it needs (modules\Remembrance\Captions\TeamsCaptionSource.cs,
# TeamsCaptionSource.Profiles). Each profile there is written from a real meeting, never guessed: guessing the selectors
# could read the meeting chat into a captions file, which is worse than reading nothing. One ships, for Teams 26304 with
# captions at the bottom; run this for another placement, Teams version or display language.
#
# WHAT IT READS. The UI Automation tree of every top-level window that belongs to an ms-teams process (new Teams), read
# twice, a few seconds apart, through the same managed client the app uses (System.Windows.Automation). Properties only:
# no control pattern, no focus change, no keyboard or mouse input, no window message. Teams cannot tell it ran, beyond
# the accessibility tree Chromium-based content builds once any accessibility client asks.
#
# WHAT IT PRINTS, to this console only (it writes no file):
#   - for each element: its control type, AutomationId, class name, framework, live-region setting, child count, whether
#     it is off screen, and the LENGTH of its name, never the name itself;
#   - whether its name, AutomationId or class mentions "caption" (one yes/no, not the text);
#   - whether its name's length changed, or it appeared, between the two reads (caption text changes as people talk).
# Every Name, Value and HelpText is withheld from the output. NAMES ARE READ INTO MEMORY all the same: the cache request
# fetches the Name of each window's root element (its title, which carries the meeting's name) and of every element under
# it, only to count its length and to test whether it mentions "caption"; no name is ever printed or stored. An
# AutomationId or class name is withheld whole when it holds a space, an "@" or more than 64 characters (a person's name,
# a title or an address usually does; a structural id usually does not); in the rest a run of six or more digits becomes
# "#" and a GUID "{guid}". A framework id outside the known list is withheld. A SINGLE-TOKEN ID OR CLASS CAN STILL BE A
# PERSON'S NAME (a first name alone, or a name joined into one word), and none of the rules above withholds it. WHAT IS
# LEFT STILL COMES FROM TEAMS, so the output must be read on this computer before it is shared: the script says so at the
# top and at the end.
#
# HOW TO USE IT (the owner's step; see lanes\f's report for the full list):
#   1. Join a meeting in the Teams desktop app (new Teams) and turn on live captions; let people talk.
#   2. In a PowerShell window:
#        powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools\remembrance\Describe-TeamsCaptions.ps1
#      It prints the parts of the tree that mention captions or changed while it watched. -Full prints every element.
#   3. Repeat with captions in each place Teams offers (bottom, top, the right-side panel, popped out) if you can.
#   4. Read the output before passing it on: it should hold control types, ids and numbers only.
#
# Exit 0 = described at least one Teams window. 2 = no ms-teams window was found. 4 = UI Automation failed.

param(
    # Seconds between the two reads. Long enough for a caption line to grow while someone talks.
    [ValidateRange(1, 30)]
    [int] $Seconds = 4,
    # Print every element of every Teams window, not only the parts that mention captions or changed.
    [switch] $Full,
    # Walk the raw view (every element) instead of the control view (the default, what assistive technology sees).
    [switch] $RawView,
    # Stop describing a window after this many elements, so a huge tree cannot flood the console.
    [ValidateRange(100, 200000)]
    [int] $MaxNodes = 40000,
    # The process whose windows are described. ms-teams (new Teams) unless the script itself is being tested against
    # a window of your own; it is never needed in a meeting.
    [string] $ProcessName = 'ms-teams'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$AE = [System.Windows.Automation.AutomationElement]

# Masks the parts of an identifier that could carry something about a person or a meeting (a long number, a GUID, an
# address); keeps the rest, which is what a selector needs.
# The longest identifier printed at all: structural ids and class tokens are short; names, titles and sentences are not.
$IdentifierBound = 64

function Get-MaskedIdentifier([string] $Text) {
    if ([string]::IsNullOrEmpty($Text)) { return '' }
    # WITHHELD WHOLE first: a space (names and titles have them), an address, or anything past the bound.
    if ($Text -match '\s') { return '<withheld: has spaces, ' + $Text.Length + ' chars>' }
    if ($Text.IndexOf('@') -ge 0) { return '<withheld: contains @>' }
    if ($Text.Length -gt $IdentifierBound) { return '<withheld: ' + $Text.Length + ' chars>' }
    $masked = [regex]::Replace($Text, '[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}', '{guid}')
    $masked = [regex]::Replace($masked, '\d{6,}', '#')
    return $masked
}

# The framework ids UI Automation reports for the kinds of window Teams and Windows draw; anything else is withheld.
$KnownFrameworks = @('Chrome', 'DirectUI', 'InternetExplorer', 'Win32', 'WinForm', 'WPF', 'XAML')

function Get-KnownFramework([string] $Text) {
    if ([string]::IsNullOrEmpty($Text)) { return '' }
    if ($KnownFrameworks -ccontains $Text) { return $Text }
    return '<other>'
}

$ShareWarning = 'The ids and class names below come from Teams itself and are printed as Teams set them, apart from those ' +
                "withheld. One with no space in it can still be a person's name (a first name alone, or a name joined into " +
                'one word), so read this output on this computer before you share it, and delete any line that holds a ' +
                "person's name, a meeting's title or anything else from the meeting."

function Test-MentionsCaption([string] $Text) {
    return (-not [string]::IsNullOrEmpty($Text)) -and ($Text.IndexOf('caption', [StringComparison]::OrdinalIgnoreCase) -ge 0)
}

# One cache request for everything printed: the whole subtree comes back in one cross-process call, which is what
# Microsoft's caching guidance recommends for reading many properties of many elements.
$request = New-Object System.Windows.Automation.CacheRequest
$request.TreeScope = [System.Windows.Automation.TreeScope]::Element -bor [System.Windows.Automation.TreeScope]::Descendants
if ($RawView) { $request.TreeFilter = [System.Windows.Automation.Automation]::RawViewCondition }
foreach ($property in @($AE::NameProperty, $AE::ControlTypeProperty, $AE::AutomationIdProperty, $AE::ClassNameProperty,
                        $AE::FrameworkIdProperty, $AE::IsOffscreenProperty, $AE::RuntimeIdProperty)) {
    $request.Add($property)
}
# LiveSetting is newer than the rest (.NET Framework 4.7.1); read it when this runtime has it.
$liveProperty = $AE.GetField('LiveSettingProperty')
if ($null -ne $liveProperty) { $request.Add($liveProperty.GetValue($null)) }

function Get-Cached($Element, $Property) {
    try { return $Element.GetCachedPropertyValue($Property) } catch { return $null }
}

# One read of a window: a flat list of records in tree order, each with its depth, keyed by RuntimeId.
function Read-Window($Window) {
    $records = New-Object System.Collections.Generic.List[object]
    $root = $null
    $root = $Window.GetUpdatedCache($request)
    $stack = New-Object System.Collections.Generic.Stack[object]
    $stack.Push(@($root, 0, ''))
    while ($stack.Count -gt 0 -and $records.Count -lt $MaxNodes) {
        $entry = $stack.Pop()
        $element = $entry[0]; $depth = $entry[1]; $path = $entry[2]
        $name = [string](Get-Cached $element $AE::NameProperty)
        $type = Get-Cached $element $AE::ControlTypeProperty
        $id = [string](Get-Cached $element $AE::AutomationIdProperty)
        $class = [string](Get-Cached $element $AE::ClassNameProperty)
        $runtime = Get-Cached $element $AE::RuntimeIdProperty
        $live = $null
        if ($null -ne $liveProperty) { $live = Get-Cached $element $liveProperty.GetValue($null) }
        $children = @()
        try { $children = @($element.CachedChildren) } catch { $children = @() }
        $typeName = ''
        if ($null -ne $type) { $typeName = $type.ProgrammaticName -replace '^ControlType\.', '' }
        $key = ''
        if ($null -ne $runtime) { $key = (@($runtime) -join '.') }
        $records.Add([pscustomobject]@{
            Depth = $depth; Path = $path; Key = $key; Type = $typeName
            Id = (Get-MaskedIdentifier $id); Class = (Get-MaskedIdentifier $class)
            Framework = (Get-KnownFramework ([string](Get-Cached $element $AE::FrameworkIdProperty)))
            Live = $(if ($null -ne $live) { [string]$live } else { '' })
            Offscreen = [bool](Get-Cached $element $AE::IsOffscreenProperty)
            Kids = $children.Count; NameLength = $name.Length
            Mentions = ((Test-MentionsCaption $name) -or (Test-MentionsCaption $id) -or (Test-MentionsCaption $class))
        })
        for ($i = $children.Count - 1; $i -ge 0; $i--) {
            $stack.Push(@($children[$i], ($depth + 1), ($path + '/' + $i)))
        }
    }
    return ,$records
}

$teams = @(Get-Process -Name $ProcessName -ErrorAction SilentlyContinue)
if ($teams.Count -eq 0) {
    Write-Host ('No ' + $ProcessName + ' process is running. Start the Teams desktop app, join a meeting, turn on live captions, and run this again.')
    exit 2
}
$pids = @($teams | ForEach-Object { $_.Id })
$windows = @()
try {
    $top = $AE::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($w in $top) {
        $ownerPid = 0
        try { $ownerPid = $w.Current.ProcessId } catch { continue }
        if ($pids -contains $ownerPid) { $windows += $w }
    }
} catch {
    Write-Host ('UI Automation could not list the top-level windows: ' + $_.Exception.GetType().Name)
    exit 4
}
if ($windows.Count -eq 0) {
    Write-Host ($ProcessName + ' is running (' + $pids.Count + ' processes) but owns no top-level window UI Automation can see.')
    exit 2
}

Write-Host ('READ BEFORE SHARING: ' + $ShareWarning)
Write-Host ($ProcessName + ' top-level windows: ' + $windows.Count + '. View: ' + $(if ($RawView) { 'raw' } else { 'control' }) +
            '. Reading each twice, ' + $Seconds + ' s apart. Names are never printed, only their length.')
$first = @{}
$failed = 0
for ($w = 0; $w -lt $windows.Count; $w++) {
    try { $first[$w] = Read-Window $windows[$w] } catch { $first[$w] = $null; Write-Host ('window ' + $w + ': first read failed (' + $_.Exception.GetType().Name + ')') }
}
Start-Sleep -Seconds $Seconds
for ($w = 0; $w -lt $windows.Count; $w++) {
    $second = $null
    try { $second = Read-Window $windows[$w] } catch { Write-Host ('window ' + $w + ': second read failed (' + $_.Exception.GetType().Name + ')'); $failed++; continue }
    $before = @{}
    if ($null -ne $first[$w]) { foreach ($r in $first[$w]) { if ($r.Key.Length -gt 0) { $before[$r.Key] = $r.NameLength } } }
    foreach ($r in $second) {
        $r | Add-Member -NotePropertyName Changed -NotePropertyValue $false
        $r | Add-Member -NotePropertyName New -NotePropertyValue $false
        if ($r.Key.Length -gt 0) {
            if (-not $before.ContainsKey($r.Key)) { $r.New = ($null -ne $first[$w]) }
            elseif ($before[$r.Key] -ne $r.NameLength) { $r.Changed = $true }
        }
    }
    # The lines to print: everything with -Full; otherwise each element that mentions captions or changed, with the
    # elements above it (its path) and, for one that mentions captions, everything below it.
    $show = New-Object 'System.Collections.Generic.HashSet[string]'
    $subtreeRoots = @()
    foreach ($r in $second) {
        if ($Full -or $r.Mentions -or $r.Changed -or $r.New) {
            $parts = $r.Path.Split('/')
            for ($p = 1; $p -le $parts.Length; $p++) { [void]$show.Add((($parts[0..($p - 1)]) -join '/')) }
            if ($r.Mentions) { $subtreeRoots += $r.Path }
        }
    }
    foreach ($r in $second) {
        foreach ($rootPath in $subtreeRoots) {
            if ($r.Path.StartsWith($rootPath + '/', [StringComparison]::Ordinal)) { [void]$show.Add($r.Path); break }
        }
    }
    $mentions = @($second | Where-Object { $_.Mentions }).Count
    $changed = @($second | Where-Object { $_.Changed -or $_.New }).Count
    Write-Host ''
    Write-Host ('=== window ' + $w + ': ' + $second.Count + ' elements' + $(if ($second.Count -ge $MaxNodes) { ' (stopped at -MaxNodes)' } else { '' }) +
                ', ' + $mentions + ' mention captions, ' + $changed + ' changed or appeared between the reads ===')
    foreach ($r in $second) {
        if (-not $show.Contains($r.Path)) { continue }
        $flags = @()
        if ($r.Mentions) { $flags += 'MENTIONS-CAPTION' }
        if ($r.Changed) { $flags += 'NAME-LENGTH-CHANGED' }
        if ($r.New) { $flags += 'APPEARED' }
        if ($r.Offscreen) { $flags += 'offscreen' }
        $line = ('  ' * $r.Depth) + $r.Type +
                $(if ($r.Id.Length) { " id='" + $r.Id + "'" } else { '' }) +
                $(if ($r.Class.Length) { " class='" + $r.Class + "'" } else { '' }) +
                $(if ($r.Framework.Length) { ' fw=' + $r.Framework } else { '' }) +
                $(if ($r.Live.Length -and $r.Live -ne 'Off') { ' live=' + $r.Live } else { '' }) +
                ' kids=' + $r.Kids + ' name=' + $r.NameLength + 'ch' +
                $(if ($flags.Count) { ' [' + ($flags -join ' ') + ']' } else { '' })
        Write-Host $line
    }
}
Write-Host ''
Write-Host ('READ BEFORE SHARING: ' + $ShareWarning)
if ($failed -eq $windows.Count) { exit 4 }
exit 0
