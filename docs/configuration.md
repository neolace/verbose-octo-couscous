# Configuration

All environment-specific values live in `infra/config/<env>.ts` (typed by `infra/config/types.ts`).
Select the environment with `-c env=dev|prod` (default `dev`). Replace every `REPLACE_ME` value before the first deploy.

## Infrastructure settings

| Key | Meaning | Notes |
|---|---|---|
| `account`, `region` | Target account/region | Overridable with `CDK_DEV_ACCOUNT` / `CDK_PROD_ACCOUNT` etc. |
| `network.vpcId` **or** `network.vpcTags` | How to find the existing VPC | Looked up at synth time |
| `network.subnetGroupName` | Optional: pin to one *private* subnet group | Group name comes from the `aws-cdk:subnet-name` tag, or the tag named in `subnetGroupNameTag` |
| `network.minAzs` | Minimum distinct AZs | Default 2; synth fails below this |
| `aurora.securityGroupId` | SG on the existing Aurora cluster | |
| `aurora.manageIngressRule` | Let this stack add the 5432 ingress rule to the Aurora SG | Set `false` when the database stack owns that SG, and add the rule there |
| `aurora.secretArn` | RDS-format secret for the ETL DB user | `{username,password,host,port,dbname}` |
| `aurora.secretKmsKeyArn` | CMK encrypting that secret, if not the AWS-managed key | Grants `kms:Decrypt` via Secrets Manager only |
| `sybase.secretArn` | Secret `{username,password,host,port,dbname}` | Fields must not contain `;` or `=` |
| `sybase.cidrs`, `sybase.port` | Where Sybase listens | Used for SG egress |
| `etl.sourceQuery` | SQL executed on Sybase | Result column names must equal the target's business columns |
| `etl.targetTable` | Lower-case `schema.table` in Aurora | Must follow the contract below |
| `etl.memoryMb`, `etl.timeoutMinutes` | Lambda sizing | Timeout ≤ 15 |
| `etl.sybaseCommandTimeoutSeconds`, `etl.maxAttempts` | Query timeout, in-process attempts | |
| `etl.logRetentionDays` | Log retention | Must be a valid CloudWatch retention value |
| `schedule.expression`, `schedule.timezone` | When to run | Default `cron(0 2 * * ? *)`, `UTC` |
| `schedule.enabled` | Start enabled/disabled | |
| `schedule.retryAttempts`, `schedule.maxEventAgeSeconds` | Scheduler delivery retries | Failures beyond these go to the DLQ |
| `monitoring.alarmEmail` | Optional email subscription | |
| `monitoring.staleAfterHours` | `DataStale` threshold | 1–168; keep it above the schedule interval plus run time (26 for daily) |
| `tags.owner`, `tags.costCenter` | Mandatory tags | |

## Target table contract

```sql
CREATE TABLE <schema>.<table> (
    -- business columns: names identical to the Sybase query's result columns
    ...,
    row_hash  bytea        NOT NULL PRIMARY KEY CHECK (octet_length(row_hash) = 32),
    run_id    uuid         NOT NULL,
    loaded_at timestamptz  NOT NULL DEFAULT now()
);
GRANT SELECT, INSERT ON <schema>.<table> TO etl_writer;
```

At run time the job checks that every query column exists in the target and that every target business
column is returned. A mismatch fails the run before any data is written (`SchemaMismatchException`).

Type notes:
- Sybase `datetime` has no time zone. It maps to `timestamp` as-is. If the target is `timestamptz`, the value is treated as UTC.
- Integer widths and `numeric` are coerced to the target type. The hash is computed on the *source* values.

## Lambda environment (set by CDK)

| Variable | Purpose |
|---|---|
| `ETL_SOURCE_QUERY`, `ETL_TARGET_TABLE` | Job definition |
| `ETL_SYBASE_SECRET_ARN`, `ETL_AURORA_SECRET_ARN` | Credential references |
| `ETL_SYBASE_COMMAND_TIMEOUT_SECONDS`, `ETL_MAX_ATTEMPTS` | Tuning |
| `ETL_AURORA_ROOT_CERT_PATH` | RDS CA bundle (`/var/task/global-bundle.pem`) |
| `POWERTOOLS_SERVICE_NAME`, `POWERTOOLS_METRICS_NAMESPACE`, `POWERTOOLS_LOG_LEVEL` | Observability |

Local-only: `ETL_SYBASE_CONNECTION` and `ETL_AURORA_CONNECTION` override the secrets (see `local/.env.example`).

## Invocation payload

```json
{ "source": "scheduler", "scheduledTime": "2026-11-28T02:00:00Z", "executionId": "…" }
```

Manual runs may send `{ "runDate": "2026-11-27", "force": true }`. See [manual-run-and-backfill](runbooks/manual-run-and-backfill.md).
