#!/usr/bin/env bash
# Everything that has to pass before a push: the whole suite with PostgreSQL in both configurations, and the
# chaos run when the push changes the code it is for. The image build skips every test that needs the database,
# more than half of them, so without this a push goes out untested by those.
#
#   enf-sql subprod --run -- tools/prepush.sh [base=origin/Migration]
#
# About 7 minutes, 25 more with the chaos run. ENFORCER_PREPUSH_SEEDS sets its number of seeds (default 500).
# Refuses to run without the database or with uncommitted changes: it would not have tested what is pushed.
set -uo pipefail

base=${1:-origin/Migration}
cd "$(dirname "$0")/.."

if [ -z "${ENFORCER_TEST_POSTGRES:-}" ]; then
  echo "No test database: run it as  enf-sql subprod --run -- tools/prepush.sh" >&2
  exit 2
fi
if [ -n "$(git status --porcelain)" ]; then
  echo "Uncommitted changes: commit them first, so what is tested is what is pushed." >&2
  exit 2
fi
changed=$(git diff --name-only "$base"...HEAD) || { echo "Cannot compare with $base." >&2; exit 2; }
if [ -z "$changed" ]; then
  echo "Nothing to push against $base."
  exit 0
fi

for config in Debug Premium; do
  tools/test.sh "${ENFORCER_TEST_SHARDS:-6}" "$config" || { echo "NOT READY: $config failed." >&2; exit 1; }
done

if grep -qE '^src/Enforcer5/(Enforcement/|Raids/|Helpers/(TelegramGateway|FloodControl|CommandLimiter)\.cs)' <<<"$changed"; then
  echo "Enforcement, raid or rate limit code changed: chaos run."
  tools/chaos.sh "${ENFORCER_PREPUSH_SEEDS:-500}" || { echo "NOT READY: the chaos run failed." >&2; exit 1; }
fi

echo "READY: $(git rev-parse --short HEAD) passed."
