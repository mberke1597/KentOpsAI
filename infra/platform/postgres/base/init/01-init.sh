# postgres-init (ConfigMap key 01-init.sh, mounted at /docker-entrypoint-initdb.d).
# Runs only when the PGDATA directory is empty, i.e. on the first start of a fresh PVC. The image
# entrypoint SOURCES this file (the ConfigMap mount is not executable), so do not call exit in it.
# Passwords come from env (postgres-credentials Secret) and are handed to psql as variables; they are
# never echoed. Changing a password later requires a fresh data PVC (teardown.ps1 first).

: "${KENTOPS_BFF_PASSWORD:?KENTOPS_BFF_PASSWORD is not set}"
: "${KENTOPS_AGENT_RO_PASSWORD:?KENTOPS_AGENT_RO_PASSWORD is not set}"

psql -v ON_ERROR_STOP=1 --username "${POSTGRES_USER:-postgres}" --dbname postgres \
  -v bff_pw="${KENTOPS_BFF_PASSWORD}" \
  -v ro_pw="${KENTOPS_AGENT_RO_PASSWORD}" <<'EOSQL'
-- Roles (cluster-wide). Neither role is a superuser.
CREATE ROLE kentops_bff LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE PASSWORD :'bff_pw';
CREATE ROLE kentops_agent_ro LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE PASSWORD :'ro_pw';

ALTER DATABASE kentops OWNER TO kentops_bff;

\connect kentops

-- Extension must be created by the superuser before ownership moves to kentops_bff.
CREATE EXTENSION IF NOT EXISTS vector;

-- public schema: owned by the BFF, nobody else may create objects there.
ALTER SCHEMA public OWNER TO kentops_bff;
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
REVOKE ALL ON SCHEMA public FROM kentops_agent_ro;

-- Temporary tables are a write path too; only the BFF may create them.
REVOKE TEMPORARY ON DATABASE kentops FROM PUBLIC;
GRANT TEMPORARY ON DATABASE kentops TO kentops_bff;

-- agent_views: the only schema the read-only agent role can read. Future objects are covered by
-- ALTER DEFAULT PRIVILEGES for kentops_bff. The embedding table and its dimension (driven by the
-- kentops-embedding ConfigMap) are created by BFF migrations, not here.
CREATE SCHEMA agent_views AUTHORIZATION kentops_bff;
GRANT USAGE ON SCHEMA agent_views TO kentops_agent_ro;

SET ROLE kentops_bff;
CREATE VIEW agent_views.ping AS SELECT 1 AS ok;
RESET ROLE;

GRANT SELECT ON ALL TABLES IN SCHEMA agent_views TO kentops_agent_ro;
ALTER DEFAULT PRIVILEGES FOR ROLE kentops_bff IN SCHEMA agent_views
  GRANT SELECT ON TABLES TO kentops_agent_ro;
EOSQL
