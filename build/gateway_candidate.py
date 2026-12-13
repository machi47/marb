"""Build the actual explicit gateway against exact peer heads without merging."""
import argparse
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from candidate_review import ROOT, candidate, git, write_json
from stage_candidate import execute, record_file, overlay_commit


def main():
    p=argparse.ArgumentParser()
    p.add_argument("--output",type=Path,required=True)
    args=p.parse_args()
    out=args.output.resolve()
    lock=json.loads((ROOT/"engineering/integration/gateway-candidate.json").read_text())
    report=candidate(lock,out)
    report["harnessSha"]=git("rev-parse","HEAD").decode().strip()
    report["state"]="FAIL"
    generated={}
    status=1
    with tempfile.TemporaryDirectory(prefix="marb-gateway-") as tmp:
        work=Path(tmp)/"source"
        git("worktree","add","--detach",str(work),report["candidateSha"])
        try:
            # Own source overlay, not a change to any peer file.
            for source in sorted((ROOT/"build/gateway").iterdir()):
                if not source.is_file():
                    continue
                rel=source.relative_to(ROOT).as_posix()
                dest=work/rel
                dest.parent.mkdir(parents=True,exist_ok=True)
                shutil.copyfile(source,dest)
                record_file(work,out,rel,generated)
            report["testedSha"]=overlay_commit(work,report,generated)
            project=work/"build/gateway/Marb.Gateway.csproj"
            execute(["dotnet","restore",str(project),"--use-lock-file"],work,out,"gateway-restore",600)
            execute(["dotnet","build",str(project),"-c","Release","--no-restore"],work,out,"gateway-build",600)
            execute([sys.executable,str(ROOT/"tests/e2e/assembled_gateway.py"),"--root",str(work),
                     "--output",str(out/"smoke")],work,out,"assembled-gateway-smoke",420)
            report["state"]="PASS_DEVELOPMENT_ONLY"
            status=0
        except (OSError,ValueError,RuntimeError,KeyError,subprocess.SubprocessError) as exc:
            report["failure"]=str(exc)
            print("FAIL:",exc,flush=True)
        finally:
            report["generated"]=generated
            write_json(out/"gateway-report.json",report)
            git("worktree","remove","--force",str(work))
    return status


if __name__=="__main__":
    sys.exit(main())
