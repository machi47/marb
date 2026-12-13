#!/usr/bin/env python3
"""Initialize a fresh, explicitly marked WSL2 seed; never clone a host identity."""
import json
import os
from pathlib import Path
import sys

import host as h

SEED = {'format': 1, 'platform': 'wsl2-amd64', 'data': '/var/lib/marb-data'}


def root_volume(command=h.run):
    release = Path('/proc/sys/kernel/osrelease').read_text().lower()
    h.require('microsoft' in release and 'wsl2' in release, 'WSL2 kernel required')
    rows = json.loads(command(['findmnt', '--json', '--target', '/', '--output', 'TARGET,UUID,FSTYPE'],
                              capture=True, label='Verify WSL root filesystem')).get('filesystems', [])
    h.require(len(rows) == 1 and rows[0].get('target') == '/' and rows[0].get('fstype') == 'ext4',
              'WSL seed requires its native ext4 VHD')
    return h.volume_pin('/', rows[0].get('uuid') or '')


def prepare(state, assets, seed, *, volume_probe=root_volume):
    h.require(h.read_private(seed) == SEED, 'Unrecognized WSL seed marker')
    state = h.directory(state, private=True, create=True)
    assets = h.directory(assets)
    with h.exclusive(state):
        runtime = h.Host(state, assets)
        journal = state / 'wsl-seed.json'
        if journal.exists() or journal.is_symlink():
            record = h.read_private(journal)
        else:
            h.require(runtime.config is None and not runtime.secret_file.exists() and
                      set(p.name for p in state.iterdir()) == {'host.lock'},
                      'Existing installation lacks WSL seed ownership journal')
            record = {'format': 1, 'phase': 'pending'}
            h.save(journal, record)
        if record.get('phase') == 'complete':
            h.require(set(record) == {'format', 'phase', 'id'} and record['format'] == 1,
                      'Invalid WSL seed journal')
            runtime.validate()
            h.require(runtime.config['id'] == record['id'], 'WSL seed identity mismatch')
            h.validate_lock(runtime.config['images'])
            return False
        h.require(record == {'format': 1, 'phase': 'pending'}, 'Invalid WSL seed journal')
        pin = volume_probe()
        h.require(pin is not None, 'WSL root volume identity unavailable')
        runtime.initialize(SEED['data'], '', 'SSD', pin)
        runtime.fetch()
        h.validate_lock(runtime.config['images'])
        h.save(journal, {'format': 1, 'phase': 'complete', 'id': runtime.config['id']})
        return True


def main():
    try:
        h.require(os.geteuid() == 0, 'Root required')
        os.umask(0o077)
        package = h.directory(Path(__file__).absolute().parent)
        if prepare('/etc/marb-linux', package/'services', package/'wsl-seed.json'):
            print('WSL seed initialized; immutable engine images ready')
        else:
            print('WSL seed already initialized; no image refresh')
        return 0
    except (h.HostError, OSError, ValueError, TypeError, KeyError) as exc:
        print('Marb WSL preparation: '+(str(exc) if isinstance(exc,h.HostError) else type(exc).__name__), file=sys.stderr)
        return 1


if __name__ == '__main__':
    sys.exit(main())
