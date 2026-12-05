# Stateful offline double for Invoke-AgentBrokerRepinCheck.ps1 -SelfTest.
function Test-RepinDraftSupersession {
    $DryRun = $false
    $BaseBranch = 'master'
    $repository = 'fixture-owner/fixture-repo'
    $newBranch = 'agentbroker-repin/claude-code-2.1.10-aaaaaaaaaaaa'
    $fixture = @{ Pulls = [ordered]@{}; Comments = @{}; Events = [Collections.Generic.List[string]]::new()
                  FailClose = 0; FailComment = 0; FailCreate = $false; MakeReadyOnComment = 0; NextNumber = 90; Detaches = 0 }
    function Add-FixturePull([int]$Number, [string]$Branch, [string]$Body = '') {
        $fixture.Pulls["$Number"] = [pscustomobject]@{
            number = $Number; state = 'open'; draft = $true; body = $Body
            user = [pscustomobject]@{ type = 'Bot'; login = 'github-actions[bot]' }
            head = [pscustomobject]@{ ref = $Branch; repo = [pscustomobject]@{ full_name = $repository } }
            base = [pscustomobject]@{ ref = 'master' }
        }
        $fixture.Comments["$Number"] = [Collections.Generic.List[object]]::new()
    }
    function git {
        $command = @($args)
        $global:LASTEXITCODE = 0
        if ($command[2] -ceq 'remote') { return "https://github.com/$repository.git" }
        if ($command[2] -ceq 'rev-parse') { return 'synthetic-base' }
        if ($command[2] -ceq 'switch' -and $command -ccontains '--detach') { $fixture.Detaches++ }
        if ($command[2] -cnotin @('switch', 'add', '-c', 'push')) { throw "unexpected fixture git command $command" }
    }
    function pwsh {
        $arguments = @($args)
        $directory = $arguments[[array]::IndexOf($arguments, '-OutputDirectory') + 1]
        if ([IO.Directory]::Exists($directory) -and [IO.Directory]::GetFileSystemEntries($directory).Count) {
            throw 'fixture merge helper requires a new or empty directory'
        }
        [void][IO.Directory]::CreateDirectory($directory)
        [IO.File]::WriteAllText((Join-Path $directory 'agentbroker-pins.json'), '{}')
        $global:LASTEXITCODE = 0
    }
    function gh {
        $a = @($args)
        $global:LASTEXITCODE = 0
        if ($a[0] -ceq 'api') {
            $url = [string]$a[1]
            if ($url -ceq "repos/$repository/pulls?state=open&base=master&per_page=100" -or $url -like "repos/$repository/issues/*/comments?per_page=100") {
                if (($a[2..3] -join ' ') -cne '--paginate --slurp') { throw 'fixture expected every page' }
                if ($url.Contains('/issues/')) { $rows = @($fixture.Comments[$url.Split('/')[4]].ToArray()) }
                else { $rows = @($fixture.Pulls.Values | Where-Object { $_.state -ceq 'open' -and $_.base.ref -ceq 'master' }) }
                # Put the data on the second page: a first-page-only implementation cannot pass.
                return ('[[],' + (ConvertTo-Json -Compress -Depth 6 -InputObject $rows) + ']')
            }
            if ($url -cmatch ('\Arepos/' + [regex]::Escape($repository) + '/pulls/([0-9]+)\z')) {
                return ($fixture.Pulls[$Matches[1]] | ConvertTo-Json -Compress -Depth 6)
            }
            throw "unexpected fixture GitHub API endpoint '$url'"
        }
        if ($a[0] -ceq 'auth' -and $a[1] -ceq 'setup-git') { return }
        if ($a[0] -cne 'pr' -or $a[[array]::IndexOf($a, '--repo') + 1] -cne $repository) { throw "unexpected fixture gh command $a" }
        switch ($a[1]) {
            'list' {
                if ($a[[array]::IndexOf($a, '--state') + 1] -cne 'all') { throw 'fixture expected open and closed history' }
                $branch = $a[[array]::IndexOf($a, '--head') + 1]
                $history = @(foreach ($row in $fixture.Pulls.Values) {
                    if ($row.head.ref -ceq $branch) { @{ number = $row.number; state = $row.state.ToUpperInvariant(); headRefName = $branch } }
                })
                return (ConvertTo-Json -Compress -InputObject $history)
            }
            'create' {
                if ($fixture.FailCreate) { $global:LASTEXITCODE = 1; return }
                if ($a -cnotcontains '--draft') { throw 'fixture expected a draft' }
                $body = [IO.File]::ReadAllText($a[[array]::IndexOf($a, '--body-file') + 1])
                $number = $fixture.NextNumber
                $fixture.NextNumber++
                Add-FixturePull $number $a[[array]::IndexOf($a, '--head') + 1] $body
                $fixture.Events.Add("create $number")
                return "https://github.com/$repository/pull/$number"
            }
            'comment' {
                $number = [int]$a[2]
                if ($fixture.FailComment -eq $number) { $global:LASTEXITCODE = 1; return }
                $message = $a[[array]::IndexOf($a, '--body') + 1]
                $fixture.Events.Add("comment $number")
                $fixture.Comments["$number"].Add(@{ user = @{ type = 'Bot'; login = 'github-actions[bot]' }; body = $message })
                if ($fixture.MakeReadyOnComment -eq $number) { $fixture.Pulls["$number"].draft = $false }
            }
            'close' {
                $number = [int]$a[2]
                if ($fixture.FailClose -eq $number) { $global:LASTEXITCODE = 1; return }
                $fixture.Events.Add("close $number")
                $fixture.Pulls["$number"].state = 'closed'
            }
            default { throw "unexpected fixture gh command $a" }
        }
    }

    $parent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\','/')
    $scratch = Join-Path $parent ('dac-repin-supersession-' + [guid]::NewGuid().ToString('N'))
    $repoBefore = $script:RepoRoot
    try {
        $script:RepoRoot = $scratch
        $pins = Join-Path $scratch 'tools/AgentBroker.Pins'
        [void][IO.Directory]::CreateDirectory($pins)
        $body = Join-Path $scratch 'draft.md'
        [IO.File]::WriteAllText($body, 'synthetic prepared body')
        $plan = [pscustomobject]@{ Id = 'claude-code-2.1.10-aaaaaaaaaaaa'; Branch = $newBranch; EntryFile = 'fixture-entry'; BodyFile = $body; Title = 'synthetic' }

        Add-FixturePull 1 'agentbroker-repin/claude-code-2.1.9-bbbbbbbbbbbb'
        Add-FixturePull 2 'agentbroker-repin/codex-vscode-2.1.8-bbbbbbbbbbbb'
        Add-FixturePull 3 'agentbroker-repin/claude-code-2.1.8-cccccccccccc'
        $fixture.Pulls['3'].user = @{ type = 'User'; login = 'maintainer' }
        Add-FixturePull 4 'agentbroker-repin/claude-code-2.1.7-cccccccccccc'
        $fixture.Pulls['4'].draft = $false
        Add-FixturePull 5 'agentbroker-repin/claude-code-2.1.10.0-cccccccccccc'
        Add-FixturePull 6 'agentbroker-repin/claude-code-2.1.11-cccccccccccc'
        Add-FixturePull 7 'agentbroker-repin/claude-code-2.1.6-cccccccccccc'
        $fixture.Pulls['7'].head.repo.full_name = 'fixture-fork/fixture-repo'
        Add-FixturePull 8 'agentbroker-repin/claude-code-2.1.5-cccccccccccc'
        $fixture.Pulls['8'].base.ref = 'another-base'
        Add-FixturePull 9 'agentbroker-repin/claude-code-2.1.4-not-a-build'
        Add-FixturePull 14 'agentbroker-repin/claude-code-2.1.4-eeeeeeeeeeee'
        $fixture.Pulls['14'].user = $null
        $fixture.Comments['1'].Add(@{ user = $null; body = 'a comment from a deleted account' })
        $null = Open-PlannedPullRequests $scratch @($plan)
        Assert (($fixture.Events -join ',') -ceq 'create 90,comment 1,close 1' -and $fixture.Pulls['1'].state -ceq 'closed' -and
            $fixture.Comments['1'][-1].body -ceq 'Superseded by #90, the newer claude-code re-pin draft.') 'REPIN_SUPERSEDED_OLDER_DRAFT: only the older open bot draft of the same product is closed and linked to the new draft'

        Add-FixturePull 10 'agentbroker-repin/claude-code-2.1.4-dddddddddddd'
        Add-FixturePull 11 'agentbroker-repin/claude-code-2.1.3-dddddddddddd'
        $fixture.Events.Clear()
        $fixture.FailClose = 11
        $failed = $false
        try { $null = Open-PlannedPullRequests $scratch @($plan) } catch { $failed = $_.Exception.Message -like 'gh pr failed*' }
        Assert ($failed -and ($fixture.Events -join ',') -ceq 'comment 10,close 10,comment 11' -and $fixture.Pulls['11'].state -ceq 'open') 'REPIN_SUPERSESSION_PARTIAL_FAILURE: a close failure is reported after earlier progress'
        $fixture.FailClose = 0
        $fixture.Events.Clear()
        $null = Open-PlannedPullRequests $scratch @($plan)
        Assert (($fixture.Events -join ',') -ceq 'close 11' -and $fixture.Comments['11'].Count -eq 1) 'REPIN_SUPERSESSION_RETRY: a dedupe hit completes the failed close without duplicating its comment or draft'

        Add-FixturePull 12 'agentbroker-repin/claude-code-2.1.2-dddddddddddd'
        $fixture.Events.Clear()
        $fixture.FailComment = 12
        $failed = $false
        try { $null = Open-PlannedPullRequests $scratch @($plan) } catch { $failed = $_.Exception.Message -like 'gh pr failed*' }
        Assert ($failed -and $fixture.Events.Count -eq 0 -and $fixture.Pulls['12'].state -ceq 'open') 'REPIN_SUPERSESSION_COMMENT_FAILURE: a failed explanation leaves the draft open'
        $fixture.FailComment = 0
        $fixture.MakeReadyOnComment = 12
        $null = Open-PlannedPullRequests $scratch @($plan)
        Assert (($fixture.Events -join ',') -ceq 'comment 12' -and $fixture.Pulls['12'].state -ceq 'open') 'REPIN_SUPERSESSION_READY: a maintainer taking the draft for review prevents closure'

        Add-FixturePull 13 'agentbroker-repin/claude-code-2.1.1-dddddddddddd'
        $fixture.Events.Clear()
        $fixture.Pulls['90'].body = 'historical draft'
        $null = Open-PlannedPullRequests $scratch @($plan)
        $fixture.Pulls['90'].state = 'closed'
        $null = Open-PlannedPullRequests $scratch @($plan)
        Assert ($fixture.Events.Count -eq 0 -and $fixture.Pulls['13'].state -ceq 'open') 'REPIN_SUPERSESSION_HISTORY: historical and closed successor decisions do not trigger a backfill'
        $fixture.Pulls.Remove('90')
        $fixture.FailCreate = $true
        $detachesBefore = $fixture.Detaches
        $failed = $false
        try { $null = Open-PlannedPullRequests $scratch @($plan) } catch { $failed = $_.Exception.Message -like 'gh pr failed*' }
        Assert ($failed -and $fixture.Events.Count -eq 0 -and $fixture.Pulls['13'].state -ceq 'open' -and $fixture.Detaches -eq ($detachesBefore + 1)) 'REPIN_SUPERSESSION_ESTABLISHED: a failed creation cannot supersede an existing draft'
        $fixture.FailCreate = $false
        $fixture.Events.Clear()
        $null = Open-PlannedPullRequests $scratch @($plan)
        Assert (($fixture.Events -join ',') -ceq 'create 91,comment 13,close 13') 'REPIN_SUPERSESSION_CREATE_RETRY: the same results directory can recover after draft creation failed'

        $fixture.Pulls.Clear()
        $fixture.Comments.Clear()
        $fixture.Events.Clear()
        $fixture.FailCreate = $false
        $fixture.NextNumber = 100
        $olderPlan = $plan.PSObject.Copy()
        $olderPlan.Id = 'claude-code-2.1.9-dddddddddddd'
        $olderPlan.Branch = 'agentbroker-repin/' + $olderPlan.Id
        $null = Open-PlannedPullRequests $scratch @($plan, $olderPlan)
        Assert (($fixture.Events -join ',') -ceq 'create 100,create 101,comment 100,close 100' -and
            $fixture.Pulls['100'].head.ref -ceq $olderPlan.Branch -and $fixture.Pulls['101'].head.ref -ceq $newBranch) 'REPIN_SUPERSESSION_MULTI_VERSION: a newest-first request leaves the newer draft open'
        $fixture.Pulls.Clear()
        $fixture.Comments.Clear()
        $fixture.Events.Clear()
        $fixture.NextNumber = 200
        $codexPlan = $plan.PSObject.Copy()
        $codexPlan.Id = 'codex-vscode-3.0.0-aaaaaaaaaaaa'
        $codexPlan.Branch = 'agentbroker-repin/' + $codexPlan.Id
        Add-FixturePull 21 'agentbroker-repin/codex-vscode-2.999999999.0-bbbbbbbbbbbb'
        Add-FixturePull 22 'agentbroker-repin/claude-code-2.1.9-bbbbbbbbbbbb'
        Add-FixturePull 23 'agentbroker-repin/codex-vscode-3.0.0-bbbbbbbbbbbb'
        Add-FixturePull 24 'agentbroker-repin/codex-vscode-3.0.1-bbbbbbbbbbbb'
        $null = Open-PlannedPullRequests $scratch @($codexPlan)
        Assert (($fixture.Events -join ',') -ceq 'create 200,comment 21,close 21' -and
            $fixture.Comments['21'][0].body -ceq 'Superseded by #200, the newer codex-vscode re-pin draft.') 'REPIN_SUPERSESSION_CODEX: a canonical Codex draft closes its older Codex build and protects equal, newer and Claude builds'

        $fixture.Events.Clear()
        $number = 300
        foreach ($version in @('02.1.9','2.01.9','2.1.09','2.1.9.0','2.1.9.1','2.1000000000.0')) {
            Add-FixturePull $number "agentbroker-repin/codex-vscode-$version-bbbbbbbbbbbb"
            $number++
        }
        $null = Open-PlannedPullRequests $scratch @($codexPlan)
        Assert ($fixture.Events.Count -eq 0) 'REPIN_SUPERSESSION_CANONICAL_CANDIDATE: noncanonical lower versions cannot be closed'

        Add-FixturePull 30 'agentbroker-repin/codex-vscode-2.1.9-bbbbbbbbbbbb'
        foreach ($version in @('03.0.1','3.00.1','3.0.01','3.0.1.0','3.0.1.4','1000000000.0.1')) {
            $branch = "agentbroker-repin/codex-vscode-$version-cccccccccccc"
            Add-FixturePull $number $branch $script:SupersessionMarker
            $null = Close-SupersededRepinDrafts $branch $number $repository 'master'
            $number++
        }
        Assert ($fixture.Events.Count -eq 0 -and $fixture.Pulls['30'].state -ceq 'open') 'REPIN_SUPERSESSION_CANONICAL_SUCCESSOR: noncanonical higher versions cannot authorize a closure'
    }
    finally {
        $script:RepoRoot = $repoBefore
        if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($scratch)) -cne $parent) { throw 'Re-pin fixture cleanup scope mismatch.' }
        if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
    }
}
