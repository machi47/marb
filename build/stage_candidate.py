"""Exact-source diagnostic candidate preparation; no branch writes or deploys.

Generated locks and platform files are evidence/proposals for their owners.
A separately recorded overlay commit binds every test to the actual bytes.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from candidate_review import ROOT, candidate, git, write_json
from diagnostic_fixes import apply_proposals

ADAPTER = "src/server/Marb.Modules.Identity/NetworkingAdapter/PairingIdentityAdapter.cs"
ADAPTER_PREIMAGE = "7f7e2ece5c461c3c9860116d822a36a66f7a1476"
MAX_FILE = 8 * 1024 * 1024


def execute(args, cwd, output, name, timeout=600):
    path = output / (name + ".log")
    path.parent.mkdir(parents=True, exist_ok=True)
    executable = shutil.which(args[0])
    if executable is None:
        raise RuntimeError(f"{name}: missing tool {args[0]}")
    with path.open("wb") as log:
        p = subprocess.run([executable, *args[1:]], cwd=cwd, stdout=log, stderr=subprocess.STDOUT,
                           timeout=timeout, check=False,
                           env={**os.environ, "CI": "true", "DOTNET_CLI_TELEMETRY_OPTOUT": "1"})
    print(f"{'PASS' if p.returncode == 0 else 'FAIL'}: {name} exit {p.returncode}", flush=True)
    if p.returncode:
        raise RuntimeError(f"{name} failed; inspect {path.name}")


def record_file(work, output, rel, generated):
    p = work / rel
    if not p.is_file() or p.is_symlink() or not p.resolve().is_relative_to(work.resolve()):
        raise ValueError("Generated path is not a regular file: " + rel)
    if p.stat().st_size > MAX_FILE:
        raise ValueError("Generated file exceeds budget: " + rel)
    data = p.read_bytes()
    target = output / "generated" / rel
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_bytes(data)
    generated[rel] = {"sha256": hashlib.sha256(data).hexdigest(), "bytes": len(data)}
    git("add", "-f", "--", rel, cwd=work)


def prepare_adapter(work, output, generated):
    # Lane 08 may remove the obsolete project entirely (the preferred resolution).
    # Do not resurrect deleted peer source or invent another credential issuer.
    if not (work / ADAPTER).exists():
        if (work / ADAPTER).with_suffix(".csproj").exists() or any((work / ADAPTER).parent.glob("*.csproj")):
            raise ValueError("Adapter source absent but obsolete project still present")
        print("PASS: obsolete adapter removed by owner; use canonical lane 09 authority", flush=True)
        return
    actual = git("rev-parse", "HEAD:" + ADAPTER, cwd=work).decode().strip()
    if actual != ADAPTER_PREIMAGE:
        raise ValueError("Pairing adapter changed; review current contract rather than patch a new preimage")
    shutil.copyfile(ROOT / "build/assembly/PairingIdentityAdapter.cs", work / ADAPTER)
    record_file(work, output, ADAPTER, generated)


def dotnet_locks(work, output, generated):
    os_name = "windows" if sys.platform == "win32" else "linux"
    paths = sorted(x.decode() for x in git("ls-files", "-z", cwd=work).split(b"\0") if x)
    projects = [p for p in paths if p.endswith(".csproj") and p.startswith(("src/", "tests/"))
                and not (os_name == "linux" and p.startswith(("src/host/Marb.Host.Windows/", "tests/windows/")))
                and not (os_name == "windows" and p.startswith(("src/host/Marb.Host.Linux/", "tests/linux/")))]
    if not projects:
        raise ValueError("No .NET projects to lock")
    for index, rel in enumerate(projects):
        project = work / rel
        ET.parse(project)
        execute(["dotnet", "restore", str(project), "--use-lock-file"], project.parent,
                output, f"lock-dotnet-{index:02}", 300)
    for rel in projects:
        lock = (Path(rel).parent / "packages.lock.json").as_posix()
        if lock in generated:
            continue
        p = work / lock
        if not p.is_file():
            raise ValueError("Restore did not produce " + lock)
        data = json.loads(p.read_text(encoding="utf-8"))
        if data.get("version") not in (1, 2) or not isinstance(data.get("dependencies"), dict):
            raise ValueError("Unexpected NuGet lock format: " + lock)
        record_file(work, output, lock, generated)


def web_locks(work, output, generated):
    app = work / "apps/web"
    if not (app / "package.json").is_file():
        raise ValueError("Web app missing")
    execute(["npm", "install", "--package-lock-only", "--ignore-scripts", "--no-audit", "--no-fund"],
            app, output, "resolve-web-lock", 600)
    record_file(work, output, "apps/web/package-lock.json", generated)


def android_scaffold(work, output, generated):
    app = work / "apps/mobile/app"
    if not (app / "pubspec.yaml").is_file():
        raise ValueError("Flutter app missing")
    # Use the experience owner's authoritative platform bootstrap.
    execute([sys.executable, "-B", "tool/bootstrap_platforms.py"], app, output, "owner-platform-bootstrap", 300)
    for platform in ("android", "ios"):
        for source in sorted((app / platform).rglob("*")):
            if not source.is_file() or source.is_symlink():
                continue
            relative = source.relative_to(app / platform)
            if any(x in (".gradle", "build", "local.properties", "key.properties", ".idea", "Pods", ".symlinks") for x in relative.parts) or source.suffix == ".iml":
                continue
            record_file(work, output, source.relative_to(work).as_posix(), generated)
    for rel in ("apps/mobile/app/pubspec.yaml", "apps/mobile/app/lib/feature_registry.dart"):
        record_file(work, output, rel, generated)
    # Exact pub solver; do not override peer pins or synthesize a lock.
    execute(["flutter", "pub", "get"], app, output, "resolve-mobile-lock", 600)
    record_file(work, output, "apps/mobile/app/pubspec.lock", generated)


def overlay_commit(work, report, generated):
    parent = report["candidateSha"]
    staged = {x.decode() for x in git("diff", "--cached", "--name-only", "-z", cwd=work).split(b"\0") if x}
    if not staged.issubset(generated):
        raise ValueError("Unreviewed generated path")
    if git("diff", "--name-only", cwd=work).strip():
        raise ValueError("Unstaged tracked modification in candidate")
    if not staged:
        return parent
    tree = git("write-tree", cwd=work).decode().strip()
    timestamp = git("show", "-s", "--format=%cI", parent, cwd=work).decode().strip()
    env = {**os.environ, "GIT_AUTHOR_NAME": "Marb Integration Candidate",
           "GIT_AUTHOR_EMAIL": "ci@marb.invalid", "GIT_COMMITTER_NAME": "Marb Integration Candidate",
           "GIT_COMMITTER_EMAIL": "ci@marb.invalid", "GIT_AUTHOR_DATE": timestamp,
           "GIT_COMMITTER_DATE": timestamp}
    sha = git("-c", "commit.gpgsign=false", "commit-tree", tree, "-p", parent,
              "-m", "Diagnostic integration preparation overlay", cwd=work, env=env).decode().strip()
    git("checkout", "--detach", sha, cwd=work)
    report["overlayTree"] = tree
    return sha


def linux_host(work, output):
    if sys.platform != "linux":
        raise ValueError("Linux host profile requires Linux")
    execute(["sudo", "-n", "env", "PYTHONDONTWRITEBYTECODE=1", sys.executable, "-B", "-m", "unittest", "discover", "-s", "tests/linux", "-v"],
            work, output, "linux-host-unit-root", 240)
    role_test = work / "tests/linux/qualify_core_role.py"
    if role_test.is_file():
        execute(["sudo", "-n", "env", "PYTHONDONTWRITEBYTECODE=1", sys.executable, "-B",
                 str(role_test), "--disposable-container", "--pull", "--require-security"],
                work, output, "real-core-security-db-role", 420)
    receiver_test = work / "tests/backup/test_receiver.py"
    if receiver_test.is_file():
        execute([sys.executable, "-B", "-m", "unittest", "discover", "-s", "tests/backup", "-p", "test_receiver.py", "-v"],
                work, output, "backup-receiver", 180)
    # Real filesystem clone/rollback tests are included; never run the installer on the CI host.
    execute([sys.executable, str(ROOT / "build/host_qualify.py"), "--root", str(work),
             "--output", str(output / "host")], work, output, "host-qualification", 1200)


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--stage", choices=("security", "host", "full"), required=True)
    p.add_argument("--group", choices=("dotnet", "web", "android", "linux-host", "provider"), required=True)
    p.add_argument("--output", type=Path, required=True)
    a = p.parse_args()
    output = a.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    lock = json.loads((ROOT / "engineering/integration/stage-candidates.json").read_text())[a.stage]
    report = candidate(lock, output)
    report.update(stage=a.stage, group=a.group, harnessSha=git("rev-parse", "HEAD").decode().strip(),
                  state="FAIL", qualification="development candidate only; overlays require owner review")
    generated = {}
    status = 1
    with tempfile.TemporaryDirectory(prefix="marb-stage-") as tmp:
        work = Path(tmp) / "source"
        git("worktree", "add", "--detach", str(work), report["candidateSha"])
        try:
            report["diagnosticProposals"] = apply_proposals(work, output, a.group, generated, record_file)
            if a.group == "dotnet":
                if a.stage in ("security", "full"):
                    prepare_adapter(work, output, generated)
                dotnet_locks(work, output, generated)
            elif a.group == "web":
                web_locks(work, output, generated)
            elif a.group == "android":
                android_scaffold(work, output, generated)
            tested = overlay_commit(work, report, generated)
            report["testedSha"] = tested
            if a.group == "linux-host":
                linux_host(work, output)
                child = json.loads((output / "host/report.json").read_text())
            elif a.group == "provider":
                execute([sys.executable, "-B", "tests/media/provider_fixture.py"], work, output, "actual-jellyfin-provider", 1500)
                child = {"sourceSha": tested, "result": "PASS"}
                write_json(output / "provider/report.json", {"sourceSha": tested, "result": "PASS",
                           "scope": "Real pinned Jellyfin adapter, synthetic test-only Marb identity; not full gateway/provider qualification"})
            else:
                execute([sys.executable, str(ROOT / "build/marb_ci.py"), a.group, "--root", str(work),
                         "--output", str(output / a.group)], work, output, "qualification", 1800)
                child = json.loads((output / a.group / "report.json").read_text())
            if child["sourceSha"] != tested:
                raise ValueError("Qualification report is not bound to tested checkout")
            report["state"] = child["result"]
            status = 1 if child["result"] == "FAIL" else 0
            if report["diagnosticProposals"]:
                report["qualification"] = "PATCHED_DIAGNOSTIC_ONLY; peer-owned fixes require owner commit and requalification"
        except (OSError, ValueError, RuntimeError, KeyError, subprocess.SubprocessError) as exc:
            report["failure"] = str(exc)
            print("FAIL:", exc, flush=True)
        finally:
            report["generated"] = generated
            write_json(output / "stage-report.json", report)
            git("worktree", "remove", "--force", str(work))
    return status


if __name__ == "__main__":
    sys.exit(main())
