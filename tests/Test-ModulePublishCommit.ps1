#requires -Version 5
param([string]$RepoRoot = (Split-Path -Parent $PSScriptRoot), [string]$SuiteDirectoryName)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'ModuleCommitFixture.ps1')

$source = Join-Path $RepoRoot 'packaging\New-ModulePublish.ps1'
$tokens = $null; $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($source, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw 'MODULE_COMMIT_SOURCE: publisher source does not parse.' }
foreach ($name in @('Invoke-Git', 'Invoke-ModulePayloadCommit', 'Get-UncommittedPayloadPaths')) {
    $functions = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true))
    if ($functions.Count -ne 1) { throw 'MODULE_COMMIT_SOURCE: expected one publisher function.' }
    . ([scriptblock]::Create($functions[0].Extent.Text))
}
$fixture = New-ModuleCommitFixture -SuiteDirectoryName $SuiteDirectoryName
$parent = [IO.Path]::GetDirectoryName($fixture)
$checks = 0
$checksFailed = $false
$gitEnvironment = @{}
$callerCeiling = $env:GIT_CEILING_DIRECTORIES
try {
    # Git hooks can export a repository or index that overrides -C. Clear Git's own list of local variables
    # before querying the outer checkout. Without a ceiling, a missing inner .git would discover that checkout.
    $env:GIT_CEILING_DIRECTORIES = $parent
    $localGitVariables = @(Invoke-Git @('rev-parse', '--local-env-vars') 'read Git repository environment')
    if ($localGitVariables -cnotcontains 'GIT_DIR') { throw 'MODULE_COMMIT_GIT_ROOT: cannot isolate Git environment.' }
    foreach ($name in $localGitVariables) {
        $value = [Environment]::GetEnvironmentVariable($name)
        if ($null -ne $value) {
            $gitEnvironment[$name] = $value
            Microsoft.PowerShell.Management\Remove-Item -LiteralPath ('Env:' + $name)
        }
    }
    $checkout = Split-Path -Parent $PSScriptRoot
    $null = Invoke-Git @('-C', $checkout, 'check-ignore', '-q', '--', $fixture) 'MODULE_COMMIT_GIT_IGNORE: require the checkout to ignore the fixture'
    $null = Invoke-Git @('-C', $fixture, 'init', '-q') 'initialize synthetic repository'
    if (-not [IO.Directory]::Exists((Join-Path $fixture '.git'))) { throw 'MODULE_COMMIT_GIT_METADATA: expected a private .git directory.' }
    $top = Invoke-Git @('-C', $fixture, 'rev-parse', '--show-toplevel') 'resolve synthetic repository'
    if ([IO.Path]::GetFullPath([string]$top) -ine $fixture) { throw 'MODULE_COMMIT_GIT_TOPLEVEL: Git resolved outside the fixture.' }
    [void][IO.Directory]::CreateDirectory((Join-Path $fixture 'modules-dist'))
    $null = Invoke-Git @('-C', $fixture, 'config', 'user.name', 'bigfnj') 'configure synthetic identity'
    $null = Invoke-Git @('-C', $fixture, 'config', 'user.email', 'bigfnj@users.noreply.github.com') 'configure synthetic identity'
    [IO.File]::WriteAllText((Join-Path $fixture 'modules-dist/broker.zip'), 'synthetic baseline')
    [IO.File]::WriteAllText((Join-Path $fixture 'modules-dist/modules.json'), '{}')
    [IO.File]::WriteAllText((Join-Path $fixture 'foreign.txt'), 'foreign baseline')
    $null = Invoke-Git @('-C', $fixture, 'add', '--', 'modules-dist/broker.zip', 'modules-dist/modules.json', 'foreign.txt') 'stage baseline'
    $null = Invoke-Git @('-C', $fixture, 'commit', '-q', '-m', 'synthetic baseline') 'commit baseline'
    [IO.File]::WriteAllText((Join-Path $fixture 'modules-dist/broker.zip'), 'synthetic changed payload')
    [IO.File]::WriteAllText((Join-Path $fixture 'foreign.txt'), 'foreign staged work')
    $null = Invoke-Git @('-C', $fixture, 'add', '--', 'foreign.txt') 'stage unrelated work'
    $foreignBefore = Invoke-Git @('-C', $fixture, 'rev-parse', ':foreign.txt') 'read unrelated staged blob'
    $committed = Invoke-ModulePayloadCommit $fixture 'modules-dist/broker.zip' 'synthetic payload publication' 'synthetic runtime body'
    $paths = @(Invoke-Git @('-C', $fixture, 'diff-tree', '--no-commit-id', '--name-only', '-r', 'HEAD') 'read payload commit paths')
    if (-not $committed -or $paths.Count -ne 1 -or $paths[0] -cne 'modules-dist/broker.zip') { throw 'MODULE_COMMIT_OWNS_PATHS: the payload commit included another path.' }
    $checks++
    $foreignAfter = Invoke-Git @('-C', $fixture, 'rev-parse', ':foreign.txt') 'reread unrelated staged blob'
    $staged = @(Invoke-Git @('-C', $fixture, 'diff', '--cached', '--name-only') 'read remaining index')
    if ([string]$foreignBefore -cne [string]$foreignAfter -or $staged.Count -ne 1 -or $staged[0] -cne 'foreign.txt') { throw 'MODULE_COMMIT_PRESERVES_INDEX: unrelated staged work changed.' }
    $checks++
    $head = Invoke-Git @('-C', $fixture, 'rev-parse', 'HEAD') 'read head'
    $repeated = $true; $repeatSucceeded = $false
    try { $repeated = Invoke-ModulePayloadCommit $fixture 'modules-dist/broker.zip' 'synthetic repeated publication' 'synthetic body'; $repeatSucceeded = $true } catch { }
    $after = Invoke-Git @('-C', $fixture, 'rev-parse', 'HEAD') 'reread head'
    if (-not $repeatSucceeded -or $repeated -or [string]$head -cne [string]$after) { throw 'MODULE_COMMIT_NOOP: an unchanged payload must continue without a commit.' }
    $checks++
    # THE CATALOG GUARD (codexA F-A5): a manual publish may go on to the catalog only when the ZIP AND modules.json are
    # committed, since the catalog copies the manifest's name and description. The ZIP is clean here and foreign.txt is
    # still staged: unrelated staged work alone must not stop it; a metadata-only manifest edit, unstaged or staged, must.
    $clean = @(Get-UncommittedPayloadPaths $fixture 'modules-dist/broker.zip')
    if ($clean.Count -ne 0) { throw ('MODULE_COMMIT_GUARD_UNRELATED: unrelated staged work stopped the catalog: ' + ($clean -join ', ')) }
    $checks++
    $manifest = Join-Path $fixture 'modules-dist/modules.json'
    [IO.File]::WriteAllText($manifest, '{"desc":"a revised description"}')
    $unstaged = @(Get-UncommittedPayloadPaths $fixture 'modules-dist/broker.zip')
    $null = Invoke-Git @('-C', $fixture, 'add', '--', 'modules-dist/modules.json') 'stage the manifest edit'
    $staged = @(Get-UncommittedPayloadPaths $fixture 'modules-dist/broker.zip')
    [IO.File]::WriteAllText($manifest, '{}')
    $null = Invoke-Git @('-C', $fixture, 'add', '--', 'modules-dist/modules.json') 'restore the manifest'
    if ($unstaged.Count -ne 1 -or $staged.Count -ne 1) {
        throw ('MODULE_COMMIT_GUARD_MANIFEST: a metadata-only modules.json edit did not stop the catalog (unstaged ' +
               $unstaged.Count + ', staged ' + $staged.Count + ' path(s) reported).')
    }
    $checks++
    $restored = @(Get-UncommittedPayloadPaths $fixture 'modules-dist/broker.zip')
    if ($restored.Count -ne 0) { throw 'MODULE_COMMIT_GUARD_RESTORED: the restored manifest still reads as uncommitted.' }
    $checks++
    # THE CALLER, NOT ONLY THE FUNCTION (Codex A's review of 1e8527b1). Every call above wraps the function in @(...), which
    # hid the publisher's own unwrapped assignment: a function's output is unrolled, so none or one path reached the
    # caller as $null or a lone string and its $status.Count threw under the publisher's StrictMode Latest, on a clean
    # publish too. The publisher's actual guard (its $status assignment and the if after it, taken from the AST) runs in a
    # child of THIS edition under StrictMode Latest with 0, 1 and 2 uncommitted paths: 0 must go on (exit 0), 1 and 2 must
    # stop before the catalog (exit 3). Nothing is published: the child holds the two git helpers and the guard alone.
    $assignments = @($ast.FindAll({ param($node)
        $node -is [Management.Automation.Language.AssignmentStatementAst] -and
        $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and $node.Left.VariablePath.UserPath -ceq 'status' -and
        @($node.Right.FindAll({ param($inner) $inner -is [Management.Automation.Language.CommandAst] -and
            $inner.GetCommandName() -ceq 'Get-UncommittedPayloadPaths' }, $true)).Count -eq 1 }, $true))
    if ($assignments.Count -ne 1) { throw 'MODULE_COMMIT_SOURCE: expected one publisher guard assignment.' }
    $siblings = @($assignments[0].Parent.Statements)
    $at = [array]::IndexOf($siblings, $assignments[0])
    $guard = if ($at -ge 0 -and $at + 1 -lt $siblings.Count) { $siblings[$at + 1] } else { $null }
    if ($guard -isnot [Management.Automation.Language.IfStatementAst] -or $guard.Clauses[0].Item1.Extent.Text -cnotmatch '\$status\.Count') {
        throw 'MODULE_COMMIT_SOURCE: the publisher guard assignment is not followed by its $status.Count test.'
    }
    $helpers = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
        ($node.Name -ceq 'Invoke-Git' -or $node.Name -ceq 'Get-UncommittedPayloadPaths') }, $true) | ForEach-Object { $_.Extent.Text })
    $callerDirectory = Join-Path $fixture 'caller-check'
    [void][IO.Directory]::CreateDirectory($callerDirectory)
    $callerScript = Join-Path $callerDirectory 'guard.ps1'
    [IO.File]::WriteAllText($callerScript, ("`$ErrorActionPreference = 'Stop'`r`nSet-StrictMode -Version Latest`r`n" + ($helpers -join "`r`n") +
        "`r`n`$repoRoot = '" + $fixture.Replace("'", "''") + "'`r`n`$zipRelPath = 'modules-dist/broker.zip'`r`n" +
        "`$moduleId = 'broker'`r`n`$version = '1.0.0'`r`n" + $assignments[0].Extent.Text + "`r`n" + $guard.Extent.Text + "`r`nexit 0`r`n"),
        (New-Object Text.UTF8Encoding($true)))
    $edition = (Get-Process -Id $PID).Path
    $zip = Join-Path $fixture 'modules-dist/broker.zip'
    $zipCommitted = [IO.File]::ReadAllText($zip)
    $outcomes = @()
    foreach ($dirty in @(0, 1, 2)) {
        if ($dirty -ge 1) { [IO.File]::WriteAllText($manifest, '{"desc":"a caller-check description"}') }
        if ($dirty -ge 2) { [IO.File]::WriteAllText($zip, 'synthetic caller-check payload') }
        # Continue around the child: under Windows PowerShell 5.1 and Stop, a child's stderr line (the mutant's throw)
        # would end this script as a NativeCommandError before its exit code was read.
        $previous = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try { $null = & $edition -NoProfile -ExecutionPolicy Bypass -File $callerScript 2>&1 }
        finally { $ErrorActionPreference = $previous }
        $outcomes +=[pscustomobject]@{ Dirty = $dirty; Exit = $LASTEXITCODE; Expected = $(if ($dirty -eq 0) { 0 } else { 3 }) }
    }
    [IO.File]::WriteAllText($manifest, '{}')
    [IO.File]::WriteAllText($zip, $zipCommitted)
    $wrongExits = @($outcomes | Where-Object { $_.Exit -ne $_.Expected })
    if ($wrongExits.Count -ne 0) {
        throw ('MODULE_COMMIT_CALLER_GUARD: the publisher''s own guard under StrictMode Latest exited ' +
               (($outcomes | ForEach-Object { "$($_.Exit) for $($_.Dirty) uncommitted path(s) (expected $($_.Expected))" }) -join ', ') + '.')
    }
    $checks++
    if (@(Get-UncommittedPayloadPaths $fixture 'modules-dist/broker.zip').Count -ne 0) { throw 'MODULE_COMMIT_CALLER_RESTORED: the caller check left the payload uncommitted.' }
    $checks++

    # Release a real non-shareable handle only once cleanup has encountered the sharing violation.
    # This avoids guessing how long a child needs to keep the file open on a loaded machine.
    $retryFixture = Join-Path $fixture ('dac-module-commit-' + [guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($retryFixture)
    $held = [IO.File]::Open((Join-Path $retryFixture 'held'), 'CreateNew', 'Write', 'None')
    try {
        $retryCount = [ref]0
        $removed = & {
            function Start-Sleep([int]$Milliseconds) {
                $retryCount.Value++
                $held.Dispose()
                Microsoft.PowerShell.Utility\Start-Sleep -Milliseconds $Milliseconds
            }
            Remove-ModuleCommitFixture $retryFixture $fixture
        }
        if (-not $removed -or (Test-Path -LiteralPath $retryFixture)) {
            throw 'MODULE_COMMIT_CLEANUP_RETRY: expected a retry followed by removal of the fixture.'
        }
        if ($retryCount.Value -lt 1) { throw 'MODULE_COMMIT_CLEANUP_RETRY_WITNESS: the file was removed without a retry.' }
        $checks++
    } finally { $held.Dispose() }

    # An ownership refusal happens before deletion and must never enter the retry loop.
    $refusal = $null
    try {
        & {
            function Start-Sleep([int]$Milliseconds) { throw 'Unexpected retry of an ownership refusal.' }
            $null = Remove-ModuleCommitFixture $retryFixture $parent
        }
    } catch { $refusal = $_.Exception.Message }
    if ($refusal -cne 'OwnedTestTree.ps1: owned_test_parent_mismatch') {
        throw 'MODULE_COMMIT_CLEANUP_SCOPE: a wrong parent must be refused immediately.'
    }
    $checks++
} catch {
    $checksFailed = $true
    throw
} finally {
    $env:GIT_CEILING_DIRECTORIES = $callerCeiling
    foreach ($entry in $gitEnvironment.GetEnumerator()) { [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value) }
    Complete-ModuleCommitFixture $fixture $parent $checksFailed
}
Write-Output ('SUMMARY: Test-ModulePublishCommit passed ' + $checks + ' checks.')
