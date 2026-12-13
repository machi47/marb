#!/usr/bin/env python3
"""Real, isolated PostgreSQL role/migration qualification; no household database."""
import argparse
import json
import os
from pathlib import Path
import re
import secrets
import subprocess
import sys
import tempfile
import time

REPO = Path(__file__).resolve().parents[2]
DOCKER = ['docker', '--host', 'unix:///var/run/docker.sock']
ENV = {'PATH':'/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin', 'HOME':str(Path.home()), 'LANG':'C.UTF-8', 'LC_ALL':'C.UTF-8'}
SCHEMAS = {
    'marb_core': ['src/server/Marb.Persistence/Migrations/001_core.sql', 'src/server/Marb.Persistence/Migrations/002_idempotency.sql'],
    'marb_identity': ['src/server/Marb.Modules.Identity/Migrations/001_identity.sql'],
    'marb_authorization': ['src/server/Marb.Modules.Authorization/Migrations/001_authorization.sql',
                           'src/server/Marb.Modules.Authorization/Migrations/002_provider_ownership.sql',
                           'src/server/Marb.Modules.Authorization/Migrations/003_canonical_accounts.sql'],
    'marb_quotas': ['src/server/Marb.Modules.Quotas/Migrations/001_quotas.sql'],
}


def check(ok, message):
    if not ok:
        raise RuntimeError(message)


def docker(*args, input=None, timeout=60, allow_failure=False):
    result = subprocess.run([*DOCKER, *args], env=ENV, input=input, text=True,
                            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=timeout)
    if not allow_failure:
        check(result.returncode == 0, f'Docker {args[0]} failed')
    return result


def sql(container, statement, migrator=False, allow_failure=False):
    cmd = ('export PGPASSWORD="$MARB_DB_MIGRATOR_PASSWORD"; exec psql -X -w -v ON_ERROR_STOP=1 '
           '-h 127.0.0.1 -U "$MARB_DB_MIGRATOR_ROLE" -d "$POSTGRES_DB" -Atq') if migrator else (
           'export PGPASSWORD="$MARB_DB_PASSWORD"; exec psql -X -w -v ON_ERROR_STOP=1 '
           '-h 127.0.0.1 -U "$MARB_DB_ROLE" -d "$POSTGRES_DB" -Atq')
    return docker('exec', '-i', container, 'sh', '-ec', cmd, input=statement, allow_failure=allow_failure)


def qualify(pull=False, require_security=False):
    check(os.geteuid() == 0, 'Run this opt-in disposable container test as root')
    image = json.loads((REPO/'deployment/services/images.json').read_text())['images']['CORE_PG']
    check(re.fullmatch(r'sha256:[a-f0-9]{64}',image['digest']), 'Core DB image is not pinned')
    ref = image['tag'].rsplit(':',1)[0]+'@'+image['digest']
    if pull:
        docker('pull','--platform','linux/amd64',ref,timeout=1800)
    check(docker('image','inspect','--format','{{.Os}}/{{.Architecture}}',ref).stdout.strip() == 'linux/amd64','Wrong platform')
    name = 'marb-role-test-'+secrets.token_hex(12)
    label = 'io.marb.qualification='+name
    init = REPO/'deployment/services/init-core-role.sh'
    paths = {schema:[REPO/p for p in files] for schema,files in SCHEMAS.items()}
    check(all(p.is_file() for p in paths['marb_core']), 'Assemble actual core migrations first')
    if require_security:
        check(all(p.is_file() for files in paths.values() for p in files),'Security migrations not assembled')
    tested = []
    with tempfile.TemporaryDirectory(prefix='marb-db-role-') as temp:
        envfile = Path(temp)/'db.env'
        envfile.write_text('POSTGRES_USER=postgres\nPOSTGRES_DB=marb_role_test\nMARB_DB_ROLE=marb\nMARB_DB_MIGRATOR_ROLE=marb_migrator\n'+
                           ''.join(k+'='+secrets.token_hex(32)+'\n' for k in ('POSTGRES_PASSWORD','MARB_DB_PASSWORD','MARB_DB_MIGRATOR_PASSWORD')))
        envfile.chmod(0o600)
        try:
            docker('create','--pull','never','--name',name,'--label',label,'--network','none',
                   '--platform','linux/amd64','--security-opt','no-new-privileges:true','--cap-drop','NET_RAW',
                   '--memory','768m','--pids-limit','256','--env-file',str(envfile),
                   '--mount',f'type=bind,source={init},target=/docker-entrypoint-initdb.d/10-marb-core-role.sh,readonly',ref)
            docker('start',name)
            deadline = time.monotonic()+180
            while time.monotonic()<deadline:
                r = sql(name,'SELECT 1;',allow_failure=True)
                if r.returncode == 0 and r.stdout.strip() == '1':
                    break
                time.sleep(2)
            else:
                raise RuntimeError('Core DB initialization or runtime login failed')
            check(sql(name,"SELECT (NOT rolsuper AND NOT rolcreatedb AND NOT rolcreaterole)::text FROM pg_roles WHERE rolname=current_user;").stdout.strip()=='true','Runtime role overprivileged')
            for schema, files in paths.items():
                if not all(p.is_file() for p in files):
                    continue
                for file in files:
                    sql(name,file.read_text(),migrator=True)
                tested.append(schema)
                if schema != 'marb_core':
                    # Lane 08 owns exact grants; broad defaults would make its
                    # GrantAsync precondition fail. Do not impersonate that operator.
                    check(sql(name,f"SELECT NOT has_schema_privilege(current_user,'{schema}','USAGE') AND NOT has_schema_privilege(current_user,'{schema}','CREATE');").stdout.strip()=='t',f'{schema} unexpectedly granted to runtime')
                    check(sql(name,f"SELECT NOT EXISTS(SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='{schema}' AND c.relkind IN ('r','p') AND (has_table_privilege(current_user,c.oid,'SELECT') OR has_table_privilege(current_user,c.oid,'INSERT') OR has_table_privilege(current_user,c.oid,'UPDATE') OR has_table_privilege(current_user,c.oid,'DELETE') OR has_table_privilege(current_user,c.oid,'TRUNCATE')));").stdout.strip()=='t',f'{schema} unsafe default privileges')
                    continue
                check(sql(name,f"SELECT has_schema_privilege(current_user,'{schema}','USAGE') AND NOT has_schema_privilege(current_user,'{schema}','CREATE');").stdout.strip()=='t',f'{schema} schema privileges invalid')
                sql(name,f'CREATE TABLE {schema}.lane03_role_fixture(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, payload text NOT NULL);',migrator=True)
                check(sql(name,f"INSERT INTO {schema}.lane03_role_fixture(payload) VALUES ('synthetic') RETURNING id;").stdout.strip()=='1',f'{schema} insert/sequence denied')
                check(sql(name,f"UPDATE {schema}.lane03_role_fixture SET payload='verified' RETURNING payload;").stdout.strip()=='verified',f'{schema} update denied')
                check(sql(name,f'SELECT payload FROM {schema}.lane03_role_fixture;').stdout.strip()=='verified',f'{schema} select denied')
                check(sql(name,f'DELETE FROM {schema}.lane03_role_fixture RETURNING id;').stdout.strip()=='1',f'{schema} delete denied')
                for denied in (f'CREATE TABLE {schema}.forbidden(id int);',f'TRUNCATE {schema}.lane03_role_fixture;',f'DROP TABLE {schema}.lane03_role_fixture;'):
                    check(sql(name,denied,allow_failure=True).returncode!=0,f'{schema} runtime DDL unexpectedly allowed')
            check(sql(name,'SELECT count(*) FROM marb_core.server_identity;').stdout.strip()=='0','Runtime cannot query actual core table')
            print('PASS: real isolated core-role initialization, core CRUD and security pre-grant denial: '+', '.join(tested))
        finally:
            # Unique label and name; never prune or remove an unrelated container.
            try:
                owner = docker('inspect','--format','{{index .Config.Labels "io.marb.qualification"}}',name,allow_failure=True)
                if owner.returncode == 0:
                    check(owner.stdout.strip()==name,'Unexpected fixture identity; refusing cleanup')
                    docker('rm','-f','-v',name)
            finally:
                envfile.unlink(missing_ok=True)


if __name__=='__main__':
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--disposable-container',action='store_true',required=True)
    p.add_argument('--pull',action='store_true')
    p.add_argument('--require-security',action='store_true')
    args=p.parse_args()
    try:
        qualify(args.pull,args.require_security)
    except (RuntimeError,OSError,ValueError,KeyError,subprocess.SubprocessError) as exc:
        print('Role qualification failed: '+(str(exc) if isinstance(exc,RuntimeError) else type(exc).__name__),file=sys.stderr)
        sys.exit(1)
