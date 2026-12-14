"""Check the SQLite statements embedded in backup.dart with real SQLite.

This exercises DDL, membership visibility and lease predicates, not Flutter,
sqflite's platform bridge, concurrent isolates, MediaStore or gateway I/O.
Run from any directory: python tests/photos/test_queue_sql.py
"""
from pathlib import Path
import re
import sqlite3
import unittest

SOURCE = Path(__file__).resolve().parents[2] / "apps/mobile/packages/marb_photos/lib/src/backup.dart"
TEXT = SOURCE.read_text(encoding="utf-8")
DDL = re.findall(r"await d\.execute\('(CREATE (?:TABLE|INDEX)[^']+)'\);", TEXT)
CLAIM = re.search(r'tx\.rawQuery\("""(SELECT q\.\* FROM queue q WHERE[\s\S]+?)""",\[now,now\]\)', TEXT).group(1)
FENCE = re.search(r'where:"(local=\? AND revision=\? AND state=\'running\' AND lease=\? AND lease_until>\?)"', TEXT).group(1)
MEMBER = re.search(r"rawQuery\('(SELECT m\.album FROM membership[^']+)'", TEXT).group(1)


class QueueSqlTests(unittest.TestCase):
    def setUp(self):
        self.db = sqlite3.connect(":memory:")
        self.addCleanup(self.db.close)
        self.db.row_factory = sqlite3.Row
        self.db.execute("PRAGMA foreign_keys=ON")
        self.assertEqual(len(DDL), 4)
        for sql in DDL:
            self.db.execute(sql)
        self.db.execute("INSERT INTO selected(album,completed_generation) VALUES('camera',2)")
        for local, generation in [("old", 0), ("moved", 1), ("valid", 2)]:
            self.db.execute("INSERT INTO queue(local,revision,key,state) VALUES(?,?,?,?)",
                            (local, "r", local, "pending"))
            self.db.execute("INSERT INTO membership VALUES(?,?,?,?)",
                            (local, "r", "camera", generation))

    def claim(self, now):
        return self.db.execute(CLAIM, (now, now)).fetchone()

    def test_membership_and_lease(self):
        self.assertEqual(self.claim(100)["local"], "valid")
        self.assertEqual(self.db.execute(MEMBER, ("old", "r")).fetchall(), [])
        self.assertEqual(self.db.execute(MEMBER, ("moved", "r")).fetchall(), [])
        self.assertEqual(len(self.db.execute(MEMBER, ("valid", "r")).fetchall()), 1)
        self.db.execute("UPDATE queue SET state='running',lease='new',lease_until=200 WHERE local='valid'")
        self.assertIsNone(self.claim(100))
        self.assertEqual(self.db.execute("UPDATE queue SET offset=5 WHERE " + FENCE,
                                         ("valid", "r", "old", 100)).rowcount, 0)
        self.assertEqual(self.db.execute("UPDATE queue SET offset=5 WHERE " + FENCE,
                                         ("valid", "r", "new", 100)).rowcount, 1)
        self.assertEqual(self.db.execute("UPDATE queue SET offset=6 WHERE " + FENCE,
                                         ("valid", "r", "new", 200)).rowcount, 0)
        self.assertEqual(self.claim(200)["local"], "valid")
        self.db.execute("DELETE FROM selected WHERE album='camera'")
        self.assertEqual(self.db.execute("SELECT COUNT(*) FROM membership").fetchone()[0], 0)
        self.assertIsNone(self.claim(200))


if __name__ == "__main__":
    unittest.main()
