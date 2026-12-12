"""Offline evidence integrity gate. Not an attestation or a release signer."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import sys

HEX40 = re.compile(r"^[0-9a-f]{40}$")
HEX64 = re.compile(r"^[0-9a-f]{64}$")


def check(policy, ledger, root, source_sha):
    errors = []
    if not HEX40.fullmatch(source_sha) or ledger.get("sourceSha") != source_sha:
        errors.append("Ledger source SHA mismatch")
    if policy.get("schemaVersion") != 1 or ledger.get("schemaVersion") != 1:
        errors.append("Unsupported policy or ledger version")
    required = policy["requiredGates"]
    if not required or len(required) != len(set(required)):
        errors.append("Invalid required-gate policy")
    entries = ledger.get("gates", [])
    by_name = {}
    root = root.resolve()
    for item in entries:
        gate = item.get("gate")
        if gate in by_name or gate not in required:
            errors.append(f"Duplicate or unknown gate: {gate}")
            continue
        by_name[gate] = item
        if item.get("state") != "PASS" or item.get("sourceSha") != source_sha:
            errors.append(f"{gate}: not passed on exact source")
            continue
        if not item.get("procedure") or not item.get("reviewedBy") or not item.get("environment"):
            errors.append(f"{gate}: missing review/procedure/environment")
        attachments = item.get("evidence", [])
        if not attachments:
            errors.append(f"{gate}: missing evidence")
        for attachment in attachments:
            name = attachment.get("path", "")
            expected = attachment.get("sha256", "")
            path = root / name
            if not name or Path(name).is_absolute() or ".." in Path(name).parts or not HEX64.fullmatch(expected):
                errors.append(f"{gate}: unsafe evidence path or hash")
                continue
            if not path.resolve().is_relative_to(root) or path.is_symlink() or not path.is_file():
                errors.append(f"{gate}: unavailable evidence {name}")
                continue
            with path.open("rb") as f:
                actual = hashlib.file_digest(f, "sha256").hexdigest()
            if actual != expected:
                errors.append(f"{gate}: evidence hash mismatch {name}")
    for gate in required:
        if gate not in by_name:
            errors.append(f"{gate}: missing")
    return errors


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--policy", type=Path, default=Path("release/gates.json"))
    parser.add_argument("--ledger", type=Path, required=True)
    parser.add_argument("--evidence-root", type=Path, required=True)
    parser.add_argument("--source-sha", required=True)
    args = parser.parse_args()
    try:
        errors = check(json.loads(args.policy.read_text(encoding="utf-8")),
                       json.loads(args.ledger.read_text(encoding="utf-8")),
                       args.evidence_root, args.source_sha)
    except (OSError, ValueError, KeyError, TypeError, AttributeError) as exc:
        errors = [str(exc)]
    for error in errors:
        print(error, file=sys.stderr)
    if not errors:
        print("Evidence structure and hashes valid; independent review and publication authorization still required.")
    return int(bool(errors))


if __name__ == "__main__":
    sys.exit(main())
