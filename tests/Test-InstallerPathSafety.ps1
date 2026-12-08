#requires -Version 5
<#
.SYNOPSIS
Check native build/test confinement without compiling or launching native binaries.
.EXAMPLE
pwsh -NoProfile -File tests/Test-InstallerPathSafety.ps1
#>
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. (Join-Path $repo 'installer\ScopedShutdown\PathSafety.ps1')
$tag = [Guid]::NewGuid().ToString('N')
$scratch = Join-Path $repo ('build\native-path-safety\' + $tag)
$outside = Join-Path $repo ('artifacts\native-path-target-' + $tag)
[void](Assert-ScopedShutdownPath -Path $scratch -TrustedRoot $repo)
[void](Assert-ScopedShutdownPath -Path $outside -TrustedRoot $repo)
[void][IO.Directory]::CreateDirectory($scratch)
[void][IO.Directory]::CreateDirectory($outside)
$sentinel = Join-Path $outside 'unchanged.txt'
[IO.File]::WriteAllText($sentinel, 'owned ordinary junction target must remain unchanged', (New-Object Text.UTF8Encoding($false)))
$before = (Get-FileHash -LiteralPath $sentinel -Algorithm SHA256).Hash
$junction = Join-Path $scratch 'redirect'
$checks = 0
function Check([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw ('Test-InstallerPathSafety.ps1: ' + $Message) }
    $script:checks++
}
function Refuses([scriptblock]$Action) {
    $message = ''
    try { & $Action | Out-Null } catch { $message = $_.Exception.Message }
    Check ($message -ceq 'native_output_reparse_refused') 'actual entry point refuses the junction before effects'
}
$bodyPassed = $false
$cleanupProblems = New-Object System.Collections.Generic.List[string]
try {
    # Exercise public parameter binding and the pair check. The private copy has no
    # packaging inputs, so even a broken guard stops before creating any build output.
    $installerScript = Join-Path $repo 'installer\build-installer.ps1'
    $probeDirectory = [IO.Directory]::CreateDirectory((Join-Path $scratch 'installer')).FullName
    $probe = Join-Path $probeDirectory 'build-installer.ps1'
    $missingPolicy = 'Staging path-safety policy is missing: ' + (Join-Path $scratch 'packaging\StagingPathSafety.ps1')
    $pairError = 'WixToolRoot and WixExtensionRoot must be supplied together, or not at all: a private bootstrap installs both.'
    try {
        [IO.File]::Copy($installerScript, $probe)
        $failures = @(foreach ($case in @(
            @{ Name='blank tool, private extensions'; Inputs=@{ WixToolRoot=' '; WixExtensionRoot=$scratch }; Expected=$pairError }
            @{ Name='private tool, blank extensions'; Inputs=@{ WixToolRoot=$scratch; WixExtensionRoot="`t" }; Expected=$pairError }
            @{ Name='both private'; Inputs=@{ WixToolRoot=(Join-Path $scratch 'tools'); WixExtensionRoot=(Join-Path $scratch 'extensions') }; Expected=$missingPolicy }
            @{ Name='both omitted'; Inputs=@{}; Expected=$missingPolicy }
            @{ Name='only blank tool'; Inputs=@{ WixToolRoot=' ' }; Expected=$missingPolicy }
            @{ Name='only blank extensions'; Inputs=@{ WixExtensionRoot="`t" }; Expected=$missingPolicy }
            @{ Name='both blank'; Inputs=@{ WixToolRoot=' '; WixExtensionRoot="`t" }; Expected=$missingPolicy }
        )) {
            $inputs = $case.Inputs
            $observed = ''
            try { & $probe @inputs | Out-Null } catch { $observed = $_.Exception.Message }
            if ($observed -cne $case.Expected) { $case.Name + ' received "' + $observed + '"' }
        })
        Check ($failures.Count -eq 0) ('WIX_ROOT_PAIR_WHITESPACE: ' + ($failures -join ', '))
    } finally {
        try { [IO.File]::Delete($probe) }
        catch { $cleanupProblems.Add("the installer probe could not be removed: $probe ($($_.Exception.Message))") }
        try { [IO.Directory]::Delete($probeDirectory, $false) }
        catch { $cleanupProblems.Add("the installer probe directory could not be removed: $probeDirectory ($($_.Exception.Message))") }
    }
    # Run the installer's own selection statements before it opens the locked WiX tool.
    . (Join-Path $repo 'packaging\WixToolchainPolicy.ps1')
    $installerText = [IO.File]::ReadAllText($installerScript)
    $selection = [regex]::Match($installerText,
        '(?ms)^\$resolvedWixToolRoot = .*?(?=^\$wixTool = Open-DesktopAICompanionLockedWixExecutable\b)')
    if (-not $selection.Success) { throw 'Could not locate the installer WiX root-selection block.' }
    $resolveRoots = [scriptblock]::Create($selection.Value)
    $WixToolRoot = Join-Path $scratch 'private\..\tools'
    $WixExtensionRoot = Join-Path $scratch 'private\..\extensions'
    $resolvedWixToolRoot = $null
    $resolvedWixExtensionRoot = $null
    $savedProfile = $env:USERPROFILE
    $savedCliHome = $env:DOTNET_CLI_HOME
    $rootError = $null
    try {
        $env:USERPROFILE = $null
        $env:DOTNET_CLI_HOME = $null
        try { . $resolveRoots } catch { $rootError = $_.Exception.Message }
        Check ($null -eq $rootError -and
            $resolvedWixToolRoot -ceq (Join-Path $scratch 'tools') -and
            $resolvedWixExtensionRoot -ceq (Join-Path $scratch 'extensions')) "both explicit WiX roots resolve with an empty USERPROFILE. $rootError"

        $env:USERPROFILE = Join-Path $scratch 'profile'
        $env:DOTNET_CLI_HOME = Join-Path $scratch 'cli'
        $WixToolRoot = ' '
        $WixExtensionRoot = "`t"
        $blankRootError = $null
        try { . $resolveRoots } catch { $blankRootError = $_.Exception.Message }
        Check ($null -eq $blankRootError -and $resolvedWixToolRoot -ceq (Join-Path $env:DOTNET_CLI_HOME '.dotnet\tools') -and
            $resolvedWixExtensionRoot -ceq (Join-Path $env:USERPROFILE '.wix\extensions')) "WIX_BLANK_ROOT_DEFAULTS: both blank WiX roots resolve to their global defaults. $blankRootError"
    }
    finally {
        $env:USERPROFILE = $savedProfile
        $env:DOTNET_CLI_HOME = $savedCliHome
    }
    $ordinary = Join-Path $scratch 'not-created'
    Check ((Assert-ScopedShutdownPath -Path $ordinary -TrustedRoot $repo) -ceq $ordinary) 'ordinary output path is accepted'
    foreach ($protected in @('alias.key. ', '.env.hidden')) {
        $message = ''
        try { [void](Assert-ScopedShutdownPath -Path (Join-Path $scratch $protected) -TrustedRoot $repo) }
        catch { $message = $_.Exception.Message }
        Check ($message -ceq 'native_output_protected_scope_refused') 'protected textual aliases are refused without filesystem access'
    }
    & (Join-Path $repo 'installer\build-scoped-shutdown.ps1') -OutputDirectory $ordinary -CheckPathsOnly | Out-Null
    $checks++
    & (Join-Path $repo 'tests\Test-InstallerShutdown.ps1') -OutputDirectory $ordinary -SkipBuild -CheckPathsOnly | Out-Null
    $checks++
    Check (-not [IO.Directory]::Exists($ordinary)) 'path-only positive probes do not create an output directory'
    [void](New-Item -ItemType Junction -Path $junction -Target $outside)
    Refuses { Assert-ScopedShutdownPath -Path (Join-Path $junction 'new-output') -TrustedRoot $repo }
    Refuses { & (Join-Path $repo 'installer\build-scoped-shutdown.ps1') -OutputDirectory $junction -CheckPathsOnly }
    Refuses { & (Join-Path $repo 'tests\Test-InstallerShutdown.ps1') -OutputDirectory $junction -SkipBuild -CheckPathsOnly }
    # The other half (N-audit-1106-261): the same junction used AS the trusted root is accepted, because the root is the
    # caller's boundary and only what lies below it is judged. The walk used to start at the drive root and refused this.
    $linkedRootOutput = Join-Path $junction 'new-output'
    $linkedRootRefusal = ''
    $linkedRootAccepted = $null
    try { $linkedRootAccepted = Assert-ScopedShutdownPath -Path $linkedRootOutput -TrustedRoot $junction }
    catch { $linkedRootRefusal = $_.Exception.Message }
    Check ($linkedRootAccepted -ceq $linkedRootOutput) "a junction used as the trusted root is accepted, and only what lies below it is judged ($linkedRootRefusal)"
    Check ((Get-FileHash -LiteralPath $sentinel -Algorithm SHA256).Hash -ceq $before) 'ordinary outside target bytes remain unchanged'
    Check (-not [IO.File]::Exists((Join-Path $outside 'ScopedShutdown.dll')) -and
        -not [IO.Directory]::Exists((Join-Path $outside 'new-output'))) 'no compiler output or descendant directory reaches the outside target'
    $bodyPassed = $true
}
finally {
    # CLEANUP NEVER REPLACES THE FAILURE IN FLIGHT (N-audit-1106-365). This was four bare statements, and a throw from
    # a finally replaces the exception already propagating: exactly when the guard under test had failed and let
    # something into the outside target, the non-recursive delete of that target threw "not empty" and surfaced
    # instead of the check that named the escape, and the target stayed behind unreported. Each step is now caught.
    # A target that is not exactly as this run made it (sentinel changed or gone, or anything beside it) is KEPT,
    # since what reached it is the evidence, and its path is said. Problems only throw when the checks themselves
    # passed, because then they are the only failure there is.
    # Remove only this retained fixture's link itself, never its target tree.
    try { if ([IO.Directory]::Exists($junction)) { [IO.Directory]::Delete($junction, $false) } }
    catch { $cleanupProblems.Add("the junction could not be removed: $junction ($($_.Exception.Message))") }
    $sentinelIntact = $false
    try { $sentinelIntact = ((Get-FileHash -LiteralPath $sentinel -Algorithm SHA256).Hash -ceq $before) } catch { $sentinelIntact = $false }
    if (-not $sentinelIntact) {
        $cleanupProblems.Add("Owned target changed during path verification; it is kept for inspection: $outside")
    }
    else {
        try {
            [IO.File]::Delete($sentinel)
            [IO.Directory]::Delete($outside, $false)
        }
        catch { $cleanupProblems.Add("the outside target holds more than its sentinel and is kept for inspection: $outside ($($_.Exception.Message))") }
    }
    if ($cleanupProblems.Count -gt 0) {
        if ($bodyPassed) { throw ('Test-InstallerPathSafety.ps1: ' + ($cleanupProblems -join '; ')) }
        foreach ($problem in $cleanupProblems) { Write-Warning ('Test-InstallerPathSafety.ps1: ' + $problem) -WarningAction Continue }
    }
}
$report = [ordered]@{ Result='PASS'; Checks=$checks; CompilerInvoked=$false; NativeBinaryLaunched=$false; OutsideTargetUnchanged=$true }
[IO.File]::WriteAllText((Join-Path $scratch 'result.json'), ($report | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))
$report | ConvertTo-Json -Compress
Write-Output ('Evidence=' + $scratch)
