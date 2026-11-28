# Runbook: Sybase connectivity

## When to use
Audit `error_type` is `AdoNetCore.AseClient.AseException`, `SocketException` or `TimeoutException`, or the logs show
`Login failed`, `connection refused` or `timed out` against Sybase.

## Impact
No load until resolved. Existing data is safe.

## Diagnose

```mermaid
%%{init: {'theme':'dark'}}%%
flowchart TD
    s{"Symptom"} -- "timeout on connect" --> n["Network path:<br/>route tables of ResolvedSubnetIds → VPN/DX/TGW,<br/>on-prem firewall allows Lambda subnets' CIDRs"]
    s -- "connection refused" --> p["Sybase listener down or wrong port<br/>(secret 'port', config sybase.port)"]
    s -- "Login failed" --> c["Credentials / account locked<br/>→ secret-rotation.md"]
    s -- "query timeout (after connect)" --> q["Long-running query / blocking<br/>→ sp_who, sp_lock on ASE"]
    s -- "deadlock 1205" --> d["Retried automatically;<br/>persistent → schedule off-peak"]
```

1. **Which subnets / IPs?** Stack outputs `ResolvedSubnetIds`. The Lambda ENIs take IPs from those subnets' CIDRs,
   which must be allowed by the on-prem firewall and the Sybase host.
2. **Security group egress:** the Lambda SG must allow `sybase.port` to `sybase.cidrs` (`infra/config/<env>.ts`).
3. **Route:** check the route tables of the resolved subnets for a route to the Sybase CIDR (VGW/TGW/peering).
4. **Reachability test** from the same subnets: use *VPC Reachability Analyzer* from a Lambda ENI to the Sybase IP:5000,
   or run a one-off test from an EC2 instance in the same subnet: `nc -vz <sybase-host> 5000`.
5. **Server side:** on ASE, check `sp_who` for blocking and the errorlog for login failures.

## Resolve
Fix the failing layer (route, firewall, SG, listener, credentials), then re-run the date
([manual-run-and-backfill](manual-run-and-backfill.md)). If the CIDR or port changed, update the config and deploy.

## Verify
A manual run succeeds and `rows_read` is in line with recent days.
