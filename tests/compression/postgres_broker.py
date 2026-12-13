#!/usr/bin/env python3
"""Test-only bridge to the integration owner's opt-in disposable PostgresFixture."""
import os
from pathlib import Path
import sys

if os.getenv("MARB_CI_EPHEMERAL_DB") != "1":
    raise SystemExit("Disposable CI database opt-in required")
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "build"))
from postgres_fixture import PostgresFixture

# Random container name/label, explicit loopback binding, pinned upstream image,
# credentials and cleanup are owned by the already-qualified lane 12 fixture.
with PostgresFixture("marb_core_test_compression") as database:
    # Private pipe to the C# fixture, never printed in CI output.
    print(database.connection, flush=True)
    sys.stdin.read()
