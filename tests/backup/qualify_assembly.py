#!/usr/bin/env python3
"""Disposable real core/identity + Restic + PostgreSQL recovery qualification.

Uses lane 12's accepted database/operator/gateway fixture. Provider payloads are
synthetic; real provider semantics, key escrow and physical disks are separate gates.
"""
import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import subprocess
import sys
import tempfile
import uuid


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def dump_sql(db, sql):
    result = subprocess.run(["docker", "exec", "-i", db.container, "psql", "-X", "-qAt",
                             "-v", "ON_ERROR_STOP=1", "-U", "marb_ci", "-d", db.database],
                            input=sql.encode(), stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                            timeout=30)
    require(result.returncode == 0 and len(result.stdout) <= 1024 * 1024, "fixture SQL failed")
    return result.stdout.decode().strip()


def write_json(path, value):
    # Synthetic fixture only; no output artifacts include credentials or database contents.
    with os.fdopen(os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "w") as f:
        json.dump(value, f)


def create_bundle(root, db, server, household, owner):
    bundle = root / "bundle"
    bundle.mkdir(mode=0o700)
    providers = []
    assets = []
    for name in ("core", "photos", "files", "media"):
        base = bundle / "providers" / name
        payload = base / "payload"
        payload.mkdir(mode=0o700, parents=True)
        rel = "providers/" + name + "/"
        version = "marb-0.1-postgresql-18.7" if name == "core" else "synthetic-fixture-v1"
        providers.append(dict(name=name, version=version, schema="migration-manifest" if name == "core" else "fixture-v1",
                              payload=rel + "payload", metadata=rel + "db.dump", configuration=rel + "config.json",
                              ownership=rel + "owners.json"))
        write_json(base / "config.json", {"fixture": True, "provider": name, "version": version})
        if name == "core":
            write_json(base / "owners.json", {"householdId": household, "ownerId": owner})
            continue
        raw = ("Marb synthetic " + name + " payload\n").encode()
        sample = payload / "sample.bin"
        sample.write_bytes(raw)
        sample.chmod(0o600)
        asset = dict(id=str(uuid.uuid4()), provider=name, reference="synthetic-" + name,
                     size=len(raw), sha256=hashlib.sha256(raw).hexdigest(), version=1,
                     householdId=household, ownerId=owner)
        # Insert a synthetic provider reference into the actual core catalog schema.
        # No claim of upload/provider ingestion is made by this test.
        dump_sql(db, "INSERT INTO marb_core.assets(id,household_id,scope_kind,scope_id,kind,provider,"
                     "provider_reference,logical_size_bytes,state,content_hash,version) VALUES("
                     f"'{asset['id']}','{household}','PrivateUser','{owner}','{name}','{name}',"
                     f"'{asset['reference']}',{asset['size']},'Available','{asset['sha256']}',1);")
        write_json(base / "db.dump", {"syntheticProviderMetadata": asset})
        write_json(base / "owners.json", {"householdId": household, "ownerId": owner})
        assets.append(asset)
    # All gateway and worker processes have exited before this logical dump.
    # pg_dump preserves ownership/ACLs; matching disposable roles are created at restore.
    with os.fdopen(os.open(bundle / "providers/core/db.dump", os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "wb") as f:
        subprocess.run(["docker", "exec", db.container, "pg_dump", "--format=custom", "--no-password",
                        "-U", "marb_ci", "-d", db.database], stdout=f, stderr=subprocess.DEVNULL,
                       timeout=120, check=True)
    capture_id = str(uuid.uuid4())
    write_json(bundle / "capture.json", dict(format=1, captureId=capture_id, serverId=server,
               capturedAt=datetime.now(timezone.utc).isoformat(), consistency="quiesced-export", providers=providers))
    return assets, capture_id


def gateway_config(fixture, private, db, runtime, migration, cert, certpw, key, keypw, port):
    return {"Kestrel": {"Endpoints": {"Https": {"Url": f"https://127.0.0.1:{port}",
                         "Certificate": {"Path": str(cert), "Password": certpw.read_text()}}}},
            "Marb": {"DisplayName": "Marb synthetic protection fixture",
                     "Modules": {n: n == "protection" for n in ("photos", "files", "media", "imports", "compression", "networking", "protection", "host")},
                     "Database": {"RuntimeConnectionFile": str(runtime), "MigrationConnectionFile": str(migration)},
                     "Security": {"ProviderKeyRingPath": str(fixture.directory(private / "provider-keys")),
                                  "LocatorKeyRingPath": str(fixture.directory(private / "gateway-keys")),
                                  "KeyEncryptionCertificatePath": str(key), "KeyEncryptionPasswordFile": str(keypw)}}}


def login(client, username, password):
    status, session = client.request("POST", "/api/v1/auth/login", body={"username": username,
                                      "password": password, "deviceName": "Protection qualification"})
    require(status == 200 and isinstance(session.get("accessToken"), str), "fixture login failed")
    return session


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, required=True, help="assembled source with Release gateway/operator binaries")
    parser.add_argument("--restic", type=Path, required=True, help="absolute verified Restic 0.18.1 executable")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    require(os.environ.get("MARB_CI_EPHEMERAL_DB") == "1", "explicit disposable CI opt-in required")
    root = args.root.resolve(strict=True)
    restic = args.restic.resolve(strict=True)
    require(restic.is_file() and os.access(restic, os.X_OK), "verified Restic executable required")
    sys.path.insert(0, str(root / "tests/e2e"))
    import assembled_gateway as fixture
    require(Path(fixture.__file__).resolve() == root / "tests/e2e/assembled_gateway.py", "wrong fixture source")
    dll = root / "src/server/Marb.Api/bin/Release/net10.0/Marb.Api.dll"
    operator = root / "src/server/Marb.Modules.Identity/Operator/bin/Release/net10.0/marb-security.dll"
    require(dll.is_file() and operator.is_file(), "build actual gateway and security operator first")
    out = args.output.resolve()
    out.mkdir(mode=0o700, parents=True, exist_ok=True)
    env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("marb__", "connectionstrings__", "aspnetcore_", "dotnet_environment", "kestrel__"))}
    env.update(ASPNETCORE_ENVIRONMENT="Production", DOTNET_ENVIRONMENT="Production")
    with tempfile.TemporaryDirectory(prefix="marb-backup-assembly-") as tmp:
        private = Path(tmp).resolve()
        backup = fixture.directory(private / "backup")
        fixture.put(backup / "fixture-marker", "marb-disposable-backup-fixture-v1\n")
        fixture.put(backup / "repository-password", secrets.token_hex(32))
        source = fixture.directory(private / "source")
        ownerpw, memberpw = "Synthetic-" + secrets.token_hex(16), "Synthetic-" + secrets.token_hex(16)
        with fixture.PostgresFixture("marb_e2e_test_backup_source") as db:
            pem, cert, certpw = fixture.certificate(source, "ingress")
            _, key, keypw = fixture.certificate(source, "wrapping")
            runtime, migration = source / "runtime-db", source / "migration-db"
            fixture.put(runtime, fixture.roles(db))
            fixture.put(migration, db.connection)
            port = fixture.reserve_port()
            settings = gateway_config(fixture, source, db, runtime, migration, cert, certpw, key, keypw, port)
            config = source / "appsettings.json"
            write_json(config, settings)
            migrated = fixture.run_operator(dll, ["db-migrate", "--fresh"], source, env, out / "migration.log")
            match = re.search(r"Server ID: ([0-9a-fA-F-]{36})", migrated)
            require(match is not None, "canonical migration UUID missing")
            server = str(uuid.UUID(match.group(1)))
            fixture.run_operator(dll, ["db-grants", "--server-id", server, "--runtime-role", "marb_runtime"], source, env, out / "grants.log")
            fixture.bootstrap_operator(operator, server, ownerpw, {**env, "ConnectionStrings__Marb": runtime.read_text()}, source)
            settings["Marb"]["Database"] = {"RuntimeConnectionFile": str(runtime), "RuntimeOnly": True, "ExpectedServerId": server}
            config.write_text(json.dumps(settings))
            migration.unlink()
            client = fixture.Client(port, pem)
            with fixture.serve(dll, source, out, "backup-source", env) as proc:
                fixture.until_ready(client, proc, 200)
                owner_session = login(client, "owner", ownerpw)
                household, owner = str(uuid.UUID(owner_session["householdId"])), str(uuid.UUID(owner_session["userId"]))
                status, invite = client.request("POST", "/api/v1/household/invites", owner_session["accessToken"],
                                                  {"role": "member"}, {"Idempotency-Key": str(uuid.uuid4())})
                require(status == 200 and isinstance(invite.get("code"), str), "fixture invitation failed")
                status, _ = client.request("POST", "/api/v1/auth/invite/redeem", body={"code": invite["code"],
                          "username": "member", "displayName": "Member", "password": memberpw})
                require(status == 200, "fixture invitation redemption failed")
                member = login(client, "member", memberpw)
                member_id = str(uuid.UUID(member["userId"]))
            assets, capture_id = create_bundle(backup, db, server, household, owner)
            migrations = dump_sql(db, "SELECT id||':'||sha256 FROM marb_core.schema_migrations ORDER BY id")
            require(bool(migrations), "missing migration manifest")
        # Source database container removed before restoration. Only the disposable fixture
        # and its logical dump remain; the Go bridge renames the source bundle out of view.
        subprocess.run(["go", "test", "-race", "-count=1", "-run", "^TestRealResticAssemblyProjection$", "-v"],
                       cwd=root / "src/host/Marb.Backup", env={**env, "MARB_TEST_ASSEMBLY_ROOT": str(backup),
                       "MARB_TEST_RESTIC": str(restic)}, timeout=420, check=True)
        receipt = json.loads((backup / "receipt.json").read_text())
        target = Path(receipt["target"]).resolve(strict=True)
        require(target.parent == backup / "fresh-work" and receipt["captureId"] == capture_id,
                "invalid staged recovery receipt")
        restored = target / "bundle"
        for asset in assets:
            sample = restored / "providers" / asset["provider"] / "payload/sample.bin"
            require(sample.stat().st_size == asset["size"] and hashlib.sha256(sample.read_bytes()).hexdigest() == asset["sha256"], "payload mismatch")
        fresh = fixture.directory(private / "fresh-gateway")
        with fixture.PostgresFixture("marb_e2e_test_backup_target") as db:
            runtime = fresh / "runtime-db"
            fixture.put(runtime, fixture.roles(db))  # same role name, fresh credential
            with (restored / "providers/core/db.dump").open("rb") as f:
                subprocess.run(["docker", "exec", "-i", db.container, "pg_restore", "--exit-on-error", "--single-transaction",
                                "--no-password", "-U", "marb_ci", "-d", db.database], stdin=f, stdout=subprocess.DEVNULL,
                               stderr=subprocess.DEVNULL, timeout=120, check=True)
            require(dump_sql(db, "SELECT id FROM marb_core.server_identity WHERE singleton=true") == server, "restored server UUID mismatch")
            require(dump_sql(db, "SELECT id||':'||sha256 FROM marb_core.schema_migrations ORDER BY id") == migrations, "restored migration manifest mismatch")
            for asset in assets:
                expected = "|".join((household, owner, str(asset["size"]), asset["sha256"], "1"))
                require(dump_sql(db, "SELECT household_id||'|'||scope_id||'|'||logical_size_bytes||'|'||content_hash||'|'||version "
                                     f"FROM marb_core.assets WHERE id='{asset['id']}'") == expected, "restored asset metadata/ownership mismatch")
            pem, cert, certpw = fixture.certificate(fresh, "ingress")
            _, key, keypw = fixture.certificate(fresh, "wrapping")
            port = fixture.reserve_port()
            settings = gateway_config(fixture, fresh, db, runtime, fresh / "unused-migration", cert, certpw, key, keypw, port)
            settings["Marb"]["Database"] = {"RuntimeConnectionFile": str(runtime), "RuntimeOnly": True, "ExpectedServerId": server}
            settings["Marb"]["Protection"] = {"HouseholdId": household, "StatusDirectory": str(backup / "projection"),
                                               "FreshnessMinutes": 60, "MaxRunMinutes": 10}
            write_json(fresh / "appsettings.json", settings)
            client = fixture.Client(port, pem)
            with fixture.serve(dll, fresh, out, "backup-restored", env) as proc:
                fixture.until_ready(client, proc, 200)
                owner_session, member_session = login(client, "owner", ownerpw), login(client, "member", memberpw)
                require(owner_session["userId"] == owner and member_session["userId"] == member_id, "restored user identity mismatch")
                for path in ("/api/v1/backups/status", "/api/v1/replication/status"):
                    require(client.request("GET", path)[0] == 401, "anonymous protection access")
                    require(client.request("GET", path, member_session["accessToken"])[0] == 403, "member protection access")
                status, report = client.request("GET", "/api/v1/backups/status", owner_session["accessToken"])
                require(status == 200 and report.get("state") == "verified-export" and report.get("isStale") is False and
                        set(report) == {"state", "updatedAt", "lastVerifiedAt", "capturedAt", "isStale", "reason"}, "real host projection not visible or unsafe")
                status, report = client.request("GET", "/api/v1/replication/status", owner_session["accessToken"])
                require(status == 200 and report.get("state") == "unavailable", "missing replication reported healthy")
                for asset in assets:
                    path = "/api/v1/storage/assets/" + asset["id"]
                    status, item = client.request("GET", path, owner_session["accessToken"])
                    require(status == 200 and item.get("id") == asset["id"], "restored asset inaccessible")
                    require(client.request("GET", path + "?scopeKind=PrivateUser&scopeId=" + owner, member_session["accessToken"])[0] == 403,
                            "restored asset scope isolation failed")
        print("PASS: real PostgreSQL dump and fresh restore; Restic hashes; actual runtime UUID, users, scopes, migration manifest and protection projection", flush=True)
        print("Synthetic provider references only; no provider import, key escrow, physical disk, remote replication or production promotion qualification.", flush=True)


if __name__ == "__main__":
    try:
        main()
    except (RuntimeError, OSError, ValueError, KeyError, subprocess.SubprocessError) as exc:
        # Do not print subprocess arguments, credentials, paths or SQL diagnostics.
        print("FAIL: " + (str(exc) if isinstance(exc, RuntimeError) else type(exc).__name__), file=sys.stderr)
        sys.exit(1)
