# Runbook: Rollback

## When to use
A newly deployed version fails runs, or produces wrong counts, and the previous version was good.

## Impact
None to existing data. Loads are atomic and deduplicated, so re-running a day after rollback is safe.

## Diagnose
```bash
aws lambda get-alias --function-name $FN --name live --query FunctionVersion
aws lambda list-versions-by-function --function-name $FN --query 'Versions[-5:].[Version,LastModified]'
```

## Resolve

**Fast (minutes): repoint the alias.** The scheduler only invokes `live`.
```bash
aws lambda update-alias --function-name $FN --name live --function-version <previous-version>
```
> The next `cdk deploy` moves `live` back to the current code. Follow up with the durable fix below.

**Durable: redeploy the last good commit.**
```bash
git revert <bad-commit>     # or check out the last good tag
# deploy via CI or the manual steps in deploy.md
```

**If a schema migration was part of the release:** migrations are additive by convention. Do not drop
columns during a rollback; deploy code that tolerates the new schema instead.

## Verify
- `get-alias` shows the intended version.
- A manual run (`force: true` for the affected date) succeeds. See [manual-run-and-backfill](manual-run-and-backfill.md).
