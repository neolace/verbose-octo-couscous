# ADR-0003: Managed `dotnet10` runtime (no Native AOT, no SnapStart)

- Status: Accepted
- Date: 2026-11-28

## Context

Lambda offers the managed `dotnet10` runtime, or Native AOT on `provided.al2023`. The Sybase driver
(`AdoNetCore.AseClient`) uses reflection and is not trim- or AOT-safe. The job runs once a day.

## Decision

- Managed `dotnet10` runtime on **arm64**, published framework-dependent with **ReadyToRun** for `linux-arm64`.
- No Native AOT, because of driver compatibility. No SnapStart: one cold start per day is negligible and
  SnapStart adds a caching cost.

## Consequences

- A cold start of a few hundred milliseconds, which is irrelevant at this cadence.
- If the job ever moves to a high-frequency schedule, revisit SnapStart. Use `SnapStartConf.ON_PUBLISHED_VERSIONS`,
  which works because the stack already publishes versions behind the `live` alias.
