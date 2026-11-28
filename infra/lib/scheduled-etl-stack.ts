import { CfnOutput, RemovalPolicy, Stack, StackProps, Tags } from 'aws-cdk-lib';
import * as iam from 'aws-cdk-lib/aws-iam';
import * as kms from 'aws-cdk-lib/aws-kms';
import * as lambda from 'aws-cdk-lib/aws-lambda';
import { Construct } from 'constructs';
import { EnvironmentConfig } from '../config/types';
import { EtlFunction, SERVICE_NAME } from './constructs/etl-function';
import { EtlMonitoring } from './constructs/etl-monitoring';
import { EtlScheduler } from './constructs/etl-scheduler';
import { resolveNetwork } from './network/resolve-network';

export interface ScheduledEtlStackProps extends StackProps {
  readonly config: EnvironmentConfig;
  /** Published Lambda bundle. Injected so tests can use a stub asset. */
  readonly functionCode: lambda.Code;
}

/**
 * EventBridge Scheduler group + daily schedule → .NET 10 Lambda (in the existing VPC's private
 * subnets) → Sybase → Aurora PostgreSQL, with KMS, alarms and a dashboard.
 * Nothing in Aurora or the VPC is created, modified or deleted (except an optional SG ingress rule).
 */
export class ScheduledEtlStack extends Stack {
  constructor(scope: Construct, id: string, props: ScheduledEtlStackProps) {
    super(scope, id, props);
    const { config } = props;
    const isProd = config.envName === 'prod';

    Tags.of(this).add('app', SERVICE_NAME);
    Tags.of(this).add('env', config.envName);
    Tags.of(this).add('owner', config.tags.owner);
    Tags.of(this).add('cost-center', config.tags.costCenter);

    // One customer-managed key for this workload's logs, env vars, DLQ, topic and schedule.
    const key = new kms.Key(this, 'Key', {
      alias: `alias/${SERVICE_NAME}-${config.envName}`,
      description: `${SERVICE_NAME}-${config.envName} data key`,
      enableKeyRotation: true,
      removalPolicy: isProd ? RemovalPolicy.RETAIN : RemovalPolicy.DESTROY,
    });
    key.addToResourcePolicy(new iam.PolicyStatement({
      sid: 'AllowCloudWatchLogs',
      principals: [new iam.ServicePrincipal(`logs.${this.region}.amazonaws.com`)],
      actions: ['kms:Encrypt*', 'kms:Decrypt*', 'kms:ReEncrypt*', 'kms:GenerateDataKey*', 'kms:Describe*'],
      resources: ['*'],
      conditions: {
        ArnLike: { 'kms:EncryptionContext:aws:logs:arn': `arn:${this.partition}:logs:${this.region}:${this.account}:log-group:*` },
      },
    }));
    key.addToResourcePolicy(new iam.PolicyStatement({
      sid: 'AllowCloudWatchAlarmsToPublish',
      principals: [new iam.ServicePrincipal('cloudwatch.amazonaws.com')],
      actions: ['kms:Decrypt', 'kms:GenerateDataKey*'],
      resources: ['*'],
      conditions: { StringEquals: { 'aws:SourceAccount': this.account } },
    }));

    const network = resolveNetwork(this, 'Vpc', config.network);

    const etl = new EtlFunction(this, 'Etl', { config, network, key, code: props.functionCode });

    const scheduler = new EtlScheduler(this, 'Scheduler', { config, target: etl.alias, key });

    const monitoring = new EtlMonitoring(this, 'Monitoring', {
      config,
      function: etl.function,
      deadLetterQueue: scheduler.deadLetterQueue,
      scheduleGroupName: scheduler.group.ref,
      key,
    });

    new CfnOutput(this, 'FunctionName', { value: etl.function.functionName });
    new CfnOutput(this, 'FunctionAliasArn', { value: etl.alias.functionArn });
    new CfnOutput(this, 'ScheduleGroupName', { value: scheduler.group.ref });
    new CfnOutput(this, 'ScheduleName', { value: scheduler.schedule.ref });
    new CfnOutput(this, 'DeadLetterQueueUrl', { value: scheduler.deadLetterQueue.queueUrl });
    new CfnOutput(this, 'AlarmTopicArn', { value: monitoring.topic.topicArn });
    new CfnOutput(this, 'VpcId', { value: network.vpc.vpcId });
    new CfnOutput(this, 'ResolvedSubnetIds', {
      description: `Private subnets resolved at synth time (${network.selectionDescription})`,
      value: network.subnets.subnetIds.join(','),
    });
    new CfnOutput(this, 'ResolvedAvailabilityZones', { value: network.subnets.availabilityZones.join(',') });
  }
}
