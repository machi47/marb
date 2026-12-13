"""Deterministic development archives from isolated publish output only."""
import hashlib
import json
from pathlib import Path
import stat
import zipfile

MAX_FILES = 20000
MAX_TOTAL = 2 * 1024 ** 3
FORBIDDEN_SUFFIXES = {".pfx", ".p12", ".pem", ".key", ".kdbx"}
FORBIDDEN_NAMES = {".env", "secrets.json", "key.properties", "local.properties"}


def sha(path):
    with path.open("rb") as handle:
        return hashlib.file_digest(handle, "sha256").hexdigest()


def inventory(root):
    root = root.resolve(strict=True)
    rows, seen, total = [], set(), 0
    for path in sorted(root.rglob("*")):
        if path.is_symlink():
            raise ValueError("Symlink in publish output")
        if path.is_dir():
            continue
        if not path.is_file() or not path.resolve().is_relative_to(root):
            raise ValueError("Unsupported publish entry")
        rel = path.relative_to(root).as_posix()
        if (path.suffix.lower() in FORBIDDEN_SUFFIXES or path.name.lower() in FORBIDDEN_NAMES
                or ":" in rel or "\\" in rel):
            raise ValueError("Secret-bearing or ambiguous publish path: " + rel)
        if rel.casefold() in seen:
            raise ValueError("Case-colliding publish entry: " + rel)
        seen.add(rel.casefold())
        size = path.stat().st_size
        total += size
        if total > MAX_TOTAL or len(rows) >= MAX_FILES:
            raise ValueError("Publish output exceeds archive budget")
        mode = stat.S_IMODE(path.stat().st_mode)
        rows.append({"path": rel, "sha256": sha(path), "bytes": size,
                     "mode": "0755" if mode & stat.S_IXUSR else "0644"})
    if not rows:
        raise ValueError("Empty publish output")
    return rows


def archive(root, destination, rows):
    root = root.resolve(strict=True)
    if destination.exists():
        raise ValueError("Refusing to overwrite artifact")
    if destination.resolve().is_relative_to(root):
        raise ValueError("Output must be outside published files")
    with zipfile.ZipFile(destination, "x", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as target:
        for item in rows:
            path = root / item["path"]
            if path.is_symlink() or path.stat().st_size != item["bytes"] or sha(path) != item["sha256"]:
                raise ValueError("Publish output changed: " + item["path"])
            info = zipfile.ZipInfo(item["path"], (1980, 1, 1, 0, 0, 0))
            info.create_system = 3
            info.external_attr = (stat.S_IFREG | int(item["mode"], 8)) << 16
            info.compress_type = zipfile.ZIP_DEFLATED
            with path.open("rb") as inp, target.open(info, "w", force_zip64=True) as out:
                import shutil
                shutil.copyfileobj(inp, out, 1024 * 1024)
    return {"name": destination.name, "sha256": sha(destination), "bytes": destination.stat().st_size,
            "files": rows}


def compare(first, second):
    a, b = {x["path"]: x for x in first}, {x["path"]: x for x in second}
    return sorted(name for name in a.keys() | b.keys() if a.get(name) != b.get(name))
