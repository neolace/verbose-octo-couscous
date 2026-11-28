# Runbook: Deploy

## When to use
First-time setup of an environment, routine releases, or after a VPC or subnet change.

## Impact
Deploys publish a new Lambda version and move the `live` alias to it. A run that is in progress keeps using the old version.

## One-time prerequisites (per account)

1. **Bootstrap CDK**: `npx cdk bootstrap aws://<account>/<region>` (run from `infra/`).
2. **GitHub OIDC deploy role**: trust `token.actions.githubusercontent.com` for this repo and environment.
   It needs permission to assume the CDK bootstrap roles (`cdk-*-deploy-role`, `cdk-*-file-publishing-role`,
   `cdk-*-lookup-role`). Store its ARN as the environment secret `AWS_DEPLOY_ROLE_ARN` and the region as
   the variable `AWS_REGION`. Add required reviewers to the `prod` environment.
3. **Secrets** (RDS JSON format) for Aurora and Sybase in Secrets Manager. Put their ARNs in `infra/config/<env>.ts`.
4. **Aurora schema**: apply migrations as a privileged user, then create the ETL login:
   ```bash
   psql "host=<writer> dbname=<db> user=<admin> sslmode=verify-full sslrootcert=global-bundle.pem" \
        -v ON_ERROR_STOP=1 -f db/aurora/migrations/V001__etl_schema.sql
   psql ... -c "CREATE ROLE etl_app LOGIN PASSWORD '<from secret>'; GRANT etl_writer TO etl_app;"
   ```
5. **Network**: confirm the private subnets route to Sybase (VPN, DX or peering) and to AWS APIs (NAT or
   interface endpoints). If `aurora.manageIngressRule` is `false`, add the Lambda SG → 5432 rule in the
   stack that owns the Aurora SG after the first deploy (the Lambda SG ID is in the stack resources).
6. Fill every `REPLACE_ME` in `infra/config/<env>.ts`.

## Deploy

```mermaid
%%{init: {'theme':'dark'}}%%
flowchart LR
    b["build-function.sh<br/>publish + CA bundle"] --> s["cdk synth -c env=$ENV<br/>(VPC lookup → subnets)"]
    s --> c{"cdk.context.json<br/>changed?"}
    c -- yes --> pr["Commit it via PR<br/>(review subnet change)"] --> s
    c -- no --> d["cdk diff"] --> dep["cdk deploy"] --> v["Verify"]
```

**Via CI (normal path):** merge to the default branch to deploy dev. For prod, run *Actions → deploy → Run workflow → prod*.
The workflow fails if synth changes `cdk.context.json`; commit the updated file in a PR first.

**Manually:**
```bash
bash scripts/build-function.sh            # or scripts/build-function.ps1
cd infra && npm ci
npx cdk synth  -c env=$ENV                # performs/uses the VPC lookup
git status cdk.context.json               # commit if new or changed
npx cdk diff   -c env=$ENV
npx cdk deploy -c env=$ENV
```

### Refresh the VPC/subnet lookup
After subnets are added, replaced or re-tagged:
```bash
cd infra
npx cdk context --list                    # find the vpc-provider key
npx cdk context --reset <key-number>
npx cdk synth -c env=$ENV                 # re-runs the lookup; check the ResolvedSubnetIds output
git add cdk.context.json && git commit -m "chore: refresh VPC lookup ($ENV)"
```
Synth fails on purpose if the new selection has no private subnets, contains public subnets, or spans
fewer than `minAzs` AZs.

## Verify
1. The stack outputs `ResolvedSubnetIds` and `ResolvedAvailabilityZones` show the expected private subnets.
2. Smoke run (safe: idempotent):
   ```bash
   aws lambda invoke --function-name $FN:live --cli-binary-format raw-in-base64-out \
     --payload '{"source":"manual"}' /dev/stdout
   ```
   Expect `"Status":"SUCCEEDED"`. If today already succeeded, expect `SKIPPED`.
3. `aws scheduler get-schedule --group-name $GROUP --name $SCHEDULE --query State` returns `ENABLED`.
4. The dashboard `sybase-aurora-etl-$ENV` shows the run, and all alarms are `OK`.
