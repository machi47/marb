"""Independently pull exact declared provider images; report only bounded evidence."""
import argparse
import json
from pathlib import Path
import re
import subprocess
import sys
from candidate_review import ROOT, candidate, git, write_json
from provider_diagnostics import image_ref, category


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--image", choices=("MEDIA","FILES","PHOTO","PHOTO_DB","ML","CACHE","PG","CORE_PG"), required=True)
    p.add_argument("--output", type=Path, required=True)
    a = p.parse_args()
    out = a.output.resolve()
    lock = json.loads((ROOT/"engineering/integration/gateway-candidate.json").read_text())
    report = candidate(lock,out)
    manifest = json.loads(git("show",report["candidateSha"]+":deployment/services/images.json"))
    reference = image_ref(manifest,a.image)
    report.update(image=a.image,reference=reference,state="FAIL",scope="actual image pull and identity only")
    try:
        result=subprocess.run(["docker","pull","--platform","linux/amd64",reference],
                              stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,timeout=900)
        if result.returncode:
            report["failure"]=category(result.stderr)
            print("FAIL: image pull "+a.image+" "+report["failure"],flush=True)
            return 1
        result=subprocess.run(["docker","image","inspect","--format","{{.Os}}/{{.Architecture}}|{{.Id}}",reference],
                              stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,timeout=30,check=True)
        actual=result.stdout.strip()
        if not re.fullmatch(r"linux/amd64\|sha256:[0-9a-f]{64}",actual):
            raise ValueError("Unexpected provider image platform or identity")
        report["imageId"]=actual.split("|")[1]
        report["state"]="PASS_IMAGE_PULL_ONLY"
        print("PASS: "+a.image+" "+actual,flush=True)
        return 0
    except (OSError,ValueError,subprocess.SubprocessError) as exc:
        report["failure"]=type(exc).__name__
        return 1
    finally:
        write_json(out/"image-report.json",report)


if __name__=="__main__":
    sys.exit(main())
