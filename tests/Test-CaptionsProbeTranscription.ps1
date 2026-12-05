#requires -Version 5.1
# Exercise the probe against invented policy keys and an absent process. No actual registry or windows are queried.
param([Parameter(Mandatory)][string]$ProbePath)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$policyRoots = @(
    'HKCU:\SOFTWARE\Policies\Microsoft\Windows\PowerShell'
    'HKCU:\SOFTWARE\Policies\Microsoft\PowerShellCore'
    'HKLM:\SOFTWARE\Policies\Microsoft\Windows\PowerShell'
    'HKLM:\SOFTWARE\Policies\Microsoft\PowerShellCore'
)
$policyPaths = @(foreach ($root in $policyRoots) { "$root\Transcription"; "$root\ModuleLogging" })
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($ProbePath, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'The captions probe did not parse.' }
# Install just the production functions in this scope so the Desktop policy can also be exercised under pwsh.
# The native-edition cases below invoke the unmodified script with its real parameter binding and edition selection.
foreach ($node in $ast.EndBlock.Statements) {
    if ($node -is [Management.Automation.Language.FunctionDefinitionAst]) { . ([scriptblock]::Create($node.Extent.Text)) }
}

function Test-PolicyCase {
    param([string]$Label, [string]$Policy, [string]$Mode = 'subkey', $Flag = 1, $Names = @('*'),
          $DirectNames, [string]$Reason, [switch]$AllMissing)

    $seen = [Collections.Generic.List[string]]::new()
    $messages = [Collections.Generic.List[string]]::new()
    $calls = @{ Discovery = 0; Open = 0; Close = 0 }
    function Get-Item([string]$LiteralPath, $ErrorAction) {
        if ($policyPaths -cnotcontains $LiteralPath) { throw "Unexpected policy path: $LiteralPath" }
        $seen.Add($LiteralPath)
        if ($AllMissing -or $LiteralPath -cne $Policy) { throw [Management.Automation.ItemNotFoundException]::new('invented missing key') }
        if ($Mode -eq 'unreadable') { throw [UnauthorizedAccessException]::new('invented unreadable key') }
        $isModule = $LiteralPath.EndsWith('\ModuleLogging', [StringComparison]::Ordinal)
        $key = [pscustomobject]@{ Flag=$Flag; Names=$Names; DirectNames=$DirectNames; Mode=$Mode; IsModule=$isModule; Calls=$calls }
        $key | Add-Member -MemberType ScriptMethod -Name GetValue -Value {
            param($Name, $Fallback)
            if ($this.IsModule -and $Name -ceq 'ModuleNames') {
                if ($this.Mode -eq 'direct') { return ,$this.Names }
                if ($null -ne $this.DirectNames) { return ,$this.DirectNames }
                return $Fallback
            }
            $expectedName = if ($this.IsModule) { 'EnableModuleLogging' } else { 'EnableTranscripting' }
            if ($Name -cne $expectedName -or $Fallback -ne 0) { throw 'Unexpected policy flag read.' }
            return $this.Flag
        }
        $key | Add-Member -MemberType ScriptMethod -Name OpenSubKey -Value {
            param($Name)
            if (-not $this.IsModule -or $Name -cne 'ModuleNames') { throw 'Unexpected policy subkey.' }
            if ($this.Mode -eq 'denied-names') { throw [UnauthorizedAccessException]::new('invented unreadable ModuleNames') }
            if ($this.Mode -in @('direct','missing-names','listed-but-unopenable')) { return $null }
            $namesKey = [pscustomobject]@{ Names=$this.Names; Calls=$this.Calls }
            $namesKey | Add-Member -MemberType ScriptMethod -Name GetValueNames -Value { return ,$this.Names }
            $namesKey | Add-Member -MemberType ScriptMethod -Name Close -Value { $this.Calls.Close++ }
            $this.Calls.Open++
            return $namesKey
        }
        $key | Add-Member -MemberType ScriptMethod -Name GetSubKeyNames -Value {
            if ($this.Mode -in @('direct','missing-names')) { return ,([string[]]@()) }
            return ,([string[]]@('ModuleNames'))
        }
        $key | Add-Member -MemberType ScriptMethod -Name Close -Value { $this.Calls.Close++ }
        $calls.Open++
        return $key
    }
    function Get-Process([string]$Name, $ErrorAction) { $calls.Discovery++ }
    function Write-Host([string]$Object) { $messages.Add($Object) }

    $result = Get-ProbeLoggingPolicy 'Desktop'
    $expectedReason = switch ($Reason) {
        'transcript' { 'PowerShell transcription policy records console output.' }
        'module logging' { 'PowerShell module logging policy can record raw tokens in the event log.' }
        'could not be checked' { 'PowerShell transcription or module logging policy could not be checked.' }
    }
    if ($result -cne $expectedReason) {
        throw "$Label - Desktop policy returned '$result', expected '$Reason'."
    }
    if ($calls.Open -ne $calls.Close -or ($Policy -and !$seen.Contains($Policy))) {
        throw "$Label - a key was skipped or left open."
    }
    if (!$Reason -and (($seen | Sort-Object) -join '|') -cne (($policyPaths | Sort-Object) -join '|')) {
        throw "$Label - Desktop did not check all eight policy locations exactly once."
    }
    $seen.Clear()
    $core = Get-ProbeLoggingPolicy 'Core'
    if ($core -notmatch 'PowerShell 7|pwsh' -or $seen.Count -ne 0) { throw "$Label - Core did not refuse before reading policy." }

    foreach ($raw in @($false, $true)) {
        $calls.Discovery = 0
        $seen.Clear()
        $messages.Clear()
        & $ProbePath -ProcessName 'F-L03-Invented-No-Process' -ShowTokens:$raw
        $nativeCore = $PSVersionTable.PSEdition -eq 'Core'
        $refused = $raw -and ($nativeCore -or $Reason)
        $expectedExit = if ($refused) { 3 } else { 2 }
        if ($LASTEXITCODE -ne $expectedExit -or $calls.Open -ne $calls.Close -or $messages.Count -ne 1) {
            throw "$Label - raw=$raw, expected exit $expectedExit, one message and every key closed."
        }
        if ($refused) {
            $why = if ($nativeCore) { $core } else { $expectedReason }
            if ($calls.Discovery -ne 0 -or !$messages[0].StartsWith($why, [StringComparison]::Ordinal) -or
                $messages[0] -cnotlike '*without -ShowTokens*default screened output*') {
                throw "$Label - native refusal must name the cause and screened fallback before discovery."
            }
        } elseif ($calls.Discovery -ne 1 -or $messages[0] -notlike 'No F-L03-Invented-No-Process*') {
            throw "$Label - expected only the absent-process diagnostic."
        }
        if ((!$raw -or $nativeCore) -and $seen.Count -ne 0) { throw "$Label - native invocation unexpectedly read policy." }
    }
}

Test-PolicyCase -Label 'all keys missing' -AllMissing
foreach ($root in $policyRoots) {
    Test-PolicyCase -Label "$root transcription" -Policy "$root\Transcription" -Reason 'transcript'
    Test-PolicyCase -Label "$root module wildcard" -Policy "$root\ModuleLogging" -Names @('*') -Reason 'module logging'
    Test-PolicyCase -Label "$root Utility" -Policy "$root\ModuleLogging" -Names @('Other', 'microsoft.powershell.utility') -Reason 'module logging'
    Test-PolicyCase -Label "$root Core only" -Policy "$root\ModuleLogging" -Names @('Microsoft.PowerShell.Core') -Reason 'module logging'
}
$transcription = $policyRoots[0] + '\Transcription'
$modulePolicy = $policyRoots[0] + '\ModuleLogging'
Test-PolicyCase -Label 'disabled transcription' -Policy $transcription -Flag 0
Test-PolicyCase -Label 'unreadable transcription' -Policy $transcription -Mode 'unreadable' -Reason 'could not be checked'
Test-PolicyCase -Label 'disabled module logging' -Policy $modulePolicy -Flag 0 -Mode 'denied-names'
Test-PolicyCase -Label 'unrelated logged modules' -Policy $modulePolicy -Names @('Other', 'Microsoft.PowerShell.Management')
Test-PolicyCase -Label 'matching module pattern' -Policy $modulePolicy -Names @('Microsoft.PowerShell.Util*') -Reason 'module logging'
Test-PolicyCase -Label 'empty module subkey' -Policy $modulePolicy -Names ([string[]]@())
Test-PolicyCase -Label 'missing module list' -Policy $modulePolicy -Mode 'missing-names'
Test-PolicyCase -Label 'direct module list' -Policy $modulePolicy -Mode 'direct' -Names ([string[]]@('Other','Microsoft.PowerShell.Utility')) -Reason 'module logging'
Test-PolicyCase -Label 'empty child and matching direct list' -Policy $modulePolicy -Names ([string[]]@()) -DirectNames 'Microsoft.PowerShell.Core' -Reason 'module logging'
Test-PolicyCase -Label 'unrelated child and matching direct list' -Policy $modulePolicy -Names @('Other') -DirectNames 'Microsoft.PowerShell.Utility' -Reason 'module logging'
Test-PolicyCase -Label 'matching child and unrelated direct list' -Policy $modulePolicy -Names @('Microsoft.PowerShell.Core') -DirectNames 'Other' -Reason 'module logging'
Test-PolicyCase -Label 'both sources unrelated' -Policy $modulePolicy -Names @('Other') -DirectNames 'Microsoft.PowerShell.Management'
Test-PolicyCase -Label 'unreadable module policy' -Policy $modulePolicy -Mode 'unreadable' -Reason 'could not be checked'
Test-PolicyCase -Label 'unreadable module names' -Policy $modulePolicy -Mode 'denied-names' -Reason 'could not be checked'
Test-PolicyCase -Label 'listed but unopenable ModuleNames' -Policy $modulePolicy -Mode 'listed-but-unopenable' -Reason 'could not be checked'
Test-PolicyCase -Label 'invalid module flag' -Policy $modulePolicy -Flag 'broken' -Reason 'could not be checked'
Test-PolicyCase -Label 'invalid module list' -Policy $modulePolicy -Mode 'direct' -Names 17 -Reason 'could not be checked'
Test-PolicyCase -Label 'invalid module pattern' -Policy $modulePolicy -Names @('[') -Reason 'could not be checked'
return $true
