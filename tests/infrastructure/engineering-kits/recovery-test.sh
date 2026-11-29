#!/usr/bin/env bash
set -euo pipefail

cli=$1
consumer=$2
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
project="$tmp/Recovery"

"$cli" new runtime KitRecovery "$project"
kit=$("$cli" kit plan linux-gcc --project "$project" | jq -er .kitLockSha256)
"$cli" kit lock linux-gcc --project "$project" --plan-sha "$kit"
configuration=$("$cli" restore --project "$project" --kit linux-gcc --plan --json | jq -er .configurationLockSha256)
"$cli" restore --project "$project" --kit linux-gcc --configuration-plan-sha "$configuration"
# Stop after the running intent and dispatch binding are durable, before the process starts.
CMAKEWORKFLOW_TEST_FAULT=after-checkpoint CMAKEWORKFLOW_TEST_NODE=release-build CMAKEWORKFLOW_TEST_MARKER="$tmp/ready" \
  "$cli" build --project "$project" --kit linux-gcc --no-history > "$tmp/run.log" 2>&1 &
process=$!
for (( attempt=0; attempt<150; attempt++ )); do
  if test -s "$tmp/ready"; then break; fi
  kill -0 "$process" || { cat "$tmp/run.log"; exit 1; }
  sleep .2
done
if ! test -s "$tmp/ready"; then
  kill -TERM "$process"
  wait "$process" || true
  cat "$tmp/run.log"
  exit 1
fi
kill -KILL "$process"
wait "$process" 2>/dev/null || true
operation=$(awk '/^Operation ID / {print $3}' "$tmp/run.log")
test -n "$operation"
"$cli" kit use linux-system-clang --project "$project"
# The operation is Host-owned. Inspect, reconcile and resume its durable revision
# through the SDK rather than trying standalone recovery on a JSON projection.
"$consumer" --kit-recover "$project" "$operation"
