#!/bin/sh
# Fresh core DB only. Migrator owns schema; runtime has DML, not DDL.
set -eu
psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" <<'SQL'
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
GRANT USAGE ON SCHEMA public TO :"runtime";
-- Core migrations use CREATE SCHEMA IF NOT EXISTS; security migrations do
-- not. Pre-create only the core schema and scope defaults to it. Lane 08's
-- SecurityDatabasePrivileges operator grants exact security privileges after
-- migrations and rejects broad DELETE/UPDATE grants on those schemas.
CREATE SCHEMA marb_core AUTHORIZATION :"migrator";
REVOKE ALL ON SCHEMA marb_core FROM PUBLIC;
GRANT USAGE ON SCHEMA marb_core TO :"runtime";
ALTER DEFAULT PRIVILEGES FOR ROLE :"migrator" IN SCHEMA marb_core GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO :"runtime";
ALTER DEFAULT PRIVILEGES FOR ROLE :"migrator" IN SCHEMA marb_core GRANT USAGE, SELECT ON SEQUENCES TO :"runtime";
SQL
