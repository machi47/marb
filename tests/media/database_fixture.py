#!/usr/bin/env python3
"""Child-process bridge to lane 12's existing opt-in PostgreSQL fixture.

A private pipe transfers the temporary connection string to its parent test.
Never invoke interactively or against a household database.
"""
import os
import pathlib
import secrets
import sys

ROOT = pathlib.Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "build"))


def main():
    if os.environ.get("MARB_CI_EPHEMERAL_DB") != "1" or not sys.stdout.isatty() and sys.stdin.isatty():
        raise SystemExit("BLOCKED: disposable database opt-in and parent pipe required")
    if sys.stdout.isatty():
        raise SystemExit("BLOCKED: private parent pipe required")
    from postgres_fixture import PostgresFixture
    try:
        with PostgresFixture("marb_security_test_media_" + secrets.token_hex(8)) as db:
            print(db.connection, flush=True)
            sys.stdin.read(1)
    except Exception as exc:
        # No connection string or raw subprocess diagnostics on stderr.
        print("Media fixture failed: " + type(exc).__name__, file=sys.stderr, flush=True)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
