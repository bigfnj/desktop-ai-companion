#requires -Version 5
<#
.SYNOPSIS
    release.yml's publish step keeps the release notes' Signed/Unsigned line true to the assets a rerun uploads.

.DESCRIPTION
    codexA F-A10. The notes were written only when the release was created, while every run replaced the assets
    (--clobber), so a rerun of a tag after the signing secret was added or removed left "Unsigned" over signed assets or
    "Signed" over unsigned ones. This runs the ACTUAL "Publish the GitHub release" run block from release.yml, its
    ${{ }} expressions replaced by fixed values, in this process against an in-memory `gh` double: nothing reaches
    GitHub. It holds a release that exists or not, its notes and which signing its assets carry; an upload can be made to
    fail before it changes any asset. Cases: a new release; reruns in both signing directions with a maintainer's
    paragraph that must survive; notes that lost the generated line; a failed upload, after which the notes must still
    describe the assets the release kept; and a rerun with nothing to change, which must not edit. Scratch (the dist
    folder the block lists) lives under TEMP and is removed at the end.
#>
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repoRoot = Split-Path -Parent $PSScriptRoot
$workflow = [IO.File]::ReadAllText((Join-Path $repoRoot '.github\workflows\release.yml'))
$step = [regex]::Match($workflow, '(?ms)^      - name: Publish the GitHub release\r?\n.*?        run: \|\r?\n(?<body>(?:          [^\r\n]*\r?\n|\r?\n)+)')
if (-not $step.Success) { throw 'RELEASE_NOTES_STEP_FOUND: the publish step''s run block was not found in release.yml.' }
$tag = 'v9.9.9'
$block = $step.Groups['body'].Value.Replace('${{ needs.release.outputs.tag }}', $tag).
    Replace('${{ needs.release.outputs.portable }}', 'DesktopAICompanion-v9.9.9-x64.zip').
    Replace('${{ needs.release.outputs.installer }}', 'DesktopAICompanion-v9.9.9-x64.msi')
if ($block.Contains('${{')) { throw 'RELEASE_NOTES_STEP_EXPRESSIONS: the publish block uses an expression this check does not supply.' }
$tokens = $null; $errors = $null
$null = [Management.Automation.Language.Parser]::ParseInput($block, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw ('RELEASE_NOTES_STEP_PARSES: ' + $errors[0].Message) }

$line = { param($word) "$word x64 host binaries and MSI for $tag. The module-author NuGet packages are unsigned. Verify downloads against SHA256SUMS.txt." }
$operator = 'Known issue: the tray icon is blurry at 125% scale.'
# The double's state, read and written by the gh function below.
$script:ghExists = $false; $script:ghBody = ''; $script:ghAssets = ''; $script:ghUploadFails = $false; $script:ghNewAssets = ''
$script:ghCalls = New-Object Collections.Generic.List[string]
$script:ghDraft = $false
$script:ghRemoteNames = @()
$script:ghWrongName = $false
$script:ghListFails = $false
function gh {
    $a = @($args | ForEach-Object { [string]$_ })
    $global:LASTEXITCODE = 0
    if ($a.Count -gt 0 -and $a[0] -ceq 'api') {
        if (($a -join ' ') -ceq ("api repos/$env:GITHUB_REPOSITORY/commits/tags%2Fv9.9.9 --jq .sha")) {
            $script:ghTagQueries++
            if ($script:ghMoveAtLookup -eq $script:ghTagQueries) { return ('b' * 40) }
            return ('a' * 40)
        }
        if (($a -join ' ') -cne ('api --paginate repos/' + $env:GITHUB_REPOSITORY + '/releases?per_page=100 --jq .[] | [.tag_name, .draft] | @tsv')) {
            throw ('RELEASE_NOTES_DOUBLE: unexpected releases-list query: ' + ($a -join ' '))
        }
        $script:ghCalls.Add('list')
        if ($script:ghListFails) { $global:LASTEXITCODE = 13; return }
        if ($script:ghExists) { Write-Output ("$tag`t" + $script:ghDraft.ToString().ToLowerInvariant()) }
        return
    }
    if ($a.Count -lt 2 -or $a[0] -cne 'release') { throw 'RELEASE_NOTES_DOUBLE: unexpected gh command: ' + ($a -join ' ') }
    if ($a -contains '--draft=false') { $script:ghCalls.Add('publish') } else { $script:ghCalls.Add($a[1]) }
    switch -CaseSensitive ($a[1]) {
        'view' {
            if (-not $script:ghExists) { $global:LASTEXITCODE = 1; return }
            $field = $a[[array]::IndexOf($a, '--json') + 1]
            if ($field -ceq 'assets' -and $a[-1] -ceq '.assets[].name') { return $script:ghRemoteNames }
            if ($field -ceq 'body' -and $a[-1] -ceq '.body') { return $script:ghBody }
            throw 'RELEASE_NOTES_DOUBLE: unexpected release view fields.'
            return
        }
        'create' {
            if ($script:ghExists) { $global:LASTEXITCODE = 1; return }
            $script:ghDraft = $a -ccontains '--draft'
            $script:ghBody = $a[[array]::IndexOf($a, '--notes') + 1]; $script:ghExists = $true; return
        }
        'edit' {
            if (-not $script:ghExists) { $global:LASTEXITCODE = 1; return }
            if ($a -ccontains '--draft=false') { $script:ghDraft = $false; return }
            $script:ghBody = $a[[array]::IndexOf($a, '--notes') + 1]; return
        }
        'upload' {
            if (-not $script:ghExists -or $script:ghUploadFails) { $global:LASTEXITCODE = 17; return }
            $firstPath = [array]::IndexOf($a, '--clobber') + 1
            $script:ghRemoteNames = @($a[$firstPath..($a.Count - 1)] | ForEach-Object { [IO.Path]::GetFileName($_) })
            if ($script:ghWrongName) {
                $script:ghRemoteNames = @($script:ghRemoteNames -creplace '^DesktopAICompanion\.ModuleKit\.', 'Unexpected.')
            }
            $script:ghAssets = $script:ghNewAssets; return
        }
        default { throw 'RELEASE_NOTES_DOUBLE: unexpected gh release action: ' + $a[1] }
    }
}

$parent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$scratch = Join-Path $parent ('dac-release-notes-' + [guid]::NewGuid().ToString('N'))
$savedThumbprint = [Environment]::GetEnvironmentVariable('SIGNING_THUMBPRINT', 'Process')
$savedBuildCommit = [Environment]::GetEnvironmentVariable('BUILD_COMMIT', 'Process')
$savedRepository = [Environment]::GetEnvironmentVariable('GITHUB_REPOSITORY', 'Process')
$checks = 0
function Invoke-PublishCase([bool]$Exists, [string]$Body, [string]$OldSigning, [string]$NewSigning, [bool]$UploadFails,
                            [switch]$Resume, [switch]$WrongRemoteName, [switch]$ListFails, [int]$MoveAtLookup = 0) {
    if (-not $Resume) {
        $script:ghExists = $Exists; $script:ghDraft = $false; $script:ghBody = $Body
        $script:ghAssets = $(if ($Exists) { $OldSigning } else { '' })
        $script:ghRemoteNames = @()
        if ($Exists) {
            $script:ghRemoteNames = @('DesktopAICompanion-v9.9.9-x64.zip', 'DesktopAICompanion-v9.9.9-x64.msi', 'SHA256SUMS.txt',
                'DesktopAICompanion.Contracts.9.9.9.nupkg', 'DesktopAICompanion.ModuleKit.9.9.9.nupkg')
        }
    }
    $script:ghTagQueries = 0; $script:ghMoveAtLookup = $MoveAtLookup
    $script:ghWrongName = $WrongRemoteName; $script:ghListFails = $ListFails
    $script:ghNewAssets = $NewSigning; $script:ghUploadFails = $UploadFails; $script:ghCalls.Clear()
    [Environment]::SetEnvironmentVariable('SIGNING_THUMBPRINT', $(if ($NewSigning -ceq 'Signed') { 'ABCDEF0123456789ABCDEF0123456789ABCDEF01' } else { $null }), 'Process')
    $failure = ''
    try { $null = & ([scriptblock]::Create($block)) 6>$null } catch { $failure = $_.Exception.Message }
    return [pscustomobject]@{ Body = $script:ghBody; Assets = $script:ghAssets; Calls = @($script:ghCalls); Failure = $failure
                             Exists = $script:ghExists; Draft = $script:ghDraft; Names = @($script:ghRemoteNames) }
}
try {
    [void][IO.Directory]::CreateDirectory((Join-Path $scratch 'dist\nuget'))
    [IO.File]::WriteAllText((Join-Path $scratch 'dist\nuget\DesktopAICompanion.Contracts.9.9.9.nupkg'), 'synthetic')
    [IO.File]::WriteAllText((Join-Path $scratch 'dist\nuget\DesktopAICompanion.ModuleKit.9.9.9.nupkg'), 'synthetic')
    $env:BUILD_COMMIT = 'a' * 40
    [Environment]::SetEnvironmentVariable('GITHUB_REPOSITORY', 'example/desktop-ai-companion', 'Process')
    Push-Location -LiteralPath $scratch
    try {
        $new = Invoke-PublishCase $false '' '' 'Unsigned' $false
        if ($new.Failure -or $new.Body -cne (& $line 'Unsigned') -or $new.Assets -cne 'Unsigned') {
            throw ('RELEASE_NOTES_CREATE: a new release was not created with its signing line: ' + $new.Body + ' / ' + $new.Failure)
        }
        $checks++
        $toSigned = Invoke-PublishCase $true ((& $line 'Unsigned') + "`n`n" + $operator) 'Unsigned' 'Signed' $false
        $toUnsigned = Invoke-PublishCase $true ((& $line 'Signed') + "`n`n" + $operator) 'Signed' 'Unsigned' $false
        $lost = Invoke-PublishCase $true $operator 'Unsigned' 'Signed' $false
        $stale = @()
        if ($toSigned.Failure -or $toSigned.Body -cne ((& $line 'Signed') + "`n`n" + $operator)) { $stale += 'unsigned to signed: ' + $toSigned.Body }
        if ($toUnsigned.Failure -or $toUnsigned.Body -cne ((& $line 'Unsigned') + "`n`n" + $operator)) { $stale += 'signed to unsigned: ' + $toUnsigned.Body }
        if ($lost.Failure -or $lost.Body -cne ((& $line 'Signed') + "`n`n" + $operator)) { $stale += 'notes without the line: ' + $lost.Body }
        if ($stale.Count -ne 0) {
            throw ('RELEASE_NOTES_RERUN_REFRESHED: a rerun replaced the assets and left notes describing other ones, or lost the maintainer''s paragraph: ' +
                   ($stale -join ' | '))
        }
        $checks++
        # THE MANAGED LINE IS THE FIRST LINE, AND ONLY IT (Codex A's review of b08e90d6). A fenced example quoting an earlier
        # release's line must survive a refresh as written, and notes whose ONLY signing text is such a quote get the managed
        # line on top. b08e90d6 rewrote every matching line, quotes included, and in the second case added none. Both are
        # judged before either throws, so each failing label is reported by itself and both appear when both fail.
        $quote = "Excerpt from the previous release:`n`n" + '```text' + "`n" + (& $line 'Unsigned') + "`n" + '```'
        $historical = Invoke-PublishCase $true ((& $line 'Unsigned') + "`n`n" + $quote) 'Unsigned' 'Signed' $false
        $onlyExample = Invoke-PublishCase $true $quote 'Unsigned' 'Signed' $false
        $exampleFailures = @()
        if ($historical.Failure -or $historical.Body -cne ((& $line 'Signed') + "`n`n" + $quote)) {
            $exampleFailures += ('RELEASE_NOTES_HISTORICAL_EXAMPLE_KEPT: the first line was to be refreshed and a quoted earlier line kept: ' +
                                 $historical.Body.Replace("`n", ' / '))
        }
        if ($onlyExample.Failure -or $onlyExample.Body -cne ((& $line 'Signed') + "`n`n" + $quote)) {
            $exampleFailures += ('RELEASE_NOTES_ONLY_EXAMPLE_PREPENDED: notes whose only signing text is a quoted example were to get the managed line on top: ' +
                                 $onlyExample.Body.Replace("`n", ' / '))
        }
        if ($exampleFailures.Count -ne 0) { throw ($exampleFailures -join ' || ') }
        $checks += 2
        $failed = Invoke-PublishCase $true ((& $line 'Unsigned') + "`n`n" + $operator) 'Unsigned' 'Signed' $true
        if (-not $failed.Failure -or $failed.Draft -or $failed.Assets -cne 'Unsigned' -or $failed.Body -cne ((& $line 'Unsigned') + "`n`n" + $operator) -or
            $failed.Calls -contains 'edit') {
            throw ('RELEASE_NOTES_UPLOAD_FAILURE_KEEPS_NOTES: a failed upload did not stop the step with the notes still describing the kept assets: ' +
                   $failed.Body + ' / calls ' + ($failed.Calls -join ',') + ' / ' + $failed.Failure)
        }
        $checks++
        $same = Invoke-PublishCase $true ((& $line 'Signed') + "`n`n" + $operator) 'Signed' 'Signed' $false
        if ($same.Failure -or $same.Calls -contains 'edit' -or $same.Body -cne ((& $line 'Signed') + "`n`n" + $operator)) {
            throw ('RELEASE_NOTES_UNCHANGED_NO_EDIT: a rerun whose notes were already true edited them: calls ' + ($same.Calls -join ',') + ' / ' + $same.Failure)
        }
        $checks++
        foreach ($oldWord in @('Unsigned', 'Signed')) {
            $legacy = "$oldWord x64 build for $tag. Verify downloads against SHA256SUMS.txt."
            $bodyTail = "`n`n" + $operator + "`n`n" + $legacy
            $upgraded = Invoke-PublishCase $true ($legacy + $bodyTail) $oldWord 'Signed' $false
            if ($upgraded.Failure -or $upgraded.Body -cne ((& $line 'Signed') + $bodyTail)) {
                throw "RELEASE_NOTES_LEGACY_MANAGED_LINE: the historical $oldWord first line was not replaced exactly once."
            }
        }
        $checks++
        $incomplete = Invoke-PublishCase $false '' '' 'Unsigned' $true
        if ($incomplete.Failure -notlike 'gh release upload failed*' -or -not $incomplete.Exists -or -not $incomplete.Draft -or
            $incomplete.Calls -contains 'publish') { throw 'RELEASE_FAILED_UPLOAD_STAYS_DRAFT' }
        $checks++
        $continued = Invoke-PublishCase $false '' '' 'Unsigned' $false -Resume
        if ($continued.Failure -or $continued.Draft -or $continued.Names.Count -ne 5 -or
            ($continued.Calls -join ',') -cne 'list,upload,view,view,publish') { throw 'RELEASE_EXISTING_DRAFT_RESUMED' }
        $checks++
        $wrong = Invoke-PublishCase $false '' '' 'Unsigned' $false -WrongRemoteName
        if ($wrong.Failure -notlike '*missing expected asset*DesktopAICompanion.ModuleKit.9.9.9.nupkg*' -or
            -not $wrong.Draft -or $wrong.Names.Count -ne 5 -or $wrong.Calls -contains 'publish') { throw 'RELEASE_ASSET_NAMES_VERIFIED' }
        $checks++
        $moved = Invoke-PublishCase $false '' '' 'Unsigned' $false -MoveAtLookup 1
        if ($moved.Failure -notlike 'RELEASE_TAG_COMMIT_MISMATCH:*' -or $moved.Exists -or $moved.Calls.Count -ne 0) {
            throw 'RELEASE_MOVED_TAG_BEFORE_CREATE'
        }
        $checks++
        $lateMove = Invoke-PublishCase $false '' '' 'Unsigned' $false -MoveAtLookup 2
        if ($lateMove.Failure -notlike 'RELEASE_TAG_COMMIT_MISMATCH:*' -or -not $lateMove.Draft -or
            $lateMove.Names.Count -ne 5 -or $lateMove.Calls -contains 'publish') { throw 'RELEASE_MOVED_TAG_STAYS_DRAFT' }
        $checks++
        $unknown = Invoke-PublishCase $false '' '' 'Unsigned' $false -ListFails
        if ($unknown.Failure -notlike 'Could not list releases*' -or $unknown.Exists -or
            ($unknown.Calls -join ',') -cne 'list') { throw 'RELEASE_DRAFT_LOOKUP_FAILS_CLOSED' }
        $checks++
    }
    finally { Pop-Location }
}
finally {
    # A variable that was unset is removed again rather than set to an empty string (the null-guard invariant).
    if ($null -eq $savedThumbprint) { Remove-Item -LiteralPath 'Env:SIGNING_THUMBPRINT' -ErrorAction SilentlyContinue }
    else { [Environment]::SetEnvironmentVariable('SIGNING_THUMBPRINT', $savedThumbprint, 'Process') }
    if ($null -eq $savedBuildCommit) { Remove-Item -LiteralPath 'Env:BUILD_COMMIT' -ErrorAction SilentlyContinue }
    else { [Environment]::SetEnvironmentVariable('BUILD_COMMIT', $savedBuildCommit, 'Process') }
    if ($null -eq $savedRepository) { Remove-Item -LiteralPath 'Env:GITHUB_REPOSITORY' -ErrorAction SilentlyContinue }
    else { [Environment]::SetEnvironmentVariable('GITHUB_REPOSITORY', $savedRepository, 'Process') }
    $resolved = [IO.Path]::GetFullPath($scratch)
    if ([IO.Path]::GetDirectoryName($resolved) -cne $parent -or -not [IO.Path]::GetFileName($resolved).StartsWith('dac-release-notes-')) { throw 'Scratch cleanup scope mismatch.' }
    if (Test-Path -LiteralPath $resolved) { Remove-Item -LiteralPath $resolved -Recurse -Force }
    if (Test-Path -LiteralPath $resolved) { throw 'Scratch folder remains after cleanup.' }
}
Write-Output ('ReleaseNotesChecks=' + $checks)
exit 0
