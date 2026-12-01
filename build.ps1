#requires -Version 5
<#
.SYNOPSIS
    Build and optionally package the supported DesktopAICompanion Windows x64 application.

.DESCRIPTION
    The supported product is src\DesktopAICompanion_Portable.csproj, built as x64. Product
    identity comes from ProductVersion.props and package contents come from
    packaging\runtime-files.txt.

    The script never terminates running processes. If an existing DesktopAICompanion instance
    has locked a build output, close that instance and run the build again.

.EXAMPLE
    .\build.ps1
.EXAMPLE
    .\build.ps1 -Release -Zip
#>
[CmdletBinding()]
param(
    [switch]$Run,
    [switch]$Release,
    [switch]$Clean,
    [switch]$Zip,
    # Authenticode-sign the payload binaries with this certificate. Empty (the default) signs nothing and
    # leaves the build byte-identical to one from before signing existed, which build.yml depends on: it runs
    # this script on every pull request and has no certificate. See packaging\Invoke-Signtool.ps1.
    [string]$SigningCertThumbprint = '',
    # RFC3161 timestamp server. A timestamp outlives the certificate but forfeits MSI byte-reproducibility,
    # so it is a conscious choice rather than a default.
    [string]$SignTimestampUrl = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = $PSScriptRoot
$sourceRoot = Join-Path $repoRoot 'src'
$projectPath = Join-Path $sourceRoot 'DesktopAICompanion_Portable.csproj'
$productPropsPath = Join-Path $repoRoot 'ProductVersion.props'
$runtimeManifestPath = Join-Path $repoRoot 'packaging\runtime-files.txt'
$configuration = if ($Release) { 'Release' } else { 'Debug' }
$outputDirectory = Join-Path $repoRoot "build\DesktopAICompanionPortable\bin\$configuration\x64"
$executablePath = Join-Path $outputDirectory 'DesktopAICompanion.exe'

if ($Zip -and -not $Release) {
    throw 'Production portable packaging requires -Release.'
}

# -Zip DELEGATES to packaging\New-DeterministicPortableZip.ps1, which is `#requires -Version 7` for a
# measured reason: System.IO.Compression's deflate differs between editions, so the same payload came
# out 63,580 bytes under Windows PowerShell 5.1 and 64,271 under pwsh 7.6.5, with different SHA-256.
# The portable ZIP is a release asset: release.yml builds it under pwsh and publishes its SHA-256 in
# SHA256SUMS.txt, so one produced under 5.1 holds the same files under a hash no release carries. (This
# said the ZIP is committed and hashed in catalog.json, the MODULE zips' reason; it is neither,
# N-audit-1106-262.)
#
# THIS file stays `#requires -Version 5`, because the ordinary build really does run under either and
# that must keep working. So the version floor belongs here, on the -Zip path alone -- and it has to
# run BEFORE the build, because #requires on the callee fires only when the callee is finally
# invoked. Under 5.1 that meant a full Release build, minutes of compilation, and then a failure on
# the last step with nothing to show for it.
if ($Zip -and $PSVersionTable.PSVersion.Major -lt 7) {
    throw ("-Zip requires PowerShell 7 or later; this is $($PSVersionTable.PSEdition) " +
           "$($PSVersionTable.PSVersion). packaging\New-DeterministicPortableZip.ps1 is 7-only " +
           'because deflate output differs by edition, and the release builds this ZIP under pwsh and ' +
           'publishes its SHA-256 in SHA256SUMS.txt. Re-run the same command under pwsh.')
}

$stagingPathSafety =
    Join-Path $repoRoot 'packaging\StagingPathSafety.ps1'
if (-not (Test-Path -LiteralPath $stagingPathSafety -PathType Leaf)) {
    throw "Staging path-safety policy is missing: $stagingPathSafety"
}
. $stagingPathSafety

function Resolve-DotnetCli {
    # .NET 10 build uses the `dotnet` CLI (SDK pinned by global.json). No Visual Studio / MSBuild.exe
    # probing is needed any more.
    $command = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($command -and $command.Source) { return $command.Source }
    throw 'The dotnet CLI was not found on PATH. Install the .NET 10 SDK (see global.json).'
}

function Get-CanonicalProductVersion {
    if (-not (Test-Path -LiteralPath $productPropsPath)) {
        throw "Canonical product metadata is missing: $productPropsPath"
    }
    [xml]$props = Get-Content -LiteralPath $productPropsPath -Raw
    $value = [string]$props.Project.PropertyGroup.DesktopAICompanionVersion
    if ($value -notmatch '^\d+\.\d+\.\d+$') {
        throw "DesktopAICompanionVersion must be a three-part numeric version; found '$value'."
    }
    return $value
}

function Get-RuntimeManifest {
    if (-not (Test-Path -LiteralPath $runtimeManifestPath)) {
        throw "Runtime payload manifest is missing: $runtimeManifestPath"
    }

    $entries = @(
        Get-Content -LiteralPath $runtimeManifestPath |
            ForEach-Object { $_.Trim() } |
            Where-Object { $_ -and -not $_.StartsWith('#') }
    )
    if ($entries.Count -eq 0) { throw 'Runtime payload manifest is empty.' }

    $duplicates = @($entries | Group-Object | Where-Object Count -gt 1)
    if ($duplicates.Count -gt 0) {
        throw "Runtime payload manifest contains duplicate entries: $($duplicates.Name -join ', ')"
    }

    foreach ($entry in $entries) {
        if (-not (Test-DesktopAICompanionWindowsLeafName -Name $entry)) {
            throw "Runtime payload entries must be plain file names: '$entry'"
        }
    }
    return $entries
}

function Assert-RuntimeOutput {
    param([string[]]$Manifest)

    foreach ($name in $Manifest) {
        $path = Join-Path $outputDirectory $name
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Required runtime payload is missing: $path"
        }
    }

    $excludedDeveloperExtensions = @('.pdb', '.xml', '.lib', '.exp')
    $actualRuntimeFiles = @(
        Get-ChildItem -LiteralPath $outputDirectory -File |
            Where-Object { $excludedDeveloperExtensions -notcontains $_.Extension.ToLowerInvariant() } |
            Select-Object -ExpandProperty Name |
            Sort-Object
    )
    $expectedRuntimeFiles = @($Manifest | Sort-Object)
    $difference = @(Compare-Object $expectedRuntimeFiles $actualRuntimeFiles)
    if ($difference.Count -gt 0) {
        $detail = ($difference | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }) -join '; '
        throw "Build output and packaging\runtime-files.txt disagree: $detail"
    }
}

$productVersion = Get-CanonicalProductVersion
$runtimeManifest = @(Get-RuntimeManifest)

Write-Host "Product : Desktop AI Companion $productVersion" -ForegroundColor DarkGray
Write-Host "Project : $projectPath" -ForegroundColor DarkGray

# EVERY dotnet CALL RUNS FROM THE REPOSITORY ROOT (codexA F-A9). The muxer resolves global.json from the CURRENT
# DIRECTORY upward, not from the project path, so this script called from another project's folder ran --version, restore
# and build under THAT folder's pin: a failure blamed on this repository's pin below, or another SDK where both are
# installed (an agent whose cwd is one worktree running another worktree's build.ps1). Every path here comes from
# $PSScriptRoot, so the location matters to the muxer alone. The finally at the end of this file restores the caller's
# location, after a throw too. tests\Test-BuildSdkPin.ps1 runs this script from a folder holding a conflicting pin.
Push-Location -LiteralPath $repoRoot
try {
$dotnet = Resolve-DotnetCli
$commonArguments = @(
    '-c', $configuration,
    '-p:Platform=x64',
    '--nologo',
    '-v:minimal'
)
# Fresh Release compilation consumes the publication privacy properties, including project references.
# Keep these build-only arguments out of clean/restore, and leave ordinary Debug behavior unchanged.
$releasePublicationArguments = @()
if ($Release) {
    $releasePublicationArguments = @('--no-incremental', '-p:EnableSourceLink=false',
        '-p:EmbedUntrackedSources=false', '-p:EmbedAllSources=false')
}
# `dotnet --version` fails whenever global.json pins an SDK this box does not have (an exact version with
# rollForward disable, so a different patch is enough), and the muxer then splits its text: the
# "Requested SDK version ... Installed SDKs ..." explanation goes to stderr and one 'Installed SDKs' entry
# to stdout. The shape this replaces, `(... 2>&1 | Select-Object -Last 1).Trim()`, never reached its own
# throw: under Windows PowerShell 5.1 the first redirected stderr line is a terminating NativeCommandError
# under the 'Stop' set above, and under pwsh the merged ErrorRecord has no Trim(), so the developer saw a
# raw error in either shell and the two SDK versions that explained it in neither (RA-202; measured with
# a scratch global.json pinning 10.0.999, the same failure shape as the repo's pin on a box with another
# SDK). The Invoke-Git shape from the F212 sites: preference relaxed for the one native call, every line
# kept as a string, judged by exit code, and the whole text printed on failure. On success the version is
# the last line that looks like one.
$previousPreference = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
try {
    # A stderr line arrives as an ErrorRecord whose Message is the line; its ToString() is the exception
    # TYPE name when the line is empty, which is what the muxer's blank separator lines would print as.
    $dotnetVersionLines = @(& $dotnet --version 2>&1 | ForEach-Object {
        if ($_ -is [System.Management.Automation.ErrorRecord]) { [string]$_.Exception.Message } else { [string]$_ } })
    $dotnetVersionExit = $LASTEXITCODE
}
finally { $ErrorActionPreference = $previousPreference }
$dotnetVersion = ''
foreach ($dotnetVersionLine in $dotnetVersionLines) {
    if ($dotnetVersionLine -match '^\s*\d+\.\d+\.\d+') { $dotnetVersion = $dotnetVersionLine.Trim() }
}
if ($dotnetVersionExit -ne 0 -or [string]::IsNullOrWhiteSpace($dotnetVersion)) {
    foreach ($dotnetVersionLine in $dotnetVersionLines) {
        if (-not [string]::IsNullOrWhiteSpace($dotnetVersionLine)) { Write-Host ("  " + $dotnetVersionLine) -ForegroundColor Red }
    }
    throw ("Unable to determine the .NET SDK version from '$dotnet' (exit $dotnetVersionExit). global.json pins " +
           "the SDK exactly (rollForward disable); the muxer's lines above name the requested and the installed " +
           "versions, and installing the requested one is the fix.")
}
Write-Host "dotnet  : $dotnet" -ForegroundColor DarkGray
Write-Host "SDK     : $dotnetVersion" -ForegroundColor DarkGray

if ($Clean) {
    # Restore first. Clean reads obj\project.assets.json, which names the package folder of the restore that wrote it.
    # An isolated gate keeps its packages in that run's private dotnet home and releases the home after a pass, so the
    # next clean of the same tree found a folder that no longer existed and failed with NETSDK1064 before anything
    # else ran (2026-10-29). A restore rewrites the assets for this run's own package folder.
    Write-Host 'Restoring NuGet packages before clean...' -ForegroundColor Cyan
    & $dotnet restore $projectPath '-p:Platform=x64' '--nologo' '-v:minimal'
    if ($LASTEXITCODE -ne 0) { throw "restore before clean failed (exit $LASTEXITCODE)" }
    Write-Host 'Cleaning supported x64 output...' -ForegroundColor Cyan
    & $dotnet clean $projectPath @commonArguments
    if ($LASTEXITCODE -ne 0) { throw "clean failed (exit $LASTEXITCODE)" }

    # MSBuild's Clean target knows only about declared outputs. A previous
    # portable launch can leave mutable data (for example data\settings.json)
    # beside the executable, and removed project content can linger there as
    # well. Reset the configuration output under the guarded build root so a
    # clean build can never inherit or test against stale runtime state.
    # On a fresh tree the configuration output does not exist yet: there is no stale runtime
    # state to clear. Only reset when the output directory is actually present; a first build
    # then creates it normally.
    if (Test-Path -LiteralPath $outputDirectory -PathType Container) {
        Reset-DesktopAICompanionStagingDirectory `
            -Path $outputDirectory `
            -AllowedRoot (Join-Path $repoRoot 'build') `
            -TrustedRoot $repoRoot
    }
}

# The plugin module list and its two assertions come BEFORE the restore and the host compile, because
# they read only this list and the filesystem: a declared project that is missing, or a modules\*.csproj
# that is not declared (a TemplateCheck scaffold left by a crashed Test-ModuleTemplate.ps1 run, say), was
# refused here only after the minutes the host build takes, when the same information was available at
# second zero (RA-203). Same rule this script applies to its own -Zip precondition above. The module
# BUILD loop stays below, after the host and its signing, where it was.
#
# Build the plugin modules into the runtime modules\<id>\ folders. These live in a subfolder, not the
# root payload manifest (which is root-only), so they do not affect the runtime set-equality check.
# Bundling first-party modules into the ZIP/MSI installer payload is a later phase (S6).
#   - TestModule: a throwaway S1 plugin-pipeline proof (dev/self-test only).
#   - (The S2 Sound module was retired in B4: the base owns audio playback via AudioOutput now.)
#   - Fortunes: the fortune engine + welcome (S3) — carries ONNX/bge-small.
#   - AiBrain: the optional screen-commentary LLM (S4) — dormant scaffold until the S4b flip.
$moduleProjects = @(
    (Join-Path $repoRoot 'modules\TestModule\TestModule.csproj'),
    (Join-Path $repoRoot 'modules\Fortunes\Fortunes.csproj'),
    (Join-Path $repoRoot 'modules\AiBrain\AiBrain.csproj'),
    #   - PetStudio: the pet validator/preview studio (replaces the retired Tools\PetTester). Also owns the
    #     Shimeji skin import/convert flow (the ShimejiConvert.Engine is source-linked into it).
    (Join-Path $repoRoot 'modules\PetStudio\PetStudio.csproj'),
    #   - Reminder: reads a calendar feed and has the pet announce events a few minutes before they start.
    (Join-Path $repoRoot 'modules\Reminder\Reminder.csproj'),
    #   - Remembrance: records a meeting (mic + system loopback), transcribes it offline with a local Whisper,
    #     names it from the calendar (Reminder's meeting.current), and purges the audio after 72h.
    (Join-Path $repoRoot 'modules\Remembrance\Remembrance.csproj'),
    #   - BlinkingLed: blinks the keyboard's Scroll Lock light so the machine reads as active. A port of the
    #     standalone BlinkingLED tray app; the host supplies the tray item, options pane and settings.
    (Join-Path $repoRoot 'modules\BlinkingLed\BlinkingLed.csproj'),
    #   - AgentFlow: notices when a coding agent (Claude Code, Codex) is sitting blocked on a permission
    #     prompt and has the companion say so. Reads the agents' own JSONL transcripts, which is why it
    #     declares ModulePermissions.AgentTranscripts. It can also APPROVE a prompt, one call at a time,
    #     which is off by default and is why it declares InputSynthesis and Network too. (This comment
    #     read "observe-only by decision: it never answers a prompt" until 2026-09-22, four minor
    #     versions after that stopped being true.)
    (Join-Path $repoRoot 'modules\AgentFlow\AgentFlow.csproj'),
    # AgentBroker ships its self-contained ASP.NET worker under the module's worker\ directory.
    (Join-Path $repoRoot 'modules\AgentBroker\AgentBroker.csproj')
)
# EVERY declared project must EXIST. The loop below used to be wrapped in
# `if (Test-Path $moduleProject)` with no else, so renaming or moving a module's .csproj meant it was
# silently not built and this script still exited 0. Nothing downstream caught it either:
# Test-ModulePublishFreshness globs `modules\<dir>\*.csproj` so it finds the new name and is happy, and
# Invoke-SelfTests only checked that the output DIRECTORY existed -- so under the documented
# `run-gate.ps1 -SkipClean` the PREVIOUS build's DLL was still on disk, loaded, and the gate printed
# GATE PASSED over a module that had not been compiled.
#
# That is not hypothetical. It is the same shape that bit a mutation run in this repo on 2026-09-24:
# build output was filtered, a module build that had not happened went unnoticed, and the mutation
# silently scored the previous binary. A mutation verdict is only worth anything if the thing under
# test was actually rebuilt, so this assertion is a prerequisite for every mutation run that follows.
$missingModuleProjects = @($moduleProjects | Where-Object { -not (Test-Path -LiteralPath $_) })
if ($missingModuleProjects.Count -gt 0) {
    throw ("module project(s) declared in build.ps1 but not found on disk: " +
           ($missingModuleProjects -join '; ') +
           ". A module that cannot be found is a module that will not be built, and a build that " +
           "skips it and exits 0 is how a stale DLL keeps the gate green.")
}
# ...and the OTHER direction: every module project on disk must be DECLARED. A modules\<Name>\*.csproj absent
# from the list above is compiled by no gate at all: Test-ModulePublishFreshness.ps1 routes an unlisted module
# id into its $deliberatelyUnpublished list, and Test-ModuleSelfTests.ps1 and Invoke-SelfTests.ps1 read the
# BUILD OUTPUT and their own hand lists, so a folder that never built is invisible to all three (F225). The
# TemplateCheck scaffold is deliberately not allowlisted: Test-ModuleTemplate.ps1 removes it in its finally,
# so a leftover from a crashed run is meant to be loud here too.
$declaredModuleProjects = @($moduleProjects | ForEach-Object { [System.IO.Path]::GetFullPath($_).ToLowerInvariant() })
$undeclaredModuleProjects = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'modules') -Filter '*.csproj' -Recurse -File |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
    Where-Object { $declaredModuleProjects -notcontains $_.FullName.ToLowerInvariant() } |
    ForEach-Object { $_.FullName })
if ($undeclaredModuleProjects.Count -gt 0) {
    throw ("module project(s) on disk but not declared in build.ps1: " + ($undeclaredModuleProjects -join '; ') +
           ". Add each to `$moduleProjects here, to `$RequiredModules in tests\Invoke-SelfTests.ps1 and to " +
           "`$Covered or `$Uncovered in tests\Test-ModuleSelfTests.ps1; an in-tree module no gate compiles is a " +
           "module whose first compile error surfaces weeks later, by hand.")
}

Write-Host 'Restoring NuGet packages...' -ForegroundColor Cyan
& $dotnet restore $projectPath '-p:Platform=x64' '--nologo' '-v:minimal'
if ($LASTEXITCODE -ne 0) { throw "restore failed (exit $LASTEXITCODE)" }

Write-Host "Building $configuration|x64..." -ForegroundColor Cyan
& $dotnet build $projectPath @commonArguments @releasePublicationArguments '--no-restore'
if ($LASTEXITCODE -ne 0) {
    throw "build failed (exit $LASTEXITCODE). If DesktopAICompanion.exe is locked, close the running application and retry."
}

if (-not (Test-Path -LiteralPath $executablePath -PathType Leaf)) {
    throw "The expected executable was not produced: $executablePath"
}

Assert-RuntimeOutput -Manifest $runtimeManifest
Write-Host "Runtime output OK -> $executablePath" -ForegroundColor Green

# Sign the payload HERE, after the set-equality check and before anything packages it. This one point covers
# both consumers: New-DeterministicPortableZip streams these same files into the ZIP, and
# build-installer.ps1 stages them for the MSI cabinet. Signing in either of those places instead would leave
# the other one unsigned.
if (-not [string]::IsNullOrWhiteSpace($SigningCertThumbprint)) {
    $signablePayload = @(
        Get-ChildItem -LiteralPath $outputDirectory -File |
            Where-Object { $_.Extension -in @('.exe', '.dll') } |
            ForEach-Object { $_.FullName })
    if ($signablePayload.Count -gt 0) {
        Write-Host "Signing $($signablePayload.Count) payload binaries..." -ForegroundColor Cyan
        & (Join-Path $repoRoot 'packaging\Invoke-Signtool.ps1') `
            -Path $signablePayload `
            -Thumbprint $SigningCertThumbprint `
            -TimestampUrl $SignTimestampUrl
    }
}

# The plugin modules, declared and asserted above the restore (RA-203), built here after the host and its
# signing, into the runtime modules\<id>\ folders.
foreach ($moduleProject in $moduleProjects) {
    Write-Host "Building plugin module: $([System.IO.Path]::GetFileNameWithoutExtension($moduleProject))..." -ForegroundColor Cyan
    & $dotnet build $moduleProject -c $configuration '--nologo' '-v:minimal' @releasePublicationArguments
    if ($LASTEXITCODE -ne 0) { throw "module build failed ($moduleProject) (exit $LASTEXITCODE)" }
}

if ($Zip) {
    $distributionDirectory = Join-Path $repoRoot 'dist'
    New-Item -ItemType Directory -Path $distributionDirectory -Force | Out-Null
    $zipPath = Join-Path $distributionDirectory 'DesktopAICompanion-Portable.zip'

    # Stage the bundled offline content (portable zip only) through the shared
    # helper so build.ps1 and the release workflow bundle an identical set. The
    # MSI never carries this content, so the installer stays lean.
    $contentStaging = Join-Path $distributionDirectory (
        '.content-' + [Guid]::NewGuid().ToString('N'))
    try {
        & (Join-Path $repoRoot 'packaging\Stage-BundledContent.ps1') `
            -RepoRoot $repoRoot `
            -StagingRoot $contentStaging

        & (Join-Path $repoRoot 'packaging\New-DeterministicPortableZip.ps1') `
            -RuntimeRoot $outputDirectory `
            -DestinationPath $zipPath `
            -ManifestPath $runtimeManifestPath `
            -ContentDirectories @(
                @{ Prefix = 'companions'; Source = (Join-Path $contentStaging 'companions') }
                @{ Prefix = 'fortunes'; Source = (Join-Path $contentStaging 'fortunes') }
            )
    }
    finally {
        if (Test-Path -LiteralPath $contentStaging) {
            Remove-Item -LiteralPath $contentStaging -Recurse -Force
        }
    }

    Write-Host (
        "Portable ZIP -> {0} ({1:N1} MB; bundled pets + fortunes)" -f
        $zipPath,
        ((Get-Item -LiteralPath $zipPath).Length / 1MB)
    ) -ForegroundColor Green
}

if ($Run) {
    Write-Host 'Launching DesktopAICompanion...' -ForegroundColor Cyan
    Start-Process -FilePath $executablePath -WorkingDirectory $outputDirectory
}
}
finally {
    Pop-Location
}
