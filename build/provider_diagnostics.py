"""Real pinned provider diagnostics; never print private fixture credentials.

The provider owner remains responsible for its adapter test. This wrapper adds
image verification, safe stage-level command evidence and failure classification.
No provider code patch, version fallback or substitute mock is used.
"""
import importlib.util
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from candidate_review import write_json


def image_ref(manifest, name):
    entry = manifest["images"][name]
    digest = entry["digest"]
    tag = entry["tag"]
    if not re.fullmatch(r"sha256:[0-9a-f]{64}", digest):
        raise ValueError("Missing immutable digest for " + name)
    if ":" not in tag or "@" in tag or any(c.isspace() for c in tag):
        raise ValueError("Invalid image tag")
    return tag.rsplit(":", 1)[0] + "@" + digest


def category(stderr):
    # Publish only bounded known categories, not commands, logs or tokens.
    s = stderr.lower()
    for phrases, label in [
        (("manifest unknown", "manifest not found", "not found: manifest"), "manifest_not_found"),
        (("denied", "unauthorized", "authentication required"), "registry_or_access_denied"),
        (("no matching manifest", "platform mismatch"), "platform_mismatch"),
        (("no space left", "disk quota exceeded"), "disk_space"),
        (("network is unreachable", "no such host", "temporary failure in name resolution"), "network_unavailable"),
        (("context deadline exceeded", "i/o timeout", "tls handshake timeout"), "network_timeout"),
        (("port is already allocated", "address already in use"), "port_in_use"),
        (("cannot connect to the docker daemon", "error during connect"), "docker_unavailable"),
        (("invalid mount config", "mount source path does not exist"), "mount_invalid"),
        (("permission denied", "operation not permitted"), "permission_denied"),
        (("no public port", "no port", "cannot publish port", "internal network", "failed to set up container networking"), "network_configuration"),
        (("no such container", "container not found"), "container_missing"),
        (("toomanyrequests", "rate limit"), "registry_rate_limit"),
    ]:
        if any(p in s for p in phrases):
            return label
    return "unclassified"


def describe_command(args):
    executable = Path(args[0]).name
    if executable == "docker":
        if len(args) > 2 and args[1] == "network":
            action = "network_" + args[2]
        elif len(args) > 1:
            action = args[1]
        else:
            action = "unknown"
        return "docker:" + (action if action in {
            "pull", "run", "port", "inspect", "rm", "network_create", "network_rm",
            "image", "create", "start", "exec"} else "other")
    return {"dotnet": "dotnet:test", "python": "python:fixture",
            "python3": "python:fixture"}.get(executable, "fixture:child")


def owner_exit_category(code):
    """Retain bounded owner failure evidence, never raw provider response text."""
    if not isinstance(code, str):
        return "owner_exit"
    if re.fullmatch(r"FAIL: fixture protocol/IO (KeyError|TypeError|ValueError|OSError|RuntimeError|ParseError)", code):
        return code.removeprefix("FAIL: ")
    match = re.fullmatch(r"FAIL: provider HTTP (GET|POST|PUT|DELETE) (Startup/(?:User|Configuration|RemoteAccess|Complete)|System/Info|Users/AuthenticateByName|Library/VirtualFolders|Library/Refresh|UserViews|Items): ([1-5][0-9]{2})", code)
    if match:
        return "provider_http:" + ":".join(match.groups())
    return "owner_fixture_failed"


def run_media_fixture(work, output):
    if os.getenv("MARB_MEDIA_TEST_DISPOSABLE") != "1" or sys.platform != "linux":
        raise ValueError("Disposable Linux media fixture opt-in required")
    output.mkdir(parents=True, exist_ok=True)
    manifest = json.loads((work / "deployment/services/images.json").read_text())
    reference = image_ref(manifest, "MEDIA")
    module_path = work / "tests/media/provider_fixture.py"
    spec = importlib.util.spec_from_file_location("marb_owner_media_fixture", module_path)
    if spec is None or spec.loader is None:
        raise ValueError("Missing actual media fixture")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    if module.IMAGE != reference:
        raise ValueError("Media fixture image differs from deployment pin")
    report = {"schemaVersion": 1, "image": reference, "checks": [], "result": "FAIL"}
    def observed(args, *, timeout=120, env=None, phase=None):
        name = describe_command(args)
        try:
            result = subprocess.run(args, check=False, capture_output=True, text=True, timeout=timeout, env=env)
        except (OSError, subprocess.TimeoutExpired) as e:
            report["checks"].append({"stage": name, "state": "FAIL", "category": type(e).__name__})
            raise
        row = {"stage": name, "exit": result.returncode,
               "state": "PASS" if result.returncode == 0 else "FAIL"}
        if result.returncode:
            row["category"] = category(result.stderr)
        report["checks"].append(row)
        print(f"{row['state']}: {name}" + (" " + row["category"] if result.returncode else ""), flush=True)
        if result.returncode and phase is not None and hasattr(module, "FixtureFailure"):
            raise module.FixtureFailure(str(phase) + ": exit " + str(result.returncode) + "; " + row["category"])
        result.check_returncode()
        return result
    try:
        observed(["docker", "pull", "--platform", "linux/amd64", reference], timeout=600)
        actual = observed(["docker", "image", "inspect", "--format",
                           "{{.Os}}/{{.Architecture}}|{{.Id}}", reference], timeout=30).stdout.strip()
        if not re.fullmatch(r"linux/amd64\|sha256:[0-9a-f]{64}", actual):
            raise ValueError("Unexpected image identity/platform")
        report["imageId"] = actual.split("|")[1]
        module.run = observed
        try:
            module.main()
        except SystemExit as exc:
            # Owner's exit may contain details; preserve only state in our report.
            if exc.code not in (None, 0):
                report["ownerFailure"] = owner_exit_category(exc.code)
                raise RuntimeError("Owner real-provider fixture failed: " + report["ownerFailure"]) from None
        report["result"] = "PASS_OWNER_PROVIDER_FIXTURE"
    finally:
        write_json(output / "real-jellyfin-stages.json", report)
