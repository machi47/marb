import hashlib
import json
from pathlib import Path
import tempfile
import unittest
import wave
from build import fixtures, marb_ci, qualification


class OwnershipTests(unittest.TestCase):
    def setUp(self):
        self.manifest = json.loads((marb_ci.ROOT / "engineering/lanes.json").read_text(encoding="utf-8"))

    def test_manifest(self):
        marb_ci.validate_manifest(self.manifest)

    def test_nested_owner(self):
        path = "apps/web/src/lib/features/photos/view.ts"
        self.assertEqual([], marb_ci.ownership_errors(self.manifest, "lane/04-photos", [path]))
        self.assertEqual([path], marb_ci.ownership_errors(self.manifest, "lane/11-experience", [path]))

    def test_handoff_and_prefix_escape(self):
        valid = "engineering/status/12-integration.md"
        invalid = "build-malicious/a"
        self.assertEqual([invalid], marb_ci.ownership_errors(self.manifest, "lane/12-integration", [valid, invalid]))

    def test_unknown_branch(self):
        self.assertTrue(marb_ci.ownership_errors(self.manifest, "main", []))


class FixtureTests(unittest.TestCase):
    def test_deterministic_and_decodable(self):
        with tempfile.TemporaryDirectory() as tmp:
            a, b = Path(tmp) / "a", Path(tmp) / "b"
            self.assertEqual(fixtures.create(a), fixtures.create(b))
            self.assertEqual(b"\x89PNG\r\n\x1a\n", (a / "camera.png").read_bytes()[:8])
            with wave.open(str(a / "tone.wav"), "rb") as f:
                self.assertEqual(8000, f.getnframes())
            self.assertGreater((a / "transfer.bin").stat().st_size, 1024 * 1024)
            with self.assertRaises(ValueError):
                fixtures.create(a)


class RunnerTests(unittest.TestCase):
    def test_xunit_nonzero_success_count(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "xunit.xml"
            path.write_text('<assemblies><assembly passed="3" failed="0" errors="0"/></assemblies>')
            self.assertEqual(3, marb_ci.xunit_count(path))
            path.write_text('<assemblies><assembly passed="3" failed="1" errors="0"/></assemblies>')
            self.assertEqual(0, marb_ci.xunit_count(path))
            path.write_text('<assemblies><assembly passed="0" skipped="2"/></assemblies>')
            self.assertEqual(0, marb_ci.xunit_count(path))


class QualificationTests(unittest.TestCase):
    def test_fail_closed(self):
        sha = "a" * 40
        policy = {"schemaVersion": 1, "requiredGates": ["restore"]}
        ledger = {"schemaVersion": 1, "sourceSha": sha, "gates": []}
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            self.assertTrue(qualification.check(policy, ledger, root, sha))
            (root / "log").write_bytes(b"synthetic test")
            item = {"gate": "restore", "state": "PASS", "sourceSha": sha, "procedure": "test",
                    "reviewedBy": "unit test", "environment": "synthetic",
                    "evidence": [{"path": "log", "sha256": hashlib.sha256(b"synthetic test").hexdigest()}]}
            ledger["gates"] = [item]
            self.assertEqual([], qualification.check(policy, ledger, root, sha))
            self.assertTrue(qualification.check(policy, ledger, root, "b" * 40))
            item["evidence"][0]["path"] = "../log"
            self.assertTrue(qualification.check(policy, ledger, root, sha))
            item["evidence"][0]["path"] = "log"
            (root / "log").write_bytes(b"modified")
            self.assertTrue(qualification.check(policy, ledger, root, sha))
            ledger["gates"] = [item, item]
            self.assertTrue(qualification.check(policy, ledger, root, sha))


if __name__ == "__main__":
    unittest.main()
