/**
 * Per-environment configuration. Everything environment-specific lives here; the stack code
 * contains no account IDs, ARNs or network identifiers.
 *
 * Note: subnet IDs are deliberately NOT configured. Private subnets are resolved from the VPC at
 * synth time (see lib/network/resolve-network.ts).
 */
export interface EnvironmentConfig {
  /** Short environment name, used in resource names and tags. */
  readonly envName: 'dev' | 'prod';
  readonly account: string;
  readonly region: string;

  readonly network: NetworkConfig;
  readonly aurora: AuroraConfig;
  readonly sybase: SybaseConfig;
  readonly etl: EtlConfig;
  readonly schedule: ScheduleConfig;
  readonly monitoring: MonitoringConfig;

  /** Mandatory cost-allocation / ownership tags. */
  readonly tags: {
    readonly owner: string;
    readonly costCenter: string;
  };
}

export interface NetworkConfig {
  /**
   * How to find the existing VPC. Provide `vpcId`, or `vpcTags` (e.g. { Name: 'core-dev' }).
   * Resolved at synth time with Vpc.fromLookup and cached in cdk.context.json.
   */
  readonly vpcId?: string;
  readonly vpcTags?: Record<string, string>;
  /**
   * Optional narrowing of the private subnets to one subnet group (e.g. 'app'). Groups are read from
   * the subnet tag named by `subnetGroupNameTag` (default 'aws-cdk:subnet-name').
   * Only private subnets (no route to an internet gateway) are ever considered.
   */
  readonly subnetGroupName?: string;
  readonly subnetGroupNameTag?: string;
  /** Minimum number of distinct AZs the selected subnets must span. Default 2. */
  readonly minAzs?: number;
}

export interface AuroraConfig {
  /** Security group attached to the existing Aurora cluster. */
  readonly securityGroupId: string;
  /** Whether this stack may add an ingress rule (Lambda SG -> 5432) to the Aurora SG. */
  readonly manageIngressRule: boolean;
  readonly port: number;
  /** Secrets Manager secret (RDS JSON format) for the ETL database user. */
  readonly secretArn: string;
  /** Customer-managed KMS key encrypting that secret, if not the AWS-managed key. */
  readonly secretKmsKeyArn?: string;
}

export interface SybaseConfig {
  /** Secrets Manager secret: { username, password, host, port, dbname }. */
  readonly secretArn: string;
  readonly secretKmsKeyArn?: string;
  /** CIDR(s) where Sybase listens (on-prem range or peered VPC), used for SG egress. */
  readonly cidrs: string[];
  readonly port: number;
}

export interface EtlConfig {
  readonly sourceQuery: string;
  /** Lower-case schema.table in Aurora. */
  readonly targetTable: string;
  readonly memoryMb: number;
  /** Lambda timeout in minutes (max 15). */
  readonly timeoutMinutes: number;
  readonly sybaseCommandTimeoutSeconds: number;
  readonly maxAttempts: number;
  readonly logRetentionDays: number;
}

export interface ScheduleConfig {
  /** EventBridge Scheduler expression. Default: daily at 02:00. */
  readonly expression: string;
  /** IANA timezone for the expression, e.g. 'Africa/Johannesburg' or 'UTC'. */
  readonly timezone: string;
  /** Start disabled (e.g. before the first manual verification run). */
  readonly enabled: boolean;
  readonly retryAttempts: number;
  readonly maxEventAgeSeconds: number;
}

export interface MonitoringConfig {
  /** Email subscribed to the alarm topic (optional; add Chatbot/PagerDuty out-of-band). */
  readonly alarmEmail?: string;
  /** Alarm if no successful run has been recorded for this many hours. */
  readonly staleAfterHours: number;
}
