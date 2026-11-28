import { EnvironmentConfig } from './types';

/**
 * PROD environment. Replace every REPLACE_ME value before the first deploy
 * (see docs/configuration.md and docs/runbooks/deploy.md).
 */
export const prod: EnvironmentConfig = {
  envName: 'prod',
  account: process.env.CDK_PROD_ACCOUNT ?? '222222222222',
  region: process.env.CDK_PROD_REGION ?? 'eu-west-1',

  network: {
    vpcTags: { Name: 'REPLACE_ME-prod-vpc' },
    minAzs: 2,
  },

  aurora: {
    securityGroupId: 'sg-0bbbbbbbbbbbbbbb2', // REPLACE_ME
    // In prod the Aurora SG is usually owned by the database stack; add the rule there.
    manageIngressRule: false,
    port: 5432,
    secretArn: 'arn:aws:secretsmanager:eu-west-1:222222222222:secret:etl/prod/aurora-REPLACE',
  },

  sybase: {
    secretArn: 'arn:aws:secretsmanager:eu-west-1:222222222222:secret:etl/prod/sybase-REPLACE',
    cidrs: ['10.100.0.0/16'],
    port: 5000,
  },

  etl: {
    sourceQuery: 'select trade_id, symbol, quantity, price, trade_date, counterparty from trades',
    targetTable: 'etl.trades',
    memoryMb: 2048,
    timeoutMinutes: 15,
    sybaseCommandTimeoutSeconds: 600,
    maxAttempts: 3,
    logRetentionDays: 365,
  },

  schedule: {
    expression: 'cron(0 2 * * ? *)',
    timezone: 'UTC',
    enabled: true,
    retryAttempts: 2,
    maxEventAgeSeconds: 3600,
  },

  monitoring: {
    alarmEmail: 'REPLACE_ME@example.com',
    staleAfterHours: 26,
  },

  tags: {
    owner: 'data-platform',
    costCenter: 'REPLACE_ME',
  },
};
