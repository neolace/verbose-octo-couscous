# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

A daily ETL. EventBridge Scheduler (dedicated schedule group) invokes a .NET 10 Lambda. The Lambda runs a configured SQL query on Sybase ASE and loads the result into an **existing** Aurora PostgreSQL table, deduplicated by a SHA-256 row-content hash. Infrastructure is AWS CDK in TypeScript (`infra/`).

## Commands

```bash
# .NET (solution root). global.json selects the Microsoft.Testing.Platform runner: use `dotnet test --project`.
dotnet build SybaseToAurora.sln
dotnet test --project tests/SybaseToAurora.Tests
dotnet test --project tests/SybaseToAurora.Tests -- --filter-method "*RowHasherTests.Hash_IsIndependentOfColumnOrder"
ETL_INTEGRATION=1 dotnet test --project tests/SybaseToAurora.IntegrationTests   # needs local/docker-compose.yml up (skipped otherwise)
bash scripts/build-function.sh        # Release publish linux-arm64 + RDS CA bundle → artifacts/function (bin/app.ts requires it)

# CDK (infra/)
npm ci && npm run build && npm run lint && npm test
npx jest -t "network resolution"      # single describe/test
npx cdk synth -c env=dev              # real VPC lookup; needs AWS credentials

# Local end-to-end
docker compose -f local/docker-compose.yml --env-file local/.env up -d
./local/run-local.sh [--force] [--run-date YYYY-MM-DD]
```

## Architecture (the parts that span files)

- **Run flow** (`EtlJob.RunAsync`): resolve the run date (payload `runDate` → scheduler `scheduledTime` → today UTC) → `RunAuditRepository.TryStartAsync` takes a `pg_advisory_xact_lock` and skips if that date already SUCCEEDED (unless `force`) → `LoadOnceAsync` opens one Aurora transaction, streams `SybaseReader` → `AuroraWriter.LoadAsync` (binary COPY into temp `etl_staging`, then `INSERT … SELECT DISTINCT ON (row_hash) … ON CONFLICT (row_hash) DO NOTHING`) → marks the audit row SUCCEEDED **in the same transaction** → commit. Transient faults (`EtlJob.IsTransient`) retry the whole attempt with Polly. Failures write FAILED on a fresh connection and rethrow.
- **Target table contract**: business columns named exactly like the query's result columns, plus `row_hash bytea PK`, `run_id uuid`, `loaded_at`. `AuroraWriter.MapColumns` fails the run on any mismatch. Schema lives in `db/aurora/migrations`.
- **Row hash** (`RowHasher`): the canonical form is load-bearing. Changing it re-keys every existing row. A golden-value test (`Hash_IsStableAcrossReleases`) guards it; follow `docs/adr/0001-row-hash-dedup.md` and bump `AlgorithmVersion` instead of editing the golden value.
- **Lambda/Powertools isolation**: `EtlJob` depends only on `IEtlObserver`. `Function.cs` adapts it to Powertools (logs, EMF metrics with the `Service` dimension). `LocalRunner` and the integration tests use their own observers. CDK alarms in `etl-monitoring.ts` reference those metric names: keep them in sync.
- **Network**: `infra/lib/network/resolve-network.ts` resolves private subnets from `Vpc.fromLookup` at synth time (never hard-coded; it rejects public subnets and fewer than `minAzs` AZs). `cdk.context.json` caches the lookup and is committed. Tests stub the lookup via context in `infra/test/helpers.ts` (they discover the context key from a probe synth).
- **cdk-nag v3**: uses `Validations.of(app).addPlugins(new AwsSolutionsChecks(app))`. Synth throws on any unacknowledged finding. Acknowledgements are finding-specific (`'AwsSolutions::AwsSolutions-IAM5[Resource::…]'`) via `Validations.of(construct).acknowledge(...)`. A new IAM wildcard fails the cdk-nag test.
- **Config**: everything environment-specific lives in `infra/config/{dev,prod}.ts` (`REPLACE_ME` placeholders). The Lambda gets only non-secret env vars and secret ARNs.

## Conventions

- `TreatWarningsAsErrors` with `AnalysisLevel=latest-recommended`. Package versions are central in `Directory.Packages.props`.
- Docs: every Mermaid block starts with `%%{init: {'theme':'dark'}}%%`. Runbooks follow When to use → Impact → Diagnose → Resolve → Verify and are indexed in `docs/runbooks/README.md`. Each alarm must appear in `docs/runbooks/alarm-reference.md`.
