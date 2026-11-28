# Local development

## Prerequisites

- .NET SDK 10 or later (`global.json` rolls forward)
- Node.js 22 or later (CDK)
- Docker with Compose v2 (local databases)

## Start the databases

```bash
cp local/.env.example local/.env
docker compose -f local/docker-compose.yml --env-file local/.env up -d
docker compose -f local/docker-compose.yml logs -f sybase-seed   # wait for the seed to finish
```

| Service | Image | Port | Notes |
|---|---|---|---|
| `sybase` | `datagrip/sybase:16.0` | 5000 | SAP ASE developer build, local use only. User `sa` / `myPassword`, database `tradedb` |
| `sybase-seed` | same | – | Applies `db/sybase/seed/*.sql` with `isql` |
| `postgres` | `postgres:17.6` | 5432 | Stand-in for Aurora PostgreSQL. Applies `db/aurora/migrations` and creates login `etl_app` (member of `etl_writer`) |

```mermaid
%%{init: {'theme':'dark'}}%%
flowchart LR
    runner["LocalRunner<br/>(same EtlJob as Lambda)"] -- "ETL_SYBASE_CONNECTION" --> syb[("sybase :5000<br/>tradedb.trades")]
    runner -- "ETL_AURORA_CONNECTION" --> pg[("postgres :5432<br/>etl.trades · etl.run_audit")]
    seed["sybase-seed"] --> syb
    mig["db/aurora/migrations"] --> pg
```

## Run the job locally

```bash
./local/run-local.sh            # or ./local/run-local.ps1
./local/run-local.sh --force    # reload the same date: every row counts as a duplicate
./local/run-local.sh --force --run-date 2026-11-27
```

Inspect the results:

```bash
docker exec -it etl-postgres psql -U postgres -d etl -c \
  "select run_date, status, rows_read, rows_inserted, rows_duplicate, duration_ms from etl.run_audit order by started_at"
```

## Tests

```bash
dotnet test --project tests/SybaseToAurora.Tests                                  # unit tests
ETL_INTEGRATION=1 dotnet test --project tests/SybaseToAurora.IntegrationTests      # needs compose running
cd infra && npm ci && npm run build && npm run lint && npm test                    # CDK + cdk-nag
```

Integration tests truncate `etl.trades` and `etl.run_audit` and delete Sybase rows with `trade_id >= 100`.

## Reset

```bash
docker compose -f local/docker-compose.yml down -v
```
