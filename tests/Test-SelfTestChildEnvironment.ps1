#requires -Version 5.1
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SelfTestChildEnvironment.ps1')
$checks = [ordered]@{}
function Check-ChildEnvironment([string]$Name, [bool]$Condition) {
    if (-not $checks.Contains($Name)) { $checks[$Name] = $true }
    if (-not $Condition) { $checks[$Name] = $false }
}

$tempParent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$fixture = Join-Path $tempParent ('child-env-' + [guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $fixture)
$previousLocal = $env:LOCALAPPDATA
$previousData = $env:DESKTOP_AI_COMPANION_DATA_ROOT
$previousInput = $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT
$streams = @()
$readonly = $null
$junction = $null
$outsideFile = $null
try {
    $env:LOCALAPPDATA = Join-Path $fixture 'local'
    $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT = '1'
    $hostPath = Join-Path $fixture 'host\fake.exe'
    $marker = Join-Path $fixture 'markers'
    [void][IO.Directory]::CreateDirectory($marker)
    $installed = Join-Path $env:LOCALAPPDATA 'DesktopAICompanion'
    $portable = Join-Path (Split-Path -Parent $hostPath) 'data'
    $knownLocal = [Environment]::GetFolderPath('LocalApplicationData', 'DoNotVerify')
    # Compare strings only. No test looks up a user's real files or exports the real product root.
    $defaults = @(Get-SelfTestDefaultDataRoots $hostPath)
    Check-ChildEnvironment 'Installed known folder' ($defaults -contains [IO.Path]::Combine($knownLocal, 'DesktopAICompanion'))

    foreach ($row in @(
        @{ Name='Installed default'; Path=$installed; Private=$false }
        @{ Name='Installed default'; Path=(Join-Path $installed 'sub'); Private=$false }
        @{ Name='Portable default'; Path=$portable; Private=$false }
        @{ Name='Portable default'; Path=(Join-Path $portable 'sub'); Private=$false }
        @{ Name='Normalized default'; Path=($portable.ToUpperInvariant().Replace('\','/') + '/old/../sub/'); Private=$false }
        @{ Name='Normalized default'; Path=('\\?\' + $portable + '\sub'); Private=$false }
        @{ Name='Normalized default'; Path=($portable + '. \sub'); Private=$false }
        @{ Name='Unrelated caller root'; Path=($portable + '-archive'); Private=$true }
        @{ Name='Unrelated caller root'; Path=($installed + '-testing'); Private=$true }
        @{ Name='Unrelated caller root'; Path=(Split-Path -Parent $portable); Private=$true }
    )) {
        $env:DESKTOP_AI_COMPANION_DATA_ROOT = $row.Path
        $before = @([IO.Directory]::GetDirectories($fixture))
        $state = $null
        $refusal = ''
        try {
            $state = Enter-SelfTestChildEnvironment -MarkerDirectory $marker -ExecutablePath $hostPath
            if ($row.Private) {
                Check-ChildEnvironment $row.Name ($null -eq $state.OwnedData -and $env:DESKTOP_AI_COMPANION_DATA_ROOT -ceq $row.Path)
            }
        } catch { $refusal = $_.Exception.Message }
        finally { Exit-SelfTestChildEnvironment -State $state }
        $expectedDefault = if ($row.Name -eq 'Installed default') { $installed } else { $portable }
        $named = $refusal.Contains('DESKTOP_AI_COMPANION_DATA_ROOT') -and $refusal.Contains($expectedDefault) -and $refusal.Contains($row.Path)
        if ($row.Private) { Check-ChildEnvironment $row.Name (-not $refusal) }
        else { Check-ChildEnvironment $row.Name ($named -and $null -eq $state) }
        Check-ChildEnvironment $row.Name ($env:DESKTOP_AI_COMPANION_DATA_ROOT -ceq $row.Path -and
            $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ceq '1' -and
            -not (Compare-Object $before @([IO.Directory]::GetDirectories($fixture))))
    }

    # Execute only the template's top-level preflight call, with two fictitious executables.
    $template = Join-Path (Split-Path -Parent $PSScriptRoot) 'packaging\Test-ModuleTemplate.ps1'
    $parseErrors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile($template, [ref]$null, [ref]$parseErrors)
    $preflight = @($ast.EndBlock.Statements | Where-Object {
        $_ -is [Management.Automation.Language.PipelineAst] -and
        $_.PipelineElements[0].GetCommandName() -eq 'Assert-SelfTestInheritedDataRoot'
    })
    $launches = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] -and
        $n.GetCommandName() -in 'Start-Process','git','dotnet','Add-Type','Invoke-TemplateCleanupSelfTest' }, $true))
    $early = -not $parseErrors -and $preflight.Count -eq 1 -and $launches.Count -gt 0 -and
        $preflight[0].Extent.EndOffset -lt $launches[0].Extent.StartOffset
    $hostExe = Join-Path $fixture 'built-host\fake.exe'
    $loaderExe = Join-Path $fixture 'staged-host\fake.exe'
    foreach ($candidateHost in @($hostExe, $loaderExe)) {
        $expectedDefault = Join-Path (Split-Path -Parent $candidateHost) 'data'
        $env:DESKTOP_AI_COMPANION_DATA_ROOT = Join-Path $expectedDefault 'nested'
        $refused = $false
        if ($early) {
            try { & ([scriptblock]::Create($preflight[0].Extent.Text)) }
            catch { $refused = $_.Exception.Message.Contains('DESKTOP_AI_COMPANION_DATA_ROOT') -and $_.Exception.Message.Contains($expectedDefault) }
        }
        Check-ChildEnvironment 'Template validates built and staged host before children' $refused
    }

    # A caller can place its markers beneath a default root. Do not create the fallback there.
    $unsafeMarker = Join-Path $portable 'markers'
    [void][IO.Directory]::CreateDirectory($unsafeMarker)
    Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_DATA_ROOT -ErrorAction SilentlyContinue
    $unsafeState = $null
    $refused = $false
    try { $unsafeState = Enter-SelfTestChildEnvironment -MarkerDirectory $unsafeMarker -ExecutablePath $hostPath }
    catch { $refused = $_.Exception.Message.Contains('DESKTOP_AI_COMPANION_DATA_ROOT') -and $_.Exception.Message.Contains($portable) }
    finally { Exit-SelfTestChildEnvironment -State $unsafeState }
    Check-ChildEnvironment 'Fallback outside product defaults' ($refused -and [IO.Directory]::GetDirectories($portable).Count -eq 1)

    Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_DATA_ROOT -ErrorAction SilentlyContinue
    $state = Enter-SelfTestChildEnvironment -MarkerDirectory $marker -ExecutablePath $hostPath
    $data = $state.OwnedData
    if (-not $data -or [IO.Path]::GetDirectoryName($data) -ine $fixture) { throw 'Expected an owned fallback in this fixture.' }
    $decoy = Join-Path $fixture 'dp-expired-control'
    [void][IO.Directory]::CreateDirectory($decoy)
    $expired = [datetime]::UtcNow.AddHours(-2)
    [IO.Directory]::SetLastWriteTimeUtc($data, $expired)
    [IO.Directory]::SetLastWriteTimeUtc($decoy, $expired)
    $aged = @([IO.Directory]::GetDirectories($fixture, 'dp-*') | Where-Object {
        [IO.Directory]::GetLastWriteTimeUtc($_) -lt [datetime]::UtcNow.AddHours(-1)
    })
    Check-ChildEnvironment 'Active data survives dp sweep selection' ($aged -contains $decoy -and $aged -notcontains $data)

    $freeSiblings = @{}
    $held = @(foreach ($name in 'first', 'second') {
        $folder = [IO.Directory]::CreateDirectory((Join-Path $data $name))
        foreach ($leaf in 'first.txt', 'second.txt') { [IO.File]::WriteAllText((Join-Path $folder.FullName $leaf), $name) }
        # Hold the first file in this directory's actual traversal order.
        $files = $folder.GetFiles()
        $file = $files[0].FullName
        $freeSiblings[$file] = $files[1].FullName
        $streams += [IO.File]::Open($file, 'Open', 'Read', 'None')
        $file
    })
    $readonly = Join-Path $data 'readonly.txt'
    [IO.File]::WriteAllText($readonly, 'owned')
    [IO.File]::SetAttributes($readonly, [IO.FileAttributes]::ReadOnly)
    $outside = Join-Path $fixture 'caller-retained'
    [void][IO.Directory]::CreateDirectory($outside)
    $junctionWitness = Join-Path $outside 'junction-target.txt'
    [IO.File]::WriteAllText($junctionWitness, 'private test target')
    $outsideFile = Join-Path $outside 'sentinel.txt'
    [IO.File]::WriteAllText($outsideFile, 'caller sentinel')
    $hardlink = Join-Path $data 'hardlink.txt'
    [void](New-Item -ItemType HardLink -Path $hardlink -Target $outsideFile)
    [IO.File]::SetAttributes($outsideFile, [IO.FileAttributes]::ReadOnly)
    $junction = Join-Path $data 'junction'
    [void](New-Item -ItemType Junction -Path $junction -Target $outside)
    $warnings = @(Exit-SelfTestChildEnvironment -State $state 3>&1 | ForEach-Object { $_.ToString() })
    foreach ($file in $held) {
        $prefix = 'Could not remove private child data at ' + $file + '. '
        $reported = @($warnings | Where-Object { $_.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) })
        Check-ChildEnvironment 'Cleanup reports each held file and removes siblings' (
            $reported.Count -eq 1 -and [IO.File]::Exists($file) -and -not [IO.File]::Exists($freeSiblings[$file]))
    }
    Check-ChildEnvironment 'Cleanup restores caller' ($null -eq $env:DESKTOP_AI_COMPANION_DATA_ROOT -and $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ceq '1')
    Check-ChildEnvironment 'Cleanup removes private read-only file' (-not [IO.File]::Exists($readonly))
    Check-ChildEnvironment 'Cleanup leaves junction target unchanged' (
        -not [IO.Directory]::Exists($junction) -and [IO.File]::Exists($junctionWitness) -and
        [IO.File]::ReadAllText($junctionWitness) -ceq 'private test target')
    Check-ChildEnvironment 'Cleanup keeps hard-link attributes' ([IO.File]::Exists($outsideFile) -and
        [IO.File]::ReadAllText($outsideFile) -ceq 'caller sentinel' -and
        ([IO.File]::GetAttributes($outsideFile) -band [IO.FileAttributes]::ReadOnly) -ne 0)
}
finally {
    foreach ($stream in $streams) { $stream.Dispose() }
    if ($junction -and [IO.Directory]::Exists($junction)) { [IO.Directory]::Delete($junction) }
    if ($outsideFile -and [IO.File]::Exists($outsideFile)) { [IO.File]::SetAttributes($outsideFile, [IO.FileAttributes]::Normal) }
    if ($null -eq $previousLocal) { Remove-Item -LiteralPath Env:\LOCALAPPDATA -ErrorAction SilentlyContinue }
    else { $env:LOCALAPPDATA = $previousLocal }
    if ($null -eq $previousData) { Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_DATA_ROOT -ErrorAction SilentlyContinue }
    else { $env:DESKTOP_AI_COMPANION_DATA_ROOT = $previousData }
    if ($null -eq $previousInput) { Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ErrorAction SilentlyContinue }
    else { $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT = $previousInput }
    if ([IO.Path]::GetDirectoryName($fixture) -ine $tempParent.TrimEnd('\','/')) { throw 'Cleanup escaped the private fixture parent.' }
    if ($readonly -and [IO.File]::Exists($readonly)) { [IO.File]::SetAttributes($readonly, [IO.FileAttributes]::Normal) }
    [IO.Directory]::Delete($fixture, $true)
}

foreach ($name in $checks.Keys) {
    if (-not $checks[$name]) { Write-Output ("FAIL: " + $name) }
}
if ($checks.Values -contains $false) { exit 1 }
Write-Output ("SelfTestChildEnvironmentChecks=" + $checks.Count)
$global:LASTEXITCODE = 0
