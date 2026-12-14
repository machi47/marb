"""Real filesystem clone/rollback tests; Docker state/image resolution is isolated."""
import hashlib
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from test_host import h, catalog


@unittest.skipUnless(os.geteuid() == 0, 'root required for isolated ownership checks')
class UpgradeFilesystemTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='marb-upgrade-', dir='/root')
        self.root = Path(self.temp.name)
        self.state = self.root/'state'
        self.assets = self.root/'assets'
        self.source = self.root/'source'
        self.target = self.root/'candidate'
        self.state.mkdir(mode=0o700)
        self.assets.mkdir(mode=0o700)
        self.catalog = catalog()
        for key, item in self.catalog['images'].items():
            item['digest'] = 'sha256:'+'a'*64
        self.raw = json.dumps(self.catalog).encode()
        self.catalog_path = self.assets/'images.json'
        self.catalog_path.write_bytes(self.raw)
        (self.assets/'compose.json').write_text('{"services": {"core-db": {}}}')
        (self.assets/'init-role.sh').touch()
        (self.assets/'init-core-role.sh').touch()
        self.identities = {'PHOTO':[65521,65521], 'ML':[65522,65522], 'MEDIA':[65523,65523]}
        self.user_patch = patch.object(h, 'users', return_value=self.identities)
        self.user_patch.start()
        self.addCleanup(self.user_patch.stop)
        self.addCleanup(self.temp.cleanup)
        self.host = h.Host(self.state, self.assets)
        self.host.initialize(str(self.source), '', 'SSD')
        self.lock = {k: dict(v, ref=h.pinned_ref(v['tag'], v['digest'])) for k,v in self.catalog['images'].items()}
        self.host.config['images'] = self.lock
        self.host.config['catalog_sha256'] = hashlib.sha256(self.raw).hexdigest()
        self.host.store()
        self.payload = self.source/'photos/library/payload'
        self.payload.write_bytes(b'synthetic-original')
        os.chown(self.payload, *self.identities['PHOTO'])
        os.link(self.payload, self.payload.with_name('hardlink'))
        os.setxattr(self.payload, 'user.marb_test', b'fixture')

    def test_real_clone_and_rollback_retains_both_trees(self):
        with patch.object(self.host, 'stopped'), patch.object(h, 'resolve', return_value=self.lock):
            self.host.upgrade(str(self.target), str(self.catalog_path))
            candidate = self.target/'photos/library/payload'
            self.assertEqual(candidate.read_bytes(), b'synthetic-original')
            self.assertEqual(candidate.stat().st_uid, self.identities['PHOTO'][0])
            self.assertEqual(candidate.stat().st_ino, candidate.with_name('hardlink').stat().st_ino)
            self.assertEqual(os.getxattr(candidate, 'user.marb_test'), b'fixture')
            self.assertEqual(h.read_private(self.host.state_file)['data'], str(self.target))
            candidate.write_bytes(b'synthetic-modified')
            self.assertEqual(self.payload.read_bytes(), b'synthetic-original')
            self.host.rollback()
            self.assertEqual(h.read_private(self.host.state_file)['data'], str(self.source))
            self.assertEqual(candidate.read_bytes(), b'synthetic-modified')
            self.assertEqual(self.host.config['history'][-1]['retained_data'], str(self.target))

    def test_nonempty_destination_does_not_switch_state(self):
        self.target.mkdir(mode=0o700)
        unrelated = self.target/'unrelated'
        unrelated.write_text('preserve')
        with patch.object(self.host, 'stopped'), patch.object(h, 'resolve', return_value=self.lock):
            with self.assertRaises(h.HostError):
                self.host.upgrade(str(self.target), str(self.catalog_path))
        self.assertEqual(unrelated.read_text(), 'preserve')
        self.assertEqual(h.read_private(self.host.state_file)['data'], str(self.source))

    def test_pinned_source_requires_target_pin_before_image_resolution(self):
        self.host.config['volume'] = h.volume_pin(str(self.root), '4e21ac64-48a3-4da4-bc5b-77c78014eb2b')
        self.host.store()
        with patch.object(self.host, 'stopped'), patch.object(h, 'verify_volume'), patch.object(h, 'resolve') as resolve:
            with self.assertRaises(h.HostError):
                self.host.upgrade(str(self.target), str(self.catalog_path))
            resolve.assert_not_called()
        self.assertFalse(self.target.exists())

    def test_rollback_restores_original_volume_pin(self):
        original = h.volume_pin(str(self.root), '4e21ac64-48a3-4da4-bc5b-77c78014eb2b')
        target_mount = self.root/'target-mount'
        target_mount.mkdir(mode=0o700)
        target = target_mount/'candidate'
        replacement = h.volume_pin(str(target_mount), 'e492742d-4a7a-4ccf-ac0f-8f9ad00b01ab')
        self.host.config['volume'] = original
        self.host.store()
        real_verify = h.verify_volume
        def observed(path, pin):
            def probe(*a, **kw):
                return json.dumps({'filesystems':[{'target':pin['mountpoint'],'uuid':pin['uuid'],'fstype':'ext4'}]})
            real_verify(path,pin,probe)
        with patch.object(self.host, 'stopped'), patch.object(h, 'verify_volume', side_effect=observed), patch.object(h, 'resolve', return_value=self.lock):
            self.host.upgrade(str(target), str(self.catalog_path), replacement)
            self.assertEqual(h.read_private(self.host.state_file)['volume'], replacement)
            self.assertEqual(self.host.config['previous']['volume'], original)
            self.host.rollback()
            self.assertEqual(h.read_private(self.host.state_file)['volume'], original)
            self.assertTrue((target/'photos/library/payload').exists())

    def test_running_project_blocks_clone(self):
        with patch.object(self.host, 'stopped', side_effect=h.HostError('running')):
            with self.assertRaises(h.HostError):
                self.host.upgrade(str(self.target), str(self.catalog_path))
        self.assertFalse(self.target.exists())
