"""Canonical gateway + real pinned Nextcloud integration on disposable hosted CI.

No production credentials, no mock Marb identity/authorization/quota, no TLS bypass.
Only the synthetic fixture's own labeled containers and volumes can be removed.
The baseline helper is test-only and must never be packaged.
"""
import argparse
import base64
import contextlib
import errno
import hashlib
import http.client
import ipaddress
import json
import os
from pathlib import Path
import pty
import re
import secrets
import select
import ssl
import subprocess
import sys
import tempfile
import time
import urllib.parse
import uuid
import xml.etree.ElementTree as ET

from assembled_gateway import (Client, certificate, directory, put, reserve_port, roles,
                               run_operator, serve, until_ready, require, PostgresFixture)
ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "build"))
from provider_diagnostics import category, image_ref
from candidate_review import write_json

MAX_BODY = 4 * 1024 * 1024
USERNAME = re.compile(r"^marb-test-(owner|member)$")


def command(args, label, timeout=90, env=None, input=None):
    result = subprocess.run(args, input=input, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                            env=env, timeout=timeout, check=False)
    if result.returncode:
        raise RuntimeError(label + ": exit=" + str(result.returncode) + "; " +
                           category(result.stderr.decode("utf-8", "replace")))
    return result.stdout.decode("utf-8", "replace").strip()


def internal_provider_address(network_data, containers, fixture, network_name, web_name):
    """Accept only the expected disposable internal bridge and its two owned members."""
    require(isinstance(network_data, list) and len(network_data)==1 and isinstance(containers,list) and len(containers)==2,
            "Unexpected network inspection shape")
    net=network_data[0]
    require(net.get("Name")==network_name and net.get("Driver")=="bridge" and net.get("Internal") is True
            and net.get("Labels",{}).get("org.marb.files-fixture")==fixture,"Provider network isolation mismatch")
    members=net.get("Containers") or {}
    require(set(members)=={c.get("Id") for c in containers},"Unexpected provider network membership")
    subnets=[ipaddress.ip_network(v["Subnet"],strict=False) for v in net.get("IPAM",{}).get("Config",[]) if v.get("Subnet")]
    private=tuple(ipaddress.ip_network(v) for v in ("10.0.0.0/8","172.16.0.0/12","192.168.0.0/16"))
    expected={fixture+"-db",web_name}
    addresses={}
    for c in containers:
        name=c.get("Name","").lstrip("/")
        attached=c.get("NetworkSettings",{}).get("Networks") or {}
        require(name in expected and name not in addresses and c.get("State",{}).get("Running") is True
                and c.get("Config",{}).get("Labels",{}).get("org.marb.files-fixture")==fixture
                and set(attached)=={network_name} and not (c.get("HostConfig",{}).get("PortBindings") or {})
                and not any((c.get("NetworkSettings",{}).get("Ports") or {}).values()),"Provider container isolation mismatch")
        ep=attached[network_name]
        addr=ipaddress.IPv4Address(ep["IPAddress"])
        require(any(addr in v for v in private) and any(addr in v for v in subnets if v.version==4)
                and ipaddress.IPv4Interface(members[c["Id"]]["IPv4Address"]).ip==addr
                and ep.get("NetworkID")==net.get("Id") and not ep.get("Gateway"),"Provider address proof mismatch")
        addresses[name]=str(addr)
    require(set(addresses)==expected,"Missing expected provider members")
    return addresses[web_name]


class Nextcloud:
    def __init__(self, work):
        self.manifest = json.loads((work / "deployment/services/images.json").read_text())
        self.name = "marb-files-ci-" + secrets.token_hex(10)
        self.label = "org.marb.files-fixture=" + self.name
        self.network = self.name + "-network"
        self.db = self.name + "-db"
        self.web = self.name + "-web"
        self.volumes = [self.name + "-db-data", self.name + "-html"]
        self.port = 80
        self.address = None
        self.db_password = secrets.token_hex(24)
        self.admin_password = secrets.token_hex(24)
        self.created = []

    def docker(self, args, label, timeout=90, env=None):
        return command(["docker", *args], label, timeout, env)

    def __enter__(self):
        try:
            for key in ("PG", "FILES"):
                ref = image_ref(self.manifest, key)
                self.docker(["pull", "--platform", "linux/amd64", ref], key + ":pull", 600)
                actual = self.docker(["image", "inspect", "--format", "{{.Os}}/{{.Architecture}}|{{.Id}}", ref],
                                     key + ":identity")
                require(re.fullmatch(r"linux/amd64\|sha256:[a-f0-9]{64}", actual), "Wrong provider image platform")
                print("PASS: pinned " + key + " image " + actual, flush=True)
            self.docker(["network", "create", "--internal", "--label", self.label, self.network], "network:create")
            self.created.append(("network", self.network))
            for volume in self.volumes:
                self.docker(["volume", "create", "--label", self.label, volume], "volume:create")
                self.created.append(("volume", volume))
            self.docker(["run", "--detach", "--name", self.db, "--label", self.label,
                         "--network", self.network, "--network-alias", "nextcloud-db", "--pull", "never",
                         "--security-opt", "no-new-privileges", "--pids-limit", "256", "--memory", "768m",
                         "--env", "POSTGRES_DB=nextcloud", "--env", "POSTGRES_USER=nextcloud",
                         "--env", "POSTGRES_PASSWORD", "--mount",
                         f"type=volume,source={self.volumes[0]},target=/var/lib/postgresql/data",
                         image_ref(self.manifest, "PG")], "nextcloud-db:start", env={
                             **os.environ, "POSTGRES_PASSWORD": self.db_password})
            self.created.append(("container", self.db))
            deadline = time.monotonic() + 90
            while True:
                result = subprocess.run(["docker", "exec", self.db, "pg_isready", "-h", "127.0.0.1", "-U", "nextcloud", "-d", "nextcloud"],
                                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=5)
                if result.returncode == 0:
                    break
                require(time.monotonic() < deadline, "Nextcloud DB readiness timed out")
                time.sleep(1)
            self.docker(["run", "--detach", "--name", self.web, "--label", self.label,
                         "--network", self.network, "--pull", "never",
                         "--security-opt", "no-new-privileges", "--pids-limit", "512", "--memory", "2g",
                         "--env", "POSTGRES_HOST=nextcloud-db", "--env", "POSTGRES_DB=nextcloud",
                         "--env", "POSTGRES_USER=nextcloud", "--env", "POSTGRES_PASSWORD",
                         "--env", "NEXTCLOUD_ADMIN_USER=fixtureadmin", "--env", "NEXTCLOUD_ADMIN_PASSWORD",
                         "--env", "NEXTCLOUD_TRUSTED_DOMAINS=127.0.0.1",
                         "--mount", f"type=volume,source={self.volumes[1]},target=/var/www/html",
                         image_ref(self.manifest, "FILES")], "nextcloud:start", 180, env={
                             **os.environ, "POSTGRES_PASSWORD": self.db_password,
                             "NEXTCLOUD_ADMIN_PASSWORD": self.admin_password})
            self.created.append(("container", self.web))
            # Docker does not publish ports on an internal-only bridge.
            # Verify the exact two owned members and use the inspected private
            # address directly from this disposable Linux host, without a second network.
            network = json.loads(self.docker(["network", "inspect", self.network], "nextcloud:network-proof"))
            containers = json.loads(self.docker(["container", "inspect", self.db, self.web], "nextcloud:container-proof"))
            self.address = internal_provider_address(network, containers, self.name, self.network, self.web)
            print("PASS: owned two-container internal bridge, no published ports or external gateway", flush=True)
            deadline = time.monotonic() + 240
            while True:
                try:
                    status, _, data = self.request("GET", "/status.php")
                    if status == 200:
                        info = json.loads(data)
                        if info.get("installed") is True and not info.get("maintenance") and not info.get("needsDbUpgrade"):
                            require(info.get("versionstring") == "33.0.12", "Nextcloud version differs from adapter pin")
                            break
                except (OSError, http.client.HTTPException, ValueError):
                    pass
                require(time.monotonic() < deadline, "Nextcloud initialization timed out")
                time.sleep(2)
            self.occ(["config:system:set", "trusted_domains", "1", "--value="+self.address])
            self.occ(["config:system:set", "skeletondirectory", "--value="])
            print("PASS: actual pinned Nextcloud initialized", flush=True)
            return self
        except BaseException:
            self.cleanup()
            raise

    def occ(self, args, password=None):
        cmd = ["exec", "--user", "www-data"]
        env = dict(os.environ)
        if password is not None:
            cmd += ["--env", "OC_PASS"]
            env["OC_PASS"] = password
        return self.docker([*cmd, self.web, "php", "occ", *args], "nextcloud:occ", 120, env)

    def add_user(self, username):
        require(USERNAME.fullmatch(username), "Invalid synthetic account")
        password = secrets.token_hex(24)
        self.occ(["user:add", "--password-from-env", "--display-name", "Marb fixture", username], password)
        return password

    def request(self, method, path, user=None, password=None, body=None, headers=None):
        require(path.startswith("/") and not path.startswith("//"), "Invalid fixture path")
        require(self.address is not None, "Private provider address not qualified")
        connection = http.client.HTTPConnection(self.address, self.port, timeout=20)
        try:
            h = {"Accept-Encoding": "identity", "Host": self.address if user else "127.0.0.1", **(headers or {})}
            if user:
                h["Authorization"] = "Basic " + base64.b64encode((user+":"+password).encode()).decode()
            connection.request(method, path, body=body, headers=h)
            response = connection.getresponse()
            data = response.read(MAX_BODY+1)
            require(len(data) <= MAX_BODY, "Provider response exceeds fixture limit")
            return response.status, dict(response.getheaders()), data
        finally:
            connection.close()

    def empty_account(self, user, password):
        path = f"/remote.php/dav/files/{user}/"
        status, _, data = self.request("PROPFIND", path, user, password,
                                      b'<?xml version="1.0"?><propfind xmlns="DAV:"><prop><resourcetype/><getcontentlength/></prop></propfind>',
                                      {"Depth": "1", "Content-Type": "application/xml"})
        require(status == 207, "Provider account enumeration failed")
        tree = ET.fromstring(data)
        require(len(tree.findall("{DAV:}response")) == 1, "Fresh provider account is not empty")
        # Independent actual provider payload directory check including hidden
        # versions, trash and upload staging. No metadata/schema writes.
        require(USERNAME.fullmatch(user), "Unexpected account")
        script = """$u=$argv[1];$root='/var/www/html/data/'.$u;
        foreach(['files','files_versions','files_trashbin','uploads'] as $part){
            $p=$root.'/'.$part;
            if(!is_dir($p))continue;
            $it=new RecursiveIteratorIterator(new RecursiveDirectoryIterator($p,FilesystemIterator::SKIP_DOTS));
            foreach($it as $entry){if($entry->isLink()||$entry->isFile()){exit(9);}}
        } echo 'empty';"""
        value = self.docker(["exec", "--user", "www-data", self.web, "php", "-r", script, user],
                            "nextcloud:actual-empty-payload")
        require(value == "empty", "Provider payload coverage not empty")

    def volume_root(self, spool):
        # Prove the test locations use the same actual mounted filesystem.
        root = command(["findmnt", "-n", "-o", "TARGET", "-T", str(spool)], "fixture:volume")
        require(Path(root).is_absolute(), "Missing volume root")
        wanted = command(["stat", "-c", "%d", root], "fixture:volume-device")
        require(command(["stat", "-c", "%d", str(spool)], "fixture:spool-device") == wanted,
                "Spool not on measured volume")
        for volume in self.volumes:
            mount = self.docker(["volume", "inspect", "--format", "{{.Mountpoint}}", volume], "fixture:mount")
            require(Path(mount).is_absolute(), "Missing volume mount")
            require(command(["sudo", "-n", "stat", "-c", "%d", mount], "fixture:provider-device") == wanted,
                    "Provider volume not on measured volume")
        return root

    def cleanup(self):
        # Unique labels are verified before every removal; no prune, no other data.
        errors = []
        for kind, name in reversed(self.created):
            try:
                if kind == "container":
                    label = self.docker(["inspect", "--format", '{{index .Config.Labels "org.marb.files-fixture"}}', name],
                                        "cleanup:container-check")
                    require(label == self.name, "Container label mismatch")
                    self.docker(["rm", "-f", name], "cleanup:container")
                else:
                    label = self.docker([kind, "inspect", "--format", '{{index .Labels "org.marb.files-fixture"}}', name],
                                        "cleanup:resource-check")
                    require(label == self.name, "Resource label mismatch")
                    self.docker([kind, "rm", name], "cleanup:resource")
            except (RuntimeError, OSError, subprocess.SubprocessError) as exc:
                errors.append(kind)
        self.created.clear()
        if errors:
            raise RuntimeError("Fixture cleanup incomplete: " + ",".join(errors))

    def __exit__(self, *args):
        self.cleanup()


def interactive(dll, operation, server, prompts, env, cwd):
    """Run the actual local security operator in a private PTY; no transcript."""
    master, slave = pty.openpty()
    proc = subprocess.Popen(["dotnet", str(dll), operation, server], stdin=slave, stdout=slave,
                            stderr=slave, cwd=cwd, env=env, start_new_session=True)
    os.close(slave)
    pending = bytearray()
    deadline = time.monotonic() + 90
    def await_marker(marker):
        while marker not in pending:
            require(time.monotonic() < deadline, "Operator prompt timed out")
            if not select.select([master], [], [], .25)[0]:
                require(proc.poll() is None, "Operator exited before expected prompt")
                continue
            try:
                data = os.read(master, 4096)
            except OSError as e:
                if e.errno == errno.EIO:
                    raise RuntimeError("Operator terminal closed before expected prompt") from None
                raise
            require(bool(data), "Operator terminal closed")
            pending.extend(data)
            require(len(pending) < 65536, "Operator output exceeded limit")
        offset = pending.index(marker) + len(marker)
        pending[:offset] = b"\0" * offset
        del pending[:offset]
    try:
        for marker, answer in prompts:
            await_marker(marker.encode())
            time.sleep(.15)
            os.write(master, (answer+"\n").encode())
        require(proc.wait(timeout=30) == 0, "Actual security operator failed")
    finally:
        pending[:] = b"\0"*len(pending)
        if proc.poll() is None:
            proc.kill()
            proc.wait(timeout=10)
        os.close(master)


class GatewayClient(Client):
    def call(self, method, path, token=None, body=None, headers=None, expect=(200,), binary=False):
        h = {"Accept": "application/json", "Accept-Encoding": "identity", **(headers or {})}
        if token:
            h["Authorization"] = "Bearer " + token
        if body is not None and not isinstance(body, bytes):
            body = json.dumps(body).encode()
            h["Content-Type"] = "application/json"
        connection = http.client.HTTPSConnection("127.0.0.1", self.port, context=self.context, timeout=45)
        try:
            connection.connect()
            require(hashlib.sha256(connection.sock.getpeercert(binary_form=True)).hexdigest() == self.pin,
                    "Incorrect pinned gateway leaf")
            connection.request(method, path, body, h)
            response = connection.getresponse()
            data = response.read(MAX_BODY+1)
            require(len(data) <= MAX_BODY, "Gateway response exceeded limit")
            if response.status not in expect:
                code = ""
                try:
                    code = json.loads(data).get("code", "")
                    if not re.fullmatch(r"[a-z0-9_]{1,100}", code): code = ""
                except (ValueError, AttributeError):
                    pass
                raise RuntimeError(f"Gateway {method} {path.split('?')[0]} status {response.status} {code}")
            return (response.status, dict(response.getheaders()), data if binary else
                    json.loads(data) if data else None)
        finally:
            connection.close()


def qualify(work, out, baseline_dll):
    dll = work / "src/server/Marb.Api/bin/Release/net10.0/Marb.Api.dll"
    operator = work / "src/server/Marb.Modules.Identity/Operator/bin/Release/net10.0/marb-security.dll"
    with tempfile.TemporaryDirectory(prefix="marb-files-private-") as td, \
            PostgresFixture("marb_e2e_test_files") as db, Nextcloud(work) as nc:
        private = Path(td)
        pem, ingress, ingresspw = certificate(private, "ingress")
        _, key, keypw = certificate(private, "key")
        runtime, migration = private/"runtime-db", private/"migration-db"
        put(runtime, roles(db)); put(migration, db.connection)
        provider_keys = directory(private/"provider-keys")
        locator_keys = directory(private/"locator-keys")
        spool = directory(private/"spool")
        volume = nc.volume_root(spool)
        port = reserve_port()
        config = private/"appsettings.json"
        settings = {"Marb": {"DisplayName":"Marb disposable files fixture",
                    "Modules": {name: name in ("files", "networking") for name in
                                ("photos","files","media","imports","compression","networking","protection","host")},
                    "Database":{"RuntimeConnectionFile":str(runtime),"MigrationConnectionFile":str(migration)},
                    "Security":{"ProviderKeyRingPath":str(provider_keys),"LocatorKeyRingPath":str(locator_keys),
                                "KeyEncryptionCertificatePath":str(key),"KeyEncryptionPasswordFile":str(keypw)},
                    "Ingress":{"Origin":f"https://127.0.0.1:{port}","Addresses":["127.0.0.1"],
                               "CertificatePath":str(ingress),"PasswordFile":str(ingresspw)},
                    "Quotas":{"Enabled":True,"VolumeRoot":volume,"MinimumFreeBytes":16*1024*1024}},
                    "Files":{"BaseUri":f"http://{nc.address}:{nc.port}/","AllowInternalHttp":True,
                             "SpoolRoot":str(spool),"MaximumBytes":16*1024*1024}}
        put(config,json.dumps(settings))
        env = {k:v for k,v in os.environ.items() if not k.lower().startswith(
            ("marb__","connectionstrings__","aspnetcore_","dotnet_environment"))}
        env.update(ASPNETCORE_ENVIRONMENT="Production",DOTNET_ENVIRONMENT="Production")
        migrated = run_operator(dll,["db-migrate","--fresh"],private,env,out/"migration.log")
        match = re.search(r"Server ID: ([0-9a-fA-F-]{36})",migrated)
        require(match is not None,"Missing canonical server UUID")
        server = match.group(1)
        run_operator(dll,["db-grants","--server-id",server,"--runtime-role","marb_runtime"],
                     private,env,out/"grants.log")
        owner, member = "marb-test-owner", "marb-test-member"
        password_a, password_b = secrets.token_hex(24), secrets.token_hex(24)
        settings["Marb"]["Database"]={"RuntimeConnectionFile":str(runtime),"RuntimeOnly":True,"ExpectedServerId":server}
        settings["Marb"]["Ingress"]["ExpectedServerId"]=server
        config.write_text(json.dumps(settings)); migration.unlink()
        op_env = env
        interactive(operator,"bootstrap",server,[
            ("Type the full server UUID to confirm:",server),("Household name:","Synthetic files"),
            ("Administrator username:",owner),("Administrator display name:","Fixture owner"),
            ("New password (at least 15 characters):",password_a),("Confirm password:",password_a)],op_env,private)
        client = GatewayClient(port,pem)
        def login(user,password):
            return client.call("POST","/api/v1/auth/login",body={"username":user,"password":password,
                               "deviceName":"Fixture"})[2]
        with serve(dll,private,out,"provision",env) as proc:
            until_ready(client,proc,200)
            a = login(owner,password_a); token_a=a["accessToken"]
            invitation=client.call("POST","/api/v1/household/invites",token_a,
                {"role":"member"},{"Idempotency-Key":str(uuid.uuid4())})[2]
            client.call("POST","/api/v1/auth/invite/redeem",body={"code":invitation["code"],"username":member,
                        "displayName":"Fixture member","password":password_b})
            b = login(member,password_b); token_b=b["accessToken"]
            require(a["householdId"]==b["householdId"] and a["userId"]!=b["userId"],"Fixture scope mismatch")
            for user_id in (a["userId"], b["userId"]):
                client.call("PUT","/api/v1/quotas/users/"+user_id+"/limit",token_a,{"limitBytes":8*1024*1024},expect=(204,))
            client.call("GET","/api/v1/files",token_a,expect=(503,))
        # Provision dedicated actual provider accounts, not fake credential DTOs.
        provider_passwords={}
        for user, session in ((owner,a),(member,b)):
            provider_password=nc.add_user(user)
            provider_passwords[user]=provider_password
            nc.empty_account(user,provider_password)
            interactive(operator,"bind-provider",server,[
                ("Type the full server UUID to confirm:",server),
                ("Marb administrator username:",owner),("Marb administrator password:",password_a),
                ("Provider (immich / nextcloud / jellyfin):","nextcloud"),
                ("Private Marb user UUID, or 'shared' for household library:",session["userId"]),
                ("Exact upstream non-admin account ID (verify in provider first):",user),
                ("Type VERIFIED to attest the provider account mapping:","VERIFIED"),
                ("Provider credential (masked):",provider_password)],op_env,private)
        print("PASS: real users, encrypted provider bindings and provider empty-account proof",flush=True)
        with serve(dll,private,out,"before-coverage",env) as proc:
            until_ready(client,proc,200)
            a=login(owner,password_a); b=login(member,password_b)
            for session in (a,b):
                entries=client.call("GET","/api/v1/files",session["accessToken"])[2]
                require(entries["items"]==[],"Expected actual empty private provider listing")
            # No writes may be accepted merely because accounts and limits exist.
            client.call("POST","/api/v1/files/uploads",a["accessToken"],
                        {"folder":None,"name":"not-covered.bin","sizeBytes":3,"sha256":hashlib.sha256(b"abc").hexdigest()},
                        {"Idempotency-Key":str(uuid.uuid4())},expect=(503,))
        print("PASS: authenticated actual provider reads and unverified quota fails closed",flush=True)
        # Gateway stopped; fixture has exactly two dedicated empty accounts, no
        # other enabled payload provider, and no accepted reservation or writer.
        for user in (owner,member):
            nc.empty_account(user,provider_passwords[user])
        require(not any(p.stat().st_size for p in spool.rglob("*.data") if p.is_file()),
                "Unexpected staged payload before reconciliation")
        observation=private/"observation.json"
        put(observation,json.dumps({"serverId":server,"volumeRoot":volume,
            "scopes":[{"householdId":s["householdId"],"userId":s["userId"],"originalBytes":0} for s in (a,b)]}))
        command(["dotnet",str(baseline_dll),str(runtime),str(observation)],"real-quota-baseline",60,op_env)
        with serve(dll,private,out,"transfer",env) as proc:
            until_ready(client,proc,200)
            a=login(owner,password_a); b=login(member,password_b)
            ta,tb=a["accessToken"],b["accessToken"]
            data=(b"Marb actual Nextcloud fixture\n"*4096)+b"\x00\xff"
            digest=hashlib.sha256(data).hexdigest()
            key_id=str(uuid.uuid4()); request={"folder":None,"name":"synthetic.bin","sizeBytes":len(data),"sha256":digest}
            upload=client.call("POST","/api/v1/files/uploads",ta,request,{"Idempotency-Key":key_id})[2]
            ident=upload["id"]
            def append(token, offset, chunk, expect=(200,)):
                return client.call("PUT","/api/v1/files/uploads/"+ident,token,chunk,
                    {"Content-Type":"application/octet-stream","Upload-Offset":str(offset)},expect=expect)[2]
            append(ta,0,data[:4096])
            append(ta,0,data[:4096])
            append(ta,0,b"z"*4096,expect=(409,))
            client.call("GET","/api/v1/files/uploads/"+ident,tb,expect=(403,404))
            require(client.call("GET","/api/v1/files/uploads/"+ident,ta)[2]["receivedBytes"]==4096,
                    "Resumable transfer offset not durable")
            require(client.call("POST","/api/v1/files/uploads",ta,request,{"Idempotency-Key":key_id})[2]["id"]==ident,
                    "Upload admission replay differs")
            append(ta,4096,data[4096:])
            finished=client.call("POST","/api/v1/files/uploads/"+ident+"/complete",ta)[2]
            require(finished["state"]=="complete","Actual provider upload not committed")
            f=finished["file"]
            path="/api/v1/files/content?"+urllib.parse.urlencode({"locator":f["locator"]})
            status,_,body=client.call("GET",path,ta,headers={"If-Match":f["etag"]},binary=True)
            require(status==200 and hashlib.sha256(body).hexdigest()==digest,"Actual download hash differs")
            _,_,part=client.call("GET",path,ta,headers={"If-Match":f["etag"],"Range":"bytes=10-29"},expect=(206,),binary=True)
            require(part==data[10:30],"Actual provider range bytes differ")
            client.call("GET",path,tb,expect=(403,404))
            require(client.call("GET","/api/v1/files",tb)[2]["items"]==[],"Private provider file disclosed")
            # Independently verify actual stored upstream bytes and quota accounting.
            provider_path=f"/remote.php/dav/files/{owner}/synthetic.bin"
            provider_status,_,provider_data=nc.request("GET",provider_path,owner,provider_passwords[owner])
            require(provider_status==200 and hashlib.sha256(provider_data).hexdigest()==digest,
                    "Actual upstream stored bytes differ")
            usage=client.call("GET","/api/v1/quotas",ta)[2]
            require(usage["originalBytes"]==len(data) and usage["temporaryBytes"]==0
                    and usage["reservedBytes"]==0 and usage["enforcementAvailable"] is True,
                    "Real committed quota accounting differs")
            print("PASS: real scoped resumable upload, upstream hash, quota commit, range and private isolation",flush=True)
            result={"state":"PASS","bytes":len(data),"sha256":digest,
                    "scope":"canonical runtime gateway with real Nextcloud, real identity/authorization and real quota",
                    "unqualified":["physical volume topology","full historical versions/trash","physical client","production provider provisioning"]}
            write_json(out/"nextcloud-result.json",result)


def main():
    p=argparse.ArgumentParser()
    p.add_argument("--root",type=Path,required=True)
    p.add_argument("--output",type=Path,required=True)
    p.add_argument("--baseline-dll",type=Path,required=True)
    args=p.parse_args()
    if os.getenv("MARB_CI_EPHEMERAL_DB")!="1" or os.getenv("MARB_NEXTCLOUD_FIXTURE")!="1" or sys.platform!="linux":
        raise SystemExit("Disposable Linux fixture only")
    args.output.mkdir(parents=True,exist_ok=True)
    try:
        qualify(args.root.resolve(),args.output.resolve(),args.baseline_dll.resolve())
    except (OSError,ValueError,RuntimeError,KeyError,subprocess.SubprocessError) as exc:
        # No raw request/response, passwords, SQL or operator transcript.
        print("FAIL: " + (str(exc) if isinstance(exc,RuntimeError) else type(exc).__name__),flush=True)
        return 1
    return 0


if __name__=="__main__":
    sys.exit(main())
