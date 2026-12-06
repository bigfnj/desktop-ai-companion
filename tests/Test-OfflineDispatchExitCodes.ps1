#requires -Version 5.1
# Exercise the real success endings without recursively running the full dispatch suite.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'HarnessOutput.ps1')

# Run each caller's actual invocation against a child that can print a verdict and exit independently.
$nestedChecks = 0
$routes = @(
    @{ Caller = 'Test-HarnessOutputContracts.ps1'; Child = 'Test-ModuleAssertionContracts.ps1'; Summary = 'ModuleAssertionChecks' }
    @{ Caller = 'Test-OfflineScriptCheckDispatch.ps1'; Child = 'Test-OfflineDispatchExitCodes.ps1'; Summary = 'OfflineDispatchExitCodeChecks' }
)
$directory = Join-Path ([IO.Path]::GetTempPath()) ('nested-suite-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($directory)
$driver = Join-Path $directory 'caller.ps1'
try {
    foreach ($route in $routes) {
        $errors = $null
        $syntax = [Management.Automation.Language.Parser]::ParseFile(
            (Join-Path $PSScriptRoot $route.Caller), [ref]$null, [ref]$errors)
        if ($errors.Count) { throw $errors[0] }
        $references = @($syntax.FindAll({ param($node)
            $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Join-Path' -and
                $node.CommandElements.Count -eq 3 -and $node.CommandElements[1].Extent.Text -ceq '$PSScriptRoot' -and
                $node.CommandElements[2] -is [Management.Automation.Language.StringConstantExpressionAst] -and
                $node.CommandElements[2].Value -ceq $route.Child
        }, $true))
        if ($references.Count -ne 1) { throw "Expected one nested call to $($route.Child) in $($route.Caller)." }
        $statement = $references[0]
        while ($null -ne $statement.Parent -and $statement.Parent -isnot [Management.Automation.Language.NamedBlockAst] -and
               $statement.Parent -isnot [Management.Automation.Language.StatementBlockAst]) { $statement = $statement.Parent }
        if ($null -eq $statement.Parent) { throw "Cannot locate the nested call statement in $($route.Caller)." }
        [IO.File]::WriteAllText($driver, $statement.Extent.Text)
        [IO.File]::WriteAllText((Join-Path $directory $route.Child), '$nestedLines; if ($null -ne $nestedCode) { exit $nestedCode }')
        $good = $route.Summary + '=1'
        $bad = $route.Summary + '=0'
        $samples = @(
            @{ Name = 'passing'; Code = 0; Lines = @($good) }
            @{ Name = 'nonzero'; Code = 7; Lines = @($good) }
            @{ Name = 'no explicit exit'; Code = $null; Lines = @($good) }
            @{ Name = 'missing'; Code = 0; Lines = @() }
            @{ Name = 'zero count'; Code = 0; Lines = @($bad) }
            @{ Name = 'duplicate'; Code = 0; Lines = @($good, $good) }
            @{ Name = 'mixed'; Code = 0; Lines = @($good, $bad) }
        )
        foreach ($sample in $samples) {
            $nestedLines = @('nested diagnostic') + $sample.Lines
            $nestedCode = $sample.Code
            $global:LASTEXITCODE = 13
            $failure = ''
            try { $reported = @(& $driver) } catch { $failure = $_.Exception.Message }
            if ($sample.Name -ceq 'passing') {
                if ($failure -or ($reported -join '|') -cne ($nestedLines -join '|')) {
                    throw "Nested passing output was lost in $($route.Caller): $failure"
                }
            }
            elseif (-not $failure.StartsWith(('HarnessOutput.ps1: ' + $route.Child + ' '), [StringComparison]::Ordinal)) {
                throw "NESTED_SUITE_VERDICT: $($route.Caller) failed to reject $($sample.Name) for $($route.Child)."
            }
            $nestedChecks++
        }
    }
}
finally {
    foreach ($route in $routes) { [IO.File]::Delete((Join-Path $directory $route.Child)) }
    [IO.File]::Delete($driver)
    [IO.Directory]::Delete($directory)
}

$shell = (Get-Process -Id $PID).Path
$cases = [ordered]@{
    'Test-OfflineScriptCheckDispatch.ps1' = 'OfflineDispatchChecks'
    'Test-BuildSdkPin.ps1'                = 'BuildSdkPinChecks'
    'Test-HarnessOutputContracts.ps1'     = 'HarnessOutputChecks'
    'Test-ReleaseNotesRefresh.ps1'        = 'ReleaseNotesChecks'
}
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('dispatch-exit-' + [guid]::NewGuid().ToString('N') + '.ps1')
$wrapper = "& '" + $fixture.Replace("'", "''") + "'; exit " + '$LASTEXITCODE'
try {
    foreach ($name in $cases.Keys) {
        $summary = $cases[$name]
        $source = [IO.File]::ReadAllText((Join-Path $PSScriptRoot $name))
        $start = [regex]::Matches($source, ('(?m)^Write-Output [^\r\n]*' + $summary + '='))
        if ($start.Count -ne 1) { throw "Expected one $summary success summary in $name." }
        $setup = @'
$count = $checks = 1
& $env:ComSpec /d /c 'exit 17'
if ($LASTEXITCODE -ne 17) { throw 'The fixture child did not return 17.' }
'@
        [IO.File]::WriteAllText($fixture, $setup + [Environment]::NewLine + $source.Substring($start[0].Index))
        $output = @(& $shell -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command $wrapper)
        $code = $LASTEXITCODE
        if ($output.Count -ne 1 -or $output[0] -cne "$summary=1") { throw "Missing or unexpected wrapper output for $name." }
        if ($code -ne 0) { throw "OFFLINE_WRAPPER_EXIT: $name forwarded exit $code." }
        Write-Output "PASS dispatch wrapper: $name"
    }
}
finally {
    [IO.File]::Delete($fixture)
}
Write-Output "OfflineDispatchExitCodeChecks=$($cases.Count + $nestedChecks)"
exit 0
