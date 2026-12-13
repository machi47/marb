import importlib.util
import json
import pathlib
import tempfile
import unittest

SPEC = importlib.util.spec_from_file_location("web_delivery", pathlib.Path(__file__).with_name("web_delivery.py"))
delivery = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(delivery)
SERVER = "00000000-0000-4000-8000-000000000001"
TOKEN = "a" * 64

class DeliveryTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = pathlib.Path(self.tmp.name)
        self.files = {
            "/": ("index.html", "text/html", b"<html>synthetic build</html>"),
            "/marb.svg": ("marb.svg", "image/svg+xml", b"<svg/>"),
            "/_app/immutable/entry/start.js": ("_app/immutable/entry/start.js", "text/javascript", b"export {};"),
        }
        for rel, _, body in self.files.values():
            path = self.root / rel
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(body)
        self.requests = []

    def read(self, path, limit, token=None):
        self.requests.append((path, token))
        if path in self.files:
            self.assertIsNone(token)
            _, mime, body = self.files[path]
            self.assertEqual(limit, len(body))
            return 200, mime, body
        if path == "/api/v1/server" and token == TOKEN:
            return 200, "application/json", json.dumps({"id": SERVER}).encode()
        if path == "/api/v1/server":
            return 401, "application/problem+json", b'{"status":401}'
        if path == "/api/v1/marb-web-delivery-test-missing" and token == TOKEN:
            return 404, "application/problem+json", b'{"status":404}'
        raise AssertionError("Unexpected qualification request")

    def test_exact_static_content_and_api_precedence(self):
        report = delivery.qualify(self.root, SERVER, TOKEN, self.read)
        self.assertEqual(report["staticFilesVerified"], 3)
        self.assertTrue(report["apiFallbackDenied"])
        self.assertEqual(sum(t is not None for _, t in self.requests), 2)

    def test_changed_asset_rejected(self):
        def read(path, limit, token=None):
            if path.endswith("start.js"):
                return 200, "text/javascript", b"wrong bytes"
            return self.read(path, limit, token)
        with self.assertRaises(ValueError):
            delivery.qualify(self.root, SERVER, TOKEN, read)

    def test_html_api_fallback_rejected(self):
        def read(path, limit, token=None):
            if path.startswith("/api/v1/marb-web-delivery-test"):
                return 200, "text/html", b"<html>shell</html>"
            return self.read(path, limit, token)
        with self.assertRaises(ValueError):
            delivery.qualify(self.root, SERVER, TOKEN, read)

    def test_incomplete_build_and_untrusted_origin_rejected(self):
        (self.root / "_app/immutable/entry/start.js").unlink()
        with self.assertRaises(ValueError):
            delivery.inventory(self.root)
        for origin in ("http://localhost", "https://example.test/path", "https://name@example.test"):
            with self.assertRaises(ValueError):
                delivery.https_reader(origin)

if __name__ == "__main__":
    unittest.main()
