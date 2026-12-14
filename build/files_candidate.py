"""Build canonical files gateway against an immutable current full assembly."""
import argparse
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from candidate_review import ROOT, candidate, git, write_json
from stage_candidate import execute, dotnet_locks, overlay_commit, record_file


def main():
    p=argparse.ArgumentParser()
    p.add_argument("--output",type=Path,required=True)
    a=p.parse_args()
    out=a.output.resolve()
    out.mkdir(parents=True,exist_ok=True)
    lock=json.loads((ROOT/"engineering/integration/gateway-candidate.json").read_text())
    report=candidate(lock,out)
    report.update(harnessSha=git("rev-parse","HEAD").decode().strip(),state="FAIL",
                  scope="Actual canonical gateway, real provider, synthetic disposable accounts only")
    generated={}
    status=1
    with tempfile.TemporaryDirectory(prefix="marb-nextcloud-candidate-") as td:
        work=Path(td)/"source"
        git("worktree","add","--detach",str(work),report["candidateSha"])
        try:
            for name in ("Marb.FixtureBaseline.csproj","Program.cs"):
                rel="tests/e2e/Marb.FixtureBaseline/"+name
                target=work/rel
                target.parent.mkdir(parents=True,exist_ok=True)
                shutil.copyfile(ROOT/rel,target)
                record_file(work,out,rel,generated)
            dotnet_locks(work,out,generated)
            report["testedSha"]=overlay_commit(work,report,generated)
            for rel,label in (
                ("src/server/Marb.Api/Marb.Api.csproj","gateway"),
                ("src/server/Marb.Modules.Identity/Operator/Marb.Security.Operator.csproj","operator"),
                ("tests/e2e/Marb.FixtureBaseline/Marb.FixtureBaseline.csproj","fixture-baseline")):
                project=work/rel
                execute(["dotnet","restore",str(project),"--locked-mode"],work,out,label+"-restore",300)
                execute(["dotnet","build",str(project),"-c","Release","--no-restore"],work,out,label+"-build",600)
            dll=work/"tests/e2e/Marb.FixtureBaseline/bin/Release/net10.0/Marb.FixtureBaseline.dll"
            execute([sys.executable,str(ROOT/"tests/e2e/nextcloud_gateway.py"),"--root",str(work),
                     "--output",str(out/"fixture"),"--baseline-dll",str(dll)],work,out,"actual-files-gateway",1200)
            child=json.loads((out/"fixture/nextcloud-result.json").read_text())
            if child.get("state")!="PASS":raise ValueError("No actual provider success evidence")
            report["state"]="PASS_SYNTHETIC_PROVIDER_GATEWAY_ONLY"
            report["result"]=child
            status=0
        except (OSError,ValueError,RuntimeError,KeyError,subprocess.SubprocessError) as exc:
            report["failure"]=str(exc)
            print("FAIL:",exc,flush=True)
        finally:
            report["generated"]=generated
            write_json(out/"nextcloud-candidate-report.json",report)
            git("worktree","remove","--force",str(work))
    return status


if __name__=="__main__":
    sys.exit(main())
