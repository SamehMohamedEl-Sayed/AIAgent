<#
.SYNOPSIS
    Creates, applies and packages Entity Framework Core migrations.

.DESCRIPTION
    Wraps the dotnet-ef tooling with the project paths this solution uses.

    For production, prefer 'bundle': it produces a self-contained executable
    that applies migrations without needing the SDK or the application on the
    deployment host, which keeps schema changes an explicit, auditable step.

.PARAMETER Action
    add | apply | remove | list | script | bundle

.PARAMETER Name
    Migration name. Required for 'add'.

.PARAMETER Provider
    SqlServer or Sqlite. Determines the design-time connection string.

.EXAMPLE
    ./scripts/database/manage-migrations.ps1 -Action add -Name AddWakalaTables

.EXAMPLE
    ./scripts/database/manage-migrations.ps1 -Action bundle
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('add', 'apply', 'remove', 'list', 'script', 'bundle')]
    [string]$Action,

    [string]$Name,

    [ValidateSet('SqlServer', 'Sqlite')]
    [string]$Provider = 'Sqlite',

    [string]$ConnectionString
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)

$startupProject = Join-Path $root 'src/AgentSystem.API'
$migrationsProject = Join-Path $root 'src/AgentSystem.Infrastructure'

if (-not (dotnet tool list --global | Select-String 'dotnet-ef')) {
    Write-Host "Installing dotnet-ef..." -ForegroundColor Cyan
    dotnet tool install --global dotnet-ef
}

if (-not $ConnectionString) {
    $ConnectionString = if ($Provider -eq 'Sqlite') {
        'Data Source=agentsystem-design.db'
    }
    else {
        'Server=localhost;Database=AgentSystem;Trusted_Connection=True;TrustServerCertificate=True'
    }
}

# The design-time factory reads these, so the same script works for either provider.
$env:ConnectionStrings__Default = $ConnectionString
$env:Infrastructure__DatabaseProvider = $Provider

Write-Host "Provider: $Provider" -ForegroundColor Cyan

switch ($Action) {
    'add' {
        if (-not $Name) { throw "A migration name is required. Pass -Name." }

        dotnet ef migrations add $Name `
            --project $migrationsProject `
            --startup-project $startupProject `
            --output-dir Persistence/Migrations
    }

    'apply' {
        dotnet ef database update `
            --project $migrationsProject `
            --startup-project $startupProject
    }

    'remove' {
        dotnet ef migrations remove `
            --project $migrationsProject `
            --startup-project $startupProject
    }

    'list' {
        dotnet ef migrations list `
            --project $migrationsProject `
            --startup-project $startupProject
    }

    'script' {
        # An idempotent script can be applied to a database at any migration
        # level, which suits environments where the current state is unknown.
        $output = Join-Path $root 'artifacts/migrations.sql'
        New-Item -ItemType Directory -Force -Path (Split-Path $output) | Out-Null

        dotnet ef migrations script `
            --idempotent `
            --project $migrationsProject `
            --startup-project $startupProject `
            --output $output

        Write-Host "Wrote $output" -ForegroundColor Green
    }

    'bundle' {
        $output = Join-Path $root 'artifacts/efbundle'
        New-Item -ItemType Directory -Force -Path (Split-Path $output) | Out-Null

        dotnet ef migrations bundle `
            --project $migrationsProject `
            --startup-project $startupProject `
            --output $output `
            --force

        Write-Host "Wrote $output" -ForegroundColor Green
        Write-Host "Apply it with:  ./efbundle --connection `"<connection string>`""
    }
}
