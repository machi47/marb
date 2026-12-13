#!/usr/bin/env python3
"""Run the named live canonical-gateway/Nextcloud test, on an explicitly disposable Linux Docker runner.

Only new, randomly named containers/volumes/network are created. No real host
Marb configuration or provider credentials are read. The fixture uses the
lane 03 pinned images; the gateway DLL and xUnit project must be built first.
"""
import argparse
import json
import os
import pathlib
import re
import secrets
import subprocess
import sys
import tempfile
import time
import urllib.request
import xml.etree.ElementTree as ET

ROOT = pathlib.Path(__file__).resolve().parents[2]
PROJECT = ROOT / "tests/files/Marb.Files.Tests/Marb.Files.Tests.csproj"
EXPECTED_VERSION = "33.0.12"
METHOD = "RealCanonicalGatewayAndNextcloud"


def command(args, *, env=None, input_text=None, timeout=120, label):
    try:
        result = subprocess.run(args, env=env, input=input_text, text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                timeout=timeout, check=False)
    except (OSError, subprocess.TimeoutExpired) as exc:
        raise RuntimeError(f"{label}: {type(exc).__name__}") from None
    if result.returncode != 0:
        raise RuntimeError(f"{label}: exit {result.returncode}")
    return result.stdout.strip()


def docker(*args, env=None, input_text=None, timeout=120, label):
    return command(["docker", *args], env=env, input_text=input_text, timeout=timeout, label=label)


def wait_until(work, label, seconds):
    until = time.monotonic() + seconds
    while time.monotonic() < until:
        try:
            if work():
                return
        except (RuntimeError, OSError, ValueError):
            pass
        time.sleep(2)
    raise RuntimeError(label + ": timed out")


def port(container, internal):
    value = docker("port", container, str(internal) + "/tcp", label="fixture port")
    match = re.fullmatch(r"127\.0\.0\.1:(\d+)", value)
    if not match or not 1 <= int(match.group(1)) <= 65535:
        raise RuntimeError("Fixture port is not loopback-only")
    return int(match.group(1))


def manifest():
    data = json.loads((ROOT / "deployment/services/images.json").read_text())
    result = {}
    for name in ("CORE_PG", "PG", "FILES"):
        entry = data["images"][name]
        if not re.fullmatch(r"sha256:[a-f0-9]{64}", entry["digest"]):
            raise RuntimeError("Missing pinned fixture image digest")
        result[name] = entry["tag"] + "@" + entry["digest"]
    if not data["images"]["FILES"]["tag"].endswith(":" + EXPECTED_VERSION + "-apache"):
        raise RuntimeError("Nextcloud fixture version differs from lane adapter")
    return result


def fresh_environment(**values):
    return {**os.environ, **values}


def run(args):
    if sys.platform != "linux" or os.environ.get("MARB_FILES_FIXTURE_ACK") != "disposable":
        raise RuntimeError("Use an isolated Linux runner with MARB_FILES_FIXTURE_ACK=disposable")
    dll = pathlib.Path(args.gateway_dll).resolve(strict=True)
    if dll.name != "Marb.Api.dll":
        raise RuntimeError("Expected assembled Marb.Api.dll")
    images = manifest()
    for name, image in images.items():
        if args.pull:
            docker("pull", "--platform", "linux/amd64", image, timeout=480, label="pull " + name)
        docker("image", "inspect", image, label="verify local " + name)
    suffix = secrets.token_hex(8)
    prefix = "marb-files-test-" + suffix
    database = "marb_files_test_" + suffix
    network = prefix + "-net"
    ids = []
    network_created = False
    admin = secrets.token_hex(24)
    runtime = secrets.token_hex(24)
    nc_db = secrets.token_hex(24)
    nc_admin = secrets.token_hex(24)
    a_password, b_password = secrets.token_hex(24), secrets.token_hex(24)
    a_name, b_name = prefix + "-a", prefix + "-b"
    # No host binds or preexisting volumes. Docker's --rm removes anonymous
    # fixture volumes with the newly created container.
    def launch(label, image, alias, env_values, publish=None):
        env = fresh_environment(**env_values)
        spec = ["run", "--rm", "-d", "--platform", "linux/amd64", "--name", prefix + "-" + label,
                "--label", "io.marb.fixture=" + suffix, "--network", network, "--network-alias", alias]
        for key in env_values:
            spec += ["--env", key]
        if publish:
            spec += ["--publish", "127.0.0.1::" + str(publish)]
        ident = docker(*spec, image, env=env, label="start " + label)
        if not re.fullmatch(r"[a-f0-9]{64}", ident):
            raise RuntimeError("Invalid fixture container ID")
        ids.append(ident)
        return ident
    try:
        docker("network", "create", "--label", "io.marb.fixture=" + suffix, network, label="create fixture network")
        network_created = True
        core = launch("core", images["CORE_PG"], "core", {"POSTGRES_USER":"postgres","POSTGRES_PASSWORD":admin,"POSTGRES_DB":database}, 5432)
        nc = launch("nc-db", images["PG"], "nc-db", {"POSTGRES_USER":"nextcloud","POSTGRES_PASSWORD":nc_db,"POSTGRES_DB":"nextcloud"})
        for ident, user, db in [(core,"postgres",database),(nc,"nextcloud","nextcloud")]:
            wait_until(lambda: docker("exec",ident,"pg_isready","-h","127.0.0.1","-U",user,"-d",db,label="database readiness") is not None, "database readiness", 90)
        # Trusted setup on a freshly named fixture database only. SQL values
        # below are generated hexadecimal secrets and fixed identifiers.
        docker("exec","-i",core,"psql","-X","-v","ON_ERROR_STOP=1","-U","postgres","-d",database,
               input_text="CREATE ROLE marb_files_runtime LOGIN PASSWORD '" + runtime + "';\n",label="create restricted fixture role")
        nextcloud = launch("nextcloud",images["FILES"],"nextcloud",{
            "POSTGRES_HOST":"nc-db","POSTGRES_DB":"nextcloud","POSTGRES_USER":"nextcloud","POSTGRES_PASSWORD":nc_db,
            "NEXTCLOUD_ADMIN_USER":prefix+"-admin","NEXTCLOUD_ADMIN_PASSWORD":nc_admin,
            "NEXTCLOUD_TRUSTED_DOMAINS":"127.0.0.1 localhost","APACHE_DISABLE_REWRITE_IP":"1"
        },80)
        origin="http://127.0.0.1:"+str(port(nextcloud,80))+"/"
        def ready():
            with urllib.request.urlopen(origin+"status.php",timeout=5) as response:
                obj=json.load(response)
            return obj.get("installed") is True and obj.get("versionstring")==EXPECTED_VERSION and not obj.get("maintenance") and not obj.get("needsDbUpgrade")
        wait_until(ready,"pinned Nextcloud installation",300)
        def occ(*values, password=None):
            env=fresh_environment(**({"OC_PASS":password} if password is not None else {}))
            options=["--env","OC_PASS"] if password is not None else []
            return docker("exec","--user","www-data",*options,nextcloud,"php","occ",*values,env=env,label="Nextcloud fixture provisioning",timeout=120)
        occ("config:system:set","skeletondirectory","--value=")
        occ("app:enable","files_versions","files_trashbin")
        occ("user:add","--password-from-env","--display-name=Fixture A",a_name,password=a_password)
        occ("user:add","--password-from-env","--display-name=Fixture B",b_name,password=b_password)
        connection="Host=127.0.0.1;Port="+str(port(core,5432))+";Database="+database
        env=fresh_environment(MARB_FILES_TEST_DISPOSABLE="1",MARB_FILES_TEST_GATEWAY_DLL=str(dll),
            MARB_FILES_TEST_MIGRATION=connection+";Username=postgres;Password="+admin,
            MARB_FILES_TEST_RUNTIME=connection+";Username=marb_files_runtime;Password="+runtime,
            MARB_FILES_TEST_PROVIDER=origin,MARB_FILES_TEST_ACCOUNT_A=a_name,MARB_FILES_TEST_ACCOUNT_B=b_name,
            MARB_FILES_TEST_PASSWORD_A=a_password,MARB_FILES_TEST_PASSWORD_B=b_password)
        with tempfile.TemporaryDirectory(prefix="marb-files-evidence-") as tmp:
            xml=pathlib.Path(tmp)/"xunit.xml"
            # xUnit native runner convention matches the accepted integration runner.
            # Do not treat an exit-zero run with only skipped live test as success.
            result=subprocess.run(["dotnet","run","--project",str(PROJECT),"-c","Release","--no-build","--","-xml",str(xml)],
                                  env=env,timeout=900,check=False)
            if result.returncode != 0 or not xml.exists():
                raise RuntimeError("Actual files fixture test runner failed")
            executed=[n for n in ET.parse(xml).iter() if n.tag.split("}")[-1]=="test" and n.get("method")==METHOD]
            if len(executed)!=1 or executed[0].get("result")!="Pass":
                raise RuntimeError("Named live test did not pass")
            if args.report:
                pathlib.Path(args.report).write_bytes(xml.read_bytes())
            print("PASS: "+METHOD+"; actual pinned provider, PostgreSQL, canonical gateway TLS and restart. Not full release qualification.")
        return 0
    finally:
        for ident in reversed(ids):
            try:
                docker("rm","-f","-v",ident,label="remove fixture container")
            except RuntimeError:
                # --rm may already have removed it; verify it is not still present.
                remaining=docker("ps","-a","--no-trunc","--filter","id="+ident,"--format","{{.ID}}",label="verify fixture teardown")
                if remaining:
                    raise
        if network_created:
            docker("network","rm",network,label="remove fixture network")


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--gateway-dll",required=True)
    parser.add_argument("--pull",action="store_true",help="Explicitly pull pinned fixture images")
    parser.add_argument("--report",help="Optional xUnit XML output path")
    args=parser.parse_args()
    try:
        return run(args)
    except Exception as exc:
        # Docker output and configuration values may contain secrets.
        print("FAIL: "+(str(exc) if isinstance(exc,RuntimeError) else type(exc).__name__),file=sys.stderr)
        return 1


if __name__=="__main__":
    sys.exit(main())
