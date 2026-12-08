#requires -Version 7
$ErrorActionPreference = 'Stop'
$commandPath = Join-Path (Split-Path $PSScriptRoot -Parent) 'tools/agentbroker/Invoke-AgentBrokerRepinCheck.ps1'
$ast = [System.Management.Automation.Language.Parser]::ParseFile($commandPath, [ref]$null, [ref]$null)
$helpContent = $ast.GetHelpContent()
$description = if ($helpContent) { [string]$helpContent.Description -replace '\s+', ' ' } else { '' }

$timing = "Reopening a marked draft at or after the bot's first supersession comment on that draft for the same product protects it from cleanup."
$build = 'Closing and reopening to trigger a build follows the same rule. A reopen before that comment leaves the draft eligible for cleanup.'
$label = 'REPIN_REOPEN_HELP: re-pin help names the supersession boundary for build-triggering reopens'
if (-not $description.Contains($timing) -or -not $description.Contains($build) -or
    $description.Contains('preserves unmarked and reopened drafts')) {
    throw "FAIL: $label"
}
Write-Output "PASS: $label"
