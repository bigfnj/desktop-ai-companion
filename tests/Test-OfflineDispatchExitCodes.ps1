#requires -Version 5.1
# Exercise the real success endings without recursively running the full dispatch suite.
$ErrorActionPreference = 'Stop'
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
exit 0
