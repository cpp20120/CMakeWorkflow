#!/usr/bin/env bash
set -Eeuo pipefail

# Real network/SSH.NET integration on a disposable localhost-only Docker sshd.
# No external credentials, Docker socket mount, privileged container, or TOFU.
repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../../.." && pwd)"
cd "$repo_root"
for command in docker dotnet ssh-keygen ssh-keyscan timeout git jq; do
  command -v "$command" >/dev/null || { echo "Missing prerequisite: $command" >&2; exit 2; }
done

tmp="$(mktemp -d)"
chmod 0700 "$tmp"
umask 077
container=''
image="cmwf-sshd-smoke-$(date +%s)-$$"
cleanup() {
  local code=$?
  trap - EXIT
  if [[ -n "$container" ]]; then
    if (( code != 0 )); then
      echo '--- Docker sshd/Host diagnostics ---' >&2
      docker logs "$container" >&2 || true
      docker exec "$container" sh -c 'cat /tmp/cmwf-host.log 2>/dev/null || true' >&2 || true
    fi
    docker rm -f "$container" >/dev/null 2>&1 || true
  fi
  docker image rm "$image" >/dev/null 2>&1 || true
  rm -rf -- "$tmp"
  exit "$code"
}
trap cleanup EXIT

# Independent ephemeral credentials. Only authorized_keys enters the container.
ssh-keygen -q -t ed25519 -N '' -f "$tmp/id_ed25519"
cp "$tmp/id_ed25519.pub" "$tmp/authorized_keys"

# The Docker image supplies the .NET runtime; the CLI is built on the host and
# mounted read-only. This tests actual SSH/network transport, not NativeAOT.
dotnet publish src/CMakeWorkflow/CMakeWorkflow.csproj -c Release -r linux-x64 \
  --self-contained false -p:PublishAot=false -m:2 -nr:false -o "$tmp/publish"
test -x "$tmp/publish/CMakeWorkflow"
# Keep umask 077 for the private SSH key and temporary credentials, but the
# published CLI is mounted read-only and executed as the unprivileged cmwf user.
# It must be traversable/readable by that user; root's test -x alone is not enough.
chmod -R a+rX "$tmp/publish"
dotnet build tests/CMakeWorkflow.Host.Tests/CMakeWorkflow.Host.Tests.csproj -c Release -m:2 -nr:false

docker build --quiet -t "$image" -f tests/infrastructure/sshnet/Dockerfile \
  tests/infrastructure/sshnet >/dev/null
container="$(docker run -d --publish 127.0.0.1::22/tcp \
  --env CMAKEWORKFLOW_TOOL_STORE=/home/cmwf/.local/share/CMakeWorkflow \
  --mount "type=bind,src=$tmp/publish,dst=/opt/cmwf,readonly" \
  --mount "type=bind,src=$tmp/authorized_keys,dst=/run/cmwf-ssh-test/authorized_keys,readonly" \
  "$image")"

# Catch host-publish permissions immediately rather than waiting for an SSH
# readiness timeout. This checks the same Unix user used by the Host process.
if ! docker exec "$container" runuser -u cmwf -- test -x /opt/cmwf/CMakeWorkflow; then
  echo 'The published CLI is not executable by the container cmwf user' >&2
  exit 1
fi


binding="$(docker port "$container" 22/tcp | head -n 1)"
[[ "$binding" == 127.0.0.1:* ]] || { echo "Unsafe SSH publish binding: $binding" >&2; exit 1; }
port="${binding##*:}"
[[ "$port" =~ ^[0-9]+$ ]] || { echo "Invalid Docker SSH port: $binding" >&2; exit 1; }

# Confirm actual sshd/network readiness AND the independent persistent Unix
# socket. ssh-keyscan is ONLY a readiness probe, never a source of trust.
ready=0
for ((i=0; i<80; i++)); do
  if docker exec "$container" test -S /home/cmwf/private/host.sock >/dev/null 2>&1; then
    scan="$(ssh-keyscan -T 1 -p "$port" 127.0.0.1 2>/dev/null || true)"
    if [[ "$scan" == *ssh-ed25519* ]]; then ready=1; break; fi
  fi
  sleep 0.25
done
(( ready == 1 )) || { echo 'Docker SSH/Host readiness timed out' >&2; exit 1; }

# Pin obtained over local Docker control, not via an untrusted SSH handshake.
pin="$(docker exec "$container" ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub | awk 'NR==1 {print $2}')"
[[ "$pin" == SHA256:* ]] || { echo 'Cannot read trusted container host-key pin' >&2; exit 1; }

export CMWF_SSHNET_HOST=127.0.0.1
export CMWF_SSHNET_USER=cmwf
export CMWF_SSHNET_KEY="$tmp/id_ed25519"
export CMWF_SSHNET_PIN="$pin"
export CMWF_SSHNET_PORT="$port"
export CMWF_SSHNET_WORKSPACE=/home/cmwf/workspace
export CMWF_SSHNET_PUBLISH="$tmp/publish"
export CMWF_SSHNET_EXE=/opt/cmwf/CMakeWorkflow
export CMWF_SSHNET_ENDPOINT=/home/cmwf/private/host.sock

suite=tests/CMakeWorkflow.Host.Tests/bin/Release/net10.0/CMakeWorkflow.Host.Tests.dll
for scenario in handshake workflow persistent experiment-stage; do
  echo "=== Real sshd / SSH.NET: $scenario ==="
  timeout --signal=TERM --kill-after=5s 150s dotnet "$suite" \
    --sshnet-live-lifecycle-tests "$scenario"
done

echo '=== Real sshd / SSH.NET: Engineering Kit staged evidence ==='
dotnet build tests/CMakeWorkflow.Developer.AotSmoke/CMakeWorkflow.Developer.AotSmoke.csproj -c Release -m:2 -nr:false
timeout --signal=TERM --kill-after=5s 150s bash tests/infrastructure/engineering-kits/ssh-test.sh \
  "$tmp/publish/CMakeWorkflow" "$repo_root/tests/CMakeWorkflow.Developer.AotSmoke/bin/Release/net10.0/CMakeWorkflow.Developer.AotSmoke" \
  "$container" "$tmp"

echo '=== Real sshd / SSH.NET: F2 provisioning ==='
timeout --signal=TERM --kill-after=5s 150s dotnet "$suite" --sshnet-provision-live-tests

echo 'PASS real SSH.NET integration: host-key pin, authentication, private lifecycle, workflow cleanup, persistent reconnect'
echo 'PASS F2 real SSH.NET Host provisioning: approved SFTP install, SHA256 verification and idempotent activation'


echo '=== Real sshd / SSH.NET: pinned Git experiment and lost start response ==='
test_peer="$tmp/test-peer"
mkdir "$test_peer"
cp -a tests/CMakeWorkflow.Host.Tests/bin/Release/net10.0/. "$test_peer"
docker cp "$test_peer" "$container:/opt/cmwf-test-peer"
docker exec "$container" chmod -R a+rX /opt/cmwf-test-peer
echo '=== Real sshd / SSH.NET: file-based workflow, interrupted manifest transfer and lost start response ==='
timeout --signal=TERM --kill-after=5s 240s bash tests/infrastructure/scripting/ssh-test.sh \
  "$tmp/publish/CMakeWorkflow" "$tmp" "$container"

echo '=== Real sshd / SSH.NET: managed CMake formatting gate ==='
timeout --signal=TERM --kill-after=5s 120s bash tests/infrastructure/cmake-format/ssh-test.sh \
  "$tmp/publish/CMakeWorkflow" "$tmp" "$container"

docker exec -i "$container" sh -c 'cat > /opt/cmwf-experiment-bridge && chmod 0755 /opt/cmwf-experiment-bridge' <<'BRIDGE'
#!/bin/sh
marker=/home/cmwf/workspace/lost-experiment-operation
if test -f "$marker"; then
  exec /opt/cmwf/CMakeWorkflow "$@"
fi
exec dotnet /opt/cmwf-test-peer/CMakeWorkflow.Host.Tests.dll --ssh-drop-start-worker /home/cmwf/private/host.sock "$marker"
BRIDGE
CMAKEWORKFLOW_EXPERIMENT_STORE="$tmp/experiments" bash tests/infrastructure/sshnet/experiment.sh \
  "$tmp/publish/CMakeWorkflow" "$tmp/git-project" "$container"


if [[ ${CMWF_SSHNET_TEST_VCPKG:-0} == 1 ]]; then
  echo '=== Real sshd / SSH.NET: pinned Git experiment with vcpkg ==='
  approval=$(docker exec --user cmwf "$container" "$CMWF_SSHNET_EXE" tooling setup \
    --profile linux-clang --profile vcpkg --tool-policy ManagedOnly --dry-run --json 2>&1 \
    | awk '/^Plan SHA-256: / {print $3}')
  [[ -n "$approval" ]]
  docker exec --user cmwf "$container" "$CMWF_SSHNET_EXE" tooling setup \
    --profile linux-clang --profile vcpkg --tool-policy ManagedOnly --yes --plan-sha "$approval"
  docker exec --user cmwf "$container" "$CMWF_SSHNET_EXE" tooling lock --write
  bash tests/infrastructure/sshnet/toolchain-v2.sh "$tmp/publish/CMakeWorkflow" "$container"
  CMWF_SSHNET_VCPKG_EXE=/opt/cmwf-experiment-bridge \
  CMWF_SSHNET_VCPKG_LOST_REPLY="$CMWF_SSHNET_WORKSPACE/lost-experiment-operation" \
  CMAKEWORKFLOW_EXPERIMENT_STORE="$tmp/experiments" bash tests/infrastructure/sshnet/experiment-vcpkg.sh \
    "$tmp/publish/CMakeWorkflow" "$tmp/vcpkg-project" "$container"
  CMAKEWORKFLOW_EXPERIMENT_STORE="$tmp/experiments" bash tests/infrastructure/sshnet/experiment-vcpkg-upstream.sh \
    "$tmp/publish/CMakeWorkflow" "$tmp/vcpkg-upstream"
fi

if [[ ${CMWF_SSHNET_TEST_BINARY:-0} == 1 ]]; then
  echo '=== Real sshd / SSH.NET: native workflow and managed Git experiment recovery ==='
  dotnet publish src/CMakeWorkflow/CMakeWorkflow.csproj -c Release -r linux-x64 -warnaserror -m:2 \
    --artifacts-path "$tmp/native-build" -o "$tmp/native"
  dotnet publish src/CMakeWorkflow/CMakeWorkflow.csproj -c Release -r linux-x64 -warnaserror -m:2 \
    -p:PublishAot=false -p:RecoveryFaultInjection=true \
    --artifacts-path "$tmp/fault-build" -o "$tmp/fault"
  chmod -R a+rX "$tmp/native" "$tmp/fault"
  docker cp "$tmp/native" "$container:/opt/cmwf-native"
  docker cp "$tmp/fault" "$container:/opt/cmwf-fault"
  export CMWF_SSHNET_EXE=/opt/cmwf-native/CMakeWorkflow
  export CMWF_SSHNET_CONTROLLER_EXE="$tmp/native/CMakeWorkflow"
  export CMWF_SSHNET_FAULT_EXE=/opt/cmwf-fault/CMakeWorkflow
  export CMWF_SSHNET_FAULT_CONTROLLER="$tmp/fault/CMakeWorkflow"
  export CMWF_SSHNET_TOOL_STORE=/home/cmwf/.local/share/CMakeWorkflow
  dotnet build tests/CMakeWorkflow.Host.Tests -c Release -r linux-x64 -warnaserror -m:2 -nr:false
  suite=tests/CMakeWorkflow.Host.Tests/bin/Release/net10.0/linux-x64/CMakeWorkflow.Host.Tests.dll
  for scenario in binary-recovery binary-source-artifacts binary-experiment native-preparation; do
    timeout --signal=TERM --kill-after=5s 720s dotnet "$suite" --sshnet-live-lifecycle-tests "$scenario"
  done
  CMWF_SSHNET_NATIVE_CONTROLLER=1 timeout --signal=TERM --kill-after=5s 720s \
    dotnet "$suite" --sshnet-live-lifecycle-tests binary-experiment
  CMWF_SSHNET_NATIVE_CONTROLLER=1 CMWF_SSHNET_TRANSPORT_MATRIX=1 timeout --signal=TERM --kill-after=5s 720s \
    dotnet "$suite" --sshnet-live-lifecycle-tests binary-experiment
fi
