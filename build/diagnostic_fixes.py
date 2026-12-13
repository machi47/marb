"""Apply reviewed diagnostic-only fixes to fresh detached candidate worktrees."""
import json
from candidate_review import ROOT, git


def apply_proposals(work, output, group, generated, record_file):
    manifest = json.loads((ROOT / "engineering/integration/diagnostic-proposals.json").read_text(encoding="utf-8"))
    if manifest.get("schemaVersion") != 1:
        raise ValueError("Unsupported diagnostic proposal manifest")
    applied = []
    for proposal in manifest["proposals"]:
        if group not in proposal["groups"]:
            continue
        rel = proposal["path"]
        path = work / rel
        if not path.exists():
            continue
        if path.is_symlink() or not path.resolve().is_relative_to(work.resolve()):
            raise ValueError("Unsafe diagnostic patch path")
        actual = git("rev-parse", "HEAD:" + rel, cwd=work).decode().strip()
        if actual != proposal["preimage"]:
            raise ValueError("Diagnostic preimage changed: " + rel + "; review owner correction before retest")
        text = path.read_text(encoding="utf-8")
        old, replacement = proposal["old"], proposal["replacement"]
        if text.count(old) != 1:
            raise ValueError("Diagnostic replacement not unique: " + rel)
        path.write_text(text.replace(old, replacement, 1), encoding="utf-8", newline="\n")
        record_file(work, output, rel, generated)
        applied.append({"path": rel, "pr": proposal["pr"], "ownerHead": proposal["ownerHead"],
                        "preimage": actual, "sha256": generated[rel]["sha256"], "reason": proposal["reason"]})
        print("DIAGNOSTIC ONLY: " + rel, flush=True)
    return applied
