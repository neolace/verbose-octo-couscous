# Runs one ETL pass against the local docker-compose databases.
#   ./local/run-local.ps1            # normal run (skips if today already succeeded)
#   ./local/run-local.ps1 --force    # reload; duplicates are skipped by row hash
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$envFile = Join-Path $root 'local/.env'
if (-not (Test-Path $envFile)) { Copy-Item (Join-Path $root 'local/.env.example') $envFile }
Push-Location $root
try {
  dotnet run --project src/SybaseToAurora.LocalRunner -- --env $envFile @args
  exit $LASTEXITCODE
} finally {
  Pop-Location
}
