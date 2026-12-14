#!/usr/bin/env bash
# Synthetic qualification only. Never use a production repository or credentials.
set -euo pipefail
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd -P)
if [[ $(uname -s) != Linux || $(uname -m) != x86_64 ]]; then
  echo 'Qualification requires Linux amd64; actual two-disk and Windows tests are separate.' >&2
  exit 1
fi
if [[ $# != 1 ]]; then
  echo 'Usage: bash tests/backup/qualify.sh /absolute/verified/restic | --download-pinned' >&2
  exit 2
fi
tmp=$(mktemp -d)
trap 'rm -rf -- "$tmp"' EXIT
if [[ $1 == --download-pinned ]]; then
  archive="$tmp/restic.bz2"
  curl --fail --silent --show-error --location --proto '=https' --proto-redir '=https' --max-time 120 --max-filesize 50000000 \
    'https://github.com/restic/restic/releases/download/v0.18.1/restic_0.18.1_linux_amd64.bz2' --output "$archive"
  printf '%s  %s\n' '680838f19d67151adba227e1570cdd8af12c19cf1735783ed1ba928bc41f363d' "$archive" | sha256sum --check --strict
  bzip2 -dc -- "$archive" > "$tmp/restic"
  chmod 0700 "$tmp/restic"
  restic="$tmp/restic"
else
  [[ $1 = /* && -f $1 && -x $1 ]] || { echo 'Absolute executable path required.' >&2; exit 2; }
  restic=$(realpath -- "$1")
fi
cd "$root/src/host/Marb.Backup"
export MARB_TEST_RESTIC="$restic"
go test -count=1 -race -v ./...
go vet ./...
go build -trimpath -o "$tmp/marb-backup" .
