"""Single dependency-stage acceptance against the current integration base.

Never alters peer source or refs. Real generated locks form a separate candidate
overlay; acceptance of a peer head requires review of the exact source and all
applicable checks, and a later integrated commit rerun.
"""
import argparse
import json
from pathlib import Path
import subprocess
import sys
import tempfile
from candidate_review import ROOT, candidate, git, write_json
from stage_candidate import dotnet_locks, execute, overlay_commit
from release_inventory import collect
from provider_diagnostics import run_media_fixture


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--focus", choices=("core", "identity", "security", "provider"), required=True)
    p.add_argument("--output", type=Path, required=True)
    a = p.parse_args()
    output = a.output.resolve()
    lock = json.loads((ROOT / "engineering/integration/focused-candidates.json").read_text())[a.focus]
    report = candidate(lock, output)
    report.update(harnessSha=git("rev-parse", "HEAD").decode().strip(), state="FAIL",
                  focus=a.focus, qualification="no source patches; applicable development checks only")
    generated = {}
    status = 1
    with tempfile.TemporaryDirectory(prefix="marb-focused-") as tmp:
        work = Path(tmp) / "source"
        git("worktree", "add", "--detach", str(work), report["candidateSha"])
        try:
            if a.focus == "provider":
                # Diagnose FFmpeg/FFprobe fixture generation independently, then
                # run the owner's actual disposable Jellyfin fixture.
                execute(["ffmpeg", "-version"], work, output, "ffmpeg-version", 30)
                execute(["ffprobe", "-version"], work, output, "ffprobe-version", 30)
                execute([sys.executable, "tests/media/fixtures.py", str(Path(tmp) / "synthetic-media")],
                        work, output, "synthetic-media", 180)
                dotnet_locks(work, output, generated)
                report["testedSha"] = overlay_commit(work, report, generated)
                run_media_fixture(work, output)
                report["state"] = "PASS_OWNER_PROVIDER_FIXTURE"
            else:
                dotnet_locks(work, output, generated)
                report["testedSha"] = overlay_commit(work, report, generated)
                write_json(output / "dependency-inventory.json", collect(work))
                execute([sys.executable, str(ROOT / "build/marb_ci.py"), "dotnet",
                         "--root", str(work), "--output", str(output / "dotnet")],
                        work, output, "dotnet-qualification", 1800)
                child = json.loads((output / "dotnet/report.json").read_text())
                if child["sourceSha"] != report["testedSha"] or child["result"] == "FAIL":
                    raise ValueError("Focused qualification did not pass on exact overlay")
                report["state"] = child["result"]
            status = 0
        except (OSError, RuntimeError, ValueError, KeyError, subprocess.SubprocessError) as exc:
            report["failure"] = str(exc)
            print("FAIL:", exc, flush=True)
        finally:
            report["generated"] = generated
            write_json(output / "focused-report.json", report)
            git("worktree", "remove", "--force", str(work))
    return status


if __name__ == "__main__":
    sys.exit(main())
