# Alarm reference

All alarms are named `sybase-aurora-etl-<env>-<Alarm>`, notify the `sybase-aurora-etl-<env>-alarms`
SNS topic, and send an OK notification on recovery.

| Alarm | Fires when | Likely cause | Severity | Runbook |
|---|---|---|---|---|
| `RunFailed` | Custom metric `RunFailed` ≥ 1 in 5 min | Run failed after in-process retries | High | [failed-run](failed-run.md) |
| `LambdaErrors` | Lambda `Errors` ≥ 1 in 5 min | Same as above, or an init/config error before the job started | High | [failed-run](failed-run.md) |
| `DataStale` | No `RunSucceeded` datapoint for `staleAfterHours` consecutive hours (missing data breaches) | Schedule disabled, repeated failures, or the scheduler not firing | High | [failed-run](failed-run.md), [pause-resume-schedule](pause-resume-schedule.md) |
| `DeadLetterQueueNotEmpty` | DLQ visible messages ≥ 1 | Scheduler could not invoke the function after its retries | High | [dlq-redrive](dlq-redrive.md) |
| `SchedulerTargetErrors` | `AWS/Scheduler TargetErrorCount` ≥ 1 for the group | Invoke permission, throttling, or deleted alias | Medium | [dlq-redrive](dlq-redrive.md) |
| `LambdaThrottles` | Lambda `Throttles` ≥ 1 | A second invocation arrived while a run was in progress (reserved concurrency = 1) | Low (protective) | [manual-run-and-backfill](manual-run-and-backfill.md) |
| `DurationNearTimeout` | Max duration > 80% of the timeout | Data growth or a slow source or target | Medium (early warning) | [failed-run §timeout](failed-run.md#timeout) |

## What each alarm needs from you

```mermaid
%%{init: {'theme':'dark'}}%%
flowchart LR
    A["RunFailed / LambdaErrors"] --> B["Read error_type in etl.run_audit,<br/>fix the cause, re-run the date"]
    C["DataStale"] --> D["Confirm schedule state,<br/>then treat as RunFailed"]
    E["DLQ / TargetErrors"] --> F["Fix delivery, redrive or<br/>invoke manually, purge DLQ"]
    G["Throttles"] --> H["Usually a manual run overlapped<br/>the schedule; check nothing was lost"]
    I["DurationNearTimeout"] --> J["Plan capacity: memory,<br/>query, or move to Fargate"]
```
