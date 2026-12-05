#requires -Version 5.1
#
# Describes the structure around live captions in Teams. Remembrance's reader needs selectors that distinguish
# captions from another panel with the same shape, such as meeting chat. Run this probe when identifying a layout.
#
# WHAT IT READS. The probe takes two UI Automation property and child-element snapshots of the top-level windows
# owned by the selected process. It uses no control patterns, focus changes, keyboard or mouse input. It sends no
# window messages itself. UI Automation makes the requests that retrieve the tree.
# The root request excludes Name. Descendant Names are read into memory and may include a meeting or page title.
# No Name, Value or HelpText is printed.
#
# WHAT IT PRINTS. The console shows control structure, counts and caption/change flags. Name lengths appear only
# for elements that mention captions, changed or appeared, or beneath an element mentioning captions. Window,
# TitleBar and Document never show a name length. Lengths and counts can describe the meeting's size and speakers.
#
# AutomationIds are screened whole. Class strings are split on whitespace. After masking GUIDs and long digit runs,
# only known tokens and complete Fluent v9 or Northstar class spellings pass. A structural-looking token may contain a
# name: ui-boxavery passes the Northstar rule. Unknowns print as <withheld>, once per consecutive class-token run.
# Read output locally before sharing. Use -ShowTokens only for local selector discovery. It shows unscreened ids and
# classes, marks the output, and escapes non-printing characters. A manual Start-Transcript copies console output.
# Use -ShowTokens in Windows PowerShell (powershell.exe). It refuses raw output if policy enables transcription
# or logs Microsoft.PowerShell.Utility or Microsoft.PowerShell.Core. These modules handle the rows and can record raw
# tokens in the event log. PowerShell 7 (pwsh) supports screened output only because its configuration files can also
# enable logging. Share only derived selectors.
#   1. Join a meeting in the Teams desktop app (new Teams) and turn on live captions; let people talk.
#   2. In a PowerShell window:
#        powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools\remembrance\Describe-TeamsCaptions.ps1
#      It prints the parts of the tree that mention captions or changed while it watched. -Full prints every element.
#   3. Repeat with captions in each placement you use. Use -ShowTokens locally if a needed selector was withheld.
#   4. Check the output on this computer. With -ShowTokens, share only the derived selectors.
#
# Exit 0 = described at least one Teams window. 2 = no window for the selected process. 3 = raw output refused
# because of the PowerShell edition, an applicable logging policy or an unreadable policy. 4 = UI Automation failed.

param(
    # Seconds between the two reads. Long enough for a caption line to grow while someone talks.
    [ValidateRange(1, 30)]
    [int] $Seconds = 4,
    # Print every element of every Teams window, not only the parts that mention captions or changed.
    [switch] $Full,
    # Show unscreened identifiers and class tokens on this console for local selector discovery.
    [switch] $ShowTokens,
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

function Test-ProbePolicyEnabled($Key, [string] $Name) {
    $value = $Key.GetValue($Name, 0)
    if ($value -isnot [array]) {
        if ([string]$value -ceq '0') { return $false }
        if ([string]$value -ceq '1') { return $true }
    }
    throw 'Unrecognized logging policy flag.'
}

function Test-ProbeModuleLogging($Key) {
    if (-not (Test-ProbePolicyEnabled $Key 'EnableModuleLogging')) { return $false }
    # PowerShell takes the module patterns from the registry value names in this subkey.
    # A ModuleNames value can also name modules directly. Respect a match in either representation.
    [string[]]$patterns = @()
    $namesKey = $Key.OpenSubKey('ModuleNames')
    if ($null -ne $namesKey) {
        try { $patterns = $namesKey.GetValueNames() } finally { $namesKey.Close() }
    } else {
        # OpenSubKey can return null on failure. Confirm the list subkey is absent.
        if ($Key.GetSubKeyNames() -contains 'ModuleNames') { throw 'The ModuleNames subkey could not be opened.' }
    }
    $direct = $Key.GetValue('ModuleNames', $null)
    if ($null -ne $direct) {
        if ($direct -isnot [string[]] -and $direct -isnot [string]) { throw 'Unrecognized ModuleNames policy value.' }
        $patterns += $direct
    }
    foreach ($moduleName in @('Microsoft.PowerShell.Utility', 'Microsoft.PowerShell.Core')) {
        foreach ($pattern in $patterns) {
            if ([string]::Equals($moduleName, $pattern, [StringComparison]::OrdinalIgnoreCase)) { return $true }
            if ([Management.Automation.WildcardPattern]::ContainsWildcardCharacters($pattern)) {
                $wildcard = [Management.Automation.WildcardPattern]::new($pattern, [Management.Automation.WildcardOptions]::IgnoreCase)
                if ($wildcard.IsMatch($moduleName)) { return $true }
            }
        }
    }
    return $false
}

function Get-ProbeLoggingPolicy([string] $HostEdition) {
    if ($HostEdition -ne 'Desktop') {
        return '-ShowTokens requires Windows PowerShell (powershell.exe). PowerShell 7 (pwsh) can also enable logging in configuration files.'
    }
    try {
        foreach ($hive in @('HKCU:', 'HKLM:')) {
            foreach ($edition in @('Windows\PowerShell', 'PowerShellCore')) {
                foreach ($section in @('Transcription', 'ModuleLogging')) {
                    $path = "$hive\SOFTWARE\Policies\Microsoft\$edition\$section"
                    try { $key = Get-Item -LiteralPath $path -ErrorAction Stop }
                    catch [System.Management.Automation.ItemNotFoundException] { continue }
                    try {
                        if ($section -eq 'Transcription') {
                            if (Test-ProbePolicyEnabled $key 'EnableTranscripting') { return 'PowerShell transcription policy records console output.' }
                        } elseif (Test-ProbeModuleLogging $key) {
                            return 'PowerShell module logging policy can record raw tokens in the event log.'
                        }
                    } finally { $key.Close() }
                }
            }
        }
    } catch { return 'PowerShell transcription or module logging policy could not be checked.' }
}

if ($ShowTokens) {
    $policyReason = Get-ProbeLoggingPolicy $PSVersionTable.PSEdition
    if ($policyReason) {
        Write-Host ($policyReason + ' Raw tokens may contain names. Run without -ShowTokens for the default screened output.')
        exit 3
    }
}

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$AE = [System.Windows.Automation.AutomationElement]

# Exact tokens and Fluent component/slot class spellings. \A and \z require the entire token, including its end.
$KnownIdentifiers = [Collections.Generic.HashSet[string]]::new([string[]]@('ListBox', 'caption-text-#', 'caption-text-{guid}'), [StringComparer]::Ordinal)
$IdentifierBound = 64
$FluentTokenPattern = [regex]::new('\A(?:fui-[A-Z][A-Za-z]*(?:__[a-z][A-Za-z]*)?|ui-[a-z]+(?:__[a-z]+)*)\z', [Text.RegularExpressions.RegexOptions]::CultureInvariant)
$KnownFrameworks = [Collections.Generic.HashSet[string]]::new([string[]]@('Chrome', 'DirectUI', 'InternetExplorer', 'Win32', 'WinForm', 'WPF', 'XAML'), [StringComparer]::Ordinal)
$RawMarker = 'LOCAL READING ONLY. Tokens may contain names. Share only derived selectors. | '
$ShareWarning = 'READ BEFORE SHARING. Name lengths and counts can describe meeting size and speakers. Review the output locally.'

function Get-ScreenedToken([string] $Text) {
    if ([string]::IsNullOrEmpty($Text)) { return '' }
    if ($Text.Length -gt $IdentifierBound) { return '<withheld>' }
    $masked = [regex]::Replace($Text, '[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}', '{guid}')
    $masked = [regex]::Replace($masked, '\d{6,}', '#')
    if ($KnownIdentifiers.Contains($masked) -or $FluentTokenPattern.IsMatch($masked)) { return $masked }
    return '<withheld>'
}

function Get-MaskedClass([string] $Text) {
    $previous = ''
    $tokens = foreach ($token in ($Text -split '\s+')) {
        if ($token.Length -eq 0) { continue }
        $screened = Get-ScreenedToken $token
        if ($screened -cne '<withheld>' -or $previous -cne '<withheld>') { $screened }
        $previous = $screened
    }
    return ($tokens -join ' ')
}

function ConvertTo-LocalToken([string] $Text) {
    # Preserve printable Unicode scalars. Escape controls, formatting and direction controls, unassigned/private
    # characters, unpaired surrogates, and Unicode line/paragraph separators before writing to a console.
    $line = [Text.StringBuilder]::new($Text.Length)
    for ($i = 0; $i -lt $Text.Length; $i++) {
        $width = 1
        if ([char]::IsSurrogatePair($Text, $i)) { $width = 2 }
        $category = [Globalization.CharUnicodeInfo]::GetUnicodeCategory($Text, $i)
        if ($category -in @('Control', 'Format', 'Surrogate', 'PrivateUse', 'OtherNotAssigned', 'LineSeparator', 'ParagraphSeparator')) {
            $scalar = if ($width -eq 2) { [char]::ConvertToUtf32($Text, $i) } else { [int]$Text[$i] }
            [void]$line.Append(('\u{0:X4}' -f $scalar))
        } else {
            [void]$line.Append($Text, $i, $width)
        }
        $i += $width - 1
    }
    return $line.ToString()
}

function Format-ProbeToken([string] $Text, [switch] $Class) {
    if ($ShowTokens) { return ConvertTo-LocalToken $Text }
    if ($Class) { return Get-MaskedClass $Text }
    return Get-ScreenedToken $Text
}

function Get-KnownFramework([string] $Text) {
    if ([string]::IsNullOrEmpty($Text)) { return '' }
    if ($KnownFrameworks.Contains($Text)) { return $Text }
    return '<other>'
}

function Write-SharingNotice {
    if ($ShowTokens) { Write-Host ($RawMarker + $ShareWarning + ' A manual Start-Transcript copies this console output.') } else { Write-Host $ShareWarning }
}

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
            Id = (Format-ProbeToken $id); Class = (Format-ProbeToken $class -Class)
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

# Read-Window returns records in tree order, so each parent's caption-subtree status is known before its children.
function Format-ProbeRows($Records) {
    $show = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $mentioned = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($r in $Records) {
        $slash = $r.Path.LastIndexOf('/')
        $belowCaption = $slash -ge 0 -and $mentioned.Contains($r.Path.Substring(0, $slash))
        if ($r.Mentions -or $belowCaption) { [void]$mentioned.Add($r.Path) }
        if ($Full -or $r.Changed -or $r.New -or $mentioned.Contains($r.Path)) {
            $path = $r.Path
            while ($show.Add($path)) {
                $slash = $path.LastIndexOf('/')
                if ($slash -lt 0) { break }
                $path = $path.Substring(0, $slash)
            }
        }
    }
    foreach ($r in $Records) {
        if (-not $show.Contains($r.Path)) { continue }
        $flags = @()
        if ($r.Mentions) { $flags += 'MENTIONS-CAPTION' }
        if ($r.Changed) { $flags += 'NAME-LENGTH-CHANGED' }
        if ($r.New) { $flags += 'APPEARED' }
        if ($r.Offscreen) { $flags += 'offscreen' }
        $eligible = $r.Changed -or $r.New -or $mentioned.Contains($r.Path)
        $showLength = $eligible -and $null -ne $r.NameLength -and $r.Type -cnotin @('Window', 'TitleBar', 'Document')
        $prefix = if ($ShowTokens) { $RawMarker } else { '' }
        $line = $prefix + ('  ' * $r.Depth) + $r.Type +
                $(if ($r.Id.Length) { " id='" + $r.Id + "'" } else { '' }) +
                $(if ($r.Class.Length) { " class='" + $r.Class + "'" } else { '' }) +
                $(if ($r.Framework.Length) { ' fw=' + $r.Framework } else { '' }) +
                $(if ($r.Live.Length -and $r.Live -ne 'Off') { ' live=' + $r.Live } else { '' }) +
                ' kids=' + $r.Kids + $(if ($showLength) { ' name=' + $r.NameLength + 'ch' }) +
                $(if ($flags.Count) { ' [' + ($flags -join ' ') + ']' } else { '' })
        $line
    }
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

Write-SharingNotice
Write-Host ($ProcessName + ' top-level windows: ' + $windows.Count + '. View: ' + $(if ($RawView) { 'raw' } else { 'control' }) +
            '. Reading each twice, ' + $Seconds + ' s apart.')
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
    $mentions = @($second | Where-Object { $_.Mentions }).Count
    $changed = @($second | Where-Object { $_.Changed -or $_.New }).Count
    Write-Host ''
    Write-Host ('=== window ' + $w + ': ' + $second.Count + ' elements' + $(if ($second.Count -ge $MaxNodes) { ' (stopped at -MaxNodes)' } else { '' }) +
                ', ' + $mentions + ' mention captions, ' + $changed + ' changed or appeared between the reads ===')
    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }
}
Write-Host ''
Write-SharingNotice
if ($failed -eq $windows.Count) { exit 4 }
exit 0
