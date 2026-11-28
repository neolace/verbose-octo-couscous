# Runbook: Scheduler DLQ / target errors

## When to use
`DeadLetterQueueNotEmpty` or `SchedulerTargetErrors`.

## Impact
EventBridge Scheduler could not deliver the invocation after its retry policy. **The Lambda did not run**
for that schedule time.

## Diagnose
```bash
aws sqs receive-message --queue-url $DLQ_URL --max-number-of-messages 10 \
  --message-attribute-names All --attribute-names All
```
Message attributes include `ERROR_CODE` and `ERROR_MESSAGE`. Common codes:

| Code / message | Cause | Fix |
|---|---|---|
| `AccessDenied` / not authorized to perform `lambda:InvokeFunction` | Scheduler role or policy changed, or the alias was renamed | Redeploy the stack (it restores the role and policy) |
| `ResourceNotFoundException` | `live` alias or function deleted | Redeploy |
| `TooManyRequestsException` / throttled | Account concurrency exhausted | Raise the account limit, or check runaway functions |
| KMS `AccessDenied` | Key policy changed | Redeploy; check the key policy statement `AllowSchedulerUseOfKey` |

## Resolve
1. Fix the delivery cause (table above).
2. **Replay**: the DLQ message body is the original target input. Invoke with the scheduled date:
   ```bash
   aws lambda invoke --function-name $FN:live --cli-binary-format raw-in-base64-out \
     --payload '{"source":"manual","runDate":"YYYY-MM-DD"}' /dev/stdout
   ```
3. Once every message has been replayed, **purge** the DLQ:
   ```bash
   aws sqs purge-queue --queue-url $DLQ_URL
   ```

## Verify
- The audit row for each replayed date is `SUCCEEDED`.
- The DLQ is empty and both alarms are OK.
