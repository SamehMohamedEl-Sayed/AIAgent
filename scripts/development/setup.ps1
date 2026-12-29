<#
.SYNOPSIS
    Prepares a local development environment for AgentSystem.

.DESCRIPTION
    Verifies the toolchain, restores and builds the solution, generates
    development secrets, optionally starts the Docker stack, and pulls the
    local models the default configuration expects.

.PARAMETER SkipDocker
    Skip starting the Docker Compose stack.

.PARAMETER SkipModels
    Skip pulling Ollama models (they are several gigabytes).

.EXAMPLE
    ./scripts/development/setup.ps1
#>
[CmdletBinding()]
param(
    [switch]$SkipDocker,
    [switch]$SkipModels
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)

Write-Host "AgentSystem development setup" -ForegroundColor Cyan
Write-Host "Solution root: $root"

# --- Toolchain ------------------------------------------------------------

$sdk = (dotnet --version)
Write-Host "`n.NET SDK: $sdk"

if ([version]($sdk -split '-')[0] -lt [version]'10.0.100') {
    throw "The .NET 10 SDK (10.0.100 or later) is required. Install it from https://dot.net."
}

# --- Development secrets --------------------------------------------------
# Generated locally rather than committed, so no real key ever reaches source
# control. They are stored in the user-secrets store, not in appsettings.

Write-Host "`nGenerating development secrets..." -ForegroundColor Cyan

$apiProject = Join-Path $root 'src/AgentSystem.API/AgentSystem.API.csproj'

dotnet user-secrets init --project $apiProject | Out-Null

$signingKey = [Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(48))
$encryptionKey = [Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32))

dotnet user-secrets set 'Security:Jwt:SigningKey' $signingKey --project $apiProject | Out-Null
dotnet user-secrets set 'Security:EncryptionKey' $encryptionKey --project $apiProject | Out-Null

Write-Host "  JWT signing key and AES encryption key written to user secrets."

# --- Build ----------------------------------------------------------------

Write-Host "`nRestoring and building..." -ForegroundColor Cyan
dotnet restore (Join-Path $root 'AgentSystem.sln')
dotnet build (Join-Path $root 'AgentSystem.sln') --configuration Debug --no-restore

# --- Docker stack ---------------------------------------------------------

if (-not $SkipDocker) {
    if (Get-Command docker -ErrorAction SilentlyContinue) {
        Write-Host "`nStarting the Docker Compose stack..." -ForegroundColor Cyan
        docker compose -f (Join-Path $root 'docker/docker-compose.yml') up -d sqlserver postgres redis rabbitmq ollama seq
        Write-Host "  Waiting for the databases to accept connections..."
        Start-Sleep -Seconds 20
    }
    else {
        Write-Warning "Docker was not found; skipping the container stack. The SQLite development profile still works."
    }
}

# --- Local models ---------------------------------------------------------

if (-not $SkipModels -and (Get-Command docker -ErrorAction SilentlyContinue)) {
    Write-Host "`nPulling local models (this can take several minutes)..." -ForegroundColor Cyan
    docker compose -f (Join-Path $root 'docker/docker-compose.yml') exec -T ollama ollama pull llama3.1
    docker compose -f (Join-Path $root 'docker/docker-compose.yml') exec -T ollama ollama pull nomic-embed-text
}

# --- Done -----------------------------------------------------------------

Write-Host "`nSetup complete." -ForegroundColor Green
Write-Host @"

Next steps:
  Run the API             dotnet run --project src/AgentSystem.API
  Swagger UI              https://localhost:60145/swagger
  Seeded administrator    admin@agentsystem.local / ChangeMe!123
  Run the tests           dotnet test
  Generate the PDF docs   dotnet run --project tools/AgentSystem.DocGen

The development profile uses SQLite and an in-memory vector store, so no
container is required to get started.
"@
