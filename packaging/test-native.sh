#!/usr/bin/env bash
# Smoke test for a native build: the agent bans from a log file (dry-run firewall) and the command line sees it.
#   packaging/test-native.sh <dir with banish and banish-agent>
set -euo pipefail
BIN="$(cd "${1:?directory}" && pwd)"
WORK="$(mktemp -d)"
AGENT=""
cleanup() { if [ -n "$AGENT" ]; then kill "$AGENT" 2>/dev/null || true; wait "$AGENT" 2>/dev/null || true; fi; rm -rf "$WORK"; }
trap cleanup EXIT

# The packages promise glibc 2.34 (Debian 12, Ubuntu 22.04, RHEL 9), however new the build machine is.
for f in banish banish-agent libe_sqlite3.so; do
  NEEDS="$(objdump -T "$BIN/$f" | grep -oE 'GLIBC_[0-9.]+' | sort -uV | tail -1)"
  if [ "$(printf '%s\nGLIBC_2.34\n' "$NEEDS" | sort -V | tail -1)" != GLIBC_2.34 ]; then echo "FAILED: $f needs $NEEDS" >&2; exit 1; fi
done

fail() { echo "FAILED: $1" >&2; cat "$WORK/agent.log" >&2; exit 1; }

touch "$WORK/app.log"
cat > "$WORK/banish.json" <<JSON
{
  "Store": { "ConnectionString": "Data Source=$WORK/banish.db" },
  "Firewall": { "Provider": "DryRun" },
  "Reconcile": { "IntervalSeconds": 2 },
  "Rules": [ { "Name": "app", "Paths": [ "$WORK/app.log" ], "Patterns": [ "denied (?<ip>\\\\S+)$" ], "MaxRetry": 3, "BanMinutes": [ 60 ] } ]
}
JSON
banish() { "$BIN/banish" --config "$WORK/banish.json" "$@"; }

# Started in a directory with many others below it, as systemd does with "/": it must not watch them all.
mkdir -p "$WORK"/tree/{1..20}/{1..20}
(cd "$WORK" && exec "$BIN/banish-agent" --config "$WORK/banish.json") > "$WORK/agent.log" 2>&1 &
AGENT=$!
for _ in $(seq 30); do grep -q "watching" "$WORK/agent.log" && break; sleep 0.5; done
grep -q "watching" "$WORK/agent.log" || fail "the agent did not start"
WATCHES="$(cat /proc/"$AGENT"/fdinfo/* 2>/dev/null | grep -c ^inotify || true)"
[ "$WATCHES" -lt 20 ] || fail "the agent watches $WATCHES directories"
for _ in 1 2 3; do echo "denied 203.0.113.5" >> "$WORK/app.log"; done
for _ in $(seq 20); do banish list | grep -q "^203.0.113.5 " && break; sleep 0.5; done
banish list | grep -q "^203.0.113.5 .* app " || fail "no ban for 203.0.113.5"
banish unban 203.0.113.5
banish ban 2001:db8::1 --for 2h --reason test
banish allow add 192.0.2.1 --note office
banish allow list | grep -q office || fail "allow-list"
banish status | grep -q "^Active bans:  1 " || fail "status"
banish config show | grep -q '"DryRun"' || fail "config show"
banish prune --dry-run
kill -0 "$AGENT" || fail "the agent stopped"
if grep -E "fail:|Unhandled" "$WORK/agent.log"; then fail "errors in the agent log"; fi
echo "native build OK"
