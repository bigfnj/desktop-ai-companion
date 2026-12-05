#requires -Version 5.1
param([Parameter(Mandatory)][string]$ProbePath)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$AE = [System.Windows.Automation.AutomationElement]
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($ProbePath, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'Cannot parse the captions probe.' }

# Load the probe functions and their constants without running process or window discovery.
foreach ($statement in $ast.EndBlock.Statements) {
    if ($statement -is [Management.Automation.Language.FunctionDefinitionAst]) {
        . ([scriptblock]::Create($statement.Extent.Text))
    } elseif ($statement -is [Management.Automation.Language.AssignmentStatementAst] -and
        $statement.Left -is [Management.Automation.Language.VariableExpressionAst]) {
        $name = $statement.Left.VariablePath.UserPath
        if ($name -in @('KnownIdentifiers', 'KnownFrameworks', 'IdentifierBound', 'liveProperty', 'FluentTokenPattern')) {
            . ([scriptblock]::Create($statement.Extent.Text))
        }
    }
}

# The production cache builder calls New-Object. Return a recording request for that type alone.
function New-Object([string]$TypeName) {
    if ($TypeName -cne 'System.Windows.Automation.CacheRequest') {
        return ,(Microsoft.PowerShell.Utility\New-Object -TypeName $TypeName)
    }
    $request = [pscustomobject]@{
        TreeScope = [System.Windows.Automation.TreeScope]::Element
        TreeFilter = [System.Windows.Automation.Automation]::ControlViewCondition
        Properties = [Collections.Generic.HashSet[int]]::new()
    }
    $request | Add-Member ScriptMethod Add {
        param($Property)
        [void]$this.Properties.Add($Property.Id)
    }
    $request | Add-Member ScriptMethod Clone { throw 'An unrecorded copy of a cache request is unsafe.' }
    return $request
}

function New-ProbeNode([int]$Number, [string]$Label, [object[]]$Children) {
    $node = [pscustomobject]@{
        Number = $Number; Label = $Label; CachedChildren = $Children; NameReads = 0
    }
    $node | Add-Member ScriptMethod GetCachedPropertyValue {
        param($Property)
        if ($Property -eq $AE::RuntimeIdProperty) { return ,@($this.Number) }
        if ($Property -eq $AE::NameProperty) { $this.NameReads++; return $this.Label }
        if ($Property -eq $AE::ControlTypeProperty) { return [System.Windows.Automation.ControlType]::Text }
        if ($Property -eq $AE::FrameworkIdProperty) { return 'WPF' }
        if ($Property -eq $AE::IsOffscreenProperty) { return $false }
        return ''
    }
    return $node
}

$MaxNodes = 100
$ShowTokens = $false
foreach ($RawView in @($false, $true)) {
    $leaf = New-ProbeNode 3 'invented caption' @()
    $child = New-ProbeNode 2 'InventedSpeaker' @($leaf)
    $root = New-ProbeNode 1 'InventedWindowTitle' @()
    $window = [pscustomobject]@{
        Root = $root
        Subtree = [pscustomobject]@{ CachedChildren = @($child) }
        Requests = [Collections.Generic.List[object]]::new()
    }
    $window | Add-Member ScriptMethod GetUpdatedCache {
        param($Request)
        # Snapshot the request at submission so a later change cannot hide a title fetch.
        $this.Requests.Add([pscustomobject]@{
            Scope = $Request.TreeScope
            HasName = $Request.Properties.Contains($AE::NameProperty.Id)
            Filter = $Request.TreeFilter
        })
        if ($Request.TreeScope -eq [System.Windows.Automation.TreeScope]::Element) { return $this.Root }
        if ($Request.TreeScope -eq [System.Windows.Automation.TreeScope]::Descendants) { return $this.Subtree }
        throw ('Unexpected cache scope: ' + $Request.TreeScope)
    }

    $records = Read-Window $window
    if ($window.Requests.Count -ne 2) { throw 'The traversal did not submit two cache requests.' }
    $expectedFilter = if ($RawView) { [System.Windows.Automation.Automation]::RawViewCondition }
                      else { [System.Windows.Automation.Automation]::ControlViewCondition }
    foreach ($snapshot in $window.Requests) {
        if (($snapshot.Scope -band [System.Windows.Automation.TreeScope]::Element) -and $snapshot.HasName) {
            throw 'The root cache request included the window title.'
        }
        if (-not [object]::ReferenceEquals($snapshot.Filter, $expectedFilter)) { throw 'Cache request used the wrong view.' }
    }
    if ($window.Requests[0].Scope -ne [System.Windows.Automation.TreeScope]::Element -or
        $window.Requests[1].Scope -ne [System.Windows.Automation.TreeScope]::Descendants -or
        -not $window.Requests[1].HasName) { throw 'Descendant names were not requested separately from root properties.' }
    if ($records.Count -ne 3 -or ($records.Depth -join ',') -cne '0,1,2' -or ($records.Key -join ',') -cne '1,2,3' -or
        $records[0].Kids -ne 1 -or $records[2].Path -cne '/0/0') { throw 'Traversal lost the invented root, child or grandchild.' }
    if ($root.NameReads -ne 0 -or $child.NameReads -ne 1 -or $leaf.NameReads -ne 1) {
        throw 'Expected zero root name reads and one per descendant.'
    }
}
return $true
