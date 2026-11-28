# Runbook: Pause / resume the schedule

## When to use
Planned Sybase or Aurora maintenance, an ongoing incident, or a data freeze.

## Impact
While paused, no data loads, and `DataStale` fires after `staleAfterHours`. Tell on-call before you pause.

## Resolve

**Pause:**
```bash
aws scheduler get-schedule --group-name $GROUP --name $SCHEDULE > /tmp/schedule.json
aws scheduler update-schedule --group-name $GROUP --name $SCHEDULE --state DISABLED \
  --schedule-expression "$(jq -r .ScheduleExpression /tmp/schedule.json)" \
  --schedule-expression-timezone "$(jq -r .ScheduleExpressionTimezone /tmp/schedule.json)" \
  --flexible-time-window Mode=OFF \
  --target "$(jq -c .Target /tmp/schedule.json)"
```
(`update-schedule` replaces the whole definition, which is why every field is passed back.)

**Resume:** run the same command with `--state ENABLED`. Then load any missed days ([manual-run-and-backfill](manual-run-and-backfill.md)).

**Durable pause (planned, long):** set `schedule.enabled: false` in `infra/config/<env>.ts` and deploy.
Otherwise the next deploy re-enables the schedule.

> Drift warning: a CLI change is overwritten by the next `cdk deploy`. Use the config flag for anything longer than one maintenance window.

## Verify
`aws scheduler get-schedule --group-name $GROUP --name $SCHEDULE --query State` shows the expected state.
