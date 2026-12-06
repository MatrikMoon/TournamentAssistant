<#
.SYNOPSIS
    Downloads the build-time references for the PC plugin into <Destination>\<GameVersion>.

.DESCRIPTION
    The result is a Beat Saber install layout to pass to the plugin build as -p:BeatSaberDir
    (it also works as build-all-versions.ps1 -ReferencesRoot <Destination>):
        <Destination>\<GameVersion>\Beat Saber_Data\Managed   stripped game assemblies + BSIPA
        <Destination>\<GameVersion>\Libs                      BSIPA libs + TAAuth.dll
        <Destination>\<GameVersion>\Plugins                   mod dependencies from BeatMods

    Stripped game assemblies are cloned from beat-forge/beatsaber-stripped (branch version/<GameVersion>)
    and adjusted by .github/tools/RefFixups (needs the .NET SDK) so they compile like the real game's.
    Mods and libraries are listed with pinned URLs and MD5 hashes in .github/plugin-references.json.
    Nothing fetched here may be committed, cached or uploaded as an artifact.

    Works in Windows PowerShell 5.1 and PowerShell 7.
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$GameVersion,
    [string]$Destination = "Refs",
    [string]$Manifest
)

$ErrorActionPreference = "Stop"
# $PSScriptRoot is not available in param defaults on Windows PowerShell 5.1
if (-not $Manifest) { $Manifest = Join-Path $PSScriptRoot "..\plugin-references.json" }
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

$config = Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json
$mods = $config.mods.$GameVersion
if ($null -eq $mods) {
    throw "No mod references listed for game version $GameVersion in $Manifest"
}

New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$root = Join-Path (Resolve-Path -LiteralPath $Destination).Path $GameVersion
if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
$downloads = Join-Path ([IO.Path]::GetTempPath()) ("plugin-refs-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $downloads | Out-Null

function Get-VerifiedFile([string]$Url, [string]$Md5, [string]$OutFile) {
    Write-Host "Downloading $Url"
    Invoke-WebRequest -Uri $Url -OutFile $OutFile -UseBasicParsing -UserAgent "TournamentAssistant-CI"
    $actual = (Get-FileHash -LiteralPath $OutFile -Algorithm MD5).Hash.ToLowerInvariant()
    if ($actual -ne $Md5.ToLowerInvariant()) {
        throw "MD5 mismatch for ${Url}: expected $Md5, got $actual"
    }
}

try {
    $branch = "version/$GameVersion"
    Write-Host "Cloning $($config.strippedRepo) ($branch)"
    & git -c advice.detachedHead=false clone --quiet --depth 1 --branch $branch $config.strippedRepo $root
    if ($LASTEXITCODE -ne 0) { throw "Could not clone $branch from $($config.strippedRepo)" }
    Remove-Item -LiteralPath (Join-Path $root ".git") -Recurse -Force

    # Undo the parts of the stripped assemblies' virtualization that the C# compiler cannot consume.
    $fixupMode = $config.refFixups.$GameVersion
    if (-not $fixupMode) { $fixupMode = "devirtualize" }
    $fixupProject = Join-Path $PSScriptRoot "..\tools\RefFixups\RefFixups.csproj"
    & dotnet run --configuration Release --project $fixupProject -- (Join-Path $root "Beat Saber_Data\Managed") --mode $fixupMode
    if ($LASTEXITCODE -ne 0) { throw "RefFixups failed for $GameVersion" }

    foreach ($mod in $mods) {
        $zip = Join-Path $downloads ([guid]::NewGuid().ToString("N") + ".zip")
        Get-VerifiedFile $mod.url $mod.md5 $zip
        if ($mod.layout -eq "bsipa-installer") {
            # The BSIPA zip holds the installer layout: IPA/Data -> Beat Saber_Data, IPA/Libs -> Libs
            $unpacked = Join-Path $downloads ([guid]::NewGuid().ToString("N"))
            Expand-Archive -LiteralPath $zip -DestinationPath $unpacked -Force
            Copy-Item -Path (Join-Path $unpacked "IPA\Data\*") -Destination (Join-Path $root "Beat Saber_Data") -Recurse -Force
            New-Item -ItemType Directory -Force -Path (Join-Path $root "Libs") | Out-Null
            Copy-Item -Path (Join-Path $unpacked "IPA\Libs\*") -Destination (Join-Path $root "Libs") -Recurse -Force
        } else {
            Expand-Archive -LiteralPath $zip -DestinationPath $root -Force
        }
        Write-Host "  $($mod.name) $($mod.version)"
    }

    foreach ($lib in $config.libs) {
        $target = Join-Path $root $lib.target
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
        Get-VerifiedFile $lib.url $lib.md5 $target
        Write-Host "  $($lib.name)"
    }

    New-Item -ItemType Directory -Force -Path (Join-Path $root "Plugins") | Out-Null
    foreach ($required in @("Beat Saber_Data\Managed", "Libs", "Plugins")) {
        if (-not (Test-Path -LiteralPath (Join-Path $root $required) -PathType Container)) {
            throw "Reference folder missing after fetch: $required"
        }
    }
    Write-Host "References for $GameVersion ready in $root"
}
finally {
    Remove-Item -LiteralPath $downloads -Recurse -Force -ErrorAction SilentlyContinue
}
