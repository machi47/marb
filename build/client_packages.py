"""Execute each actual Flutter package suite independently on an immutable worktree.

Tests are not inferred from a successful shell compile. Package-local resolver
outputs are recorded; the shell's separate unified resolver is still required.
"""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import sys

from candidate_review import git, write_json
from stage_candidate import execute


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--root", type=Path, required=True)
    p.add_argument("--output", type=Path, required=True)
    a = p.parse_args()
    root, out = a.root.resolve(strict=True), a.output.resolve()
    out.mkdir(parents=True, exist_ok=True)
    source = git("rev-parse", "HEAD", cwd=root).decode().strip()
    packages = sorted((root / "apps/mobile/packages").glob("marb_*/pubspec.yaml"))
    report = {"schemaVersion": 1, "sourceSha": source, "result": "FAIL", "packages": []}
    if not packages:
        raise ValueError("No actual Flutter packages")
    failed = False
    for spec in packages:
        cwd = spec.parent
        name = cwd.name
        target = out / name
        target.mkdir()
        item = {"name": name, "path": cwd.relative_to(root).as_posix(),
                "pubspecSha256": hashlib.sha256(spec.read_bytes()).hexdigest(), "checks": {}}
        try:
            execute(["flutter", "pub", "get"], cwd, target, "pub-get", 300)
            item["checks"]["pubGet"] = "PASS"
            lock = cwd / "pubspec.lock"
            if not lock.is_file():
                raise ValueError("Resolver did not create package lock")
            data = lock.read_bytes()
            (target / "pubspec.lock").write_bytes(data)
            item["lockSha256"] = hashlib.sha256(data).hexdigest()
            try:
                execute(["flutter", "analyze"], cwd, target, "analyze", 240)
                item["checks"]["analyze"] = "PASS"
            except (OSError, RuntimeError, subprocess.SubprocessError) as e:
                item["checks"]["analyze"] = "FAIL"
                item["analysisFailure"] = str(e)
                failed = True
            # A lint or analyzer failure must not suppress the independent test evidence.
            tests = list((cwd / "test").rglob("*_test.dart")) if (cwd / "test").is_dir() else []
            if tests:
                execute(["flutter", "test", "--reporter", "expanded"], cwd, target, "test", 600)
                item["checks"]["test"] = "PASS"
                item["testFiles"] = [x.relative_to(cwd).as_posix() for x in sorted(tests)]
            else:
                item["checks"]["test"] = "BLOCKED_NO_PACKAGE_TESTS"
        except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as e:
            item["failure"] = str(e)
            failed = True
        finally:
            report["packages"].append(item)
    # Resolver-only edits are allowed in the disposable worktree but not peer code.
    changes = [x.decode() for x in git("diff", "--name-only", "-z", cwd=root).split(b"\0") if x]
    unexpected = [x for x in changes if Path(x).name != "pubspec.lock"]
    report["unexpectedTrackedChanges"] = unexpected
    report["result"] = "FAIL" if failed or unexpected else ("BLOCKED" if any(
        "BLOCKED_NO_PACKAGE_TESTS" in p["checks"].values() for p in report["packages"]) else "PASS")
    write_json(out / "report.json", report)
    return int(report["result"] == "FAIL")


if __name__ == "__main__":
    sys.exit(main())
