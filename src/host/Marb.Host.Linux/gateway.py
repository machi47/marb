#!/usr/bin/env python3
"""Host-local deployment of the canonical Marb.Api and marb-security packages."""
import argparse
import hashlib
import http.client
import ipaddress
import json
import os
from pathlib import Path, PurePosixPath
import re
import secrets
import shutil
import socket
import ssl
import stat
import subprocess
import sys
import tempfile
import time
import urllib.parse
import uuid
import zipfile

import host as h

UID = 1654  # Explicit nonroot container identity; no host login account.
DIGEST = re.compile(r'[0-9a-f]{64}\Z')
IMAGE = re.compile(r'mcr\.microsoft\.com/dotnet/aspnet@sha256:[0-9a-f]{64}\Z')
PRIVATE = tuple(map(ipaddress.IPv4Network, ('10.0.0.0/8','172.16.0.0/12','192.168.0.0/16')))
BIND = PRIVATE + tuple(map(ipaddress.IPv4Network, ('127.0.0.0/8','100.64.0.0/10')))
NETWORKS = ('core-db', 'photos-api', 'files-api', 'media-api')
MODULES = ('photos','files','media','imports','compression','networking','protection')
REQUIRED_APP = {'Marb.Api.dll','Marb.Api.deps.json','Marb.Api.runtimeconfig.json',
                'Marb.Persistence.dll','Marb.Modules.Identity.dll','Marb.Modules.Authorization.dll',
                'Marb.Modules.Quotas.dll','Marb.Modules.Photos.dll','Marb.Modules.Files.dll',
                'Marb.Modules.Media.dll','Marb.Modules.Imports.dll','Marb.Modules.Compression.dll',
                'Marb.Modules.Networking.Gateway.dll','Marb.Modules.Backup.dll'}
REQUIRED_OPERATOR = {'marb-security.dll','marb-security.deps.json','marb-security.runtimeconfig.json'}
MAX_ARCHIVE = 512 * 1024 * 1024
MAX_EXPANDED = 1024 * 1024 * 1024


def sha256(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest() if hasattr(hashlib,'file_digest') else _hash(stream)


def _hash(stream):
    result = hashlib.sha256()
    for chunk in iter(lambda: stream.read(1024*1024), b''):
        result.update(chunk)
    return result.hexdigest()


def extract_package(source, digest, destination, required):
    """Accept only an explicitly approved archive; never extract links or paths outside it."""
    h.require(DIGEST.fullmatch(digest) and source.is_file() and not source.is_symlink(), 'Invalid package approval')
    # Verify the very same private copy that is extracted; no check/use race on the source.
    with source.open('rb') as src, tempfile.TemporaryFile(dir=destination.parent) as copy:
        total = 0
        while chunk := src.read(1024*1024):
            total += len(chunk)
            h.require(total <= MAX_ARCHIVE, 'Package archive too large')
            copy.write(chunk)
        copy.seek(0)
        h.require(_hash(copy) == digest, 'Package SHA-256 mismatch')
        copy.seek(0)
        with zipfile.ZipFile(copy) as archive:
            entries = archive.infolist()
            h.require(0 < len(entries) <= 4096 and sum(e.file_size for e in entries) <= MAX_EXPANDED, 'Package inventory exceeds limits')
            names = set()
            for entry in entries:
                raw = entry.filename.rstrip('/')
                path = PurePosixPath(raw)
                kind = stat.S_IFMT(entry.external_attr >> 16)
                h.require(raw and str(path) == raw and not path.is_absolute() and '..' not in path.parts and
                          all(re.fullmatch(r'[A-Za-z0-9_.+-]+', part) for part in path.parts) and
                          kind in (0,stat.S_IFREG,stat.S_IFDIR) and not entry.flag_bits & 1 and
                          raw.casefold() not in names, 'Unsafe archive entry')
                names.add(raw.casefold())
                h.require(kind != stat.S_IFDIR or entry.is_dir(), 'Archive directory type mismatch')
            h.require({x.casefold() for x in required}.issubset(names), 'Canonical executable/module files missing')
            destination.mkdir(mode=0o755)
            destination.chmod(0o755)
            for entry in entries:
                dest = destination / entry.filename.rstrip('/')
                if entry.is_dir():
                    dest.mkdir(mode=0o755, parents=True, exist_ok=True)
                    dest.chmod(0o755)
                else:
                    dest.parent.mkdir(mode=0o755, parents=True, exist_ok=True)
                    # umask 077 may restrict implicit parent directories; package is public code only.
                    for parent in dest.parents:
                        if parent == destination:
                            break
                        parent.chmod(0o755)
                    with archive.open(entry) as src, dest.open('xb') as out:
                        shutil.copyfileobj(src,out,1024*1024)
                        out.flush(); os.fsync(out.fileno())
                    dest.chmod(0o644)
            h.require(all((destination/p).is_file() for p in required), 'Missing required regular package files')
    return {str(p.relative_to(destination)):sha256(p) for p in sorted(destination.rglob('*')) if p.is_file()}


def binding(origin, host_ip, subnet, address):
    """Explicit IPv4 ingress; no wildcard/public host or automatic route opening."""
    u = urllib.parse.urlsplit(origin)
    ip = ipaddress.IPv4Address(host_ip)
    net = ipaddress.IPv4Network(subnet, strict=True)
    inner = ipaddress.IPv4Address(address)
    h.require(u.scheme == 'https' and u.username is None and u.password is None and u.path in ('','/') and
              not u.query and not u.fragment and u.hostname and u.port and 1024 <= u.port <= 65535 and
              all(ord(c) >= 33 and ord(c) < 127 for c in origin) and '\\' not in origin,
              'An explicit HTTPS origin with nonprivileged port is required')
    h.require(any(ip in n for n in BIND) and any(net.subnet_of(n) for n in PRIVATE) and
              24 <= net.prefixlen <= 29 and ip not in net and inner in net and
              inner not in (net.network_address,net.broadcast_address,net.network_address+1), 'Invalid private ingress binding/subnet')
    # This first host slice uses an IP SAN. DNS origin/alternate certificates require
    # explicit lane09 provisioning; do not accidentally publish a misleading origin.
    h.require(u.hostname == str(ip), 'Origin must use the exact approved host IPv4 address')
    return {'origin':f'https://{ip}:{u.port}', 'host':str(ip), 'port':u.port,
            'subnet':str(net), 'address':str(inner)}


def uuid_text(value):
    parsed = str(uuid.UUID(value))
    h.require(parsed == value and uuid.UUID(parsed).int != 0, 'Invalid canonical server UUID')
    return parsed


def private_file(path, value, owner=UID):
    with os.fdopen(os.open(path,os.O_WRONLY|os.O_CREAT|os.O_EXCL,0o600),'w') as stream:
        stream.write(value); stream.flush(); os.fsync(stream.fileno())
    os.chown(path,owner,owner)
    path.chmod(0o400)


def certificate(root, name, host_ip=None):
    """Explicit one-time host-local key provisioning; distinct keys, no shell secrets."""
    password = root/(name+'-password')
    private_file(password,secrets.token_hex(32),owner=0)
    key, pem, pfx = (root/(name+s) for s in ('.key','.pem','.pfx'))
    args = ['openssl','req','-x509','-newkey','rsa:3072','-nodes','-days','365',
            '-subj','/CN=Marb host '+name,'-addext','basicConstraints=critical,CA:FALSE']
    if host_ip:
        args += ['-addext','subjectAltName=IP:'+host_ip,'-addext','extendedKeyUsage=serverAuth']
    try:
        h.run([*args,'-keyout',str(key),'-out',str(pem)],timeout=45,label='Generate '+name+' certificate')
        h.run(['openssl','pkcs12','-export','-inkey',str(key),'-in',str(pem),'-out',str(pfx),
               '-passout','file:'+str(password)],timeout=30,label='Protect '+name+' certificate')
    finally:
        key.unlink(missing_ok=True)
    for file in (password,pem,pfx):
        os.chown(file,UID,UID); file.chmod(0o400)
    return hashlib.sha256(ssl.PEM_cert_to_DER_cert(pem.read_text())).hexdigest()


def environment(c, serving=False):
    env = {'ASPNETCORE_ENVIRONMENT':'Production','DOTNET_ENVIRONMENT':'Production',
           'HOME':'/tmp','DOTNET_NOLOGO':'1',
           'Marb__Modules__host':'false',
           **{'Marb__Modules__'+name:'true' for name in MODULES},
           'Marb__Security__ProviderKeyRingPath':'/marb/provider-keys',
           'Marb__Security__LocatorKeyRingPath':'/marb/locator-keys',
           'Marb__Security__KeyEncryptionCertificatePath':'/marb/runtime/key-encryption.pfx',
           'Marb__Security__KeyEncryptionPasswordFile':'/marb/runtime/key-encryption-password',
           'Photos__StagingRoot':'/marb/work/photos','Photos__ImmichOrigin':'http://immich-server:2283/',
           'Files__SpoolRoot':'/marb/work/files','Files__BaseUri':'http://nextcloud/',
           'Files__AllowInternalHttp':'true','Marb__Media__BaseUrl':'http://jellyfin:8096/',
           'Marb__Media__Enabled':'false','Marb__Quotas__Enabled':'false',
           'Compression__Storage__RootPath':'/marb/work/compression'}
    if serving:
        env.update({'Marb__Database__RuntimeConnectionFile':'/marb/runtime/db',
                    'Marb__Database__RuntimeOnly':'true','Marb__Database__ExpectedServerId':c['serverId'],
                    'Marb__Ingress__Origin':c['binding']['origin'],
                    'Marb__Ingress__Addresses__0':c['binding']['address'],
                    'Marb__Ingress__ExpectedServerId':c['serverId'],
                    'Marb__Ingress__CertificatePath':'/marb/runtime/ingress.pfx',
                    'Marb__Ingress__PasswordFile':'/marb/runtime/ingress-password'})
    else:
        env['Marb__Database__MigrationConnectionFile']='/marb/migrate/db'
    return env


def probe(root,c):
    leaf=root/'runtime-secret/ingress.pem'
    context=ssl.create_default_context(cafile=str(leaf)); context.check_hostname=False
    connection=http.client.HTTPSConnection(c['binding']['host'],c['binding']['port'],context=context,timeout=5)
    try:
        connection.connect()
        h.require(hashlib.sha256(connection.sock.getpeercert(binary_form=True)).hexdigest()==c['pin'],'Unexpected served TLS leaf')
        connection.request('GET','/health/ready',headers={'Connection':'close'})
        response=connection.getresponse()
        return response.status==200
    finally:
        connection.close()


class Gateway:
    def __init__(self,host):
        self.host=host; self.ident=host.config['id']; self.root=Path(host.config['data'])/'gateway'
        self.name=host.project+'-gateway'; self.ingress=self.name+'-ingress'
        self.label='io.marb.gateway='+self.ident

    def docker(self,*args,**kw):
        return self.host.docker(*args,**kw)

    def config(self):
        h.directory(self.root,private=True)
        c=h.read_private(self.root/'control.json')
        h.require(c.get('format')==1 and c.get('installation')==self.ident and c.get('phase') in ('staged','migrated','ready') and
                  IMAGE.fullmatch(c['image']) and DIGEST.fullmatch(c['pin']), 'Invalid gateway state')
        b=c['binding']; h.require(binding(b['origin'],b['host'],b['subnet'],b['address'])==b,'Invalid stored ingress binding')
        if c['phase']!='staged': uuid_text(c['serverId'])
        else: h.require(c['serverId'] is None,'Unexpected staged server ID')
        for name in ('app','operator','runtime-secret','migration-secret','provider-keys','locator-keys','work'):
            p=self.root/name; s=p.lstat()
            h.require(stat.S_ISDIR(s.st_mode) and s.st_uid==(0 if name in ('app','operator') else UID) and
                      (s.st_mode&0o777)==(0o755 if name in ('app','operator') else 0o700),'Unsafe gateway directory')
        for name, required in (('app',REQUIRED_APP),('operator',REQUIRED_OPERATOR)):
            entries=c['packages'][name]['files']; h.require(required.issubset(entries),'Gateway package inventory missing')
            actual={}
            for p in (self.root/name).rglob('*'):
                s=p.lstat(); h.require(s.st_uid==0 and not s.st_mode&0o022 and (stat.S_ISDIR(s.st_mode) or stat.S_ISREG(s.st_mode)),'Unsafe package file')
                if p.is_file(): actual[str(p.relative_to(self.root/name))]=sha256(p)
            h.require(actual==entries,'Staged canonical package changed')
        for dirname, names in (('runtime-secret',('db','ingress.pem','ingress.pfx','ingress-password','key-encryption.pem','key-encryption.pfx','key-encryption-password')),('migration-secret',('db',))):
            for name in names:
                s=(self.root/dirname/name).lstat()
                h.require(stat.S_ISREG(s.st_mode) and s.st_uid==UID and s.st_nlink==1 and s.st_mode&0o777==0o400,'Unsafe gateway secret file')
        return c

    def stage(self, args):
        passwords=self.host.validate()
        h.require(not self.root.exists() and not self.root.is_symlink(),'Gateway already staged; no overwrite')
        b=binding(args.origin,args.host_ip,args.subnet,args.address)
        h.require(IMAGE.fullmatch(args.runtime_image),'Approved ASP.NET runtime digest required')
        self.docker('pull','--platform','linux/amd64',args.runtime_image,timeout=1800,label='Gateway runtime pull')
        self.check_image(args.runtime_image)
        versions=self.docker('run','--rm','--pull','never','--network','none','--read-only','--cap-drop','ALL',
                             '--security-opt','no-new-privileges:true','--user',f'{UID}:{UID}','--label',self.label,
                             '--entrypoint','dotnet',args.runtime_image,'--list-runtimes',capture=True,timeout=30,label='Verify ASP.NET runtime')
        h.require(all(re.search(r'^'+re.escape(name)+r' 10\.0\.[0-9]+ ',versions,re.MULTILINE) for name in
                      ('Microsoft.AspNetCore.App','Microsoft.NETCore.App')),'Approved image lacks .NET 10 ASP.NET runtime')
        stage=Path(tempfile.mkdtemp(prefix='.gateway-',dir=self.root.parent))
        try:
            packages={}
            for name,path,digest,required in (('app',args.gateway_zip,args.gateway_sha256,REQUIRED_APP),('operator',args.operator_zip,args.operator_sha256,REQUIRED_OPERATOR)):
                packages[name]={'sha256':digest,'files':extract_package(Path(path),digest,stage/name,required)}
            for name in ('runtime-secret','migration-secret','provider-keys','locator-keys','work'):
                (stage/name).mkdir(mode=0o700); os.chown(stage/name,UID,UID)
            for name in ('photos','files','compression'):
                (stage/'work'/name).mkdir(mode=0o700); os.chown(stage/'work'/name,UID,UID)
            connection='Host=core-db;Port=5432;Database=marb;Username={};Password={};Timeout=5;Command Timeout=15;Include Error Detail=false'
            private_file(stage/'runtime-secret/db',connection.format('marb',passwords['CORE_PASSWORD']))
            private_file(stage/'migration-secret/db',connection.format('marb_migrator',passwords['CORE_MIGRATOR_PASSWORD']))
            pin=certificate(stage/'runtime-secret','ingress',b['host'])
            h.require(certificate(stage/'runtime-secret','key-encryption')!=pin,'Certificate identity collision')
            h.save(stage/'control.json',{'format':1,'installation':self.ident,'phase':'staged','serverId':None,
                       'image':args.runtime_image,'binding':b,'pin':pin,'packages':packages})
            os.rename(stage,self.root)
            fd=os.open(self.root.parent,os.O_DIRECTORY)
            try: os.fsync(fd)
            finally: os.close(fd)
        finally:
            if stage.exists(): shutil.rmtree(stage)
        self.config()

    def check_image(self,image):
        h.require(self.docker('image','inspect','--format','{{.Os}}/{{.Architecture}}',image,capture=True).strip()=='linux/amd64','Invalid gateway runtime platform')

    def network(self,key):
        name=self.host.project+'_'+key
        row=json.loads(self.docker('network','inspect',name,capture=True))[0]
        h.require(row['Name']==name and row['Internal'] is True and row['Labels'].get('io.marb.installation')==self.ident and
                  row['Labels'].get('com.docker.compose.project')==self.host.project and row['Labels'].get('com.docker.compose.network')==key,'Unexpected engine network')
        return name

    def owned_id(self,kind,name):
        # List succeeds independently of object presence; a daemon error is NOT absence.
        listing=('ps','-aq') if kind=='container' else ('network','ls','-q')
        candidates=self.docker(*listing,'--filter','name='+name,capture=True).splitlines()
        for ident in candidates:
            info=json.loads(self.docker(kind,'inspect',ident,capture=True))[0]
            if info['Name'].lstrip('/')!=name: continue
            labels=info['Config']['Labels'] if kind=='container' else info['Labels']
            h.require(labels.get('io.marb.gateway')==self.ident,'Unexpected gateway object ownership')
            return info['Id']
        return None

    def stopped(self):
        h.require(not self.docker('ps','-aq','--filter','label='+self.label,capture=True).strip(),'Stop gateway and maintenance containers first')

    def common(self, env, operator=False, migrate=False):
        # All containers are nonroot, read-only, capless, with no daemon socket.
        args=['--pull','never','--platform','linux/amd64','--label',self.label,'--user',f'{UID}:{UID}',
              '--init','--read-only','--cap-drop','ALL','--security-opt','no-new-privileges:true',
              '--pids-limit','512','--memory','1536m','--cpus','2','--tmpfs','/tmp:rw,nosuid,nodev,size=256m,mode=1777',
              '--log-driver','local','--log-opt','max-size=10m','--log-opt','max-file=3','--workdir','/app','--entrypoint','dotnet']
        mounts={'operator' if operator else 'app':('/app',True),'runtime-secret':('/marb/runtime',True),
                'provider-keys':('/marb/provider-keys',False),'locator-keys':('/marb/locator-keys',False),'work':('/marb/work',False)}
        if migrate: mounts['migration-secret']=('/marb/migrate',True)
        for name,(target,ro) in mounts.items():
            args+=['--mount',f'type=bind,source={self.root/name},target={target}'+(',readonly' if ro else '')]
        for key,value in sorted(env.items()): args+=['--env',key+'='+value]
        return args

    def maintenance(self,c,args,interactive=False):
        name=self.name+'-operator'; h.require(self.owned_id('container',name) is None,'Previous operator container requires review')
        env=environment(c); operator=interactive
        if interactive:
            h.require(sys.stdin.isatty() and sys.stdout.isatty(),'Local interactive terminal required')
            env.pop('Marb__Database__MigrationConnectionFile',None)
            env.update({'Marb__Security__KeyRing__Enabled':'true','Marb__Security__KeyRing__KeyDirectory':'/marb/provider-keys',
                        'Marb__Security__KeyRing__Active__PfxPath':'/marb/runtime/key-encryption.pfx',
                        'Marb__Security__KeyRing__Active__PasswordFile':'/marb/runtime/key-encryption-password'})
        command=['run','--rm','--name',name,'--network',self.network('core-db'),*self.common(env,operator=operator,migrate=not interactive)]
        try:
            if interactive:
                # Actual security operator accepts a connection ENV value, not the core's file key.
                # The temporary root-only env file is never mounted in serving containers.
                with tempfile.NamedTemporaryFile(mode='w',dir=self.host.root) as f:
                    f.write('ConnectionStrings__Marb='+ (self.root/'runtime-secret/db').read_text()+'\n'); f.flush()
                    proc=subprocess.run([*h.DOCKER,*command,'--env-file',f.name,'-it',c['image'],'/app/marb-security.dll',*args],env=h.ENV,timeout=660)
                    h.require(proc.returncode==0,'Local security operator failed; inspect household state before retry')
                return ''
            return self.docker(*command,c['image'],'/app/Marb.Api.dll',*args,capture=True,timeout=210,label='Canonical database operator')
        finally:
            ident=self.owned_id('container',name)
            if ident: self.docker('rm','-f',ident,timeout=30,label='Remove owned maintenance container')

    def provision(self,expected=None):
        self.stopped(); c=self.config(); self.check_image(c['image'])
        if expected: uuid_text(expected)
        if c['serverId'] and expected: h.require(c['serverId']==expected,'Server identity mismatch')
        server=c['serverId'] or expected
        output=self.maintenance(c,['db-migrate',*(['--server-id',server] if server else ['--fresh'])])
        match=re.fullmatch(r'Marb database migrated\. Server ID: ([0-9a-f-]{36})\s*',output.strip())
        h.require(match is not None,'Migration completed without an unambiguous UUID; explicit recovery required')
        actual=uuid_text(match.group(1)); h.require(server is None or server==actual,'Canonical UUID mismatch')
        c.update(phase='migrated',serverId=actual); h.save(self.root/'control.json',c)
        self.maintenance(c,['db-grants','--server-id',actual,'--runtime-role','marb'])
        c['phase']='ready'; h.save(self.root/'control.json',c)
        print('Canonical database provisioned. Server ID: '+actual)

    def security(self,operation):
        self.stopped(); c=self.config(); h.require(c['phase']=='ready','Provision database first')
        self.maintenance(c,[operation,c['serverId']],interactive=True)

    def start(self):
        self.host.validate(); c=self.config(); h.require(c['phase']=='ready','Canonical database not provisioned')
        self.check_image(c['image']); b=c['binding']
        # Docker >=28 fixes older loopback publication semantics. Never expose a wildcard.
        version=self.docker('version','--format','{{.Server.Version}}',capture=True).strip()
        h.require(re.match(r'^\d+\.',version) and int(version.split('.')[0])>=28,'Gateway ingress requires Docker Engine >=28')
        with socket.socket() as sock: sock.bind((b['host'],0))
        h.require(h.read_private(self.host.root/'run-intent.json')=={'id':self.ident,'active':True},'Start private engine stack first')
        networks=[self.network(key) for key in NETWORKS]
        self.stop()
        self.stopped()
        try:
            self.docker('network','create','--driver','bridge','--subnet',b['subnet'],'--label',self.label,self.ingress,label='Create gateway ingress network')
            self.docker('create','--name',self.name,'--network',self.ingress,'--ip',b['address'],
                        '--publish',f"{b['host']}:{b['port']}:{b['port']}/tcp",'--restart','on-failure:5',
                        *self.common(environment(c,serving=True)),c['image'],'/app/Marb.Api.dll',label='Create canonical gateway')
            for net in networks: self.docker('network','connect',net,self.name,label='Connect private engine network')
            self.docker('start',self.name,label='Start canonical gateway')
            deadline=time.monotonic()+100
            while time.monotonic()<deadline:
                try:
                    if probe(self.root,c): return
                except (OSError,http.client.HTTPException): pass
                time.sleep(2)
            raise h.HostError('Gateway TLS/database readiness timed out')
        except BaseException:
            self.stop(); raise

    def stop(self):
        ident=self.owned_id('container',self.name)
        if ident:
            self.docker('stop','--time','40',ident,timeout=60,label='Stop gateway')
            self.docker('rm',ident,label='Remove gateway container')
        ident=self.owned_id('network',self.ingress)
        if ident: self.docker('network','rm',ident,label='Remove gateway ingress network')

    def status(self):
        c=self.config()
        if c['phase']!='ready': return False
        try: return probe(self.root,c)
        except (OSError,http.client.HTTPException): return False


def main():
    p=argparse.ArgumentParser(description=__doc__)
    actions=p.add_subparsers(dest='action',required=True)
    stage=actions.add_parser('stage')
    for name in ('origin','host-ip','subnet','address','runtime-image','gateway-zip','gateway-sha256','operator-zip','operator-sha256'):
        stage.add_argument('--'+name,required=True)
    actions.add_parser('provision').add_argument('--server-id')
    for name in ('bootstrap','bind-provider','revoke-provider','start','stop','status'): actions.add_parser(name)
    a=p.parse_args()
    try:
        h.require(os.geteuid()==0,'Local root required'); os.umask(0o077)
        root=h.directory('/etc/marb-linux',private=True)
        assets=h.directory(Path(__file__).absolute().parent/'services')
        with h.exclusive(root):
            host=h.Host(root,assets); host.validate(check_data=a.action!='stop')
            gateway=Gateway(host)
            if a.action=='stage': gateway.stage(a)
            elif a.action=='provision': gateway.provision(a.server_id)
            elif a.action in ('bootstrap','bind-provider','revoke-provider'): gateway.security(a.action)
            elif a.action=='status':
                ready=gateway.status(); print(json.dumps({'ready':ready})); return 0 if ready else 1
            else: getattr(gateway,a.action)()
        return 0
    except (h.HostError,OSError,ValueError,KeyError,TypeError,zipfile.BadZipFile,subprocess.SubprocessError) as exc:
        print('Marb gateway: '+(str(exc) if isinstance(exc,h.HostError) else type(exc).__name__),file=sys.stderr); return 1
    except KeyboardInterrupt: return 130


if __name__=='__main__': sys.exit(main())
