#!/bin/sh
# Fresh core DB only. Create isolated roles; the canonical Marb.Api operator owns all schema and table grants.
set -eu
psql -X -v ON_ERROR_STOP=1 --single-transaction --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" -f - <<'SQL'
\getenv runtime MARB_DB_ROLE
\getenv runtime_password MARB_DB_PASSWORD
\getenv migrator MARB_DB_MIGRATOR_ROLE
\getenv migrator_password MARB_DB_MIGRATOR_PASSWORD
\getenv database POSTGRES_DB
CREATE ROLE :"runtime" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD :'runtime_password';
CREATE ROLE :"migrator" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD :'migrator_password';
ALTER DATABASE :"database" OWNER TO :"migrator";
REVOKE CONNECT, TEMPORARY ON DATABASE :"database" FROM PUBLIC;
GRANT CONNECT ON DATABASE :"database" TO :"runtime", :"migrator";
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
-- Do not precreate marb_core: db-migrate --fresh explicitly requires absence.
-- Do not install blanket defaults: db-grants rejects excessive privileges.
-- Exact grants and UUID fencing belong to the actual core/security operators.
SQL
