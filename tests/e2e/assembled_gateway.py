"""Real Linux gateway process: protected local bootstrap, TLS, routes and restart.
No real household data, no provider success claim, no logging credentials.
"""
import argparse
import contextlib
import hashlib
import http.client
import json
import os
from pathlib import Path
import secrets
import socket
import ssl
import subprocess
import sys
import tempfile
import time

ROOT=Path(__file__).resolve().parents[2]
sys.path.insert(0,str(ROOT/"build"))
from postgres_fixture import PostgresFixture


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def put(path,data):
    if isinstance(data,str):
        data=data.encode()
    with os.fdopen(os.open(path,os.O_WRONLY|os.O_CREAT|os.O_EXCL,0o600),"wb") as f:
        f.write(data)


def directory(path):
    path.mkdir(mode=0o700)
    return path


def certificate(root,name):
    pem=root/(name+".pem")
    key=root/(name+".key")
    pfx=root/(name+".pfx")
    password=root/(name+"-password")
    put(password,secrets.token_hex(32))
    subprocess.run(["openssl","req","-x509","-newkey","rsa:2048","-nodes","-days","2",
                    "-subj","/CN=Marb synthetic fixture","-addext","subjectAltName=IP:127.0.0.1",
                    "-keyout",str(key),"-out",str(pem)],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,
                   check=True,timeout=30)
    subprocess.run(["openssl","pkcs12","-export","-inkey",str(key),"-in",str(pem),"-out",str(pfx),
                    "-passout","file:"+str(password)],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,
                   check=True,timeout=30)
    for p in (key,pem,pfx):
        p.chmod(0o600)
    return pem,pfx,password


def reserve_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1",0))
        return sock.getsockname()[1]


class Client:
    def __init__(self,port,pem):
        self.port=port
        self.context=ssl.create_default_context(cafile=str(pem))
        self.pin=hashlib.sha256(ssl.PEM_cert_to_DER_cert(pem.read_text())).hexdigest()

    def request(self,method,path,token=None,body=None,headers=None):
        connection=http.client.HTTPSConnection("127.0.0.1",self.port,context=self.context,timeout=5)
        try:
            connection.connect()
            require(hashlib.sha256(connection.sock.getpeercert(binary_form=True)).hexdigest()==self.pin,
                    "Incorrect TLS leaf before request")
            h={"Accept":"application/json",**(headers or {})}
            if token:
                h["Authorization"]="Bearer "+token
            data=None
            if body is not None:
                h["Content-Type"]="application/json"
                data=json.dumps(body).encode()
            connection.request(method,path,data,h)
            response=connection.getresponse()
            payload=response.read(2*1024*1024+1)
            require(len(payload)<=2*1024*1024,"Response exceeded fixture bound")
            return response.status,json.loads(payload) if payload else None
        finally:
            connection.close()


def until_ready(client,process,expected,budget=60):
    deadline=time.monotonic()+budget
    last=None
    while time.monotonic()<deadline:
        require(process.poll() is None,"Gateway exited")
        try:
            status,_=client.request("GET","/health/ready")
            last=status
            if status==expected:
                return
        except (OSError,http.client.HTTPException,ValueError) as e:
            last=type(e).__name__
        time.sleep(.5)
    raise RuntimeError(f"Readiness expected {expected}, last {last}")


@contextlib.contextmanager
def serve(dll,config,output,label):
    with (output/f"gateway-{label}.log").open("wb") as log:
        proc=subprocess.Popen(["dotnet",str(dll),"serve",str(config)],stdout=log,stderr=subprocess.STDOUT)
        try:
            yield proc
        finally:
            proc.terminate()
            try:
                proc.wait(timeout=20)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait(timeout=10)


def roles(db):
    # Only this unique, disposable CI database. Runtime is non-superuser and no DDL.
    password=secrets.token_hex(24)
    user="marb_runtime"
    db.docker("exec",db.container,"psql","-v","ON_ERROR_STOP=1","-U","marb_ci","-d",db.database,
              "-c",f"CREATE ROLE {user} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE;")
    # Precreate schemas under migration owner with explicit default runtime grants.
    for schema in ("marb_core","marb_identity","marb_authorization","marb_quotas"):
        statement=f"""
        CREATE SCHEMA IF NOT EXISTS {schema} AUTHORIZATION marb_ci;
        GRANT USAGE ON SCHEMA {schema} TO {user};
        ALTER DEFAULT PRIVILEGES FOR ROLE marb_ci IN SCHEMA {schema}
            GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO {user};
        ALTER DEFAULT PRIVILEGES FOR ROLE marb_ci IN SCHEMA {schema}
            GRANT USAGE, SELECT ON SEQUENCES TO {user};
        """
        db.docker("exec",db.container,"psql","-v","ON_ERROR_STOP=1","-U","marb_ci","-d",db.database,"-c",statement)
    # Prevent runtime from creating objects in public schema.
    db.docker("exec",db.container,"psql","-v","ON_ERROR_STOP=1","-U","marb_ci","-d",db.database,
              "-c","REVOKE CREATE ON SCHEMA public FROM PUBLIC;")
    return f"Host=127.0.0.1;Port={db.port};Database={db.database};Username={user};Password={password};Timeout=3;Command Timeout=10"


def main():
    p=argparse.ArgumentParser()
    p.add_argument("--root",type=Path,required=True)
    p.add_argument("--output",type=Path,required=True)
    a=p.parse_args()
    out=a.output.resolve()
    out.mkdir(parents=True,exist_ok=True)
    dll=a.root/"build/gateway/bin/Release/net10.0/Marb.Gateway.dll"
    require(dll.is_file(),"Composed gateway not built")
    with tempfile.TemporaryDirectory(prefix="marb-assembly-secrets-") as tmp, PostgresFixture("marb_e2e_test_assembly") as db:
        private=Path(tmp)
        private.chmod(0o700)
        pem,ingress,ingresspw=certificate(private,"ingress")
        _,key,keypw=certificate(private,"key-encryption")
        runtime=private/"runtime-db"
        migration=private/"migration-db"
        put(runtime,roles(db))
        put(migration,db.connection)
        port=reserve_port()
        config=private/"config.json"
        settings={"origin":f"https://127.0.0.1:{port}","listenAddresses":["127.0.0.1"],"expectedServerId":None,
                  "ingressPfx":str(ingress),"ingressPasswordFile":str(ingresspw),
                  "keyEncryptionPfx":str(key),"keyEncryptionPasswordFile":str(keypw),
                  "gatewayKeyDirectory":str(directory(private/"gateway-keys")),
                  "providerKeyDirectory":str(directory(private/"provider-keys")),
                  "runtimeConnectionFile":str(runtime),"migrationConnectionFile":str(migration),
                  "settings":{"Marb:DisplayName":"Marb synthetic assembly"}}
        put(config,json.dumps(settings))
        password="Synthetic-"+secrets.token_hex(16)
        bootstrap=private/"bootstrap.json"
        recovery=private/"recovery.json"
        put(bootstrap,json.dumps({"householdName":"Synthetic","username":"owner","displayName":"Owner","password":password}))
        with (out/"bootstrap.log").open("wb") as log:
            subprocess.run(["dotnet",str(dll),"bootstrap",str(config),str(bootstrap),str(recovery)],
                           stdout=log,stderr=subprocess.STDOUT,check=True,timeout=90)
        require(recovery.stat().st_mode&0o777==0o600,"Recovery file not private")
        result=json.loads(recovery.read_text())
        require(bool(result.get("recoveryCode")),"No recovery output")
        recovery_hash=hashlib.sha256(recovery.read_bytes()).digest()
        again=subprocess.run(["dotnet",str(dll),"bootstrap",str(config),str(bootstrap),str(recovery)],
                             stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,timeout=90)
        require(again.returncode!=0 and hashlib.sha256(recovery.read_bytes()).digest()==recovery_hash,
                "Bootstrap overwrite not rejected")
        print("PASS: local protected bootstrap, recovery file, repeat refusal",flush=True)
        client=Client(port,pem)
        with serve(dll,config,out,"initial") as proc:
            until_ready(client,proc,200)
            for path in ("/api/v1/server","/api/v1/network","/api/v1/quotas","/api/v1/photos/assets",
                         "/api/v1/files","/api/v1/media/libraries","/api/v1/compression/capabilities","/api/v1/backups/status"):
                require(client.request("GET",path)[0]==401,"Missing protected route or anonymous denial: "+path)
            status,session=client.request("POST","/api/v1/auth/login",body={"username":"owner","password":password,"deviceName":"Fixture"})
            require(status==200 and isinstance(session.get("accessToken"),str),"Actual login failed")
            token=session["accessToken"]
            status,server=client.request("GET","/api/v1/server",token)
            require(status==200 and server.get("id"),"Canonical server unavailable")
            server_id=server["id"]
            status,network=client.request("GET","/api/v1/network",token)
            require(status==200 and network.get("serverId")==server_id and network.get("fingerprint")==client.pin,
                    "Network identity/pin mismatch")
            require(client.request("GET","/api/v1/auth/me",token)[0]==200,"Authenticated identity unavailable")
            status,caps=client.request("GET","/api/v1/capabilities",token)
            require(status==200 and isinstance(caps,list),"Capability inventory unavailable")
            require(client.request("POST","/api/v1/auth/bootstrap",token,{})[0]==404,"Public bootstrap exposed")
            for path in ("/api/v1/photos/assets","/api/v1/files","/api/v1/media/libraries"):
                require(client.request("GET",path,token)[0] in (403,503),"Unconfigured provider did not fail closed: "+path)
            print("PASS: explicit module route inventory, real TLS login, canonical identity and fail-closed providers",flush=True)
            db.stop()
            until_ready(client,proc,503,30)
            db.start()
            until_ready(client,proc,200)
            print("PASS: composed gateway real PostgreSQL outage/recovery",flush=True)
        with serve(dll,config,out,"restart") as proc:
            until_ready(client,proc,200)
            status,server=client.request("GET","/api/v1/server",token)
            require(status==200 and server["id"]==server_id,"Gateway restart changed identity/session")
            require(client.request("POST","/api/v1/auth/logout",token)[0]==204,"Logout failed")
            require(client.request("GET","/api/v1/server",token)[0]==401,"Revoked session accepted")
            print("PASS: persisted identity/session, logout revocation after gateway restart",flush=True)
    print("Development qualification only: no configured provider payload, physical host or production release.",flush=True)


if __name__=="__main__":
    main()
