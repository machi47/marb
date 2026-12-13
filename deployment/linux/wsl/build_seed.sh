#!/usr/bin/env bash
# Build a clean, portable rootfs tar using a reviewed upstream base + exact Docker pins.
set -Eeuo pipefail
export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
umask 077
fail() { echo "Marb WSL seed: $*" >&2; exit 1; }
[[ $# == 6 ]] || fail 'Usage: build_seed.sh <ubuntu-digest-ref> <engine-version> <cli-version> <containerd-version> <compose-version> <new-output-dir>'
base=$1; engine=$2; cli=$3; containerd=$4; compose=$5; out=$6
[[ $base =~ ^docker\.io/library/ubuntu@sha256:[0-9a-f]{64}$ ]] || fail 'Explicit approved Ubuntu digest required.'
for version in "$engine" "$cli" "$containerd" "$compose"; do
  [[ $version =~ ^[0-9][A-Za-z0-9.+:~_-]{0,127}$ ]] || fail 'Exact Debian package versions required.'
done
[[ $(uname -m) == x86_64 ]] || fail 'An x86_64 Linux Docker build host is required.'
here=$(cd -- "$(dirname -- "$0")" && pwd -P)
repo=$(cd -- "$here/../../.." && pwd -P)
mkdir -- "$out" || fail 'Output directory must not exist.'
out=$(cd -- "$out" && pwd -P)
work=$(mktemp -d)
name=marb-wsl-seed-$(python3 -c 'import secrets; print(secrets.token_hex(12))')
# Explicit local Docker socket, no inherited credential config or build context.
export DOCKER_CONFIG="$work/docker-config" DOCKER_BUILDKIT=1
mkdir -m 0700 "$DOCKER_CONFIG"
unset DOCKER_HOST DOCKER_CONTEXT COMPOSE_FILE COMPOSE_PROJECT_NAME
D=(docker --host unix:///var/run/docker.sock)
cleanup() {
  owner=$(timeout 20 "${D[@]}" inspect --format '{{index .Config.Labels "io.marb.seed-build"}}' "$name" 2>/dev/null || true)
  if [[ $owner == "$name" ]]; then timeout 30 "${D[@]}" rm -v "$name" >/dev/null || true; fi
  rm -rf -- "$work"
}
trap cleanup EXIT
ctx=$work/context
mkdir -p "$ctx/package/services" "$ctx/units/marb-stack.service.d"
install -m 0644 "$here/Dockerfile" "$here/wsl.conf" "$ctx/"
install -m 0755 "$repo/src/host/Marb.Host.Linux/host.py" "$repo/src/host/Marb.Host.Linux/wsl_prepare.py" "$ctx/package/"
install -m 0644 "$repo/deployment/services/compose.json" "$repo/deployment/services/images.json" "$ctx/package/services/"
install -m 0755 "$repo/deployment/services/init-role.sh" "$repo/deployment/services/init-core-role.sh" "$ctx/package/services/"
install -m 0600 "$here/wsl-seed.json" "$ctx/package/wsl-seed.json"
for unit in marb-stack.service marb-health.service marb-health.timer marb-files-cron.service marb-files-cron.timer; do
  install -m 0644 "$repo/deployment/linux/$unit" "$ctx/units/$unit"
done
install -m 0644 "$here/marb-wsl-prepare.service" "$ctx/units/"
install -m 0644 "$here/seed.conf" "$ctx/units/marb-stack.service.d/seed.conf"
timeout 7200 "${D[@]}" build --platform linux/amd64 --pull --iidfile "$work/image-id" \
  --build-arg "BASE_IMAGE=$base" --build-arg "ENGINE_VERSION=$engine" --build-arg "CLI_VERSION=$cli" \
  --build-arg "CONTAINERD_VERSION=$containerd" --build-arg "COMPOSE_VERSION=$compose" "$ctx"
image=$(cat "$work/image-id")
[[ $image =~ ^sha256:[0-9a-f]{64}$ ]] || fail 'Invalid build image ID.'
timeout 60 "${D[@]}" create --network none --name "$name" --label "io.marb.seed-build=$name" "$image" /bin/true >/dev/null
timeout 1800 "${D[@]}" export --output "$out/rootfs.tar" "$name"
python3 "$here/validate_seed.py" "$out/rootfs.tar" "$ctx" "$base" "$engine" "$cli" "$containerd" "$compose" "$image" > "$out/manifest.json.tmp"
mv -T -- "$out/manifest.json.tmp" "$out/manifest.json"
echo 'WSL rootfs candidate exported and statically validated; actual WSL2 import/boot remains a separate gate.'
