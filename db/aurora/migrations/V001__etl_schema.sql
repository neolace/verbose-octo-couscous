-- V001: ETL schema, audit table and sample target table.
-- Idempotent: safe to re-run. Apply with psql against the Aurora writer endpoint
-- (see docs/runbooks/deploy.md) or automatically by local/docker-compose.yml.

CREATE SCHEMA IF NOT EXISTS etl;

-- One row per Lambda run. Source of truth for idempotency and reconciliation.
CREATE TABLE IF NOT EXISTS etl.run_audit (
    run_id          uuid         PRIMARY KEY,
    run_date        date         NOT NULL,
    target_table    text         NOT NULL,
    status          text         NOT NULL CHECK (status IN ('STARTED', 'SUCCEEDED', 'FAILED', 'SKIPPED')),
    trigger_source  text         NOT NULL,            -- 'scheduler' | 'manual'
    execution_id    text         NULL,                -- EventBridge Scheduler execution id
    query_sha256    text         NOT NULL,            -- hash of the SQL text actually executed
    rows_read       bigint       NULL,
    rows_staged     bigint       NULL,
    rows_inserted   bigint       NULL,
    rows_duplicate  bigint       NULL,
    started_at      timestamptz  NOT NULL DEFAULT now(),
    finished_at     timestamptz  NULL,
    duration_ms     bigint       NULL,
    error_type      text         NULL,
    error_message   text         NULL
);

CREATE INDEX IF NOT EXISTS ix_run_audit_date_status
    ON etl.run_audit (target_table, run_date, status);

-- Sample target table matching db/sybase/seed. Real tables follow the same contract:
--   * business columns named exactly like the source query's result columns
--   * row_hash  bytea  PRIMARY KEY  (SHA-256 of the canonicalised business columns)
--   * run_id    uuid   NOT NULL     (which run first loaded the row)
--   * loaded_at timestamptz         (when it was first loaded)
CREATE TABLE IF NOT EXISTS etl.trades (
    trade_id      integer        NOT NULL,
    symbol        varchar(16)    NOT NULL,
    quantity      integer        NOT NULL,
    price         numeric(18, 4) NOT NULL,
    trade_date    timestamp      NOT NULL,
    counterparty  varchar(64)    NULL,
    row_hash      bytea          NOT NULL,
    run_id        uuid           NOT NULL,
    loaded_at     timestamptz    NOT NULL DEFAULT now(),
    CONSTRAINT pk_trades PRIMARY KEY (row_hash),
    CONSTRAINT ck_trades_row_hash_len CHECK (octet_length(row_hash) = 32)
);

CREATE INDEX IF NOT EXISTS ix_trades_run_id ON etl.trades (run_id);

-- Least-privilege runtime role. The Lambda's database user is granted this role.
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'etl_writer') THEN
        CREATE ROLE etl_writer NOLOGIN;
    END IF;
END
$$;

GRANT USAGE ON SCHEMA etl TO etl_writer;
GRANT SELECT, INSERT ON etl.trades TO etl_writer;
GRANT SELECT, INSERT, UPDATE ON etl.run_audit TO etl_writer;
DO $$
BEGIN
    EXECUTE format('GRANT TEMPORARY ON DATABASE %I TO etl_writer', current_database());
END
$$;
