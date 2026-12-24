#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Migrates stored files into the configured S3 bucket, and optionally imports an old Postgres replay database.

.DESCRIPTION
    Runs the server's one-shot maintenance modes in a throwaway container that shares the same .env and
    ./deployment/files volume as the live server. This is deliberately a script, not a startup step, so a
    freshly configured server never touches the database or object storage until you ask it to.

    With no arguments it migrates local files (images, custom sabers, replays under FileServerContent) into
    the bucket. Pass -PostgresUrl to also import an old Postgres replay database (ta_replays) into the SQLite
    replay metadata database (files/ReplayDatabase.db) and the bucket. The Postgres URL is passed on the
    command line and is never stored in .env.

    Safe to run while the server is up: it only copies data in.

.PARAMETER PostgresUrl
    An old Postgres replay database URL to import, e.g. postgres://user:pass@host:5432/db. Optional.

.EXAMPLE
    ./scripts/migrate-files-to-s3.ps1
    ./scripts/migrate-files-to-s3.ps1 -PostgresUrl postgres://ta:pass@postgres-testing:5432/ta_testing
#>
param(
    [string]$PostgresUrl = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    Write-Host "Migrating local files to object storage..." -ForegroundColor Cyan
    docker compose run --rm --no-deps -T tournament-assistant-server --migrate-files
    if ($LASTEXITCODE -ne 0) { throw "File migration failed with exit code $LASTEXITCODE" }

    if (-not [string]::IsNullOrWhiteSpace($PostgresUrl)) {
        Write-Host "Importing replays from Postgres..." -ForegroundColor Cyan
        docker compose run --rm --no-deps -T tournament-assistant-server --migrate-replays $PostgresUrl
        if ($LASTEXITCODE -ne 0) { throw "Replay import failed with exit code $LASTEXITCODE" }
    }

    Write-Host "Done." -ForegroundColor Green
}
finally {
    Pop-Location
}
