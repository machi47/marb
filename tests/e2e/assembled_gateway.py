"""Real Linux gateway process: protected local bootstrap, TLS, routes and restart.
No real household data, no provider success claim, no logging credentials.
"""
import argparse
import contextlib
import hashlib
import http.client
import json
import os
import pty
import re
import select
import errno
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
def serve(dll,private,output,label,env):
    with (output/f"gateway-{label}.log").open("wb") as log:
        proc=subprocess.Popen(["dotnet",str(dll)],cwd=private,env=env,stdout=log,stderr=subprocess.STDOUT)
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
    # Unique disposable database; migration/grants remain owner-maintained.
    password=secrets.token_hex(24)
    user="marb_runtime"
    sql=f"CREATE ROLE {user} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE;"
    result=subprocess.run(["docker","exec","-i",db.container,"psql","-v","ON_ERROR_STOP=1","-U","marb_ci","-d",db.database],
                          input=sql.encode(),stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,timeout=30)
    require(result.returncode==0,"Disposable runtime role creation failed")
    return f"Host=127.0.0.1;Port={db.port};Database={db.database};Username={user};Password={password};Timeout=3;Command Timeout=10"


def run_operator(dll, args, cwd, env, output, expect_success=True):
    result=subprocess.run(["dotnet",str(dll),*args],cwd=cwd,env=env,stdout=subprocess.PIPE,
                          stderr=subprocess.STDOUT,timeout=120)
    # Core operator emits sanitized messages and a non-secret server UUID.
    output.write_bytes(result.stdout)
    require((result.returncode==0)==expect_success,"Database operator unexpected exit")
    return result.stdout.decode("utf-8","replace")


def bootstrap_operator(dll, server_id, password, env, cwd):
    # Exercise the actual local interactive operator. No terminal transcript in artifacts.
    master,slave=pty.openpty()
    process=subprocess.Popen(["dotnet",str(dll),"bootstrap",server_id],stdin=slave,stdout=slave,
                             stderr=slave,cwd=cwd,env=env,start_new_session=True)
    os.close(slave)
    pending=bytearray()
    deadline=time.monotonic()+90
    def await_prompt(marker):
        while marker not in pending:
            if time.monotonic()>deadline:
                raise RuntimeError("Operator terminal timed out before expected prompt")
            if not select.select([master],[],[],.25)[0]:
                if process.poll() is not None:
                    raise RuntimeError("Operator exited before expected prompt")
                continue
            try: data=os.read(master,4096)
            except OSError as exc:
                if exc.errno==errno.EIO:
                    raise RuntimeError("Operator terminal closed before expected prompt") from None
                raise
            if not data: raise RuntimeError("Operator terminal closed")
            pending.extend(data)
            if len(pending)>65536: raise RuntimeError("Operator output exceeded bound")
        end=pending.index(marker)+len(marker)
        del pending[:end]
    try:
        for marker,answer in ((b"Type the full server UUID to confirm:",server_id),
                              (b"Household name:","Synthetic"),
                              (b"Administrator username:","owner"),
                              (b"Administrator display name:","Owner"),
                              (b"New password (at least 15 characters):",password),
                              (b"Confirm password:",password)):
            await_prompt(marker)
            # Console.ReadKey switches terminal input mode; wait for the prompt.
            time.sleep(.15)
            os.write(master,(answer+"\n").encode())
        await_prompt(b"Household created.")
        require(process.wait(timeout=20)==0,"Security bootstrap operator failed")
    finally:
        for i in range(len(pending)): pending[i]=0
        if process.poll() is None:
            process.kill();process.wait(timeout=10)
        os.close(master)


def main():
    p=argparse.ArgumentParser()
    p.add_argument("--root",type=Path,required=True)
    p.add_argument("--output",type=Path,required=True)
    a=p.parse_args()
    out=a.output.resolve()
    out.mkdir(parents=True,exist_ok=True)
    dll=a.root/"src/server/Marb.Api/bin/Release/net10.0/Marb.Api.dll"
    operator=a.root/"src/server/Marb.Modules.Identity/Operator/bin/Release/net10.0/marb-security.dll"
    require(operator.is_file(),"Canonical security operator not built")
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
        config=private/"appsettings.json"
        settings={"Marb":{"DisplayName":"Marb synthetic assembly",
            "Modules":{name:True for name in ("photos","files","media","imports","compression","networking","protection")},
            "Database":{"RuntimeConnectionFile":str(runtime),"MigrationConnectionFile":str(migration)},
            "Security":{"ProviderKeyRingPath":str(directory(private/"provider-keys")),
                "LocatorKeyRingPath":str(directory(private/"gateway-keys")),
                "KeyEncryptionCertificatePath":str(key),"KeyEncryptionPasswordFile":str(keypw)},
            "Ingress":{"Origin":f"https://127.0.0.1:{port}","Addresses":["127.0.0.1"],
                "CertificatePath":str(ingress),"PasswordFile":str(ingresspw)}}}
        put(config,json.dumps(settings))
        env={k:v for k,v in os.environ.items() if not k.lower().startswith(("marb__","connectionstrings__","aspnetcore_","dotnet_environment"))}
        env.update(ASPNETCORE_ENVIRONMENT="Production",DOTNET_ENVIRONMENT="Production")
        migrated=run_operator(dll,["db-migrate","--fresh"],private,env,out/"migration.log")
        match=re.search(r"Server ID: ([0-9a-fA-F-]{36})",migrated)
        require(match is not None,"Migration operator did not report canonical UUID")
        expected=match.group(1)
        run_operator(dll,["db-migrate","--fresh"],private,env,out/"migration-repeat.log",expect_success=False)
        run_operator(dll,["db-grants","--server-id",expected,"--runtime-role","marb_runtime"],private,env,out/"grants.log")
        password="Synthetic-"+secrets.token_hex(16)
        # Both the actual operator and serving process read the same protected
        # canonical configuration. Do not supply legacy inline DB overrides.
        settings["Marb"]["Database"]={"RuntimeConnectionFile":str(runtime),"RuntimeOnly":True,"ExpectedServerId":expected}
        settings["Marb"]["Ingress"]["ExpectedServerId"]=expected
        config.write_text(json.dumps(settings))
        migration.unlink()
        bootstrap_operator(operator,expected,password,env,private)
        print("PASS: canonical migration operator, fresh replay refusal, runtime grants and local interactive bootstrap using protected config",flush=True)
        client=Client(port,pem)
        with serve(dll,private,out,"initial",env) as proc:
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
            require(server_id==expected,"Served UUID differs from migration operator")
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
        with serve(dll,private,out,"restart",env) as proc:
            until_ready(client,proc,200)
            status,server=client.request("GET","/api/v1/server",token)
            require(status==200 and server["id"]==server_id,"Gateway restart changed identity/session")
            require(client.request("POST","/api/v1/auth/logout",token)[0]==204,"Logout failed")
            require(client.request("GET","/api/v1/server",token)[0]==401,"Revoked session accepted")
            print("PASS: persisted identity/session, logout revocation after gateway restart",flush=True)
    print("Development qualification only: no configured provider payload, physical host or production release.",flush=True)


if __name__=="__main__":
    main()
