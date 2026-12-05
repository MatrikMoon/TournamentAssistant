param(
    [string]$RepoRoot = ".",
    [switch]$SkipUi,
    [switch]$NoMerge,
    [string]$SourceBranch,
    [ValidateSet("All", "1.29.1", "1.34.2", "1.39.1", "1.40.8", "1.41.1", "1.42.0")]
    [string]$GameVersion = "All",
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$PluginVersion,
    [string]$ReferencesRoot,
    [string]$BeatSaberBaseDir = "O:\BSManager\BSInstances",
    [string]$OutputDirectory,
    [switch]$NoBuild,
    [switch]$KeepStage,
    [switch]$UseDeploymentSettings
)

$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path -LiteralPath $RepoRoot).Path
$artifactsRoot = Join-Path $repoRoot "Artifacts"
$pluginArtifactsDir = if ($OutputDirectory) {
    [IO.Path]::GetFullPath($OutputDirectory, $repoRoot)
} elseif ($PluginVersion) {
    Join-Path $artifactsRoot "$PluginVersion/PCVR"
} else {
    Join-Path $artifactsRoot "Plugin"
}

$branches = @(
    @{ Branch = "master"; Version = "1.29.1" },
    @{ Branch = "ssl-tauri-discord-1.34.2"; Version = "1.34.2" },
    @{ Branch = "ssl-tauri-discord-1.39.1"; Version = "1.39.1" },
    @{ Branch = "ssl-tauri-discord-1.40.8"; Version = "1.40.8" },
    @{ Branch = "ssl-tauri-discord-1.41.1"; Version = "1.41.1" },
    @{ Branch = "ssl-tauri-discord-1.42.0"; Version = "1.42.0" }
)
if ($GameVersion -ne "All") {
    $branches = @($branches | Where-Object { $_.Version -eq $GameVersion })
}

function Write-Section {
    param([string]$Message)
    Write-Host ""
    Write-Host "==== $Message ====" -ForegroundColor Cyan
}

function Require-Command {
    param([string]$CommandName)
    if (-not (Get-Command $CommandName -ErrorAction SilentlyContinue)) {
        throw "Required command not found: $CommandName"
    }
}

function Run-Step {
    param(
        [string]$WorkingDirectory,
        [string]$FilePath,
        [string[]]$Arguments = @()
    )

    Write-Host "[$WorkingDirectory] $FilePath $($Arguments -join ' ')"
    Push-Location $WorkingDirectory
    try {
        & $FilePath @Arguments
        if ($LASTEXITCODE -ne 0) {
            throw "Command failed with exit code $LASTEXITCODE"
        }
    }
    finally {
        Pop-Location
    }
}

function Ensure-Directory {
    param([string]$Path)
    if (-not (Test-Path $Path)) {
        New-Item -ItemType Directory -Path $Path | Out-Null
    }
}

function Get-GitOutput([string[]]$Arguments, [string]$WorkingDirectory = $repoRoot) {
    $output = & git -C $WorkingDirectory @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "git $($Arguments -join ' ') failed: $($output -join [Environment]::NewLine)"
    }
    return $output
}

function Resolve-VersionCommit([string]$Branch) {
    foreach ($ref in @("refs/heads/$Branch", "refs/remotes/origin/$Branch")) {
        $commit = & git -C $repoRoot rev-parse --verify --quiet "$ref^{commit}"
        if ($LASTEXITCODE -eq 0) { return $commit }
    }
    throw "Missing version branch $Branch. Fetch it from origin before building."
}

function Resolve-References([string]$Version) {
    foreach ($root in @($ReferencesRoot, $BeatSaberBaseDir)) {
        if (-not $root) { continue }
        $candidate = Join-Path ([IO.Path]::GetFullPath($root, $repoRoot)) $Version
        if ((Test-Path -LiteralPath (Join-Path $candidate "Beat Saber_Data/Managed") -PathType Container) -and
            (Test-Path -LiteralPath (Join-Path $candidate "Plugins") -PathType Container)) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }
    throw "No complete Beat Saber references found for $Version under '$ReferencesRoot' or '$BeatSaberBaseDir'."
}

function Get-DeploymentConstants {
    $values = @{}
    if ($UseDeploymentSettings) {
        $text = Get-Content -LiteralPath (Join-Path $repoRoot "TournamentAssistantShared/Constants.cs") -Raw
        foreach ($name in @("PLUGIN_VERSION", "PLUGIN_VERSION_CODE", "WEBSOCKET_VERSION", "WEBSOCKET_VERSION_CODE",
                "SERVER_VERSION", "SERVER_VERSION_CODE", "MASTER_SERVER", "MASTER_PORT", "MASTER_API_PORT")) {
            $match = [regex]::Match($text, "\b$name\s*=\s*([^;\r\n]+);")
            if (-not $match.Success) { throw "Missing deployment constant $name" }
            $values[$name] = $match.Groups[1].Value.Trim()
        }
    }
    if ($PluginVersion) {
        $major, $minor, $patch = $PluginVersion.Split(".")
        $values["PLUGIN_VERSION"] = '"{0}"' -f $PluginVersion
        $values["PLUGIN_VERSION_CODE"] = [string]([int]$major * 1000 + [int]$minor * 100 + [int]$patch * 10)
    }
    return $values
}

function Set-StagedBuildSettings([string]$Stage, [string]$Version, [hashtable]$Constants) {
    $project = Join-Path $Stage "TournamentAssistant/TournamentAssistant.csproj"
    $xml = [xml]::new()
    $xml.PreserveWhitespace = $true
    $xml.Load($project)
    foreach ($copyTarget in $xml.SelectNodes("/*[local-name()='Project']/*[local-name()='Target'][@Name='CopyOutputToDestinationFolder']")) {
        $copyTarget.SetAttribute("Condition", "false")
    }

    $songDetail = Join-Path $Stage "TournamentAssistant/UI/ViewControllers/SongDetail.cs"
    if ([version]$Version -ge [version]"1.39.1" -and
        (Select-String -LiteralPath $songDetail -SimpleMatch "#if TA_MODERN_BEATMAPS" -Quiet)) {
        foreach ($defineConstants in $xml.SelectNodes("//*[local-name()='DefineConstants']")) {
            if (($defineConstants.InnerText -split ";") -notcontains "TA_MODERN_BEATMAPS") {
                $defineConstants.InnerText += ";TA_MODERN_BEATMAPS"
            }
        }
        if (-not $xml.SelectSingleNode("//*[local-name()='Reference'][@Include='MediaLoader']")) {
            $namespace = $xml.DocumentElement.NamespaceURI
            $itemGroup = $xml.CreateElement("ItemGroup", $namespace)
            $reference = $xml.CreateElement("Reference", $namespace)
            $reference.SetAttribute("Include", "MediaLoader")
            $hintPath = $xml.CreateElement("HintPath", $namespace)
            $hintPath.InnerText = '$(BeatSaberDir)\Beat Saber_Data\Managed\MediaLoader.dll'
            $private = $xml.CreateElement("Private", $namespace)
            $private.InnerText = "False"
            [void]$reference.AppendChild($hintPath)
            [void]$reference.AppendChild($private)
            [void]$itemGroup.AppendChild($reference)
            [void]$xml.DocumentElement.AppendChild($itemGroup)
        }
    }
    $xml.Save($project)

    $manifestPath = Join-Path $Stage "TournamentAssistant/manifest.json"
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    $manifest.gameVersion = $Version
    if ($PluginVersion) { $manifest.version = $PluginVersion }
    $manifest | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath $manifestPath -Encoding utf8

    if ($Constants.Count -gt 0) {
        $constantsPath = Join-Path $Stage "TournamentAssistantShared/Constants.cs"
        $text = [IO.File]::ReadAllText($constantsPath)
        foreach ($name in $Constants.Keys) {
            $pattern = [regex]::new("(\b$name\s*=\s*)[^;\r\n]+;")
            if (-not $pattern.IsMatch($text)) { throw "Missing staged constant $name" }
            $value = $Constants[$name]
            $text = $pattern.Replace($text, { param($match) $match.Groups[1].Value + $value + ";" }, 1)
        }
        [IO.File]::WriteAllText($constantsPath, $text)
    }
}

function Export-PluginSource([string]$Tree, [string]$Stage, [string]$RunDirectory, [string]$Version) {
    $archive = Join-Path $RunDirectory "$Version.zip"
    Run-Step $repoRoot "git" @("archive", "--format=zip", "--output=$archive", $Tree,
        "Directory.Build.props", "TournamentAssistant", "TournamentAssistantShared", "TARF/tarf.proto")
    Expand-Archive -LiteralPath $archive -DestinationPath $Stage

    $protoEntry = Get-GitOutput @("ls-tree", $Tree, "--", "TournamentAssistantProtos")
    if ($protoEntry -notmatch '^160000 commit ([0-9a-f]+)\s') {
        throw "Missing TournamentAssistantProtos submodule entry for $Version"
    }
    $protoCommit = $Matches[1]
    $protoRepo = Join-Path $repoRoot "TournamentAssistantProtos"
    $protoArchive = Join-Path $RunDirectory "$Version-protos.zip"
    Run-Step $protoRepo "git" @("archive", "--format=zip", "--output=$protoArchive", $protoCommit)
    Expand-Archive -LiteralPath $protoArchive -DestinationPath (Join-Path $Stage "TournamentAssistantProtos")
}

function Copy-DirectoryContents {
    param(
        [string]$SourceDir,
        [string]$DestinationDir
    )

    Ensure-Directory $DestinationDir
    Copy-Item (Join-Path $SourceDir "*") $DestinationDir -Recurse -Force
}

function Restore-TrackedBuildChanges {
    Push-Location $repoRoot
    try {
        & git restore --worktree -- .
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to restore tracked build changes in the repository."
        }

        $submodulePaths = (& git config --file .gitmodules --get-regexp path 2>$null) |
        ForEach-Object { ($_ -split '\s+', 2)[1] }

        foreach ($submodulePath in $submodulePaths) {
            $fullPath = Join-Path $repoRoot $submodulePath
            if (-not (Test-Path $fullPath)) {
                continue
            }

            Push-Location $fullPath
            try {
                & git restore --worktree -- .
                if ($LASTEXITCODE -ne 0) {
                    throw "Failed to restore tracked build changes in submodule $submodulePath."
                }
            }
            finally {
                Pop-Location
            }
        }
    }
    finally {
        Pop-Location
    }
}

function Build-Ui([string]$SourceCommit) {
    $status = Get-GitOutput @("status", "--porcelain")
    if ($status) { throw "The UI build requires a clean working tree. Use -SkipUi for a plugin-only build." }
    $currentBranch = Get-GitOutput @("branch", "--show-current")
    if (-not $currentBranch) { throw "The UI build requires a checked-out branch." }

    $uiDir = Join-Path $repoRoot "TournamentAssistantUI"
    $uiWebBuildDir = Join-Path $uiDir "build"
    $tauriExePath = Join-Path $uiDir "src-tauri/target/release/taui.exe"
    Write-Section "Building UI from $SourceCommit"
    Run-Step $repoRoot "git" @("checkout", "--detach", $SourceCommit)
    try {
        $uiArtifactsDir = Join-Path $artifactsRoot "UI"
        $uiWebArtifactsDir = Join-Path $uiArtifactsDir "Website"
        $uiDesktopArtifactsDir = Join-Path $uiArtifactsDir "Desktop"

        Ensure-Directory $uiArtifactsDir
        Ensure-Directory $uiWebArtifactsDir
        Ensure-Directory $uiDesktopArtifactsDir

        Run-Step -WorkingDirectory $uiDir -FilePath "powershell" -Arguments @("-ExecutionPolicy", "Bypass", "-File", ".\build_protos.ps1")
        Run-Step -WorkingDirectory $uiDir -FilePath "npm" -Arguments @("install")
        Run-Step -WorkingDirectory $uiDir -FilePath "npm" -Arguments @("run", "build")

        if (-not (Test-Path $uiWebBuildDir)) {
            throw "UI web build output not found: $uiWebBuildDir"
        }

        Copy-DirectoryContents -SourceDir $uiWebBuildDir -DestinationDir $uiWebArtifactsDir
        Write-Host "Copied website build -> $uiWebArtifactsDir" -ForegroundColor Green

        Run-Step -WorkingDirectory $uiDir -FilePath "npm" -Arguments @("run", "tauri", "build")

        if (-not (Test-Path $tauriExePath)) {
            throw "Tauri exe not found: $tauriExePath"
        }

        Copy-Item $tauriExePath (Join-Path $uiDesktopArtifactsDir "taui.exe") -Force
        Write-Host "Copied desktop build -> $uiDesktopArtifactsDir\taui.exe" -ForegroundColor Green
    }
    finally {
        try { Restore-TrackedBuildChanges }
        finally { Run-Step $repoRoot "git" @("checkout", $currentBranch) }
    }
}

Require-Command "git"
if (-not $NoBuild) { Require-Command "dotnet" }
if (-not $SkipUi -and -not $NoBuild) { Require-Command "npm" }

$sourceCommit = $null
if (-not $NoMerge -or (-not $SkipUi -and -not $NoBuild)) {
    $sourceRef = if ($SourceBranch) { $SourceBranch } else { "HEAD" }
    $sourceCommit = Get-GitOutput @("rev-parse", "--verify", "--end-of-options", "$sourceRef^{commit}")
}
if (-not $SkipUi -and -not $NoBuild) { Build-Ui $sourceCommit }

$constants = Get-DeploymentConstants
$stageParent = Join-Path $repoRoot ".build/build-all-versions"
Ensure-Directory $stageParent
$stageParent = (Resolve-Path -LiteralPath $stageParent).Path
$runDirectory = Join-Path $stageParent ([guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $runDirectory | Out-Null
$packageLinks = @()
$succeeded = $false

try {
    $packages = Join-Path $repoRoot "packages"
    if (-not $NoBuild -and -not (Test-Path -LiteralPath $packages -PathType Container)) {
        throw "NuGet packages directory is missing: $packages"
    }

    foreach ($entry in $branches) {
        $branch = $entry.Branch
        $version = $entry.Version
        Write-Section "Branch: $branch | Version: $version"
        $commit = Resolve-VersionCommit $branch
        $tree = $commit
        if (-not $NoMerge -and $commit -ne $sourceCommit) {
            $merge = @(Get-GitOutput @("merge-tree", "--write-tree", $commit, $sourceCommit))
            $tree = $merge[0]
        }

        $stage = Join-Path $runDirectory $version
        Export-PluginSource $tree $stage $runDirectory $version
        Set-StagedBuildSettings $stage $version $constants
        if ($NoBuild) { continue }

        $beatSaberDir = Resolve-References $version
        $packageLink = Join-Path $stage "packages"
        $linkType = if ($IsWindows) { "Junction" } else { "SymbolicLink" }
        New-Item -ItemType $linkType -Path $packageLink -Target $packages | Out-Null
        $packageLinks += $packageLink
        $project = Join-Path $stage "TournamentAssistant/TournamentAssistant.csproj"
        Run-Step $stage "dotnet" @("build", $project, "-c", "Release", "-p:BeatSaberDir=$beatSaberDir")

        $builtDll = Join-Path $stage "TournamentAssistant/bin/Release/TournamentAssistant.dll"
        if (-not (Test-Path -LiteralPath $builtDll -PathType Leaf)) { throw "Build output missing: $builtDll" }
        Ensure-Directory $pluginArtifactsDir
        $artifact = Join-Path $pluginArtifactsDir "TournamentAssistant_$version.dll"
        Copy-Item -LiteralPath $builtDll -Destination $artifact -Force
        Write-Host "Artifact: $artifact" -ForegroundColor Green
    }
    $succeeded = $true
}
finally {
    if ($NoBuild -or $KeepStage -or -not $succeeded) {
        Write-Host "Staged sources: $runDirectory" -ForegroundColor Yellow
    } else {
        $target = (Resolve-Path -LiteralPath $runDirectory).Path
        if ($target -ne $runDirectory -or (Split-Path -Parent $target) -ne $stageParent -or
            (Get-Item -LiteralPath $target).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw "Unexpected staging cleanup path: $target"
        }
        foreach ($link in $packageLinks) {
            [IO.Directory]::Delete($link)
        }
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}
