"""Verify a real, already-running Marb HTTPS gateway serves the exact web build.

Only for an integration-owned disposable fixture. The synthetic fixture access
token is read from an environment variable, used on known API routes only, and
never printed. TLS hostname/CA validation is mandatory. No redirects, proxy,
credential forwarding, server writes, browser simulation or deployment bypass.
"""
import argparse
import hashlib
import http.client
import json
import os
import pathlib
import re
import ssl
import urllib.parse
import uuid

MAX_FILE = 8 * 1024 * 1024
MAX_BUILD = 64 * 1024 * 1024
MAX_FILES = 1024

def canonical_id(value):
    result = str(uuid.UUID(value))
    if result == str(uuid.UUID(int=0)):
        raise ValueError("Invalid server identity")
    return result

def inventory(build):
    root = pathlib.Path(build)
    if root.is_symlink() or not root.is_dir():
        raise ValueError("Missing trusted web build")
    result = {}
    total = 0
    for item in sorted(root.rglob("*")):
        if item.is_symlink():
            raise ValueError("Web build contains a symlink")
        if item.is_dir():
            continue
        rel = item.relative_to(root).as_posix()
        if not item.is_file():
            raise ValueError("Unexpected web build entry")
        if rel not in ("index.html", "marb.svg", ".nojekyll") and not rel.startswith("_app/"):
            raise ValueError("Unexpected public web build output")
        if rel == ".nojekyll":
            continue  # adapter-static deployment marker, not an app asset
        if item.stat().st_size > MAX_FILE:
            raise ValueError("Web artifact exceeds qualification bound")
        data = item.read_bytes()
        total += len(data)
        if not data or total > MAX_BUILD or len(result) >= MAX_FILES:
            raise ValueError("Invalid or oversized web build")
        route = "/" if rel == "index.html" else "/" + urllib.parse.quote(rel, safe="/")
        result[route] = (len(data), hashlib.sha256(data).hexdigest(), item.suffix)
    if "/" not in result or "/marb.svg" not in result or not any(
        path.startswith("/_app/immutable/") and row[2] == ".js" for path, row in result.items()
    ):
        raise ValueError("Incomplete SvelteKit static build")
    return result

def https_reader(origin, ca_file=None):
    target = urllib.parse.urlsplit(origin)
    if (target.scheme != "https" or not target.hostname or target.username or
        target.password or target.path not in ("", "/") or target.query or target.fragment):
        raise ValueError("Use the exact trusted HTTPS fixture origin")
    context = ssl.create_default_context(cafile=ca_file)
    def read(path, limit, token=None):
        if not path.startswith("/") or path.startswith("//") or any(c in path for c in "\r\n#\\"):
            raise ValueError("Invalid fixture route")
        if token is not None and path not in ("/api/v1/server", "/api/v1/marb-web-delivery-test-missing"):
            raise ValueError("Refusing to forward fixture credentials")
        headers = {"Accept-Encoding": "identity", "Cache-Control": "no-cache"}
        if token is not None:
            headers["Authorization"] = "Bearer " + token
        conn = http.client.HTTPSConnection(target.hostname, target.port or 443, timeout=20, context=context)
        try:
            conn.request("GET", path, headers=headers)
            response = conn.getresponse()
            encoding = response.getheader("Content-Encoding", "identity").lower()
            declared = response.getheader("Content-Length")
            if encoding != "identity" or (declared is not None and
                (not declared.isdecimal() or int(declared) > limit)):
                raise ValueError("Unexpected fixture response bounds")
            data = response.read(limit + 1)
            if len(data) > limit or (declared is not None and len(data) != int(declared)):
                raise ValueError("Incomplete or oversized fixture response")
            mime = response.getheader("Content-Type", "").split(";")[0].strip().lower()
            return response.status, mime, data
        finally:
            conn.close()
    return read

def _json(status, mime, data, expected, expected_mime):
    if status != expected or mime != expected_mime:
        raise ValueError("Gateway API response did not match the expected status and media type")
    value = json.loads(data)
    if not isinstance(value, dict):
        raise ValueError("Invalid gateway JSON object")
    return value

def qualify(build, server_id, fixture_token, read):
    expected = canonical_id(server_id)
    if not re.fullmatch(r"[0-9a-f]{64}", fixture_token):
        raise ValueError("A synthetic fixture access token is required")
    entries = inventory(build)
    expected_mimes = {
        ".html": {"text/html"},
        ".js": {"application/javascript", "text/javascript"},
        ".css": {"text/css"},
        ".json": {"application/json"},
        ".svg": {"image/svg+xml"},
    }
    for path, (size, digest, suffix) in entries.items():
        status, mime, data = read(path, size)
        if status != 200 or len(data) != size or hashlib.sha256(data).hexdigest() != digest:
            raise ValueError("Served web asset does not match the exact static build")
        if suffix in expected_mimes and mime not in expected_mimes[suffix]:
            raise ValueError("Unexpected web asset media type")
    # Public shell and assets must not depend on a bearer. API identity is
    # authenticated and missing API routes must remain errors, never SPA HTML.
    _json(*read("/api/v1/server", 1024 * 1024), 401, "application/problem+json")
    server = _json(*read("/api/v1/server", 1024 * 1024, fixture_token), 200, "application/json")
    if canonical_id(server["id"]) != expected:
        raise ValueError("Unexpected authenticated gateway identity")
    _json(*read("/api/v1/marb-web-delivery-test-missing", 1024 * 1024, fixture_token),
          404, "application/problem+json")
    return {"staticFilesVerified": len(entries), "staticBytesVerified": sum(row[0] for row in entries.values()),
            "sameOriginApiVerified": True, "unauthenticatedApiDenied": True, "apiFallbackDenied": True}

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--origin", required=True)
    parser.add_argument("--build-dir", type=pathlib.Path, required=True)
    parser.add_argument("--server-id", required=True)
    parser.add_argument("--ca-file")
    args = parser.parse_args()
    try:
        result = qualify(args.build_dir, args.server_id, os.environ.get("MARB_FIXTURE_ACCESS_TOKEN", ""),
                         https_reader(args.origin, args.ca_file))
        print(json.dumps(result, sort_keys=True))
    except Exception:
        # Never emit response bodies, credentials or request headers.
        print("FAIL: same-origin web delivery qualification did not complete.")
        return 1
    return 0

if __name__ == "__main__":
    raise SystemExit(main())
