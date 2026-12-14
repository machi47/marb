#!/usr/bin/env python3
"""Host-only supervisor for one private, append-only rest-server instance."""
import argparse
import fcntl
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import re
import signal
import ssl
import stat
import subprocess
import sys
import time
from dataclasses import dataclass

VERSION = '0.15.0'
FIELDS = {'enabled', 'username', 'listen', 'mount', 'data', 'binary', 'binarySha256',
          'htpasswd', 'certificate', 'privateKey', 'maxRepoBytes', 'maxVolumeBytes'}
USERNAME = re.compile(r'[a-z][a-z0-9_-]{0,47}\Z')
BCRYPT = re.compile(rb'\$2[aby]\$(?:1[0-4])\$[./A-Za-z0-9]{53}\Z')
PRIVATE_NETS = tuple(map(ipaddress.ip_network, ('127.0.0.0/8', '10.0.0.0/8',
    '172.16.0.0/12', '192.168.0.0/16', '100.64.0.0/10', '::1/128', 'fc00::/7')))
ENV = {'PATH': '/usr/bin:/bin', 'LANG': 'C.UTF-8'}

class Rejected(Exception):
    pass


def require(condition, code):
    if not condition:
        raise Rejected(code)


def safe_path(value, directory=False, private=True):
    require(type(value) is str and value.startswith('/'), 'absolute_path_required')
    p = Path(value)
    require(str(p) == value and p.resolve(strict=True) == p, 'noncanonical_path')
    s = p.stat()
    require(stat.S_ISDIR(s.st_mode) if directory else stat.S_ISREG(s.st_mode), 'invalid_path_type')
    require(s.st_uid in (0, os.geteuid()) and not s.st_mode & 0o022, 'untrusted_path')
    if private:
        require(not s.st_mode & 0o077, 'private_mode_required')
    # A writable ancestor would allow an untrusted account to replace an otherwise private file.
    for parent in p.parents:
        a = parent.stat()
        require(a.st_uid in (0, os.geteuid()) and not a.st_mode & 0o022, 'untrusted_ancestor')
    return p


def read_small(p, maximum=65536):
    with p.open('rb') as f:
        b = f.read(maximum + 1)
    require(len(b) <= maximum, 'input_too_large')
    return b


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, 'duplicate_config_key')
        result[key] = value
    return result


def read_config(p):
    value = json.loads(read_small(p), object_pairs_hook=unique_object)
    require(type(value) is dict and set(value) == FIELDS, 'invalid_config_fields')
    require(type(value['enabled']) is bool, 'invalid_enabled')
    return value


def parse_listen(value):
    require(type(value) is str, 'invalid_listener')
    m = re.fullmatch(r'(?:\[([0-9a-fA-F:]+)\]|([0-9.]+)):([0-9]{1,5})', value)
    require(m is not None, 'literal_private_listener_required')
    ip = ipaddress.ip_address(m.group(1) or m.group(2))
    require(any(ip in n for n in PRIVATE_NETS) and 1024 <= int(m.group(3)) <= 65535,
            'literal_private_listener_required')
    return f'[{ip}]:{int(m.group(3))}' if ip.version == 6 else f'{ip}:{int(m.group(3))}'


def mount_records():
    def unescape(s):
        return re.sub(r'\\([0-7]{3})', lambda m: chr(int(m.group(1), 8)), s)
    rows = []
    with open('/proc/self/mountinfo', encoding='utf-8') as f:
        for line in f:
            before, after = line.rstrip('\n').split(' - ', 1)
            left, right = before.split(), after.split()
            rows.append((left[0], left[2], unescape(left[3]), Path(unescape(left[4])), right[0]))
    return rows


def volume(mount, data, maximum, records=None):
    rows = mount_records() if records is None else records
    matches = [r for r in rows if r[3] == mount]
    require(len(matches) == 1 and matches[0][2] == '/' and matches[0][4] in ('ext4', 'xfs'),
            'dedicated_volume_required')
    row = matches[0]
    require(not any(r[0] != row[0] and r[1] == row[1] for r in rows), 'volume_alias_rejected')
    require(not any(r[3] != mount and mount in r[3].parents for r in rows), 'nested_mount_rejected')
    require(mount in data.parents and data.stat().st_dev == mount.stat().st_dev, 'data_outside_volume')
    dev = mount.stat().st_dev
    require(row[1] == f'{os.major(dev)}:{os.minor(dev)}', 'volume_device_mismatch')
    s = os.statvfs(data)
    total = s.f_frsize * s.f_blocks
    require(0 < total <= maximum, 'volume_exceeds_hard_budget')
    return row[0], row[1], total, s.f_frsize * s.f_bavail


def sha256(p):
    with p.open('rb') as f:
        return hashlib.file_digest(f, 'sha256').hexdigest()


def signature(paths):
    stats = [p.stat() for p in paths]
    return tuple((s.st_dev, s.st_ino, s.st_size, s.st_mtime_ns, s.st_ctime_ns) for s in stats)


@dataclass(frozen=True)
class Prepared:
    argv: tuple
    paths: tuple
    fingerprint: tuple
    mount: Path
    data: Path
    max_volume: int
    mount_identity: tuple
    free: int


def prepare(config, check_volume=volume, check_version=True):
    initial = signature((config,))
    c = read_config(config)
    require(c['enabled'], 'receiver_disabled')
    require(type(c['username']) is str and USERNAME.fullmatch(c['username']), 'invalid_username')
    listen = parse_listen(c['listen'])
    cap, hard = c['maxRepoBytes'], c['maxVolumeBytes']
    require(type(cap) is int and type(hard) is int and 1 << 20 <= cap < hard <= (1 << 63)-1,
            'invalid_capacity_limits')
    mount = safe_path(c['mount'], True, False)
    data = safe_path(c['data'], True)
    require(data.parent == mount and data.name == 'repositories', 'dedicated_data_directory_required')
    require(data.stat().st_uid == os.geteuid(), 'data_owner_mismatch')
    binary = safe_path(c['binary'], private=False)
    ht = safe_path(c['htpasswd'])
    cert = safe_path(c['certificate'])
    key = safe_path(c['privateKey'])
    paths = (config, binary, ht, cert, key)
    require(len(set(paths)) == len(paths) and all(mount != p and mount not in p.parents for p in paths),
            'control_files_inside_volume')
    fingerprint = signature(paths)
    require(fingerprint[:1] == initial, 'control_files_changed')
    require(type(c['binarySha256']) is str and re.fullmatch(r'[0-9a-f]{64}', c['binarySha256']) and
            sha256(binary) == c['binarySha256'], 'binary_digest_mismatch')
    require(os.access(binary, os.X_OK), 'binary_not_executable')
    entries = read_small(ht, 4096).splitlines()
    prefix = c['username'].encode('ascii') + b':'
    require(len(entries) == 1 and entries[0].startswith(prefix) and BCRYPT.fullmatch(entries[0][len(prefix):]),
            'single_bcrypt_writer_required')
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    tls.minimum_version = ssl.TLSVersion.TLSv1_3
    tls.load_cert_chain(str(cert), str(key), password='')
    identity = check_volume(mount, data, hard)
    require(cap < identity[2], 'repo_limit_must_leave_volume_reserve')
    if check_version:
        result = subprocess.run([str(binary), '--version'], env=ENV, stdin=subprocess.DEVNULL,
                                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=5, check=True)
        require(len(result.stdout) <= 4096 and re.match(rb'^rest-server\s+(?:version\s+)?v?0\.15\.0(?:\s|$)', result.stdout),
                'unsupported_receiver_version')
    require(signature(paths) == fingerprint, 'control_files_changed')
    argv = (str(binary), '--listen', listen, '--path', str(data), '--htpasswd-file', str(ht),
            '--private-repos', '--append-only', '--max-size', str(cap), '--tls', '--tls-min-ver', '1.3',
            '--tls-cert', str(cert), '--tls-key', str(key))
    return Prepared(argv, paths, fingerprint, mount, data, hard, identity[:3], identity[3])


def still_valid(p, check_volume=volume):
    try:
        # Stop on any config/credential/certificate/binary change; no cached-credential reload reliance.
        return (signature(p.paths) == p.fingerprint and
                check_volume(p.mount, p.data, p.max_volume)[:3] == p.mount_identity)
    except (OSError, ValueError, Rejected):
        return False


def serve(p, poll=0.5, check_volume=volume):
    # One process per volume, no competing local writer. File remains after exit; kernel releases lock.
    fd = os.open(p.data / '.marb-receiver.lock', os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600)
    stop = False
    def request_stop(_signum, _frame):
        nonlocal stop
        stop = True
    previous = {s: signal.signal(s, request_stop) for s in (signal.SIGTERM, signal.SIGINT)}
    child = None
    try:
        lock = os.fstat(fd)
        require(stat.S_ISREG(lock.st_mode) and lock.st_nlink == 1 and
                lock.st_uid == os.geteuid() and not lock.st_mode & 0o077, 'invalid_lock_file')
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        require(still_valid(p, check_volume), 'receiver_configuration_changed')
        if stop:
            return 0
        child = subprocess.Popen(p.argv, env=ENV, stdin=subprocess.DEVNULL,
                                 stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                 start_new_session=True, umask=0o077, pass_fds=(fd,))
        while not stop:
            if not still_valid(p, check_volume):
                print('receiver_stopped_control_or_volume_changed', file=sys.stderr)
                return 0
            if child.poll() is not None:
                raise Rejected('receiver_process_exited')
            time.sleep(poll)
        return 0
    finally:
        if child is not None and child.poll() is None:
            child.terminate()
            try:
                child.wait(timeout=3)
            except subprocess.TimeoutExpired:
                child.kill()
                child.wait(timeout=3)
        for s, old in previous.items():
            signal.signal(s, old)
        os.close(fd)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('config')
    parser.add_argument('operation', choices=('validate', 'serve'))
    args = parser.parse_args()
    try:
        require(sys.platform.startswith('linux') and os.geteuid() != 0, 'dedicated_nonroot_linux_required')
        config = safe_path(args.config)
        if not read_config(config)['enabled']:
            print(json.dumps({'state': 'disabled'}))
            return 0 if args.operation == 'serve' else 1
        p = prepare(config)
        if args.operation == 'validate':
            print(json.dumps({'state': 'configured_not_running', 'volumeBytes': p.mount_identity[2],
                              'freeBytes': p.free, 'upstreamVersion': VERSION}))
            return 0
        return serve(p)
    except Rejected as e:
        print(str(e), file=sys.stderr)
    except (OSError, ValueError, subprocess.SubprocessError, ssl.SSLError):
        print('receiver_operation_failed', file=sys.stderr)
    return 1


if __name__ == '__main__':
    sys.exit(main())
