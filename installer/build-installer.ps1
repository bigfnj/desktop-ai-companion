#requires -Version 5
<#
.SYNOPSIS
    Build and validate the per-user Desktop AI Companion x64 MSI.

.DESCRIPTION
    Product metadata is read from ProductVersion.props. Runtime files are copied
    into a fresh staging directory from packaging\runtime-files.txt, and a WiX
    fragment is generated from that same manifest before every build.

    Requires WiX 5.0.2 and WixToolset.UI.wixext 5.0.2.

    Production artifacts are always Release and ICE-validated.
#>
[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')][string]$Config = 'Release',
    # A SIDE-BY-SIDE test build. Overriding both together produces an MSI that Windows Installer treats as a
    # different product, so installing it does NOT trigger RemoveExistingProducts against the real install.
    # That is the only way to exercise the installer's UI and its close-the-running-app behaviour on a machine
    # that is already running the shipped build. release.yml passes neither, so a published MSI is unaffected.
    # Both must be supplied together: a new UpgradeCode with the shipped name, or the reverse, produces two
    # products competing for one install directory.
    [string]$UpgradeCodeOverride = '',
    [string]$ProductNameSuffix = '',
    # Skip the Windows Installer ICE pass. ICE runs through msiexec, which serialises across the whole
    # machine, so ANY interactive install sitting on a dialog blocks this build indefinitely -- including
    # the maintainer's own smoke test of the previous release. For local iteration only: the release
    # workflow never passes it, so a published MSI is always ICE-validated.
    [switch]$SkipValidation,
    # Authenticode-sign the finished MSI. Empty (the default) signs nothing, which build.yml depends on: it
    # runs this script on every pull request and has no certificate. See packaging\Invoke-Signtool.ps1.
    [string]$SigningCertThumbprint = '',
    # RFC3161 timestamp server. A timestamp outlives the certificate but forfeits MSI byte-reproducibility
    # (the token embeds the signing time), so it is a conscious choice rather than a default.
    [string]$SignTimestampUrl = '',
    # Where the locked WiX tool and its extensions are verified from. Empty (the default) means the global
    # dotnet tool root and the global WiX extension cache, which is what the two workflows install into with
    # -GlobalExtension. A PRIVATE bootstrap -- `Install-LockedWixToolchain.ps1 -PackageRoot <scratch> -ToolPath
    # <dir>`, no -GlobalExtension, the run a maintainer wants when a global wix already exists or must not be
    # touched -- puts the tool under <dir> and its extensions under <dir>\.wix\extensions; pass both here and
    # this script verifies and runs that copy against the same lock. Until 2026-09-30 nothing could consume the
    # private mode, so it produced an installation this script then refused (F211); the bootstrap prints the
    # two values to pass when it finishes a private run.
    [string]$WixToolRoot = '',
    [string]$WixExtensionRoot = ''
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($WixToolRoot) -ne [string]::IsNullOrWhiteSpace($WixExtensionRoot)) {
    throw 'WixToolRoot and WixExtensionRoot must be supplied together, or not at all: a private bootstrap installs both.'
}

$installerRoot = $PSScriptRoot
$repoRoot = Split-Path $installerRoot -Parent
$stagingPathSafety =
    Join-Path $repoRoot 'packaging\StagingPathSafety.ps1'
if (-not (Test-Path -LiteralPath $stagingPathSafety -PathType Leaf)) {
    throw "Staging path-safety policy is missing: $stagingPathSafety"
}
. $stagingPathSafety
$wixToolchainPolicy =
    Join-Path $repoRoot 'packaging\WixToolchainPolicy.ps1'
$wixToolchainLock =
    Join-Path $repoRoot 'packaging\wix-toolchain-lock.json'
if (-not (Test-Path -LiteralPath $wixToolchainPolicy -PathType Leaf) -or
    -not (Test-Path -LiteralPath $wixToolchainLock -PathType Leaf)) {
    throw 'The locked WiX toolchain policy or digest lock is missing.'
}
. $wixToolchainPolicy
$distributionDirectory = Join-Path $repoRoot 'dist'
[void](Assert-DesktopAICompanionPathChainSafe `
    -Path $distributionDirectory `
    -TrustedRoot $repoRoot)
if (-not (Test-Path -LiteralPath $distributionDirectory)) {
    New-Item -ItemType Directory -Path $distributionDirectory |
        Out-Null
}
[void](Assert-DesktopAICompanionPathChainSafe `
    -Path $distributionDirectory `
    -TrustedRoot $repoRoot)
if (-not (Test-Path -LiteralPath $distributionDirectory -PathType Container)) {
    throw "Distribution output root is not a directory: $distributionDirectory"
}
$productPropsPath = Join-Path $repoRoot 'ProductVersion.props'
$runtimeManifestPath = Join-Path $repoRoot 'packaging\runtime-files.txt'
$wixSourcePath = Join-Path $installerRoot 'DesktopAICompanion.wxs'
$licensePath = Join-Path $installerRoot 'license.rtf'
$fragmentGenerator =
    Join-Path $installerRoot 'New-RuntimeWixFragment.ps1'
$nativeBuildScript = Join-Path $installerRoot 'build-scoped-shutdown.ps1'
$nativeOutputDirectory = Join-Path $repoRoot 'build\scoped-shutdown'
$nativeBinaryPath = Join-Path $nativeOutputDirectory 'ScopedShutdown.dll'
$installerAuthoringPaths = @($wixSourcePath, $licensePath, $fragmentGenerator, $nativeBuildScript) +
    @('ShutdownPolicy.h','ShutdownPolicy.cpp','NativePlatform.cpp','MsiEntry.cpp','ScopedShutdown.def' |
        ForEach-Object { Join-Path (Join-Path $installerRoot 'ScopedShutdown') $_ })
$outputDirectory = Join-Path $repoRoot "build\DesktopAICompanionPortable\bin\$Config\x64"
$buildRoot = Join-Path $repoRoot 'build'
$stagingVariant = 'installer-staging\release'
$stagingDirectory = Join-Path $buildRoot "$stagingVariant\runtime"
$artifactStagingDirectory =
    Join-Path $buildRoot "$stagingVariant\artifact"
$generatedFragment =
    Join-Path $buildRoot "$stagingVariant\RuntimeFiles.generated.wxs"
$normalizedPayloadTimestamp = [DateTime]::SpecifyKind(
    [DateTime]'2000-01-01T00:00:00',
    [DateTimeKind]::Utc)
$maximumPackagingMetadataBytes = 1MB

function Get-ProductProperty {
    param([xml]$Document, [string]$Name)
    $value = [string]$Document.Project.PropertyGroup.$Name
    if ([string]::IsNullOrWhiteSpace($value)) {
        throw "ProductVersion.props is missing '$Name'."
    }
    return $value
}

$retainedInputs = New-Object 'Collections.Generic.List[IDisposable]'
$sealedStagedMsi = $null
$validationMsiInput = $null
$validationMsiPath = $null
try {
if (-not (Test-Path -LiteralPath $productPropsPath -PathType Leaf)) {
    throw "Canonical product metadata not found: $productPropsPath"
}
if (-not (Test-Path -LiteralPath $runtimeManifestPath -PathType Leaf)) {
    throw "Runtime payload manifest not found: $runtimeManifestPath"
}
foreach ($authoringPath in $installerAuthoringPaths) {
    if (-not (Test-Path -LiteralPath $authoringPath -PathType Leaf)) {
        throw "Installer authoring input not found: $authoringPath"
    }
}

$productPropsInput = Open-DesktopAICompanionValidatedInputFile `
    -Path $productPropsPath `
    -Root $repoRoot
$retainedInputs.Add($productPropsInput)
$runtimeManifestInput = Open-DesktopAICompanionValidatedInputFile `
    -Path $runtimeManifestPath `
    -Root (Split-Path -Parent $runtimeManifestPath)
$retainedInputs.Add($runtimeManifestInput)
foreach ($authoringPath in $installerAuthoringPaths) {
    $authoringInput = Open-DesktopAICompanionValidatedInputFile `
        -Path $authoringPath `
        -Root $installerRoot
    $retainedInputs.Add($authoringInput)
}
& $nativeBuildScript -OutputDirectory $nativeOutputDirectory | Out-Host
$nativeBinaryInput = Open-DesktopAICompanionValidatedInputFile -Path $nativeBinaryPath -Root $nativeOutputDirectory
$retainedInputs.Add($nativeBinaryInput)

[xml]$productProps =
    $productPropsInput.ReadAllTextUtf8($maximumPackagingMetadataBytes)
$productName = Get-ProductProperty $productProps 'DesktopAICompanionProductName'
$manufacturer = Get-ProductProperty $productProps 'DesktopAICompanionPublisher'
$productVersion = Get-ProductProperty $productProps 'DesktopAICompanionVersion'
$repositoryUrl = Get-ProductProperty $productProps 'DesktopAICompanionRepositoryUrl'
$productDescription = Get-ProductProperty $productProps 'DesktopAICompanionDescription'
# New for v1.0.0, and it HAS to be new. 1.0.0 is a lower ProductVersion than the 1.9.16 that shipped under
# the old UpgradeCode 'DBF8DDB3-C4AB-498C-9E55-4193A734C573', so reusing it makes every install a downgrade
# and MSI refuses it outright. A distinct code makes Desktop AI Companion a separate product, which is
# correct after the rename and is what forces the clean install the 1.0.0 rebase depends on: the old product
# is uninstalled by hand, not upgraded, and nothing carries across.
#
# Derived as a UUIDv5 over 'bigfnj/desktop-ai-companion:Desktop AI Companion:UpgradeCode' rather than picked
# at random, so it is reproducible from the product identity if this line is ever lost.
$upgradeCode = '327AF68D-A714-5C9B-B2D9-9C3404E03D38'
if (($UpgradeCodeOverride -ne '') -ne ($ProductNameSuffix -ne '')) {
    throw 'UpgradeCodeOverride and ProductNameSuffix must be supplied together, or not at all.'
}
if ($UpgradeCodeOverride -ne '') {
    $parsedUpgradeCode = [guid]::Empty
    if (-not [guid]::TryParse($UpgradeCodeOverride, [ref]$parsedUpgradeCode)) {
        throw "UpgradeCodeOverride must be a GUID; got '$UpgradeCodeOverride'."
    }
    $upgradeCode = $parsedUpgradeCode.ToString('D').ToUpperInvariant()
    $productName = $productName + ' ' + $ProductNameSuffix
    $artifactBaseNameSuffix = '-' + ($ProductNameSuffix -replace '[^A-Za-z0-9]', '')
    Write-Host ("SIDE-BY-SIDE TEST BUILD: '{0}', UpgradeCode {1}." -f $productName, $upgradeCode) -ForegroundColor Yellow
    Write-Host '  Not a release artifact. It installs alongside the real product and must be uninstalled separately.' -ForegroundColor Yellow
}
else { $artifactBaseNameSuffix = '' }
$registryRoot = 'Software\bigfnj\DesktopAICompanion' + $artifactBaseNameSuffix.Replace('-', '')
$artifactBaseName = 'DesktopAICompanion' + $artifactBaseNameSuffix
# The runtime file components' GUIDs are derived from this namespace (New-RuntimeWixFragment.ps1), so a
# side-by-side build must not reuse the shipped one: two products claiming the same component would let
# either uninstall rip files out from under the other.
$componentNamespace = 'DesktopAICompanion' + $artifactBaseNameSuffix
# The two FOLDER-STATE components (CmpInstallFolderState, CmpStartMenuFolderState in the .wxs) are fixed
# constants for the shipped product: production component identity must not change, and the derivation
# below cannot reproduce these two. Until 2026-09-30 the side-by-side build reused them as well while
# giving them a different directory and HKCU key path, which breaks Windows Installer's component rules:
# both products were clients of one component, so whichever was uninstalled first left the other's
# install folder, Start Menu folder and InstallFolder registry value behind (RA-019). A suffixed build now
# derives its two from the namespace with the same SHA-256 name-based (v5-shaped) scheme the fragment
# generator uses for the runtime files, over "<namespace>/state/<name>", so they are stable per suffix and
# disjoint from the shipped pair.
$installFolderStateComponentGuid =
    '847518F2-5F18-5950-A7EC-0318DF7D0F09'
$startMenuFolderStateComponentGuid =
    '4E90C393-513F-5AC1-B52E-7CC1FF0EE026'
function Get-DesktopAICompanionStateComponentGuid {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$Namespace
    )
    # The same bytes-to-GUID shape as New-RuntimeWixFragment.ps1's Get-DeterministicComponentGuid, over a
    # different input so the two families cannot collide: "<namespace>/state/<name>".
    $inputBytes = [Text.Encoding]::UTF8.GetBytes("$Namespace/state/" + $Name.ToLowerInvariant())
    $sha256 = [Security.Cryptography.SHA256]::Create()
    try { $hash = $sha256.ComputeHash($inputBytes) }
    finally { $sha256.Dispose() }
    $guidBytes = New-Object byte[] 16
    [Array]::Copy($hash, $guidBytes, 16)
    $guidBytes[7] = ($guidBytes[7] -band 0x0f) -bor 0x50
    $guidBytes[8] = ($guidBytes[8] -band 0x3f) -bor 0x80
    return (New-Object Guid (,$guidBytes)).ToString().ToUpperInvariant()
}
if ($artifactBaseNameSuffix -ne '') {
    $installFolderStateComponentGuid =
        Get-DesktopAICompanionStateComponentGuid -Name 'InstallFolder' -Namespace $componentNamespace
    $startMenuFolderStateComponentGuid =
        Get-DesktopAICompanionStateComponentGuid -Name 'StartMenuFolder' -Namespace $componentNamespace
    Write-Host ("  folder-state component GUIDs derived for this namespace: {0}, {1}" -f
        $installFolderStateComponentGuid, $startMenuFolderStateComponentGuid) -ForegroundColor Yellow
}
if ($productVersion -notmatch '^\d+\.\d+\.\d+$') {
    throw "MSI ProductVersion must be a three-part numeric version; found '$productVersion'."
}
$versionParts = @($productVersion.Split('.') | ForEach-Object { [int]$_ })
if ($versionParts[0] -gt 255 -or $versionParts[1] -gt 255 -or $versionParts[2] -gt 65535) {
    throw "MSI ProductVersion must fit Windows Installer's 255.255.65535 limit; found '$productVersion'."
}

# The global roots unless the caller named a private bootstrap's (F211). Both are verified against the
# same lock either way; the location is the only thing the parameters change. DISTINCT names from the two
# parameters, because PowerShell variables are case-insensitive: a first draft wrote `$wixToolRoot =
# <global>` under the parameter `$WixToolRoot` and thereby overwrote the caller's value with the global
# root before reading it, so the private roots were printed and never used.
$resolvedWixToolRoot = if ([string]::IsNullOrWhiteSpace($WixToolRoot)) {
    Get-DesktopAICompanionDotnetGlobalToolRoot
} else {
    [IO.Path]::GetFullPath($WixToolRoot)
}
$resolvedWixExtensionRoot = if ([string]::IsNullOrWhiteSpace($WixExtensionRoot)) {
    Get-DesktopAICompanionWixGlobalExtensionRoot
} else {
    [IO.Path]::GetFullPath($WixExtensionRoot)
}
$wixTool = Open-DesktopAICompanionLockedWixExecutable `
    -LockPath $wixToolchainLock `
    -ToolRoot $resolvedWixToolRoot
$wix = [string]$wixTool.Path

$wixVersion = (& $wix --version 2>&1 | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or $wixVersion -notmatch '^5\.0\.2(?:\+|$)') {
    throw "WiX 5.0.2 is required; found '$wixVersion'."
}

# UI supplies the installer dialogs. Util remains available to the locked authoring toolchain;
# process shutdown is the project's native, installation-scoped Binary action.
# Each extension is verified against its own digest in the lock.
$wixExtensionIds = @('WixToolset.UI.wixext', 'WixToolset.Util.wixext')
$wixExtensionPaths = @()
foreach ($wixExtensionId in $wixExtensionIds) {
    $wixExtension = Open-DesktopAICompanionLockedWixExtension `
        -LockPath $wixToolchainLock `
        -ExtensionRoot $resolvedWixExtensionRoot `
        -ExtensionId $wixExtensionId
    $wixExtensionPaths += [string]$wixExtension.Path
}

$runtimeFiles = @(
    $runtimeManifestInput.ReadAllTextUtf8(
        $maximumPackagingMetadataBytes) -split '\r?\n' |
        ForEach-Object { $_.Trim() } |
        Where-Object { $_ -and -not $_.StartsWith('#') }
)
if ($runtimeFiles.Count -eq 0) { throw 'Runtime payload manifest is empty.' }

Reset-DesktopAICompanionStagingDirectory `
    -Path $stagingDirectory `
    -AllowedRoot $buildRoot `
    -TrustedRoot $repoRoot
foreach ($name in $runtimeFiles) {
    if (-not (Test-DesktopAICompanionWindowsLeafName -Name $name)) {
        throw "Runtime payload entries must be plain file names: '$name'"
    }
    $source = Join-Path $outputDirectory $name
    if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
        throw "Required runtime file is missing. Build the supported $Config|x64 project first: $source"
    }
    $stagedPath = Join-Path $stagingDirectory $name
    [void](Copy-DesktopAICompanionValidatedInputFile `
        -Path $source `
        -Root $outputDirectory `
        -DestinationPath $stagedPath)
    # Cabinet entries retain source modification times. Normalize the staged
    # copies so equal runtime bytes produce equal cabinet bytes on every runner.
    (Get-Item -LiteralPath $stagedPath).LastWriteTimeUtc =
        $normalizedPayloadTimestamp
    $stagedInput = Open-DesktopAICompanionValidatedInputFile `
        -Path $stagedPath `
        -Root $stagingDirectory
    $retainedInputs.Add($stagedInput)
}

& $fragmentGenerator `
    -ManifestPath $runtimeManifestPath `
    -OutputPath $generatedFragment `
    -ComponentNamespace $componentNamespace
if (-not (Test-Path -LiteralPath $generatedFragment -PathType Leaf)) {
    throw "WiX runtime fragment was not generated: $generatedFragment"
}
$generatedFragmentInput = Open-DesktopAICompanionValidatedInputFile `
    -Path $generatedFragment `
    -Root (Split-Path -Parent $generatedFragment)
$retainedInputs.Add($generatedFragmentInput)

$msiPath = Join-Path $distributionDirectory "$artifactBaseName.msi"
$msiDestinationExists = $false
$msiDestinationSha256 = $null
if (Test-Path -LiteralPath $msiPath -PathType Leaf) {
    $msiDestinationInput = Open-DesktopAICompanionValidatedInputFile `
        -Path $msiPath `
        -Root $distributionDirectory
    try {
        $msiDestinationSha256 =
            $msiDestinationInput.ComputeHash('SHA256')
        $msiDestinationExists = $true
    }
    finally {
        $msiDestinationInput.Dispose()
    }
}
elseif (Test-Path -LiteralPath $msiPath) {
    throw "MSI destination is not a regular file: $msiPath"
}
Reset-DesktopAICompanionStagingDirectory `
    -Path $artifactStagingDirectory `
    -AllowedRoot $buildRoot `
    -TrustedRoot $repoRoot
$stagedMsiPath =
    Join-Path $artifactStagingDirectory "$artifactBaseName.msi"
$stagedMsiPath = Assert-DesktopAICompanionOutputFileSafe `
    -Path $stagedMsiPath `
    -TrustedRoot $artifactStagingDirectory `
    -ProtectedPaths @(
        $productPropsPath,
        $runtimeManifestPath,
        $generatedFragment
    ) `
    -ProtectedDirectories @(
        $outputDirectory,
        $stagingDirectory,
        $installerRoot
    )

Write-Host "Product : $productName $productVersion" -ForegroundColor DarkGray
Write-Host "WiX     : $wix" -ForegroundColor DarkGray
Write-Host "WiX ext : $resolvedWixExtensionRoot" -ForegroundColor DarkGray
Write-Host "Version : $wixVersion" -ForegroundColor DarkGray
Write-Host "Payload : $($runtimeFiles.Count) files from $stagingDirectory" -ForegroundColor DarkGray
Write-Host "Output  : $msiPath" -ForegroundColor DarkGray

$wixArguments = @(
    'build',
    $wixSourcePath,
    $generatedFragment,
    '-ext', $wixExtensionPaths[0],
    '-ext', $wixExtensionPaths[1],
    '-arch', 'x64',
    '-bindpath', $stagingDirectory,
    '-bindpath', $installerRoot,
    '-d', "ProductName=$productName",
    '-d', "Manufacturer=$manufacturer",
    '-d', "ProductVersion=$productVersion",
    '-d', "RepositoryUrl=$repositoryUrl",
    '-d', "ProductDescription=$productDescription",
    '-d', "UpgradeCode=$upgradeCode",
    '-d', "RegistryRoot=$registryRoot",
    '-d', "ScopedShutdownBinary=$nativeBinaryPath",
    '-d', "InstallFolderStateComponentGuid=$installFolderStateComponentGuid",
    '-d', "StartMenuFolderStateComponentGuid=$startMenuFolderStateComponentGuid",
    '-pdbtype', 'none',
    '-o', $stagedMsiPath
)
& $wix @wixArguments
if ($LASTEXITCODE -ne 0) { throw "WiX build failed (exit $LASTEXITCODE)." }

& (Join-Path $repoRoot 'packaging\Normalize-MsiDeterminism.ps1') `
    -MsiPath $stagedMsiPath `
    -IdentityNamespace $componentNamespace

# Sign HERE. The position is forced from both sides, not chosen:
#
#   * It cannot be earlier. Normalize-MsiDeterminism rewrites the whole file (it zeroes the compound-file
#     root timestamps with WriteAllBytes), which would invalidate a signature. It also REFUSES to run on an
#     already-signed MSI rather than silently breaking one, so signing before it is a hard error.
#   * It cannot be later. The next statement seals the staged file and takes the hash the validation copy is
#     compared against and that Publish-DesktopAICompanionAtomicFile enforces on the way into dist\. Signing after
#     that changes bytes those checks have already committed to. (That enforcement claim was FALSE until
#     2026-09-17: the publish helper accepted the hash and discarded it, along with eight of its other
#     nine parameters. It performs the check now.)
#
# Between the two, every downstream hash is computed over the SIGNED bytes and nothing else needs to know.
if (-not [string]::IsNullOrWhiteSpace($SigningCertThumbprint)) {
    & (Join-Path $repoRoot 'packaging\Invoke-Signtool.ps1') `
        -Path @($stagedMsiPath) `
        -Thumbprint $SigningCertThumbprint `
        -TimestampUrl $SignTimestampUrl
}

$sealedStagedMsi = Open-DesktopAICompanionSealedStagedFile `
    -Path $stagedMsiPath `
    -Root $artifactStagingDirectory
$stagedMsiSha256 = $sealedStagedMsi.ComputeHash('SHA256')
$validationMsiPath = Join-Path $artifactStagingDirectory (
    '.validation-' + [Guid]::NewGuid().ToString('N') + '.msi')
$validationMsiPath = Assert-DesktopAICompanionOutputFileSafe `
    -Path $validationMsiPath `
    -TrustedRoot $artifactStagingDirectory `
    -ProtectedPaths @(
        $productPropsPath,
        $runtimeManifestPath,
        $generatedFragment,
        $stagedMsiPath
    ) `
    -ProtectedDirectories @(
        $outputDirectory,
        $stagingDirectory,
        $installerRoot
    )
$sealedStagedMsi.CopyToFile($validationMsiPath)
$validationMsiInput = Open-DesktopAICompanionValidatedInputFile `
    -Path $validationMsiPath `
    -Root $artifactStagingDirectory
$validationPrimaryError = $null
try {
    if ($validationMsiInput.ComputeHash('SHA256') -cne
        $stagedMsiSha256) {
        throw (
            'MSI validation copy differs from the exact sealed staged ' +
            'artifact.')
    }

    & (Join-Path $repoRoot 'packaging\Test-MsiUpgradeSchedule.ps1') `
        -MsiPath $validationMsiPath `
        -SelfTest

    # The user-facing surface: an unreachable dialog, a pre-ticked destructive checkbox or a custom action
    # sequenced before the files it needs all build cleanly and pass ICE. Two of these were wrong in a
    # shipped build before this existed.
    & (Join-Path $repoRoot 'packaging\Test-MsiSurface.ps1') `
        -MsiPath $validationMsiPath

    Write-Host 'Running Windows Installer ICE validation...' -ForegroundColor Cyan
    # ICE91 warns whenever a file lives in a fixed per-user directory. This MSI is
    # deliberately Scope=perUser and cannot become per-machine, so ICE91's
    # ALLUSERS portability warning is inapplicable.
    # ICE61 fires because MajorUpgrade sets AllowSameVersionUpgrades="yes" (the Upgrade
    # table's VersionMax is inclusive so a rebuilt same version can replace the prior
    # install); that configuration is deliberate, so its same-version warning is suppressed.
    # All other standard ICEs run.
    if ($SkipValidation) {
        # NOT a return: the copy into dist\ happens after this try/catch/finally, so bailing out here
        # silently leaves the previous build in place while reporting success. Guard the ICE call only.
        Write-Host '  SKIPPED (-SkipValidation). This MSI is NOT release-quality.' -ForegroundColor Yellow
    }
    else {
        & $wix msi validate -sice ICE91 -sice ICE61 $validationMsiPath
        if ($LASTEXITCODE -ne 0) {
            throw "MSI validation failed (exit $LASTEXITCODE)."
        }
    }
}
catch {
    $validationPrimaryError = $_
    throw
}
finally {
    if ($null -ne $validationMsiInput) {
        $validationMsiInput.Dispose()
        $validationMsiInput = $null
    }
    if ($null -ne $validationMsiPath -and
        (Test-Path -LiteralPath $validationMsiPath)) {
        try {
            Remove-DesktopAICompanionSafeFile `
                -Path $validationMsiPath `
                -AllowedRoot $artifactStagingDirectory `
                -TrustedRoot $repoRoot
        }
        catch {
            if ($null -eq $validationPrimaryError) {
                throw
            }
            Write-Warning (
                'MSI validation-copy cleanup also failed; preserving the ' +
                "primary error. Cleanup error: $($_.Exception.Message)")
        }
    }
}

[void](Assert-DesktopAICompanionPathChainSafe `
    -Path $distributionDirectory `
    -TrustedRoot $repoRoot)
$msiPath = Assert-DesktopAICompanionOutputFileSafe `
    -Path $msiPath `
    -TrustedRoot $distributionDirectory `
    -ProtectedPaths @(
        $productPropsPath,
        $runtimeManifestPath,
        $generatedFragment,
        $stagedMsiPath
    ) `
    -ProtectedDirectories @(
        $outputDirectory,
        $stagingDirectory,
        $artifactStagingDirectory,
        $installerRoot
    )
# No .wixpdb handling: the build passes -pdbtype none, and a pdb would land beside the staged MSI, never in
# dist, so the assert-and-remove that sat here could never see a file (F022).
$publishMsiParameters = @{
    TemporaryPath = $stagedMsiPath
    DestinationPath = $msiPath
    TrustedRoot = $repoRoot
    ProtectedPaths = @(
        $productPropsPath,
        $runtimeManifestPath,
        $generatedFragment,
        $wixSourcePath,
        $licensePath,
        $fragmentGenerator
    )
    ProtectedDirectories = @(
        $outputDirectory,
        $stagingDirectory,
        $installerRoot
    )
    SealedTemporaryFile = $sealedStagedMsi
    ExpectedTemporarySha256 = $stagedMsiSha256
}
if ($msiDestinationExists) {
    $publishMsiParameters.ExpectedDestinationSha256 =
        $msiDestinationSha256
}
else {
    $publishMsiParameters.DestinationMustBeAbsent = $true
}
$msiPath = Publish-DesktopAICompanionAtomicFile @publishMsiParameters
[void](Assert-DesktopAICompanionPathChainSafe `
    -Path $msiPath `
    -TrustedRoot $repoRoot)

Write-Host ("MSI OK -> {0} ({1:N1} MB)" -f $msiPath, ((Get-Item -LiteralPath $msiPath).Length / 1MB)) -ForegroundColor Green
}
finally {
    if ($null -ne $validationMsiInput) {
        $validationMsiInput.Dispose()
    }
    if ($null -ne $sealedStagedMsi) {
        $sealedStagedMsi.Dispose()
    }
    foreach ($input in $retainedInputs) {
        $input.Dispose()
    }
}
