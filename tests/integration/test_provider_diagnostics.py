import importlib.util
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "build"))
from provider_diagnostics import category, describe_command, image_ref
from provider_fixture_setup import call


class ProviderDiagnosticsTests(unittest.TestCase):
    def test_pinned_ref_preserves_registry(self):
        digest = "sha256:" + "a" * 64
        self.assertEqual(image_ref({"images":{"MEDIA":{"tag":"ghcr.io/org/media:12.4","digest":digest}}}, "MEDIA"),
                         "ghcr.io/org/media@" + digest)
        with self.assertRaises(ValueError):
            image_ref({"images":{"MEDIA":{"tag":"ghcr.io/org/media:12.4","digest":"latest"}}},"MEDIA")

    def test_classification_does_not_echo_credentials(self):
        self.assertEqual(category("manifest unknown: example-secret"),"manifest_not_found")
        self.assertEqual(category("Error: no space left on device"),"disk_space")
        self.assertEqual(category("unexpected example-secret"),"unclassified")

    def test_command_only_reports_stage(self):
        self.assertEqual(describe_command(["docker","network","create","--label","secret","name"]),"docker:network_create")
        self.assertEqual(describe_command(["docker","run","--env","PASSWORD=secret"]),"docker:run")
        self.assertEqual(describe_command(["dotnet","run","--","credential"]),"dotnet:test")

    def test_retry_preserves_first_error_log(self):
        import subprocess
        import tempfile
        with tempfile.TemporaryDirectory() as tmp:
            log = Path(tmp) / "apt.log"
            with patch("provider_fixture_setup.subprocess.run", side_effect=[
                    subprocess.CompletedProcess([],100,"first failure"),
                    subprocess.CompletedProcess([],0,"success")]), patch("provider_fixture_setup.time.sleep"):
                self.assertEqual(call(["apt-get","update"],30,log,2),"success")
            self.assertIn("first failure",log.read_text())
            self.assertIn("success",log.read_text())
