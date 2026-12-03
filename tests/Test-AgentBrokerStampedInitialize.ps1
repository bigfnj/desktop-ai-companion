<# Compare initialize over the three shipped transports with the accepted provenance receipt. #>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ZipPath,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$ExpectedZipSha256,
    [Parameter(Mandatory)][string]$AgentBrokerOutputReceipt,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$AgentBrokerOutputReceiptSha256
)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) {
    & pwsh -NoProfile -File $PSCommandPath -ZipPath $ZipPath -ExpectedZipSha256 $ExpectedZipSha256 -AgentBrokerOutputReceipt $AgentBrokerOutputReceipt -AgentBrokerOutputReceiptSha256 $AgentBrokerOutputReceiptSha256
    if ($LASTEXITCODE -ne 0) { throw "Stamped initialization failed in PowerShell 7 (exit $LASTEXITCODE)." }
    return
}
Set-StrictMode -Version Latest
$repo = Split-Path $PSScriptRoot -Parent
. (Join-Path $repo 'packaging\AgentBrokerReleaseProvenance.ps1') -Mode Library
$receiptPath = (Resolve-Path -LiteralPath $AgentBrokerOutputReceipt).Path
$receipt = Test-AgentBrokerReleaseOutput $receiptPath $AgentBrokerOutputReceiptSha256.ToUpperInvariant() (Get-ABPCanonicalPayloadRoot)
$sourceZip = (Resolve-Path -LiteralPath $ZipPath).Path
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$owned = Join-Path $tempRoot ('agentbroker-stamped-init-' + [guid]::NewGuid().ToString('N'))
$data = Join-Path $owned 'data'
$payload = Join-Path $owned 'payload'
$workerExe = Join-Path $payload 'worker\AgentBroker.Worker.exe'
$children = [Collections.Generic.List[Diagnostics.Process]]::new()
$timeout = [TimeSpan]::FromSeconds(15)
$request = @{
    jsonrpc = '2.0'; id = 1; method = 'initialize'
    params = @{ protocolVersion = '2025-11-25'; capabilities = @{}; clientInfo = @{name='Stamped initialize test'; version='1'} }
} | ConvertTo-Json -Depth 5 -Compress

function Start-OwnedWorker([string[]]$Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new($workerExe)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $start.WorkingDirectory = $owned
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Environment['DESKTOP_AI_COMPANION_DATA_ROOT'] = $data
    $start.Environment['DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT'] = '1'
    $start.Environment['TEMP'] = $owned
    $start.Environment['TMP'] = $owned
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $child = [Diagnostics.Process]::Start($start)
    $children.Add($child)
    $null = $child.StandardError.ReadToEndAsync()
    return $child
}

function Read-WorkerReady([Diagnostics.Process]$Process) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed -lt $timeout) {
        $remaining = $timeout - $clock.Elapsed
        if ($remaining -le [TimeSpan]::Zero) { break }
        $line = $Process.StandardOutput.ReadLineAsync().WaitAsync($remaining).GetAwaiter().GetResult()
        if ($null -eq $line) { throw 'The private worker exited before readiness.' }
        if ($line.StartsWith('{')) {
            $event = $line | ConvertFrom-Json -AsHashtable
            if ($event['ready']) { return $event }
        }
    }
    throw 'The private worker did not report readiness before the deadline.'
}

function Read-BridgeInitialize([string]$Mode) {
    $bridge = Start-OwnedWorker @($Mode, '--data', $data)
    $bridge.StandardInput.WriteLine($request)
    $bridge.StandardInput.Flush()
    $line = $bridge.StandardOutput.ReadLineAsync().WaitAsync($timeout).GetAwaiter().GetResult()
    $bridge.StandardInput.Close()
    if (!$line) { throw "$Mode returned no initialize response." }
    return ($line | ConvertFrom-Json -AsHashtable)
}

function Read-HttpInitialize([string]$Uri) {
    $response = Invoke-WebRequest -NoProxy -TimeoutSec 15 -Uri $Uri -Method Post -Headers @{Accept='application/json, text/event-stream'} -ContentType 'application/json' -Body $request
    $body = [string]$response.Content
    if ($response.Headers['Content-Type'] -match 'text/event-stream') {
        $lines = [regex]::Split($body, '\r?\n')
        $body = ($lines | Where-Object { $_.StartsWith('data: ') } | ForEach-Object { $_.Substring(6) }) -join [Environment]::NewLine
    }
    return ($body | ConvertFrom-Json -AsHashtable)
}

function Remove-OwnedIdentity($Ready) {
    $state = Join-Path $data 'store\broker-state.json'
    if (!$Ready -and (Test-Path -LiteralPath $state -PathType Leaf)) {
        $Ready = Get-Content -Raw -LiteralPath $state | ConvertFrom-Json -AsHashtable
    }
    if (!$Ready -or !$Ready['brokerId']) { return }
    $brokerId = [guid]$Ready['brokerId']
    # BrokerIdentity.KeyNameFor binds the CNG name to this broker ID and full private data directory.
    $pathBytes = [Text.Encoding]::UTF8.GetBytes($data.ToUpperInvariant())
    $directoryId = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($pathBytes)).Substring(0,16)
    $name = 'AgentBroker.v1.' + $brokerId.ToString('N') + '.' + $directoryId
    $provider = [Security.Cryptography.CngProvider]::MicrosoftSoftwareKeyStorageProvider
    if ([Security.Cryptography.CngKey]::Exists($name, $provider)) {
        $key = [Security.Cryptography.CngKey]::Open($name, $provider)
        try { $key.Delete() } finally { $key.Dispose() }
    }
    if ([Security.Cryptography.CngKey]::Exists($name, $provider)) { throw 'Private worker identity cleanup failed.' }
}

$null = New-Item -ItemType Directory -Path $owned
$ready = $null
try {
    $null = New-Item -ItemType Directory -Path $data
    $archive = Join-Path $owned 'candidate.zip'
    Copy-Item -LiteralPath $sourceZip -Destination $archive
    Assert-AgentBrokerReleaseZip $archive $receipt $ExpectedZipSha256.ToUpperInvariant()
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $payload)
    $dllHash = (Get-FileHash -LiteralPath (Join-Path $payload 'worker\AgentBroker.Worker.dll') -Algorithm SHA256).Hash
    Write-Host "STAMPED_INITIALIZE_PACKAGE zip=$ExpectedZipSha256 worker=$dllHash digest=$($receipt.sourceContentSha256) parent=$($receipt.parentCommit)"
    $service = Start-OwnedWorker @('--data', $data, '--name', 'Stamped initialization test', '--loopback-port', '0', '--lan', 'false', '--codex-discovery', 'false', '--claude-discovery', 'false')
    $ready = Read-WorkerReady $service
    $null = $service.StandardOutput.ReadToEndAsync()
    $urls = @($ready['endpoints'] | Where-Object { $_ -cmatch '^http://127\.0\.0\.1:[0-9]+$' })
    if ($urls.Count -ne 1) { throw 'Expected one private loopback endpoint.' }
    $failed = [Collections.Generic.List[string]]::new()
    foreach ($transport in 'HTTP', 'STDIO', 'CHANNEL') {
        $label = 'STAMPED_INITIALIZE_' + $transport
        try {
            $reply = switch ($transport) {
                'HTTP'    { Read-HttpInitialize ($urls[0] + '/mcp') }
                'STDIO'   { Read-BridgeInitialize '--mcp-stdio' }
                'CHANNEL' { Read-BridgeInitialize '--mcp-channel' }
            }
            $expectedComponent = if ($transport -eq 'CHANNEL') { 'channel-bridge' } else { 'worker' }
            $result = $reply['result']
            $stamp = $result['capabilities']['experimental']['agentbroker/build']
            if ($reply['id'] -ne 1 -or $result['protocolVersion'] -cne '2025-11-25' -or !$result['serverInfo']['version'] -or
                !$stamp -or $stamp['component'] -cne $expectedComponent -or $stamp['status'] -cne 'available' -or
                $stamp['sourceContentSha256'] -cne $receipt.sourceContentSha256 -or $stamp['sourceParentCommit'] -cne $receipt.parentCommit) {
                throw 'Initialize response differs from the verified release manifest.'
            }
            Write-Host "PASS $label"
        } catch {
            $failed.Add($label)
            Write-Host "FAIL $label $($_.Exception.Message)"
        }
    }
    if ($failed.Count) { throw ('Stamped initialization failed: ' + ($failed -join ', ')) }
} finally {
    for ($i = $children.Count - 1; $i -ge 0; $i--) {
        $child = $children[$i]
        if (!$child.HasExited) { $child.Kill($true) }
        if (!$child.WaitForExit(10000)) { throw 'Private worker failed to exit.' }
        $child.Dispose()
    }
    Remove-OwnedIdentity $ready
    $path = (Resolve-Path -LiteralPath $owned).Path
    if ([IO.Path]::GetDirectoryName($path) -cne $tempRoot -or [IO.Path]::GetFileName($path) -cnotmatch '^agentbroker-stamped-init-[a-f0-9]{32}$') {
        throw 'Unexpected stamped initialization scratch path.'
    }
    Remove-Item -LiteralPath $path -Recurse -Force
    if (Test-Path -LiteralPath $path) { throw 'Private initialization files survived cleanup.' }
}
