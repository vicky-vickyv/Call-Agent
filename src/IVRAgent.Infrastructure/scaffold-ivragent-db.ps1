# Re-scaffold IvrAgentDbContext and its entities from the IVRAgent database (database-first, no migrations).
#
# Run (the connection string is yours: none is kept in this file):
#   .\scaffold-ivragent-db.ps1 -ConnectionString "Server=.\SQLEXPRESS;Database=Call Agent;Trusted_Connection=True;TrustServerCertificate=True;"
#
# Needs the EF tool once:  dotnet tool install --global dotnet-ef

param(
    [Parameter(Mandatory = $true)]
    [string]$ConnectionString
)

$ErrorActionPreference = "Stop"

# The tables of the IVRAgent database that the app reads and writes through EF. The other tables of Sql\*.sql (CallTurn, CallStep,
# CallAnalysis, CallAnalysisIssue, CallSecondTranscript, PostCallJob) are written with plain SQL and are not scaffolded.
$tables = @("dbo.AgentRequest", "dbo.AppUser", "dbo.CallerAccess", "dbo.CallHistory", "dbo.Meeting", "dbo.MeetingEvent")

$infraDir = $PSScriptRoot
$srcDir = Split-Path -Parent $infraDir
$repoRoot = Split-Path -Parent $srcDir
$entities = Join-Path $srcDir "IVRAgent.Domain\Entities\IvrAgent"
$persistenceDir = Join-Path $infraDir "Persistence"
$tempDir = Join-Path $persistenceDir "_IvrAgentScaffold"

if (-not (Test-Path (Join-Path $infraDir "IVRAgent.Infrastructure.csproj"))) {
    Write-Host "Could not find IVRAgent.Infrastructure project." -ForegroundColor Red
    exit 1
}

Push-Location $repoRoot
try {
    Write-Host "Scaffolding IvrAgentDbContext from the IVRAgent database..." -ForegroundColor Cyan
    Write-Host "Project: IVRAgent.Infrastructure | Startup: IVRAgent.Api" -ForegroundColor DarkGray

    if (Test-Path $tempDir) { Remove-Item $tempDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $entities | Out-Null

    $tableArgs = $tables | ForEach-Object { "--table"; $_ }

    dotnet ef dbcontext scaffold $ConnectionString Microsoft.EntityFrameworkCore.SqlServer `
        --project "src\IVRAgent.Infrastructure\IVRAgent.Infrastructure.csproj" `
        --startup-project "src\IVRAgent.Api\IVRAgent.Api.csproj" `
        --output-dir "Persistence\_IvrAgentScaffold" `
        --context-dir "Persistence\_IvrAgentScaffold" `
        --context IvrAgentDbContext `
        --namespace IVRAgent.Domain.Entities.IvrAgent `
        --context-namespace IVRAgent.Infrastructure.Persistence `
        --no-onconfiguring `
        --force `
        @tableArgs

    if ($LASTEXITCODE -ne 0) {
        Write-Host "Scaffold failed." -ForegroundColor Red
        exit $LASTEXITCODE
    }

    # One folder, one context: replace the entities and the context with the scaffolded ones.
    Get-ChildItem $entities -Filter *.cs -File -ErrorAction SilentlyContinue | Remove-Item -Force
    Get-ChildItem $tempDir -Filter *.cs -File |
        Where-Object { $_.Name -ne "IvrAgentDbContext.cs" } |
        ForEach-Object { Copy-Item $_.FullName (Join-Path $entities $_.Name) -Force }
    Copy-Item (Join-Path $tempDir "IvrAgentDbContext.cs") (Join-Path $persistenceDir "IvrAgentDbContext.cs") -Force

    Remove-Item $tempDir -Recurse -Force

    Write-Host ""
    Write-Host "Done. Entities -> Domain\Entities\IvrAgent | context -> Persistence\IvrAgentDbContext.cs" -ForegroundColor Green
    Write-Host "Next: git diff (a hand edit of those files is replaced), then dotnet build src\IVRAgent.Api\IVRAgent.Api.csproj"
}
finally {
    Pop-Location
}
