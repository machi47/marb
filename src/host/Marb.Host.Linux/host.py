#!/usr/bin/env python3
"""Privileged, local-only Marb lifecycle CLI. No network-facing control surface."""
import argparse
import fcntl
import hashlib
import json
import os
from pathlib import Path
import pwd
import re
import secrets
import stat
import subprocess
import sys
import tempfile
import time
from contextlib import contextmanager

KEYS = frozenset(('PHOTO', 'ML', 'PHOTO_DB', 'CACHE', 'PG', 'CORE_PG', 'FILES', 'MEDIA'))
SECRET_KEYS = ('CORE_ADMIN', 'CORE_PASSWORD', 'CORE_MIGRATOR_PASSWORD', 'PHOTO_PASSWORD', 'PHOTO_CACHE_PASSWORD',
               'FILES_ADMIN', 'FILES_PASSWORD', 'FILES_ADMIN_PASSWORD', 'FILES_CACHE_PASSWORD')
ACCOUNTS = {'PHOTO': 'marb-photo', 'ML': 'marb-ml', 'MEDIA': 'marb-media'}
DIRS = {'core/postgres': None, 'photos/postgres': None, 'photos/cache': None,
        'photos/library': 'PHOTO', 'photos/models': 'ML', 'files/postgres': None,
        'files/cache': None, 'files/html': None, 'media/config': 'MEDIA',
        'media/cache': 'MEDIA', 'media/library': 'MEDIA'}
DIGEST = re.compile(r'sha256:[0-9a-f]{64}\Z')
TAG = re.compile(r'[a-z0-9][a-z0-9./_-]+:[A-Za-z0-9][A-Za-z0-9._-]*\Z')
INSTALL_ID = re.compile(r'[0-9a-f]{32}\Z')
GPU = re.compile(r'/dev/dri/renderD[0-9]+\Z')
FILESYSTEMS = frozenset(('ext4', 'xfs', 'btrfs', 'zfs', 'f2fs'))
PINNABLE_FILESYSTEMS = FILESYSTEMS - {'zfs'}
FS_UUID = re.compile(r'[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\Z')
ENV = {'PATH': '/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin',
       'HOME': '/root', 'LANG': 'C.UTF-8', 'LC_ALL': 'C.UTF-8'}
DOCKER = ['docker', '--host', 'unix:///var/run/docker.sock']

class HostError(Exception):
    pass


def require(condition, message):
    if not condition:
        raise HostError(message)


def run(args, *, timeout=60, capture=False, label=None):
    """No inherited Docker context or shell; never echo arguments/output on failure."""
    try:
        result = subprocess.run(args, env=ENV, stdin=subprocess.DEVNULL,
                                stdout=subprocess.PIPE if capture else subprocess.DEVNULL,
                                stderr=subprocess.DEVNULL, text=True, timeout=timeout, check=True)
        return result.stdout if capture else ''
    except (OSError, subprocess.SubprocessError) as exc:
        raise HostError(f'{label or args[0]} failed ({type(exc).__name__}); inspect local service logs') from None


def absolute(path):
    p = Path(path)
    require(p.is_absolute() and p != Path('/') and str(p) == str(path), 'Use a canonical absolute path')
    require(re.fullmatch(r'/[A-Za-z0-9_./-]+', str(p)) and '..' not in p.parts, 'Unsafe path characters')
    return p


def directory(path, *, private=False, create=False):
    """Reject symlinks, non-root-owned/writable ancestors; no recursive ownership changes."""
    p = absolute(path)
    for part in [*reversed(p.parents), p]:
        if part == p and create and not part.exists() and not part.is_symlink():
            part.mkdir(mode=0o700)
        s = part.lstat()
        require(stat.S_ISDIR(s.st_mode) and s.st_uid == 0 and not s.st_mode & 0o022,
                'Unsafe directory owner, permissions, or symlink')
        if private and part == p:
            require(not s.st_mode & 0o077, 'Private directory must be mode 0700 or stricter')
    return p


def read_private(path):
    s = path.lstat()
    require(stat.S_ISREG(s.st_mode) and s.st_uid == 0 and not s.st_mode & 0o077 and s.st_nlink == 1,
            'Unsafe private state file')
    return json.loads(path.read_text(encoding='utf-8'))


def atomic_write(path, content):
    fd, name = tempfile.mkstemp(prefix='.marb-', dir=path.parent)
    try:
        with os.fdopen(fd, 'w', encoding='utf-8') as out:
            os.fchmod(out.fileno(), 0o600)
            out.write(content)
            out.flush()
            os.fsync(out.fileno())
        os.replace(name, path)
        dfd = os.open(path.parent, os.O_DIRECTORY)
        try:
            os.fsync(dfd)
        finally:
            os.close(dfd)
    finally:
        if os.path.exists(name):
            os.unlink(name)


def save(path, value):
    atomic_write(path, json.dumps(value, indent=2, sort_keys=True) + '\n')


@contextmanager
def exclusive(root):
    fd = os.open(root / 'host.lock', os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600)
    try:
        s = os.fstat(fd)
        require(stat.S_ISREG(s.st_mode) and s.st_uid == 0 and not s.st_mode & 0o077, 'Unsafe host lock')
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise HostError('Another Marb lifecycle operation is active') from None
        yield
    finally:
        os.close(fd)


def users():
    result = {}
    for key, name in ACCOUNTS.items():
        u = pwd.getpwnam(name)
        require(100 <= u.pw_uid < 1000 and 100 <= u.pw_gid < 1000 and u.pw_shell.endswith('/nologin'), 'Unsafe service account')
        result[key] = [u.pw_uid, u.pw_gid]
    require(len({x[0] for x in result.values()}) == len(result) and len({x[1] for x in result.values()}) == len(result), 'Service identities must be distinct')
    return result


def data_marker(root, ident):
    return read_private(root / '.marb-installation') == {'id': ident}


def disjoint(a, b):
    return a != b and a not in b.parents and b not in a.parents


def volume_pin(mountpoint='', filesystem_uuid=''):
    """Explicit block filesystem identity; no discovery-based auto-adoption."""
    require(bool(mountpoint) == bool(filesystem_uuid), 'Mountpoint and filesystem UUID must be supplied together')
    if not mountpoint:
        return None
    mount = '/' if mountpoint == '/' else str(absolute(mountpoint))
    uid = filesystem_uuid.lower()
    require(FS_UUID.fullmatch(uid) and uid != '00000000-0000-0000-0000-000000000000', 'Invalid filesystem UUID')
    return {'mountpoint': mount, 'uuid': uid}


def nested_mounts(root):
    for line in Path('/proc/self/mountinfo').read_text().splitlines():
        mount = Path(re.sub(r'\\([0-7]{3})', lambda m: chr(int(m.group(1), 8)), line.split()[4]))
        if root in mount.parents:
            return True
    return False


def verify_volume(path, pin, command=run):
    """Verify the selected mounted filesystem BEFORE creating a data root.

    An explicit pin never falls back to the system drive, a nested mount or
    an alternative disk with a different UUID. The marker is a separate check.
    """
    if pin is None:
        return
    require(isinstance(pin, dict) and set(pin) == {'mountpoint', 'uuid'} and
            volume_pin(pin['mountpoint'], pin['uuid']) == pin, 'Invalid stored volume pin')
    p = absolute(path)
    mount = Path(pin['mountpoint'])
    require(mount in p.parents, 'Data root must be a strict child of the selected mountpoint')
    if mount != Path('/'):
        directory(mount)
    directory(p.parent)
    require(not p.is_symlink(), 'Data root may not be a symlink')
    existing = p if p.exists() else p.parent
    raw = command(['findmnt', '--json', '--target', str(existing), '--output', 'TARGET,UUID,FSTYPE'],
                  capture=True, label='Verify selected data filesystem')
    rows = json.loads(raw).get('filesystems', [])
    require(isinstance(rows, list) and len(rows) == 1 and isinstance(rows[0], dict), 'Ambiguous data filesystem')
    row = rows[0]
    require(row.get('target') == str(mount) and isinstance(row.get('uuid'), str) and
            row['uuid'].lower() == pin['uuid'] and row.get('fstype') in PINNABLE_FILESYSTEMS,
            'Selected data filesystem is absent, changed, nested or unsupported')
    require(not nested_mounts(p), 'Pinned data root contains a nested mount; explicit migration required')


def verify_data(config):
    verify_volume(config['data'], config.get('volume'))
    root = directory(config['data'], private=True)
    require(data_marker(root, config['id']), 'Data mount missing or belongs to another installation')
    for rel, account in DIRS.items():
        p = root / rel
        directory(p.parent, private=True)
        st = p.lstat()
        require(stat.S_ISDIR(st.st_mode), 'Service data directory missing or symlinked')
        if account:
            require([st.st_uid, st.st_gid] == config['users'][account], 'Service directory identity changed')
    return root


def initialize_data(config):
    verify_volume(config['data'], config.get('volume'))
    root = directory(config['data'], private=True, create=True)
    marker = root / '.marb-installation'
    if not marker.exists():
        require(not any(root.iterdir()), 'Refusing to adopt a nonempty data directory')
        save(marker, {'id': config['id']})
    require(data_marker(root, config['id']), 'Different installation owns data root')
    for rel, account in DIRS.items():
        p = root / rel
        directory(p.parent, private=True, create=True)
        if not p.exists() and not p.is_symlink():
            p.mkdir(mode=0o700)
            if account:
                os.chown(p, *config['users'][account])
        st = p.lstat()
        require(stat.S_ISDIR(st.st_mode), 'Service data directory is not a directory')
        if account and [st.st_uid, st.st_gid] != config['users'][account]:
            require(st.st_uid == 0 and not any(p.iterdir()), 'Refusing to re-own populated data')
            os.chown(p, *config['users'][account])
    verify_data(config)


def validate_catalog(catalog):
    require(catalog.get('schema') == 1 and catalog.get('platform') == 'linux/amd64', 'Unsupported image catalog')
    images = catalog.get('images', {})
    require(set(images) == KEYS, 'Image catalog must contain the exact engine set')
    for item in images.values():
        tag = item['tag']
        require(TAG.fullmatch(tag) and tag.rsplit(':', 1)[1] not in ('latest', 'stable', 'release'), 'Unversioned/invalid image tag')
        require(not item.get('digest') or DIGEST.fullmatch(item['digest']), 'Invalid image digest')
        if not item.get('digest'):
            require(re.fullmatch(r'v?[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9._-]+)?', tag.rsplit(':',1)[1]), 'Unresolved tag must be an exact patch version')
        require(all(isinstance(item.get(k), str) and item[k] for k in ('source','license','migration')), 'Missing provenance')
    return images


def pinned_ref(tag, digest):
    require(TAG.fullmatch(tag) and DIGEST.fullmatch(digest), 'Invalid pinned image')
    return tag.rsplit(':', 1)[0] + '@' + digest


def validate_lock(lock):
    require(set(lock) == KEYS, 'Image lock missing entries')
    for item in lock.values():
        require(item['ref'] == pinned_ref(item['tag'], item['digest']), 'Image lock contains nonmatching reference')
    return lock


def resolve(catalog, command=run):
    result = {}
    for key, item in sorted(validate_catalog(catalog).items()):
        tag = item['tag']
        digest = item.get('digest')
        ref = pinned_ref(tag, digest) if digest else tag
        print(f'Resolving {key}', flush=True)
        output = command([*DOCKER, 'pull', '--platform', 'linux/amd64', ref], timeout=1800, capture=True, label=f'Image pull {key}')
        if not digest:
            found = re.findall(r'^Digest: (sha256:[0-9a-f]{64})\s*$', output, re.MULTILINE)
            require(len(set(found)) == 1, 'Registry did not report an unambiguous digest')
            digest = found[0]
        ref = pinned_ref(tag, digest)
        platform = command([*DOCKER, 'image', 'inspect', '--format', '{{.Os}}/{{.Architecture}}', ref], capture=True, label=f'Image inspect {key}').strip()
        require(platform == 'linux/amd64', 'Image platform mismatch')
        result[key] = {**item, 'digest': digest, 'ref': ref}
    return validate_lock(result)


def check_upgrade(old, catalog):
    candidate = validate_catalog(catalog)
    for key, item in candidate.items():
        before, after = old[key]['tag'], item['tag']
        repo, tag = before.rsplit(':', 1)
        new_repo, new_tag = after.rsplit(':', 1)
        require(repo == new_repo, 'Changing image repository is not an in-place upgrade')
        if key == 'PHOTO_DB':
            require(tag == new_tag, 'DB extension/major change requires a dedicated migration')
        else:
            require(tag.lstrip('v').split('.')[0] == new_tag.lstrip('v').split('.')[0], 'Major upgrade requires a dedicated migration')
    require(candidate['PHOTO']['tag'].split(':')[-1] == candidate['ML']['tag'].split(':')[-1], 'Photo and ML versions must match')


def ps_rows(output):
    if not output.strip():
        return []
    if output.lstrip().startswith('['):
        rows = json.loads(output)
    else:
        rows = [json.loads(line) for line in output.splitlines() if line.strip()]
    require(isinstance(rows, list) and all(isinstance(row, dict) for row in rows), 'Invalid Compose status')
    return rows


def health_report(rows, expected):
    by_service = {}
    for row in rows:
        name = row.get('Service')
        require(name not in by_service, 'Unexpected duplicate service instance')
        by_service[name] = row
    statuses = {name: {'state': by_service.get(name, {}).get('State', 'missing'),
                       'health': by_service.get(name, {}).get('Health', '')} for name in sorted(expected)}
    return {'ready': all(x['state'] == 'running' and x['health'] == 'healthy' for x in statuses.values()), 'services': statuses}


# Restarting an unhealthy database/cache may amplify corruption or a migration
# failure. Only stopped engines and persistently unhealthy application processes
# are eligible. A running dependency must be healthy before its consumer starts.
RESTART_UNHEALTHY = frozenset(('immich-machine-learning', 'immich-server', 'nextcloud', 'jellyfin'))
RECOVERY_LIMIT = 3
RECOVERY_STABLE = 300
RECOVERY_UNHEALTHY = 120


def recovery_plan(report, services, prior, now):
    """Return a new bounded journal and at most one allowlisted action.

    Pure decision logic: persist the journal before executing the action. Do not
    reset attempts on a brief healthy sample or on a backward wall-clock jump.
    """
    require(type(now) is int and now >= 0, 'Invalid recovery clock')
    require(set(report['services']) == set(services), 'Unexpected recovery service inventory')
    require(set(prior).issubset(services), 'Unexpected recovery journal service')
    result = {}
    eligible = []
    for name, spec in services.items():
        status = report['services'][name]
        previous = prior.get(name, {'attempts': 0, 'next': 0, 'healthy_since': None, 'bad_since': None})
        require(set(previous) == {'attempts', 'next', 'healthy_since', 'bad_since'}, 'Invalid recovery record')
        require(type(previous['attempts']) is int and 0 <= previous['attempts'] <= RECOVERY_LIMIT and
                type(previous['next']) is int and previous['next'] >= 0 and
                all(v is None or (type(v) is int and 0 <= v <= now) for v in
                    (previous['healthy_since'], previous['bad_since'])), 'Recovery clock or record invalid; explicit restart required')
        row = dict(previous)
        healthy = status['state'] == 'running' and status['health'] == 'healthy'
        if healthy:
            row['bad_since'] = None
            if row['healthy_since'] is None:
                row['healthy_since'] = now
            if now - row['healthy_since'] >= RECOVERY_STABLE:
                row['attempts'], row['next'] = 0, 0
        else:
            row['healthy_since'] = None
            if status['state'] == 'running' and status['health'] == 'unhealthy':
                if row['bad_since'] is None:
                    row['bad_since'] = now
            else:
                row['bad_since'] = None
            deps = spec.get('depends_on', {})
            dependencies_ready = all(d in report['services'] and
                                     report['services'][d] == {'state': 'running', 'health': 'healthy'}
                                     for d in deps)
            action = None
            if status['state'] in ('missing', 'exited', 'created'):
                action = 'start'
            elif (name in RESTART_UNHEALTHY and status['state'] == 'running' and
                  status['health'] == 'unhealthy' and now - row['bad_since'] >= RECOVERY_UNHEALTHY):
                action = 'restart'
            if action and dependencies_ready and row['attempts'] < RECOVERY_LIMIT and now >= row['next']:
                eligible.append((len(deps), name, action))
        result[name] = row
    action = None
    if eligible:
        _, name, action_name = min(eligible)
        row = result[name]
        row['attempts'] += 1
        row['next'] = now + 60 * 2 ** (row['attempts'] - 1)
        action = (name, action_name)
    return result, action


class Host:
    def __init__(self, state, assets):
        self.root = state
        self.assets = assets
        self.state_file = state / 'state.json'
        self.secret_file = state / 'secrets.json'
        self.config = read_private(self.state_file) if self.state_file.exists() else None
        for name in ('images.json', 'compose.json', 'init-role.sh', 'init-core-role.sh'):
            st = (assets / name).lstat()
            require(stat.S_ISREG(st.st_mode) and st.st_uid == 0 and not st.st_mode & 0o022, 'Unsafe deployment asset')
        self.catalog = json.loads((assets / 'images.json').read_text())
        validate_catalog(self.catalog)
        self.services = json.loads((assets / 'compose.json').read_text())['services']

    def store(self):
        save(self.state_file, self.config)

    def initialize(self, data, gpu, storage, volume=None):
        data = absolute(data)
        verify_volume(data, volume)
        require(disjoint(data, self.root) and disjoint(data, self.assets), 'Data, configuration and deployment roots must be separate')
        require(not gpu or GPU.fullmatch(gpu), 'Only an explicit renderD device is supported')
        identities = users()
        if self.config is None:
            require(not self.secret_file.exists(), 'Orphan secrets: explicit recovery required')
            root = directory(data, private=True, create=True)
            require(not any(root.iterdir()), 'Refusing to adopt a nonempty data directory')
            # Persist pending configuration first; a failed initial create can resume.
            self.config = {'schema': 1, 'id': secrets.token_hex(16), 'data': str(data), 'users': identities,
                           'gpu': gpu, 'photo_db_storage': storage, 'volume': volume, 'initialized': False, 'images': {}, 'previous': None, 'history': []}
            self.store()
        c = self.config
        require(c['data'] == str(data) and c['users'] == identities and c['gpu'] == gpu and c['photo_db_storage'] == storage and c.get('volume') == volume,
                'Existing configuration differs; do not change through reinstall')
        if c['initialized']:
            verify_data(c)
            read_private(self.secret_file)
            return
        if not self.secret_file.exists():
            save(self.secret_file, {key: secrets.token_hex(32) for key in SECRET_KEYS})
        initialize_data(c)
        c['initialized'] = True
        self.store()

    def validate(self, check_data=True):
        c = self.config
        require(c and c.get('schema') == 1 and c.get('initialized') and INSTALL_ID.fullmatch(c['id']), 'Marb host is not initialized')
        if check_data:
            require(c['users'] == users(), 'Service account IDs changed; explicit recovery required')
            verify_data(c)
        secret = read_private(self.secret_file)
        require(set(secret) == set(SECRET_KEYS) and all(re.fullmatch(r'[0-9a-f]{64}', x) for x in secret.values()), 'Invalid installation secrets')
        return secret

    @property
    def project(self):
        return 'marb-' + self.config['id']

    def docker(self, *args, **kwargs):
        return run([*DOCKER, *args], **kwargs)

    def owned(self):
        # Refuse to act on unexpected project objects. Never use global prune.
        project_label = 'label=com.docker.compose.project=' + self.project
        for kind, listing in [('container', ['ps', '-aq']), ('network', ['network', 'ls', '-q'])]:
            for item in self.docker(*listing, '--filter', project_label, capture=True).splitlines():
                fmt = '{{index .Config.Labels "io.marb.installation"}}' if kind == 'container' else '{{index .Labels "io.marb.installation"}}'
                owner = self.docker(kind, 'inspect', '--format', fmt, item, capture=True).strip()
                require(owner == self.config['id'], 'Unexpected project object; refusing lifecycle operation')

    def gateway_quiescent(self):
        # Canonical gateway and local operator are separately managed, but may
        # hold database/payload mounts. Refuse even stale stopped containers.
        require(not self.docker('ps', '-aq', '--filter', 'label=io.marb.gateway=' + self.config['id'], capture=True).strip(),
                'Stop/remove canonical gateway and maintenance containers first')

    def stopped(self):
        self.gateway_quiescent()
        self.owned()
        require(not self.docker('ps', '-q', '--filter', 'label=com.docker.compose.project=' + self.project, capture=True).strip(),
                'Stop all project containers before this operation')

    def compose(self, *args, check_data=True, **kwargs):
        env = self.validate(check_data=check_data)
        c = self.config
        validate_lock(c['images'])
        env.update({'DATA': c['data'], 'ASSETS': str(self.assets), 'INSTALLATION': c['id'], 'PHOTO_DB_STORAGE': c['photo_db_storage']})
        for key, (uid, gid) in c['users'].items():
            env[key + '_UID'], env[key + '_GID'] = str(uid), str(gid)
        env.update({'IMAGE_' + key: item['ref'] for key, item in c['images'].items()})
        env_path = self.root / 'compose.env'
        atomic_write(env_path, ''.join(f'MARB_{k}={v}\n' for k, v in sorted(env.items())))
        flags = ['compose', '--project-name', self.project, '--project-directory', str(self.assets), '--env-file', str(env_path), '-f', str(self.assets / 'compose.json')]
        if c['gpu']:
            p = Path(c['gpu'])
            if p.exists() and stat.S_ISCHR(p.lstat().st_mode) and not p.is_symlink():
                override = self.root / 'gpu.json'
                save(override, {'services': {'jellyfin': {'devices': [str(p) + ':' + str(p) + ':rw'], 'group_add': [str(p.stat().st_gid)]}}})
                flags += ['-f', str(override)]
            else:
                print('Requested render device missing; CPU-only mode', file=sys.stderr)
        self.owned()
        return self.docker(*flags, *args, **kwargs)

    def fetch(self):
        self.validate()
        if not self.config['images']:
            self.config['images'] = resolve(self.catalog)
            self.config['catalog_sha256'] = hashlib.sha256((self.assets / 'images.json').read_bytes()).hexdigest()
            self.store()
        else:
            for key, item in validate_lock(self.config['images']).items():
                try:
                    platform = self.docker('image', 'inspect', '--format', '{{.Os}}/{{.Architecture}}', item['ref'], capture=True).strip()
                except HostError:
                    self.docker('pull', '--platform', 'linux/amd64', item['ref'], timeout=1800, label=f'Pinned image pull {key}')
                    platform = self.docker('image', 'inspect', '--format', '{{.Os}}/{{.Architecture}}', item['ref'], capture=True).strip()
                require(platform == 'linux/amd64', 'Pinned image platform mismatch')

    def intent(self, active):
        save(self.root / 'run-intent.json', {'id': self.config['id'], 'active': active})

    def start(self):
        # A failed or partial start must not authorize automatic reconciliation.
        self.intent(False)
        root = verify_data(self.config)
        fs = run(['findmnt', '-n', '-o', 'FSTYPE', '-T', str(root)], capture=True).strip()
        require(fs in FILESYSTEMS, 'Service data requires a supported local filesystem')
        self.compose('config', '--quiet', label='Compose validation')
        self.compose('up', '-d', '--wait', '--wait-timeout', '600', '--no-build', '--pull', 'never', timeout=720, label='Compose start')
        require(self.health()['ready'], 'One or more engine health checks failed')
        save(self.root / 'recovery.json', {})
        self.intent(True)

    def health(self):
        return health_report(ps_rows(self.compose('ps', '--all', '--format', 'json', capture=True)), self.services)

    def reconcile(self, clock=time.time):
        """Only invoked by the active stack timer or a local administrator."""
        self.validate()
        path = self.root / 'run-intent.json'
        # Old or never-started installations need an explicit successful start.
        require(path.exists() and read_private(path) == {'id': self.config['id'], 'active': True},
                'Recovery disabled: explicitly start the stack')
        report = self.health()
        journal = self.root / 'recovery.json'
        prior = read_private(journal) if journal.exists() else {}
        updated, action = recovery_plan(report, self.services, prior, int(clock()))
        save(journal, updated)
        if action:
            name, kind = action
            print(f'Recovery attempt {updated[name]["attempts"]}/{RECOVERY_LIMIT} for {name}: {kind}', file=sys.stderr)
            if kind == 'start':
                self.compose('up', '-d', '--no-deps', '--no-build', '--pull', 'never', name,
                             timeout=80, label='Bounded engine recovery')
            else:
                self.compose('restart', '--no-deps', '--timeout', '30', name,
                             timeout=80, label='Bounded engine recovery')
        return report

    def files_cron(self):
        """Fixed, bounded Nextcloud maintenance; no arbitrary command entry point."""
        status = self.health()['services'].get('nextcloud', {})
        require(status.get('state') == 'running' and status.get('health') == 'healthy',
                'Nextcloud is not ready for maintenance')
        prefix = ('exec', '-T', '--user', 'www-data', 'nextcloud', 'timeout', '-k', '10s')
        self.compose(*prefix, '20s', 'php', '/var/www/html/occ', 'background:cron',
                     timeout=40, label='Nextcloud background mode')
        self.compose(*prefix, '240s', 'php', '-f', '/var/www/html/cron.php',
                     timeout=260, label='Nextcloud scheduled jobs')

    def stop(self):
        # Persist before touching Docker: even a failed stop must inhibit repair.
        self.intent(False)
        self.gateway_quiescent()
        if not self.config['images']:
            self.stopped()
            return
        self.compose('stop', '--timeout', '60', timeout=300, label='Compose stop', check_data=False)
        self.stopped()

    def remove(self):
        self.stop()
        if not self.config['images']:
            return
        self.compose('down', '--timeout', '60', timeout=300, label='Compose removal', check_data=False)

    def upgrade(self, target, catalog_path, target_volume=None):
        self.validate()
        self.stopped()
        self.intent(False)
        c = self.config
        require(c['previous'] is None, 'Accept or roll back the previous upgrade first')
        target = absolute(target)
        old = verify_data(c)
        require(all(disjoint(target, x) for x in (old, self.root, self.assets)), 'Upgrade data root overlaps existing storage')
        require(c.get('volume') is None or target_volume is not None,
                'Pinned source requires an explicit target filesystem pin')
        verify_volume(target, target_volume)
        # An offline clone must not silently omit or cross nested mount points.
        require(not nested_mounts(old), 'Nested mount needs an explicit migration procedure')
        source_catalog = Path(catalog_path)
        raw_catalog = source_catalog.read_bytes()
        catalog = json.loads(raw_catalog)
        check_upgrade(validate_lock(c['images']), catalog)
        images = resolve(catalog)
        target = directory(target, private=True, create=True)
        require(not any(target.iterdir()), 'Upgrade destination must be empty')
        # All writers must be stopped, including any external gateway/backup/ingest processes.
        run(['cp', '-a', '--reflink=auto', '--', str(old) + '/.', str(target)], timeout=43200, label='Offline data clone')
        with tempfile.TemporaryFile(dir=self.root) as diff:
            try:
                subprocess.run(['rsync', '-aHAXnci', '--numeric-ids', '--delete', '--', str(old) + '/', str(target) + '/'],
                               env=ENV, stdin=subprocess.DEVNULL, stdout=diff, stderr=subprocess.DEVNULL, timeout=43200, check=True)
            except (OSError, subprocess.SubprocessError):
                raise HostError('Offline clone verification failed; original untouched') from None
            require(diff.tell() == 0, 'Clone verification found differences; original untouched')
        self.stopped()
        previous = {k: c[k] for k in ('data', 'images', 'catalog_sha256')}
        previous['volume'] = c.get('volume')
        new = {**c, 'data': str(target), 'volume': target_volume, 'images': images, 'catalog_sha256': hashlib.sha256(raw_catalog).hexdigest(), 'previous': previous}
        verify_data(new)
        self.config = new
        self.store()
        print('Upgrade staged on a verified offline clone; start explicitly. Original data retained.')

    def rollback(self):
        self.validate(check_data=False)
        self.stopped()
        self.intent(False)
        c = self.config
        require(c['previous'] is not None, 'No rollback point')
        new = {**c, **c['previous'], 'previous': None, 'history': [*c['history'], {'retained_data': c['data'], 'reason': 'rollback'}]}
        verify_data(new)
        validate_lock(new['images'])
        self.config = new
        self.store()
        print('Previous data and image lock restored; failed upgrade data retained; start explicitly.')

    def accept(self):
        self.validate()
        c = self.config
        require(c['previous'] is not None and self.health()['ready'], 'No healthy pending upgrade to accept')
        c['history'].append({'retained_data': c['previous']['data'], 'reason': 'accepted-upgrade'})
        c['previous'] = None
        self.store()


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--state-dir', default='/etc/marb-linux')
    parser.add_argument('--assets', default=str(Path(__file__).parent / 'services'))
    sub = parser.add_subparsers(dest='action', required=True)
    init = sub.add_parser('init')
    init.add_argument('--data-root', required=True)
    init.add_argument('--gpu-render', default='')
    init.add_argument('--photo-db-storage', choices=['SSD','HDD'], default='SSD')
    init.add_argument('--data-mount', default='')
    init.add_argument('--data-uuid', default='')
    for cmd in ('fetch', 'start', 'stop', 'health', 'remove', 'rollback', 'accept-upgrade', 'files-cron', 'reconcile'):
        sub.add_parser(cmd)
    upgrade = sub.add_parser('upgrade')
    upgrade.add_argument('--target-root', required=True)
    upgrade.add_argument('--catalog', required=True)
    upgrade.add_argument('--target-mount', default='')
    upgrade.add_argument('--target-uuid', default='')
    args = parser.parse_args(argv)
    try:
        require(os.geteuid() == 0, 'Run the local host command as root')
        os.umask(0o077)
        root = directory(args.state_dir, private=True, create=args.action == 'init')
        assets = directory(args.assets)
        with exclusive(root):
            host = Host(root, assets)
            if args.action == 'init':
                host.initialize(args.data_root, args.gpu_render, args.photo_db_storage, volume_pin(args.data_mount, args.data_uuid))
            else:
                host.validate(check_data=args.action not in ('stop', 'remove', 'rollback'))
                if args.action in ('health', 'reconcile'):
                    report = host.reconcile() if args.action == 'reconcile' else host.health()
                    print(json.dumps(report, sort_keys=True))
                    return 0 if report['ready'] else 1
                if args.action == 'upgrade':
                    host.upgrade(args.target_root, args.catalog, volume_pin(args.target_mount, args.target_uuid))
                else:
                    getattr(host, {'accept-upgrade': 'accept', 'files-cron': 'files_cron'}.get(args.action, args.action))()
        return 0
    except (HostError, OSError, KeyError, ValueError, TypeError) as exc:
        print('Marb host: ' + (str(exc) if isinstance(exc, HostError) else type(exc).__name__), file=sys.stderr)
        return 1
    except KeyboardInterrupt:
        return 130

if __name__ == '__main__':
    sys.exit(main())
