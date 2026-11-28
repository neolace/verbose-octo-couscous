#!/usr/bin/env bash
# Runs one ETL pass against the local docker-compose databases.
#   ./local/run-local.sh            # normal run (skips if today already succeeded)
#   ./local/run-local.sh --force    # reload; duplicates are skipped by row hash
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ENV_FILE="${ROOT}/local/.env"
[[ -f "${ENV_FILE}" ]] || cp "${ROOT}/local/.env.example" "${ENV_FILE}"
cd "${ROOT}"
dotnet run --project src/SybaseToAurora.LocalRunner -- --env "${ENV_FILE}" "$@"
