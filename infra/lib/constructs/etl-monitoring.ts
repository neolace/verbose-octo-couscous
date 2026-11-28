import { Duration } from 'aws-cdk-lib';
import * as cloudwatch from 'aws-cdk-lib/aws-cloudwatch';
import * as actions from 'aws-cdk-lib/aws-cloudwatch-actions';
import * as kms from 'aws-cdk-lib/aws-kms';
import * as lambda from 'aws-cdk-lib/aws-lambda';
import * as sns from 'aws-cdk-lib/aws-sns';
import * as subs from 'aws-cdk-lib/aws-sns-subscriptions';
import * as sqs from 'aws-cdk-lib/aws-sqs';
import { Construct } from 'constructs';
import { EnvironmentConfig } from '../../config/types';
import { METRICS_NAMESPACE, SERVICE_NAME } from './etl-function';

export interface EtlMonitoringProps {
  readonly config: EnvironmentConfig;
  readonly function: lambda.IFunction;
  readonly deadLetterQueue: sqs.IQueue;
  readonly scheduleGroupName: string;
  readonly key: kms.IKey;
}

/**
 * Alarms (each one documented in docs/runbooks/alarm-reference.md), an SNS alarm topic and a
 * CloudWatch dashboard. Every alarm also notifies on OK so recovery is visible.
 */
export class EtlMonitoring extends Construct {
  public readonly topic: sns.Topic;
  public readonly alarms: cloudwatch.Alarm[] = [];
  public readonly dashboard: cloudwatch.Dashboard;
  private readonly prefix: string;

  constructor(scope: Construct, id: string, props: EtlMonitoringProps) {
    super(scope, id);
    const { config, deadLetterQueue } = props;
    const fn = props.function;
    const prefix = `${SERVICE_NAME}-${config.envName}`;
    this.prefix = prefix;

    if (config.monitoring.staleAfterHours < 1 || config.monitoring.staleAfterHours > 168) {
      throw new Error('monitoring.staleAfterHours must be between 1 and 168 (CloudWatch 7-day evaluation limit).');
    }

    this.topic = new sns.Topic(this, 'AlarmTopic', {
      topicName: `${prefix}-alarms`,
      masterKey: props.key,
      enforceSSL: true,
    });
    if (config.monitoring.alarmEmail) {
      this.topic.addSubscription(new subs.EmailSubscription(config.monitoring.alarmEmail));
    }

    // Powertools adds the 'Service' dimension (from POWERTOOLS_SERVICE_NAME) to every metric.
    const dims = { Service: SERVICE_NAME };
    const etlMetric = (metricName: string, statistic = 'Sum', period = Duration.minutes(5)) =>
      new cloudwatch.Metric({ namespace: METRICS_NAMESPACE, metricName, dimensionsMap: dims, statistic, period });

    const timeoutMs = config.etl.timeoutMinutes * 60 * 1000;

    this.add('RunFailed', {
      alarmDescription: 'An ETL run failed (after in-process retries). See docs/runbooks/failed-run.md.',
      metric: etlMetric('RunFailed'),
      threshold: 1,
      comparisonOperator: cloudwatch.ComparisonOperator.GREATER_THAN_OR_EQUAL_TO_THRESHOLD,
      evaluationPeriods: 1,
      treatMissingData: cloudwatch.TreatMissingData.NOT_BREACHING,
    });

    this.add('LambdaErrors', {
      alarmDescription: 'Unhandled Lambda errors (including init/config failures). See docs/runbooks/failed-run.md.',
      metric: fn.metricErrors({ period: Duration.minutes(5), statistic: 'Sum' }),
      threshold: 1,
      comparisonOperator: cloudwatch.ComparisonOperator.GREATER_THAN_OR_EQUAL_TO_THRESHOLD,
      evaluationPeriods: 1,
      treatMissingData: cloudwatch.TreatMissingData.NOT_BREACHING,
    });

    this.add('LambdaThrottles', {
      alarmDescription: 'Invocation throttled: a run was already in progress (reserved concurrency = 1).',
      metric: fn.metricThrottles({ period: Duration.minutes(5), statistic: 'Sum' }),
      threshold: 1,
      comparisonOperator: cloudwatch.ComparisonOperator.GREATER_THAN_OR_EQUAL_TO_THRESHOLD,
      evaluationPeriods: 1,
      treatMissingData: cloudwatch.TreatMissingData.NOT_BREACHING,
    });

    this.add('DurationNearTimeout', {
      alarmDescription: 'Run duration exceeded 80% of the Lambda timeout; the job is at risk of timing out.',
      metric: fn.metricDuration({ period: Duration.minutes(15), statistic: 'Maximum' }),
      threshold: timeoutMs * 0.8,
      comparisonOperator: cloudwatch.ComparisonOperator.GREATER_THAN_THRESHOLD,
      evaluationPeriods: 1,
      treatMissingData: cloudwatch.TreatMissingData.NOT_BREACHING,
    });

    this.add('DeadLetterQueueNotEmpty', {
      alarmDescription: 'The scheduler could not deliver an invocation. See docs/runbooks/dlq-redrive.md.',
      metric: deadLetterQueue.metricApproximateNumberOfMessagesVisible({ period: Duration.minutes(5), statistic: 'Maximum' }),
      threshold: 1,
      comparisonOperator: cloudwatch.ComparisonOperator.GREATER_THAN_OR_EQUAL_TO_THRESHOLD,
      evaluationPeriods: 1,
      treatMissingData: cloudwatch.TreatMissingData.NOT_BREACHING,
    });

    this.add('SchedulerTargetErrors', {
      alarmDescription: 'EventBridge Scheduler reported target invocation errors for this schedule group.',
      metric: new cloudwatch.Metric({
        namespace: 'AWS/Scheduler',
        metricName: 'TargetErrorCount',
        dimensionsMap: { ScheduleGroup: props.scheduleGroupName },
        statistic: 'Sum',
        period: Duration.minutes(5),
      }),
      threshold: 1,
      comparisonOperator: cloudwatch.ComparisonOperator.GREATER_THAN_OR_EQUAL_TO_THRESHOLD,
      evaluationPeriods: 1,
      treatMissingData: cloudwatch.TreatMissingData.NOT_BREACHING,
    });

    // Staleness: no successful run for N hours. Missing data is breaching, so a schedule that is
    // silently disabled or never fires still pages someone.
    const staleHours = config.monitoring.staleAfterHours;
    this.add('DataStale', {
      alarmDescription: `No successful ETL run in the last ${staleHours}h. See docs/runbooks/failed-run.md.`,
      metric: etlMetric('RunSucceeded', 'Sum', Duration.hours(1)),
      threshold: 1,
      comparisonOperator: cloudwatch.ComparisonOperator.LESS_THAN_THRESHOLD,
      evaluationPeriods: staleHours,
      datapointsToAlarm: staleHours,
      treatMissingData: cloudwatch.TreatMissingData.BREACHING,
    });

    this.dashboard = new cloudwatch.Dashboard(this, 'Dashboard', {
      dashboardName: prefix,
      defaultInterval: Duration.days(14),
      widgets: [
        [
          new cloudwatch.GraphWidget({
            title: 'Rows per run',
            left: [etlMetric('RowsRead', 'Sum', Duration.hours(1)), etlMetric('RowsInserted', 'Sum', Duration.hours(1)),
              etlMetric('RowsDuplicate', 'Sum', Duration.hours(1))],
            width: 12,
          }),
          new cloudwatch.GraphWidget({
            title: 'Run duration (ms)',
            left: [etlMetric('DurationMs', 'Maximum', Duration.hours(1))],
            leftAnnotations: [{ value: timeoutMs, label: 'Lambda timeout', color: '#d62728' }],
            width: 12,
          }),
        ],
        [
          new cloudwatch.GraphWidget({
            title: 'Outcomes',
            left: [etlMetric('RunSucceeded', 'Sum', Duration.hours(1)), etlMetric('RunFailed', 'Sum', Duration.hours(1))],
            width: 8,
          }),
          new cloudwatch.GraphWidget({
            title: 'Lambda errors / throttles',
            left: [fn.metricErrors(), fn.metricThrottles()],
            width: 8,
          }),
          new cloudwatch.AlarmStatusWidget({ title: 'Alarms', alarms: this.alarms, width: 8 }),
        ],
      ],
    });
  }

  private add(name: string, props: cloudwatch.AlarmProps): void {
    const alarm = new cloudwatch.Alarm(this, name, {
      ...props,
      alarmName: `${this.prefix}-${name}`,
    });
    alarm.addAlarmAction(new actions.SnsAction(this.topic));
    alarm.addOkAction(new actions.SnsAction(this.topic));
    this.alarms.push(alarm);
  }
}
