"""Build and hash explicit framework-dependent DEVELOPMENT bundles; no installer."""
import argparse
import json
from pathlib import Path
import subprocess
import sys
import tempfile
from candidate_review import ROOT, candidate, git, write_json
from stage_candidate import dotnet_locks, execute, overlay_commit
from diagnostic_fixes import apply_proposals
from release_inventory import collect
from artifact_bundle import inventory, archive, compare


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=True)
    lock = json.loads((ROOT / "engineering/integration/gateway-candidate.json").read_text(encoding="utf-8"))
    report = candidate(lock, out)
    report.update(harnessSha=git("rev-parse", "HEAD").decode().strip(),
                  qualification="UNSIGNED DEVELOPMENT BUILD; not a qualified installer", state="FAIL")
    generated = {}
    status = 1
    with tempfile.TemporaryDirectory(prefix="marb-development-package-") as tmp:
        root = Path(tmp)
        work = root / "source"
        git("worktree", "add", "--detach", str(work), report["candidateSha"])
        try:
            from stage_candidate import record_file
            proposals = apply_proposals(work, out, "gateway", generated, record_file)
            if proposals:
                raise ValueError("Development packages require owner-committed source, not diagnostic fixes")
            dotnet_locks(work, out, generated)
            tested = overlay_commit(work, report, generated)
            report["testedSha"] = tested
            write_json(out / "dependency-inventory.json", collect(work))
            targets = [
                ("gateway", "src/server/Marb.Api/Marb.Api.csproj"),
                ("security-operator", "src/server/Marb.Modules.Identity/Operator/Marb.Security.Operator.csproj"),
            ]
            if sys.platform == "win32":
                targets.append(("windows-supervisor", "src/host/Marb.Host.Windows/Marb.Host.Windows.csproj"))
            packages = out / "development-packages"
            packages.mkdir()
            results = []
            for name, rel in targets:
                project = work / rel
                if not project.is_file():
                    raise ValueError("Required publish project absent: " + rel)
                execute(["dotnet", "restore", str(project), "--locked-mode"], work, out, name+"-locked-restore", 300)
                rows = []
                for attempt in ("first", "second"):
                    publish = root / name / attempt
                    execute(["dotnet", "publish", str(project), "-c", "Release", "--no-restore",
                             "--self-contained", "false", "-p:Deterministic=true",
                             "-p:ContinuousIntegrationBuild=true", "--output", str(publish)],
                            work, out, name+"-"+attempt, 600)
                    rows.append(inventory(publish))
                differences = compare(*rows)
                if differences:
                    results.append({"name": name, "state": "FAIL", "differingFiles": differences})
                    report["packages"] = results
                    raise ValueError("Repeat publish differs: " + name)
                destination = packages / f"marb-{name}-development-{sys.platform}.zip"
                artifact = archive(root / name / "first", destination, rows[0])
                second = root / (name + "-repeat.zip")
                repeated = archive(root / name / "second", second, rows[1])
                if artifact["sha256"] != repeated["sha256"]:
                    raise ValueError("Archive reproduction differs: " + name)
                results.append({"name": name, "state": "PASS", "repeatArchiveSha256": repeated["sha256"],
                                "artifact": artifact, "scope": "same runner and toolchain only"})
                print("PASS: repeated publish and ZIP identity: " + name, flush=True)
            if git("status", "--porcelain", "--untracked-files=no", cwd=work).strip():
                raise ValueError("Publish mutated tracked checkout")
            report["packages"] = results
            report["state"] = "PASS_DEVELOPMENT_PACKAGE_ONLY"
            status = 0
        except (OSError, ValueError, RuntimeError, KeyError, subprocess.SubprocessError) as exc:
            report["failure"] = str(exc)
            print("FAIL:", exc, flush=True)
        finally:
            report["generated"] = generated
            write_json(out / "package-manifest.json", report)
            git("worktree", "remove", "--force", str(work))
    return status


if __name__ == "__main__":
    sys.exit(main())
