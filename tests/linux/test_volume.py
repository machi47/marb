"""Mount identity tests: real private directories, injected findmnt observations."""
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from test_host import h

UUID = '4e21ac64-48a3-4da4-bc5b-77c78014eb2b'
OTHER = 'e492742d-4a7a-4ccf-ac0f-8f9ad00b01ab'


class PinTests(unittest.TestCase):
    def test_pin_validation(self):
        self.assertIsNone(h.volume_pin())
        self.assertEqual(h.volume_pin('/', UUID.upper()), {'mountpoint':'/', 'uuid':UUID})
        for args in [('/mnt/data',''), ('',UUID), ('../mount',UUID), ('/mnt//data',UUID), ('/mnt/data','not-a-uuid'), ('/mnt/data','00000000-0000-0000-0000-000000000000')]:
            with self.subTest(args=args), self.assertRaises(h.HostError):
                h.volume_pin(*args)


@unittest.skipUnless(os.geteuid() == 0, 'root-only synthetic directory tests')
class VolumeTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='marb-volume-', dir='/root')
        self.addCleanup(self.temp.cleanup)
        self.mount = Path(self.temp.name)/'mount'
        self.mount.mkdir(mode=0o700)
        self.data = self.mount/'data'
        self.pin = h.volume_pin(str(self.mount), UUID)

    def probe(self, target=None, uid=UUID, fs='ext4'):
        return lambda *a, **kw: json.dumps({'filesystems':[{'target':str(target or self.mount), 'uuid':uid, 'fstype':fs}]})

    def test_pin_verified_before_creating_data_root(self):
        h.verify_volume(self.data,self.pin, self.probe())
        self.assertFalse(self.data.exists())
        c = {'id':'a'*32, 'data':str(self.data), 'volume':self.pin,
             'users':{'PHOTO':[65521,65521], 'ML':[65522,65522], 'MEDIA':[65523,65523]}}
        # Inject an absent selected mount, without modifying real system mounts.
        with patch.object(h,'verify_volume',side_effect=h.HostError('absent')):
            with self.assertRaises(h.HostError):
                h.initialize_data(c)
        self.assertFalse(self.data.exists())

    def test_wrong_device_missing_nested_unsupported_fail(self):
        for kwargs in ({'target':'/'}, {'target':self.data}, {'uid':OTHER}, {'uid':None}, {'fs':'nfs'}, {'fs':'overlay'}):
            with self.subTest(kwargs=kwargs), self.assertRaises(h.HostError):
                h.verify_volume(self.data,self.pin,self.probe(**kwargs))
        with self.assertRaises(h.HostError):
            h.verify_volume(self.data,self.pin,lambda *a,**kw:'{"filesystems":[]}')
        with patch.object(h,'nested_mounts',return_value=True), self.assertRaises(h.HostError):
            h.verify_volume(self.data,self.pin,self.probe())
        with self.assertRaises(h.HostError):
            h.verify_volume(self.mount,self.pin,self.probe())

    def test_symlink_and_outside_mount_refused(self):
        self.data.symlink_to(self.mount.parent)
        with self.assertRaises(h.HostError):
            h.verify_volume(self.data,self.pin,self.probe())
        with self.assertRaises(h.HostError):
            h.verify_volume(self.mount.parent/'elsewhere',self.pin,self.probe())

    def test_actual_marker_cannot_bypass_pin(self):
        c = {'id':'b'*32,'data':str(self.data),'volume':self.pin,
             'users':{'PHOTO':[65521,65521],'ML':[65522,65522],'MEDIA':[65523,65523]}}
        real_verify = h.verify_volume
        with patch.object(h,'verify_volume',side_effect=lambda p,v: real_verify(p,v,self.probe())):
            h.initialize_data(c)
            self.assertEqual(h.verify_data(c),self.data)
        with patch.object(h,'verify_volume',side_effect=lambda p,v: real_verify(p,v,self.probe(uid=OTHER))):
            with self.assertRaises(h.HostError):
                h.verify_data(c)
        self.assertTrue((self.data/'.marb-installation').is_file())
