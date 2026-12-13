"""Opt-in, isolated PostgreSQL for CI; never connects to or removes household data."""
import os
import re
import secrets
import socket
import subprocess
import time

IMAGE = "docker.io/library/postgres:18.7-alpine@sha256:21972f924ebcc8ab732377382b38f1c8e192ec060c4a6e52fe6f593ee9b52272"


class PostgresFixture:
    image = IMAGE

    def __init__(self, database):
        if os.getenv("MARB_CI_EPHEMERAL_DB") != "1":
            raise ValueError("Set MARB_CI_EPHEMERAL_DB=1 only on disposable CI/development hosts")
        if not re.fullmatch(r"marb_(core_test|e2e_test|security_test|networking_test|photos_test)[a-z0-9_]*", database):
            raise ValueError("Unsafe fixture database name")
        self.database = database
        self.name = "marb-ci-" + secrets.token_hex(12)
        self.password = secrets.token_hex(24)
        self.container = None
        self.connection = None
        self.image_id = None
        self.port = None

    def docker(self, *args, timeout=45, env=None):
        # Do not expose stderr containing CLI configuration or credentials.
        p = subprocess.run(["docker", *args], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                           text=True, check=False, timeout=timeout, env=env)
        if p.returncode:
            raise RuntimeError("Docker " + args[0] + " failed with exit " + str(p.returncode))
        return p.stdout.strip()

    def __enter__(self):
        try:
            # Reserve a loopback port before launch, then publish the explicit port.
            # Docker dynamic publish may reallocate on stop/start. The brief bind race
            # is safe: docker run fails if another process takes the port.
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                self.port = sock.getsockname()[1]
            self.container = self.docker("run", "--detach", "--name", self.name,
                "--label", "org.marb.ci=" + self.name, "--platform", "linux/amd64",
                "--publish", f"127.0.0.1:{self.port}:5432", "--env", "POSTGRES_PASSWORD",
                "--env", "POSTGRES_USER=marb_ci", "--env", "POSTGRES_DB=" + self.database,
                self.image, timeout=180, env={**os.environ, "POSTGRES_PASSWORD": self.password})
            if not re.fullmatch(r"[0-9a-f]{64}", self.container):
                raise ValueError("Unexpected container ID")
            self.image_id = self.docker("inspect", "--format", "{{.Image}}", self.container)
            address = self.docker("port", self.container, "5432/tcp")
            if address != f"127.0.0.1:{self.port}":
                raise ValueError("Unexpected PostgreSQL host binding")
            port = self.port
            self.connection = (f"Host=127.0.0.1;Port={port};Database={self.database};"
                               f"Username=marb_ci;Password={self.password};Timeout=3;Command Timeout=10")
            self.wait()
            return self
        except BaseException:
            self.cleanup()
            raise

    def wait(self):
        deadline = time.monotonic() + 75
        while time.monotonic() < deadline:
            try:
                self.docker("exec", self.container, "pg_isready", "-h", "127.0.0.1",
                            "-U", "marb_ci", "-d", self.database, timeout=5)
                return
            except (RuntimeError, subprocess.TimeoutExpired):
                time.sleep(1)
        raise RuntimeError("Disposable database did not become ready")

    def stop(self):
        self.docker("stop", "--time", "10", self.container, timeout=30)

    def start(self):
        self.docker("start", self.container)
        self.wait()
        if self.docker("port", self.container, "5432/tcp") != f"127.0.0.1:{self.port}":
            raise RuntimeError("Fixture port changed after restart; recovery test invalid")

    def cleanup(self):
        # In case docker run timed out, recover only the container carrying our unique label.
        try:
            label = self.docker("inspect", "--format", '{{index .Config.Labels "org.marb.ci"}}', self.name)
        except RuntimeError:
            if self.container:
                raise
            return
        if label != self.name:
            raise RuntimeError("Refusing to remove a container without our unique CI label")
        self.docker("rm", "--force", "--volumes", self.name)
        self.container = None

    def __exit__(self, exc_type, exc, tb):
        self.cleanup()
