#requires -Version 5.1
[CmdletBinding()]
param([switch]$Mutate)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) {
    [string[]]$forward = @()
    if ($Mutate) { $forward += '-Mutate' }
    & pwsh -NoProfile -File $PSCommandPath @forward
    exit $LASTEXITCODE
}
Set-StrictMode -Version Latest
$checker = Join-Path $PSScriptRoot 'Test-AgentBrokerStampedInitialize.ps1'
$support = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'AgentBrokerStampedInitialize.Support.ps1'))
$tokens = $null; $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($checker, [ref]$tokens, [ref]$errors)
$tries = @($ast.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] })
$http = @($ast.FindAll({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Read-HttpInitialize'}, $true))
if ($errors.Count -or $tries.Count -ne 1 -or $tries[0].CatchClauses.Count -ne 1 -or $null -eq $tries[0].Finally -or $http.Count -ne 1) { throw 'Unexpected release checker structure.' }
# Exercise the actual caller's catch and finally without starting its candidate Worker.
$runBody = [scriptblock]::Create('try { & $fixtureBody } ' + $tries[0].CatchClauses[0].Extent.Text + ' finally ' + $tries[0].Finally.Extent.Text)
$readHttp = [scriptblock]::Create($http[0].Extent.Text)

function New-ChildDouble([string]$Name, [bool]$Stalled, [bool]$StopFails = $false) {
    $child = [pscustomobject]@{ Name=$Name; HasExited=$false; Stalled=$Stalled; StopFails=$StopFails }
    $child | Add-Member ScriptMethod Kill { param($tree) $events.Add('stop/' + $this.Name); if ($this.StopFails) { throw 'stop fixture failed' } }
    $child | Add-Member ScriptMethod WaitForExit { param($timeout) $events.Add('wait/' + $this.Name); return !$this.Stalled }
    $child | Add-Member ScriptMethod Dispose { $events.Add('dispose/' + $this.Name) }
    return $child
}

function Test-Cleanup {
    function Remove-OwnedIdentity { param($Ready) $events.Add('identity'); if ($identityFails) { throw 'identity fixture failed' } }
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
    foreach ($case in 'healthy', 'stalled', 'double-failure', 'identity-failure', 'multiple-failures') {
        $events = [Collections.Generic.List[string]]::new()
        $stalled = $case -in 'stalled','double-failure','multiple-failures'
        $identityFails = $case -eq 'identity-failure'
        $children = @((New-ChildDouble 'service' $false), (New-ChildDouble 'stdio' $stalled), (New-ChildDouble 'channel' $false ($case -eq 'multiple-failures')))
        $owned = [IO.Directory]::CreateDirectory((Join-Path $tempRoot ('agentbroker-stamped-init-' + [guid]::NewGuid().ToString('N')))).FullName
        $state = Join-Path $owned 'broker-state.json'
        if ($identityFails) { [IO.File]::WriteAllText($state, '{"BrokerId":"synthetic-fixture"}') }
        $ready = $null; $primaryFailure = $null; $errorText = ''; $warnings = @()
        $fixtureBody = { if ($case -eq 'double-failure') { throw 'original failure' } }
        try {
            try { & $runBody 3>&1 | ForEach-Object { if ($_ -is [Management.Automation.WarningRecord]) { $warnings += $_ } } }
            catch { $errorText = $_.Exception.Message }
            $expect = 'stop/channel,wait/channel,dispose/channel,stop/stdio,wait/stdio,dispose/stdio,stop/service,wait/service,dispose/service'
            if (!$stalled) { $expect += ',identity' }
            if ($identityFails -and (![IO.File]::Exists($state) -or
                [IO.File]::ReadAllText($state) -cne '{"BrokerId":"synthetic-fixture"}')) {
                throw 'STAMPED_RECOVERY_STATE_RETAINED: identity finalization lost the private store.'
            }
            if (($events -join ',') -cne $expect -or [IO.Directory]::Exists($owned) -ne ($stalled -or $identityFails)) { throw "Wrong cleanup in $case ($events)." }
            switch ($case) {
                healthy { if ($errorText) { throw $errorText } }
                stalled { if ($errorText -notmatch 'Child 1 exit was unconfirmed') { throw 'Missing child failure.' } }
                'double-failure' { if ($errorText -cne 'original failure' -or ($warnings -join ' ') -notmatch 'Child 1 exit was unconfirmed') { throw 'Primary error or cleanup detail was lost.' } }
                'identity-failure' { if ($errorText -notmatch 'identity fixture failed' -or !$errorText.Contains($owned)) { throw 'Missing identity failure or recovery directory.' } }
                'multiple-failures' { if ($errorText -notmatch 'Child 2 stop failed' -or $errorText -notmatch 'Child 1 exit was unconfirmed') { throw 'Independent failures were not reported together.' } }
            }
        } finally {
            if ([IO.File]::Exists($state)) { [IO.File]::Delete($state) }
            if ([IO.Directory]::Exists($owned)) { [IO.Directory]::Delete($owned, $false) }
        }
    }
}

function Test-Http {
    . $readHttp
    $requestId = [long]7; $request = '{"jsonrpc":"2.0","id":7,"method":"initialize"}'
    function Invoke-WebRequest { [pscustomobject]@{Content=$wire; Headers=@{'Content-Type'=$type}} }
    $answer = '{"jsonrpc":"2.0","id":7,"result":{"chosen":true}}'
    $other = '{"jsonrpc":"2.0","id":"7","result":{"chosen":false}}'
    $requestFrame = '{"jsonrpc":"2.0","id":7,"method":"ping"}'
    $notification = '{"jsonrpc":"2.0","method":"notifications/message","params":{"level":"info","data":"ready"}}'
    $wire = $answer; $type = 'application/json'
    if (!(Read-HttpInitialize 'in-memory')['result']['chosen']) { throw 'Plain JSON failed.' }
    $type = 'Text/Event-Stream; charset=utf-8'
    foreach ($nl in [string][char]10, [Environment]::NewLine, [string][char]13) {
        $wire = @(': comment','id: prime','data:','',("data:" + $notification),'',("data: " + $requestFrame),'',("data:" + $other),'',
                  'event: message','data:{"jsonrpc":"2.0",','data: "id":7,"result":{"chosen":true}}','','') -join $nl
        if (!(Read-HttpInitialize 'in-memory')['result']['chosen']) { throw 'Failed to select numeric response id 7.' }
    }
    $wire = 'data:' + $answer + [char]10
    try { $null = Read-HttpInitialize 'in-memory' }
    catch { if ($_.Exception.Message -like '*did not contain a response*') { return }; throw }
    throw 'Dispatched the incomplete final event.'
}

# The shared directory sits immediately below the assembly's base. Nested fixture folders can use any name.
function Test-RegistrySources([string[]]$Files) {
    $owner = Join-Path $PSScriptRoot 'AgentBroker.TestSupport\OwnedScratch.cs'
    $definition = 'private static readonly string parent = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "scratch"));'
    $base = '\b(?:AppContext|AppDomain\s*\.\s*CurrentDomain)\s*\.\s*BaseDirectory\b'
    $segment = '@?"(?:\.?[/\\]+)?scratch(?:[/\\][^"\r\n]*)?"'
    if ($Files -notcontains $owner) { throw 'The source inventory omitted the scratch owner.' }
    foreach ($file in $Files) {
        $source = [IO.File]::ReadAllText($file)
        if ($file -eq $owner) { $source = $source.Replace($definition, '') }
        if ($source -notmatch $segment -or $source -notmatch $base) { continue }
        $bases = @($base) + @([regex]::Matches($source, "(\w+)\s*=\s*(?:System\.)?$base\s*;") | ForEach-Object { '\b' + $_.Groups[1].Value + '\b' })
        $segments = @($segment) + @([regex]::Matches($source, "(?i)(\w+)\s*=\s*$segment\s*;") | ForEach-Object { '\b' + $_.Groups[1].Value + '\b' })
        $origin = '(?:' + ($bases -join '|') + ')'
        $child = '(?:' + ($segments -join '|') + ')'
        $pattern = "(?i)(?:Path\s*\.\s*(?:Combine|Join)\s*\(\s*(?:System\.)?$origin\s*,\s*$child|$origin\s*\+\s*$child)"
        $found = [regex]::Match($source, $pattern)
        if ($found.Success) {
            $line = 1 + [regex]::Matches($source.Substring(0, $found.Index), '\n').Count
            throw ("Unregistered scratch path at {0}:{1}" -f $file, $line)
        }
    }
}

function Invoke-Checks([string]$Library, [string[]]$Files) {
    . ([scriptblock]::Create($Library))
    $failures = [Collections.Generic.List[string]]::new()
    foreach ($case in @(@('STAMPED_CLEANUP_CONTINUES',{ Test-Cleanup }), @('STAMPED_HTTP_EVENT_RESPONSE',{ Test-Http }),
                         @('SCRATCH_ALLOCATIONS_REGISTERED',{ Test-RegistrySources $Files }))) {
        try { & $case[1]; Write-Host ('PASS ' + $case[0]) }
        catch { $failures.Add($case[0]); Write-Host ('FAIL ' + $case[0] + ' ' + $_.Exception.Message) }
    }
    return $failures.ToArray()
}

$files = @(foreach ($folder in 'AgentBroker.Worker.Tests','AgentBroker.Network.Tests','AgentBroker.TestSupport') {
    Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot $folder) -Recurse -File -Filter '*.cs' |
        Where-Object { $_.FullName -notmatch '[/\\](?:bin|obj)[/\\]' } | ForEach-Object FullName
})
$failures = @(Invoke-Checks $support $files)
if ($failures.Count) { throw ('Release test rules failed: ' + ($failures -join ', ')) }
if ($Mutate) {
    foreach ($m in @(
        @('STAMPED_CLEANUP_CONTINUES', '$allExited = $false', '$allExited = $false; break'),
        @('STAMPED_CLEANUP_CONTINUES', 'throw [IO.IOException]::new(($failures -join [Environment]::NewLine))', '# discard recovery state'),
        @('STAMPED_HTTP_EVENT_RESPONSE', "StartsWith('data:',", "StartsWith('data: ',")
    )) {
        if ([regex]::Matches($support, [regex]::Escape($m[1])).Count -ne 1) { throw ('Mutation anchor count changed for ' + $m[0]) }
        $bad = @(Invoke-Checks ($support.Replace($m[1], $m[2])) $files)
        if ($bad.Count -ne 1 -or $bad[0] -cne $m[0]) { throw ('Mutation missed its witness: ' + $m[0]) }
        Write-Host ('FIRED ' + $m[0])
    }
    $source = Join-Path ([IO.Path]::GetTempPath()) ('unregistered-fixture-' + [guid]::NewGuid().ToString('N') + '.cs')
    try {
        [IO.File]::WriteAllText($source, 'class Fixture { void Run() { var nested = Path.Combine(AppContext.BaseDirectory, "fixtures", "scratch"); } }')
        Test-RegistrySources ($files + $source)
        [IO.File]::WriteAllText($source, 'class Fixture { void Run() { var bin = AppContext.BaseDirectory; var name = "scratch"; var root = Path.Combine(bin, name); Directory.CreateDirectory(Path.Combine(root, "new")); } }')
        $bad = @(Invoke-Checks $support ($files + $source))
        if ($bad.Count -ne 1 -or $bad[0] -cne 'SCRATCH_ALLOCATIONS_REGISTERED') { throw 'Direct allocation failed to trigger the source check.' }
        Write-Host 'FIRED SCRATCH_ALLOCATIONS_REGISTERED'
    } finally { [IO.File]::Delete($source) }
}
Write-Output 'AgentBroker release test rules: 3 passed.'
