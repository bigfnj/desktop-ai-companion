# Shared by the stamped release check and its offline regression tests.
function ConvertFrom-StampedInitializeResponse($Response, [long]$RequestId) {
    $body = [string]$Response.Content
    $mediaType = ([string]$Response.Headers['Content-Type'] -split ';', 2)[0].Trim()
    $frames = [Collections.Generic.List[string]]::new()
    if ($mediaType -ieq 'text/event-stream') {
        $reader = [IO.StringReader]::new($body)
        $data = [Collections.Generic.List[string]]::new()
        try {
            while ($null -ne ($line = $reader.ReadLine())) {
                if ($line.Length -eq 0) {
                    if ($data.Count) { $frames.Add(($data -join [char]10)); $data.Clear() }
                } elseif ($line.StartsWith('data:', [StringComparison]::Ordinal)) {
                    $value = $line.Substring(5)
                    if ($value.StartsWith(' ', [StringComparison]::Ordinal)) { $value = $value.Substring(1) }
                    $data.Add($value)
                } elseif ($line -ceq 'data') {
                    $data.Add('')
                }
            }
        } finally { $reader.Dispose() }
    } else {
        $frames.Add($body)
    }
    foreach ($frame in $frames) {
        if ([string]::IsNullOrWhiteSpace($frame)) { continue }
        $message = ConvertFrom-Json -InputObject $frame -AsHashtable
        if ($message -is [Collections.IDictionary] -and
            [object]::Equals($message['id'], $RequestId) -and !$message.Contains('method') -and
            ($message.Contains('result') -or $message.Contains('error'))) { return $message }
    }
    throw "The HTTP initialize response did not contain a response for request $RequestId."
}

function Close-StampedInitializeResources($Children, $Ready, [string]$Owned, [string]$TempRoot) {
    $failures = [Collections.Generic.List[string]]::new()
    $allExited = $true
    for ($i = $Children.Count - 1; $i -ge 0; $i--) {
        $child = $Children[$i]
        try {
            if (!$child.HasExited) { $child.Kill($true) }
        } catch { $failures.Add("Child $i stop failed: $($_.Exception.Message)") }
        try {
            if (!$child.WaitForExit(10000)) { throw 'The exit deadline elapsed.' }
        } catch {
            $allExited = $false
            $failures.Add("Child $i exit was unconfirmed: $($_.Exception.Message)")
        }
        try { $child.Dispose() }
        catch { $failures.Add("Child $i disposal failed: $($_.Exception.Message)") }
    }

    if ($allExited) {
        try { Remove-OwnedIdentity $Ready }
        catch {
            # The private store may hold the only public broker ID available for recovery.
            $failures.Add("Private identity cleanup failed: $($_.Exception.Message). Retained $Owned")
            throw [IO.IOException]::new(($failures -join [Environment]::NewLine))
        }
        try {
            $path = (Resolve-Path -LiteralPath $Owned -ErrorAction Stop).Path
            if ([IO.Path]::GetDirectoryName($path) -cne $TempRoot -or [IO.Path]::GetFileName($path) -cnotmatch '^agentbroker-stamped-init-[a-f0-9]{32}$') {
                throw 'Unexpected stamped initialization scratch path.'
            }
            Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction Stop
            if (Test-Path -LiteralPath $path) { throw 'Private initialization files survived cleanup.' }
        } catch { $failures.Add("Private directory cleanup failed: $($_.Exception.Message)") }
    } else {
        $failures.Add("Kept the private identity and files at $Owned because a child may still be running.")
    }
    if ($failures.Count) { throw ($failures -join [Environment]::NewLine) }
}
