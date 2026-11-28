# ADR-0004: CDK in TypeScript; resolve private subnets at synth time

- Status: Accepted
- Date: 2026-11-28

## Context

The infrastructure joins an existing VPC. Hard-coding subnet IDs per environment is brittle: subnets get
replaced, AZs get added, and copy-paste errors put a function in a public subnet.

## Decision

- CDK in TypeScript (the most widely used CDK language, with the best construct and cdk-nag support).
- The VPC is found with `Vpc.fromLookup` (by id or tags). The **private subnets are selected from the lookup result
  at synth time**: `PRIVATE_WITH_EGRESS`, else `PRIVATE_ISOLATED`, or a named private group.
- Synth fails on: no private subnets, public subnets in the selection, or fewer than `minAzs` AZs.
- `infra/cdk.context.json` (the lookup cache) is committed. The deploy pipeline fails if a synth changes it,
  so network changes are reviewed in a pull request.

## Consequences

- Synth needs read-only EC2 describe permissions, which the deploy role already has, plus network access to AWS.
- Unit tests stub the lookup through context (`infra/test/helpers.ts`) and run offline.
- To pick up VPC changes: `npx cdk context --reset <key>` (or `--clear`), synth, then commit the updated
  `cdk.context.json` ([deploy runbook](../runbooks/deploy.md)).
