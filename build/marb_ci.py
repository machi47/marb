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
import tempfile
import time
import xml.etree.ElementTree as ET

if __package__:
    from .postgres_fixture import PostgresFixture
else:
    from postgres_fixture import PostgresFixture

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
        is_fixture = path == "tests/e2e/Marb.FixtureBaseline/Marb.FixtureBaseline.csproj"
        if is_fixture and flags != ["false"]:
            raise ValueError("Fixture executable must explicitly declare IsTestProject=false")
        is_test = not is_fixture and (path.startswith("tests/") or any((x or "").strip().lower() == "true" for x in flags))
        packages = {x.attrib.get("Include", "").lower() for x in xml.iter()
                    if x.tag.split("}")[-1] == "PackageReference"}
        platform = ("windows" if path.startswith(("src/host/Marb.Host.Windows/", "tests/windows/"))
                    else "linux" if path.startswith(("src/host/Marb.Host.Linux/", "tests/linux/"))
                    else "any")
        projects.append({"path": path, "test": is_test, "platform": platform,
                         "xunitNative": "xunit.v3" in packages})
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

    def command(self, name, args, cwd=None, timeout=600, extra_env=None):
        cwd = ROOT if cwd is None else cwd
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
                                        env={**os.environ, "CI": "true", "DOTNET_CLI_TELEMETRY_OPTOUT": "1", **(extra_env or {})})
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
    with tempfile.TemporaryDirectory() as tmp:
        a, b = Path(tmp) / "first.zip", Path(tmp) / "second.zip"
        sha = evidence.report["sourceSha"]
        git("archive", "--format=zip", "-o", str(a), sha)
        git("archive", "--format=zip", "-o", str(b), sha)
        if digest(a) != digest(b):
            evidence.record("source-archive", "FAIL", "Repeated git archive differed")
        else:
            evidence.artifact(a, "marb-development-source.zip")
            evidence.record("source-archive", "PASS", "Repeatable within this Git runtime; not a binary release proof")


def xunit_count(path):
    totals = [x for x in ET.parse(path).getroot().iter() if x.tag.split("}")[-1] == "assembly"]
    if not totals:
        return 0
    if any(int(x.get("failed", "0")) or int(x.get("errors", "0")) for x in totals):
        return 0
    return sum(int(x.get("passed", "0")) for x in totals)


def run_dotnet_test(evidence, entry, env=None, required_test=None):
    path = entry["path"]
    results = evidence.output / "test-results" / hashlib.sha256(path.encode()).hexdigest()[:16]
    results.mkdir(parents=True, exist_ok=True)
    project = ROOT / path
    if entry["xunitNative"]:
        xml = results / "xunit.xml"
        if evidence.command("test:" + path, ["dotnet", "run", "--project", str(project), "-c", "Release",
                                             "--no-build", "--", "-xml", str(xml)],
                            project.parent, 900, env):
            passed = xunit_count(xml)
            evidence.record("test-count:" + path, "PASS" if passed else "FAIL", f"{passed} passed")
            if required_test:
                executed = any(node.tag.split("}")[-1] == "test" and
                               node.get("method") == required_test and node.get("result") == "Pass"
                               for node in ET.parse(xml).getroot().iter())
                evidence.record("required-test:" + required_test, "PASS" if executed else "FAIL",
                                "Named database test must execute successfully, not skip")
    else:
        if evidence.command("test:" + path, ["dotnet", "test", str(project), "-c", "Release", "--no-build",
                                           "--logger", "trx", "--results-directory", str(results)],
                            project.parent, 900, env):
            executed = 0
            for trx in results.glob("*.trx"):
                for node in ET.parse(trx).getroot().iter():
                    if node.tag.split("}")[-1] == "Counters":
                        executed += int(node.attrib.get("passed", "0"))
            evidence.record("test-count:" + path, "PASS" if executed else "FAIL", f"{executed} passed")


def dotnet(evidence, paths):
    projects = project_inventory(paths)
    if not projects:
        evidence.record("dotnet-projects", "BLOCKED", "No tracked .NET projects")
        return
    if not evidence.command("dotnet-version", ["dotnet", "--info"], timeout=60):
        return
    platform = "windows" if sys.platform == "win32" else "linux"
    built = set()
    unlocked = []
    for entry in projects:
        path = entry["path"]
        if entry["platform"] not in ("any", platform):
            evidence.record("platform:" + path, "NOT_APPLICABLE", "Different host OS")
            continue
        project = ROOT / path
        lock = str(Path(path).parent / "packages.lock.json").replace("\\", "/")
        restore = ["dotnet", "restore", str(project)]
        if lock in paths:
            restore.append("--locked-mode")
        else:
            unlocked.append(path)
        if not evidence.command("restore:" + path, restore, project.parent):
            continue
        if not evidence.command("build:" + path, ["dotnet", "build", str(project), "-c", "Release",
                                                  "--no-restore"], project.parent):
            continue
        built.add(path)
        evidence.command("dependencies:" + path, ["dotnet", "list", str(project), "package",
                         "--include-transitive", "--format", "json", "--no-restore"], project.parent, 180)
        if not entry["test"]:
            if path == "tests/e2e/Marb.FixtureBaseline/Marb.FixtureBaseline.csproj":
                evidence.record("fixture-execution:" + path, "BLOCKED", "Executed only by the opt-in real files gateway workflow; not an xUnit project")
            continue
        if path.startswith("tests/core/") and "Marb.Core.Tests" in path:
            if platform != "linux" or os.getenv("MARB_CI_EPHEMERAL_DB") != "1":
                evidence.record("test:" + path, "BLOCKED", "Requires opt-in disposable Linux PostgreSQL; Windows build is not DB qualification")
                continue
            try:
                with PostgresFixture("marb_core_test") as db:
                    evidence.record("postgres-fixture:" + path, "PASS", db.image, imageId=db.image_id)
                    run_dotnet_test(evidence, entry, {"MARB_CORE_TEST_CONNECTION": db.connection,
                                                     "MARB_CORE_TEST_DISPOSABLE": "1"})
            except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as exc:
                evidence.record("postgres-fixture:" + path, "FAIL", type(exc).__name__ + ": " + str(exc))
        elif path == "tests/networking/Marb.Networking.Gateway.Tests/Marb.Networking.Gateway.Tests.csproj":
            if platform != "linux" or os.getenv("MARB_CI_EPHEMERAL_DB") != "1":
                evidence.record("test:" + path, "BLOCKED", "Linux-only gateway DB/TLS suite; no Windows test count claimed")
                evidence.record("networking-db-tls", "BLOCKED", "Requires disposable Linux PostgreSQL and actual TLS")
                continue
            try:
                with PostgresFixture("marb_networking_test") as db:
                    evidence.record("postgres-fixture:" + path, "PASS", db.image, imageId=db.image_id)
                    run_dotnet_test(evidence, entry, {"MARB_NETWORKING_TEST_CONNECTION": db.connection,
                                                     "MARB_NETWORKING_TEST_DISPOSABLE": "1"},
                                    required_test="RealPairingApprovalReplayExpiryAndRevocation")
            except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as exc:
                evidence.record("networking-db-tls", "FAIL", type(exc).__name__ + ": " + str(exc))
        elif path == "tests/photos/Marb.Photos.Qualification.csproj" and "tests/photos/PostgresMetadataTests.cs" in paths:
            if platform == "linux" and os.getenv("MARB_CI_EPHEMERAL_DB") == "1":
                try:
                    with PostgresFixture("marb_photos_test") as db:
                        evidence.record("postgres-fixture:" + path, "PASS", db.image, imageId=db.image_id)
                        run_dotnet_test(evidence, entry, {"MARB_PHOTOS_TEST_CONNECTION": db.connection,
                                                         "MARB_PHOTOS_TEST_DISPOSABLE": "1"},
                                        required_test="IndexedScopePaginationDedupAndRestart")
                except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as exc:
                    evidence.record("photos-db", "FAIL", type(exc).__name__ + ": " + str(exc))
            else:
                run_dotnet_test(evidence, entry)
                evidence.record("photos-db", "BLOCKED", "Requires disposable Linux PostgreSQL")
        elif path == "tests/compression/Marb.Compression.Module.Tests/Marb.Compression.Module.Tests.csproj" and "tests/compression/Marb.Compression.Module.Tests/CoordinatorDatabaseTests.cs" in paths:
            if platform == "linux" and os.getenv("MARB_CI_EPHEMERAL_DB") == "1":
                try:
                    with PostgresFixture("marb_core_test_compression") as db:
                        evidence.record("postgres-fixture:" + path, "PASS", db.image, imageId=db.image_id)
                        run_dotnet_test(evidence, entry, {"MARB_COMPRESSION_TEST_CONNECTION": db.connection,
                                                         "MARB_COMPRESSION_TEST_DISPOSABLE": "1"},
                                        required_test="RealPostgresAdmissionReplayFencingRollbackAndTerminalCleanup")
                except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as exc:
                    evidence.record("compression-db", "FAIL", type(exc).__name__ + ": " + str(exc))
            else:
                run_dotnet_test(evidence, entry)
                evidence.record("compression-db", "BLOCKED", "Requires disposable Linux PostgreSQL")
        elif path == "tests/security/Marb.Security.Tests/Marb.Security.Tests.csproj":
            if platform != "linux" or os.getenv("MARB_CI_EPHEMERAL_DB") != "1":
                run_dotnet_test(evidence, entry)
                evidence.record("security-db-tls", "BLOCKED", "Requires disposable Linux PostgreSQL and actual TLS")
                continue
            try:
                with PostgresFixture("marb_security_test") as db:
                    evidence.record("postgres-fixture:" + path, "PASS", db.image, imageId=db.image_id)
                    run_dotnet_test(evidence, entry, {"MARB_SECURITY_TEST_CONNECTION": db.connection,
                                                     "MARB_SECURITY_TEST_DISPOSABLE": "1"},
                                    required_test="RealDatabaseAndTlsGatewaySecurity")
            except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as exc:
                evidence.record("security-db-tls", "FAIL", type(exc).__name__ + ": " + str(exc))
        else:
            run_dotnet_test(evidence, entry)
    if not any(p["test"] for p in projects):
        evidence.record("dotnet-tests", "BLOCKED", "No tracked .NET test projects")
    gateway = "src/server/Marb.Api/Marb.Api.csproj"
    if gateway not in built:
        evidence.record("gateway-project", "BLOCKED", "No successfully built gateway")
    elif platform == "linux" and os.getenv("MARB_CI_EPHEMERAL_DB") == "1":
        evidence.command("core-process-e2e", [sys.executable, "tests/e2e/core_smoke.py",
                         "--output", str(evidence.output / "core-e2e")], timeout=420)
    else:
        evidence.record("core-process-e2e", "BLOCKED", "Linux disposable DB runner required")
    if unlocked:
        evidence.record("nuget-locks", "BLOCKED", "No committed lock for: " + ", ".join(unlocked))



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
    if not evidence.command("flutter-pub-get", ["flutter", "pub", "get", "--enforce-lockfile"], cwd):
        return
    evidence.command("flutter-analyze", ["flutter", "analyze"], cwd)
    previews = evidence.output / "rendered-screens"
    evidence.command("flutter-test", ["flutter", "test"], cwd,
                     extra_env={"MARB_RENDER_OUTPUT": str(previews)})
    if (cwd / "pubspec.lock").is_file():
        evidence.artifact(cwd / "pubspec.lock", "resolved-app-pubspec.lock")
    if (cwd / "test/consumer_render_test.dart").is_file():
        expected = {f"phone-{mode}-{page}.png"
                    for mode in ("light", "dark")
                    for page in ("home", "photos", "drive", "media", "activity")}
        expected |= {f"unfolded-{mode}-home.png" for mode in ("light", "dark")}
        actual = {p.name for p in previews.glob("*.png")}
        evidence.record("rendered-consumer-screens", "PASS" if expected == actual else "FAIL",
                        f"{len(actual)} of {len(expected)} expected rendered QA screenshots")
        for name in sorted(actual):
            evidence.artifact(previews / name, "screens/" + name)
    if not any(p.startswith("apps/mobile/app/android/") for p in paths):
        evidence.record("android-platform", "BLOCKED", "Android platform project not committed")
        return
    # Flutter 3.38.5's included Gradle build only declares dependency
    # repositories, not plugin-management repositories. Its Kotlin classpath
    # therefore depends on plugin-portal redirects. Add the official Maven
    # Central repository in this disposable SDK only, with an exact preimage
    # check. Never disable HTTPS, pin checking, or substitute a mirror.
    sdk = Path(shutil.which("flutter")).resolve().parents[1]
    settings = sdk / "packages/flutter_tools/gradle/settings.gradle.kts"
    original = settings.read_bytes()
    expected = (
        b"dependencyResolutionManagement {\n"
        b"    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)\n"
        b"    repositories {\n"
        b"        google()\n"
        b"        mavenCentral()\n"
        b"    }\n"
        b"}\n"
    )
    if original != expected:
        evidence.record("flutter-gradle-plugin-repositories", "FAIL",
                        "Unexpected Flutter SDK settings; review rather than patch arbitrary source")
        return
    prefix = b"pluginManagement {\n    repositories {\n        mavenCentral()\n        gradlePluginPortal()\n        google()\n    }\n}\n\n"
    try:
        settings.write_bytes(prefix + original)
        evidence.record("flutter-gradle-plugin-repositories", "PASS",
                        "Exact Flutter 3.38.5 settings preimage; official repositories only",
                        originalSha256=hashlib.sha256(original).hexdigest())
        if evidence.command("android-debug-apk", ["flutter", "build", "apk", "--debug"], cwd, 1200):
            apk = cwd / "build/app/outputs/flutter-apk/app-debug.apk"
            evidence.artifact(apk, "marb-development-debug.apk")
    finally:
        settings.write_bytes(original)


def main():
    global ROOT
    parser = argparse.ArgumentParser()
    parser.add_argument("group", choices=("preflight", "dotnet", "web", "android"))
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--root", type=Path, default=ROOT, help="Explicit candidate worktree for trusted qualification")
    parser.add_argument("--strict", action="store_true", help="Also fail absent dependencies")
    args = parser.parse_args()
    ROOT = args.root.resolve(strict=True)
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
