#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Migrates stored files into the configured S3 bucket.

.DESCRIPTION
    Runs the server's one-shot maintenance mode in a throwaway container that shares the same .env and
    ./deployment/files volume as the live server. This is deliberately a script, not a startup step, so a
    freshly configured server never touches the database or object storage until you ask it to.

    Local files (images, custom sabers under FileServerContent) are always migrated. Pass -IncludeReplays
    to also move the Postgres replay archive into the bucket (this reads from the production replay database).

    Safe to run while the server is up: it only copies data into the bucket.

.PARAMETER IncludeReplays
    Also migrate the Postgres replay archive to object storage.

.EXAMPLE
    ./scripts/migrate-files-to-s3.ps1
    ./scripts/migrate-files-to-s3.ps1 -IncludeReplays
#>
param(
    [switch]$IncludeReplays
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    $mode = if ($IncludeReplays) { "--migrate-replays" } else { "--migrate-files" }
    Write-Host "Running server maintenance: $mode" -ForegroundColor Cyan
    docker compose run --rm --no-deps -T tournament-assistant-server $mode
    if ($LASTEXITCODE -ne 0) { throw "Migration failed with exit code $LASTEXITCODE" }
    Write-Host "Done." -ForegroundColor Green
}
finally {
    Pop-Location
}
