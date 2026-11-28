import { Duration, Stack, Validations } from 'aws-cdk-lib';
import * as iam from 'aws-cdk-lib/aws-iam';
import * as kms from 'aws-cdk-lib/aws-kms';
import * as lambda from 'aws-cdk-lib/aws-lambda';
import * as scheduler from 'aws-cdk-lib/aws-scheduler';
import * as sqs from 'aws-cdk-lib/aws-sqs';
import { Construct } from 'constructs';
import { EnvironmentConfig } from '../../config/types';
import { SERVICE_NAME } from './etl-function';

export interface EtlSchedulerProps {
  readonly config: EnvironmentConfig;
  readonly target: lambda.IFunction;
  readonly key: kms.IKey;
}

/**
 * EventBridge Scheduler: a dedicated schedule group containing the daily schedule, with a
 * retry policy, a KMS-encrypted dead-letter queue, and a role that can only invoke the alias.
 */
export class EtlScheduler extends Construct {
  public readonly group: scheduler.CfnScheduleGroup;
  public readonly schedule: scheduler.CfnSchedule;
  public readonly deadLetterQueue: sqs.Queue;

  constructor(scope: Construct, id: string, props: EtlSchedulerProps) {
    super(scope, id);
    const { config, target, key } = props;
    const stack = Stack.of(this);
    const groupName = `${SERVICE_NAME}-${config.envName}`;

    this.group = new scheduler.CfnScheduleGroup(this, 'Group', { name: groupName });

    this.deadLetterQueue = new sqs.Queue(this, 'DeadLetterQueue', {
      queueName: `${SERVICE_NAME}-${config.envName}-scheduler-dlq`,
      encryption: sqs.QueueEncryption.KMS,
      encryptionMasterKey: key,
      enforceSSL: true,
      retentionPeriod: Duration.days(14),
    });

    const role = new iam.Role(this, 'Role', {
      description: `${groupName} scheduler invoke role`,
      assumedBy: new iam.ServicePrincipal('scheduler.amazonaws.com', {
        conditions: {
          // Confused-deputy protection: only schedules in this account's group may assume the role.
          StringEquals: { 'aws:SourceAccount': stack.account },
          ArnLike: { 'aws:SourceArn': `arn:${stack.partition}:scheduler:${stack.region}:${stack.account}:schedule/${groupName}/*` },
        },
      }),
    });
    role.addToPolicy(new iam.PolicyStatement({
      sid: 'InvokeLiveAlias',
      actions: ['lambda:InvokeFunction'],
      resources: [target.functionArn],
    }));
    this.deadLetterQueue.grantSendMessages(role);

    this.schedule = new scheduler.CfnSchedule(this, 'Daily', {
      name: `${SERVICE_NAME}-daily`,
      groupName: this.group.ref,
      description: `Daily full load of ${config.etl.targetTable} from Sybase`,
      scheduleExpression: config.schedule.expression,
      scheduleExpressionTimezone: config.schedule.timezone,
      // Deterministic start time: the daily run is a reconciliation point for downstream consumers.
      flexibleTimeWindow: { mode: 'OFF' },
      state: config.schedule.enabled ? 'ENABLED' : 'DISABLED',
      kmsKeyArn: key.keyArn,
      target: {
        arn: target.functionArn,
        roleArn: role.roleArn,
        input: JSON.stringify({
          source: 'scheduler',
          scheduledTime: '<aws.scheduler.scheduled-time>',
          executionId: '<aws.scheduler.execution-id>',
        }),
        retryPolicy: {
          maximumRetryAttempts: config.schedule.retryAttempts,
          maximumEventAgeInSeconds: config.schedule.maxEventAgeSeconds,
        },
        deadLetterConfig: { arn: this.deadLetterQueue.queueArn },
      },
    });

    // Scheduler encrypts schedule data with the key, so it needs to use it.
    key.addToResourcePolicy(new iam.PolicyStatement({
      sid: 'AllowSchedulerUseOfKey',
      principals: [new iam.ServicePrincipal('scheduler.amazonaws.com')],
      actions: ['kms:Decrypt', 'kms:GenerateDataKey*'],
      resources: ['*'],
      conditions: { StringEquals: { 'aws:SourceAccount': stack.account } },
    }));

    Validations.of(this.deadLetterQueue).acknowledge({
      id: 'AwsSolutions-SQS3',
      reason: 'This queue is itself the dead-letter queue for the schedule.',
    });
    // grantSendMessages on a KMS-encrypted queue adds these action families, scoped to this stack's key.
    Validations.of(role).acknowledge(
      { id: 'AwsSolutions::AwsSolutions-IAM5[Action::kms:ReEncrypt*]', reason: "Required by SQS SSE-KMS; resource is this stack's key only." },
      { id: 'AwsSolutions::AwsSolutions-IAM5[Action::kms:GenerateDataKey*]', reason: "Required by SQS SSE-KMS; resource is this stack's key only." },
    );
  }
}
