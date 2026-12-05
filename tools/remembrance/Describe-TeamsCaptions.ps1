#requires -Version 5.1
#
# Describes the element structure around Microsoft Teams live captions in a running meeting. Use the output to
# identify selectors for Remembrance's caption reader (modules\Remembrance\Captions\TeamsCaptionSource.cs).
#
# WHAT IT READS. The UI Automation tree of every top-level window that belongs to an ms-teams process (new Teams), read
# twice, a few seconds apart, through the same managed client the app uses (System.Windows.Automation).
# The probe reads UI Automation properties and cached child elements.
#
# WHAT IT PRINTS, to this console only (it writes no file):
#   - for each element: its control type, AutomationId, class name, framework, live-region setting, child count, whether
#     it is off screen, and, for descendants only, the LENGTH of its name;
#   - whether its name, AutomationId or class mentions "caption" (one yes/no, not the text);
#   - whether its name's length changed, or it appeared, between the two reads (caption text changes as people talk).
# The window's title is never requested. Descendant Names are read into memory to derive their lengths and the
# "mentions caption" flag. No Name, Value or HelpText is printed. An AutomationId is screened as one token. A class
# is split on whitespace and each token is screened separately. Only exact known structural tokens are printed,
# after masking GUIDs and long digit runs. Unrecognized tokens, including a name with no spaces, are withheld.
# An AutomationId containing whitespace reports its length. Otherwise an "@" is reported as such, and an ID
# longer than 64 characters reports its length. Unknown class tokens all print the same placeholder.
# Review the output on this computer before sharing it.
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

# A token can itself be a name. Only these complete selector tokens may be printed. Ordinal comparison keeps
# case variants and strings containing invisible characters out of the list.
$KnownIdentifiers = [Collections.Generic.HashSet[string]]::new([string[]]@('fui-Button', 'fui-Text', 'ui-box', 'ListBox', 'caption-text-#', 'caption-text-{guid}'), [StringComparer]::Ordinal)
$IdentifierBound = 64

function Get-ScreenedToken([string] $Text) {
    if ($Text.Length -gt $IdentifierBound) { return '<withheld>' }
    $masked = [regex]::Replace($Text, '[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}', '{guid}')
    $masked = [regex]::Replace($masked, '\d{6,}', '#')
    if ($KnownIdentifiers.Contains($masked)) { return $masked }
    return '<withheld>'
}

function Get-MaskedIdentifier([string] $Text) {
    if ([string]::IsNullOrEmpty($Text)) { return '' }
    # A whole AutomationId keeps its existing diagnostics for whitespace, addresses and excessive length.
    if ($Text -match '\s') { return '<withheld: has spaces, ' + $Text.Length + ' chars>' }
    if ($Text.IndexOf('@') -ge 0) { return '<withheld: contains @>' }
    if ($Text.Length -gt $IdentifierBound) { return '<withheld: ' + $Text.Length + ' chars>' }
    return Get-ScreenedToken $Text
}

function Get-MaskedClass([string] $Text) {
    $tokens = foreach ($token in ($Text -split '\s+')) {
        if ($token.Length -gt 0) { Get-ScreenedToken $token }
    }
    return ($tokens -join ' ')
}

# The framework ids UI Automation reports for the kinds of window Teams and Windows draw; anything else is withheld.
$KnownFrameworks = @('Chrome', 'DirectUI', 'InternetExplorer', 'Win32', 'WinForm', 'WPF', 'XAML')

function Get-KnownFramework([string] $Text) {
    if ([string]::IsNullOrEmpty($Text)) { return '' }
    if ($KnownFrameworks -ccontains $Text) { return $Text }
    return '<other>'
}

$ShareWarning = 'Only known selector tokens are shown. Read this output on this computer before you share it, and delete any line that holds a ' +
                "person's name, a meeting's title or anything else from the meeting."

function Test-MentionsCaption([string] $Text) {
    return (-not [string]::IsNullOrEmpty($Text)) -and ($Text.IndexOf('caption', [StringComparison]::OrdinalIgnoreCase) -ge 0)
}

# LiveSetting is newer than the rest (.NET Framework 4.7.1); read it when this runtime has it.
$liveProperty = $AE.GetField('LiveSettingProperty')

# Keep the window's structural fields, then fetch its descendants in bulk. Only the descendants request includes Name.
function Get-CachedWindow($Window) {
    $request = New-Object System.Windows.Automation.CacheRequest
    $request.TreeScope = [System.Windows.Automation.TreeScope]::Element
    $descendantRequest = New-Object System.Windows.Automation.CacheRequest
    $descendantRequest.TreeScope = [System.Windows.Automation.TreeScope]::Descendants
    foreach ($cache in @($request, $descendantRequest)) {
        if ($RawView) { $cache.TreeFilter = [System.Windows.Automation.Automation]::RawViewCondition }
        foreach ($property in @($AE::ControlTypeProperty, $AE::AutomationIdProperty, $AE::ClassNameProperty,
                                $AE::FrameworkIdProperty, $AE::IsOffscreenProperty, $AE::RuntimeIdProperty)) {
            $cache.Add($property)
        }
        if ($null -ne $liveProperty) { $cache.Add($liveProperty.GetValue($null)) }
    }
    $descendantRequest.Add($AE::NameProperty)
    $root = $Window.GetUpdatedCache($request)
    $subtree = $Window.GetUpdatedCache($descendantRequest)
    return [pscustomobject]@{ Root = $root; Subtree = $subtree }
}

function Get-Cached($Element, $Property) {
    try { return $Element.GetCachedPropertyValue($Property) } catch { return $null }
}

# One read of a window: a flat list of records in tree order, each with its depth, keyed by RuntimeId.
function Read-Window($Window) {
    $records = New-Object System.Collections.Generic.List[object]
    $cached = Get-CachedWindow $Window
    $stack = New-Object System.Collections.Generic.Stack[object]
    $stack.Push(@($cached.Root, 0, ''))
    while ($stack.Count -gt 0 -and $records.Count -lt $MaxNodes) {
        $entry = $stack.Pop()
        $element = $entry[0]; $depth = $entry[1]; $path = $entry[2]
        $name = if ($depth -gt 0) { [string](Get-Cached $element $AE::NameProperty) }
        $type = Get-Cached $element $AE::ControlTypeProperty
        $id = [string](Get-Cached $element $AE::AutomationIdProperty)
        $class = [string](Get-Cached $element $AE::ClassNameProperty)
        $runtime = Get-Cached $element $AE::RuntimeIdProperty
        $live = $null
        if ($null -ne $liveProperty) { $live = Get-Cached $element $liveProperty.GetValue($null) }
        $children = @()
        $childSource = if ($depth -eq 0) { $cached.Subtree } else { $element }
        try { $children = @($childSource.CachedChildren) } catch { $children = @() }
        $typeName = ''
        if ($null -ne $type) { $typeName = $type.ProgrammaticName -replace '^ControlType\.', '' }
        $key = ''
        if ($null -ne $runtime) { $key = (@($runtime) -join '.') }
        $records.Add([pscustomobject]@{
            Depth = $depth; Path = $path; Key = $key; Type = $typeName
            Id = (Get-MaskedIdentifier $id); Class = (Get-MaskedClass $class)
            Framework = (Get-KnownFramework ([string](Get-Cached $element $AE::FrameworkIdProperty)))
            Live = $(if ($null -ne $live) { [string]$live } else { '' })
            Offscreen = [bool](Get-Cached $element $AE::IsOffscreenProperty)
            Kids = $children.Count; NameLength = $(if ($null -ne $name) { $name.Length })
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
            '. Reading each twice, ' + $Seconds + ' s apart. Only descendant name lengths are reported.')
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
                ' kids=' + $r.Kids + $(if ($null -ne $r.NameLength) { ' name=' + $r.NameLength + 'ch' }) +
                $(if ($flags.Count) { ' [' + ($flags -join ' ') + ']' } else { '' })
        Write-Host $line
    }
}
Write-Host ''
Write-Host ('READ BEFORE SHARING: ' + $ShareWarning)
if ($failed -eq $windows.Count) { exit 4 }
exit 0
