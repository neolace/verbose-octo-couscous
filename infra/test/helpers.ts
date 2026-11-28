import * as fs from 'node:fs';
import * as os from 'node:os';
import * as path from 'node:path';
import { App, Validations } from 'aws-cdk-lib';
import { AwsSolutionsChecks } from 'cdk-nag';
import * as lambda from 'aws-cdk-lib/aws-lambda';
import { EnvironmentConfig } from '../config/types';
import { dev } from '../config/dev';
import { ScheduledEtlStack } from '../lib/scheduled-etl-stack';

type SubnetType = 'Public' | 'Private' | 'Isolated';

export interface FakeSubnetGroup {
  name: string;
  type: SubnetType;
  azs: string[];
}

/** A stub function bundle so tests never need `dotnet publish`. */
export function stubCode(): lambda.Code {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'etl-fn-'));
  fs.writeFileSync(path.join(dir, 'SybaseToAurora.Function.dll'), 'stub');
  return lambda.Code.fromAsset(dir);
}

/** Builds the VpcContextResponse the CDK CLI would have cached in cdk.context.json. */
export function fakeVpc(groups: FakeSubnetGroup[]) {
  let n = 0;
  const azs = [...new Set(groups.flatMap((g) => g.azs))];
  return {
    vpcId: 'vpc-0abc1234',
    vpcCidrBlock: '10.0.0.0/16',
    ownerAccountId: dev.account,
    availabilityZones: azs,
    subnetGroups: groups.map((g) => ({
      name: g.name,
      type: g.type,
      subnets: g.azs.map((az) => {
        n += 1;
        return {
          subnetId: `subnet-${g.type.toLowerCase()}${n}`,
          cidr: `10.0.${n}.0/24`,
          availabilityZone: az,
          routeTableId: `rtb-${n}`,
        };
      }),
    })),
  };
}

export const standardVpc = () =>
  fakeVpc([
    { name: 'Public', type: 'Public', azs: ['eu-west-1a', 'eu-west-1b', 'eu-west-1c'] },
    { name: 'App', type: 'Private', azs: ['eu-west-1a', 'eu-west-1b', 'eu-west-1c'] },
    { name: 'Data', type: 'Isolated', azs: ['eu-west-1a', 'eu-west-1b'] },
  ]);

/**
 * Synthesises the stack with a stubbed VPC lookup. The context key is discovered from a first
 * (dummy) synth so the test does not depend on the provider's key format.
 */
export function buildStack(
  vpcResponse: ReturnType<typeof fakeVpc> | undefined = standardVpc(),
  overrides: Partial<EnvironmentConfig> = {},
  options: { nag?: boolean } = {},
): ScheduledEtlStack {
  const config: EnvironmentConfig = { ...dev, ...overrides };
  const make = (context: Record<string, unknown>) => {
    const app = new App({ context });
    if (options.nag) {
      Validations.of(app).addPlugins(new AwsSolutionsChecks(app));
    }
    const stack = new ScheduledEtlStack(app, 'Test', {
      config,
      functionCode: stubCode(),
      env: { account: config.account, region: config.region },
    });
    return { app, stack };
  };

  if (!vpcResponse) {
    return make({}).stack;
  }

  // The lookup key does not depend on subnet selection, so probe without it (the dummy VPC has no named groups).
  const probe = (() => {
    const app = new App();
    const stack = new ScheduledEtlStack(app, 'Test', {
      config: { ...config, network: { ...config.network, subnetGroupName: undefined } },
      functionCode: stubCode(),
      env: { account: config.account, region: config.region },
    });
    return { app, stack };
  })();
  const missing = probe.app.synth().manifest.missing ?? [];
  const vpcKey = missing.find((m) => m.provider === 'vpc-provider')?.key;
  if (!vpcKey) {
    throw new Error('Expected a vpc-provider lookup');
  }
  return make({ [vpcKey]: vpcResponse }).stack;
}
