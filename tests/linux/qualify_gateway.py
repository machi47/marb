#!/usr/bin/env python3
"""Opt-in, disposable Docker qualification of the actual Linux gateway launcher.
Only the real core database is populated; other engine API networks are empty.
No production install, provider-payload success or physical-host claim.
"""
import argparse
import http.client
import json
import os
from pathlib import Path
import secrets
import socket
import ssl
import sys
import tempfile
import time

REPO=Path(__file__).resolve().parents[2]
sys.path.insert(0,str(REPO/'src/host/Marb.Host.Linux'))
import gateway as g
import host as h


class FixtureHost:
    """Test-only project and credentials. All Docker actions are real."""
    def __init__(self,root):
        self.root=root
        self.config={'id':secrets.token_hex(16),'data':str(root/'data')}
        Path(self.config['data']).mkdir(mode=0o700)
        self.project='marb-'+self.config['id']
        self.passwords={k:secrets.token_hex(32) for k in ('CORE_ADMIN','CORE_PASSWORD','CORE_MIGRATOR_PASSWORD')}
        h.save(root/'run-intent.json',{'id':self.config['id'],'active':True})

    def validate(self,check_data=True):
        return self.passwords.copy()

    def docker(self,*args,**kw):
        return h.run([*h.DOCKER,*args],**kw)


def require(ok,message):
    if not ok: raise RuntimeError(message)


def until(check,expected,timeout=90):
    deadline=time.monotonic()+timeout
    while time.monotonic()<deadline:
        try:
            if check()==expected: return
        except (h.HostError,OSError,http.client.HTTPException): pass
        time.sleep(2)
    raise RuntimeError('Readiness transition not observed')


def reserve_port():
    with socket.socket() as s:
        s.bind(('127.0.0.1',0)); return s.getsockname()[1]


def sql(host,db,statement):
    cmd='export PGPASSWORD="$MARB_DB_PASSWORD"; exec psql -X -w -h 127.0.0.1 -U "$MARB_DB_ROLE" -d "$POSTGRES_DB" -Atq -v ON_ERROR_STOP=1 -c "$1"'
    # Only fixed synthetic test SQL, no credentials in argv or output.
    return host.docker('exec',db,'sh','-ec',cmd,'sh',statement,capture=True,label='Runtime role qualification').strip()


def inspect(host,kind,name):
    return json.loads(host.docker(kind,'inspect',name,capture=True,label='Inspect fixture boundary'))[0]


def request(gateway,c,path):
    ctx=ssl.create_default_context(cafile=str(gateway.root/'runtime-secret/ingress.pem'))
    conn=http.client.HTTPSConnection('127.0.0.1',c['binding']['port'],context=ctx,timeout=5)
    try:
        conn.connect()
        require(g.hashlib.sha256(conn.sock.getpeercert(binary_form=True)).hexdigest()==c['pin'],'Unexpected fixture TLS leaf')
        conn.request('GET',path); return conn.getresponse().status
    finally: conn.close()


def qualify(args):
    require(os.geteuid()==0,'Root on a disposable Linux Docker host required')
    os.umask(0o077)
    with tempfile.TemporaryDirectory(prefix='marb-gateway-qualification-',dir='/root') as temp:
        host=FixtureHost(Path(temp)); gateway=g.Gateway(host); ident=host.config['id']
        db=host.project+'-qualification-db'; label='io.marb.qualification='+ident
        networks=[]; db_created=False
        try:
            image=json.loads((REPO/'deployment/services/images.json').read_text())['images']['CORE_PG']
            ref=h.pinned_ref(image['tag'],image['digest'])
            host.docker('pull','--platform','linux/amd64',ref,timeout=1800,label='Pull pinned core DB')
            for key in g.NETWORKS:
                name=host.project+'_'+key
                host.docker('network','create','--internal','--driver','bridge','--label',label,
                            '--label','io.marb.installation='+ident,'--label','com.docker.compose.project='+host.project,
                            '--label','com.docker.compose.network='+key,name,label='Create isolated fixture network')
                networks.append(name)
            envfile=host.root/'db.env'
            h.atomic_write(envfile,'POSTGRES_USER=postgres\nPOSTGRES_DB=marb\nMARB_DB_ROLE=marb\nMARB_DB_MIGRATOR_ROLE=marb_migrator\n'+
                           'POSTGRES_PASSWORD='+host.passwords['CORE_ADMIN']+'\nMARB_DB_PASSWORD='+host.passwords['CORE_PASSWORD']+'\nMARB_DB_MIGRATOR_PASSWORD='+host.passwords['CORE_MIGRATOR_PASSWORD']+'\n')
            init=REPO/'deployment/services/init-core-role.sh'
            host.docker('create','--pull','never','--name',db,'--label',label,'--network',networks[0],
                        '--network-alias','core-db','--env-file',str(envfile),'--memory','768m','--pids-limit','256',
                        '--mount',f'type=bind,source={init},target=/docker-entrypoint-initdb.d/10-marb-core-role.sh,readonly',ref,
                        label='Create fresh core DB fixture')
            db_created=True
            host.docker('start',db,label='Start pinned core DB fixture')
            until(lambda:sql(host,db,'SELECT 1;'),'1',180)
            require(sql(host,db,"SELECT to_regnamespace('marb_core') IS NULL;")=='t','Fresh operator precondition failed')
            port=reserve_port(); args.origin=f'https://127.0.0.1:{port}'; args.host_ip='127.0.0.1'
            gateway.stage(args); gateway.provision(); c=gateway.config(); server=c['serverId']
            require(c['phase']=='ready','Canonical provisioning failed')
            require(sql(host,db,'SELECT id FROM marb_core.server_identity WHERE singleton=true;')==server,'Actual runtime UUID differs')
            require(sql(host,db,"SELECT NOT has_table_privilege(current_user,'marb_core.server_identity','UPDATE') AND NOT has_table_privilege(current_user,'marb_core.jobs','DELETE') AND NOT has_table_privilege(current_user,'marb_identity.audit','UPDATE');")=='t','Excess runtime grants')
            gateway.provision(); require(gateway.config()['serverId']==server,'Idempotent provisioning changed UUID')
            print('PASS: actual non-superuser canonical migration, exact grants and UUID-fenced replay',flush=True)
            gateway.start(); require(gateway.status(),'Actual gateway did not become ready')
            obj=inspect(host,'container',gateway.name); cfg=obj['HostConfig']
            require(obj['Config']['User']==f'{g.UID}:{g.UID}' and cfg['ReadonlyRootfs'] and not cfg['Privileged'],'Unsafe runtime container')
            require(set(obj['NetworkSettings']['Networks'])==set(networks+[gateway.ingress]),'Unexpected gateway network')
            require(set(cfg['PortBindings'])=={f'{port}/tcp'} and cfg['PortBindings'][f'{port}/tcp']==[{'HostIp':'127.0.0.1','HostPort':str(port)}],'Unexpected ingress publication')
            require(not inspect(host,'container',db)['HostConfig']['PortBindings'],'Core DB port published')
            require(all(m['Destination'] not in ('/marb/migrate','/var/run/docker.sock') for m in obj['Mounts']) and
                    not any('MigrationConnection' in e or 'ConnectionStrings__MarbMigrations' in e for e in obj['Config']['Env']),'Migration authority leaked to serving container')
            require(request(gateway,c,'/api/v1/server')==401 and request(gateway,c,'/api/v1/photos/assets')==401,'Missing protected routes or anonymous denial')
            print('PASS: actual gateway TLS, private networks, runtime-only mounts and anonymous denial',flush=True)
            host.docker('stop',db,timeout=60,label='Stop disposable DB fixture')
            until(gateway.status,False)
            host.docker('start',db,label='Restart disposable DB fixture')
            until(gateway.status,True)
            gateway.stop(); gateway.start(); require(gateway.config()['serverId']==server and gateway.status(),'Gateway restart failed')
            print('PASS: actual database interruption recovery and gateway restart with retained identity',flush=True)
        finally:
            # Only unique, explicitly owned disposable objects are removed.
            gateway.stop()
            if db_created:
                require(inspect(host,'container',db)['Config']['Labels'].get('io.marb.qualification')==ident,'Fixture DB ownership changed')
                host.docker('rm','-f','-v',db,label='Remove disposable DB fixture')
            for name in reversed(networks):
                require(inspect(host,'network',name)['Labels'].get('io.marb.qualification')==ident,'Fixture network ownership changed')
                host.docker('network','rm',name,label='Remove disposable fixture network')


if __name__=='__main__':
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--disposable-container',action='store_true',required=True)
    for name in ('subnet','address','runtime-image','gateway-zip','gateway-sha256','operator-zip','operator-sha256'):
        p.add_argument('--'+name,required=True)
    try: qualify(p.parse_args())
    except (h.HostError,RuntimeError,OSError,ValueError,KeyError,TypeError) as exc:
        print('Gateway qualification failed: '+(str(exc) if isinstance(exc,(h.HostError,RuntimeError)) else type(exc).__name__),file=sys.stderr)
        sys.exit(1)
