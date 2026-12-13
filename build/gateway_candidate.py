"""Build the canonical owner-maintained gateway against exact peer heads."""
import argparse
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from candidate_review import ROOT, candidate, git, write_json
from stage_candidate import execute, record_file, overlay_commit, dotnet_locks
from diagnostic_fixes import apply_proposals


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
            report["diagnosticProposals"]=apply_proposals(work,out,"gateway",generated,record_file)
            dotnet_locks(work,out,generated)
            report["testedSha"]=overlay_commit(work,report,generated)
            for project_rel in ("src/server/Marb.Api/Marb.Api.csproj",
                                "src/server/Marb.Modules.Identity/Operator/Marb.Security.Operator.csproj"):
                project=work/project_rel
                label=project.stem
                execute(["dotnet","restore",str(project),"--locked-mode"],work,out,label+"-restore",600)
                execute(["dotnet","build",str(project),"-c","Release","--no-restore"],work,out,label+"-build",600)
            execute([sys.executable,str(ROOT/"tests/e2e/assembled_gateway.py"),"--root",str(work),
                     "--output",str(out/"smoke")],work,out,"assembled-gateway-smoke",420)
            report["state"]="PASS_PATCHED_DIAGNOSTIC_ONLY" if report["diagnosticProposals"] else "PASS_DEVELOPMENT_ONLY"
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
