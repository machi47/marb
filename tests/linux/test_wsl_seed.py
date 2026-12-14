import importlib.util
import io
import json
import os
from pathlib import Path, PurePosixPath
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch
from test_host import h, HOST, catalog

ROOT = HOST.parents[3]


def load(name,path):
    spec=importlib.util.spec_from_file_location(name,path)
    module=importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


with patch.dict(sys.modules,{'host':h}):
    seed=load('marb_wsl_prepare',HOST.with_name('wsl_prepare.py'))
archive=load('marb_seed_archive',ROOT/'deployment/linux/wsl/validate_seed.py')


@unittest.skipUnless(os.geteuid()==0,'root-only synthetic seed initialization')
class SeedTests(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory(prefix='marb-wsl-test-',dir='/root')
        self.addCleanup(self.temp.cleanup)
        self.root=Path(self.temp.name)
        self.state=self.root/'state'; self.assets=self.root/'assets'; self.data=self.root/'data'
        self.assets.mkdir(mode=0o700)
        self.marker=self.assets/'wsl-seed.json'
        self.c=catalog()
        for item in self.c['images'].values():
            item['digest']='sha256:'+'a'*64
        (self.assets/'images.json').write_text(json.dumps(self.c))
        (self.assets/'compose.json').write_text('{"services": {}}')
        for name in ('init-role.sh','init-core-role.sh'):
            (self.assets/name).touch()
        self.addCleanup(patch.stopall)
        patch.object(seed,'SEED',dict(seed.SEED,data=str(self.data))).start()
        h.save(self.marker,seed.SEED)
        patch.object(h,'users',return_value={'PHOTO':[65521,65521], 'ML':[65522,65522], 'MEDIA':[65523,65523]}).start()
        patch.object(h,'verify_volume').start()
        self.pin=h.volume_pin('/', '4e21ac64-48a3-4da4-bc5b-77c78014eb2b')
        self.lock={k:dict(v,ref=h.pinned_ref(v['tag'],v['digest'])) for k,v in self.c['images'].items()}

    def prepare(self):
        return seed.prepare(self.state,self.assets,self.marker,volume_probe=lambda:self.pin)

    def fetch(self,host):
        host.config['images']=self.lock
        host.store()

    def test_interrupted_fetch_resumes_without_rotating_secrets(self):
        with patch.object(h.Host,'fetch',side_effect=h.HostError('interrupted')):
            with self.assertRaises(h.HostError): self.prepare()
        first=h.read_private(self.state/'secrets.json')
        identity=h.read_private(self.state/'state.json')['id']
        self.assertEqual(h.read_private(self.state/'wsl-seed.json')['phase'],'pending')
        with patch.object(h.Host,'fetch',autospec=True,side_effect=self.fetch) as fetch:
            self.assertTrue(self.prepare())
            self.assertFalse(self.prepare())
            self.assertEqual(fetch.call_count,1)
        self.assertEqual(first,h.read_private(self.state/'secrets.json'))
        self.assertEqual(identity,h.read_private(self.state/'state.json')['id'])

    def test_existing_unrelated_installation_not_adopted(self):
        self.state.mkdir(mode=0o700)
        h.save(self.state/'foreign.json',{'value':'retain'})
        with self.assertRaises(h.HostError): self.prepare()
        self.assertFalse(self.data.exists())
        self.assertTrue((self.state/'foreign.json').exists())

    def test_completed_identity_mismatch_refused(self):
        with patch.object(h.Host,'fetch',autospec=True,side_effect=self.fetch): self.prepare()
        h.save(self.state/'wsl-seed.json',{'format':1,'phase':'complete','id':'f'*32})
        with patch.object(h.Host,'fetch') as fetch:
            with self.assertRaises(h.HostError): self.prepare()
            fetch.assert_not_called()

    def test_missing_pin_or_marker_rejected(self):
        with self.assertRaises(h.HostError): seed.prepare(self.state,self.assets,self.marker,volume_probe=lambda:None)
        self.assertFalse(self.data.exists())
        h.save(self.marker,{'unexpected':True})
        with self.assertRaises(h.HostError): self.prepare()


class ArchiveTests(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory(prefix='marb-seed-tar-')
        self.addCleanup(self.temp.cleanup)
        self.root=Path(self.temp.name); self.context=self.root/'context'; self.context.mkdir()
        self.pins=dict.fromkeys(archive.PACKAGE_NAMES,'1.2.3')
        self.base='docker.io/library/ubuntu@sha256:'+'a'*64
        self.image='sha256:'+'b'*64
        self.tar=self.root/'rootfs.tar'
        files={'wsl.conf':b'[boot]\nsystemd=true\n','package/host.py':b'host','package/wsl_prepare.py':b'prepare',
               'package/wsl-seed.json':b'{}','package/services/images.json':json.dumps({'images':{'core':{'digest':'sha256:'+'a'*64}}}).encode(),
               'units/marb-stack.service':b'unit','units/marb-wsl-prepare.service':b'unit','units/marb-stack.service.d/seed.conf':b'dropin'}
        for name,data in files.items():
            p=self.context/name; p.parent.mkdir(parents=True,exist_ok=True); p.write_bytes(data)

    def make_tar(self,extra=None,changed=None,inventory=None):
        files={k:p.read_bytes() for k,p in archive.expected_files(self.context).items()}
        files['etc/machine-id']=b''
        files[archive.INVENTORY]=inventory if inventory is not None else ''.join(f'{k}\t{v}\n' for k,v in self.pins.items()).encode()
        files.update(changed or {}); files.update(extra or {})
        dirs={str(p) for name in files for p in PurePosixPath(name).parents if str(p)!='.'}
        with tarfile.open(self.tar,'w') as tf:
            for name in sorted(dirs):
                t=tarfile.TarInfo(name); t.type=tarfile.DIRTYPE; t.mode=0o755; tf.addfile(t)
            for name,data in files.items():
                t=tarfile.TarInfo(name); t.mode=0o600 if name.endswith('wsl-seed.json') else 0o644; t.size=len(data); tf.addfile(t,io.BytesIO(data))

    def validate(self):
        return archive.validate(self.tar,self.context,self.base,self.pins,self.image)

    def test_manifest_binds_archive_and_input_bytes(self):
        self.make_tar(); result=self.validate()
        self.assertEqual(result['rootfsSha256'],archive.sha256(self.tar)); self.assertEqual(result['packagePins'],self.pins)

    def test_rejects_private_state_machine_id_and_initialized_docker(self):
        for name in ('etc/marb-linux/secrets.json','etc/machine-id','var/lib/docker/data','var/lib/containerd/metadata.db','root/.ssh/id_rsa'):
            with self.subTest(name=name):
                self.make_tar(extra={name:b'not allowed'})
                with self.assertRaises(ValueError): self.validate()

    def test_rejects_changed_source_or_unapproved_package(self):
        self.make_tar(changed={'opt/marb-host/host.py':b'changed'})
        with self.assertRaises(ValueError): self.validate()
        self.make_tar(inventory=b'docker-ce\t9.9.9\n')
        with self.assertRaises(ValueError): self.validate()
