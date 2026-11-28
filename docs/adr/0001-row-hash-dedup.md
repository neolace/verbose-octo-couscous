# ADR-0001: Deduplicate by row-content hash

- Status: Accepted
- Date: 2026-11-28

## Context

Each day the full Sybase query runs again. Most rows were loaded on earlier days, so the target must not
grow with repeats. The source has no reliable change timestamp, and the requirement is "deduplicate by
row-content hash".

## Decision

- Each row's business columns are canonicalised and hashed with SHA-256 (`RowHasher`, algorithm **v1**):
  columns sorted by lower-cased name; a type tag per value; invariant culture; decimals scale-normalised;
  UTC for instants; an explicit NULL tag; every field length-prefixed; the algorithm version mixed into the hash.
- `row_hash bytea PRIMARY KEY` on the target; insert with `ON CONFLICT (row_hash) DO NOTHING`.
- In-batch duplicates are collapsed with `DISTINCT ON (row_hash)`.

## Consequences

- An exact repeat is stored once. Any change to any business value produces a new row, so the table is an
  append-only history of distinct row versions. It is not a current-state mirror; consumers who want the
  latest version per business key should query by key ordered by `loaded_at`.
- SHA-256 collisions are not a practical concern (2^-128 birthday bound).
- **Changing the canonical form re-keys every row.** `RowHasherTests.Hash_IsStableAcrossReleases` pins a golden
  value. To change the algorithm: bump `AlgorithmVersion`, then either backfill `row_hash` for existing rows
  in a migration, or accept one day of re-inserted rows. Record the choice in a new ADR.
- Re-ordering SELECT columns does not change hashes. Renaming or adding a column does, by design.
