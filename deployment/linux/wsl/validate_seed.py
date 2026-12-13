#!/usr/bin/env python3
"""Validate an exported rootfs without extracting it; emit a candidate manifest."""
import hashlib
import json
from pathlib import Path, PurePosixPath
import re
import sys
import tarfile

PIN = re.compile(r'[0-9][A-Za-z0-9.+:~_-]{0,127}\Z')
BASE = re.compile(r'docker\.io/library/ubuntu@sha256:[0-9a-f]{64}\Z')
IMAGE = re.compile(r'sha256:[0-9a-f]{64}\Z')
PACKAGE_NAMES = ('docker-ce', 'docker-ce-cli', 'containerd.io', 'docker-compose-plugin')
INVENTORY = 'opt/marb-host/wsl-packages.tsv'
FORBIDDEN = ('etc/marb-linux', 'var/lib/marb-data', 'root/.ssh', 'root/.docker',
             'var/lib/systemd/random-seed', 'root/.bash_history')
EMPTY_DIRS = ('var/lib/docker', 'var/lib/containerd')


def require(ok, message):
    if not ok:
        raise ValueError(message)


def sha256(path):
    digest = hashlib.sha256()
    with path.open('rb') as stream:
        for chunk in iter(lambda: stream.read(1024*1024), b''):
            digest.update(chunk)
    return digest.hexdigest()


def expected_files(context):
    files = {'etc/wsl.conf': context/'wsl.conf'}
    for source, prefix in ((context/'package', 'opt/marb-host'), (context/'units', 'etc/systemd/system')):
        require(source.is_dir(), 'Incomplete seed build context')
        for p in source.rglob('*'):
            require(not p.is_symlink(), 'Linked build context file')
            if p.is_file():
                files[prefix+'/'+p.relative_to(source).as_posix()] = p
    require('opt/marb-host/host.py' in files and 'opt/marb-host/wsl_prepare.py' in files and
            'opt/marb-host/wsl-seed.json' in files and 'opt/marb-host/services/images.json' in files and
            'etc/systemd/system/marb-stack.service' in files and 'etc/systemd/system/marb-wsl-prepare.service' in files and
            'etc/systemd/system/marb-stack.service.d/seed.conf' in files, 'Required seed inputs missing')
    return files


def validate(archive, context, base, pins, image):
    require(BASE.fullmatch(base) and IMAGE.fullmatch(image) and set(pins)==set(PACKAGE_NAMES) and
            all(PIN.fullmatch(v) for v in pins.values()), 'Invalid upstream/build identity')
    expected = expected_files(context)
    catalog = json.loads(expected['opt/marb-host/services/images.json'].read_text())['images']
    require(catalog and all(re.fullmatch(r'sha256:[0-9a-f]{64}', item.get('digest','')) for item in catalog.values()),
            'Seed engine catalog must be fully digest-pinned')
    hashes = {name:sha256(path) for name,path in expected.items()}
    seen, contents, dirs = set(), set(), set()
    critical = set(expected)|{INVENTORY,'etc/machine-id'}
    ancestors = {str(p) for name in critical for p in PurePosixPath(name).parents if str(p)!='.'}
    inventory = None
    with tarfile.open(archive, mode='r|*') as tf:
        for member in tf:
            name = member.name.removeprefix('./').rstrip('/')
            if name in ('','.'): # tar root entry
                require(member.isdir(), 'Invalid tar root')
                continue
            path = PurePosixPath(name)
            require(not path.is_absolute() and '..' not in path.parts and str(path)==name and name not in seen,
                    'Unsafe or duplicate archive path')
            seen.add(name)
            require(len(seen) <= 1000000, 'Archive entry limit exceeded')
            require(not any(name==p or name.startswith(p+'/') for p in FORBIDDEN) and
                    not name.startswith('etc/ssh/ssh_host_'), 'Host identity or private data found in seed')
            for p in EMPTY_DIRS:
                require(not name.startswith(p+'/') and (name!=p or member.isdir()), 'Initialized container runtime found in seed')
            if name in ancestors:
                require(member.isdir() and member.uid==0 and not member.mode&0o022, 'Unsafe critical directory')
                dirs.add(name)
            if name not in critical:
                continue
            require(member.isreg() and member.uid==0 and not member.mode&0o022 and member.size<=16*1024*1024,
                    'Unsafe critical file')
            if name=='opt/marb-host/wsl-seed.json':
                require(member.mode&0o777==0o600, 'Seed marker must be private')
            data = tf.extractfile(member).read()
            contents.add(name)
            if name=='etc/machine-id':
                require(not data, 'Machine ID must be generated after import')
            elif name==INVENTORY:
                inventory = data
            else:
                require(hashlib.sha256(data).hexdigest()==hashes[name], 'Seed source bytes differ: '+name)
    require(critical==contents and ancestors==dirs, 'Seed missing critical files or directories')
    installed = {}
    for line in inventory.decode('utf-8').splitlines():
        parts=line.split('\t')
        require(len(parts)==2 and parts[0] and parts[0] not in installed and PIN.fullmatch(parts[1]), 'Invalid package inventory')
        installed[parts[0]]=parts[1]
    require(all(installed.get(name)==version for name,version in pins.items()), 'Installed Docker package differs from approved pin')
    return {'format':1, 'platform':'wsl2-amd64', 'baseImage':base, 'buildImageId':image,
            'rootfsSha256':sha256(archive), 'rootfsBytes':archive.stat().st_size, 'packagePins':pins,
            'packageInventorySha256':hashlib.sha256(inventory).hexdigest(), 'packageCount':len(installed),
            'seedSourceSha256':hashes, 'qualification':'archive-validated; WSL import/boot and release approval pending'}


if __name__=='__main__':
    if len(sys.argv)!=9:
        sys.exit('Usage: validate_seed.py rootfs.tar context base engine cli containerd compose image-id')
    try:
        _, archive, context, base, engine, cli, containerd, compose, image = sys.argv
        print(json.dumps(validate(Path(archive),Path(context),base,dict(zip(PACKAGE_NAMES,(engine,cli,containerd,compose))),image),indent=2,sort_keys=True))
    except (OSError,ValueError,KeyError,TypeError,tarfile.TarError) as exc:
        sys.exit('WSL archive validation failed: '+(str(exc) if isinstance(exc,ValueError) else type(exc).__name__))
