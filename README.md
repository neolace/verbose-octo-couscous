# sybase-aurora-etl

A daily, idempotent and deduplicating load from **Sybase (SAP ASE)** into an **existing Aurora PostgreSQL** table.

- **EventBridge Scheduler**: a dedicated schedule group and a daily schedule, with retries and a DLQ
- **AWS Lambda (.NET 10, arm64)**: streams the Sybase query into Aurora with binary `COPY`, deduplicates on a SHA-256 row-content hash, and writes an audit row per run
- **AWS CDK (TypeScript)**: private subnets are resolved from the existing VPC at synth time; cdk-nag AwsSolutions checks; KMS; alarms; dashboard
- **Docs**: [architecture](docs/architecture.md), [Well-Architected review](docs/well-architected.md), [configuration](docs/configuration.md), [local development](docs/local-development.md), [ADRs](docs/adr), [runbooks](docs/runbooks)

```mermaid
%%{init: {'theme':'dark'}}%%
flowchart LR
    sch["EventBridge Scheduler<br/>group + daily schedule"] --> fn["Lambda .NET 10<br/>(private subnets)"]
    fn --> syb[("Sybase ASE")]
    fn --> aur[("Aurora PostgreSQL<br/>ON CONFLICT (row_hash)")]
    fn --> cw["CloudWatch alarms → SNS"]
    sch -. undeliverable .-> dlq[("SQS DLQ")]
```

## Quick start (local)

```bash
cp local/.env.example local/.env
docker compose -f local/docker-compose.yml --env-file local/.env up -d
./local/run-local.sh             # loads 5 rows
./local/run-local.sh --force     # 0 inserted, 5 duplicates
```

## Build, test, deploy

```bash
dotnet build SybaseToAurora.sln
dotnet test --project tests/SybaseToAurora.Tests
ETL_INTEGRATION=1 dotnet test --project tests/SybaseToAurora.IntegrationTests   # docker compose running

cd infra && npm ci && npm run build && npm run lint && npm test

bash scripts/build-function.sh                  # Lambda bundle → artifacts/function
cd infra && npx cdk deploy -c env=dev           # see docs/runbooks/deploy.md first
```

Before the first deploy, replace every `REPLACE_ME` in `infra/config/dev.ts` / `prod.ts`. See [configuration](docs/configuration.md).

## Repository layout

| Path | Contents |
|---|---|
| `src/SybaseToAurora.Function` | Lambda handler and ETL job |
| `src/SybaseToAurora.LocalRunner` | Runs the same job against the docker databases |
| `tests/` | xUnit v3 unit and integration tests |
| `infra/` | CDK app, constructs, per-environment config, Jest + cdk-nag tests |
| `db/aurora/migrations`, `db/sybase/seed` | Target schema and audit table; local sample data |
| `local/` | docker-compose (Sybase + Postgres) and run scripts |
| `.github/workflows` | CI, and deploy to dev/prod via OIDC |
| `docs/` | Architecture, Well-Architected review, ADRs, runbooks |
