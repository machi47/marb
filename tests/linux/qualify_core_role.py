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
STATE = re.compile(r'^\s*(?:psql:[^\r\n]*?:\s+)?(?:ERROR|FATAL):\s+([0-9A-Z]{5})\s*$', re.MULTILINE)
STAGE = re.compile(r'[a-zA-Z0-9_.:/-]{1,160}\Z')


def check(ok, message):
    if not ok:
        raise RuntimeError(message)


def sqlstate(stderr):
    # psql VERBOSITY=sqlstate; never return raw output, SQL, or connection data.
    states = set(STATE.findall(stderr))
    return next(iter(states)) if len(states) == 1 else 'unavailable'


def diagnostic(stage, result):
    check(STAGE.fullmatch(stage), 'Invalid diagnostic stage')
    return f'{stage}: exit={result.returncode}; SQLSTATE={sqlstate(result.stderr)}'


def docker(*args, input=None, timeout=60, allow_failure=False, stage=None):
    label = stage or 'docker:'+args[0]
    check(STAGE.fullmatch(label), 'Invalid diagnostic stage')
    try:
        result = subprocess.run([*DOCKER, *args], env=ENV, input=input, text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=timeout)
    except (OSError, subprocess.TimeoutExpired) as exc:
        raise RuntimeError(f'{label}: {type(exc).__name__}') from None
    if not allow_failure:
        check(result.returncode == 0, diagnostic(label, result))
    return result


def sql(container, statement, stage, migrator=False, allow_failure=False):
    password = 'MARB_DB_MIGRATOR_PASSWORD' if migrator else 'MARB_DB_PASSWORD'
    role = 'MARB_DB_MIGRATOR_ROLE' if migrator else 'MARB_DB_ROLE'
    cmd = (f'export PGPASSWORD="${password}"; '
           'export PGOPTIONS="-c statement_timeout=30000 -c lock_timeout=5000"; '
           f'exec psql -X -w -v ON_ERROR_STOP=1 -v VERBOSITY=sqlstate '
           f'-h 127.0.0.1 -U "${role}" -d "$POSTGRES_DB" -Atq -1 -f -')
    return docker('exec', '-i', container, 'sh', '-ec', cmd, input=statement,
                  stage=stage, allow_failure=allow_failure)


def expect_denied(result, stage):
    # A broken connection, syntax error or timeout is not authorization evidence.
    check(result.returncode != 0 and sqlstate(result.stderr) == '42501',
          'Expected permission denial: '+diagnostic(stage, result))


def qualify(pull=False, require_security=False):
    check(os.geteuid() == 0, 'Run this opt-in disposable container test as root')
    image = json.loads((REPO/'deployment/services/images.json').read_text())['images']['CORE_PG']
    check(re.fullmatch(r'sha256:[a-f0-9]{64}',image['digest']), 'Core DB image is not pinned')
    ref = image['tag'].rsplit(':',1)[0]+'@'+image['digest']
    paths = {schema:[REPO/p for p in files] for schema,files in SCHEMAS.items()}
    check(all(p.is_file() for p in paths['marb_core']), 'Assemble actual core migrations first')
    if require_security:
        check(all(p.is_file() for files in paths.values() for p in files),'Security migrations not assembled')
    if pull:
        docker('pull','--platform','linux/amd64',ref,timeout=1800,stage='image:pull')
    check(docker('image','inspect','--format','{{.Os}}/{{.Architecture}}',ref,stage='image:platform').stdout.strip() == 'linux/amd64','Wrong platform')
    name = 'marb-role-test-'+secrets.token_hex(12)
    label = 'io.marb.qualification='+name
    init = REPO/'deployment/services/init-core-role.sh'
    tested = []
    with tempfile.TemporaryDirectory(prefix='marb-db-role-') as temp:
        envfile = Path(temp)/'db.env'
        with os.fdopen(os.open(envfile, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600),'w') as out:
            out.write('POSTGRES_USER=postgres\nPOSTGRES_DB=marb_role_test\nMARB_DB_ROLE=marb\nMARB_DB_MIGRATOR_ROLE=marb_migrator\n'+
                      ''.join(k+'='+secrets.token_hex(32)+'\n' for k in ('POSTGRES_PASSWORD','MARB_DB_PASSWORD','MARB_DB_MIGRATOR_PASSWORD')))
        try:
            docker('create','--pull','never','--name',name,'--label',label,'--network','none',
                   '--platform','linux/amd64','--security-opt','no-new-privileges:true','--cap-drop','NET_RAW',
                   '--memory','768m','--pids-limit','256','--env-file',str(envfile),
                   '--mount',f'type=bind,source={init},target=/docker-entrypoint-initdb.d/10-marb-core-role.sh,readonly',ref,
                   stage='fixture:create')
            docker('start',name,stage='fixture:start')
            deadline = time.monotonic()+180
            while time.monotonic()<deadline:
                r = sql(name,'SELECT 1;','runtime:login',allow_failure=True)
                if r.returncode == 0 and r.stdout.strip() == '1':
                    break
                state = docker('inspect','--format','{{.State.Status}}',name,allow_failure=True,stage='fixture:status')
                if state.returncode == 0 and state.stdout.strip() in ('exited','dead'):
                    raise RuntimeError('Fixture exited during init; '+diagnostic('runtime:login',r))
                time.sleep(2)
            else:
                raise RuntimeError('Core DB initialization or runtime login failed; '+diagnostic('runtime:login',r))
            print('PASS: pinned image initialized; runtime login',flush=True)
            check(sql(name,"SELECT (NOT rolsuper AND NOT rolcreatedb AND NOT rolcreaterole AND NOT rolbypassrls)::text FROM pg_roles WHERE rolname=current_user;",'runtime:attributes').stdout.strip()=='true','Runtime role overprivileged')
            for schema, files in paths.items():
                if not all(p.is_file() for p in files):
                    continue
                for file in files:
                    stage = 'migration:'+schema+'/'+file.name
                    sql(name,file.read_text(),stage,migrator=True)
                    print('PASS: '+stage,flush=True)
                tested.append(schema)
                if schema != 'marb_core':
                    check(sql(name,f"SELECT NOT has_schema_privilege(current_user,'{schema}','USAGE') AND NOT has_schema_privilege(current_user,'{schema}','CREATE');",schema+':schema-denial').stdout.strip()=='t',f'{schema} unexpectedly granted to runtime')
                    check(sql(name,f"SELECT NOT EXISTS(SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='{schema}' AND c.relkind IN ('r','p') AND (has_table_privilege(current_user,c.oid,'SELECT') OR has_table_privilege(current_user,c.oid,'INSERT') OR has_table_privilege(current_user,c.oid,'UPDATE') OR has_table_privilege(current_user,c.oid,'DELETE') OR has_table_privilege(current_user,c.oid,'TRUNCATE')));",schema+':table-denial').stdout.strip()=='t',f'{schema} unsafe default privileges')
                    continue
                check(sql(name,f"SELECT has_schema_privilege(current_user,'{schema}','USAGE') AND NOT has_schema_privilege(current_user,'{schema}','CREATE');",'core:schema-acl').stdout.strip()=='t',f'{schema} schema privileges invalid')
                sql(name,f'CREATE TABLE {schema}.lane03_role_fixture(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, payload text NOT NULL);','core:fixture-table',migrator=True)
                for stage, statement, expected in (
                    ('insert',f"INSERT INTO {schema}.lane03_role_fixture(payload) VALUES ('synthetic') RETURNING id;",'1'),
                    ('update',f"UPDATE {schema}.lane03_role_fixture SET payload='verified' RETURNING payload;",'verified'),
                    ('select',f'SELECT payload FROM {schema}.lane03_role_fixture;','verified'),
                    ('delete',f'DELETE FROM {schema}.lane03_role_fixture RETURNING id;','1')):
                    check(sql(name,statement,'core:'+stage).stdout.strip()==expected,'Unexpected core fixture result: '+stage)
                for stage, statement in (
                    ('create',f'CREATE TABLE {schema}.forbidden(id int);'),
                    ('truncate',f'TRUNCATE {schema}.lane03_role_fixture;'),
                    ('drop',f'DROP TABLE {schema}.lane03_role_fixture;')):
                    expect_denied(sql(name,statement,'deny:'+stage,allow_failure=True),'deny:'+stage)
            check(sql(name,'SELECT count(*) FROM marb_core.server_identity;','core:actual-table').stdout.strip()=='0','Runtime cannot query actual core table')
            print('PASS: real isolated core-role initialization, core CRUD and security pre-grant denial: '+', '.join(tested))
        finally:
            owner = docker('inspect','--format','{{index .Config.Labels "io.marb.qualification"}}',name,allow_failure=True,stage='fixture:cleanup-check')
            if owner.returncode == 0:
                check(owner.stdout.strip()==name,'Unexpected fixture identity; refusing cleanup')
                docker('rm','-f','-v',name,stage='fixture:cleanup')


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
