#!/usr/bin/env bash
set -Eeuo pipefail
export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
[[ $(id -u) == 0 ]] || { echo 'Run as root.' >&2; exit 1; }
exec 9>/run/marb-install.lock
flock -n 9 || { echo 'Installer active.' >&2; exit 1; }
# Stop only the unit installed by Marb; refuse unrelated replacements.
repo=$(cd -- "$(dirname -- "$0")/../.." && pwd -P)
if [[ -d /run/systemd/system ]]; then
  for unit in marb-stack.service marb-health.service marb-health.timer marb-files-cron.service marb-files-cron.timer marb-gateway.service; do
    p=/etc/systemd/system/$unit
    if [[ -e $p || -L $p ]]; then
      [[ -f $p && ! -L $p ]] && cmp -s -- "$repo/deployment/linux/$unit" "$p" || { echo "Unrecognized unit $unit; aborting." >&2; exit 1; }
    fi
  done
  if [[ -f /etc/systemd/system/marb-gateway.service ]]; then systemctl disable --now marb-gateway.service; fi
  if [[ -f /opt/marb-host/gateway.py ]]; then python3 /opt/marb-host/gateway.py stop; fi
  if [[ -f /etc/systemd/system/marb-stack.service ]]; then systemctl disable --now marb-stack.service; fi
fi
python3 /opt/marb-host/host.py remove
printf 'Marb containers removed; data, credentials, image cache, host package, disabled units and accounts retained.\n'
