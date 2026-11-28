# Builds the Lambda bundle consumed by the CDK app: artifacts/function/
#   - dotnet publish (Release, linux-arm64, ReadyToRun)
#   - RDS global CA bundle for Npgsql SSL Mode=VerifyFull
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'artifacts/function'
$caUrl = 'https://truststore.pki.rds.amazonaws.com/global/global-bundle.pem'

if (Test-Path $out) { Remove-Item -Recurse -Force $out }

dotnet publish (Join-Path $root 'src/SybaseToAurora.Function/SybaseToAurora.Function.csproj') `
  --configuration Release `
  --runtime linux-arm64 `
  --self-contained false `
  -p:PublishReadyToRun=true `
  --output $out
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

Invoke-WebRequest -Uri $caUrl -OutFile (Join-Path $out 'global-bundle.pem')
if (-not (Select-String -Path (Join-Path $out 'global-bundle.pem') -Pattern 'BEGIN CERTIFICATE' -Quiet)) {
  throw 'CA bundle download looks wrong'
}

Write-Host "Lambda bundle ready: $out"
