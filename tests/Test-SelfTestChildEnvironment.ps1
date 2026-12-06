#requires -Version 5.1
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SelfTestChildEnvironment.ps1')
$checks = [ordered]@{}
$skippedAliases = [Collections.Generic.List[string]]::new()
function Write-AliasSkip([string]$Name, [string]$Reason) {
    $skippedAliases.Add($Name)
    Write-Output ("SKIP: {0}: {1}" -f $Name, $Reason)
}
function Get-ChildEnvironmentShortAlias($Folder, [string]$LongPath) {
    $short = $Folder.ShortPath
    if ($short -and [IO.Path]::IsPathRooted($short) -and $short -ine $LongPath -and [IO.Directory]::Exists($short)) { return $short }
}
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
$aliasLinks = [Collections.Generic.List[string]]::new()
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

    # Discover the real known folder as a string only. All filesystem comparisons use the fake
    # installed default; leave the production computation of executable-relative defaults intact.
    $installedDefault = [IO.Path]::Combine($knownLocal, 'DesktopAICompanion')
    $discoverRoots = (Get-Command Get-SelfTestDefaultDataRoots).ScriptBlock
    function Get-SelfTestDefaultDataRoots([string[]]$ExecutablePath) {
        foreach ($default in @(& $discoverRoots $ExecutablePath)) {
            if ($default -ieq $installedDefault) { $installed } else { $default }
        }
    }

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

    # Project the template's executable paths and preflight onto a fictitious source tree and staged loader.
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
    $pathAssignments = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and
        $n.Left.Extent.Text -in '$hostExe', '$loaderExe' }, $true))
    $repoRoot = Join-Path $fixture 'source'
    $loaderRoot = Join-Path $fixture 'staged-loader'
    $Configuration = 'Release'
    $expectedHost = Join-Path $repoRoot 'build\DesktopAICompanionPortable\bin\Release\x64\DesktopAICompanion.exe'
    $expectedLoader = Join-Path $loaderRoot 'DesktopAICompanion.exe'
    $hostExe = $null
    $loaderExe = $null
    $early = $early -and $pathAssignments.Count -eq 2
    foreach ($assignment in $pathAssignments) {
        $early = $early -and $assignment.Parent -eq $ast.EndBlock -and
            $assignment.Extent.EndOffset -lt $preflight[0].Extent.StartOffset -and
            $assignment.Right -is [Management.Automation.Language.PipelineAst] -and
            $assignment.Right.PipelineElements.Count -eq 1 -and
            $assignment.Right.PipelineElements[0] -is [Management.Automation.Language.CommandAst] -and
            $assignment.Right.PipelineElements[0].GetCommandName() -ceq 'Join-Path'
        if ($early) { . ([scriptblock]::Create($assignment.Extent.Text)) }
    }
    $early = $early -and $hostExe -ceq $expectedHost -and $loaderExe -ceq $expectedLoader
    foreach ($candidateHost in @($expectedHost, $expectedLoader)) {
        $expectedDefault = Join-Path (Split-Path -Parent $candidateHost) 'data'
        $env:DESKTOP_AI_COMPANION_DATA_ROOT = Join-Path $expectedDefault 'nested'
        $refused = $false
        if ($early) {
            try { & ([scriptblock]::Create($preflight[0].Extent.Text)) }
            catch { $refused = $_.Exception.Message.Contains('DESKTOP_AI_COMPANION_DATA_ROOT') -and $_.Exception.Message.Contains($expectedDefault) }
        }
        Check-ChildEnvironment 'Template validates built and staged host before children' $refused
    }

    # All defaults and link targets belong to this fixture. The permitted sibling reached through
    # the same junction checks that path resolution accepts legitimate private caller roots.
    function Check-PhysicalRoot([string]$Label, [string]$Candidate, [string]$Default, [bool]$MayUse) {
        # Enter's real selection and restoration run; only protected-root discovery is substituted.
        function Get-SelfTestDefaultDataRoots([string[]]$ExecutablePath) { $Default }
        $previous = $env:DESKTOP_AI_COMPANION_DATA_ROOT
        $env:DESKTOP_AI_COMPANION_DATA_ROOT = $Candidate
        $state = $null
        $reason = ''
        try { $state = Enter-SelfTestChildEnvironment -MarkerDirectory $marker -ExecutablePath $hostPath }
        catch { $reason = $_.Exception.Message }
        try {
            $correct = if ($MayUse) {
                $null -ne $state -and $null -eq $state.OwnedData -and $env:DESKTOP_AI_COMPANION_DATA_ROOT -ceq $Candidate
            } else {
                $null -eq $state -and $reason.Contains("DESKTOP_AI_COMPANION_DATA_ROOT '$Candidate'") -and
                    $reason.Contains("is equal to or inside the product data directory '$Default'")
            }
            Check-ChildEnvironment $Label $correct
        } finally {
            Exit-SelfTestChildEnvironment -State $state
            if ($null -eq $previous) { Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_DATA_ROOT -ErrorAction SilentlyContinue }
            else { $env:DESKTOP_AI_COMPANION_DATA_ROOT = $previous }
        }
    }

    $identities = Join-Path $fixture 'local-identities'
    $physical = Join-Path $identities 'Long protected-data directory'
    [void][IO.Directory]::CreateDirectory($physical)
    $alias = Join-Path $identities 'alias'
    [void](New-Item -ItemType Junction -Path $alias -Target $physical)
    $aliasLinks.Add($alias)
    Check-PhysicalRoot 'Local junction into product data' $alias $physical $false
    Check-PhysicalRoot 'Local junction into product data' ('\\?\' + $alias + '\future') $physical $false
    Check-PhysicalRoot 'Local junction into product data' (Join-Path $alias 'not-yet\deeper') $physical $false
    $futureDefault = Join-Path $alias 'not-yet\data'
    Check-PhysicalRoot 'Missing protected tail through a junction' (Join-Path $physical 'not-yet\data\new') $futureDefault $false
    Check-PhysicalRoot 'Unrelated tail through the same junction' (Join-Path $physical 'not-yet\data-backup') $futureDefault $true

    $trailingLabel = 'Trailing separators preserve missing local directories'
    Check-PhysicalRoot $trailingLabel ((Join-Path $identities 'new-private\child') + '\') $physical $true
    Check-PhysicalRoot $trailingLabel ((Join-Path $alias 'missing\leaf') + '\') $physical $false
    Check-PhysicalRoot $trailingLabel ((Join-Path $physical 'not-yet\data\leaf') + '\') ($futureDefault + '\') $false
    Check-PhysicalRoot $trailingLabel ('\\?\' + (Join-Path $alias 'unrelated\child') + '\') $futureDefault $true

    # A marker under the linked default needs an actionable marker refusal even with no caller override.
    & {
        function Get-SelfTestDefaultDataRoots([string[]]$ExecutablePath) { $physical }
        $previous = $env:DESKTOP_AI_COMPANION_DATA_ROOT
        Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_DATA_ROOT -ErrorAction SilentlyContinue
        $markerAlias = Join-Path $alias 'markers'
        $state = $null
        $reason = ''
        try { $state = Enter-SelfTestChildEnvironment -MarkerDirectory $markerAlias -ExecutablePath $hostPath }
        catch { $reason = $_.Exception.Message }
        finally {
            Exit-SelfTestChildEnvironment -State $state
            if ($null -ne $previous) { $env:DESKTOP_AI_COMPANION_DATA_ROOT = $previous }
        }
        Check-ChildEnvironment 'Protected marker alias names the marker' ($null -eq $state -and
            $reason.Contains("Marker directory '$markerAlias' would place private child data inside the product data directory '$physical'") -and
            $reason.Contains('Choose another marker directory.') -and
            -not $reason.Contains('DESKTOP_AI_COMPANION_DATA_ROOT') -and [IO.Directory]::GetFileSystemEntries($physical).Count -eq 0)
    }

    $danglingTarget = Join-Path $identities 'disappearing'
    $dangling = Join-Path $identities 'dangling'
    [void][IO.Directory]::CreateDirectory($danglingTarget)
    [void](New-Item -ItemType Junction -Path $dangling -Target $danglingTarget)
    $aliasLinks.Add($dangling)
    [IO.Directory]::Delete($danglingTarget)
    $reason = ''
    try { [void](Test-SelfTestDataRoot (Join-Path $dangling 'future') @($physical)) } catch { $reason = $_.Exception.Message }
    Check-ChildEnvironment 'Unresolved local directory refuses' ($reason.Contains('could not be checked') -and $reason.Contains($dangling))

    $fso = $null
    try {
        $fso = New-Object -ComObject Scripting.FileSystemObject
        $short = Get-ChildEnvironmentShortAlias ($fso.GetFolder($physical)) $physical
        if ($short) {
            Check-PhysicalRoot 'Observed 8.3 directory alias' (Join-Path $short 'future') $physical $false
        } else { Write-AliasSkip '8.3 directory alias' 'the fixture volume supplied no distinct short name.' }
    } catch [System.Runtime.InteropServices.COMException] {
        Write-AliasSkip '8.3 directory alias' ('short-name lookup is unavailable. ' + $_.Exception.GetBaseException().Message)
    } finally { if ($null -ne $fso) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($fso) } }

    $symbolic = Join-Path $identities 'symbolic'
    try {
        [void](New-Item -ItemType SymbolicLink -Path $symbolic -Target $physical -ErrorAction Stop)
        $aliasLinks.Add($symbolic)
    } catch {
        $reason = $_.Exception.GetBaseException().Message
        if ($_.FullyQualifiedErrorId -notmatch 'Privilege|Elevation|Unauthorized|Permission' -and
            ($_.Exception.GetBaseException().HResult -band 0xffff) -notin 5, 50, 1314) { throw }
        Write-AliasSkip 'directory symbolic link' $reason
    }
    if ($aliasLinks.Contains($symbolic)) {
        Check-PhysicalRoot 'Observed directory symbolic link' (Join-Path $symbolic 'future') $physical $false
    }

    # Drive substitutions are shared with the logon session. Reuse an existing mapping if it covers the fixture.
    $substitutionTested = $false
    foreach ($mapping in @(& (Join-Path $env:SystemRoot 'System32\subst.exe'))) {
        if ($mapping -notmatch '^([A-Za-z]:)\\: => (.+)$') { continue }
        $drive = $Matches[1]
        $backing = $Matches[2].TrimEnd('\')
        if ($physical.StartsWith($drive + '\', [StringComparison]::OrdinalIgnoreCase)) {
            $other = $backing + $physical.Substring(2)
        } elseif ($physical.StartsWith($backing + '\', [StringComparison]::OrdinalIgnoreCase)) {
            $other = $drive + $physical.Substring($backing.Length)
        } else { continue }
        Check-PhysicalRoot 'Observed substituted drive' (Join-Path $other 'future') $physical $false
        $substitutionTested = $true
    }
    if ($LASTEXITCODE -ne 0) { throw 'Could not query existing local drive substitutions.' }
    if (-not $substitutionTested) { Write-AliasSkip 'substituted drive' 'no existing mapping covers this private fixture.' }

    # A caller can place its markers beneath a default root. Do not create the fallback there.
    $unsafeMarker = Join-Path $portable 'markers'
    [void][IO.Directory]::CreateDirectory($unsafeMarker)
    Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_DATA_ROOT -ErrorAction SilentlyContinue
    Push-Location -LiteralPath $fixture
    try {
        # Both spellings produce an absolute fallback. The refusal names the marker the caller supplied.
        foreach ($markerInput in @($unsafeMarker, 'host\data\markers')) {
            $unsafeState = $null
            $refused = $false
            try { $unsafeState = Enter-SelfTestChildEnvironment -MarkerDirectory $markerInput -ExecutablePath $hostPath }
            catch { $refused = $_.Exception.Message.Contains("Marker directory '$markerInput' would place private child data inside the product data directory '$portable'") -and
                $_.Exception.Message.Contains('Choose another marker directory.') -and
                -not $_.Exception.Message.Contains('DESKTOP_AI_COMPANION_DATA_ROOT') }
            finally { Exit-SelfTestChildEnvironment -State $unsafeState }
            Check-ChildEnvironment 'Fallback outside product defaults' ($refused -and [IO.Directory]::GetDirectories($portable).Count -eq 1)
        }
    } finally { Pop-Location }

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
    foreach ($link in $aliasLinks) { [IO.Directory]::Delete($link) }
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
$skipSummary = if ($skippedAliases.Count) { $skippedAliases -join ',' } else { 'none' }
$ranAliases = @(foreach ($name in '8.3 directory alias', 'directory symbolic link', 'substituted drive') {
    if ($checks.Contains('Observed ' + $name)) { $name }
})
$ranSummary = if ($ranAliases.Count) { $ranAliases -join ',' } else { 'none' }
$unconditional = @($checks.Keys | Where-Object { $_ -cnotlike 'Observed *' }).Count
Write-Output ("SelfTestChildEnvironmentChecks={0}; UnconditionalChecks={1}; RanAliases={2}; SkippedAliases={3}" -f $checks.Count, $unconditional, $ranSummary, $skipSummary)
$global:LASTEXITCODE = 0
