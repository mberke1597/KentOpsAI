# redis-smoke: checks auth, AOF and a Streams round trip against redis.kentops.svc:6379.
# Run by the redis-smoke Job (namespace kentops). Prints "REDIS SMOKE OK" on success.
# The password is passed through REDISCLI_AUTH, so it is not in the redis-cli argv.

fail() {
  echo "REDIS SMOKE FAIL: $*" >&2
  exit 1
}

export REDISCLI_AUTH="$REDIS_PASSWORD"
R="redis-cli -h redis -p 6379"
STREAM=smoke.stream
GROUP=g
CONSUMER=c1

# 1. Auth and reachability.
pong=$($R PING) || fail "PING failed (auth or connectivity)"
[ "$pong" = "PONG" ] || fail "unexpected PING reply"
echo "ok: authenticated PING"

# 2. AOF must be on (CONFIG GET prints the key and then the value on separate lines).
aof=$($R CONFIG GET appendonly | tail -n 1) || fail "CONFIG GET appendonly failed"
[ "$aof" = "yes" ] || fail "appendonly is '$aof', expected yes"
echo "ok: appendonly yes"

# 3. Streams round trip. The group is created before the XADD so the consumer sees the new entry.
$R DEL "$STREAM" >/dev/null || fail "DEL failed"
$R XGROUP CREATE "$STREAM" "$GROUP" '$' MKSTREAM >/dev/null || fail "XGROUP CREATE failed"
$R XADD "$STREAM" '*' k v >/dev/null || fail "XADD failed"

read_out=$($R XREADGROUP GROUP "$GROUP" "$CONSUMER" COUNT 1 STREAMS "$STREAM" '>') \
  || fail "XREADGROUP failed"
entry_id=$(printf '%s\n' "$read_out" | sed -n '2p')
[ -n "$entry_id" ] || fail "XREADGROUP returned no entry"
printf '%s\n' "$read_out" | grep -qx 'v' || fail "XREADGROUP entry does not contain the expected value"
echo "ok: XREADGROUP delivered entry $entry_id"

acked=$($R XACK "$STREAM" "$GROUP" "$entry_id") || fail "XACK failed"
[ "$acked" = "1" ] || fail "XACK acknowledged '$acked' entries, expected 1"
echo "ok: XACK"

$R DEL "$STREAM" >/dev/null || fail "cleanup DEL failed"

echo "REDIS SMOKE OK"
