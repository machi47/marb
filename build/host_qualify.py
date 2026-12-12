"""Host dev qualification. Never installs services, alters host settings or uses household data."""
import argparse
import bz2
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import urllib.request

import marb_ci

HERE = Path(__file__).resolve().parent
RESTIC_URL = "https://github.com/restic/restic/releases/download/v0.18.1/restic_0.18.1_linux_amd64.bz2"
RESTIC_SHA256 = "680838f19d67151adba227e1570cdd8af12c19cf1735783ed1ba928bc41f363d"
RESTIC_BYTES = 10138120


def acquire_restic(root):
    archive = root / "restic.bz2"
    h = hashlib.sha256()
    total = 0
    with urllib.request.urlopen(RESTIC_URL, timeout=30) as response, archive.open("xb") as output:
        if not response.url.startswith("https://"):
            raise ValueError("Non-HTTPS Restic download")
        while block := response.read(65536):
            total += len(block)
            if total > RESTIC_BYTES:
                raise ValueError("Restic archive too large")
            h.update(block)
            output.write(block)
    if total != RESTIC_BYTES or h.hexdigest() != RESTIC_SHA256:
        raise ValueError("Restic upstream archive identity mismatch")
    executable = root / "restic"
    total = 0
    with bz2.open(archive, "rb") as source, executable.open("xb") as output:
        while block := source.read(65536):
            total += len(block)
            if total > 100 * 1024 * 1024:
                raise ValueError("Restic expansion exceeds budget")
            output.write(block)
    executable.chmod(0o700)
    version = subprocess.check_output([str(executable), "version"], timeout=15, text=True)
    if not version.startswith("restic 0.18.1 "):
        raise ValueError("Restic runtime version mismatch")
    return executable


def backup(e, root, paths):
    rel = "src/host/Marb.Backup/go.mod"
    if rel not in paths:
        e.record("backup-project", "BLOCKED", "No tracked Go backup project")
        return
    cwd = (root / rel).parent
    env = {"GOTOOLCHAIN": "local", "GOPROXY": "off", "GOSUMDB": "off"}
    if not e.command("go-version", ["go", "version"], cwd, 30, env):
        return
    with tempfile.TemporaryDirectory(prefix="marb-backup-ci-") as tmp:
        temp = Path(tmp)
        if sys.platform.startswith("linux"):
            try:
                restic = acquire_restic(temp)
                e.record("restic-fixture", "PASS", "Verified upstream archive + runtime version",
                         archiveSha256=RESTIC_SHA256, executableSha256=marb_ci.digest(restic))
                testenv = {**env, "MARB_TEST_RESTIC": str(restic)}
                if e.command("go-backup-tests", ["go", "test", "-count=1", "-race", "-json", "./..."],
                             cwd, 600, testenv):
                    log = e.output / e.report["checks"][-1]["log"]
                    events = []
                    for line in log.read_text(encoding="utf-8", errors="replace").splitlines():
                        try:
                            events.append(json.loads(line))
                        except ValueError:
                            pass
                    passed = {x.get("Test") for x in events if x.get("Action") == "pass" and x.get("Test")}
                    e.record("real-restic-recovery", "PASS" if "TestRealResticRecovery" in passed else "FAIL",
                             f"{len(passed)} distinct tests passed; real Restic test must execute")
            except (OSError, ValueError, subprocess.SubprocessError) as exc:
                e.record("restic-fixture", "FAIL", type(exc).__name__ + ": " + str(exc))
            e.command("go-vet", ["go", "vet", "./..."], cwd, 180, env)
        else:
            e.record("real-restic-recovery", "BLOCKED", "Backup live runtime currently Linux-only")
        for os_name in ("linux", "windows") if sys.platform.startswith("linux") else ("windows",):
            name = "marb-backup-development" + (".exe" if os_name == "windows" else "")
            a, b = temp / (os_name + "-a"), temp / (os_name + "-b")
            a.mkdir()
            b.mkdir()
            buildenv = {**env, "CGO_ENABLED": "0", "GOOS": os_name, "GOARCH": "amd64"}
            first = e.command("go-build-" + os_name, ["go", "build", "-trimpath", "-buildvcs=false",
                              "-o", str(a / name), "."], cwd, 300, buildenv)
            if first and e.command("go-repeat-" + os_name, ["go", "build", "-trimpath", "-buildvcs=false",
                                      "-o", str(b / name), "."], cwd, 300, buildenv):
                same = marb_ci.digest(a / name) == marb_ci.digest(b / name)
                e.record("go-repeat-hash-" + os_name, "PASS" if same else "FAIL",
                         "Same pinned runner/toolchain; not production reproducibility")
                if same:
                    e.artifact(a / name, os_name + "/" + name)


def deployment(e, root, paths):
    shell = [p for p in paths if p.startswith(("deployment/linux/", "deployment/services/")) and p.endswith(".sh")]
    ps = [p for p in paths if p.startswith(("deployment/windows/", "tests/windows/")) and p.endswith(".ps1")]
    if ps:
        e.command("powershell-syntax", ["pwsh", "-NoProfile", "-NonInteractive", "-File",
                  str(HERE / "validate_powershell.ps1"), "-Root", str(root)], root, 60)
    else:
        e.record("powershell-syntax", "BLOCKED", "No tracked PowerShell scripts")
    if sys.platform.startswith("linux"):
        for path in shell:
            e.command("bash-syntax:" + path, ["bash", "-n", path], root, 30)
    else:
        e.record("bash-syntax", "NOT_APPLICABLE", "Linux runner checks shell syntax")
    compose_path = root / "deployment/services/compose.json"
    images_path = root / "deployment/services/images.json"
    if not compose_path.is_file() or not images_path.is_file():
        e.record("service-fabric", "BLOCKED", "Service compose/manifest absent")
        return
    compose = json.loads(compose_path.read_text(encoding="utf-8"))
    images = json.loads(images_path.read_text(encoding="utf-8"))["images"]
    bad = []
    for name, service in compose["services"].items():
        if service.get("privileged") or service.get("network_mode") == "host" or service.get("pid") == "host":
            bad.append(name + ": privileged/host namespace")
        for port in service.get("ports", []):
            if isinstance(port, dict):
                if port.get("host_ip") not in ("127.0.0.1", "::1"):
                    bad.append(name + ": non-loopback published port")
            elif not str(port).startswith(("127.0.0.1:", "[::1]:")):
                bad.append(name + ": non-loopback published port")
        for volume in service.get("volumes", []):
            source = volume.get("source", "") if isinstance(volume, dict) else str(volume).split(":")[0]
            if source in ("/", "/var/run/docker.sock", "/run/docker.sock"):
                bad.append(name + ": dangerous host mount")
    e.record("service-isolation-static", "FAIL" if bad else "PASS",
             "; ".join(bad) if bad else "No privileged, host-network, non-loopback engine port or Docker socket in source")
    unresolved = [key for key, image in images.items()
                  if not re.fullmatch(r"sha256:[0-9a-f]{64}", image.get("digest", ""))]
    e.record("service-image-lock", "BLOCKED" if unresolved else "PASS",
             "Unresolved digests: " + ", ".join(unresolved) if unresolved else "Manifest has all digest fields; actual pulls still pending")
    e.record("clean-install-rollback", "BLOCKED", "Requires real host installer, qualified image pulls and actual service lifecycle")
    e.record("physical-windows-wsl", "BLOCKED", "Hosted runner is not a physical WSL/reboot/gaming host")
    e.record("physical-backup-disks", "BLOCKED", "Restic synthetic test substitutes disk attestation")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    root = args.root.resolve()
    marb_ci.ROOT = root
    e = marb_ci.Evidence("host", args.output.resolve())
    try:
        paths = marb_ci.tracked()
        deployment(e, root, paths)
        backup(e, root, paths)
        if marb_ci.git("status", "--porcelain", "--untracked-files=no").strip():
            e.record("tracked-source-clean", "FAIL", "Host checks modified tracked source")
    except (OSError, ValueError, KeyError, RuntimeError, subprocess.SubprocessError) as exc:
        e.record("host-harness-error", "FAIL", str(exc))
    return e.finish(False)


if __name__ == "__main__":
    sys.exit(main())
