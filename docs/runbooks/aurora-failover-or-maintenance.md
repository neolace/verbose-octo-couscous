# Runbook: Aurora failover or maintenance

## When to use
Planned Aurora maintenance, engine upgrades or failover tests, or audit `error_type` is `PostgresException`
with SQL state `57P01`/`57P02`/`57P03` (admin shutdown, crash, cannot connect now) or `08xxx`
(connection failure), or `NpgsqlException` marked transient.

## Impact
Short failovers (under about 60 s) are absorbed by the in-process retries (`ETL_MAX_ATTEMPTS`, exponential
backoff with jitter). The whole attempt is retried, and nothing partial is committed. Longer outages fail the run.

## Diagnose
```bash
aws rds describe-events --source-type db-cluster --duration 360 \
  --query 'Events[].[Date,SourceIdentifier,Message]' --output table
aws rds describe-db-clusters --query 'DBClusters[].[DBClusterIdentifier,Status,Endpoint]'
```
Check that the secret's `host` is the **cluster writer endpoint** (not an instance endpoint). The job connects
with `Target Session Attributes=read-write`, so it refuses a reader.

## Resolve

```mermaid
%%{init: {'theme':'dark'}}%%
flowchart LR
    plan{"Planned?"} -- yes --> w["Window overlaps the schedule?"]
    w -- yes --> p["Pause schedule<br/>(pause-resume-schedule.md)"] --> m["Maintenance"] --> r["Resume + backfill"]
    w -- no --> m2["Proceed; no action"]
    plan -- "no (unplanned failover)" --> c["Wait for cluster 'available'"] --> rr["Re-run the date"]
```

- **Planned:** keep the maintenance window away from the schedule time. If they overlap, pause the schedule.
- **Unplanned:** wait for `available`, then re-run the date ([manual-run-and-backfill](manual-run-and-backfill.md)).
- **Engine major upgrade:** run the integration tests against the new version first (`postgres` image tag in
  `local/docker-compose.yml`). The job uses only core SQL, COPY and advisory locks.

## Verify
The cluster is `available`, a manual run SUCCEEDED, and the alarms are OK.
