"""Independent black-box gateway process + real DB restart and contract smoke test."""
import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import time
import urllib.error
import urllib.request

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "build"))
from postgres_fixture import PostgresFixture

ROUTES = {
    "/health/live": "get", "/health/ready": "get", "/api/v1/server": "get",
    "/api/v1/capabilities": "get", "/api/v1/jobs": "get",
    "/api/v1/jobs/{id}": "get", "/api/v1/jobs/{id}/cancel": "post",
    "/api/v1/storage": "get", "/api/v1/storage/assets": "get",
    "/api/v1/storage/assets/{id}": "get",
}
TEST_ID = "11111111-1111-4111-8111-111111111111"


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}), NoRedirect())


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def request(origin, path, method="GET"):
    req = urllib.request.Request(origin + path, method=method, headers={"Accept": "application/json"})
    try:
        response = OPENER.open(req, timeout=5)
    except urllib.error.HTTPError as exc:
        response = exc
    with response:
        data = response.read(2 * 1024 * 1024 + 1)
        require(len(data) <= 2 * 1024 * 1024, "HTTP response exceeds smoke-test budget")
        return response.status, response.headers, json.loads(data)


def eventually(origin, path, expected, process, budget=75):
    deadline = time.monotonic() + budget
    last = None
    while time.monotonic() < deadline:
        require(process.poll() is None, "Gateway exited before expected health state")
        try:
            status, _, body = request(origin, path)
            last = status
            if status == expected:
                return body
        except (OSError, urllib.error.URLError, ValueError) as exc:
            last = type(exc).__name__
        time.sleep(0.5)
    raise RuntimeError(f"{path}: expected {expected}, last {last}")


def validate_schema(schema):
    require(isinstance(schema.get("openapi"), str), "Missing OpenAPI version")
    paths = schema.get("paths", {})
    for path, method in ROUTES.items():
        require(method in paths.get(path, {}), f"Missing contract operation: {method} {path}")


def assert_denied(origin):
    for path, method in ROUTES.items():
        if not path.startswith("/api/v1/"):
            continue
        status, headers, body = request(origin, path.replace("{id}", TEST_ID), method.upper())
        require(status == 401, f"Unauthenticated {method} {path} returned {status}")
        require(headers.get_content_type() == "application/problem+json", "Wrong error content type")
        require(body.get("status") == 401 and body.get("code") == "unauthenticated",
                "Wrong error contract")
        require(bool(body.get("correlationId")) and headers.get("X-Correlation-Id") == body["correlationId"],
                "Missing or inconsistent correlation ID")
        require(not any(k in body for k in ("exception", "stackTrace", "connectionString", "providerReference")),
                "Sensitive error fields exposed")


@contextmanager
def gateway(db, output, suffix, environment="Development"):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    origin = f"http://127.0.0.1:{port}"
    dll = ROOT / "src/server/Marb.Api/bin/Release/net10.0/Marb.Api.dll"
    require(dll.is_file(), "Build Marb.Api Release before running smoke")
    env = {**os.environ, "ASPNETCORE_ENVIRONMENT": environment, "DOTNET_ENVIRONMENT": environment,
           "ASPNETCORE_URLS": origin, "ConnectionStrings__Marb": db.connection,
           "ConnectionStrings__MarbMigrations": db.connection}
    with (output / f"gateway-{suffix}.log").open("wb") as log:
        proc = subprocess.Popen(["dotnet", str(dll)], cwd=dll.parent, env=env, stdout=log,
                                stderr=subprocess.STDOUT)
        try:
            yield origin, proc
        finally:
            proc.terminate()
            try:
                proc.wait(timeout=20)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait(timeout=10)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, required=True)
    output = parser.parse_args().output
    output.mkdir(parents=True, exist_ok=True)
    with PostgresFixture("marb_e2e_test") as db:
        with gateway(db, output, "initial") as (origin, proc):
            require(eventually(origin, "/health/live", 200, proc) == {"status": "live"}, "Unexpected liveness body")
            require(eventually(origin, "/health/ready", 200, proc) == {"status": "ready"}, "Unexpected readiness body")
            status, _, schema = request(origin, "/openapi/v1.json")
            require(status == 200, "Development schema unavailable")
            validate_schema(schema)
            (output / "openapi.json").write_text(json.dumps(schema, indent=2, sort_keys=True) + "\n", encoding="utf-8")
            assert_denied(origin)
            print("PASS: real gateway health, OpenAPI inventory and anonymous denial", flush=True)
            db.stop()
            eventually(origin, "/health/ready", 503, proc, 30)
            require(eventually(origin, "/health/live", 200, proc, 15) == {"status": "live"}, "Liveness failed during DB outage")
            db.start()
            eventually(origin, "/health/ready", 200, proc)
            print("PASS: DB stop/restart detected; readiness recovered", flush=True)
        with gateway(db, output, "restart") as (origin, proc):
            eventually(origin, "/health/ready", 200, proc)
            assert_denied(origin)
            print("PASS: gateway restart on existing DB", flush=True)
        with gateway(db, output, "production-http", "Production") as (origin, proc):
            body = eventually(origin, "/health/live", 400, proc, 30)
            require(body.get("code") == "https_required", "Production plaintext not rejected")
            print("PASS: production plaintext rejected", flush=True)
    print("Core process tests only; no real household or provider qualification.", flush=True)


if __name__ == "__main__":
    main()
