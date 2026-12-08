#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Points every tournament in the database at one server address and port.

.DESCRIPTION
    Runs the server's one-shot maintenance mode in a throwaway container that shares the same .env and
    ./deployment/files volume as the live server. Used after the move to a single port so existing
    tournaments advertise the new endpoint (e.g. 443) to clients.

    The running server caches tournaments in memory, so restart it afterwards (docker compose restart) for
    the change to take effect on connected clients.

.PARAMETER Address
    The server address clients should connect to (e.g. server.ta.artemis.shyyluna.dev).

.PARAMETER Port
    The public port (e.g. 443).

.PARAMETER WebsocketPort
    The websocket port. Defaults to the same value as Port (single-port architecture).

.PARAMETER ServerName
    Optional display name to set on every tournament's server entry.

.EXAMPLE
    ./scripts/set-tournament-server.ps1 -Address server.ta.artemis.shyyluna.dev -Port 443
    ./scripts/set-tournament-server.ps1 -Address server.ta.artemis.shyyluna.dev -Port 443 -ServerName "TA"
#>
param(
    [Parameter(Mandatory = $true)][string]$Address,
    [Parameter(Mandatory = $true)][int]$Port,
    [int]$WebsocketPort = 0,
    [string]$ServerName = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    if ($WebsocketPort -eq 0) { $WebsocketPort = $Port }

    $argsList = @("--set-tournament-server", $Address, "$Port", "$WebsocketPort")
    if (-not [string]::IsNullOrWhiteSpace($ServerName)) { $argsList += $ServerName }

    Write-Host "Setting all tournaments to $Address (port $Port, websocket $WebsocketPort)" -ForegroundColor Cyan
    docker compose run --rm --no-deps -T tournament-assistant-server @argsList
    if ($LASTEXITCODE -ne 0) { throw "Update failed with exit code $LASTEXITCODE" }
    Write-Host "Done. Restart the server (docker compose restart) to push the change to clients." -ForegroundColor Green
}
finally {
    Pop-Location
}
