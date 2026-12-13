"""Opt-in actual Immich qualification on an isolated disposable Linux/amd64 CI host.

Uses the assembled lane-03 image manifest, shared core PostgreSQL fixture,
real Marb HTTPS runtime test and two freshly provisioned least-privilege accounts.
Never uses an existing provider origin, household credentials, or external volumes.
"""
import argparse
import http.client
import json
import os
from pathlib import Path
import re
import secrets
import socket
import subprocess
import sys
import tempfile
import time
import uuid
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "build"))
from postgres_fixture import PostgresFixture

RELEASE = "3.4.2"
SOURCE = "b6b4b80df113656bfa4872cab31c7319e89438a9"
TAGS = {
    "PHOTO": "ghcr.io/immich-app/immich-server:v3.4.2",
    "PHOTO_DB": "ghcr.io/immich-app/postgres:14-vectorchord0.4.3-pgvectors0.2.0",
    "CACHE": "docker.io/valkey/valkey:9",
}
PERMISSIONS = [
    "user.read", "asset.read", "asset.upload", "asset.download",
    "asset.view", "asset.update", "asset.statistics",
]


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def command(args, label, *, timeout=90, env=None):
    result = subprocess.run(args, env=env, stdout=subprocess.PIPE,
                            stderr=subprocess.DEVNULL, text=True,
                            timeout=timeout, check=False)
    require(result.returncode == 0, f"{label}: exit {result.returncode}")
    return result.stdout.strip()


def image_refs(manifest):
    require(manifest.get("platform") == "linux/amd64", "Unexpected image platform")
    images = manifest["images"]
    require(images["PHOTO"].get("source_commit") == SOURCE, "Immich source pin differs")
    refs = {}
    for key, expected in TAGS.items():
        entry = images[key]
        require(entry["tag"] == expected, f"{key}: image tag differs")
        require(re.fullmatch(r"sha256:[0-9a-f]{64}", entry["digest"]), f"{key}: missing immutable digest")
        refs[key] = expected.rsplit(":", 1)[0] + "@" + entry["digest"]
    return refs


def reserve_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


class Immich:
    def __init__(self, refs):
        self.refs = refs
        self.name = "marb-photo-ci-" + secrets.token_hex(12)
        self.label = "org.marb.photo-fixture=" + self.name
        self.network = self.name + "-net"
        self.db = self.name + "-db"
        self.cache = self.name + "-cache"
        self.server = self.name + "-server"
        self.volumes = [self.name + "-pg", self.name + "-data"]
        self.port = reserve_port()
        self.password = secrets.token_hex(32)
        self.created = []
        self.evidence = {}

    def docker(self, args, label, **kwargs):
        return command(["docker", *args], label, **kwargs)

    def request(self, method, path, *, payload=None, bearer=None, key=None):
        require(path.startswith("/api/") and not path.startswith("//"), "Unexpected fixture path")
        require(not (bearer and key), "Conflicting authentication")
        headers = {"Accept": "application/json", "Accept-Encoding": "identity"}
        if bearer:
            headers["Authorization"] = "Bearer " + bearer
        if key:
            headers["x-api-key"] = key
        data = None
        if payload is not None:
            data = json.dumps(payload).encode()
            headers["Content-Type"] = "application/json"
        c = http.client.HTTPConnection("127.0.0.1", self.port, timeout=20)
        try:
            c.request(method, path, body=data, headers=headers)
            r = c.getresponse()
            body = r.read(1024 * 1024 + 1)
            require(len(body) <= 1024 * 1024, "Provider response too large")
            return r.status, body
        finally:
            c.close()

    def api(self, method, path, *, expected=(200,), **kwargs):
        status, data = self.request(method, path, **kwargs)
        require(status in expected, f"{method} {path}: HTTP {status}")
        return json.loads(data) if data else None

    def wait_db(self):
        end = time.monotonic() + 120
        while time.monotonic() < end:
            result = subprocess.run(
                ["docker", "exec", self.db, "pg_isready", "-h", "127.0.0.1",
                 "-U", "immich", "-d", "immich"],
                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=5,
            )
            if result.returncode == 0:
                return
            time.sleep(2)
        raise RuntimeError("Immich database readiness timed out")

    def __enter__(self):
        try:
            for key, ref in self.refs.items():
                self.docker(["pull", "--platform", "linux/amd64", ref], key + ":pull", timeout=600)
                actual = self.docker(["image", "inspect", "--format", "{{.Os}}/{{.Architecture}}|{{.Id}}", ref], key + ":identity")
                require(re.fullmatch(r"linux/amd64\|sha256:[0-9a-f]{64}", actual), "Wrong image platform")
                self.evidence[key] = {"ref": ref, "image": actual.split("|")[1]}
            self.created.append(("network", self.network))
            self.docker(["network", "create", "--internal", "--label", self.label, self.network], "network:create")
            for volume in self.volumes:
                self.created.append(("volume", volume))
                self.docker(["volume", "create", "--label", self.label, volume], "volume:create")
            # Fresh isolated network; only the provider HTTP endpoint is published.
            # The cache has no published port and no connection to existing services.
            shared = ["--label", self.label, "--network", self.network, "--pull", "never",
                      "--platform", "linux/amd64", "--security-opt", "no-new-privileges",
                      "--pids-limit", "512"]
            self.created.append(("container", self.db))
            self.docker(["run", "--detach", "--name", self.db, *shared,
                         "--network-alias", "database", "--memory", "1g", "--shm-size", "128m",
                         "--env", "POSTGRES_USER=immich", "--env", "POSTGRES_DB=immich",
                         "--env", "POSTGRES_PASSWORD", "--env", "POSTGRES_INITDB_ARGS=--data-checksums",
                         "--mount", f"type=volume,source={self.volumes[0]},target=/var/lib/postgresql/data",
                         self.refs["PHOTO_DB"]], "database:start", timeout=180,
                        env={**os.environ, "POSTGRES_PASSWORD": self.password})
            self.wait_db()
            self.created.append(("container", self.cache))
            self.docker(["run", "--detach", "--name", self.cache, *shared,
                         "--network-alias", "redis", "--memory", "256m", self.refs["CACHE"]],
                        "cache:start")
            self.created.append(("container", self.server))
            self.docker(["run", "--detach", "--name", self.server, *shared,
                         "--publish", f"127.0.0.1:{self.port}:2283", "--memory", "3g",
                         "--env", "DB_HOSTNAME=database", "--env", "DB_USERNAME=immich",
                         "--env", "DB_DATABASE_NAME=immich", "--env", "DB_PASSWORD",
                         "--env", "REDIS_HOSTNAME=redis", "--env", "CPU_CORES=2",
                         "--mount", f"type=volume,source={self.volumes[1]},target=/data",
                         self.refs["PHOTO"]], "server:start", timeout=180,
                        env={**os.environ, "DB_PASSWORD": self.password})
            require(self.docker(["port", self.server, "2283/tcp"], "server:loopback") ==
                    f"127.0.0.1:{self.port}", "Provider not exclusively loopback")
            end = time.monotonic() + 300
            while time.monotonic() < end:
                try:
                    status, body = self.request("GET", "/api/server/version")
                    if status == 200:
                        v = json.loads(body)
                        require((v["major"], v["minor"], v["patch"]) == (3, 4, 2), "Wrong Immich version")
                        print("PASS: pinned actual Immich version", flush=True)
                        return self
                except (OSError, http.client.HTTPException, ValueError):
                    pass
                time.sleep(2)
            raise RuntimeError("Immich readiness timed out")
        except BaseException:
            self.cleanup()
            raise

    def login(self, email, password, admin):
        data = self.api("POST", "/api/auth/login", expected=(200, 201),
                        payload={"email": email, "password": password})
        require(data["isAdmin"] is admin, "Unexpected provider login privilege")
        return data["accessToken"], str(uuid.UUID(data["userId"]))

    def fresh_accounts(self):
        password = secrets.token_hex(32)
        email = "marb-fixture-admin@example.invalid"
        data = self.api("POST", "/api/auth/admin-sign-up", expected=(200, 201),
                        payload={"email": email, "password": password, "name": "Fixture administrator"})
        require(data["isAdmin"] is True, "Fresh administrator bootstrap failed")
        admin, _ = self.login(email, password, True)
        accounts = {}
        for kind in ("OWNER", "MEMBER"):
            email = "marb-fixture-" + kind.lower() + "@example.invalid"
            password = secrets.token_hex(32)
            created = self.api("POST", "/api/admin/users", expected=(200, 201), bearer=admin,
                               payload={"email": email, "password": password,
                                        "name": "Fixture " + kind.lower(), "isAdmin": False,
                                        "shouldChangePassword": False, "notify": False})
            token, user = self.login(email, password, False)
            require(str(uuid.UUID(created["id"])) == user, "Account identity changed")
            result = self.api("POST", "/api/api-keys", expected=(200, 201), bearer=token,
                              payload={"name": "Disposable Marb photo fixture", "permissions": PERMISSIONS})
            secret = result["secret"]
            require(isinstance(secret, str) and 0 < len(secret) <= 1024, "Missing scoped provider key")
            # Verify actual non-admin API identity and both live/trash counts.
            me = self.api("GET", "/api/users/me", key=secret)
            require(me["isAdmin"] is False and str(uuid.UUID(me["id"])) == user, "Wrong provider key identity")
            for trash in ("false", "true"):
                stats = self.api("GET", "/api/assets/statistics?isTrashed=" + trash, key=secret)
                require(stats["total"] == 0, "Disposable account not empty")
            accounts[kind] = (user, secret)
        require(accounts["OWNER"][0] != accounts["MEMBER"][0], "Provider accounts collide")
        print("PASS: fresh two-user non-admin provider binding prerequisites", flush=True)
        return accounts

    def volume_root(self, work):
        root = command(["findmnt", "-n", "-o", "TARGET", "-T", str(work)], "stage:mount")
        require(Path(root).is_absolute(), "Missing measured volume root")
        device = str(os.stat(root).st_dev)
        require(str(os.stat(work).st_dev) == device, "Stage on different filesystem")
        for volume in self.volumes:
            mount = self.docker(["volume", "inspect", "--format", "{{.Mountpoint}}", volume], "volume:mount")
            require(Path(mount).is_absolute(), "Missing fixture volume mount")
            actual = command(["sudo", "-n", "stat", "-c", "%d", mount], "volume:device")
            require(actual == device, "Provider volume outside measured filesystem")
        return root

    def cleanup(self):
        errors = []
        for kind, name in reversed(self.created):
            try:
                if kind == "container":
                    inspect = ["inspect", "--format", '{{index .Config.Labels "org.marb.photo-fixture"}}', name]
                    remove = ["rm", "--force", "--volumes", name]
                else:
                    inspect = [kind, "inspect", "--format", '{{index .Labels "org.marb.photo-fixture"}}', name]
                    remove = [kind, "rm", name]
                try:
                    label = self.docker(inspect, kind + ":label")
                except RuntimeError:
                    # Failure before resource creation must not trigger a broad cleanup.
                    continue
                require(label == self.name, "Refusing to remove non-fixture resource")
                self.docker(remove, kind + ":remove")
            except Exception as exc:
                errors.append(type(exc).__name__)
        self.created.clear()
        require(not errors, "Fixture cleanup failed; inspect unique label on disposable runner")

    def __exit__(self, exc_type, exc, tb):
        self.cleanup()


def required_test_passed(xml_path):
    tree = ET.parse(xml_path)
    results = [t.get("result") for t in tree.iter()
               if t.tag.split("}")[-1] == "test"
               and t.get("method") == "IndexedScopePaginationDedupAndRestart"]
    return results == ["Pass"]


def run(output):
    require(sys.platform == "linux" and os.getenv("MARB_CI_EPHEMERAL_DB") == "1",
            "Run only on an explicitly disposable Linux fixture host")
    manifest = json.loads((ROOT / "deployment/services/images.json").read_text())
    refs = image_refs(manifest)
    output.mkdir(parents=True, exist_ok=True)
    xml_path = output / "photo-live.xml"
    require(not xml_path.exists(), "Use a fresh evidence output directory")
    project = ROOT / "tests/photos/Marb.Photos.Qualification.csproj"
    command(["dotnet", "build", str(project), "-c", "Release"], "photo fixture build", timeout=600)
    with tempfile.TemporaryDirectory(prefix="marb-photo-live-") as temp:
        with Immich(refs) as engine, PostgresFixture("marb_photos_test_live") as core:
            accounts = engine.fresh_accounts()
            env = {
                **os.environ,
                "TMPDIR": temp,
                "MARB_PHOTOS_TEST_DISPOSABLE": "1",
                "MARB_PHOTOS_TEST_CONNECTION": core.connection,
                "MARB_PHOTOS_LIVE_DISPOSABLE": "1",
                "MARB_PHOTOS_LIVE_ORIGIN": f"http://127.0.0.1:{engine.port}/",
                "MARB_PHOTOS_LIVE_VOLUME_ROOT": engine.volume_root(temp),
            }
            for kind, (user, secret) in accounts.items():
                env["MARB_PHOTOS_LIVE_" + kind + "_ID"] = user
                env["MARB_PHOTOS_LIVE_" + kind + "_KEY"] = secret
            # No secret-bearing stdout, env or process arguments in evidence.
            result = subprocess.run(
                ["dotnet", "run", "--project", str(project), "-c", "Release",
                 "--no-build", "--", "-xml", str(xml_path)],
                env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                timeout=900, check=False,
            )
            require(result.returncode == 0 and required_test_passed(xml_path),
                    "Real Immich HTTPS gateway qualification failed or skipped")
            for user, secret in accounts.values():
                stats = engine.api("GET", "/api/assets/statistics?isTrashed=false", key=secret)
                require(stats["total"] == 1 and stats["images"] == 1, "Provider original count differs")
            evidence = {"status": "PASS", "provider": "immich", "release": RELEASE,
                        "source": SOURCE, "images": engine.evidence,
                        "core_image": core.image_id, "required_test": "IndexedScopePaginationDedupAndRestart",
                        "two_distinct_provider_accounts": True, "one_original_per_account": True}
    (output / "photo-live.json").write_text(json.dumps(evidence, indent=2) + "\n")
    print("PASS: real pinned Immich, real PostgreSQL, HTTPS gateway and scoped originals", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run-disposable", action="store_true", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    try:
        run(args.output.resolve())
    except Exception as exc:
        # API/DB error bodies and subprocess logs can contain fixture credentials.
        if isinstance(exc, RuntimeError):
            print(str(exc), file=sys.stderr)
        else:
            print("Photo fixture failed: " + type(exc).__name__, file=sys.stderr)
        sys.exit(1)
