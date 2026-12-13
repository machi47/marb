#!/usr/bin/env python3
"""Destructive-to-synthetic-containers qualification; only run on a disposable VM."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import signal
import subprocess
import sys
import time

REPO = Path(__file__).resolve().parents[2]
STATE = Path('/etc/marb-linux')
PACKAGE = Path('/opt/marb-host')
DATA = Path('/var/lib/marb-linux-qualification')
CANDIDATE = Path('/var/lib/marb-linux-qualification-candidate')
HOST = [sys.executable, str(PACKAGE/'host.py')]
DOCKER = ['docker', '--host', 'unix:///var/run/docker.sock']
ENV = {'PATH':'/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin', 'HOME':'/root', 'LANG':'C.UTF-8', 'LC_ALL':'C.UTF-8'}
SERVICES = {'core-db','photos-db','photos-cache','immich-machine-learning','immich-server','files-db','files-cache','nextcloud','jellyfin'}


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def run(args, *, timeout=90, input=None):
    return subprocess.run(args, env=ENV, text=True, input=input, stdout=subprocess.PIPE,
                          stderr=subprocess.DEVNULL, timeout=timeout, check=True).stdout.strip()


def config():
    c = json.loads((STATE/'state.json').read_text())
    require(re.fullmatch(r'[a-f0-9]{32}', c['id']) and c['data'] in (str(DATA),str(CANDIDATE)), 'Not a qualification installation')
    require((Path(c['data'])/'qualification.fixture').read_text() == c['id'], 'Missing qualification fixture')
    return c


def ids(c, running=False):
    return run([*DOCKER,'ps','-q' if running else '-aq','--filter','label=com.docker.compose.project=marb-'+c['id']]).splitlines()


def inspect(c, item):
    obj = json.loads(run([*DOCKER,'inspect',item]))[0]
    require(obj['Config']['Labels'].get('io.marb.installation') == c['id'], 'Foreign container')
    return obj


def containers(c):
    result = {}
    for item in ids(c):
        obj = inspect(c,item)
        name = obj['Config']['Labels']['com.docker.compose.service']
        require(name not in result and name in SERVICES, 'Unexpected project service')
        require(not obj['HostConfig']['Privileged'] and obj['HostConfig']['NetworkMode'] != 'host', 'Unsafe container privileges')
        require(not obj['HostConfig']['PortBindings'], 'Engine port exposed')
        require(all(m['Source'] != '/var/run/docker.sock' for m in obj['Mounts']), 'Docker socket exposed')
        result[name] = obj
    require(set(result) == SERVICES,'Expected exactly nine containers')
    return result


def ready(timeout=780):
    deadline = time.monotonic()+timeout
    while time.monotonic()<deadline:
        try:
            health = json.loads(run([*HOST,'health']))
            if health['ready'] and set(health['services']) == SERVICES:
                return
        except (subprocess.SubprocessError, ValueError):
            pass
        time.sleep(5)
    raise RuntimeError('Readiness deadline exceeded')


def query(c, sql, migrator=False):
    item = containers(c)['core-db']['Id']
    cmd = 'export PGPASSWORD="$MARB_DB_PASSWORD"; exec psql -X -v ON_ERROR_STOP=1 -h 127.0.0.1 -U "$MARB_DB_ROLE" -d "$POSTGRES_DB" -Atq'
    if migrator:
        cmd = cmd.replace('MARB_DB_PASSWORD', 'MARB_DB_MIGRATOR_PASSWORD').replace('MARB_DB_ROLE', 'MARB_DB_MIGRATOR_ROLE')
    return run([*DOCKER,'exec','-i',item,'sh','-ec',cmd], input=sql)


def assert_payload(c):
    require(query(c, 'SELECT payload FROM lane03_qualification.fixture WHERE id=1;', migrator=True) == 'synthetic', 'Database fixture not retained')
    require((Path(c['data'])/'photos/library/marb-qualification.txt').read_bytes() == b'synthetic-original\n', 'File fixture not retained')


def crash(c):
    # Only a labeled synthetic core-db PID, on an opt-in disposable VM; no PID-reuse race.
    before = containers(c)['core-db']
    item, pid = before['Id'], before['State']['Pid']
    require(pid > 1 and hasattr(os,'pidfd_open') and hasattr(signal,'pidfd_send_signal'), 'Safe crash injection unavailable')
    time.sleep(11)  # Docker restart-policy monitoring must have started.
    fd = os.pidfd_open(pid)
    try:
        again = inspect(c,item)
        require(again['State']['Pid'] == pid and again['State']['Running'], 'Container PID changed before crash')
        signal.pidfd_send_signal(fd,signal.SIGKILL)
    finally:
        os.close(fd)
    deadline = time.monotonic()+180
    while time.monotonic()<deadline:
        obj = inspect(c,item)
        if obj['RestartCount']>before['RestartCount'] and obj['State']['Running']:
            ready(); assert_payload(c); return
        time.sleep(3)
    raise RuntimeError('Engine did not restart after unexpected exit')


def install(prerequisites):
    require(not any(p.exists() or p.is_symlink() for p in (STATE,PACKAGE,DATA,CANDIDATE)), 'Fresh disposable VM required')
    args=['bash',str(REPO/'deployment/linux/install.sh'),'--data-root',str(DATA)]
    if prerequisites:
        args.append('--install-prerequisites')
    run(args,timeout=18000)
    ready()
    c=json.loads((STATE/'state.json').read_text())
    (DATA/'qualification.fixture').write_text(c['id'])
    c=config()
    require(query(c,"SELECT (NOT rolsuper AND NOT rolcreatedb AND NOT rolcreaterole)::text FROM pg_roles WHERE rolname=current_user;") == 'true','Database role is overprivileged')
    require(query(c,"SELECT (to_regnamespace('marb_core') IS NULL AND NOT has_database_privilege(current_user,current_database(),'CREATE'))::text;") == 'true','Core database not fresh or runtime has DDL privilege')
    query(c,"CREATE SCHEMA lane03_qualification; CREATE TABLE lane03_qualification.fixture(id int primary key, payload text not null);", migrator=True)
    query(c,"INSERT INTO lane03_qualification.fixture VALUES(1,'synthetic');", migrator=True)
    run([*HOST,'files-cron'],timeout=360)
    (DATA/'photos/library/marb-qualification.txt').write_bytes(b'synthetic-original\n')
    secret_hash=hashlib.sha256((STATE/'secrets.json').read_bytes()).digest()
    run(args,timeout=18000)
    require(config()==c and hashlib.sha256((STATE/'secrets.json').read_bytes()).digest()==secret_hash,'Rerun changed identity/secrets')
    ready(); assert_payload(c); crash(c)
    (DATA/'qualification.boot-id').write_text(Path('/proc/sys/kernel/random/boot_id').read_text())
    print('PASS: clean install, engine health, private ports, application role, idempotent rerun, crash recovery and data persistence. Reboot VM before next phase.')


def reboot():
    c=config()
    require((DATA/'qualification.boot-id').read_text()!=Path('/proc/sys/kernel/random/boot_id').read_text(),'A real reboot is required')
    run(['systemctl','is-enabled','marb-stack.service'])
    run(['systemctl','is-active','marb-stack.service'])
    ready(); assert_payload(c)
    print('PASS: boot recovery, health and retained synthetic database/file')


def upgrade():
    c=config(); require(c['data']==str(DATA) and not CANDIDATE.exists(),'Fresh candidate root required')
    run(['systemctl','stop','marb-stack.service'],timeout=360)
    run([*HOST,'upgrade','--target-root',str(CANDIDATE),'--catalog',str(PACKAGE/'services/images.json')],timeout=54000)
    candidate=config(); require(candidate['data']==str(CANDIDATE),'Data switch failed')
    run(['systemctl','start','marb-stack.service'],timeout=800)
    ready(); assert_payload(candidate)
    query(candidate,"UPDATE lane03_qualification.fixture SET payload='candidate' WHERE id=1;", migrator=True)
    run(['systemctl','stop','marb-stack.service'],timeout=360)
    run([*HOST,'rollback'])
    require(config()['data']==str(DATA) and CANDIDATE.exists(),'Rollback did not preserve both roots')
    run(['systemctl','start','marb-stack.service'],timeout=800)
    ready(); assert_payload(config())
    print('PASS: same-version offline clone, data switch, independent DB write and rollback rehearsal (not cross-version migration)')


def remove():
    c=config(); assert_payload(c)
    run(['bash',str(REPO/'deployment/linux/uninstall.sh')],timeout=900)
    require(not ids(c) and (STATE/'secrets.json').is_file() and (DATA/'photos/library/marb-qualification.txt').exists(),'Removal did not retain data or remove containers')
    enabled=subprocess.run(['systemctl','is-enabled','marb-stack.service'],env=ENV,text=True,capture_output=True,timeout=15)
    require(enabled.returncode!=0 and enabled.stdout.strip()=='disabled','Stack still enabled after removal')
    # Reinstall verifies database persistence rather than inferring it from files.
    run(['bash',str(REPO/'deployment/linux/install.sh'),'--data-root',str(DATA)],timeout=18000)
    ready(); assert_payload(config())
    run(['bash',str(REPO/'deployment/linux/uninstall.sh')],timeout=900)
    require(not ids(c),'Final removal left containers')
    print('PASS: retention-only removal, reinstall and database/file recovery; both roots retained')


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('phase',choices=['install','verify-reboot','upgrade-rollback','remove-retain'])
    p.add_argument('--disposable-vm',action='store_true')
    p.add_argument('--install-prerequisites',action='store_true')
    args=p.parse_args()
    require(args.disposable_vm and os.geteuid()==0,'Explicit disposable VM opt-in and root required')
    if args.phase=='install': install(args.install_prerequisites)
    elif args.phase=='verify-reboot': reboot()
    elif args.phase=='upgrade-rollback': upgrade()
    else: remove()

if __name__=='__main__':
    try: main()
    except (RuntimeError,OSError,ValueError,KeyError,subprocess.SubprocessError) as exc:
        # Never print captured Docker output or subprocess arguments containing credentials.
        print('Qualification failed: '+(str(exc) if isinstance(exc,RuntimeError) else type(exc).__name__),file=sys.stderr)
        sys.exit(1)
