#requires -Version 5
param([string]$RepoRoot = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $RepoRoot 'packaging\ContentCatalogAssets.ps1')
Add-Type -TypeDefinition @'
using System;
using System.IO;
public sealed class CatalogClosedInputStream : Stream {
    public override bool CanRead { get { return false; } }
    public override bool CanSeek { get { return false; } }
    public override bool CanWrite { get { return true; } }
    public override long Length { get { return 0; } }
    public override long Position { get { return 0; } set { throw new NotSupportedException(); } }
    public override void Flush() { throw new IOException("synthetic_closed_input"); }
    public override void Write(byte[] buffer,int offset,int count) { throw new IOException("synthetic_closed_input"); }
    public override int Read(byte[] buffer,int offset,int count) { throw new NotSupportedException(); }
    public override long Seek(long offset,SeekOrigin origin) { throw new NotSupportedException(); }
    public override void SetLength(long value) { throw new NotSupportedException(); }
}
'@
$checks = 0
# Use the verifier's one-off call with real pipes before the two forced pipe orderings below.
& {
    $source = [scriptblock]::Create([IO.File]::ReadAllText((Join-Path $RepoRoot 'packaging\Test-ContentCatalogIntegrity.ps1')))
    $probe = @($source.Ast.EndBlock.Statements | Where-Object {
        $_ -is [Management.Automation.Language.TryStatementAst] -and $_.CatchClauses.Count -eq 1 -and
        $_.CatchClauses[0].Body.Statements.Count -eq 1 -and
        $_.CatchClauses[0].Body.Statements[0] -is [Management.Automation.Language.AssignmentStatementAst] -and
        $_.CatchClauses[0].Body.Statements[0].Left.Extent.Text -ceq '$deadThrew'
    })
    if ($probe.Count -ne 1) { throw 'CATALOG_DEAD_CHILD_DELAYED_EXIT: expected one verifier dead-child try/catch.' }

    # Preserve the verifier's live call and budget, substituting only the one-off command.
    # Record the budget too, in case the test runner is paused until after the child exits.
    $actualStart = ${function:Start-CatalogAssetBatch}
    $observed = @{ BudgetMs = 0 }
    function Start-CatalogAssetBatch([string]$RepoRoot, [string[]]$StallChild, [int]$TimeoutMs = 60000) {
        if (-not $StallChild) { throw 'Expected a one-off child for the verifier probe.' }
        $observed.BudgetMs = $TimeoutMs
        & $actualStart $RepoRoot $delayedChild $TimeoutMs
    }
    $childSource = @'
if (-not ([string][Console]::ReadLine()).EndsWith('HEAD:synthetic-delayed-exit', [StringComparison]::Ordinal)) { exit 2 }
[Threading.Thread]::Sleep(750)
[Console]::Error.WriteLine('catalog-delay-complete')
'@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($childSource))
    $delayedChild = @((Get-Process -Id $PID).Path, '-NoProfile', '-NonInteractive', '-EncodedCommand', $encoded)
    $repoRootForProbe = $RepoRoot
    $timeoutProbeRel = 'synthetic-delayed-exit'
    $timeoutProbeFull = 'synthetic-never-read'
    $stallBudgetMs = 500
    $deadThrew = ''
    . ([scriptblock]::Create($probe[0].Extent.Text))
    if ($observed.BudgetMs -lt 750 -or -not $deadThrew.Contains('closed its output before answering') -or
        -not $deadThrew.Contains('catalog-delay-complete') -or -not $deadThrew.Contains('Refusing to fall back') -or
        $deadThrew.Contains('did not return within')) {
        throw "CATALOG_DEAD_CHILD_DELAYED_EXIT: probe budget $($observed.BudgetMs) ms, refusal: $deadThrew"
    }
}
$checks++
$script:ActualCatalogStart = ${function:Start-CatalogAssetBatch}
$script:ExerciseReadEof = $false
function Start-CatalogAssetBatch([string]$RepoRoot, [string[]]$StallChild, [int]$TimeoutMs = 60000) {
    $batch = & $script:ActualCatalogStart $RepoRoot $StallChild $TimeoutMs
    if (-not $batch.Process.WaitForExit(2000)) { Close-CatalogAssetBatch $batch -Kill; throw 'CATALOG_DEAD_FIXTURE: child did not exit.' }
    # Model each deterministic ordering separately. Even after process exit a short native pipe
    # write can still succeed, so waiting for exit alone does not force the broken-input branch.
    $batch.Stdin.Dispose()
    $batch.Stdin = if ($script:ExerciseReadEof) { [IO.MemoryStream]::new() } else { [CatalogClosedInputStream]::new() }
    return $batch
}
try {
    foreach ($readEof in @($false, $true)) {
        $script:ExerciseReadEof = $readEof
        $message = ''
        try { $null = Get-CatalogAsset $RepoRoot 'synthetic-never-read' 'synthetic-never-read' 1000 @('cmd.exe', '/c', 'exit 1') }
        catch { $message = $_.Exception.Message }
        $expected = if ($readEof) { 'closed its output' } else { 'closed its input' }
        if (-not $message.Contains($expected) -or -not $message.Contains('Refusing to fall back') -or $message.Contains('did not return within')) {
            throw ('CATALOG_DEAD_CHILD_' + $(if ($readEof) { 'OUTPUT' } else { 'INPUT' }) + ': dead-child refusal did not identify the actual failed boundary: ' + $message)
        }
        $checks++
    }
} finally { Stop-CatalogAssetBatch }
Write-Output ('SUMMARY: Test-CatalogDeadChild passed ' + $checks + ' checks; owned children disposed.')
