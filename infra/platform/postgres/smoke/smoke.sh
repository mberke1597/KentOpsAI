# postgres-smoke: end-to-end check of the postgres bootstrap, run by the postgres-smoke Job (namespace data).
# Prints "PG SMOKE OK" on success and exits non-zero on the first failed check.
# Passwords come from env and are never printed. Every write attempt by kentops_agent_ro must be rejected.

fail() {
  echo "PG SMOKE FAIL: $*" >&2
  exit 1
}

case "${EMBED_DIM:-}" in
  ''|*[!0-9]*) fail "EMBED_DIM is missing or not numeric" ;;
esac

psql_as_bff() {
  PGUSER=kentops_bff PGPASSWORD="$KENTOPS_BFF_PASSWORD" \
    psql -h postgres -p 5432 -d kentops -X -q -t -A -v ON_ERROR_STOP=1 "$@"
}

psql_as_ro() {
  PGUSER=kentops_agent_ro PGPASSWORD="$KENTOPS_AGENT_RO_PASSWORD" \
    psql -h postgres -p 5432 -d kentops -X -q -t -A -v ON_ERROR_STOP=1 "$@"
}

# 1. pgvector extension is installed.
ext=$(psql_as_bff -c "SELECT extname FROM pg_extension WHERE extname = 'vector'") \
  || fail "query on pg_extension failed"
[ "$ext" = "vector" ] || fail "vector extension is not installed"
echo "ok: pgvector extension present"

# 2. BFF role can create a vector($EMBED_DIM) column, insert, and run a cosine-distance query.
#    The temp table lives only in this session, so everything runs in one psql session.
vec=$(awk -v n="$EMBED_DIM" 'BEGIN {
  printf "[";
  for (i = 1; i <= n; i++) printf "%s%.1f", (i > 1 ? "," : ""), ((i % 7) + 1) / 10;
  printf "]";
}') || fail "could not build a test vector"

hit=$(psql_as_bff <<EOF
CREATE TEMP TABLE smoke_vec (id int PRIMARY KEY, v vector($EMBED_DIM));
INSERT INTO smoke_vec VALUES (1, '$vec');
SELECT id FROM smoke_vec ORDER BY v <=> '$vec' LIMIT 1;
EOF
) || fail "BFF vector($EMBED_DIM) check failed"
[ "$hit" = "1" ] || fail "cosine query returned '$hit', expected 1"
echo "ok: kentops_bff vector($EMBED_DIM) insert and <=> query"

# 3. Read-only role: can read the agent view, and every write is rejected.
ok=$(psql_as_ro -c "SELECT ok FROM agent_views.ping") || fail "kentops_agent_ro cannot read agent_views.ping"
[ "$ok" = "1" ] || fail "unexpected result from agent_views.ping: '$ok'"
echo "ok: kentops_agent_ro reads agent_views.ping"

# reject <label> <sql> <required-error-substring or empty>
reject() {
  err=$(psql_as_ro -c "$2" 2>&1 >/dev/null) && fail "write accepted for kentops_agent_ro: $1"
  if [ -n "$3" ]; then
    case "$err" in
      *"$3"*) ;;
      *) fail "write rejected for an unexpected reason ($1): $err" ;;
    esac
  fi
  echo "ok: rejected ($1)"
}

reject "CREATE TABLE in public" "CREATE TABLE public.smoke_ro_x (i int)" "permission denied"
reject "INSERT into agent view" "INSERT INTO agent_views.ping VALUES (1)" ""
reject "CREATE TABLE in agent_views" "CREATE TABLE agent_views.smoke_ro_x (i int)" "permission denied"
reject "CREATE TEMP TABLE" "CREATE TEMP TABLE smoke_ro_tmp (i int)" "permission denied"

echo "PG SMOKE OK"
