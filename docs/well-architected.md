# AWS Well-Architected review

How the design addresses each of the six pillars, with the concrete control and where it lives.
Gaps are listed honestly at the end of each pillar.

```mermaid
%%{init: {'theme':'dark'}}%%
mindmap
  root((sybase-aurora-etl))
    Operational Excellence
      IaC + cdk-nag
      Runbooks + alarm reference
      Structured logs, EMF metrics, X-Ray
      Audit table per run
    Security
      Private subnets only
      Egress-only SG
      Secrets Manager, no secrets in env
      KMS CMK, rotation
      TLS VerifyFull
      Least-privilege IAM, OIDC CI
    Reliability
      Idempotent by run date
      Atomic load transaction
      Retries + DLQ
      Reserved concurrency 1
      Stale-data alarm
    Performance Efficiency
      Streaming read
      Binary COPY
      Set-based dedup insert
      arm64 + ReadyToRun
    Cost Optimization
      Pay-per-run Lambda
      No always-on compute
      Log retention
    Sustainability
      Graviton
      Daily batch, no polling
      Only new rows written
```

## 1. Operational Excellence

| Practice | Implementation |
|---|---|
| Everything as code | CDK app in `infra/`, schema in `db/aurora/migrations`, CI/CD in `.github/workflows` |
| Guardrails in the pipeline | cdk-nag `AwsSolutionsChecks` fails synth on unacknowledged findings. Each acknowledgement is finding-specific with a written reason (`infra/lib/constructs/*.ts`) |
| Observability | Powertools JSON logs with the scheduler `executionId` as correlation ID; EMF metrics `RowsRead/RowsInserted/RowsDuplicate/DurationMs/RunSucceeded/RunFailed`; X-Ray active tracing; CloudWatch dashboard |
| Run-level audit | `etl.run_audit` row per run: status, counts, duration, query SHA-256, error type/message |
| Operational procedures | `docs/runbooks/*` with an alarm-to-runbook mapping in `alarm-reference.md` |
| Safe change | `live` alias + versions (rollback = repoint alias); `cdk diff` in deploy; prod behind GitHub environment approval |

**Gaps:** no automated canary run after deploy (the first scheduled run is the canary; see `deploy.md` for the manual smoke run).

## 2. Security

| Practice | Implementation |
|---|---|
| Network isolation | Lambda runs only in **private** subnets resolved at synth. Public subnets are rejected (`resolve-network.ts`) |
| Least network privilege | Dedicated SG with `allowAllOutbound: false`: 5432 to the Aurora SG, the Sybase port to `sybase.cidrs`, and 443 for AWS APIs. No ingress |
| Secrets | Credentials live in Secrets Manager only. The environment carries only ARNs. Secrets are cached in memory and re-read after an auth failure (rotation-safe). Connection strings are never logged |
| Encryption at rest | One customer-managed KMS key with **rotation enabled** for logs, Lambda env vars, DLQ, SNS topic and schedule |
| Encryption in transit | Npgsql `SSL Mode=VerifyFull` with the RDS CA bundle; SQS/SNS `enforceSSL`; Sybase password encryption (`EncryptPassword=1`) |
| Least IAM privilege | Inline policies only: secrets by ARN, logs to own log group, `lambda:InvokeFunction` on the alias only. Scheduler role trust is conditioned on `aws:SourceAccount` and `aws:SourceArn` (confused-deputy protection) |
| Injection resistance | Target table validated against `^[a-z_][a-z0-9_]*\.[a-z_][a-z0-9_]*$`; identifiers quoted; values are parameters or COPY; the query comes from deployment config, never the payload; Sybase secret fields with `;`/`=` are rejected |
| DB least privilege | `etl_writer` role: `SELECT, INSERT` on the target, `SELECT, INSERT, UPDATE` on `run_audit`, `TEMPORARY` on the database. No `UPDATE`/`DELETE` on data |
| CI credentials | GitHub OIDC → per-environment deploy role; no long-lived keys |

**Gaps:** Sybase TLS depends on server configuration (ASE SSL listener); enable it where available. The 443 egress is `0.0.0.0/0`. Narrow it with VPC endpoints plus prefix lists if policy requires.

## 3. Reliability

| Practice | Implementation |
|---|---|
| Idempotency | Run key = run date. A second invocation for a date that already SUCCEEDED is a no-op (audited as SKIPPED) unless `force: true`. A transaction-scoped advisory lock serialises the check |
| Atomicity | Staging, insert and the audit SUCCEEDED update commit in **one transaction**. Any failure rolls back completely, so no partial loads are visible |
| Reconciliation | `rows_read == rows_staged` is asserted; `rows_inserted + rows_duplicate == rows_staged` is recorded |
| Self-healing | Polly whole-attempt retries with exponential backoff and jitter for transient faults (network, Aurora failover `57P0x/08xxx`, deadlock `40P01`, serialization `40001`, auth after rotation `28P01`) |
| Delivery guarantees | Scheduler retry policy (attempts, max event age) and KMS-encrypted SQS DLQ |
| No overlap | Reserved concurrency 1, plus the advisory lock |
| Detect silent failure | `DataStale` alarm treats missing data as breaching, so a disabled or broken schedule still pages |
| Multi-AZ | Synth fails unless the subnets span ≥ `minAzs` (default 2) AZs. The writer endpoint uses `TargetSessionAttributes=read-write` |
| Timeout safety | Work is cancelled 30 s before the Lambda timeout so the failure is recorded. `DurationNearTimeout` alarm at 80% |

**Gaps:** a single Lambda run is capped at 15 minutes. If the full query outgrows that, move the same job to ECS Fargate (Scheduler can target ECS directly) or use watermark batching ([ADR-0002](adr/0002-copy-staging-load.md)).

## 4. Performance Efficiency

| Practice | Implementation |
|---|---|
| Streaming | Sybase rows are read forward-only and written straight into the COPY stream. Memory use is O(1) in row count |
| Fast bulk path | PostgreSQL **binary COPY** into a temp table (no WAL for temp tables), then one set-based insert using the `row_hash` PK index |
| Low overhead hashing | One reused `IncrementalHash`; stack buffers for small fields, pooled arrays for large ones |
| Right-sized compute | Memory configurable per env (more memory also means more CPU); arm64 Graviton; ReadyToRun to cut JIT time; tiered PGO |
| Connection reuse | Secrets, SDK client and options cached per execution environment; driver pooling on |

**Gaps:** no SnapStart. For a once-a-day job the cold start is noise and SnapStart adds caching cost.

## 5. Cost Optimization

| Practice | Implementation |
|---|---|
| Pay per use | One Lambda invocation per day; no always-on compute; Scheduler is effectively free at this volume |
| Graviton | arm64 is about 20% cheaper per GB-second than x86 |
| Log cost control | Retention 30 days (dev) / 365 days (prod); INFO application log level, WARN system level |
| Reuse existing assets | Imports the existing VPC, Aurora cluster and SG; creates no NAT gateways or databases |
| Cost allocation | Mandatory `app`, `env`, `owner`, `cost-center` tags on every resource |

**Gaps:** a dedicated CMK costs about $1 per month. Interface endpoints, if added for isolated subnets, cost per AZ-hour.

## 6. Sustainability

| Practice | Implementation |
|---|---|
| Efficient hardware | Graviton (arm64) |
| No idle resources | Event-driven daily batch, no polling, nothing running between runs |
| Minimal data movement | Dedup means only new rows are written to durable storage. Staging is a temp table dropped on commit |
| Data lifecycle | Log retention limits; the audit table is tiny (one row per day) |

## Review cadence

Re-run this review when the data volume grows tenfold, when the schedule frequency changes, or when the
source/target engines change. Record the decisions as ADRs in `docs/adr/`.
