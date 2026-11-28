# Runbooks

Every runbook uses the same structure: **When to use → Impact → Diagnose → Resolve → Verify**.
Commands assume `ENV=dev` or `ENV=prod`, plus AWS CLI v2 credentials for that account and region.

```bash
export ENV=dev
export FN=sybase-aurora-etl-$ENV
export GROUP=sybase-aurora-etl-$ENV
export SCHEDULE=sybase-aurora-etl-daily
export LOG_GROUP=/aws/lambda/sybase-aurora-etl-$ENV
export DLQ_URL=$(aws sqs get-queue-url --queue-name sybase-aurora-etl-$ENV-scheduler-dlq --query QueueUrl --output text)
```

| Runbook | Use when |
|---|---|
| [alarm-reference](alarm-reference.md) | Any alarm fired: maps each alarm to its runbook |
| [deploy](deploy.md) | First deploy, routine deploys, VPC/subnet changes |
| [rollback](rollback.md) | A new version misbehaves |
| [failed-run](failed-run.md) | `RunFailed`, `LambdaErrors` or `DataStale` |
| [dlq-redrive](dlq-redrive.md) | `DeadLetterQueueNotEmpty` or `SchedulerTargetErrors` |
| [manual-run-and-backfill](manual-run-and-backfill.md) | Re-run a day, force a reload, load a missed day |
| [pause-resume-schedule](pause-resume-schedule.md) | Source/target maintenance, incidents |
| [secret-rotation](secret-rotation.md) | Rotating Sybase or Aurora credentials |
| [sybase-connectivity](sybase-connectivity.md) | Timeouts or login failures talking to Sybase |
| [aurora-failover-or-maintenance](aurora-failover-or-maintenance.md) | Aurora failover, upgrade, or maintenance window |

Triage starting point for any ETL incident:

```mermaid
%%{init: {'theme':'dark'}}%%
flowchart TD
    start(["Alarm or report"]) --> q1{"etl.run_audit row<br/>for the date?"}
    q1 -- "none" --> q2{"Schedule ENABLED and<br/>DLQ empty?"}
    q2 -- "disabled" --> pr["pause-resume-schedule"]
    q2 -- "DLQ has messages" --> dlq["dlq-redrive"]
    q2 -- "enabled, DLQ empty" --> le["failed-run §init errors<br/>(config / network before audit)"]
    q1 -- "FAILED" --> et{"error_type"}
    et -- "AseException / Socket / Timeout" --> sc["sybase-connectivity"]
    et -- "PostgresException 57P0x / 08xxx" --> af["aurora-failover-or-maintenance"]
    et -- "28P01 / login failed" --> sr["secret-rotation"]
    et -- "SchemaMismatch / Reconciliation" --> fr["failed-run §data contract"]
    q1 -- "STARTED (no finish)" --> to["failed-run §timeout"]
    q1 -- "SUCCEEDED" --> ok["Data is loaded; check consumer"]
```
