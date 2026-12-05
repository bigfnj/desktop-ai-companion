# Shared by the publisher and the committed-payload freshness gate.
function Get-ModuleSourcePermissionNames([string]$SourceText, [string]$SourceName, [string]$EnumSource) {
    # Remove comments before matching a multiline initializer. The match must reach its boundary so
    # unfamiliar expressions cannot truncate the permission set shown to the user. AgentFlow once
    # declared eight permissions while its catalog showed four after a comma in a comment. F214
    # showed that consuming the next initializer field can also drop a real permission.
    # A partial match on a mixed expression can also understate the consent prompt (RA-187).
    $codeOnly = ($SourceText -split "`n" | ForEach-Object { $_ -replace '//.*$', '' }) -join "`n"
    $permissionsMatch = [regex]::Match($codeOnly, 'Permissions\s*=\s*((?:ModulePermissions\.[A-Za-z_][A-Za-z0-9_]*\s*(?:\|\s*)?)+)(?=\s*[,;}])')
    if (-not $permissionsMatch.Success) {
        throw "Could not read ModuleInfo.Permissions from $SourceName as a run of ModulePermissions.<Name>" +
              " tokens ending at the initialiser boundary: every |-separated piece must be spelled" +
              " ModulePermissions.<Name>, because this parser cannot resolve a const or another enum's member." +
              " Refusing to publish a catalog entry that would silently keep, or understate, the permission list."
    }
    $permissionEnumBody = [regex]::Match($EnumSource, '(?s)enum ModulePermissions\s*\{(.*?)\r?\n    \}')
    if (-not $permissionEnumBody.Success) { throw 'Could not locate the ModulePermissions enum in src\DesktopAICompanion.Contracts\PluginApi.cs.' }
    $knownPermissions = @([regex]::Matches(
        (($permissionEnumBody.Groups[1].Value -split "`n" | ForEach-Object { $_ -replace '//.*$', '' }) -join "`n"),
        '(?m)^\s*([A-Za-z_][A-Za-z0-9_]*)\s*=') | ForEach-Object { $_.Groups[1].Value })
    if ($knownPermissions.Count -lt 2) { throw 'The ModulePermissions enum parsed to fewer than two members; the validator below would refuse everything.' }
    # "ModulePermissions.Pets | ModulePermissions.Storage" -> "Pets, Storage"
    $permissionTokens = @($permissionsMatch.Groups[1].Value -split '\|' |
        ForEach-Object { ($_ -replace 'ModulePermissions\.', '').Trim() } |
        Where-Object { $_ })
    $unknownPermissions = @($permissionTokens | Where-Object { $knownPermissions -cnotcontains $_ })
    if ($unknownPermissions.Count -gt 0) {
        throw (("ModuleInfo.Permissions in $SourceName names {0}, which is not a member of ModulePermissions " +
                "(known: {1}). Refusing to publish a flag the host would silently drop from the consent screen.") -f
                ($unknownPermissions -join ', '), ($knownPermissions -join ', '))
    }
    $names = @($permissionTokens | Where-Object { $_ -ne 'None' })
    if (-not $names.Count) { throw "ModuleInfo.Permissions in $SourceName parsed to nothing. Refusing to publish." }
    $names
}

function Get-ModulePermissionProblems([string]$Id, [string[]]$SourceNames, [string]$Manifest, [string]$Catalog) {
    $declared = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($name in $SourceNames) { [void]$declared.Add($name) }
    foreach ($entry in ([ordered]@{ 'modules.json' = $Manifest; 'catalog.json' = $Catalog }).GetEnumerator()) {
        [string[]]$names = @($entry.Value -split ',' | ForEach-Object { $_.Trim() })
        if (-not $declared.SetEquals($names)) {
            "$Id permissions differ in $($entry.Key): '$($entry.Value)', source '$($SourceNames -join ', ')'."
        }
    }
}

function Get-ModuleZipVersionInput([string]$Id, [byte[]]$ZipBytes) {
    $entry = @(Read-ZipEntryBytes -ZipBytes $ZipBytes -EntryNames @(($Id + '.dll')) |
        Where-Object { $_.FullName -ieq ($Id + '.dll') })
    if ($entry.Count -ne 1) { throw "modules-dist/$Id.zip must contain exactly one root $Id.dll." }
    [pscustomobject]@{ Id = $Id; Image = [Convert]::ToBase64String($entry[0].Bytes) }
}

function Read-ModulePayloadVersions([object[]]$Inputs) {
    $facts = @{}
    if (-not $Inputs.Count) { return $facts }
    $reader = Join-Path $PSScriptRoot 'ModulePayloadVersion.cs'
    # File-based .NET 10 uses the SDK already required to build this repository. The package-free
    # reader runs once for all eight DLLs and sends no module code to the runtime loader.
    $requests = @($Inputs | ForEach-Object { $_ | ConvertTo-Json -Compress })
    $output = @($requests | & dotnet run --file $reader --no-launch-profile --disable-build-servers '-p:UseSharedCompilation=false')
    if ($LASTEXITCODE -ne 0) { throw "Module payload metadata reader failed (exit $LASTEXITCODE)." }
    foreach ($line in $output) {
        if (-not $line.StartsWith('MODULE_VERSION ', [StringComparison]::Ordinal)) { continue }
        $row = $line.Substring(15) | ConvertFrom-Json
        if ($facts.ContainsKey($row.Id)) { throw "Duplicate module metadata result for '$($row.Id)'." }
        $facts[$row.Id] = $row
    }
    foreach ($item in $Inputs) {
        if (-not $facts.ContainsKey($item.Id)) { throw "Missing module metadata result for '$($item.Id)'." }
    }
    return $facts
}

function Get-ModuleZipVersionProblem([string]$Id, $Fact, [string]$Source, [string]$Manifest, [string]$Catalog) {
    if ($Fact.Error) { return "modules-dist/$Id.zip could not be checked: $($Fact.Error)" }
    $version = [string]$Fact.Version
    if (-not $version -or $version -cne $Source -or $version -cne $Manifest -or $version -cne $Catalog) {
        return "modules-dist/$Id.zip DLL declares '$version'; source '$Source', modules.json '$Manifest', catalog.json '$Catalog'."
    }
}
