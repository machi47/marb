"""Install a distro-authenticated FFmpeg for synthetic hosted CI only.

The resolved version and binary hashes are recorded. This deliberately does not
select or qualify Marb's production codecs or sandbox. Never run on a household host.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time


def call(args, timeout=180, log=None, attempts=1):
    for attempt in range(1, attempts + 1):
        result = subprocess.run(args, check=False, text=True, stdout=subprocess.PIPE,
                                stderr=subprocess.STDOUT, timeout=timeout)
        if log is not None:
            with log.open("a", encoding="utf-8") as stream:
                stream.write(f"attempt {attempt}: exit {result.returncode}\n")
                stream.write(result.stdout)
        if result.returncode == 0:
            return result.stdout
        if attempt < attempts:
            time.sleep(2 * attempt)
    raise RuntimeError("Authenticated fixture package command failed; see stage log")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=True)
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("RUNNER_OS") != "Linux":
        raise SystemExit("Refusing apt installation outside a Linux hosted Actions fixture")
    # Do not add third-party repositories or bypass apt package authentication.
    call(["sudo", "-n", "apt-get", "-o", "Acquire::Retries=3", "update"],
         240, out / "apt-update.log", attempts=2)
    policy = call(["apt-cache", "policy", "ffmpeg"], 30)
    (out / "apt-policy.log").write_text(policy, encoding="utf-8")
    match = re.search(r"(?m)^\s*Candidate:\s*(\S+)\s*$", policy)
    if not match or not re.fullmatch(r"[0-9][A-Za-z0-9.+:~\-]{1,100}", match.group(1)):
        raise ValueError("No authenticated distro FFmpeg candidate")
    version = match.group(1)
    call(["sudo", "-n", "apt-get", "-o", "Acquire::Retries=3", "install", "-y",
          "--no-install-recommends", "ffmpeg=" + version], 360, out / "apt-install.log", attempts=2)
    actual = call(["dpkg-query", "-W", "-f=${Version}", "ffmpeg"], 30).strip()
    if actual != version:
        raise ValueError("Installed FFmpeg package version differs")
    tools = {}
    for name in ("ffmpeg", "ffprobe"):
        path = Path(shutil.which(name) or "").resolve(strict=True)
        if not path.is_file():
            raise ValueError("Fixture binary missing: " + name)
        with path.open("rb") as f:
            digest = hashlib.file_digest(f, "sha256").hexdigest()
        tools[name] = {"version": call([str(path), "-version"], 30).splitlines()[0],
                       "sha256": digest, "path": str(path)}
    (out / "fixture-toolchain.json").write_text(json.dumps({"package": "ffmpeg", "version": version,
        "tools": tools, "scope": "distro-authenticated synthetic CI tools only; not production codec qualification"},
        indent=2, sort_keys=True) + "\n", encoding="utf-8")
    print("PASS: authenticated fixture FFmpeg package " + version, flush=True)


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as exc:
        print("Fixture setup failed: " + type(exc).__name__ + ": " + str(exc), file=sys.stderr)
        sys.exit(1)
