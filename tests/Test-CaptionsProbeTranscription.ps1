#requires -Version 5.1
# Run the production entrypoint with scoped synthetic registry and process providers. A real window cannot be reached.
param([Parameter(Mandatory)][string]$ProbePath)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$policyPaths = @(
    'HKCU:\SOFTWARE\Policies\Microsoft\Windows\PowerShell\Transcription'
    'HKCU:\SOFTWARE\Policies\Microsoft\PowerShellCore\Transcription'
    'HKLM:\SOFTWARE\Policies\Microsoft\Windows\PowerShell\Transcription'
    'HKLM:\SOFTWARE\Policies\Microsoft\PowerShellCore\Transcription'
)
function Test-Entry([string]$Enabled, [bool]$Raw, [string]$Mode, [int]$ExpectedExit) {
    $seen = [Collections.Generic.List[string]]::new()
    $messages = [Collections.Generic.List[string]]::new()
    $calls = @{ Discovery = 0; Close = 0; Open = 0 }
    function Get-Item([string]$LiteralPath, $ErrorAction) {
        if ($policyPaths -cnotcontains $LiteralPath) { throw 'Unexpected policy path.' }
        $seen.Add($LiteralPath)
        if ($Mode -eq 'inaccessible') { throw [UnauthorizedAccessException]::new('invented failure') }
        if ($Mode -eq 'missing') { throw [Management.Automation.ItemNotFoundException]::new('invented missing key') }
        $key = [pscustomobject]@{ Enabled = ($LiteralPath -ceq $Enabled); Calls = $calls }
        $key | Add-Member -MemberType ScriptMethod -Name GetValue -Value {
            param($Name, $Fallback)
            if ($Name -cne 'EnableTranscripting' -or $Fallback -ne 0) { throw 'Unexpected policy value.' }
            if ($this.Enabled) { return 1 }
            return $Fallback
        }
        $key | Add-Member -MemberType ScriptMethod -Name Close -Value { $this.Calls.Close++ }
        $calls.Open++
        return $key
    }
    function Get-Process([string]$Name, $ErrorAction) { $calls.Discovery++ }
    function Write-Host([string]$Object) { $messages.Add($Object) }

    & $ProbePath -ProcessName 'F-L03-Invented-No-Process' -ShowTokens:$Raw
    if ($LASTEXITCODE -ne $ExpectedExit -or $calls.Open -ne $calls.Close) { throw 'Unexpected exit or unclosed policy key.' }
    if ($ExpectedExit -eq 3) {
        if ($calls.Discovery -ne 0 -or $messages.Count -ne 1 -or
            $messages[0] -notlike '*transcript*' -or $messages[0] -cnotlike '*without -ShowTokens*default screened output*') {
            throw 'Raw refusal must explain transcription and the default before process discovery.'
        }
    } elseif ($calls.Discovery -ne 1 -or $messages.Count -ne 1 -or $messages[0] -notlike 'No F-L03-Invented-No-Process*') {
        throw 'Screened output or permitted raw discovery did not reach the absent-process exit.'
    }
    if (-not $Raw -and $seen.Count -ne 0) { throw 'Screened output read the raw-mode policy.' }
    if ($Enabled -and $Raw -and -not $seen.Contains($Enabled)) { throw 'Enabled policy was not consulted.' }
    if ($Raw -and $ExpectedExit -eq 2 -and (($seen | Sort-Object -Unique) -join '|') -cne (($policyPaths | Sort-Object) -join '|')) {
        throw 'The allowed raw case must consult every distinct policy location.'
    }
}
foreach ($path in $policyPaths) {
    Test-Entry $path $true 'present' 3
    Test-Entry $path $false 'present' 2
}
Test-Entry '' $true 'missing' 2
Test-Entry '' $true 'present' 2
Test-Entry '' $true 'inaccessible' 3
Test-Entry '' $false 'inaccessible' 2
return $true
