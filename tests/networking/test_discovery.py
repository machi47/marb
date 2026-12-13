"""Deterministic discovery state tests; real loopback TLS fixture only.
Avahi D-Bus and physical multicast need separate Linux qualification.
"""
from __future__ import annotations

import hashlib
import importlib.util
import ipaddress
import pathlib
import shutil
import socket
import ssl
import subprocess
import sys
import tempfile
import threading
import unittest

PATH = pathlib.Path(__file__).resolve().parents[2] / "src/host/Marb.Networking/discovery/advertise.py"
SPEC = importlib.util.spec_from_file_location("marb_discovery", PATH)
assert SPEC and SPEC.loader
M = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = M
SPEC.loader.exec_module(M)


class FakePublication:
    def __init__(self):
        self.live = True
        self.closed = False

    def established(self):
        return self.live and not self.closed

    def close(self):
        self.closed = True


class DiscoveryTests(unittest.TestCase):
    def setUp(self):
        self.config = M.Config.parse("eth0", "192.168.1.8", 8443, "marb-test0001", "a" * 64)

    def test_config_explicit_private_and_no_sensitive_txt(self):
        self.assertEqual(self.config.hostname, "marb-test0001.local")
        for address in ("8.8.8.8", "100.64.0.1", "127.0.0.1", "0.0.0.0", "169.254.1.1", "::1"):
            with self.assertRaises(ValueError):
                M.Config.parse("eth0", address, 8443, "marb-test0001", "a" * 64)
        for name in ("", "../eth0", "eth0;id", "-eth0", "a" * 16):
            with self.assertRaises(ValueError):
                M.Config.parse(name, "192.168.1.8", 8443, "marb-test0001", "a" * 64)
        for port, label, pin in ((0, "marb-test0001", "a" * 64), (8443, "owner@example", "a" * 64), (8443, "marb-test0001", "short")):
            with self.assertRaises(ValueError):
                M.Config.parse("eth0", "192.168.1.8", port, label, pin)

    def test_transitions_withdraw_and_republish(self):
        index = 7
        reachable = False
        pubs = []

        def locate(_):
            return index

        def publish(_, i):
            pubs.append((i, FakePublication()))
            return pubs[-1][1]

        monitor = M.Supervisor(self.config, locate, lambda _: reachable, publish)
        monitor.step()
        self.assertEqual(monitor.status, "listener_unavailable")
        self.assertEqual(pubs, [])
        reachable = True
        monitor.step()
        self.assertEqual(monitor.status, "advertising")
        monitor.step()
        self.assertEqual(len(pubs), 1)
        index = 8
        monitor.step()
        self.assertTrue(pubs[0][1].closed)
        self.assertEqual(pubs[-1][0], 8)
        pubs[-1][1].live = False
        monitor.step()
        self.assertTrue(pubs[1][1].closed)
        self.assertEqual(len(pubs), 3)
        reachable = False
        monitor.step()
        self.assertTrue(pubs[-1][1].closed)
        self.assertIsNone(monitor.active)

    def test_interface_failure_withdraws_and_stopped_worker_cleans_up(self):
        up = True
        pub = FakePublication()

        def locate(_):
            if not up:
                raise OSError("fixture interface disappeared")
            return 7

        monitor = M.Supervisor(self.config, locate, lambda _: True, lambda *_: pub)
        monitor.step()
        up = False
        monitor.step()
        self.assertTrue(pub.closed)
        self.assertEqual(monitor.status, "unavailable")
        stop = threading.Event()
        stop.set()
        monitor.run(stop)
        self.assertEqual(monitor.status, "stopped")

    @unittest.skipUnless(shutil.which("openssl"), "OpenSSL fixture unavailable")
    def test_exact_tls_leaf_probe(self):
        # Bypass LAN Config.parse only in the test fixture: actual loopback
        # TLS, no real LAN publication or untrusted remote endpoint.
        with tempfile.TemporaryDirectory() as folder:
            root = pathlib.Path(folder)
            cert, key = root / "cert.pem", root / "key.pem"
            subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048",
                            "-nodes", "-keyout", str(key), "-out", str(cert),
                            "-days", "1", "-subj", "/CN=localhost"],
                           check=True, capture_output=True, timeout=15)
            pin = hashlib.sha256(ssl.PEM_cert_to_DER_cert(cert.read_text())).hexdigest()
            ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            ctx.load_cert_chain(cert, key)
            listener = socket.socket()
            listener.bind(("127.0.0.1", 0))
            listener.listen(2)
            listener.settimeout(5)
            port = listener.getsockname()[1]
            errors = []

            def serve():
                try:
                    for _ in range(2):
                        conn, _ = listener.accept()
                        with conn:
                            conn.settimeout(3)
                            with ctx.wrap_socket(conn, server_side=True):
                                pass
                except Exception as error:
                    errors.append(error)

            worker = threading.Thread(target=serve, daemon=True)
            worker.start()
            try:
                good = M.Config("lo", ipaddress.IPv4Address("127.0.0.1"), port, "marb-test0001", pin)
                bad = M.Config("lo", good.address, port, good.label, "0" * 64)
                self.assertTrue(M.leaf_reachable(good))
                self.assertFalse(M.leaf_reachable(bad))
            finally:
                worker.join(6)
                listener.close()
            self.assertFalse(worker.is_alive())
            self.assertEqual(errors, [])


if __name__ == "__main__":
    unittest.main()
