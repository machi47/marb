"""Marb development CI: deterministic discovery, bounded commands and evidence."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
SHA = re.compile(r"^[0-9a-f]{40}$")


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT, timeout=30)


def digest(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def write_json(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value, indent=2, sort_keys=True) + "\n", encoding="utf-8")


def tracked():
    return sorted(x.decode("utf-8") for x in git("ls-files", "-z").split(b"\0") if x)


def within(path, prefix):
    return path.startswith(prefix) if prefix.endswith("/") else path == prefix


def ownership_errors(manifest, branch, paths):
    lanes = [x for x in manifest["lanes"] if x["branch"] == branch]
    if len(lanes) != 1:
        return ["Unrecognized lane: " + branch]
    lane = lanes[0]
    errors = []
    for path in paths:
        owned = any(within(path, x) for x in lane["owns"] + [lane["handoff"]])
        excluded = any(within(path, x) for x in lane["exceptions"])
        if not owned or excluded:
            errors.append(path)
    return errors


def validate_manifest(manifest):
    lanes = manifest["lanes"]
    if manifest["schemaVersion"] != 1 or len(lanes) != 12:
        raise ValueError("Invalid lane manifest version or count")
    if {x["id"] for x in lanes} != {f"{n:02}" for n in range(1, 13)}:
        raise ValueError("Lane IDs do not match the charter")
    for field in ("branch", "handoff", "assignment"):
        if len({x[field] for x in lanes}) != len(lanes):
            raise ValueError("Duplicate " + field)
    for lane in lanes:
        for path in [*lane["owns"], *lane["exceptions"], lane["handoff"], lane["assignment"]]:
            if path.startswith("/") or "\\" in path or ".." in path.split("/"):
                raise ValueError("Unsafe lane path")
        for peer in lanes:
            if peer == lane:
                continue
            for p in lane["owns"]:
                for q in peer["owns"]:
                    if p == q:
                        raise ValueError("Duplicate ownership: " + p)
                    if within(q, p) and not any(within(q, e) for e in lane["exceptions"]):
                        raise ValueError("Unresolved ownership overlap: " + p + " / " + q)


def project_inventory(paths):
    projects = []
    for path in paths:
        if not path.endswith(".csproj") or not path.startswith(("src/", "tests/")):
            continue
        xml = ET.parse(ROOT / path).getroot()
        flags = [x.text for x in xml.iter() if x.tag.split("}")[-1] == "IsTestProject"]
        is_test = path.startswith("tests/") or any((x or "").strip().lower() == "true" for x in flags)
        projects.append({"path": path, "test": is_test})
    return projects


class Evidence:
    def __init__(self, group, output):
        self.output = output
        output.mkdir(parents=True, exist_ok=True)
        self.report = {
            "schemaVersion": 1, "group": group,
            "sourceSha": git("rev-parse", "HEAD").decode().strip(),
            "platform": sys.platform, "runnerOs": os.getenv("RUNNER_OS"),
            "runId": os.getenv("GITHUB_RUN_ID"), "runAttempt": os.getenv("GITHUB_RUN_ATTEMPT"),
            "checks": [], "artifacts": [],
        }

    def record(self, name, state, detail="", **extra):
        self.report["checks"].append({"name": name, "state": state, "detail": detail, **extra})
        print(f"{state}: {name}: {detail}", flush=True)

    def command(self, name, args, cwd=ROOT, timeout=600):
        executable = shutil.which(args[0])
        if executable is None:
            self.record(name, "FAIL", "Executable missing: " + args[0])
            return False
        log = self.output / (f"{len(self.report['checks']):03}-" + re.sub(r"[^A-Za-z0-9_.-]", "_", name) + ".log")
        start = time.monotonic()
        try:
            with log.open("wb") as f:
                result = subprocess.run([executable, *args[1:]], cwd=cwd, stdout=f,
                                        stderr=subprocess.STDOUT, timeout=timeout, check=False,
                                        env={**os.environ, "CI": "true", "DOTNET_CLI_TELEMETRY_OPTOUT": "1"})
            code = result.returncode
        except (OSError, subprocess.TimeoutExpired) as exc:
            self.record(name, "FAIL", type(exc).__name__, log=log.name)
            return False
        self.record(name, "PASS" if code == 0 else "FAIL", f"exit {code}",
                    log=log.name, seconds=round(time.monotonic() - start, 3), command=args)
        return code == 0

    def artifact(self, path, name):
        path = path.resolve(strict=True)
        if not path.is_file():
            raise ValueError("Not a file: " + str(path))
        target = self.output / "packages" / name
        target.parent.mkdir(parents=True, exist_ok=True)
        if target.exists():
            raise ValueError("Artifact collision: " + name)
        shutil.copyfile(path, target)
        self.report["artifacts"].append({"path": target.relative_to(self.output).as_posix(),
                                         "sha256": digest(target), "bytes": target.stat().st_size})

    def finish(self, strict):
        states = [x["state"] for x in self.report["checks"]]
        failed = not states or "FAIL" in states or (strict and "BLOCKED" in states)
        self.report["result"] = "FAIL" if failed else ("BLOCKED" if "BLOCKED" in states else "PASS")
        self.report["qualification"] = "development checks only"
        write_json(self.output / "report.json", self.report)
        return int(failed)


def preflight(evidence, paths):
    manifest = json.loads((ROOT / "engineering/lanes.json").read_text(encoding="utf-8"))
    validate_manifest(manifest)
    for lane in manifest["lanes"]:
        for field in ("assignment", "handoff"):
            if lane[field] not in paths:
                raise ValueError("Missing required file: " + lane[field])
    evidence.record("lane-manifest", "PASS", "12 distinct lanes; ownership overlaps resolved")
    base, head, branch = (os.getenv(k) for k in ("MARB_PR_BASE_SHA", "MARB_PR_HEAD_SHA", "MARB_PR_HEAD_REF"))
    if any((base, head, branch)):
        if not base or not head or not branch or not SHA.fullmatch(base) or not SHA.fullmatch(head):
            raise ValueError("Incomplete/invalid immutable PR refs")
        if branch == manifest["integrationBranch"] and os.getenv("MARB_PR_BASE_REF") == manifest["stableBranch"]:
            evidence.record("lane-ownership", "PASS", "Integration-to-stable PR; cross-lane review required")
        else:
            baseline = json.loads(git("show", base + ":engineering/lanes.json"))
            changes = [x.decode("utf-8") for x in git("diff", "--no-renames", "--name-only", "-z",
                                                      base + "..." + head).split(b"\0") if x]
            errors = ownership_errors(baseline, branch, changes)
            evidence.record("lane-ownership", "FAIL" if errors else "PASS", ", ".join(errors))
    else:
        evidence.record("lane-ownership", "BLOCKED", "No immutable PR refs; no PR ownership assertion")
    inventory = project_inventory(paths)
    write_json(evidence.output / "inventory.json", {"dotnetProjects": inventory,
              "moduleProjects": [p["path"] for p in inventory if "/Marb.Modules." in p["path"]],
              "web": "apps/web/package.json" in paths,
              "mobile": "apps/mobile/app/pubspec.yaml" in paths})
    source = []
    for path in paths:
        file = ROOT / path
        if file.is_symlink() or not file.is_file() or not file.resolve().is_relative_to(ROOT):
            raise ValueError("Unsupported tracked nonregular file: " + path)
        source.append({"path": path, "sha256": digest(file), "bytes": file.stat().st_size})
    write_json(evidence.output / "source-manifest.json", {"sourceSha": evidence.report["sourceSha"], "files": source})
    evidence.command("integration-harness-tests",
                     [sys.executable, "-m", "unittest", "discover", "-s", "tests/integration", "-v"])


def dotnet(evidence, paths):
    projects = project_inventory(paths)
    if not projects:
        evidence.record("dotnet-projects", "BLOCKED", "No tracked .NET projects")
        return
    if not evidence.command("dotnet-version", ["dotnet", "--info"], timeout=60):
        return
    for entry in projects:
        path = entry["path"]
        if not evidence.command("restore:" + path, ["dotnet", "restore", path]):
            continue
        if not evidence.command("build:" + path, ["dotnet", "build", path, "-c", "Release", "--no-restore"]):
            continue
        if entry["test"]:
            results = evidence.output / "trx" / hashlib.sha256(path.encode()).hexdigest()[:16]
            results.mkdir(parents=True, exist_ok=True)
            if evidence.command("test:" + path, ["dotnet", "test", path, "-c", "Release", "--no-build",
                    "--logger", "trx", "--results-directory", str(results)], timeout=900):
                executed = 0
                for trx in results.glob("*.trx"):
                    for node in ET.parse(trx).getroot().iter():
                        if node.tag.split("}")[-1] == "Counters":
                            executed += int(node.attrib.get("executed", "0"))
                evidence.record("test-count:" + path, "PASS" if executed else "FAIL", f"{executed} executed")
    if not any(p["test"] for p in projects):
        evidence.record("dotnet-tests", "BLOCKED", "No tracked .NET test projects")
    if not any(p["path"].endswith("/Marb.Api.csproj") for p in projects):
        evidence.record("gateway-project", "BLOCKED", "No gateway project")
    if not any(p.endswith("packages.lock.json") for p in paths):
        evidence.record("nuget-locks", "BLOCKED", "No NuGet lockfiles; not a reproducible release restore")


def web(evidence, paths):
    if "apps/web/package.json" not in paths:
        evidence.record("web-project", "BLOCKED", "No tracked web package")
        return
    cwd = ROOT / "apps/web"
    if "apps/web/package-lock.json" not in paths:
        evidence.record("npm-lock", "FAIL", "npm ci requires committed package-lock.json")
        return
    if not evidence.command("npm-ci", ["npm", "ci", "--no-audit", "--no-fund"], cwd):
        return
    scripts = json.loads((cwd / "package.json").read_text(encoding="utf-8")).get("scripts", {})
    for name in ("check", "build"):
        if name in scripts:
            evidence.command("web-" + name, ["npm", "run", name], cwd)
        else:
            evidence.record("web-" + name, "FAIL", "Required package script missing")
    test = "test:ci" if "test:ci" in scripts else "test"
    if test in scripts:
        evidence.command("web-test", ["npm", "run", test], cwd)
    else:
        evidence.record("web-test", "BLOCKED", "No test script")


def android(evidence, paths):
    if "apps/mobile/app/pubspec.yaml" not in paths:
        evidence.record("mobile-project", "BLOCKED", "No tracked Flutter app")
        return
    cwd = ROOT / "apps/mobile/app"
    if not evidence.command("flutter-version", ["flutter", "--version"], cwd, 120):
        return
    if "apps/mobile/app/pubspec.lock" not in paths:
        evidence.record("flutter-lock", "BLOCKED", "No committed app lockfile")
    if not evidence.command("flutter-pub-get", ["flutter", "pub", "get"], cwd):
        return
    evidence.command("flutter-analyze", ["flutter", "analyze"], cwd)
    evidence.command("flutter-test", ["flutter", "test"], cwd)
    if not any(p.startswith("apps/mobile/app/android/") for p in paths):
        evidence.record("android-platform", "BLOCKED", "Android platform project not committed")
        return
    if evidence.command("android-debug-apk", ["flutter", "build", "apk", "--debug"], cwd, 1200):
        apk = cwd / "build/app/outputs/flutter-apk/app-debug.apk"
        evidence.artifact(apk, "marb-development-debug.apk")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("group", choices=("preflight", "dotnet", "web", "android"))
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--strict", action="store_true", help="Also fail absent dependencies")
    args = parser.parse_args()
    evidence = Evidence(args.group, args.output.resolve())
    try:
        if git("status", "--porcelain", "--untracked-files=no").strip():
            raise ValueError("Tracked checkout dirty before checks")
        globals()[args.group](evidence, tracked())
        if git("status", "--porcelain", "--untracked-files=no").strip():
            evidence.record("tracked-source-clean", "FAIL", "Build modified tracked source or lockfiles")
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError, ET.ParseError) as exc:
        evidence.record("harness-error", "FAIL", str(exc))
    return evidence.finish(args.strict)


if __name__ == "__main__":
    sys.exit(main())
