import copy
import importlib.util
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
HOST = HERE / 'host.py' if (HERE / 'host.py').exists() else HERE.parents[1] / 'src/host/Marb.Host.Linux/host.py'
spec = importlib.util.spec_from_file_location('marb_host', HOST)
h = importlib.util.module_from_spec(spec)
spec.loader.exec_module(h)


def catalog():
    return {'schema': 1, 'platform': 'linux/amd64', 'images': {
        key: {'tag': 'example.org/' + key.lower() + ':1.2.3', 'source': 'https://example.org/source',
              'license': 'test fixture', 'migration': 'test fixture'} for key in h.KEYS}}


class PureTests(unittest.TestCase):
    def test_absolute_paths(self):
        for p in ('/', '../x', '/foo/../bar', '/foo//bar', '/foo\nbar', '/foo$BAR'):
            with self.subTest(p=p), self.assertRaises(h.HostError):
                h.absolute(p)
        self.assertEqual(h.absolute('/var/lib/marb-data'), Path('/var/lib/marb-data'))

    def test_disjoint(self):
        self.assertTrue(h.disjoint(Path('/a'), Path('/b')))
        self.assertFalse(h.disjoint(Path('/a'), Path('/a/b')))
        self.assertFalse(h.disjoint(Path('/a'), Path('/a')))

    def test_catalog_rejects_missing_and_floating(self):
        c = catalog()
        del c['images']['PG']
        with self.assertRaises(h.HostError):
            h.validate_catalog(c)
        for tag in ('example.org/pg:latest', 'example.org/pg:16', 'example.org/pg:16.1'):
            c = catalog()
            c['images']['PG']['tag'] = tag
            with self.assertRaises(h.HostError):
                h.validate_catalog(c)

    def test_resolve_preserves_known_pins_and_locks_unknown(self):
        c = catalog()
        known, found = 'sha256:' + 'a'*64, 'sha256:' + 'b'*64
        c['images']['PG']['digest'] = known
        calls = []
        def command(args, **kwargs):
            calls.append(args)
            return 'linux/amd64\n' if 'inspect' in args else 'Digest: ' + found + '\n'
        lock = h.resolve(c, command)
        self.assertEqual(lock['PG']['digest'], known)
        self.assertEqual(lock['PHOTO']['digest'], found)
        self.assertEqual(len(calls), 2*len(h.KEYS))
        self.assertIn('example.org/pg@' + known, calls[2*sorted(h.KEYS).index('PG')])
        self.assertTrue(all('@sha256:' in x['ref'] for x in lock.values()))

    def test_resolve_rejects_ambiguous_or_wrong_platform(self):
        for output in ('', 'Digest: sha256:'+'a'*64+'\nDigest: sha256:'+'b'*64+'\n'):
            with self.assertRaises(h.HostError):
                h.resolve(catalog(), lambda *a, **kw: output)
        with self.assertRaises(h.HostError):
            h.resolve(catalog(), lambda args, **kw: 'linux/arm64\n' if 'inspect' in args else 'Digest: sha256:'+'a'*64+'\n')

    def test_upgrade_rejects_major_repo_and_mismatched_ml(self):
        c = catalog()
        old = {k: dict(v, digest='sha256:'+'a'*64, ref=h.pinned_ref(v['tag'], 'sha256:'+'a'*64)) for k,v in c['images'].items()}
        h.check_upgrade(old, c)
        for key, tag in [('PG','example.org/pg:2.0.0'), ('FILES','other.example/files:1.2.3'), ('ML','example.org/ml:1.2.4'), ('PHOTO_DB','example.org/photo_db:1.2.4')]:
            candidate = copy.deepcopy(c)
            candidate['images'][key]['tag'] = tag
            with self.assertRaises(h.HostError):
                h.check_upgrade(old, candidate)

    def test_lock_rejects_nonmatching_reference(self):
        c = catalog()
        old = {k: dict(v, digest='sha256:'+'a'*64, ref=h.pinned_ref(v['tag'], 'sha256:'+'a'*64)) for k,v in c['images'].items()}
        old['PG']['ref'] = 'example.org/pg:1.2.3'
        with self.assertRaises(h.HostError):
            h.validate_lock(old)

    def test_files_cron_fails_closed_and_runs_as_provider_user(self):
        host = object.__new__(h.Host)
        with patch.object(host, 'health', return_value={'services': {}}), patch.object(host, 'compose') as cmd:
            with self.assertRaises(h.HostError):
                host.files_cron()
            cmd.assert_not_called()
        with patch.object(host, 'health', return_value={'services': {'nextcloud': {'state':'running','health':'healthy'}}}), patch.object(host, 'compose') as cmd:
            host.files_cron()
            self.assertEqual(cmd.call_count, 2)
            for call in cmd.call_args_list:
                self.assertEqual(call.args[:7], ('exec','-T','--user','www-data','nextcloud','timeout','-k'))
            self.assertIn('background:cron', cmd.call_args_list[0].args)
            self.assertIn('/var/www/html/cron.php', cmd.call_args_list[1].args)

    def test_health_json_array_lines_and_missing(self):
        row = {'Service':'core-db','State':'running','Health':'healthy'}
        for raw in (json.dumps([row]), json.dumps(row)+'\n'):
            self.assertTrue(h.health_report(h.ps_rows(raw), ['core-db'])['ready'])
        self.assertFalse(h.health_report([], ['core-db'])['ready'])
        self.assertFalse(h.health_report([row], ['core-db','files-db'])['ready'])
        self.assertFalse(h.health_report([dict(row, Health='unhealthy')], ['core-db'])['ready'])
        with self.assertRaises(h.HostError):
            h.health_report([row,row], ['core-db'])


@unittest.skipUnless(os.geteuid() == 0, 'root-only synthetic filesystem tests')
class FilesystemTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='marb-test-', dir='/root')
        self.root = Path(self.temp.name)
        self.config = {'id':'a'*32, 'data':str(self.root/'data'), 'users':{'PHOTO':[65521,65521], 'ML':[65522,65522], 'MEDIA':[65523,65523]}}

    def tearDown(self):
        self.temp.cleanup()

    def test_idempotent_initialization_and_identity(self):
        h.initialize_data(self.config)
        data = h.verify_data(self.config)
        library = data/'photos/library'
        payload = library/'synthetic.txt'
        payload.write_bytes(b'original')
        marker = (data/'.marb-installation').read_bytes()
        h.initialize_data(self.config)
        self.assertEqual(payload.read_bytes(), b'original')
        self.assertEqual(marker, (data/'.marb-installation').read_bytes())
        self.assertEqual(library.stat().st_uid, 65521)
        self.assertEqual((data/'.marb-installation').stat().st_mode & 0o777, 0o600)

    def test_nonempty_directory_not_adopted(self):
        data = Path(self.config['data'])
        data.mkdir(mode=0o700)
        file = data/'unrelated'
        file.write_text('leave alone')
        with self.assertRaises(h.HostError):
            h.initialize_data(self.config)
        self.assertEqual(file.read_text(), 'leave alone')
        self.assertFalse((data/'.marb-installation').exists())

    def test_missing_and_wrong_marker_fail_closed(self):
        h.initialize_data(self.config)
        with self.assertRaises(h.HostError):
            h.verify_data(dict(self.config, id='b'*32))
        marker = Path(self.config['data'])/'.marb-installation'
        marker.unlink()
        with self.assertRaises(FileNotFoundError):
            h.verify_data(self.config)

    def test_symlink_and_writable_path_rejected(self):
        (self.root/'real').mkdir(mode=0o700)
        (self.root/'link').symlink_to(self.root/'real')
        with self.assertRaises(h.HostError):
            h.directory(self.root/'link')
        (self.root/'real').chmod(0o777)
        with self.assertRaises(h.HostError):
            h.directory(self.root/'real')

    def test_state_write_and_lock(self):
        file = self.root/'state.json'
        h.save(file, {'x':1})
        self.assertEqual(h.read_private(file), {'x':1})
        self.assertEqual(file.stat().st_mode & 0o777, 0o600)
        h.save(file, {'x':2})
        self.assertEqual(h.read_private(file), {'x':2})
        with h.exclusive(self.root):
            with self.assertRaises(h.HostError):
                with h.exclusive(self.root):
                    self.fail('must not acquire concurrent lock')

if __name__ == '__main__':
    unittest.main()
