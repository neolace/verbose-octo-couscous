# Runbook: Secret rotation

## When to use
Scheduled credential rotation for Sybase or Aurora, a suspected credential leak, or run failures with
`28P01` (Postgres invalid password) or a Sybase login failure.

## Impact
None if you follow the sequence below. The function caches secrets per execution environment, drops the
cache on a Postgres auth failure, and re-reads on retry.

## Resolve

**Aurora (RDS-managed or Secrets Manager rotation Lambda):** use the *alternating users* strategy where possible.
```bash
aws secretsmanager rotate-secret --secret-id <aurora-secret-arn>
```

**Sybase (manual):**
```mermaid
%%{init: {'theme':'dark'}}%%
sequenceDiagram
    participant Op as Operator
    participant SM as Secrets Manager
    participant Y as Sybase
    participant L as Lambda
    Op->>Y: sp_password (or create new login)
    Op->>SM: put-secret-value (new password)
    Note over L: Warm environments still hold the old value
    Op->>L: update-function-configuration (env touch)<br/>to recycle environments
    Op->>L: manual run → SUCCEEDED
```
```bash
aws secretsmanager put-secret-value --secret-id <sybase-secret-arn> \
  --secret-string '{"username":"etl","password":"<new>","host":"<host>","port":5000,"dbname":"tradedb"}'
# Recycle warm execution environments so they re-read the secret:
aws lambda update-function-configuration --function-name $FN --description "secret rotated $(date -u +%FT%TZ)"
```
> Sybase secret fields must not contain `;` or `=`, which the driver's connection string cannot escape. The job refuses them explicitly.

**Leak response:** rotate immediately, then search CloudTrail for `GetSecretValue` on that ARN by unexpected principals.

## Verify
A manual run succeeds ([manual-run-and-backfill](manual-run-and-backfill.md)) and no `28P01` or login errors appear in the logs.
