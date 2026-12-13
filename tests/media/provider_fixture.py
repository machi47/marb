#!/usr/bin/env python3
"""Disposable, internal-network Jellyfin v12.4 fixture and actual gateway qualification.

Never attach to an existing Jellyfin instance. No household data, no admin credentials
in the repository/command line/output. Requires Docker, .NET and FFmpeg. The only
persistent output is the sanitized test evidence chosen by the operator.
"""
import hashlib
import ipaddress
import http.client
import json
import os
import pathlib
import re
import secrets
import subprocess
import sys
import tempfile
import time
import urllib.parse
import uuid
import xml.etree.ElementTree as ET

IMAGE = "ghcr.io/jellyfin/jellyfin@sha256:fea863d0cd9ec445985d9c75fc6ed64e38a1d2766cf0c250a33d553f4fc1b771"
REPO = pathlib.Path(__file__).resolve().parents[2]
LIMIT = 8 * 1024 * 1024


class FixtureFailure(RuntimeError):
    pass


def diagnostic(stderr):
    # Categorize only. Do not copy arbitrary Docker logs, headers, URLs or secrets.
    text = (stderr or "").lower()
    for fragments, code in (
        (("manifest unknown", "manifest not found", "not found: manifest"), "image_manifest_unavailable"),
        (("no matching manifest", "does not match the specified platform"), "image_platform_mismatch"),
        (("denied", "unauthorized", "authentication required"), "permission_or_registry_denied"),
        (("cannot connect to the docker daemon", "is the docker daemon running"), "docker_daemon_unavailable"),
        (("port is already allocated", "address already in use"), "port_conflict"),
        (("network", "iptables"), "network_configuration"),
        (("permission denied", "operation not permitted"), "host_permission"),
        (("no space left", "disk quota exceeded"), "storage_limit"),
        (("timeout", "deadline exceeded"), "timeout"),
    ):
        if any(fragment in text for fragment in fragments):
            return code
    return "unclassified"


def run(args, *, phase, timeout=120, env=None):
    print("BEGIN:", phase, flush=True)
    try:
        result = subprocess.run(args, check=False, capture_output=True, text=True, timeout=timeout, env=env)
    except subprocess.TimeoutExpired:
        raise FixtureFailure(phase + ": timeout") from None
    except OSError as exc:
        raise FixtureFailure(phase + ": " + type(exc).__name__) from None
    if result.returncode:
        code = diagnostic(result.stderr) if args[0] == "docker" else "child_failed"
        if phase == "media-generation":
            # This subprocess only generates synthetic media; no credentials yet.
            safe = (result.stderr or "")[-2000:]
            print("Synthetic generation diagnostic:", safe, flush=True)
        raise FixtureFailure(f"{phase}: exit {result.returncode}; {code}")
    print("PASS:", phase, flush=True)
    return result


def cleanup_owned(name, network):
    # Handle even a failed/ambiguous docker create or start. Never remove an
    # arbitrary name or an existing household resource.
    for kind, target in (("container", name), ("network", network)):
        result = subprocess.run(["docker", kind, "inspect", "--format",
            '{{index .Config.Labels "marb.disposable.media"}}' if kind == "container" else
            '{{index .Labels "marb.disposable.media"}}', target],
            capture_output=True, text=True, timeout=30)
        if result.returncode:
            continue
        if result.stdout.strip() != name:
            raise FixtureFailure("cleanup: refusing unowned " + kind)
        command = ["docker", "rm", "--force", "--volumes", name] if kind == "container" else ["docker", "network", "rm", network]
        run(command, phase="cleanup-" + kind, timeout=60)


def wait_for(action, seconds=120, phase="provider-readiness"):
    until = time.monotonic() + seconds
    while time.monotonic() < until:
        try:
            result = action()
            if result:
                return result
        except (OSError, http.client.HTTPException, RuntimeError):
            pass
        time.sleep(2)
    raise FixtureFailure(phase + ": readiness deadline exceeded")


class Jellyfin:
    def __init__(self, address):
        self.address = str(ipaddress.IPv4Address(address))
        self.port = 8096

    def request(self, path, *, method="GET", body=None, token=None, device="fixture-admin", statuses=(200,)):
        if not path.startswith("/") or path.startswith("//") or "\\" in path:
            raise ValueError("Invalid fixture request route")
        connection = http.client.HTTPConnection(self.address, self.port, timeout=30)
        authorization = 'MediaBrowser Client="Marb Fixture", Device="Disposable", DeviceId="' + device + '", Version="0.1"'
        if token:
            if not re.fullmatch("[a-zA-Z0-9]+", token):
                raise ValueError("Unexpected fixture token")
            authorization += ', Token="' + token + '"'
        headers = {"Authorization": authorization, "Accept": 'application/json; profile="PascalCase"'}
        encoded = None
        if body is not None:
            encoded = json.dumps(body).encode("utf-8")
            headers["Content-Type"] = "application/json"
        try:
            connection.request(method, path, body=encoded, headers=headers)
            response = connection.getresponse()
            if response.status not in statuses:
                # Route family only; never echo body, query or credentials.
                family = path.split("?", 1)[0].strip("/").split("/")[:2]
                raise FixtureFailure("provider HTTP " + method + " " + "/".join(family) + ": " + str(response.status))
            result = response.read(LIMIT + 1)
            if len(result) > LIMIT:
                raise RuntimeError("Provider fixture response exceeded limit")
            return json.loads(result) if result else None
        finally:
            connection.close()

    def login(self, name, password, device):
        response = self.request("/Users/AuthenticateByName", method="POST",
                                body={"Username": name, "Pw": password}, device=device)
        return response["User"]["Id"], response["AccessToken"]


def initialize(client, server, root):
    # Refuse to touch a completed installation even if a port is accidentally reused.
    if server.get("StartupWizardCompleted") is not False or server.get("Version") not in ("12.4", "12.4.0"):
        raise RuntimeError("Expected fresh, pinned disposable Jellyfin")
    server_id = str(uuid.UUID(server["Id"]))
    admin_name, password = "marb-fixture-admin", secrets.token_hex(24)
    client.request("/Startup/User")
    client.request("/Startup/Configuration", method="POST", body={
        "ServerName": "Marb disposable media", "UICulture": "en-US",
        "MetadataCountryCode": "US", "PreferredMetadataLanguage": "en"}, statuses=(204,))
    client.request("/Startup/User", method="POST", body={"Name": admin_name, "Password": password}, statuses=(204,))
    client.request("/Startup/RemoteAccess", method="POST", body={"EnableRemoteAccess": False}, statuses=(204,))
    client.request("/Startup/Complete", method="POST", statuses=(204,))
    _, admin_token = client.login(admin_name, password, "fixture-admin")
    print("PASS: provider-setup", flush=True)
    names = {"private-a": "Marb Private A", "private-b": "Marb Private B", "shared": "Marb Shared"}
    for directory, name in names.items():
        query = urllib.parse.urlencode({"name": name, "collectionType": "music" if directory == "private-b" else "movies",
                                       "paths": "/fixture/" + directory, "refreshLibrary": "false"})
        client.request("/Library/VirtualFolders?" + query, method="POST", token=admin_token, body={
            "LibraryOptions": {"EnableInternetProviders": False, "EnableRealtimeMonitor": False,
                               "SaveLocalMetadata": False, "SaveSubtitlesWithMedia": False,
                               "SaveLyricsWithMedia": False, "EnableChapterImageExtraction": False,
                               "EnableTrickplayImageExtraction": False,
                               "SaveTrickplayWithMedia": False}}, statuses=(204,))
    client.request("/Library/Refresh", method="POST", token=admin_token, statuses=(204,))
    folders = wait_for(lambda: folders_ready(client, admin_token, names), phase="provider-library-folders")
    accounts = {}
    for label, private in (("a", "private-a"), ("b", "private-b")):
        name, pw = "marb-fixture-" + label, secrets.token_hex(24)
        user = client.request("/Users/New", method="POST", body={"Name": name, "Password": pw}, token=admin_token)
        provider_user = str(uuid.UUID(user["Id"]))
        policy = client.request("/Users/" + provider_user, token=admin_token)["Policy"]
        policy.update({"IsAdministrator": False, "IsDisabled": False, "EnableAllFolders": False,
                       "EnabledFolders": [folders[names[private]], folders[names["shared"]]],
                       "EnableContentDeletion": False, "EnableContentDeletionFromFolders": [],
                       "EnableContentDownloading": True, "EnableMediaPlayback": True,
                       "EnableVideoPlaybackTranscoding": True, "EnableAudioPlaybackTranscoding": True,
                       "EnableLiveTvAccess": False, "EnableLiveTvManagement": False,
                       "EnablePublicSharing": False, "EnableCollectionManagement": False,
                       "EnableSubtitleManagement": False, "EnableMediaConversion": False,
                       "EnableRemoteControlOfOtherUsers": False, "EnableSharedDeviceControl": False})
        client.request("/Users/" + provider_user + "/Policy", method="POST", body=policy,
                       token=admin_token, statuses=(204,))
        confirmed_user, token = client.login(name, pw, "fixture-" + label)
        if uuid.UUID(confirmed_user) != uuid.UUID(provider_user):
            raise RuntimeError("Fixture account identity mismatch")
        views = wait_for(lambda: user_views_ready(client, token, "fixture-" + label,
                                                  {names[private], names["shared"]}), phase="provider-user-library-scan-" + label)
        accounts[label] = {"userId": provider_user, "token": token,
                           "libraries": {str(uuid.UUID(v["Id"])): "PrivateUser" if v["Name"] == names[private]
                                         else "HouseholdLibrary" for v in views}}
    manifest = json.loads((root / "fixtures" / "manifest.json").read_text())
    # Paths are fixture-owned. No token or password is returned in test evidence.
    return {"baseUrl": "http://" + client.address + ":" + str(client.port) + "/", "serverId": server_id,
            "a": accounts["a"], "b": accounts["b"], "adminToken": admin_token,
            "adminDevice": "fixture-admin", "privateAFolder": folders[names["private-a"]],
            "sharedFolder": folders[names["shared"]],
            "videoPath": str(root / "fixtures" / "private-a" / "Marb Synthetic.mp4"),
            "videoHash": manifest["private-a/Marb Synthetic.mp4"]["sha256"]}


def folders_ready(client, token, names):
    rows = client.request("/Library/VirtualFolders", token=token)
    result = {v["Name"]: str(uuid.UUID(v["ItemId"])) for v in rows if v.get("ItemId")}
    return result if all(n in result for n in names.values()) else None


def user_views_ready(client, token, device, expected):
    items = client.request("/UserViews?includeExternalContent=false", token=token, device=device)["Items"]
    if {v["Name"] for v in items} != expected:
        return None
    for view in items:
        query = urllib.parse.urlencode({"parentId": view["Id"], "recursive": "true", "limit": 10,
                                       "includeItemTypes": "Movie,Video,Audio,Episode"})
        found = client.request("/Items?" + query, token=token, device=device)["Items"]
        if not found:
            return None
    return items


def internal_address(network_data, container_data, name, network, container_id):
    """Prove this is our sole unpublished container on our private Linux bridge."""
    if not isinstance(network_data, list) or len(network_data) != 1 or not isinstance(container_data, list) or len(container_data) != 1:
        raise FixtureFailure("network-proof: unexpected inspect response")
    n, c = network_data[0], container_data[0]
    if (n.get("Name") != network or n.get("Driver") != "bridge" or n.get("Internal") is not True or
        n.get("Labels", {}).get("marb.disposable.media") != name or
        c.get("Id") != container_id or c.get("Config", {}).get("Labels", {}).get("marb.disposable.media") != name or
        c.get("State", {}).get("Running") is not True):
        raise FixtureFailure("network-proof: isolation or ownership mismatch")
    members = n.get("Containers") or {}
    attached = c.get("NetworkSettings", {}).get("Networks") or {}
    ports = c.get("NetworkSettings", {}).get("Ports") or {}
    bindings = c.get("HostConfig", {}).get("PortBindings") or {}
    if set(members) != {container_id} or set(attached) != {network} or bindings or any(ports.values()):
        raise FixtureFailure("network-proof: unexpected attachment or published port")
    endpoint = attached[network]
    addr = ipaddress.IPv4Address(endpoint["IPAddress"])
    private = tuple(ipaddress.IPv4Network(v) for v in ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"))
    subnets = [ipaddress.ip_network(v["Subnet"], strict=False) for v in n.get("IPAM", {}).get("Config", []) if v.get("Subnet")]
    if (not any(addr in net for net in private) or not any(addr in net for net in subnets if net.version == 4) or
        ipaddress.IPv4Interface(members[container_id]["IPv4Address"]).ip != addr or
        endpoint.get("NetworkID") != n.get("Id") or endpoint.get("Gateway")):
        raise FixtureFailure("network-proof: address or default gateway mismatch")
    return str(addr)


def main():
    if os.environ.get("MARB_MEDIA_TEST_DISPOSABLE") != "1":
        raise SystemExit("BLOCKED: set MARB_MEDIA_TEST_DISPOSABLE=1 only on a disposable test host")
    if sys.platform != "linux":
        raise SystemExit("BLOCKED: the pinned fixture image requires a Linux Docker runner")
    name = "marb-media-fixture-" + uuid.uuid4().hex[:16]
    network = name + "-net"
    docker_started = False
    with tempfile.TemporaryDirectory(prefix="marb-real-media-") as temporary:
        root = pathlib.Path(temporary)
        try:
            run([sys.executable, str(REPO / "tests/media/fixtures.py"), str(root / "fixtures")], phase="media-generation")
            (root / "config").mkdir(mode=0o700)
            (root / "cache").mkdir(mode=0o700)
            run(["docker", "version", "--format", "{{.Server.Version}}"], phase="docker-version")
            docker_started = True
            run(["docker", "pull", "--platform", "linux/amd64", IMAGE], phase="image-pull", timeout=600)
            image = run(["docker", "image", "inspect", "--format", "{{.Id}} {{.Os}} {{.Architecture}}", IMAGE],
                        phase="image-inspect").stdout.strip()
            if not re.fullmatch(r"sha256:[a-f0-9]{64} linux amd64", image):
                raise FixtureFailure("image-inspect: unexpected platform or image identity")
            print("Verified fixture image:", image, flush=True)
            run(["docker", "network", "create", "--internal", "--label", "marb.disposable.media=" + name, network],
                phase="network-create")
            # Docker does not publish ports on an internal-only network. The
            # Linux Docker host can directly reach the default internal bridge.
            # Preserve egress isolation and use the inspected private address;
            # never attach a second network or switch to host networking.
            result = run(["docker", "create", "--name", name, "--pull", "never", "--platform", "linux/amd64",
                          "--label", "marb.disposable.media=" + name,
                          "--network", network,
                          "--memory", "2g", "--cpus", "2", "--pids-limit", "256",
                          "--security-opt", "no-new-privileges", "--cap-drop", "ALL",
                          "--user", str(os.getuid()) + ":" + str(os.getgid()),
                          "--mount", "type=bind,src=" + str(root / "config") + ",dst=/config",
                          "--mount", "type=bind,src=" + str(root / "cache") + ",dst=/cache",
                          "--mount", "type=bind,src=" + str(root / "fixtures") + ",dst=/fixture,readonly",
                          IMAGE], phase="container-create")
            container_id = result.stdout.strip()
            if not re.fullmatch("[a-f0-9]{64}", container_id):
                raise FixtureFailure("container-create: invalid container identity")
            run(["docker", "start", container_id], phase="container-start")
            network_data = json.loads(run(["docker", "network", "inspect", network], phase="network-inspect").stdout)
            container_data = json.loads(run(["docker", "container", "inspect", container_id], phase="container-inspect").stdout)
            address = internal_address(network_data, container_data, name, network, container_id)
            print("PASS: single internal bridge; no published port or default gateway", flush=True)
            client = Jellyfin(address)
            try:
                server = wait_for(lambda: client.request("/System/Info/Public"), phase="provider-startup")
            except FixtureFailure:
                # State only, no logs or container environment.
                status = run(["docker", "inspect", "--format", "{{.State.Status}} {{.State.ExitCode}} {{.State.OOMKilled}}",
                              container_id], phase="container-state").stdout.strip()
                if re.fullmatch(r"[a-z]+ [0-9]+ (true|false)", status):
                    print("Provider container state:", status, flush=True)
                raise
            print("PASS: provider-startup", flush=True)
            fixture = initialize(client, server, root)
            fixture["fixtureContainerId"] = container_id
            fixture["fixtureNetworkId"] = network_data[0]["Id"]
            config_file = root / "fixture.json"
            fd = os.open(config_file, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
            with os.fdopen(fd, "w", encoding="utf-8") as out:
                json.dump(fixture, out)
            xml = root / "results.xml"
            env = dict(os.environ, MARB_MEDIA_PROVIDER_FIXTURE=str(config_file), MARB_CI_EPHEMERAL_DB="1")
            # Full test output may contain fixture secrets; only report named outcomes.
            test_failure = None
            try:
                run(["dotnet", "run", "--project", str(REPO / "tests/media/Marb.Media.Tests/Marb.Media.Tests.csproj"),
                     "--", "-class", "Marb.Media.Tests.RealJellyfinTests", "-xml", str(xml)],
                    phase="actual-provider-test", timeout=900, env=env)
            except FixtureFailure as exc:
                test_failure = exc
            if not xml.is_file():
                raise test_failure or FixtureFailure("actual-provider-test: missing xUnit result")
            report = ET.parse(xml)
            tests = [t for t in report.iter("test") if "RealJellyfinTests" in t.attrib.get("type", "")]
            for test in tests:
                print("Provider test:", test.attrib.get("method", "unknown"), test.attrib.get("result", "unknown"), flush=True)
            if test_failure or not tests or any(t.attrib.get("result") != "Pass" for t in tests):
                raise test_failure or FixtureFailure("actual-provider-test: required named test not passed")
            print(json.dumps({"status": "PASS", "image": IMAGE, "version": server["Version"],
                              "actualProviderTests": len(tests), "scope": "real Jellyfin + actual Marb PostgreSQL, identity, encrypted binding, authorization and TLS"}))
        except FixtureFailure as exc:
            raise SystemExit("FAIL: " + str(exc)) from None
        except (KeyError, TypeError, ValueError, OSError, RuntimeError, ET.ParseError) as exc:
            raise SystemExit("FAIL: fixture protocol/IO " + type(exc).__name__) from None
        finally:
            if docker_started:
                cleanup_owned(name, network)


if __name__ == "__main__":
    main()
