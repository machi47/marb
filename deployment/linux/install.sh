#!/usr/bin/env bash
set -Eeuo pipefail
export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
umask 077
unset DOCKER_HOST DOCKER_CONTEXT DOCKER_CONFIG COMPOSE_FILE COMPOSE_PROJECT_NAME COMPOSE_PROFILES COMPOSE_ENV_FILES
fail() { printf 'Marb installer: %s\n' "$*" >&2; exit 1; }
[[ $(id -u) == 0 ]] || fail 'Run with sudo from a reviewed release checkout.'
[[ $(uname -m) == x86_64 ]] || fail 'Only x86_64 is qualified by this installer.'
repo=$(cd -- "$(dirname -- "$0")/../.." && pwd -P)
data=/var/lib/marb-data; gpu=; storage=SSD; mountpoint=; filesystem_uuid=; prepare=0; prerequisites=0
while (($#)); do
  case "$1" in
    --data-root) (($# >= 2)) || fail 'Missing data root'; data=$2; shift 2;;
    --data-mount) (($# >= 2)) || fail 'Missing data mountpoint'; mountpoint=$2; shift 2;;
    --data-uuid) (($# >= 2)) || fail 'Missing data filesystem UUID'; filesystem_uuid=$2; shift 2;;
    --gpu-render) (($# >= 2)) || fail 'Missing render device'; gpu=$2; shift 2;;
    --photo-db-storage) (($# >= 2)) || fail 'Missing storage type'; storage=$2; shift 2;;
    --prepare-only) prepare=1; shift;;
    --install-prerequisites) prerequisites=1; shift;;
    *) fail "Unknown option: $1";;
  esac
done
# Conventional removable/external mount locations must not silently fall back
# to the root filesystem on initial setup. Other custom mountpoints should
# also use explicit UUID pins; see the deployment documentation.
case "$data" in /mnt/*|/media/*) [[ -n $mountpoint && -n $filesystem_uuid ]] || fail 'External data root requires --data-mount and --data-uuid.';; esac
[[ -z $mountpoint && -z $filesystem_uuid || -n $mountpoint && -n $filesystem_uuid ]] || fail 'Mountpoint and UUID must be supplied together.'
# OS metadata is supplied by the supported distribution, not the repository.
. /etc/os-release
case "$ID:$VERSION_ID" in debian:12|debian:13|ubuntu:22.04|ubuntu:24.04) ;; *) fail 'Supported: Debian 12/13, Ubuntu 22.04/24.04.';; esac
if (( !prepare )); then [[ -d /run/systemd/system ]] || fail 'systemd unavailable; use --prepare-only for a supervised WSL host.'; fi
exec 9>/run/marb-install.lock
flock -n 9 || fail 'Another installer is active.'
if ((prerequisites)); then
  timeout 600 apt-get update
  DEBIAN_FRONTEND=noninteractive timeout 1800 apt-get install -y --no-remove python3 rsync util-linux ca-certificates curl gnupg openssl
  if ! command -v docker >/dev/null; then
    for pkg in docker.io docker-ce docker-compose docker-compose-v2 podman-docker containerd runc; do
      if dpkg-query -W -f='${db:Status-Status}' "$pkg" 2>/dev/null | grep -qx installed; then fail "Existing runtime $pkg; configure Compose v2 manually, no replacement attempted."; fi
    done
    key=/etc/apt/keyrings/marb-docker.asc
    source=/etc/apt/sources.list.d/marb-docker.list
    [[ ! -e $key && ! -L $key && ! -e $source && ! -L $source ]] || fail 'Existing Marb apt source/key; review and recover manually.'
    install -d -m 0755 /etc/apt/keyrings
    tmp=$(mktemp /run/marb-docker-key.XXXXXX)
    trap 'rm -f -- "$tmp"' EXIT
    curl --proto '=https' --tlsv1.2 --fail --silent --show-error --max-time 60 "https://download.docker.com/linux/$ID/gpg" -o "$tmp"
    fingerprint=$(gpg --batch --show-keys --with-colons "$tmp" | awk -F: '$1=="fpr" {print $10; exit}')
    [[ $fingerprint == 9DC858229FC7DD38854AE2D88D81803C0EBFCD88 ]] || fail 'Docker signing key fingerprint mismatch.'
    install -m 0644 "$tmp" "$key"
    printf 'deb [arch=amd64 signed-by=%s] https://download.docker.com/linux/%s %s stable\n' "$key" "$ID" "$VERSION_CODENAME" > "$source"
    chmod 0644 "$source"
    timeout 600 apt-get update
    DEBIAN_FRONTEND=noninteractive timeout 1800 apt-get install -y --no-remove docker-ce docker-ce-cli containerd.io docker-compose-plugin
    rm -f -- "$tmp"; trap - EXIT
  fi
fi
for cmd in python3 rsync docker findmnt flock useradd getent install cmp timeout; do command -v "$cmd" >/dev/null || fail "Missing $cmd; use --install-prerequisites or provision dependencies."; done
version=$(timeout 15 docker --host unix:///var/run/docker.sock compose version --short)
python3 - "$version" <<'PY'
import re, sys
m = re.fullmatch(r'v?(\d+)\.(\d+)\.(\d+)(?:[-+].*)?', sys.argv[1])
if not m or tuple(map(int, m.groups())) < (2, 24, 0):
    sys.exit('Marb requires Compose >= 2.24.0')
PY
timeout 20 docker --host unix:///var/run/docker.sock info >/dev/null || fail 'Local Docker daemon unavailable; start or repair it explicitly.'
for account in marb-photo marb-ml marb-media; do
  if ! getent passwd "$account" >/dev/null; then
    useradd --system --user-group --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin "$account"
  fi
done
package=/opt/marb-host
files=(host.py gateway.py services/compose.json services/images.json services/init-role.sh services/init-core-role.sh)
sources=(src/host/Marb.Host.Linux/host.py src/host/Marb.Host.Linux/gateway.py deployment/services/compose.json deployment/services/images.json deployment/services/init-role.sh deployment/services/init-core-role.sh)
if [[ -e $package || -L $package ]]; then
  [[ -d $package && ! -L $package && -d $package/services && ! -L $package/services ]] || fail 'Unsafe installed package directory.'
  for i in "${!files[@]}"; do
    [[ -f $package/${files[i]} && ! -L $package/${files[i]} ]] && cmp -s -- "$repo/${sources[i]}" "$package/${files[i]}" || fail 'Installed host package differs. Do not overwrite an active release.'
  done
else
  stage=$(mktemp -d /opt/.marb-host.XXXXXX)
  trap 'rm -rf -- "$stage"' EXIT
  install -d -m 0755 "$stage/services"
  for i in "${!files[@]}"; do
    mode=0644; [[ ${files[i]} != host.py && ${files[i]} != gateway.py ]] || mode=0755
    [[ ${files[i]} != services/init-role.sh && ${files[i]} != services/init-core-role.sh ]] || mode=0755
    install -m "$mode" -- "$repo/${sources[i]}" "$stage/${files[i]}"
  done
  chmod 0755 "$stage"
  mv -T -- "$stage" "$package"
  trap - EXIT
fi
host=(python3 /opt/marb-host/host.py)
"${host[@]}" init --data-root "$data" --gpu-render "$gpu" --photo-db-storage "$storage" --data-mount "$mountpoint" --data-uuid "$filesystem_uuid"
"${host[@]}" fetch
for unit in marb-stack.service marb-health.service marb-health.timer marb-files-cron.service marb-files-cron.timer marb-gateway.service; do
  destination=/etc/systemd/system/$unit
  if [[ -e $destination || -L $destination ]]; then
    [[ -f $destination && ! -L $destination ]] && cmp -s -- "$repo/deployment/linux/$unit" "$destination" || fail "Existing unit $unit differs; no overwrite attempted."
  else
    install -m 0644 -- "$repo/deployment/linux/$unit" "$destination"
  fi
done
if [[ -d /run/systemd/system ]]; then systemctl daemon-reload; fi
if ((prepare)); then printf 'Prepared private service project and marb-stack.service; supervisor must start and check health.\n'; exit 0; fi
systemctl enable marb-stack.service
systemctl start marb-stack.service
"${host[@]}" health
printf 'Private engine deployment initialized. Gateway and adapter setup are separate integration gates.\n'
