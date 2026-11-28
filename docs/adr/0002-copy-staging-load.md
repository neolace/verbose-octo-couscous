# ADR-0002: Binary COPY into a temp staging table, then a set-based insert

- Status: Accepted
- Date: 2026-11-28

## Context

The load must be fast and all-or-nothing. Row-by-row `INSERT … ON CONFLICT` is slow over the network.
Batched multi-row inserts still pay per-statement parsing and planning costs.

## Decision

Inside one transaction:
1. `CREATE TEMP TABLE etl_staging ON COMMIT DROP AS SELECT <cols>, row_hash FROM target WITH NO DATA`.
2. Stream rows from Sybase straight into `COPY etl_staging … FROM STDIN (FORMAT BINARY)`.
3. Assert the staged count equals the read count.
4. `INSERT INTO target … SELECT DISTINCT ON (row_hash) … FROM etl_staging ON CONFLICT (row_hash) DO NOTHING`.
5. Update the audit row to SUCCEEDED, then COMMIT.

## Consequences

- Binary COPY is the fastest client load path in PostgreSQL. Temp tables are not WAL-logged.
- Nothing is visible to readers until commit, and a failure leaves no trace in the target.
- One run must fit within Lambda's 15-minute limit. Options when it no longer fits, in order of preference:
  (a) raise memory, which also raises CPU; (b) run the same container on ECS Fargate from the same
  Scheduler group; (c) split the query by key range across several schedules.
- The transaction holds row locks on new keys for the duration of the insert only, which is short.
