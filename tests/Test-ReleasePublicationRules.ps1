#requires -Version 5
<#
.SYNOPSIS
    Verify release publication and retention controls against source and an in-memory commit graph.
    -CheckMutations runs negative controls on private copies of script text in memory.
#>
[CmdletBinding()]
param([switch]$CheckMutations)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$workflow = [IO.File]::ReadAllText((Join-Path $root '.github\workflows\release.yml')).Replace("`r`n", "`n")

function Get-Step([string]$Workflow, [string]$Name) {
    $step = [regex]::Match($Workflow, '(?ms)^      - name: ' + [regex]::Escape($Name) +
        '[^\n]*\n(?:(?!^      - name:|^  [\w-]+:).)*?^        run: \|\n(?<body>(?:          [^\n]*\n|\n)+)')
    if (-not $step.Success) { throw "Missing workflow step: $Name" }
    return $step
}

function Get-Syntax([string]$Source) {
    # Actions substitutes these scalar outputs before PowerShell parses the run block.
    $Source = [regex]::Replace($Source, '\$\{\{ (?:steps\.tag|needs\.release)\.outputs\.(?:tag|version|portable|installer) \}\}', 'fixture-output')
    if ($Source.Contains('${{')) { throw 'Unexpected workflow expression in release control.' }
    $tokens = $null
    $errors = $null
    $syntax = [Management.Automation.Language.Parser]::ParseInput($Source, [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw $errors[0].Message }
    return $syntax
}

function Assert-PublishOrder([string]$Block) {
    $syntax = Get-Syntax $Block
    $commands = @($syntax.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] -and
        $node.GetCommandName() -ceq 'gh' }, $true))
    $ids = @{}
    foreach ($command in $commands) {
        $words = @($command.CommandElements | ForEach-Object { $_.Extent.Text })
        if ($words.Count -lt 3 -or $words[1] -cne 'release') { continue }
        $id = switch ($words[2]) {
            'create' { if ($words -ccontains '--draft') { 'create' } }
            'upload' { 'upload' }
            'view'   { if ($words -ccontains 'assets' -and $words -ccontains '--json') { 'verify' } }
            'edit'   { if ($words -ccontains '--draft=false') { 'publish' } }
        }
        if ($id) {
            if ($ids.ContainsKey($id)) { throw 'RELEASE_DRAFT_PUBLICATION_ORDER' }
            $ids[$id] = $command.Extent.StartOffset
        }
    }
    $checks = @($syntax.FindAll({ param($node) $node -is [Management.Automation.Language.IfStatementAst] -and
        $node.Clauses[0].Item1.Extent.Text -ceq '$remoteNames -cnotcontains $name' -and
        $node.Clauses[0].Item2.Statements[0] -is [Management.Automation.Language.ThrowStatementAst] }, $true))
    if ($ids.Count -ne 4 -or $checks.Count -ne 1 -or $ids.create -ge $ids.upload -or $ids.upload -ge $ids.verify -or
        $ids.verify -ge $checks[0].Extent.StartOffset -or $checks[0].Extent.StartOffset -ge $ids.publish) {
        throw 'RELEASE_DRAFT_PUBLICATION_ORDER'
    }
}

function Assert-AncestryOrder([string]$Workflow) {
    $checkout = [regex]::Match($Workflow, '(?ms)^      - name: Check out the tag\n.*?(?=^      - name:)')
    $confirm = Get-Step $Workflow 'Confirm the tag matches ProductVersion.props'
    $build = [regex]::Match($Workflow, '(?m)^      - name: Build Release x64 and the portable ZIP$')
    $syntax = Get-Syntax $confirm.Groups['body'].Value
    $definition = @($syntax.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.FunctionDefinitionAst] -and
        $_.Name -ceq 'Assert-ReleaseCommitAncestry' })
    $calls = @($syntax.EndBlock.Statements | Where-Object { $_.Extent.Text -ceq 'Assert-ReleaseCommitAncestry' })
    if (-not $build.Success -or -not $checkout.Success -or $checkout.Value -cnotmatch '(?m)^          ref: refs/tags/\$\{\{ steps\.tag\.outputs\.tag \}\}$' -or
        $checkout.Value -cnotmatch '(?m)^          fetch-depth: 0$' -or $calls.Count -ne 1 -or $definition.Count -ne 1 -or
        $definition[0].Extent.StartOffset -ge $calls[0].Extent.StartOffset -or
        $checkout.Index -ge $confirm.Index -or $confirm.Index -ge $build.Index) { throw 'RELEASE_ANCESTRY_BEFORE_BUILD' }
    return $definition[0].Extent.Text
}

function Get-AncestryFailures([string]$Helper) {
    # In-memory repository: release-main is behind master, release-side diverges from the same common commit.
    $parents = @{ mainTip = 'mainRelease'; mainRelease = 'common'; sideRelease = 'common'; common = '' }
    $taggedCommit = @{ 'release-main' = 'mainRelease'; 'release-side' = 'sideRelease' }
    function git {
        if (($args -join ' ') -cne 'merge-base --is-ancestor HEAD refs/remotes/origin/master') {
            throw 'Unexpected ancestry command in the Git double.'
        }
        $global:LASTEXITCODE = 128
        if (-not $taggedCommit.ContainsKey($tagName)) { return }
        $cursor = 'mainTip'
        while ($cursor) {
            if ($cursor -ceq $taggedCommit[$tagName]) { $global:LASTEXITCODE = 0; return }
            $cursor = $parents[$cursor]
        }
        $global:LASTEXITCODE = 1
    }
    . ([scriptblock]::Create($Helper))
    foreach ($case in @(
        @('release-main', '', 'RELEASE_MASTER_TAG_ACCEPTED'),
        @('release-side', 'RELEASE_COMMIT_OFF_MASTER:*', 'RELEASE_SIDE_BRANCH_REFUSED'),
        @('unknown', 'RELEASE_COMMIT_ANCESTRY_UNKNOWN:*', 'RELEASE_UNKNOWN_ANCESTRY_REFUSED')
    )) {
        $tagName = $case[0]
        $errorMessage = ''
        try { Assert-ReleaseCommitAncestry } catch { $errorMessage = $_.Exception.Message }
        if ($errorMessage -notlike $case[1]) { $case[2] }
    }
}

function Get-PruneFailures([string]$Block) {
    $syntax = Get-Syntax $Block
    $definition = @($syntax.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.FunctionDefinitionAst] -and
        $_.Name -ceq 'Select-ReleasesToPrune' })
    if ($definition.Count -ne 1 -or $Block -cnotmatch '(?m)^ +\$old = @\(Select-ReleasesToPrune -Releases \$releases -Keep \$keep -PublishedTag \$env:PUBLISHED_TAG\)$') {
        throw 'RELEASE_PRUNE_SELECTOR_WIRED'
    }
    # Only the selector runs. The workflow's gh release list/delete paths are never invoked.
    . ([scriptblock]::Create($definition[0].Extent.Text))
    $public = @(1..4 | ForEach-Object {
        [pscustomobject]@{ tagName = "v$_.0.0"; createdAt = "2025-01-0${_}T12:00:00Z"; isDraft = $false }
    })
    $current = $public[0].tagName
    $pruned = @(Select-ReleasesToPrune $public 3 $current | ForEach-Object { $_.tagName })
    if ($pruned -ccontains $current) { 'RELEASE_CURRENT_TAG_RETAINED' }
    $older = [pscustomobject]@{ tagName = 'old'; createdAt = '2024-12-30T12:00:00Z'; isDraft = $false }
    $draft = [pscustomobject]@{ tagName = 'pending'; createdAt = '2025-01-09T12:00:00Z'; isDraft = $true }
    $eligible = @(Select-ReleasesToPrune ($public + @($older, $draft)) 3 $current | ForEach-Object { $_.tagName })
    if ($eligible -cnotcontains 'old' -or @($eligible | Where-Object { $_ -cin @('v2.0.0','v3.0.0','v4.0.0','pending') }).Count) {
        'RELEASE_NEWEST_THREE_RETAINED'
    }
}

function Replace-Unique([string]$Text, [string]$Old, [string]$New) {
    if ([regex]::Matches($Text, [regex]::Escape($Old)).Count -ne 1) { throw "Mutation anchor must match once: $Old" }
    return $Text.Replace($Old, $New)
}

function Confirm-Kill([string]$Name, [scriptblock]$Check, [string]$Label) {
    $failures = @(try { & $Check } catch { $_.Exception.Message })
    if ($failures.Count -ne 1 -or $failures[0] -cne $Label) { throw "Unexpected result for $Name. Expected $Label, got [$($failures -join ', ')]." }
    Write-Output "KILLED $Name $Label"
}

$publish = (Get-Step $workflow 'Publish the GitHub release').Groups['body'].Value
$pruneStep = Get-Step $workflow 'Prune old releases'
$prune = $pruneStep.Groups['body'].Value
if ($pruneStep.Value -cnotmatch '(?m)^          PUBLISHED_TAG: \$\{\{ needs\.release\.outputs\.tag \}\}$') { throw 'RELEASE_PRUNE_CURRENT_INPUT' }
Assert-PublishOrder $publish
$helper = Assert-AncestryOrder $workflow
$failures = @(Get-AncestryFailures $helper) + @(Get-PruneFailures $prune)
if ($failures.Count) { throw ($failures -join ', ') }
Write-Output 'ReleasePublicationRules=PASS'

if ($CheckMutations) {
    $noDraft = Replace-Unique $publish '--draft ' ' '
    Confirm-Kill 'drop-create-draft' { Assert-PublishOrder $noDraft } 'RELEASE_DRAFT_PUBLICATION_ORDER'
    $edit = 'gh release edit $tag --repo $env:GITHUB_REPOSITORY --draft=false'
    $early = Replace-Unique $publish $edit ''
    $upload = 'gh release upload $tag --repo $env:GITHUB_REPOSITORY --clobber @assets'
    $early = Replace-Unique $early $upload ($edit + "`n          " + $upload)
    Confirm-Kill 'publish-before-upload' { Assert-PublishOrder $early } 'RELEASE_DRAFT_PUBLICATION_ORDER'
    $unchecked = Replace-Unique $helper "throw 'RELEASE_COMMIT_OFF_MASTER: the checked-out release commit is outside origin/master history.'" 'return'
    Confirm-Kill 'allow-synthetic-side-branch' { Get-AncestryFailures $unchecked } 'RELEASE_SIDE_BRANCH_REFUSED'
    $unwired = Replace-Unique $workflow "`n          Assert-ReleaseCommitAncestry`n" "`n          # skipped`n"
    Confirm-Kill 'omit-ancestry-step' { Assert-AncestryOrder $unwired } 'RELEASE_ANCESTRY_BEFORE_BUILD'
    $noExclusion = Replace-Unique $prune '$_.tagName -cne $PublishedTag' '$true'
    Confirm-Kill 'drop-current-tag-exclusion' { Get-PruneFailures $noExclusion } 'RELEASE_CURRENT_TAG_RETAINED'
}
