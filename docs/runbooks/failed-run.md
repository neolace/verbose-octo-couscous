# Runbook: Failed or missing run

## When to use
Alarms `RunFailed`, `LambdaErrors`, `DataStale` or `DurationNearTimeout`, or a consumer reports missing data.

## Impact
The target table lacks that day's new rows. Existing data is untouched, because failed loads roll back completely.

## Diagnose

1. **Audit table (source of truth):**
   ```sql
   SELECT run_id, run_date, status, trigger_source, rows_read, rows_inserted, rows_duplicate,
          duration_ms, error_type, left(error_message, 300) AS error
     FROM etl.run_audit
    ORDER BY started_at DESC
    LIMIT 10;
   ```
2. **Logs** (Powertools JSON; the correlation ID is the scheduler `executionId`):
   ```bash
   aws logs tail $LOG_GROUP --since 6h --format short | grep -Ei 'error|warn|Run '
   ```
   Logs Insights:
   ```
   fields @timestamp, level, message, exception.type, exception.message, details.RunId
   | filter level in ['Error','Warning'] or message like /Run /
   | sort @timestamp desc | limit 50
   ```
3. **Trace:** X-Ray → Traces → service `sybase-aurora-etl` → see whether the time went to Sybase, Aurora or Secrets Manager.

```mermaid
%%{init: {'theme':'dark'}}%%
flowchart TD
    a{"Audit status for the date"} -- "no row" --> init["§ Init / config errors"]
    a -- "FAILED" --> e{"error_type"}
    a -- "STARTED, never finished" --> to["§ Timeout"]
    e -- "SchemaMismatchException" --> dc["§ Data contract"]
    e -- "ReconciliationException" --> rc["§ Reconciliation"]
    e -- "Ase* / Socket / Timeout" --> syb["sybase-connectivity.md"]
    e -- "Postgres 57P0x / 08xxx" --> aur["aurora-failover-or-maintenance.md"]
    e -- "28P01 / Login failed" --> sec["secret-rotation.md"]
```

### Init / config errors
There is no audit row, so the run failed before it reached Aurora. Look for `ConfigurationException`
(missing or invalid env var, or bad `ETL_TARGET_TABLE`) or a Secrets Manager `AccessDenied`/timeout in the logs.
Timeouts to Secrets Manager mean no route to AWS APIs: check NAT or interface endpoints for the resolved subnets.

### Data contract
`SchemaMismatchException` means the query's columns do not equal the target's business columns (the message lists both
sides). Someone changed the query config or the table. Fix it with a migration and/or a config change, deploy, then re-run.

### Reconciliation
`ReconciliationException` means rows read ≠ rows staged. This should not happen. Capture the logs and trace, keep the
audit row, and escalate. Re-running is safe.

### Timeout
`STARTED` with no finish means the Lambda hit its hard timeout, or `Task canceled` appeared near the end of the logs.
Check the duration trend on the dashboard. Short term: raise `etl.memoryMb`. Longer term: see ADR-0002 options.
The stale `STARTED` row is harmless and the next run proceeds.

## Resolve
Fix the cause, then re-run the affected date(s):
```bash
aws lambda invoke --function-name $FN:live --cli-binary-format raw-in-base64-out \
  --payload '{"source":"manual","runDate":"YYYY-MM-DD"}' /dev/stdout
```
(No `force` is needed, because a FAILED date has no SUCCEEDED row.) See [manual-run-and-backfill](manual-run-and-backfill.md).

## Verify
- The audit shows `SUCCEEDED` for the date, with `rows_read` in line with recent days.
- `RunFailed`, `LambdaErrors` and `DataStale` return to OK (DataStale clears within an hour).
