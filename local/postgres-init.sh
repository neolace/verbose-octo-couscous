#!/usr/bin/env bash
# Runs once when the local postgres volume is first initialised.
# Applies every Aurora migration in order, then creates the local app login.
set -euo pipefail

for f in /docker-entrypoint-initdb.d/migrations/V*.sql; do
  echo "applying ${f}"
  psql -v ON_ERROR_STOP=1 --username "${POSTGRES_USER}" --dbname "${POSTGRES_DB}" -f "${f}"
done

psql -v ON_ERROR_STOP=1 --username "${POSTGRES_USER}" --dbname "${POSTGRES_DB}" <<SQL
DO \$\$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'etl_app') THEN
    CREATE ROLE etl_app LOGIN PASSWORD '${ETL_APP_PASSWORD}';
  END IF;
END
\$\$;
GRANT etl_writer TO etl_app;
SQL
