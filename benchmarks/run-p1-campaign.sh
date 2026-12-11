#!/usr/bin/env bash
# Run from the repository root with a Release benchmark runner and published CLI.
set -euo pipefail
if [[ $# != 4 ]]; then
  echo "usage: $0 RUNNER_DLL NATIVE_CLI SCRATCH_ROOT NEW_RESULTS_DIR" >&2
  exit 2
fi
runner=$(realpath "$1")
cli=$(realpath "$2")
scratch=$(realpath -m "$3")
output=$(realpath -m "$4")
mkdir -p "$scratch"
[[ ! -e "$output" ]] || { echo "Results directory must be new" >&2; exit 2; }
[[ $(findmnt -n -o FSTYPE -T "$scratch") == ext4 ]] || { echo "Scratch is not ext4" >&2; exit 2; }
# Unix socket paths are bounded; prefer a short scratch path.
[[ ${#scratch} -le 55 ]] || { echo "Use a shorter scratch path" >&2; exit 2; }
mkdir -p "$output"
findmnt -n -o SOURCE,FSTYPE,OPTIONS -T "$scratch" > "$output/filesystem.txt"
for nodes in 1 16 64 256 1024 4096; do
  dotnet "$runner" --mode host --host-mode nativeaot --host "$cli" --nodes "$nodes" \
    --iterations 3 --warmup 1 --cache warm --reconnect true --timeout 7200 \
    --scratch-root "$scratch" --output "$output/durable-$nodes"
  dotnet "$runner" --mode storage --nodes "$nodes" --iterations 3 --warmup 1 \
    --timeout 3600 --scratch-root "$scratch" --output "$output/storage-$nodes"
done
for clients in 1 4 8 16; do
  dotnet "$runner" --mode host --host-mode nativeaot --host "$cli" --nodes 1 \
    --clients "$clients" --operations 1000 --jobs 4 --iterations 1 --warmup 0 \
    --cache warm --reconnect true --timeout 7200 --scratch-root "$scratch" \
    --output "$output/mutating-$clients"
done
