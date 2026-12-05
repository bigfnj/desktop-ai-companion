# Current-user test keys only. Both launchers know their fresh data folders before starting the candidate.
# Legacy Windows PowerShell and .NET use different Unicode casing tables when deriving a key name.
# Restrict these fixture roots and directories to ASCII so both runtimes identify the same key.
function Get-LauncherFixturePath([string]$Directory) {
    $full = [IO.Path]::GetFullPath($Directory).TrimEnd('\')
    if ($full -cmatch '[^\x00-\x7F]') {
        throw 'Use an ASCII fixture path: Windows PowerShell and .NET can hash non-ASCII paths differently.'
    }
    return $full
}

function Get-LauncherDirectoryHash([string]$Directory) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes([IO.Path]::GetFullPath($Directory).TrimEnd('\').ToUpperInvariant())
        return [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-','').Substring(0,16)
    } finally { $sha.Dispose() }
}

function Write-LauncherKeyRecord($Audit, $Record) {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($Record | ConvertTo-Json -Compress -Depth 3) + [Environment]::NewLine)
    $stream = [IO.File]::Open($Audit.Journal, [IO.FileMode]::Append, [IO.FileAccess]::Write, [IO.FileShare]::Read)
    try { $stream.Write($bytes,0,$bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
}

function Get-LauncherProviderNames {
    if (-not ('AgentBroker.TestSupport.FixtureProviderNames' -as [type])) {
        Add-Type -Path (Join-Path $PSScriptRoot 'AgentBroker.TestSupport\FixtureProviderNames.cs') -ErrorAction Stop
    }
    [AgentBroker.TestSupport.FixtureProviderNames]::List()
}

function New-LauncherFixtureKeyAudit([string]$Root, [string[]]$Directories) {
    $rootPath = Get-LauncherFixturePath $Root
    $leaf = [IO.Path]::GetFileName($rootPath)
    if ($leaf -cnotmatch '^(run-(?:[a-f0-9]{12}|[a-f0-9]{32})|agentbroker-stamped-init-[a-f0-9]{32})$') {
        throw 'Expected a newly allocated stamped initialization or coordination benchmark directory.'
    }
    $folders = @{}
    foreach ($directory in $Directories) {
        $full = Get-LauncherFixturePath $directory
        if (($full -ne $rootPath -and -not $full.StartsWith($rootPath + '\',[StringComparison]::OrdinalIgnoreCase)) -or
            [IO.Directory]::Exists($full) -or [IO.File]::Exists($full)) { throw "Expected a fresh fixture folder: $full" }
        $folders[$full] = Get-LauncherDirectoryHash $full
    }
    if ($folders.Count -eq 0) { throw 'A key-producing launcher must name its fixture folders.' }
    $baseline = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($name in (Get-LauncherProviderNames)) { [void]$baseline.Add($name) }
    $journal = Join-Path ([IO.Path]::GetDirectoryName($rootPath)) ($leaf + '.fixture-keys.jsonl')
    $file = [IO.File]::Open($journal,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
    $file.Dispose()
    $audit = [pscustomobject]@{ Root=$rootPath; Journal=$journal; Folders=$folders; Baseline=$baseline; Registered=@{}; SeenFolders=@{}; CandidateIntents=$null; IntentNames=@{} }
    Write-LauncherKeyRecord $audit ([ordered]@{ type='begin'; folders=@($folders.Keys) })
    [Console]::Error.WriteLine("FIXTURE_KEY_REGISTRATION_GAP a worker without a write-ahead intent can create a current-user key before the launcher observes its public broker ID. Unregistered keys matching owned folders are reported and retained. Journal: $journal")
    return $audit
}

function Register-LauncherFixtureKey($Audit, [string]$Directory, [guid]$BrokerId, [string]$Source = 'readiness') {
    $full = [IO.Path]::GetFullPath($Directory).TrimEnd('\')
    if (-not $Audit.Folders.ContainsKey($full) -or $BrokerId -eq [guid]::Empty) { throw 'Invalid launcher fixture registration.' }
    $name = 'AgentBroker.v1.' + $BrokerId.ToString('N') + '.' + $Audit.Folders[$full]
    if ($Audit.Baseline.Contains($name)) { throw "Fixture identity predates this invocation: $name" }
    if ($Audit.Registered.ContainsKey($name)) { return }
    $record = [ordered]@{ type='key'; directory=$full; brokerId=$BrokerId.ToString('D'); name=$name; source=$Source }
    Write-LauncherKeyRecord $Audit $record
    $Audit.Registered[$name] = $record
    $Audit.SeenFolders[$full] = $true
}

function Register-AvailableLauncherFixtureKeys($Audit) {
    foreach ($folder in $Audit.Folders.Keys) {
        if ($Audit.CandidateIntents) {
            $intent = Join-Path $Audit.CandidateIntents ($Audit.Folders[$folder] + '.intent.json')
            if ([IO.File]::Exists($intent)) {
                if (([IO.File]::GetAttributes($intent) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Linked candidate intent.' }
                $candidate = [IO.File]::ReadAllText($intent) | ConvertFrom-Json -ErrorAction Stop
                $id = [guid]$candidate.brokerId
                $expected = 'AgentBroker.v1.' + $id.ToString('N') + '.' + $Audit.Folders[$folder]
                if ($candidate.directory -ne $folder -or $candidate.name -cne $expected) { throw 'Invalid candidate fixture intent.' }
                Register-LauncherFixtureKey $Audit $folder $id 'candidate-intent'
                $Audit.IntentNames[$expected] = $true
                continue
            }
        }
        if ($Audit.SeenFolders.ContainsKey($folder)) { continue }
        $file = Join-Path $folder 'store\broker-state.json'
        if (-not [IO.File]::Exists($file)) { continue }
        try {
            for ($path = $file; $path -ne [IO.Path]::GetDirectoryName($Audit.Root); $path = [IO.Path]::GetDirectoryName($path)) {
                if (([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                    throw "Linked fixture state path: $path"
                }
            }
            # The worker atomically replaces the public state file. Its test can exit during this read.
            $state = [IO.File]::ReadAllText($file) | ConvertFrom-Json -ErrorAction Stop
        }
        catch [IO.IOException] { continue }
        catch [ArgumentException] { continue }
        $property = $state.PSObject.Properties['BrokerId']
        $id = [guid]::Empty
        if ($null -ne $property -and [guid]::TryParse([string]$property.Value, [ref]$id)) {
            Register-LauncherFixtureKey $Audit $folder $id 'public-state'
        }
    }
}

function Assert-LauncherRemovalRecord($Audit, $Confirmed, [string]$Name) {
    if (-not $Audit.Registered.ContainsKey($Name) -or -not $Confirmed.ContainsKey($Name) -or $Audit.Baseline.Contains($Name)) {
        throw 'Missing exact fresh journal record.'
    }
}

function Remove-RegisteredLauncherKey($Audit, $Confirmed, [string]$Name) {
    Assert-LauncherRemovalRecord $Audit $Confirmed $Name
    $provider = [Security.Cryptography.CngProvider]::MicrosoftSoftwareKeyStorageProvider
    $quiet = [Security.Cryptography.CngKeyOpenOptions]::Silent
    if (-not [Security.Cryptography.CngKey]::Exists($Name,$provider,$quiet)) { return $false }
    $key = [Security.Cryptography.CngKey]::Open($Name,$provider,$quiet)
    try { $key.Delete() } finally { $key.Dispose() }
    if ([Security.Cryptography.CngKey]::Exists($Name,$provider,$quiet)) { throw 'Registered key remains.' }
    return $true
}

function Complete-LauncherFixtureKeyAudit($Audit, [switch]$PassThru) {
    $deleted = [Collections.Generic.List[string]]::new()
    $missing = [Collections.Generic.List[string]]::new()
    $unregistered = [Collections.Generic.List[string]]::new()
    $failures = [Collections.Generic.List[string]]::new()
    $confirmed = @{}
    foreach ($line in [IO.File]::ReadAllLines($Audit.Journal)) {
        $entry = $line | ConvertFrom-Json -ErrorAction Stop
        if ($entry.type -eq 'begin') { continue }
        if ($entry.type -cne 'key' -or -not $Audit.Registered.ContainsKey($entry.name)) { throw 'Unexpected launcher key record.' }
        $expected = $Audit.Registered[$entry.name]
        if ($entry.directory -ne $expected.directory -or $entry.brokerId -cne $expected.brokerId -or $entry.name -cne $expected.name) {
            throw 'Launcher key record differs from the observed public identity.'
        }
        $confirmed[$entry.name] = $true
    }
    foreach ($name in $Audit.Registered.Keys) {
        try {
            if (Remove-RegisteredLauncherKey $Audit $confirmed $name) { $deleted.Add($name) }
            else { $missing.Add($name) }
        } catch { $failures.Add($name + ' ' + $_.Exception.Message) }
    }
    $newUnrelated = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($name in (Get-LauncherProviderNames)) {
        if ($Audit.Baseline.Contains($name) -or $confirmed.ContainsKey($name)) { continue }
        if ($name -cmatch '^AgentBroker\.v1\.[0-9a-f]{32}\.([A-F0-9]{16})$' -and $Audit.Folders.ContainsValue($Matches[1])) {
            if (-not $unregistered.Contains($name)) { $unregistered.Add($name) }
        } else { [void]$newUnrelated.Add($name) }
    }
    # A provider may enumerate the same name in several casings and in either order.
    $newUnrelated.ExceptWith($unregistered)
    $result = [ordered]@{ Deleted=$deleted.ToArray(); NotFound=$missing.ToArray(); Unregistered=$unregistered.ToArray(); Failed=$failures.ToArray()
        NewUnrelated=$newUnrelated.Count; CandidateIntents=$Audit.IntentNames.Count; Registrations=@($Audit.Registered.Values | ForEach-Object { $_.source }) }
    $json = $result | ConvertTo-Json -Compress
    Write-Host "FIXTURE_LAUNCHER_KEY_RESULT=$json"
    if ($failures.Count -or $unregistered.Count) {
        throw "FIXTURE_LAUNCHER_KEYS: $json"
    }
    [IO.File]::Delete($Audit.Journal)
    if ($PassThru) { return $result }
}

function Stop-LegacyLauncherProcessTree($Process, [string]$Journal) {
    try { & taskkill.exe /PID $Process.Id /T /F | Out-Null }
    catch { throw "Sample tree exit unconfirmed. Retained $Journal. $($_.Exception.Message)" }
    if ($LASTEXITCODE -ne 0) { throw "Sample tree exit unconfirmed. Retained $Journal. taskkill exit $LASTEXITCODE." }
}

function Remove-LauncherProcessDirectory([string]$Path, [string]$Root) {
    $full = [IO.Path]::GetFullPath($Path)
    if ($full -ne $Root -and -not $full.StartsWith($Root + '\',[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Launcher process cleanup escaped its private directory.'
    }
    $attr = [IO.File]::GetAttributes($full)
    if (($attr -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Launcher process cleanup refuses a link: $full" }
    if (($attr -band [IO.FileAttributes]::Directory) -ne 0) {
        foreach ($entry in [IO.Directory]::GetFileSystemEntries($full)) { Remove-LauncherProcessDirectory $entry $Root }
        [IO.Directory]::Delete($full)
    } else { [IO.File]::Delete($full) }
}

function Invoke-LauncherKeySample($Audit, [string]$Executable, [string[]]$Arguments, $Watch) {
    $private = $Audit.Journal + '.process'
    if (Test-Path -LiteralPath $private) { throw 'Launcher process directory already exists.' }
    [void](New-Item -ItemType Directory -Path $private -ErrorAction Stop)
    $Audit.CandidateIntents = $private
    $process = $null
    try {
        $start = New-Object Diagnostics.ProcessStartInfo
        $start.FileName = $Executable
        $quoted = foreach ($argument in $Arguments) {
            # Inputs are scenario names, numbers and a fresh Windows folder ending in a GUID.
            if ($argument.Contains('"') -or $argument.EndsWith('\')) { throw 'Unexpected coordination sample argument.' }
            '"' + $argument + '"'
        }
        $start.Arguments = $quoted -join ' '
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.RedirectStandardInput = $true
        $start.EnvironmentVariables['TEMP'] = $private
        $start.EnvironmentVariables['TMP'] = $private
        $start.EnvironmentVariables['DESKTOP_AI_COMPANION_DATA_ROOT'] = $private
        $start.EnvironmentVariables['DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT'] = '1'
        $start.EnvironmentVariables['MSBUILDDISABLENODEREUSE'] = '1'
        $start.EnvironmentVariables['AGENTBROKER_TEST_COORDINATION_REGISTRY'] = $private
        $Watch.Restart()
        $process = [Diagnostics.Process]::Start($start)
        $out = $process.StandardOutput.ReadToEndAsync()
        $err = $process.StandardError.ReadToEndAsync()
        $process.StandardInput.Close()
        while (-not $process.HasExited -and $Audit.SeenFolders.Count -lt $Audit.Folders.Count) {
            Register-AvailableLauncherFixtureKeys $Audit
            [void]$process.WaitForExit(50)
        }
        $process.WaitForExit()
        $Watch.Stop()
        $lines = @((($out.GetAwaiter().GetResult() + [Environment]::NewLine + $err.GetAwaiter().GetResult()) -split '\r?\n') |
            Where-Object { $_.Length })
        return [pscustomobject]@{ Output=$lines; ExitCode=$process.ExitCode }
    } finally {
        if ($null -ne $process) {
            try {
                if (-not $process.HasExited) {
                    if ($PSVersionTable.PSVersion.Major -ge 7) { $process.Kill($true) }
                    else { Stop-LegacyLauncherProcessTree $process $Audit.Journal }
                    if (-not $process.WaitForExit(10000)) { throw "Sample exit unconfirmed. Retained $($Audit.Journal)" }
                }
            } finally { $process.Dispose() }
        }
        try {
            Register-AvailableLauncherFixtureKeys $Audit
            $report = Complete-LauncherFixtureKeyAudit $Audit -PassThru
        } catch {
            Write-Warning -WarningAction Continue "Fixture key recovery is incomplete. Retained candidate intents in $private and launcher journal at $($Audit.Journal)."
            throw
        }
        Remove-LauncherProcessDirectory $private $private
        if ($report.Deleted.Count) {
            throw ('FIXTURE_LAUNCHER_RECOVERED: benchmark left registered keys; the launcher removed them. ' +
                   ($report | ConvertTo-Json -Compress))
        }
    }
}
