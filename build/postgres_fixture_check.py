"""Real fixture lifecycle qualification: stable port and persisted synthetic row."""
import argparse
import json
from pathlib import Path
import socket
from postgres_fixture import PostgresFixture
from marb_ci import git, write_json


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--output", required=True, type=Path)
    out = p.parse_args().output
    with PostgresFixture("marb_e2e_test_fixture") as db:
        def sql(statement):
            return db.docker("exec", db.container, "psql", "-v", "ON_ERROR_STOP=1",
                             "-U", "marb_ci", "-d", db.database, "-Atqc", statement)
        with socket.create_connection(("127.0.0.1", db.port), timeout=5):
            pass
        sql("CREATE TABLE fixture(value text NOT NULL); INSERT INTO fixture VALUES ('marb-synthetic')")
        db.stop()
        db.start()
        with socket.create_connection(("127.0.0.1", db.port), timeout=5):
            pass
        if sql("SELECT value FROM fixture") != "marb-synthetic":
            raise RuntimeError("Fixture row did not survive DB restart")
        result = {"sourceSha": git("rev-parse", "HEAD").decode().strip(),
                  "image": db.image, "imageId": db.image_id,
                  "state": "PASS", "scope": "disposable fixture fixed-port restart and persisted row only"}
    write_json(out / "postgres-fixture.json", result)
    print(json.dumps(result), flush=True)


if __name__ == "__main__":
    main()
