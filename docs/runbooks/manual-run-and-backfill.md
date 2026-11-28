# Runbook: Manual run and backfill

## When to use
Re-run a failed day, load a missed day, or deliberately reload (for example after fixing source data).

## Impact
Safe by design: rows are deduplicated by hash and each run is atomic. A forced reload of unchanged
source data inserts 0 rows.

## Semantics

| Payload | Behaviour |
|---|---|
| `{"source":"manual"}` | Run date = today (UTC). Skipped if today already SUCCEEDED |
| `{"source":"manual","runDate":"2026-11-27"}` | Uses that date as the idempotency key |
| `{"source":"manual","runDate":"2026-11-27","force":true}` | Runs even if that date already SUCCEEDED |

> The job always runs the configured query **as it is now**; `runDate` is an idempotency/audit key, not a
> filter. To load historic data, the query itself must select it (it is a full query by design).

## Resolve
```bash
aws lambda invoke --function-name $FN:live --cli-binary-format raw-in-base64-out \
  --cli-read-timeout 960 \
  --payload '{"source":"manual","runDate":"2026-11-27","force":true}' out.json && cat out.json
```

- Use a **synchronous** invoke (the default) so you see the result. Reserved concurrency is 1: if the scheduled
  run is in progress, you get a throttle (`LambdaThrottles` alarm). Wait for the run and retry.
- Multiple dates: run them **one after another**, never in parallel.

```mermaid
%%{init: {'theme':'dark'}}%%
sequenceDiagram
    participant Op as Operator
    participant L as Lambda :live
    participant A as Aurora
    Op->>L: invoke {runDate, force}
    L->>A: lock on (table, runDate) · audit STARTED
    L->>A: COPY → staging → INSERT … ON CONFLICT DO NOTHING
    L->>A: audit SUCCEEDED (rows_inserted, rows_duplicate)
    L-->>Op: {Status, RowsRead, RowsInserted, RowsDuplicate}
```

## Verify
`Status` is `SUCCEEDED`, and `RowsInserted + RowsDuplicate = RowsRead` minus any in-batch duplicates. The audit row matches.
