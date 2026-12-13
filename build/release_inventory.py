"""Inventory exact dependency lock evidence, never assert license/security clearance."""
import argparse
import base64
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys

HEX = re.compile(r"^[a-f0-9]{64}$")


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def git(root, *args):
    return subprocess.check_output(["git", *args], cwd=root, timeout=45)


def sri(value, default=None):
    if not isinstance(value, str):
        return []
    hashes = []
    for token in value.split():
        if "-" in token and token.split("-", 1)[0] in ("sha256", "sha384", "sha512"):
            algorithm, encoded = token.split("-", 1)
        elif default:
            algorithm, encoded = default, token
        else:
            continue
        try:
            raw = base64.b64decode(encoded, validate=True)
        except (ValueError, TypeError):
            continue
        if len(raw) != int(algorithm[3:]) // 8:
            continue
        hashes.append({"algorithm": algorithm, "value": raw.hex(), "scope": "resolver package archive"})
    return sorted(hashes, key=lambda item: (item["algorithm"], item["value"]))


def nuget_rows(path, data):
    if data.get("version") not in (1, 2) or not isinstance(data.get("dependencies"), dict):
        raise ValueError("Unsupported NuGet lock: " + path)
    for framework, packages in sorted(data["dependencies"].items()):
        for name, pkg in sorted(packages.items()):
            if pkg.get("type") == "Project":
                continue
            version = pkg.get("resolved")
            if not isinstance(version, str) or not version:
                raise ValueError("Missing resolved NuGet version: " + name)
            hashes = sri(pkg.get("contentHash"), "sha512")
            yield {"ecosystem": "nuget", "name": name.lower(), "version": version,
                   "lockPath": path, "target": framework, "kind": pkg.get("type", "Unknown"),
                   "archiveHashes": hashes, "declaredLicense": None,
                   "licenseSource": None, "dependencies": pkg.get("dependencies", {})}


def npm_rows(path, data):
    if data.get("lockfileVersion") != 3 or not isinstance(data.get("packages"), dict):
        raise ValueError("Expected npm lockfile v3: " + path)
    for location, pkg in sorted(data["packages"].items()):
        if not location:
            continue
        if pkg.get("link"):
            yield {"ecosystem": "npm-local", "name": location, "version": None,
                   "lockPath": path, "target": location, "kind": "local-link",
                   "archiveHashes": [], "declaredLicense": None, "licenseSource": None}
            continue
        name = pkg.get("name") or location.rsplit("node_modules/", 1)[-1]
        version = pkg.get("version")
        if not isinstance(name, str) or not name or not isinstance(version, str) or not version:
            raise ValueError("Unresolved npm package: " + location)
        declared = pkg.get("license") if isinstance(pkg.get("license"), str) else None
        yield {"ecosystem": "npm", "name": name, "version": version,
               "lockPath": path, "target": location,
               "kind": "development" if pkg.get("dev") else "runtime",
               "optional": bool(pkg.get("optional")), "archiveHashes": sri(pkg.get("integrity")),
               "declaredLicense": declared, "licenseSource": "npm lock metadata" if declared else None,
               "dependencies": pkg.get("dependencies", {})}


def collect(root):
    root = root.resolve(strict=True)
    paths = [x.decode("utf-8") for x in git(root, "ls-files", "-z").split(b"\0") if x]
    locks, components, gaps = [], [], []
    for rel in sorted(paths):
        name = Path(rel).name
        if name not in ("packages.lock.json", "package-lock.json", "pubspec.lock", "go.sum", "go.mod"):
            continue
        file = root / rel
        if file.is_symlink() or not file.is_file() or not file.resolve().is_relative_to(root):
            raise ValueError("Invalid lock source: " + rel)
        if file.stat().st_size > 16 * 1024 * 1024:
            raise ValueError("Lock exceeds review budget: " + rel)
        raw = file.read_bytes()
        locks.append({"path": rel, "sha256": sha256(raw), "bytes": len(raw)})
        if name == "packages.lock.json":
            components.extend(nuget_rows(rel, json.loads(raw)))
        elif name == "package-lock.json":
            components.extend(npm_rows(rel, json.loads(raw)))
        else:
            # Hash exact resolver inputs; do not infer versions from YAML or
            # claim a complete Go/Dart transitive graph without the native tool.
            gaps.append({"path": rel, "reason": "native ecosystem graph/license review required"})
    image_path = "deployment/services/images.json"
    images = []
    if image_path in paths:
        file = root / image_path
        if file.is_symlink() or not file.resolve().is_relative_to(root):
            raise ValueError("Invalid image manifest path")
        raw = file.read_bytes()
        data = json.loads(raw)
        locks.append({"path": image_path, "sha256": sha256(raw), "bytes": len(raw)})
        for name, image in sorted(data["images"].items()):
            digest = image.get("digest", "")
            if not isinstance(digest, str) or not digest.startswith("sha256:") or not HEX.fullmatch(digest[7:]):
                gaps.append({"path": image_path, "reason": "Unresolved image identity: " + name})
            images.append({"name": name, "tag": image.get("tag"), "digest": digest,
                           "declaredLicense": image.get("license"), "sourceCommit": image.get("source_commit"),
                           "scope": "manifest-declared identity; not image filesystem SBOM"})
    if not locks:
        gaps.append({"path": None, "reason": "No tracked resolver lock evidence"})
    for component in components:
        if not component["archiveHashes"]:
            gaps.append({"path": component["lockPath"], "reason": "No archive hash: " + component["name"]})
    return {"schemaVersion": 1,
            "sourceSha": git(root, "rev-parse", "HEAD").decode().strip(),
            "treeSha": git(root, "rev-parse", "HEAD^{tree}").decode().strip(),
            "locks": locks, "components": components, "images": images, "gaps": gaps,
            "licenseReview": "REQUIRED",
            "securityReview": "REQUIRED",
            "scope": "resolver-declared development dependency inventory; not a complete release SBOM or license attestation"}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parents[1])
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    try:
        report = collect(args.root)
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(json.dumps(report, indent=2, sort_keys=True) + "\n", encoding="utf-8")
        print(f"Inventory: {len(report['locks'])} source manifests, {len(report['components'])} package occurrences, {len(report['images'])} image declarations; review required.")
        return 0
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as exc:
        print("Inventory failed: " + str(exc), file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
