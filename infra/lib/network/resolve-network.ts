import * as ec2 from 'aws-cdk-lib/aws-ec2';
import { Construct } from 'constructs';
import { NetworkConfig } from '../../config/types';

export interface ResolvedNetwork {
  readonly vpc: ec2.IVpc;
  readonly subnets: ec2.SelectedSubnets;
  /** How the subnets were chosen, emitted as a stack output for traceability. */
  readonly selectionDescription: string;
}

/**
 * Resolves the VPC and its private subnets when the stack is built (synth time).
 *
 * - The VPC is found with `Vpc.fromLookup` (by id or tags). The CDK CLI performs the lookup with
 *   the deploying credentials and caches the result in `cdk.context.json`, which is committed so
 *   every build of the same commit produces the same template.
 * - Subnets are never hard-coded: PRIVATE_WITH_EGRESS subnets are preferred, falling back to
 *   PRIVATE_ISOLATED (or a named private subnet group). Public subnets are never selected.
 * - Synth fails fast if no private subnets exist or they span fewer than `minAzs` AZs, rather than
 *   deploying a single-AZ or internet-facing function.
 */
export function resolveNetwork(scope: Construct, id: string, config: NetworkConfig): ResolvedNetwork {
  if (!config.vpcId && !config.vpcTags) {
    throw new Error('network: set either vpcId or vpcTags to locate the VPC.');
  }

  const vpc = ec2.Vpc.fromLookup(scope, id, {
    vpcId: config.vpcId,
    tags: config.vpcTags,
    subnetGroupNameTag: config.subnetGroupNameTag,
  });

  const attempts: Array<{ selection: ec2.SubnetSelection; description: string }> = config.subnetGroupName
    ? [{ selection: { subnetGroupName: config.subnetGroupName, onePerAz: true }, description: `group:${config.subnetGroupName}` }]
    : [
        { selection: { subnetType: ec2.SubnetType.PRIVATE_WITH_EGRESS, onePerAz: true }, description: 'PRIVATE_WITH_EGRESS' },
        { selection: { subnetType: ec2.SubnetType.PRIVATE_ISOLATED, onePerAz: true }, description: 'PRIVATE_ISOLATED' },
      ];

  const publicIds = new Set(vpc.publicSubnets.map((s) => s.subnetId));
  const minAzs = config.minAzs ?? 2;

  for (const { selection, description } of attempts) {
    let subnets: ec2.SelectedSubnets;
    try {
      subnets = vpc.selectSubnets(selection);
    } catch {
      continue; // No subnets of this type/group in the VPC.
    }

    if (subnets.subnets.length === 0) {
      continue;
    }

    if (subnets.subnets.some((s) => publicIds.has(s.subnetId))) {
      throw new Error(`network: subnet selection '${description}' contains public subnets; choose a private group.`);
    }

    const azCount = new Set(subnets.availabilityZones).size;
    if (azCount < minAzs) {
      throw new Error(
        `network: ${description} resolved to ${subnets.subnets.length} subnet(s) across ${azCount} AZ(s); ` +
          `at least ${minAzs} AZs are required.`,
      );
    }

    return { vpc, subnets, selectionDescription: description };
  }

  const where = config.vpcId ?? JSON.stringify(config.vpcTags);
  throw new Error(`network: no private subnets found in VPC ${where}.`);
}
