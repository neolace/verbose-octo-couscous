# Architecture

A daily, idempotent, deduplicating load of a Sybase (SAP ASE) query result into a table in an
**existing** Aurora PostgreSQL cluster.

| Concern | Choice |
|---|---|
| Trigger | EventBridge Scheduler: dedicated **schedule group** + one daily schedule (`cron(0 2 * * ? *)`, timezone configurable) |
| Compute | AWS Lambda, **.NET 10** managed runtime (`dotnet10`), arm64, reserved concurrency **1** |
| Network | Existing VPC; **private subnets resolved at synth time** from a VPC lookup |
| Source | Sybase ASE via `AdoNetCore.AseClient`, streaming reader |
| Target | Aurora PostgreSQL via Npgsql: **binary COPY** → temp staging → `INSERT … ON CONFLICT (row_hash) DO NOTHING` |
| Dedup | SHA-256 **row-content hash** (`bytea` primary key) |
| Trust | Per-run audit row (`etl.run_audit`), reconciliation counts, atomic commit, TLS `VerifyFull` |
| IaC | AWS CDK (TypeScript) + cdk-nag AwsSolutions; GitHub Actions with OIDC |

## System context

```mermaid
%%{init: {'theme':'dark'}}%%
flowchart LR
    ops([Operator / on-call])
    subgraph AWS["AWS account (dev / prod)"]
        sch["EventBridge Scheduler<br/>group: sybase-aurora-etl-&lt;env&gt;"]
        fn["Lambda (.NET 10)<br/>sybase-aurora-etl-&lt;env&gt;:live"]
        sm[("Secrets Manager<br/>Sybase + Aurora creds")]
        aur[("Aurora PostgreSQL<br/>(existing)")]
        cw["CloudWatch<br/>logs · metrics · alarms · dashboard"]
        sns["SNS alarm topic"]
    end
    syb[("Sybase ASE<br/>on-prem / peered VPC")]

    sch -- "daily invoke (async)" --> fn
    fn -- "GetSecretValue" --> sm
    fn -- "SELECT (TDS, port 5000)" --> syb
    fn -- "COPY + INSERT (TLS 5432)" --> aur
    fn -- "EMF metrics, JSON logs, X-Ray" --> cw
    cw -- "alarm / OK" --> sns --> ops
```

## AWS deployment view

```mermaid
%%{init: {'theme':'dark'}}%%
flowchart TB
    subgraph VPC["Existing VPC (looked up at synth: Vpc.fromLookup)"]
        direction TB
        subgraph PRIV["Private subnets, ≥ 2 AZs (resolved at synth, never hard-coded)"]
            eni1["Lambda ENI · AZ a"]
            eni2["Lambda ENI · AZ b"]
        end
        subgraph DATA["Aurora subnets"]
            writer[("Aurora writer")]
        end
        nat["NAT GW or VPC interface endpoints<br/>(Secrets Manager, Logs, Monitoring, X-Ray)"]
    end
    onprem[("Sybase ASE<br/>via VPN / Direct Connect / peering")]

    lsg{{"Lambda SG<br/>egress only"}}
    asg{{"Aurora SG (existing)"}}

    eni1 & eni2 --- lsg
    lsg -- "tcp/5432" --> asg --- writer
    lsg -- "tcp/5000 → sybase.cidrs" --> onprem
    lsg -- "tcp/443" --> nat
```

`resolveNetwork()` (`infra/lib/network/resolve-network.ts`) prefers `PRIVATE_WITH_EGRESS`, then
`PRIVATE_ISOLATED`, or a named private subnet group. It refuses public subnets and fails synth when
the subnets span fewer than `minAzs` AZs. The chosen subnet IDs and AZs are stack outputs
(`ResolvedSubnetIds`, `ResolvedAvailabilityZones`). The lookup result is cached in `infra/cdk.context.json`,
which you commit.

> If you use `PRIVATE_ISOLATED` subnets, create interface endpoints for Secrets Manager, CloudWatch Logs,
> CloudWatch Monitoring and X-Ray, because the Lambda has no NAT path.

## Run sequence

```mermaid
%%{init: {'theme':'dark'}}%%
sequenceDiagram
    autonumber
    participant S as EventBridge Scheduler
    participant L as Lambda (EtlJob)
    participant SM as Secrets Manager
    participant A as Aurora PostgreSQL
    participant Y as Sybase ASE
    participant CW as CloudWatch

    S->>L: invoke live alias {source, scheduledTime, executionId}
    L->>SM: GetSecretValue (cached per execution env)
    L->>A: BEGIN · advisory lock on (table, run_date)
    alt SUCCEEDED row exists for run_date and not force
        L->>A: INSERT run_audit SKIPPED · COMMIT
        L-->>S: {status: SKIPPED}
    else
        L->>A: INSERT run_audit STARTED · COMMIT
        L->>A: BEGIN · CREATE TEMP TABLE etl_staging ON COMMIT DROP
        L->>Y: execute configured query (streaming reader)
        loop every row
            Y-->>L: row
            L->>L: canonicalise + SHA-256 → row_hash
            L->>A: COPY row → etl_staging (binary)
        end
        L->>L: assert rows_read == rows_staged
        L->>A: INSERT INTO target SELECT DISTINCT ON (row_hash) … ON CONFLICT DO NOTHING
        L->>A: UPDATE run_audit SUCCEEDED (+counts) · COMMIT
        L->>CW: RowsRead / RowsInserted / RowsDuplicate / RunSucceeded
        L-->>S: {status: SUCCEEDED, counts}
    end
    Note over L,A: Any failure → ROLLBACK (nothing partial is visible),<br/>retry transient faults, then audit FAILED + RunFailed metric + rethrow
```

## Deduplication flow

```mermaid
%%{init: {'theme':'dark'}}%%
flowchart LR
    r["Source row<br/>(column → value)"] --> c["Canonicalise<br/>sort columns by name · type tag ·<br/>invariant culture · decimal scale-normalised ·<br/>UTC instants · explicit NULL · length-prefixed"]
    c --> h["SHA-256 (algorithm v1)<br/>32-byte row_hash"]
    h --> st[("etl_staging<br/>temp, ON COMMIT DROP")]
    st --> d["SELECT DISTINCT ON (row_hash)<br/>collapses in-batch duplicates"]
    d --> i{"row_hash already<br/>in target?"}
    i -- yes --> skip["skip (counted as duplicate)"]
    i -- no --> ins["insert with run_id, loaded_at"]
```

The hash covers business columns only (`row_hash`, `run_id` and `loaded_at` are metadata). Two rows that differ in any
business value are both kept. Exact repeats are stored once. See
[ADR-0001](adr/0001-row-hash-dedup.md).

## Failure and alerting

```mermaid
%%{init: {'theme':'dark'}}%%
flowchart TD
    f["Fault during run"] --> t{"Transient?<br/>(network, failover,<br/>deadlock, auth-after-rotation)"}
    t -- yes --> r["Polly retry: exponential + jitter<br/>(ETL_MAX_ATTEMPTS, whole attempt)"]
    r --> ok{"Succeeded?"}
    ok -- yes --> done["SUCCEEDED"]
    ok -- no --> fail
    t -- no --> fail["ROLLBACK · audit FAILED ·<br/>RunFailed metric · rethrow"]
    fail --> sr["Scheduler retry policy<br/>(retryAttempts, maxEventAge)"]
    sr -- exhausted / undeliverable --> dlq[("SQS DLQ (KMS)")]
    fail --> a1["Alarm: RunFailed / LambdaErrors"]
    dlq --> a2["Alarm: DeadLetterQueueNotEmpty"]
    miss["No success for N hours<br/>(incl. schedule disabled)"] --> a3["Alarm: DataStale"]
    a1 & a2 & a3 --> sns["SNS → on-call"]
```

## CI/CD

```mermaid
%%{init: {'theme':'dark'}}%%
flowchart LR
    pr["Pull request"] --> ci["ci.yml<br/>dotnet build+test · integration (docker) ·<br/>CDK tsc/eslint/jest + cdk-nag · mermaid render"]
    main["Merge to default branch"] --> dev["deploy.yml → dev<br/>(OIDC role, synth, diff, deploy)"]
    manual["workflow_dispatch: prod"] --> gate{{"GitHub environment 'prod'<br/>required reviewers"}} --> prod["deploy.yml → prod"]
```

## Code map

| Path | Responsibility |
|---|---|
| `src/SybaseToAurora.Function/Function.cs` | Lambda entry; Powertools logging/metrics/tracing; timeout budget |
| `src/SybaseToAurora.Function/EtlJob.cs` | Orchestration, idempotency, retry policy, transient classification |
| `src/SybaseToAurora.Function/Hashing/RowHasher.cs` | Canonical row hash (versioned, golden-tested) |
| `src/SybaseToAurora.Function/Data/AuroraWriter.cs` | Column mapping, binary COPY, dedup insert, reconciliation |
| `src/SybaseToAurora.Function/Data/SybaseReader.cs` | Streaming Sybase reader |
| `src/SybaseToAurora.Function/Audit/RunAuditRepository.cs` | `etl.run_audit` lifecycle |
| `infra/lib/network/resolve-network.ts` | Synth-time VPC + private subnet resolution |
| `infra/lib/constructs/*` | Function, scheduler (group/schedule/DLQ/role), monitoring |
| `db/aurora/migrations` | Target schema, audit table, `etl_writer` role |
