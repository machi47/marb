"""Run a single full-assembly qualification group in an ephemeral candidate worktree."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

from candidate_review import ROOT, candidate, git, write_json


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--group", choices=("preflight", "dotnet", "web", "android", "host"), required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    report = candidate(json.loads((ROOT / "engineering/integration/full-candidate.json").read_text(encoding="utf-8")), output)
    report["harnessSha"] = git("rev-parse", "HEAD").decode().strip()
    report["group"] = args.group
    write_json(output / "candidate.json", report)
    with tempfile.TemporaryDirectory(prefix="marb-full-") as tmp:
        workspace = Path(tmp) / "source"
        git("worktree", "add", "--detach", str(workspace), report["candidateSha"])
        try:
            env = dict(os.environ)
            for key in ("MARB_PR_BASE_SHA", "MARB_PR_HEAD_SHA", "MARB_PR_HEAD_REF", "MARB_PR_BASE_REF"):
                env.pop(key, None)
            path = output / args.group
            if args.group == "host":
                command = [sys.executable, str(ROOT / "build/host_qualify.py"), "--root", str(workspace), "--output", str(path)]
            else:
                command = [sys.executable, str(ROOT / "build/marb_ci.py"), args.group, "--root", str(workspace), "--output", str(path)]
            try:
                result = subprocess.run(command, cwd=workspace, env=env, timeout=2100, check=False)
                child = json.loads((path / "report.json").read_text(encoding="utf-8"))
                ok = child["sourceSha"] == report["candidateSha"] and result.returncode == 0
                state = child["result"] if ok else "FAIL"
                report["checks"].append({"group": args.group, "state": state, "exit": result.returncode, "sourceShaVerified": child["sourceSha"] == report["candidateSha"]})
            except (OSError, ValueError, KeyError, subprocess.SubprocessError) as exc:
                report["checks"].append({"group": args.group, "state": "FAIL", "detail": type(exc).__name__})
                ok, state = False, "FAIL"
        finally:
            git("worktree", "remove", "--force", str(workspace))
    report["result"] = state
    report["qualification"] = "diagnostic source assembly only; no automatic merge or release"
    write_json(output / "candidate.json", report)
    return 0 if ok else 1


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, RuntimeError, KeyError, subprocess.SubprocessError) as exc:
        print(f"Full candidate failed: {exc}", file=sys.stderr)
        sys.exit(1)
