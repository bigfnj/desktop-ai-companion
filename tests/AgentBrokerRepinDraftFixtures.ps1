# Stateful offline double for Invoke-AgentBrokerRepinCheck.ps1 -SelfTest.
function Test-RepinDraftSupersession {
    & (Join-Path $PSScriptRoot 'Test-AgentBrokerRepinHelp.ps1')
    $script:checks++

    $DryRun = $false
    $BaseBranch = 'master'
    $repository = 'fixture-owner/fixture-repo'
    $newBranch = 'agentbroker-repin/claude-code-2.1.10-aaaaaaaaaaaa'
    $fixture = @{ Pulls = [ordered]@{}; Comments = @{}; Events = [Collections.Generic.List[string]]::new()
                  FailClose = 0; FailComment = 0; FailCreate = $false; MakeReadyOnComment = 0
                  SuccessorMadeReadyOnComment = 0; SuccessorUnmarkedOnComment = 0; NextNumber = 90; Detaches = 0
                  UnmarkWhenListingComments = 0; Actor = @{ type = 'Bot'; login = 'github-actions[bot]' }
                  ViewerMode = 'LOGIN'; ViewerQueries = 0; NoticeOnApi = ''; NoticeCount = 0; IssueEvents = @{}
                  ReopenOnComment = 0; HideComments = 0; HistoryQueries = 0 }
    function Add-FixturePull([int]$Number, [string]$Branch, [string]$Body = $script:SupersessionMarker) {
        $fixture.Pulls["$Number"] = [pscustomobject]@{
            number = $Number; state = 'open'; draft = $true; body = $Body
            user = [pscustomobject]@{ type = 'Bot'; login = 'github-actions[bot]' }
            head = [pscustomobject]@{ ref = $Branch; repo = [pscustomobject]@{ full_name = $repository } }
            base = [pscustomobject]@{ ref = 'master' }
        }
        $fixture.Comments["$Number"] = [Collections.Generic.List[object]]::new()
        $fixture.IssueEvents["$Number"] = [Collections.Generic.List[object]]::new()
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
            if ($fixture.NoticeOnApi -ceq $url) {
                $fixture.NoticeCount++
                Write-Error 'synthetic diagnostic on the error stream' -ErrorAction Continue
            }
            if ($url -ceq 'graphql') {
                $query = [array]::IndexOf($a, '-f')
                $select = [array]::IndexOf($a, '--jq')
                if ($query -lt 0 -or $select -lt 0 -or ($a[$query + 1] -replace '\s+', '') -cne 'query={viewer{login}}' -or
                    $a[$select + 1] -cne '.data.viewer.login') { throw 'fixture expected the authenticated viewer login query' }
                $fixture.ViewerQueries++
                switch ($fixture.ViewerMode) {
                    'FAILED' { $global:LASTEXITCODE = 1; return }
                    'EMPTY' { return '' }
                    'NULL' { return 'null' }
                    'MULTILINE' { return @($fixture.Actor.login, $fixture.Actor.login) }
                    'LOGIN' { return $fixture.Actor.login }
                    default { throw 'unexpected fixture viewer mode' }
                }
            }
            if ($url -ceq "repos/$repository/pulls?state=open&base=master&per_page=100" -or
                $url -like "repos/$repository/issues/*/comments?per_page=100" -or $url -like "repos/$repository/issues/*/events?per_page=100") {
                if (($a[2..3] -join ' ') -cne '--paginate --slurp') { throw 'fixture expected every page' }
                if ($url.Contains('/events?')) { $rows = @($fixture.IssueEvents[$url.Split('/')[4]].ToArray()) }
                elseif ($url.Contains('/issues/')) {
                    $rows = @($fixture.Comments[$url.Split('/')[4]].ToArray())
                    if ($fixture.HideComments -and $url.Split('/')[4] -ceq [string]$fixture.HideComments) { $rows = @() }
                    if ($fixture.UnmarkWhenListingComments) { $fixture.Pulls[[string]$fixture.UnmarkWhenListingComments].body = 'marker removed before comment' }
                }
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
                $fixture.HistoryQueries++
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
                $fixture.Pulls["$number"].user = $fixture.Actor
                $fixture.Events.Add("create $number")
                return "https://github.com/$repository/pull/$number"
            }
            'comment' {
                $number = [int]$a[2]
                if ($fixture.FailComment -eq $number) { $global:LASTEXITCODE = 1; return }
                $message = $a[[array]::IndexOf($a, '--body') + 1]
                $fixture.Events.Add("comment $number")
                $fixture.Comments["$number"].Add(@{ user = $fixture.Actor; body = $message; created_at = '2030-01-02T12:00:00Z' })
                if ($fixture.ReopenOnComment -eq $number) {
                    $fixture.IssueEvents["$number"].Add(@{ event = 'reopened'; created_at = '2030-01-02T12:00:01Z'; actor = @{ type = 'User'; login = 'maintainer' } })
                }
                if ($fixture.MakeReadyOnComment -eq $number) { $fixture.Pulls["$number"].draft = $false }
                if ($fixture.SuccessorMadeReadyOnComment) { $fixture.Pulls[[string]$fixture.SuccessorMadeReadyOnComment].draft = $false }
                if ($fixture.SuccessorUnmarkedOnComment) { $fixture.Pulls[[string]$fixture.SuccessorUnmarkedOnComment].body = 'marker removed during review' }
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
    $workflowBefore = $env:GITHUB_WORKFLOW_REF
    $actionsBefore = $env:GITHUB_ACTIONS
    $tokenBefore = $env:GH_TOKEN
    $workflowRef = "$repository/.github/workflows/agentbroker-repin.yml@refs/heads/master"
    try {
        $env:GITHUB_WORKFLOW_REF = $workflowRef
        $env:GITHUB_ACTIONS = 'true'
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
        try { $null = Open-PlannedPullRequests $scratch @($plan) } catch { $failed = $_.Exception.Message -like '*gh pr failed*' }
        Assert ($failed -and ($fixture.Events -join ',') -ceq 'comment 10,close 10,comment 11' -and $fixture.Pulls['11'].state -ceq 'open') 'REPIN_SUPERSESSION_PARTIAL_FAILURE: a close failure is reported after earlier progress'
        $fixture.FailClose = 0
        $fixture.Events.Clear()
        $null = Open-PlannedPullRequests $scratch @($plan)
        Assert (($fixture.Events -join ',') -ceq 'close 11' -and $fixture.Comments['11'].Count -eq 1) 'REPIN_SUPERSESSION_RETRY: a dedupe hit completes the failed close without duplicating its comment or draft'

        Add-FixturePull 12 'agentbroker-repin/claude-code-2.1.2-dddddddddddd'
        $fixture.Events.Clear()
        $fixture.FailComment = 12
        $failed = $false
        try { $null = Open-PlannedPullRequests $scratch @($plan) } catch { $failed = $_.Exception.Message -like '*gh pr failed*' }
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
        # The extension still ships this older eligible image. Another image of the same
        # version from a previous run is no longer eligible and can be superseded by the CLI.
        Add-FixturePull 99 'agentbroker-repin/claude-code-2.1.9-eeeeeeeeeeee'
        $null = Open-PlannedPullRequests $scratch @($plan, $olderPlan)
        Assert (($fixture.Events -join ',') -ceq 'create 100,create 101,comment 99,close 99' -and $fixture.Pulls['99'].state -ceq 'closed' -and
            $fixture.Pulls['100'].head.ref -ceq $olderPlan.Branch -and $fixture.Pulls['100'].state -ceq 'open' -and
            $fixture.Pulls['101'].head.ref -ceq $newBranch -and $fixture.Pulls['101'].state -ceq 'open') 'REPIN_SUPERSESSION_MULTI_VERSION: the eligible lagging extension and newer CLI stay open while their older noneligible image closes'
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

        $fixture.Pulls.Clear()
        $fixture.Comments.Clear()
        $fixture.Events.Clear()
        Add-FixturePull 401 'agentbroker-repin/claude-code-2.1.5-bbbbbbbbbbbb'
        Add-FixturePull 402 'agentbroker-repin/claude-code-2.1.6-cccccccccccc'
        Add-FixturePull 403 $newBranch $script:SupersessionMarker
        $fixture.SuccessorMadeReadyOnComment = 403
        $null = Open-PlannedPullRequests $scratch @($plan)
        Assert (($fixture.Events -join ',') -ceq 'comment 401' -and -not $fixture.Pulls['403'].draft -and
            $fixture.Pulls['401'].state -ceq 'open' -and $fixture.Pulls['402'].state -ceq 'open' -and
            $fixture.Comments['401'].Count -eq 1 -and $fixture.Comments['402'].Count -eq 0) 'REPIN_SUPERSESSION_SUCCESSOR_READY: accepting the successor for review during the first comment leaves both older drafts open and the second untouched'
        $fixture.SuccessorMadeReadyOnComment = 0

        $fixture.Pulls['403'].draft = $true
        $fixture.Events.Clear()
        $fixture.Comments['401'].Clear()
        $fixture.SuccessorUnmarkedOnComment = 403
        $null = Open-PlannedPullRequests $scratch @($plan)
        Assert (($fixture.Events -join ',') -ceq 'comment 401' -and $fixture.Pulls['403'].body -ceq 'marker removed during review' -and
            $fixture.Pulls['401'].state -ceq 'open' -and $fixture.Pulls['402'].state -ceq 'open' -and
            $fixture.Comments['401'].Count -eq 1 -and $fixture.Comments['402'].Count -eq 0) 'REPIN_SUPERSESSION_MARKER_REMOVED: withdrawing the successor marker during the first comment leaves both older drafts open and the second untouched'
        $fixture.SuccessorUnmarkedOnComment = 0
        $fixture.Pulls['403'].body = $script:SupersessionMarker
        $fixture.Comments['401'].Clear()
        $fixture.Events.Clear()

        $fixture.UnmarkWhenListingComments = 403
        $null = Open-PlannedPullRequests $scratch @($plan)
        Assert ($fixture.Pulls['403'].body -ceq 'marker removed before comment' -and $fixture.Events.Count -eq 0 -and
            $fixture.Comments['401'].Count -eq 0 -and $fixture.Comments['402'].Count -eq 0 -and
            $fixture.Pulls['401'].state -ceq 'open' -and $fixture.Pulls['402'].state -ceq 'open') 'REPIN_SUPERSESSION_BEFORE_COMMENT: withdrawing the successor marker while listing comments prevents a new link and keeps both older drafts open'
        $fixture.UnmarkWhenListingComments = 0
        $fixture.Pulls['403'].body = $script:SupersessionMarker

        $env:GITHUB_WORKFLOW_REF = "$repository/.github/workflows/another-job.yml@refs/heads/master"
        $output = @(Open-PlannedPullRequests $scratch @($plan) 6>&1)
        Assert ($fixture.Events.Count -eq 0 -and $fixture.Pulls['401'].state -ceq 'open' -and
            $fixture.Pulls['402'].state -ceq 'open') 'REPIN_SUPERSESSION_OTHER_WORKFLOW: a bot invocation from another workflow leaves the marked successor and older drafts alone'
        Assert (@($output | Where-Object { "$_".StartsWith('::warning::') -and "$_".Contains($env:GITHUB_WORKFLOW_REF) }).Count -eq 1) 'REPIN_HOSTED_WORKFLOW_WARNING: Actions annotates the observed unexpected workflow reference'
        $env:GITHUB_WORKFLOW_REF = $workflowRef

        foreach ($actor in @(@{ type = 'User'; login = 'maintainer' }, @{ type = 'Bot'; login = 'another-job[bot]' })) {
            $fixture.Actor = $actor
            $before = $fixture.ViewerQueries
            $output = @(Open-PlannedPullRequests $scratch @($plan) 6>&1)
            Assert ($fixture.ViewerQueries -gt $before -and $fixture.Events.Count -eq 0 -and
                $fixture.Comments['401'].Count -eq 0 -and $fixture.Comments['402'].Count -eq 0 -and
                $fixture.Pulls['401'].state -ceq 'open' -and $fixture.Pulls['402'].state -ceq 'open') ("REPIN_SUPERSESSION_CALLER_" + $actor.type.ToUpperInvariant() + ': the authenticated caller cannot act on the correctly marked bot successor')
            Assert (@($output | Where-Object { "$_".StartsWith('::warning::') -and "$_".Contains($actor.login) }).Count -eq 1) ("REPIN_HOSTED_VIEWER_" + $actor.type.ToUpperInvariant() + ': Actions annotates the observed unexpected account')
        }
        $fixture.Actor = @{ type = 'Bot'; login = 'github-actions[bot]' }
        foreach ($unavailable in 'FAILED', 'EMPTY', 'NULL', 'MULTILINE') {
            $fixture.ViewerMode = $unavailable
            $before = $fixture.ViewerQueries
            $failure = ''
            try { $null = Open-PlannedPullRequests $scratch @($plan) } catch { $failure = $_.Exception.Message }
            $identityFailed = if ($unavailable -ceq 'FAILED') { $failure.Contains('gh api failed (exit ') }
                else { $failure.Contains('GitHub did not identify the authenticated account for draft cleanup. Retry the check.') }
            Assert ($fixture.ViewerQueries -gt $before -and $identityFailed -and $fixture.Events.Count -eq 0 -and
                $fixture.Pulls['401'].state -ceq 'open' -and $fixture.Pulls['402'].state -ceq 'open') ("REPIN_SUPERSESSION_VIEWER_$unavailable" + ': unavailable viewer identity reports a retryable failure and leaves both drafts open')
        }
        $fixture.ViewerMode = 'LOGIN'

        $env:GITHUB_WORKFLOW_REF = $null
        $env:GITHUB_ACTIONS = $null
        $fixture.Pulls.Remove('403')
        $fixture.Actor = @{ type = 'User'; login = 'maintainer' }
        $fixture.NextNumber = 404
        $null = Open-PlannedPullRequests $scratch @($plan)
        Assert (($fixture.Events -join ',') -ceq 'create 404' -and $fixture.Pulls['404'].user.login -ceq 'maintainer' -and
            $fixture.Pulls['404'].draft -and $fixture.Pulls['401'].state -ceq 'open' -and $fixture.Pulls['402'].state -ceq 'open') 'REPIN_SUPERSESSION_LOCAL_CREATE: a local caller can open the requested draft and keeps both older bot drafts open'

        $env:GITHUB_WORKFLOW_REF = $workflowRef
        $env:GITHUB_ACTIONS = 'true'
        $fixture.Actor = @{ type = 'Bot'; login = 'github-actions[bot]' }
        $fixture.Pulls.Clear()
        $fixture.Events.Clear()
        Add-FixturePull 21 'agentbroker-repin/claude-code-2.1.5-cccccccccccc' 'Historical Claude draft'
        Add-FixturePull 10 'agentbroker-repin/codex-vscode-2.1.5-cccccccccccc' 'Historical Codex draft'
        Add-FixturePull 511 'agentbroker-repin/claude-code-2.1.7-cccccccccccc'
        Add-FixturePull 512 $newBranch
        Add-FixturePull 513 $codexPlan.Branch
        $output = @(Open-PlannedPullRequests $scratch @($plan, $codexPlan) 6>&1)
        Assert (($fixture.Events -join ',') -ceq 'comment 511,close 511' -and $fixture.Pulls['21'].state -ceq 'open' -and
            $fixture.Pulls['10'].state -ceq 'open' -and $fixture.Comments['21'].Count -eq 0 -and
            $fixture.Comments['10'].Count -eq 0) 'REPIN_HISTORICAL_TARGETS: marked successors close only marked older drafts and leave both historical products untouched'
        Assert (@($output | Where-Object { "$_" -ceq 'Re-pin cleanup authenticated viewer: github-actions[bot]' }).Count -ge 1) 'REPIN_HOSTED_VIEWER_WITNESS: the hosted run records the observed authenticated account'
        $OutputDirectory = Join-Path $scratch 'no-eligible-builds'
        [void][IO.Directory]::CreateDirectory($OutputDirectory)
        [IO.File]::WriteAllText((Join-Path $OutputDirectory 'results.json'), '{"pullRequests":[],"results":[]}')
        $fixture.Events.Clear()
        $before = $fixture.ViewerQueries
        $output = @(Invoke-PullRequestPhase 6>&1)
        Assert ($fixture.ViewerQueries -eq ($before + 1) -and $fixture.Events.Count -eq 0 -and
            @($output | Where-Object { "$_" -ceq 'Re-pin cleanup authenticated viewer: github-actions[bot]' }).Count -eq 1) 'REPIN_HOSTED_EMPTY_PLAN: a hosted check records its authenticated viewer even when there are no eligible builds or PR writes'

        foreach ($stage in 'BEFORE_COMMENT', 'BEFORE_CLOSE') {
            Add-FixturePull 514 'agentbroker-repin/claude-code-2.1.6-cccccccccccc'
            Add-FixturePull 515 'agentbroker-repin/claude-code-2.1.7-dddddddddddd'
            $fixture.Events.Clear()
            if ($stage -ceq 'BEFORE_COMMENT') { $fixture.UnmarkWhenListingComments = 514 }
            else { $fixture.SuccessorUnmarkedOnComment = 514 }
            $null = Open-PlannedPullRequests $scratch @($plan)
            $expected = if ($stage -ceq 'BEFORE_COMMENT') { 'comment 515,close 515' } else { 'comment 514,comment 515,close 515' }
            Assert (($fixture.Events -join ',') -ceq $expected -and $fixture.Pulls['514'].state -ceq 'open' -and
                $fixture.Pulls['515'].state -ceq 'closed') ("REPIN_TARGET_MARKER_$stage" + ': a target withdrawn during cleanup stays open while the next marked draft is linked and closed')
            $fixture.UnmarkWhenListingComments = $fixture.SuccessorUnmarkedOnComment = 0
        }

        $fixture.Pulls.Clear()
        $fixture.Events.Clear()
        Add-FixturePull 521 'agentbroker-repin/claude-code-2.1.4-aaaaaaaaaaaa'
        Add-FixturePull 522 'agentbroker-repin/claude-code-2.1.5-bbbbbbbbbbbb'
        Add-FixturePull 523 'agentbroker-repin/claude-code-2.1.6-cccccccccccc'
        Add-FixturePull 524 $newBranch
        foreach ($id in '521', '522', '523') {
            $successor = if ($id -ceq '521') { 499 } else { 524 }
            $fixture.Comments[$id].Add(@{ user = $fixture.Actor; created_at = '2030-01-02T12:00:00Z'
                body = "Superseded by #$successor, the newer claude-code re-pin draft." })
            $reopened = @{ '521' = '2030-01-02T12:00:01Z'; '522' = '2030-01-02T12:00:00Z'; '523' = '2030-01-02T11:59:59Z' }
            $fixture.IssueEvents[$id].Add(@{ event = 'reopened'; created_at = $reopened[$id]; actor = @{ type = 'User'; login = 'maintainer' } })
        }
        $null = Open-PlannedPullRequests $scratch @($plan)
        Assert (($fixture.Events -join ',') -ceq 'close 523' -and $fixture.Pulls['521'].state -ceq 'open' -and
            $fixture.Pulls['522'].state -ceq 'open' -and $fixture.Pulls['523'].state -ceq 'closed' -and
            $fixture.Comments['521'].Count -eq 1 -and $fixture.Comments['522'].Count -eq 1 -and
            $fixture.Comments['523'].Count -eq 1) 'REPIN_REOPEN_HISTORY: a later or simultaneous reopen protects the draft across successors while an earlier reopen permits a comment-free retry'
        Add-FixturePull 525 'agentbroker-repin/claude-code-2.1.5-eeeeeeeeeeee'
        $fixture.Events.Clear()
        $fixture.ReopenOnComment = 525
        $null = Open-PlannedPullRequests $scratch @($plan)
        Assert (($fixture.Events -join ',') -ceq 'comment 525' -and $fixture.Pulls['525'].state -ceq 'open' -and
            $fixture.IssueEvents['525'].Count -eq 1) 'REPIN_REOPEN_DURING_COMMENT: a reopen observed after posting the link prevents closure'
        $fixture.ReopenOnComment = 0

        $fixture.Pulls.Clear()
        $fixture.Events.Clear()
        Add-FixturePull 526 'agentbroker-repin/claude-code-2.1.5-eeeeeeeeeeee'
        Add-FixturePull 527 $newBranch
        $fixture.HideComments = 526
        $failure = ''
        try { $null = Open-PlannedPullRequests $scratch @($plan) } catch { $failure = $_.Exception.Message }
        $held = ($fixture.Events -join ',') -ceq 'comment 526' -and $fixture.Pulls['526'].state -ceq 'open'
        $fixture.HideComments = 0
        $fixture.Events.Clear()
        $null = Open-PlannedPullRequests $scratch @($plan)
        Assert ($held -and $failure.Contains('Could not confirm the supersession comment') -and $failure.Contains('#526') -and
            ($fixture.Events -join ',') -ceq 'close 526' -and $fixture.Comments['526'].Count -eq 1) 'REPIN_UNCONFIRMED_COMMENT: an unconfirmed posted link leaves its draft open and a retry closes it once that same comment is visible'

        $fixture.Pulls.Clear()
        Add-FixturePull 531 $newBranch
        foreach ($read in 'VIEWER', 'JSON') {
            Add-FixturePull 532 'agentbroker-repin/claude-code-2.1.5-eeeeeeeeeeee'
            $fixture.Events.Clear()
            $fixture.NoticeOnApi = if ($read -ceq 'VIEWER') { 'graphql' } else { "repos/$repository/pulls/531" }
            $fixture.NoticeCount = 0
            $failure = ''
            $diagnostics = @()
            try {
                # Discard success output before collecting errors so only stream 2 can satisfy the assertion.
                $diagnostics = @(& { Open-PlannedPullRequests $scratch @($plan) | Out-Null } 2>&1 | Where-Object {
                    $_ -is [System.Management.Automation.ErrorRecord] -and
                        $_.Exception.Message -ceq 'synthetic diagnostic on the error stream'
                })
            } catch { $failure = $_.Exception.Message }
            Assert (-not $failure -and $fixture.NoticeCount -gt 0 -and $diagnostics.Count -eq $fixture.NoticeCount -and
                ($fixture.Events -join ',') -ceq 'comment 532,close 532') ("REPIN_STDERR_$read" + ': a diagnostic reaches stderr while the machine-readable response stays valid')
        }
        $fixture.NoticeOnApi = ''

        # A valid sibling is still drafted whether an earlier cleanup came from a dedupe hit
        # or from a freshly created draft. Both original cleanup errors survive until the end.
        $fixture.Pulls.Clear()
        $fixture.Events.Clear()
        Add-FixturePull 541 $olderPlan.Branch
        Add-FixturePull 542 'agentbroker-repin/claude-code-2.1.4-aaaaaaaaaaaa'
        Add-FixturePull 543 'agentbroker-repin/codex-vscode-2.1.4-bbbbbbbbbbbb'
        $fixture.NextNumber = 550
        $fixture.FailClose = 542
        $fixture.FailComment = 543
        $failure = ''
        try { $null = Open-PlannedPullRequests $scratch @($olderPlan, $codexPlan) } catch { $failure = $_.Exception.Message }
        Assert ($failure.Contains($olderPlan.Id) -and $failure.Contains($codexPlan.Id) -and
            [regex]::Matches($failure, 'gh pr failed').Count -eq 2 -and ($fixture.Events -join ',') -ceq 'comment 542,create 550' -and
            $fixture.Pulls['542'].state -ceq 'open' -and $fixture.Pulls['543'].state -ceq 'open' -and
            $fixture.Pulls['550'].head.ref -ceq $codexPlan.Branch) 'REPIN_DEFERRED_CLEANUP_FAILURES: a deduplicated build and a newly created build both report cleanup errors after drafting continues'
        $fixture.FailComment = $fixture.FailClose = 0
        $fixture.Events.Clear()
        $null = Open-PlannedPullRequests $scratch @($olderPlan, $codexPlan)
        Assert (($fixture.Events -join ',') -ceq 'close 542,comment 543,close 543' -and
            $fixture.Comments['542'].Count -eq 1 -and $fixture.Comments['543'].Count -eq 1) 'REPIN_DEFERRED_CLEANUP_RETRY: retry finishes both deferred closures without re-creating a draft or duplicating a posted comment'

        $fixture.Pulls.Clear()
        $fixture.Events.Clear()
        Add-FixturePull 551 'agentbroker-repin/claude-code-2.1.5-aaaaaaaaaaaa'
        Add-FixturePull 552 'agentbroker-repin/claude-code-2.1.7-bbbbbbbbbbbb'
        $invalid = $plan.PSObject.Copy()
        $invalid.Id = 'claude-code-2.1.5-aaaaaaaaaaaa'
        $invalid.Branch = $fixture.Pulls['552'].head.ref
        $invalidName = $plan.PSObject.Copy()
        $invalidName.Id = 'claude-code-2.1.8.9-dddddddddddd'
        $invalidName.Branch = 'agentbroker-repin/' + $invalidName.Id
        $fixture.NextNumber = 553
        $before = $fixture.HistoryQueries
        $failure = ''
        $missingBranch = [pscustomobject]@{ Id = 'claude-code-2.1.1-aaaaaaaaaaaa' }
        try { $null = Open-PlannedPullRequests $scratch @($missingBranch, $invalidName, $invalid, $plan) } catch { $failure = $_.Exception.Message }
        Assert ($failure.Contains('Invalid re-pin build branch') -and $failure.Contains($invalid.Branch) -and $failure.Contains($invalidName.Branch) -and
            $failure.Contains($missingBranch.Id) -and
            ($fixture.Events -join ',') -ceq 'create 553' -and $fixture.HistoryQueries -eq ($before + 2) -and
            $fixture.Pulls['551'].state -ceq 'open' -and $fixture.Pulls['552'].state -ceq 'open' -and
            $fixture.Pulls['553'].head.ref -ceq $newBranch) 'REPIN_INVALID_PLAN_SIBLINGS: invalid plans report their branches and preserve both identifiable eligible builds while the valid sibling is drafted'

        # Preview both a dedupe hit and a not-yet-created successor; the mock records every PR write.
        $fixture.Pulls.Clear()
        $fixture.Events.Clear()
        Add-FixturePull 561 'agentbroker-repin/claude-code-2.1.4-aaaaaaaaaaaa'
        Add-FixturePull 562 'agentbroker-repin/claude-code-2.1.6-bbbbbbbbbbbb' 'Historical'
        Add-FixturePull 563 $newBranch
        $DryRun = $true
        $env:GH_TOKEN = 'synthetic-offline-fixture'
        $detaches = $fixture.Detaches
        $output = @(Open-PlannedPullRequests $scratch @($plan) 6>&1)
        $preview = @($output | Where-Object { "$_".StartsWith('DRY-RUN: would close re-pin draft #') })
        Assert ($preview.Count -eq 1 -and "$($preview[0])".StartsWith('DRY-RUN: would close re-pin draft #561') -and
            "$($preview[0])".Contains('#563') -and $fixture.Events.Count -eq 0 -and $fixture.Pulls['561'].state -ceq 'open') 'REPIN_PREVIEW_EXISTING: dry-run names the eligible target and existing successor and performs no PR writes'
        $fixture.Pulls.Remove('563')
        $output = @(Open-PlannedPullRequests $scratch @($plan) 6>&1)
        $preview = @($output | Where-Object { "$_".StartsWith('DRY-RUN: would close re-pin draft #') })
        Assert ($preview.Count -eq 1 -and "$($preview[0])".StartsWith('DRY-RUN: would close re-pin draft #561') -and
            "$($preview[0])".Contains($newBranch) -and $fixture.Events.Count -eq 0 -and $fixture.Detaches -eq $detaches -and
            $fixture.Pulls['561'].state -ceq 'open' -and $fixture.Pulls['562'].state -ceq 'open') 'REPIN_PREVIEW_PLANNED: dry-run names the not-yet-created successor branch and leaves all drafts and the checkout alone'
        $output = @(Open-PlannedPullRequests $scratch @($plan, $olderPlan) 6>&1)
        $preview = @($output | Where-Object { "$_".StartsWith('DRY-RUN: would close re-pin draft #') })
        Assert ($preview.Count -eq 1 -and "$($preview[0])".StartsWith('DRY-RUN: would close re-pin draft #561') -and
            "$($preview[0])".Contains($olderPlan.Branch) -and $fixture.Events.Count -eq 0) 'REPIN_PREVIEW_ONCE: two planned successors identify the first closure of an older draft exactly once'
        $DryRun = $false

        $env:GITHUB_WORKFLOW_REF = "$repository/.github/workflows/fixture-$($env:GH_TOKEN)-%preview.yml@refs/heads/master"
        $output = @(Open-PlannedPullRequests $scratch @($plan) 6>&1)
        $warnings = @($output | Where-Object { "$_".StartsWith('::warning::') })
        Assert ($warnings.Count -eq 1 -and "$($warnings[0])".Contains("$repository/.github/workflows/fixture-") -and
            "$($warnings[0])".Contains('-%25preview.yml') -and
            -not "$($warnings[0])".Contains($env:GH_TOKEN) -and ($fixture.Events -join ',') -like 'create *' -and
            $fixture.Pulls['561'].state -ceq 'open') 'REPIN_HOSTED_WARNING_DATA: a hosted warning redacts credentials, escapes the observed reference, and leaves ordinary drafting available'

        $env:GITHUB_WORKFLOW_REF = $workflowRef
        $OutputDirectory = Join-Path $scratch 'mixed-results'
        [void][IO.Directory]::CreateDirectory($OutputDirectory)
        $extension = 'anthropic.claude-code-2.1.9@win32-x64.vsix'
        $document = @{
            pullRequests = @($plan, $codexPlan)
            results = @(
                @{ package = 'claude-code-win32-x64-2.1.10.tgz'; verdict = 'DRAFT FOR REVIEW'; eligible = $true }
                @{ package = $extension; verdict = 'ERROR'; eligible = $false; error = 'fixture read failed' }
                @{ package = 'openai.chatgpt-3.0.0@win32-x64.vsix'; verdict = 'DRAFT FOR REVIEW'; eligible = $true }
            )
        }
        [IO.File]::WriteAllText((Join-Path $OutputDirectory 'results.json'), ($document | ConvertTo-Json -Depth 6))
        foreach ($mode in 'DRAFT', 'PREVIEW') {
            $DryRun = $mode -ceq 'PREVIEW'
            $fixture.Pulls.Clear()
            $fixture.Events.Clear()
            Add-FixturePull 571 $olderPlan.Branch
            Add-FixturePull 572 'agentbroker-repin/codex-vscode-2.9.0-bbbbbbbbbbbb'
            Add-FixturePull 573 $codexPlan.Branch
            $fixture.NextNumber = 574
            $output = [Collections.Generic.List[string]]::new()
            $failure = ''
            try { Invoke-PullRequestPhase 6>&1 | ForEach-Object { $output.Add([string]$_) } }
            catch { $failure = $_.Exception.Message }
            $warnings = @($output | Where-Object { $_.StartsWith('::warning::Re-pin draft cleanup skipped') })
            $reported = $warnings.Count -eq 1 -and $warnings[0].Contains($extension) -and
                $failure -ceq "Could not check: $extension (fixture read failed)" -and
                $output.Contains('Re-pin cleanup authenticated viewer: github-actions[bot]')
            $held = $fixture.Pulls['571'].state -ceq 'open' -and $fixture.Pulls['572'].state -ceq 'open' -and
                $fixture.Comments['571'].Count -eq 0 -and $fixture.Comments['572'].Count -eq 0
            if ($DryRun) {
                $closures = @($output | Where-Object { $_.StartsWith('DRY-RUN: would close re-pin draft #') })
                $creation = @($output | Where-Object { $_.StartsWith('DRY-RUN: gh pr create ') -and $_.Contains($newBranch) })
                Assert ($reported -and $held -and $closures.Count -eq 0 -and $creation.Count -eq 1 -and
                    $fixture.Events.Count -eq 0) 'REPIN_HELPER_ERROR_PREVIEW: a failed extension check names the build and previews eligible drafting without predicting closures for either product'
            } else {
                Assert ($reported -and $held -and ($fixture.Events -join ',') -ceq 'create 574' -and
                    $fixture.Pulls['574'].draft -and $fixture.Pulls['574'].head.ref -ceq $newBranch -and
                    $fixture.Pulls['573'].state -ceq 'open') 'REPIN_HELPER_ERROR_DRAFT: a failed extension check names the build, preserves older drafts of both products, and reports the error after drafting the eligible CLI'
            }
        }
    }
    finally {
        $env:GITHUB_WORKFLOW_REF = $workflowBefore
        $env:GITHUB_ACTIONS = $actionsBefore
        $env:GH_TOKEN = $tokenBefore
        $script:RepoRoot = $repoBefore
        if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($scratch)) -cne $parent) { throw 'Re-pin fixture cleanup scope mismatch.' }
        if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
    }
}
