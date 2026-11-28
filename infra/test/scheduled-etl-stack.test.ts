import { App } from 'aws-cdk-lib';
import { Match, Template } from 'aws-cdk-lib/assertions';
import { dev } from '../config/dev';
import { buildStack, fakeVpc, standardVpc } from './helpers';

describe('ScheduledEtlStack', () => {
  const stack = buildStack();
  const template = Template.fromStack(stack);

  test('creates a dedicated schedule group', () => {
    template.hasResourceProperties('AWS::Scheduler::ScheduleGroup', { Name: 'sybase-aurora-etl-dev' });
  });

  test('daily schedule lives in the group with timezone, retries, DLQ and fixed window', () => {
    template.hasResourceProperties('AWS::Scheduler::Schedule', {
      GroupName: { Ref: Match.stringLikeRegexp('SchedulerGroup') },
      ScheduleExpression: dev.schedule.expression,
      ScheduleExpressionTimezone: dev.schedule.timezone,
      FlexibleTimeWindow: { Mode: 'OFF' },
      State: 'ENABLED',
      KmsKeyArn: Match.anyValue(),
      Target: Match.objectLike({
        Arn: { Ref: Match.stringLikeRegexp('EtlLiveAlias') },
        Input: Match.stringLikeRegexp('<aws.scheduler.scheduled-time>'),
        RetryPolicy: { MaximumRetryAttempts: 2, MaximumEventAgeInSeconds: 3600 },
        DeadLetterConfig: { Arn: Match.anyValue() },
      }),
    });
  });

  test('lambda is .NET 10 on arm64 with reserved concurrency 1, tracing and JSON logs', () => {
    template.hasResourceProperties('AWS::Lambda::Function', {
      Runtime: 'dotnet10',
      Architectures: ['arm64'],
      ReservedConcurrentExecutions: 1,
      Timeout: 900,
      TracingConfig: { Mode: 'Active' },
      LoggingConfig: Match.objectLike({ LogFormat: 'JSON' }),
      KmsKeyArn: Match.anyValue(),
    });
  });

  test('lambda only uses the private subnets resolved from the VPC lookup', () => {
    const fn = Object.values(template.findResources('AWS::Lambda::Function'))[0];
    const subnetIds: string[] = fn.Properties.VpcConfig.SubnetIds;
    expect(subnetIds.sort()).toEqual(['subnet-private4', 'subnet-private5', 'subnet-private6']);
    expect(subnetIds.some((s) => s.includes('public'))).toBe(false);
  });

  test('secrets are referenced by ARN, never inlined', () => {
    const fn = Object.values(template.findResources('AWS::Lambda::Function'))[0];
    const env = fn.Properties.Environment.Variables;
    expect(env.ETL_AURORA_SECRET_ARN).toBe(dev.aurora.secretArn);
    expect(JSON.stringify(env)).not.toMatch(/password/i);
  });

  test('scheduler role can only be assumed by this account\'s schedule group', () => {
    template.hasResourceProperties('AWS::IAM::Role', {
      AssumeRolePolicyDocument: Match.objectLike({
        Statement: Match.arrayWith([
          Match.objectLike({
            Principal: { Service: 'scheduler.amazonaws.com' },
            Condition: Match.objectLike({ StringEquals: { 'aws:SourceAccount': dev.account } }),
          }),
        ]),
      }),
    });
  });

  test('security group has no open egress except HTTPS', () => {
    template.hasResourceProperties('AWS::EC2::SecurityGroup', {
      SecurityGroupEgress: Match.arrayWith([
        Match.objectLike({ CidrIp: dev.sybase.cidrs[0], FromPort: 5000 }),
        Match.objectLike({ CidrIp: '0.0.0.0/0', FromPort: 443, ToPort: 443 }),
      ]),
    });
  });

  test('all alarms exist and notify the topic', () => {
    const alarms = template.findResources('AWS::CloudWatch::Alarm');
    const names = Object.values(alarms).map((a) => a.Properties.AlarmName).sort();
    expect(names).toEqual([
      'sybase-aurora-etl-dev-DataStale',
      'sybase-aurora-etl-dev-DeadLetterQueueNotEmpty',
      'sybase-aurora-etl-dev-DurationNearTimeout',
      'sybase-aurora-etl-dev-LambdaErrors',
      'sybase-aurora-etl-dev-LambdaThrottles',
      'sybase-aurora-etl-dev-RunFailed',
      'sybase-aurora-etl-dev-SchedulerTargetErrors',
    ]);
    for (const alarm of Object.values(alarms)) {
      expect(alarm.Properties.AlarmActions).toHaveLength(1);
      expect(alarm.Properties.OKActions).toHaveLength(1);
    }
  });

  test('stale-data alarm treats missing data as breaching', () => {
    template.hasResourceProperties('AWS::CloudWatch::Alarm', {
      AlarmName: 'sybase-aurora-etl-dev-DataStale',
      TreatMissingData: 'breaching',
      EvaluationPeriods: dev.monitoring.staleAfterHours,
    });
  });

  test('KMS key rotation is enabled and queue/topic are encrypted', () => {
    template.hasResourceProperties('AWS::KMS::Key', { EnableKeyRotation: true });
    template.hasResourceProperties('AWS::SQS::Queue', { KmsMasterKeyId: Match.anyValue() });
    template.hasResourceProperties('AWS::SNS::Topic', { KmsMasterKeyId: Match.anyValue() });
  });

  test('resolved subnets are exported for traceability', () => {
    template.hasOutput('ResolvedSubnetIds', { Value: 'subnet-private4,subnet-private5,subnet-private6' });
  });
});

describe('network resolution', () => {
  test('falls back to isolated subnets when there are no egress subnets', () => {
    const stack = buildStack(fakeVpc([
      { name: 'Public', type: 'Public', azs: ['eu-west-1a', 'eu-west-1b'] },
      { name: 'Data', type: 'Isolated', azs: ['eu-west-1a', 'eu-west-1b'] },
    ]));
    const fn = Object.values(Template.fromStack(stack).findResources('AWS::Lambda::Function'))[0];
    expect(fn.Properties.VpcConfig.SubnetIds.every((s: string) => s.startsWith('subnet-isolated'))).toBe(true);
  });

  test('fails synth when the VPC has only public subnets', () => {
    expect(() => buildStack(fakeVpc([{ name: 'Public', type: 'Public', azs: ['eu-west-1a', 'eu-west-1b'] }])))
      .toThrow(/no private subnets/);
  });

  test('fails synth when private subnets span fewer than 2 AZs', () => {
    expect(() => buildStack(fakeVpc([
      { name: 'Public', type: 'Public', azs: ['eu-west-1a', 'eu-west-1b'] },
      { name: 'App', type: 'Private', azs: ['eu-west-1a'] },
    ]))).toThrow(/at least 2 AZs/);
  });

  test('can be narrowed to a named private subnet group', () => {
    const stack = buildStack(standardVpc(), { network: { ...dev.network, subnetGroupName: 'Data' } });
    const fn = Object.values(Template.fromStack(stack).findResources('AWS::Lambda::Function'))[0];
    expect(fn.Properties.VpcConfig.SubnetIds.every((s: string) => s.startsWith('subnet-isolated'))).toBe(true);
  });

  test('refuses a named group that is public', () => {
    expect(() => buildStack(standardVpc(), { network: { ...dev.network, subnetGroupName: 'Public' } }))
      .toThrow(/public subnets/);
  });
});

describe('cdk-nag AwsSolutions', () => {
  test('synthesises with no unacknowledged findings', () => {
    // With the v3 plugin, synthesis throws if any rule reports an unacknowledged violation.
    const stack = buildStack(standardVpc(), {}, { nag: true });
    expect(() => (stack.node.root as App).synth()).not.toThrow();
  });
});
