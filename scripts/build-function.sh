#!/usr/bin/env bash
# Builds the Lambda bundle consumed by the CDK app: artifacts/function/
#   - dotnet publish (Release, linux-arm64, ReadyToRun)
#   - RDS global CA bundle for Npgsql SSL Mode=VerifyFull
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT="${ROOT}/artifacts/function"
CA_URL="https://truststore.pki.rds.amazonaws.com/global/global-bundle.pem"

rm -rf "${OUT}"
dotnet publish "${ROOT}/src/SybaseToAurora.Function/SybaseToAurora.Function.csproj" \
  --configuration Release \
  --runtime linux-arm64 \
  --self-contained false \
  -p:PublishReadyToRun=true \
  --output "${OUT}" \
  -p:GenerateDocumentationFile=false

curl --fail --silent --show-error --location "${CA_URL}" --output "${OUT}/global-bundle.pem"
grep -q "BEGIN CERTIFICATE" "${OUT}/global-bundle.pem" || { echo "CA bundle download looks wrong" >&2; exit 1; }

echo "Lambda bundle ready: ${OUT}"
