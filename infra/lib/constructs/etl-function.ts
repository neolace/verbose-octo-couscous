import { Duration, RemovalPolicy, Stack, Validations } from 'aws-cdk-lib';
import * as ec2 from 'aws-cdk-lib/aws-ec2';
import * as iam from 'aws-cdk-lib/aws-iam';
import * as kms from 'aws-cdk-lib/aws-kms';
import * as lambda from 'aws-cdk-lib/aws-lambda';
import * as logs from 'aws-cdk-lib/aws-logs';
import { Construct } from 'constructs';
import { EnvironmentConfig } from '../../config/types';
import { ResolvedNetwork } from '../network/resolve-network';

export interface EtlFunctionProps {
  readonly config: EnvironmentConfig;
  readonly network: ResolvedNetwork;
  readonly key: kms.IKey;
  /** Published .NET 10 output (see scripts/build-function.sh). */
  readonly code: lambda.Code;
}

/** Service name used for Powertools logs/metrics/traces and as the metrics dimension. */
export const SERVICE_NAME = 'sybase-aurora-etl';
export const METRICS_NAMESPACE = 'SybaseAuroraEtl';

/**
 * The .NET 10 ETL Lambda: VPC-attached (private subnets only), least-privilege IAM,
 * KMS-encrypted environment and logs, X-Ray tracing, and reserved concurrency of 1 so
 * runs can never overlap.
 */
export class EtlFunction extends Construct {
  public readonly function: lambda.Function;
  public readonly alias: lambda.Alias;
  public readonly securityGroup: ec2.SecurityGroup;
  public readonly logGroup: logs.LogGroup;

  constructor(scope: Construct, id: string, props: EtlFunctionProps) {
    super(scope, id);
    const { config, network, key } = props;
    const isProd = config.envName === 'prod';
    const stack = Stack.of(this);

    // --- Network: egress only to what the job needs -------------------------------------------
    this.securityGroup = new ec2.SecurityGroup(this, 'SecurityGroup', {
      vpc: network.vpc,
      description: `${SERVICE_NAME}-${config.envName} Lambda`,
      allowAllOutbound: false,
    });

    const auroraSg = ec2.SecurityGroup.fromSecurityGroupId(this, 'AuroraSg', config.aurora.securityGroupId, {
      mutable: config.aurora.manageIngressRule,
    });
    this.securityGroup.addEgressRule(auroraSg, ec2.Port.tcp(config.aurora.port), 'Aurora PostgreSQL');
    if (config.aurora.manageIngressRule) {
      auroraSg.addIngressRule(this.securityGroup, ec2.Port.tcp(config.aurora.port), `${SERVICE_NAME} Lambda`);
    }

    for (const cidr of config.sybase.cidrs) {
      this.securityGroup.addEgressRule(ec2.Peer.ipv4(cidr), ec2.Port.tcp(config.sybase.port), 'Sybase ASE');
    }

    // AWS APIs (Secrets Manager, CloudWatch, X-Ray) via NAT or interface endpoints.
    this.securityGroup.addEgressRule(ec2.Peer.anyIpv4(), ec2.Port.tcp(443), 'HTTPS to AWS service endpoints');

    // --- Logs ---------------------------------------------------------------------------------
    this.logGroup = new logs.LogGroup(this, 'LogGroup', {
      logGroupName: `/aws/lambda/${SERVICE_NAME}-${config.envName}`,
      retention: config.etl.logRetentionDays as logs.RetentionDays,
      encryptionKey: key,
      removalPolicy: isProd ? RemovalPolicy.RETAIN : RemovalPolicy.DESTROY,
    });

    // --- IAM: explicit inline policies, no managed policies -----------------------------------
    const role = new iam.Role(this, 'Role', {
      assumedBy: new iam.ServicePrincipal('lambda.amazonaws.com'),
      description: `${SERVICE_NAME}-${config.envName} execution role`,
    });

    role.addToPolicy(new iam.PolicyStatement({
      sid: 'WriteOwnLogs',
      actions: ['logs:CreateLogStream', 'logs:PutLogEvents'],
      resources: [`${this.logGroup.logGroupArn}:*`],
    }));

    role.addToPolicy(new iam.PolicyStatement({
      sid: 'VpcNetworkInterfaces',
      actions: [
        'ec2:CreateNetworkInterface',
        'ec2:DescribeNetworkInterfaces',
        'ec2:DeleteNetworkInterface',
        'ec2:AssignPrivateIpAddresses',
        'ec2:UnassignPrivateIpAddresses',
      ],
      resources: ['*'],
    }));

    role.addToPolicy(new iam.PolicyStatement({
      sid: 'XRay',
      actions: ['xray:PutTraceSegments', 'xray:PutTelemetryRecords'],
      resources: ['*'],
    }));

    const secretResources = [config.aurora.secretArn, config.sybase.secretArn]
      .map((arn) => (arn.endsWith('*') ? arn : `${arn}*`));
    role.addToPolicy(new iam.PolicyStatement({
      sid: 'ReadDatabaseSecrets',
      actions: ['secretsmanager:GetSecretValue'],
      // Secrets Manager appends a random 6-char suffix; accept a full or partial ARN in config.
      resources: secretResources,
    }));

    const secretKeys = [config.aurora.secretKmsKeyArn, config.sybase.secretKmsKeyArn].filter(
      (arn): arn is string => !!arn,
    );
    if (secretKeys.length > 0) {
      role.addToPolicy(new iam.PolicyStatement({
        sid: 'DecryptSecretKeys',
        actions: ['kms:Decrypt'],
        resources: secretKeys,
        conditions: { StringEquals: { 'kms:ViaService': `secretsmanager.${stack.region}.amazonaws.com` } },
      }));
    }

    key.grantDecrypt(role);

    // --- Function -----------------------------------------------------------------------------
    this.function = new lambda.Function(this, 'Function', {
      functionName: `${SERVICE_NAME}-${config.envName}`,
      description: `Daily Sybase -> Aurora PostgreSQL load into ${config.etl.targetTable}`,
      runtime: lambda.Runtime.DOTNET_10,
      architecture: lambda.Architecture.ARM_64,
      handler: 'SybaseToAurora.Function::SybaseToAurora.Function.Function::HandleAsync',
      code: props.code,
      memorySize: config.etl.memoryMb,
      timeout: Duration.minutes(config.etl.timeoutMinutes),
      reservedConcurrentExecutions: 1,
      retryAttempts: 0, // Async retries are owned by EventBridge Scheduler's retry policy.
      role,
      vpc: network.vpc,
      vpcSubnets: { subnets: network.subnets.subnets },
      securityGroups: [this.securityGroup],
      tracing: lambda.Tracing.ACTIVE,
      loggingFormat: lambda.LoggingFormat.JSON,
      applicationLogLevelV2: lambda.ApplicationLogLevel.INFO,
      systemLogLevelV2: lambda.SystemLogLevel.WARN,
      logGroup: this.logGroup,
      environmentEncryption: key,
      environment: {
        ETL_SOURCE_QUERY: config.etl.sourceQuery,
        ETL_TARGET_TABLE: config.etl.targetTable,
        ETL_SYBASE_SECRET_ARN: config.sybase.secretArn,
        ETL_AURORA_SECRET_ARN: config.aurora.secretArn,
        ETL_SYBASE_COMMAND_TIMEOUT_SECONDS: String(config.etl.sybaseCommandTimeoutSeconds),
        ETL_MAX_ATTEMPTS: String(config.etl.maxAttempts),
        ETL_AURORA_ROOT_CERT_PATH: '/var/task/global-bundle.pem',
        POWERTOOLS_SERVICE_NAME: SERVICE_NAME,
        POWERTOOLS_METRICS_NAMESPACE: METRICS_NAMESPACE,
        POWERTOOLS_LOG_LEVEL: 'Information',
        ENVIRONMENT: config.envName,
      },
    });

    // The alias is the only thing the scheduler may invoke; rollback = repoint the alias.
    this.alias = new lambda.Alias(this, 'LiveAlias', {
      aliasName: 'live',
      version: this.function.currentVersion,
    });

    // Finding-level acknowledgements: each wildcard is listed explicitly, so any NEW wildcard fails synth.
    const logGroupLogicalId = stack.getLogicalId(this.logGroup.node.defaultChild as logs.CfnLogGroup);
    Validations.of(role).acknowledge(
      {
        id: 'AwsSolutions::AwsSolutions-IAM5[Resource::*]',
        reason: 'ec2 ENI management (VPC Lambda) and X-Ray PutTraceSegments do not support resource-level permissions.',
      },
      {
        id: `AwsSolutions::AwsSolutions-IAM5[Resource::<${logGroupLogicalId}.Arn>:*]`,
        reason: "Log-stream wildcard is scoped to this function's own log group.",
      },
      ...secretResources.map((arn) => ({
        id: `AwsSolutions::AwsSolutions-IAM5[Resource::${arn}]`,
        reason: 'Secrets Manager appends a random 6-character suffix to secret ARNs; the prefix is the exact secret name.',
      })),
    );

    Validations.of(this.securityGroup).acknowledge({
      id: 'AwsSolutions-EC23',
      reason: 'Egress-only HTTPS to AWS service endpoints; there is no ingress rule on this security group.',
    });
  }
}
