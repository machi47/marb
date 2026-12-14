"""Build immutable integration candidates without updating a peer or integration ref."""
import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile

from marb_ci import ownership_errors, validate_manifest, write_json

ROOT = Path(__file__).resolve().parents[1]
SHA = re.compile(r"^[0-9a-f]{40}$")


def git(*args, cwd=ROOT, env=None):
    result = subprocess.run(["git", *args], cwd=cwd, env=env, stdout=subprocess.PIPE,
                            stderr=subprocess.PIPE, timeout=90, check=False)
    if result.returncode:
        raise RuntimeError(f"git {args[0]} failed ({result.returncode}): " +
                           result.stderr.decode("utf-8", "replace")[-2000:])
    return result.stdout


def commit_exists(sha):
    if not isinstance(sha, str) or not SHA.fullmatch(sha):
        raise ValueError("Expected an immutable lowercase 40-hex commit")
    try:
        git("cat-file", "-e", sha + "^{commit}")
    except RuntimeError:
        git("fetch", "--no-tags", "origin", sha)
        git("cat-file", "-e", sha + "^{commit}")
    if git("rev-parse", sha).decode().strip() != sha:
        raise ValueError("Candidate commit mismatch")


def candidate(lock, output):
    if lock.get("schemaVersion") != 1:
        raise ValueError("Unsupported candidate lock")
    if lock.get("mode") == "canonical":
        if set(lock) != {"schemaVersion", "mode", "heads"} or lock["heads"] != []:
            raise ValueError("Canonical qualification cannot assemble peer branches")
        base = git("rev-parse", "HEAD").decode().strip()
        commit_exists(base)
        report = {"schemaVersion": 1, "baseSha": base, "heads": [], "checks": [],
                  "candidateSha": base, "candidateTree": git("rev-parse", base + "^{tree}").decode().strip(),
                  "runId": os.getenv("GITHUB_RUN_ID"), "runnerOs": os.getenv("RUNNER_OS"),
                  "sourceMode": "canonical-checkout"}
        write_json(output / "candidate.json", report)
        return report
    base = lock["baseSha"]
    commit_exists(base)
    manifest = json.loads(git("show", base + ":engineering/lanes.json"))
    validate_manifest(manifest)
    members = lock["heads"]
    if not members or len(members) > 11:
        raise ValueError("Candidate must include 1 to 11 peer lane commits")
    seen = set()
    parent = base
    report = {"schemaVersion": 1, "baseSha": base, "heads": [], "checks": []}
    for member in members:
        branch, head = member["branch"], member["sha"]
        if branch in seen or branch == "lane/12-integration":
            raise ValueError("Duplicate or invalid candidate lane")
        seen.add(branch)
        commit_exists(head)
        paths = [p.decode("utf-8") for p in git("diff", "--no-renames", "--name-only", "-z",
                                                base + "..." + head).split(b"\0") if p]
        errors = ownership_errors(manifest, branch, paths)
        if errors:
            raise ValueError(f"{branch} outside ownership: {errors}")
        if not paths:
            raise ValueError(f"{branch} has no reviewable changes")
        # merge-tree creates only an ephemeral local Git object, never a branch/ref mutation.
        tree = git("merge-tree", "--write-tree", parent, head).decode().strip()
        if not SHA.fullmatch(tree):
            raise ValueError("Candidate has unresolved merge output")
        timestamp = git("show", "-s", "--format=%cI", head).decode().strip()
        env = {**os.environ, "GIT_AUTHOR_NAME": "Marb Candidate CI", "GIT_AUTHOR_EMAIL": "ci@marb.invalid",
               "GIT_COMMITTER_NAME": "Marb Candidate CI", "GIT_COMMITTER_EMAIL": "ci@marb.invalid",
               "GIT_AUTHOR_DATE": timestamp, "GIT_COMMITTER_DATE": timestamp}
        merge = git("-c", "commit.gpgsign=false", "commit-tree", tree, "-p", parent, "-p", head,
                    "-m", "Marb ephemeral qualification candidate", env=env).decode().strip()
        report["heads"].append({"branch": branch, "sha": head, "changedPaths": paths,
                                "mergeTree": tree, "candidateCommit": merge})
        parent = merge
    report["candidateSha"] = parent
    report["candidateTree"] = git("rev-parse", parent + "^{tree}").decode().strip()
    report["runId"] = os.getenv("GITHUB_RUN_ID")
    report["runnerOs"] = os.getenv("RUNNER_OS")
    write_json(output / "candidate.json", report)
    print(f"Candidate {parent}, tree {report['candidateTree']}, base {base}", flush=True)
    return report


def run(lock, output, profile):
    report = candidate(lock, output)
    bad = False
    with tempfile.TemporaryDirectory(prefix="marb-candidate-") as tmp:
        workspace = Path(tmp) / "source"
        git("worktree", "add", "--detach", str(workspace), report["candidateSha"])
        try:
            env = dict(os.environ)
            for key in ("MARB_PR_BASE_SHA", "MARB_PR_HEAD_SHA", "MARB_PR_HEAD_REF", "MARB_PR_BASE_REF"):
                env.pop(key, None)
            if len(lock["heads"]) == 1:
                head = lock["heads"][0]
                env.update(MARB_PR_BASE_SHA=lock["baseSha"], MARB_PR_HEAD_SHA=head["sha"],
                           MARB_PR_HEAD_REF=head["branch"], MARB_PR_BASE_REF="integration/v0.1")
            groups = [("preflight", 120), ("dotnet", 1800)]
            if profile == "host":
                groups.append(("host", 1200))
            for group, timeout in groups:
                path = output / group
                command = ([sys.executable, str(ROOT / "build/host_qualify.py"), "--root", str(workspace),
                            "--output", str(path)] if group == "host" else
                           [sys.executable, "build/marb_ci.py", group, "--output", str(path)])
                result = subprocess.run(command, cwd=workspace, env=env, timeout=timeout, check=False)
                try:
                    child = json.loads((path / "report.json").read_text(encoding="utf-8"))
                    require_sha = child["sourceSha"] == report["candidateSha"]
                    state = child["result"]
                except (OSError, ValueError, KeyError):
                    require_sha, state = False, "FAIL"
                if result.returncode or not require_sha:
                    state = "FAIL"
                    bad = True
                report["checks"].append({"group": group, "state": state, "exit": result.returncode,
                                          "sourceShaVerified": require_sha})
                print(f"{group}: {state}", flush=True)
        finally:
            git("worktree", "remove", "--force", str(workspace))
    report["result"] = "FAIL" if bad else ("BLOCKED" if any(x["state"] == "BLOCKED" for x in report["checks"]) else "PASS")
    report["qualification"] = "ephemeral candidate only; recheck exact peer head and integrated commit"
    write_json(output / "candidate.json", report)
    return int(bad)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--lock", type=Path, default=ROOT / "engineering/integration/candidate.json")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--profile", choices=("core", "host"), default="core")
    args = parser.parse_args()
    try:
        return run(json.loads(args.lock.read_text(encoding="utf-8")), args.output.resolve(), args.profile)
    except (OSError, ValueError, RuntimeError, KeyError, subprocess.SubprocessError) as exc:
        print(f"Candidate failed: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
