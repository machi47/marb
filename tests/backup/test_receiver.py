import importlib.util
import json
import os
from pathlib import Path
import pwd
import subprocess
import sys
import tempfile
import threading
import time
import unittest

# In CI this file is under tests/backup; direct sibling import is for local isolated testing.
root = Path(__file__).resolve().parent
source = root / 'receiver.py'
if not source.exists():
    source = root.parents[1] / 'src/host/Marb.Backup/receiver/receiver.py'
spec = importlib.util.spec_from_file_location('receiver', source)
r = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = r
spec.loader.exec_module(r)


class ReceiverTests(unittest.TestCase):
    def setUp(self):
        # Private home rather than /tmp: writable ancestors are deliberately refused.
        self.temp = tempfile.TemporaryDirectory(dir=Path(pwd.getpwuid(os.geteuid()).pw_dir))
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.mount = self.root / 'volume'
        self.mount.mkdir(mode=0o700)
        self.data = self.mount / 'repositories'
        self.data.mkdir(mode=0o700)
        self.config = self.root / 'config.json'
        self.ht = self.root / 'htpasswd'
        self.ht.write_text('family1:$2y$12$' + 'a'*53 + '\n')
        self.ht.chmod(0o600)
        self.cert, self.key = self.root/'cert.pem', self.root/'key.pem'
        subprocess.run(['openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
                        '-subj', '/CN=localhost', '-keyout', str(self.key), '-out', str(self.cert)],
                       check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        self.cert.chmod(0o600)
        self.key.chmod(0o600)
        self.binary, self.pidfile = self.root/'rest-server', self.root/'child.pid'
        self.binary.write_text('#!/usr/bin/python3\nimport os, sys, time\n'
            'if "--version" in sys.argv:\n print("rest-server 0.15.0 test-only"); sys.exit(0)\n'
            f'open({str(self.pidfile)!r}, "w").write(str(os.getpid()))\nwhile True: time.sleep(1)\n')
        self.binary.chmod(0o700)
        self.c = dict(enabled=True, username='family1', listen='127.0.0.1:8443',
                      mount=str(self.mount), data=str(self.data), binary=str(self.binary),
                      binarySha256=r.sha256(self.binary), htpasswd=str(self.ht), certificate=str(self.cert),
                      privateKey=str(self.key), maxRepoBytes=2**20, maxVolumeBytes=2**30)
        self.save()

    def save(self):
        self.config.write_text(json.dumps(self.c))
        self.config.chmod(0o600)

    def fixture_volume(self, mount, data, maximum):
        return ('123', '8:1', 2**29, 2**28)

    def prepare(self):
        return r.prepare(self.config, self.fixture_volume)

    def test_exact_secure_flags_and_version(self):
        p = self.prepare()
        self.assertIn('--append-only', p.argv)
        self.assertIn('--private-repos', p.argv)
        self.assertEqual(p.argv[p.argv.index('--tls-min-ver')+1], '1.3')
        self.assertEqual(p.argv[p.argv.index('--max-size')+1], str(2**20))
        for bad in ('--no-auth', '--no-verify-upload', '--proxy-auth-username', '--log'):
            self.assertNotIn(bad, p.argv)
        self.assertTrue(r.still_valid(p, self.fixture_volume))

    def test_reject_bad_listener(self):
        for bad in ('0.0.0.0:8443', '[::]:8443', '8.8.8.8:8443', 'example.org:443', '127.0.0.1:0'):
            with self.subTest(bad=bad), self.assertRaises(r.Rejected):
                r.parse_listen(bad)
        self.assertEqual(r.parse_listen('100.64.1.2:8443'), '100.64.1.2:8443')
        self.assertEqual(r.parse_listen('[fd7a:115c:a1e0::1]:8443'), '[fd7a:115c:a1e0::1]:8443')

    def test_disabled_and_duplicate_config(self):
        self.c['enabled'] = False
        self.save()
        with self.assertRaisesRegex(r.Rejected, 'receiver_disabled'):
            self.prepare()
        self.config.write_text('{"enabled":true,"enabled":false}')
        with self.assertRaisesRegex(r.Rejected, 'duplicate_config_key'):
            self.prepare()

    def test_binary_digest_mismatch(self):
        self.binary.write_text('modified')
        with self.assertRaisesRegex(r.Rejected, 'binary_digest_mismatch'):
            self.prepare()

    def test_no_multiple_writers_or_weak_hash(self):
        for content in ('family1:secret\n', 'family1:$2y$04$'+'a'*53+'\n',
                        self.ht.read_text()+'family2:$2y$12$'+'a'*53+'\n'):
            self.ht.write_text(content)
            with self.assertRaisesRegex(r.Rejected, 'single_bcrypt_writer_required'):
                self.prepare()

    def test_permissions_and_symlink(self):
        self.ht.chmod(0o644)
        with self.assertRaisesRegex(r.Rejected, 'private_mode_required'):
            self.prepare()
        self.ht.chmod(0o600)
        link = self.root/'link'
        link.symlink_to(self.ht)
        with self.assertRaisesRegex(r.Rejected, 'noncanonical_path'):
            r.safe_path(str(link))

    def test_volume_mount_and_capacity_fail_closed(self):
        with self.assertRaisesRegex(r.Rejected, 'dedicated_volume_required'):
            r.volume(self.mount, self.data, 2**60, [])
        dev = self.mount.stat().st_dev
        row = ('123', f'{os.major(dev)}:{os.minor(dev)}', '/', self.mount, 'ext4')
        with self.assertRaisesRegex(r.Rejected, 'volume_exceeds_hard_budget'):
            r.volume(self.mount, self.data, 1, [row])
        with self.assertRaisesRegex(r.Rejected, 'volume_alias_rejected'):
            r.volume(self.mount, self.data, 2**60, [row, ('124', row[1], '/', self.root/'alias', 'ext4')])
        with self.assertRaisesRegex(r.Rejected, 'nested_mount_rejected'):
            r.volume(self.mount, self.data, 2**60, [row, ('124', '9:1', '/', self.data/'other', 'xfs')])
        with self.assertRaisesRegex(r.Rejected, 'repo_limit_must_leave_volume_reserve'):
            r.prepare(self.config, lambda *_: ('1','8:1',2**20,0))

    def test_revocation_stops_real_child(self):
        p = self.prepare()
        def revoke():
            deadline = time.monotonic() + 4
            while not self.pidfile.exists() and time.monotonic() < deadline:
                time.sleep(.01)
            self.c['enabled'] = False
            replacement = self.root/'new.json'
            replacement.write_text(json.dumps(self.c))
            replacement.chmod(0o600)
            replacement.replace(self.config)
        t = threading.Thread(target=revoke)
        t.start()
        try:
            self.assertEqual(r.serve(p, poll=.02, check_volume=self.fixture_volume), 0)
        finally:
            t.join(timeout=5)
        self.assertTrue(self.pidfile.exists(), 'test child was never launched')
        with self.assertRaises(ProcessLookupError):
            os.kill(int(self.pidfile.read_text()), 0)
        with self.assertRaisesRegex(r.Rejected, 'receiver_disabled'):
            self.prepare()

    def test_changed_volume_or_credentials_stops(self):
        p = self.prepare()
        self.assertFalse(r.still_valid(p, lambda *_: ('124', '8:1', 2**29, 2**28)))
        self.ht.write_text(self.ht.read_text()+'\n')
        self.assertFalse(r.still_valid(p, self.fixture_volume))

if __name__ == '__main__':
    unittest.main()
