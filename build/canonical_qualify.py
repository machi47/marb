"""Qualify the single checked-out Marb source, with explicit dependency-lock overlays.

Only generated dependency locks are added to a disposable worktree. The tested
commit and lock hashes are recorded; no peer branch or production ref is edited.
"""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

from candidate_review import ROOT, candidate, git, write_json
from stage_candidate import dotnet_locks, web_locks, overlay_commit

def main():
    p = argparse.ArgumentParser()
    p.add_argument("--group", choices=("dotnet", "web"), required=True)
    p.add_argument("--output", type=Path, required=True)
    a = p.parse_args()
    out = a.output.resolve()
    out.mkdir(parents=True, exist_ok=True)
    report = candidate({"schemaVersion": 1, "mode": "canonical", "heads": []}, out)
    generated = {}
    result = 1
    with tempfile.TemporaryDirectory(prefix="marb-canonical-") as temp:
        work = Path(temp) / "source"
        git("worktree", "add", "--detach", str(work), report["candidateSha"])
        try:
            if a.group == "dotnet":
                dotnet_locks(work, out, generated)
            else:
                web_locks(work, out, generated)
            report["testedSha"] = overlay_commit(work, report, generated)
            env = dict(os.environ)
            for key in ("MARB_PR_BASE_SHA", "MARB_PR_HEAD_SHA", "MARB_PR_HEAD_REF", "MARB_PR_BASE_REF"):
                env.pop(key, None)
            completed = subprocess.run([sys.executable, str(ROOT / "build/marb_ci.py"), a.group,
                                        "--root", str(work), "--output", str(out / "qualification")],
                                       cwd=work, env=env, timeout=2100, check=False)
            child = json.loads((out / "qualification/report.json").read_text(encoding="utf-8"))
            if child["sourceSha"] != report["testedSha"]:
                raise ValueError("Qualification source mismatch")
            report["state"] = child["result"]
            result = completed.returncode
        except (OSError, ValueError, RuntimeError, KeyError, subprocess.SubprocessError) as exc:
            report["state"] = "FAIL"
            report["failure"] = str(exc)
            print("FAIL:", exc, flush=True)
        finally:
            report["generated"] = generated
            report["qualification"] = "development qualification of canonical source; no production release"
            write_json(out / "canonical-report.json", report)
            git("worktree", "remove", "--force", str(work))
    return result

if __name__ == "__main__":
    sys.exit(main())
