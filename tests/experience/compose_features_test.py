"""Test only app-owned deterministic composition; never copy or modify peer code."""
import importlib.util
import pathlib
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]
APP = ROOT / "apps/mobile/app"
spec = importlib.util.spec_from_file_location("compose_features", APP / "tool/compose_features.py")
compose = importlib.util.module_from_spec(spec)
spec.loader.exec_module(compose)

class CompositionTests(unittest.TestCase):
    def test_standalone_registry_matches_committed_source(self):
        expected = [key for key, package, _ in compose.FEATURES if compose.available(APP.parent / "packages", package)]
        self.assertEqual(compose.compose(APP, check=True), expected)

    def test_assembled_allowlist(self):
        with tempfile.TemporaryDirectory() as temp:
            root = pathlib.Path(temp)
            app = root / "app"
            (app / "lib").mkdir(parents=True)
            (app / "pubspec.yaml").write_text((APP / "pubspec.yaml").read_text(), encoding="utf-8")
            for name in ("marb_connection", "marb_files", "marb_photos", "marb_media", "marb_protection", "marb_compression", "untrusted"):
                folder = root / "packages" / name
                (folder / "lib").mkdir(parents=True)
                (folder / "pubspec.yaml").write_text(f"name: {name}\n", encoding="utf-8")
                (folder / "lib" / f"{name}.dart").write_text("// synthetic entrypoint marker\n", encoding="utf-8")
            self.assertEqual(compose.compose(app, require_all=True), ["photos","files","media","backups","compression"])
            registry = (app / "lib/feature_registry.dart").read_text()
            manifest = (app / "pubspec.yaml").read_text()
            self.assertIn("path: ../packages/marb_connection", manifest)
            self.assertIn("operations: drive.supported && context.api.supportsTransfers", registry)
            self.assertIn("class _DriveOperations implements MarbFileOperations", registry)
            self.assertIn("PhotoTransferApi(context", registry)
            self.assertIn("MarbCompressionPage(context:context", registry)
            self.assertNotIn("untrusted", registry + manifest)
            self.assertEqual(compose.compose(app, check=True), ["photos","files","media","backups","compression"])

    def test_required_assembly_does_not_silently_omit_modules(self):
        with tempfile.TemporaryDirectory() as temp:
            root = pathlib.Path(temp)
            app = root / "app"
            (app / "lib").mkdir(parents=True)
            original = (APP / "pubspec.yaml").read_text()
            (app / "pubspec.yaml").write_text(original, encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "Assembly requires local packages"):
                compose.compose(app, require_all=True)
            self.assertEqual((app / "pubspec.yaml").read_text(), original)
            self.assertFalse((app / "lib/feature_registry.dart").exists())

    def test_incomplete_peer_fails_closed(self):
        with tempfile.TemporaryDirectory() as temp:
            root = pathlib.Path(temp)
            app = root / "app"
            (app / "lib").mkdir(parents=True)
            original = (APP / "pubspec.yaml").read_text()
            (app / "pubspec.yaml").write_text(original, encoding="utf-8")
            (root / "packages/marb_files").mkdir(parents=True)
            with self.assertRaisesRegex(ValueError, "Peer package is incomplete"):
                compose.compose(app)
            self.assertEqual((app / "pubspec.yaml").read_text(), original)
            self.assertFalse((app / "lib/feature_registry.dart").exists())

if __name__ == "__main__":
    unittest.main()
