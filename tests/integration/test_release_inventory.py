import base64
import hashlib
import json
from pathlib import Path
import tempfile
import unittest
import zipfile
from build import release_inventory, artifact_bundle


class DependencyInventoryTests(unittest.TestCase):
    def test_nuget_real_archive_hash_semantics(self):
        raw = b"a" * 64
        data = {"version": 1, "dependencies": {"net10.0": {
            "Package.Example": {"type": "Transitive", "resolved": "1.2.3",
                                "contentHash": base64.b64encode(raw).decode()},
            "local": {"type": "Project"}}}}
        rows = list(release_inventory.nuget_rows("p/packages.lock.json", data))
        self.assertEqual(1, len(rows))
        self.assertEqual("package.example", rows[0]["name"])
        self.assertEqual(raw.hex(), rows[0]["archiveHashes"][0]["value"])
        self.assertIsNone(rows[0]["declaredLicense"])

    def test_npm_scoped_names_and_missing_hash(self):
        data = {"lockfileVersion": 3, "packages": {
            "": {}, "node_modules/@scope/name": {"version": "2.1", "license": "MIT",
                "integrity": "sha512-invalid"},
            "node_modules/a/node_modules/b": {"version": "1", "dev": True}}}
        rows = list(release_inventory.npm_rows("package-lock.json", data))
        self.assertEqual({"@scope/name", "b"}, {r["name"] for r in rows})
        self.assertTrue(all(not r["archiveHashes"] for r in rows))

    def test_wrong_lock_versions_fail(self):
        with self.assertRaises(ValueError):
            list(release_inventory.npm_rows("x", {"lockfileVersion": 2, "packages": {}}))


class BundleTests(unittest.TestCase):
    def test_archive_reproducibility_and_hashes(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            src = root / "publish"
            src.mkdir()
            (src / "b.dll").write_bytes(b"synthetic binary")
            (src / "a.json").write_text("{}", encoding="utf-8")
            rows = artifact_bundle.inventory(src)
            a = artifact_bundle.archive(src, root / "a.zip", rows)
            b = artifact_bundle.archive(src, root / "b.zip", rows)
            self.assertEqual(a["sha256"], b["sha256"])
            with zipfile.ZipFile(root / "a.zip") as archive:
                for item in rows:
                    self.assertEqual(item["sha256"], hashlib.sha256(archive.read(item["path"])).hexdigest())
            (src / "a.json").write_text('{"changed":true}', encoding="utf-8")
            self.assertEqual(["a.json"], artifact_bundle.compare(rows, artifact_bundle.inventory(src)))
            with self.assertRaises(ValueError):
                artifact_bundle.archive(src, root / "c.zip", rows)

    def test_secret_path_refused(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "test.pfx").write_bytes(b"not a certificate")
            with self.assertRaises(ValueError):
                artifact_bundle.inventory(root)
