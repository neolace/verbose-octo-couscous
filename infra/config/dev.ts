import { EnvironmentConfig } from './types';

/**
 * DEV environment. Replace every REPLACE_ME value before the first deploy
 * (see docs/configuration.md and docs/runbooks/deploy.md).
 */
export const dev: EnvironmentConfig = {
  envName: 'dev',
  account: process.env.CDK_DEV_ACCOUNT ?? '111111111111',
  region: process.env.CDK_DEV_REGION ?? 'eu-west-1',

  network: {
    vpcTags: { Name: 'REPLACE_ME-dev-vpc' },
    minAzs: 2,
  },

  aurora: {
    securityGroupId: 'sg-0aaaaaaaaaaaaaaa1', // REPLACE_ME
    manageIngressRule: true,
    port: 5432,
    secretArn: 'arn:aws:secretsmanager:eu-west-1:111111111111:secret:etl/dev/aurora-REPLACE',
  },

  sybase: {
    secretArn: 'arn:aws:secretsmanager:eu-west-1:111111111111:secret:etl/dev/sybase-REPLACE',
    cidrs: ['10.200.0.0/16'],
    port: 5000,
  },

  etl: {
    sourceQuery: 'select trade_id, symbol, quantity, price, trade_date, counterparty from trades',
    targetTable: 'etl.trades',
    memoryMb: 1024,
    timeoutMinutes: 15,
    sybaseCommandTimeoutSeconds: 600,
    maxAttempts: 3,
    logRetentionDays: 30,
  },

  schedule: {
    expression: 'cron(0 2 * * ? *)',
    timezone: 'UTC',
    enabled: true,
    retryAttempts: 2,
    maxEventAgeSeconds: 3600,
  },

  monitoring: {
    staleAfterHours: 26,
  },

  tags: {
    owner: 'data-platform',
    costCenter: 'REPLACE_ME',
  },
};
