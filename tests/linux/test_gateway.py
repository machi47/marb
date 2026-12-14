"""Local deployment boundary tests; real Docker and .NET remain qualification gates."""
import argparse
import hashlib
import http.server
import json
import os
from pathlib import Path
import stat
import ssl
import threading
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile

from test_host import HOST, h
sys.path.insert(0,str(HOST.parent))
import gateway as g

SERVER='4e21ac64-48a3-4da4-bc5b-77c78014eb2b'
BINDING=g.binding('https://127.0.0.1:8443','127.0.0.1','172.31.250.0/28','172.31.250.2')


class GatewayPureTests(unittest.TestCase):
    def test_explicit_private_binding(self):
        self.assertEqual(BINDING['address'],'172.31.250.2')
        for args in [('https://0.0.0.0:8443','0.0.0.0','172.31.250.0/28','172.31.250.2'),
                     ('https://8.8.8.8:8443','8.8.8.8','172.31.250.0/28','172.31.250.2'),
                     ('https://127.0.0.1:8443/path','127.0.0.1','172.31.250.0/28','172.31.250.2'),
                     ('https://127.0.0.1:443','127.0.0.1','172.31.250.0/28','172.31.250.2'),
                     ('https://127.0.0.1:8443','127.0.0.1','172.31.250.0/28','172.31.250.1'),
                     ('https://172.31.250.3:8443','172.31.250.3','172.31.250.0/28','172.31.250.2')]:
            with self.subTest(args=args),self.assertRaises(g.h.HostError): g.binding(*args)

    def test_maintenance_and_runtime_secret_separation(self):
        c={'serverId':SERVER,'binding':BINDING}
        runtime=g.environment(c,True); maintenance=g.environment(c)
        self.assertEqual(runtime['Marb__Database__RuntimeOnly'],'true')
        self.assertEqual(runtime['Marb__Database__ExpectedServerId'],SERVER)
        self.assertEqual(runtime['Marb__Ingress__ExpectedServerId'],SERVER)
        self.assertNotIn('Marb__Database__MigrationConnectionFile',runtime)
        self.assertNotIn('Marb__Ingress__Origin',maintenance)
        self.assertNotIn('Marb__Database__RuntimeOnly',maintenance)
        for module in g.MODULES: self.assertEqual(runtime['Marb__Modules__'+module],maintenance['Marb__Modules__'+module])
        self.assertEqual(runtime['Marb__Quotas__Enabled'],'false')
        self.assertEqual(runtime['Marb__Media__Enabled'],'false')

    def test_archive_digest_and_traversal(self):
        with tempfile.TemporaryDirectory() as t:
            root=Path(t); source=root/'source.zip'
            with zipfile.ZipFile(source,'w') as z: z.writestr('app.dll',b'fixture')
            digest=g.sha256(source)
            self.assertEqual(g.extract_package(source,digest,root/'app',{'app.dll'}),{'app.dll':hashlib.sha256(b'fixture').hexdigest()})
            with self.assertRaises(g.h.HostError): g.extract_package(source,'a'*64,root/'wrong',{'app.dll'})
            for name in ('../escape','/absolute','bad\\name','nested/../escape'):
                with zipfile.ZipFile(source,'w') as z: z.writestr(name,b'fixture')
                with self.subTest(name=name),self.assertRaises(g.h.HostError): g.extract_package(source,g.sha256(source),root/'bad',set())
            link=zipfile.ZipInfo('link'); link.create_system=3; link.external_attr=(stat.S_IFLNK|0o777)<<16
            with zipfile.ZipFile(source,'w') as z: z.writestr(link,'/root')
            with self.assertRaises(g.h.HostError): g.extract_package(source,g.sha256(source),root/'bad',set())

    def test_gateway_quiescence_fences_engine_stop(self):
        host=object.__new__(h.Host); host.config={'id':'a'*32}
        with patch.object(host,'docker',return_value='container-id') as docker:
            with self.assertRaises(h.HostError): host.gateway_quiescent()
            self.assertEqual(docker.call_args.args,('ps','-aq','--filter','label=io.marb.gateway='+'a'*32))


@unittest.skipUnless(os.geteuid()==0,'root-owned gateway stage fixture')
class GatewayFilesystemTests(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory(prefix='marb-gateway-',dir='/root'); self.addCleanup(self.temp.cleanup)
        self.root=Path(self.temp.name); self.host=object.__new__(h.Host)
        self.host.config={'id':'a'*32,'data':str(self.root)}; self.host.root=self.root
        self.g=g.Gateway(self.host)
        self.old_umask=os.umask(0o077); self.addCleanup(os.umask,self.old_umask)
        self.addCleanup(patch.stopall)
        patch.object(self.host,'validate',return_value={'CORE_PASSWORD':'b'*64,'CORE_MIGRATOR_PASSWORD':'c'*64}).start()
        patch.object(self.g,'docker',side_effect=lambda *a,**kw: 'linux/amd64\n' if a[0]=='image' else 'Microsoft.AspNetCore.App 10.0.16 [/usr/share/dotnet]\nMicrosoft.NETCore.App 10.0.16 [/usr/share/dotnet]\n' if a[0]=='run' else '').start()
        app=self.root/'gateway.zip'; op=self.root/'operator.zip'
        for path,required in ((app,g.REQUIRED_APP),(op,g.REQUIRED_OPERATOR)):
            with zipfile.ZipFile(path,'w') as z:
                for name in required: z.writestr(name,b'synthetic fixture')
        self.args=argparse.Namespace(origin=BINDING['origin'],host_ip=BINDING['host'],subnet=BINDING['subnet'],address=BINDING['address'],
            runtime_image='mcr.microsoft.com/dotnet/aspnet@sha256:'+'d'*64,gateway_zip=str(app),gateway_sha256=g.sha256(app),operator_zip=str(op),operator_sha256=g.sha256(op))

    def test_stage_actual_openssl_and_package_modes(self):
        self.g.stage(self.args); c=self.g.config()
        self.assertEqual(c['phase'],'staged'); self.assertIsNone(c['serverId'])
        root=self.g.root
        self.assertEqual((root/'runtime-secret').stat().st_uid,g.UID)
        self.assertEqual((root/'runtime-secret/db').stat().st_mode&0o777,0o400)
        self.assertEqual((root/'app').stat().st_mode&0o777,0o755)
        self.assertFalse(list(root.rglob('*.key')))
        self.assertNotEqual(g.sha256(root/'runtime-secret/ingress.pem'),g.sha256(root/'runtime-secret/key-encryption.pem'))
        with self.assertRaises(g.h.HostError): self.g.stage(self.args)
        (root/'app/Marb.Api.dll').write_bytes(b'tampered')
        with self.assertRaises(g.h.HostError): self.g.config()

    def test_real_tls_readiness_requires_exact_leaf(self):
        self.g.stage(self.args); c=self.g.config(); root=self.g.root
        key=self.root/'fixture-key.pem'
        g.h.run(['openssl','pkcs12','-in',str(root/'runtime-secret/ingress.pfx'),'-nocerts','-nodes',
                 '-passin','file:'+str(root/'runtime-secret/ingress-password'),'-out',str(key)],timeout=10)
        class Handler(http.server.BaseHTTPRequestHandler):
            def do_GET(self):
                self.send_response(200 if self.path=='/health/ready' else 404); self.end_headers()
            def log_message(self,*args): pass
        server=http.server.ThreadingHTTPServer(('127.0.0.1',0),Handler)
        context=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(str(root/'runtime-secret/ingress.pem'),str(key))
        server.socket=context.wrap_socket(server.socket,server_side=True)
        worker=threading.Thread(target=server.serve_forever,daemon=True); worker.start()
        try:
            c['binding']['port']=server.server_port
            self.assertTrue(g.probe(root,c))
            with self.assertRaises(g.h.HostError): g.probe(root,{**c,'pin':'0'*64})
        finally:
            server.shutdown(); server.server_close(); worker.join(timeout=3); key.unlink()

    def test_migration_journal_survives_grant_failure(self):
        self.g.stage(self.args)
        with patch.object(self.g,'maintenance',side_effect=['Marb database migrated. Server ID: '+SERVER+'\n',g.h.HostError('grants failed')]):
            with self.assertRaises(g.h.HostError): self.g.provision()
        self.assertEqual(self.g.config()['phase'],'migrated')
        self.assertEqual(self.g.config()['serverId'],SERVER)
        with patch.object(self.g,'maintenance',side_effect=['Marb database migrated. Server ID: '+SERVER+'\n','']) as op:
            self.g.provision()
            self.assertEqual(op.call_args_list[0].args[1],['db-migrate','--server-id',SERVER])
            self.assertEqual(op.call_args_list[1].args[1],['db-grants','--server-id',SERVER,'--runtime-role','marb'])
        self.assertEqual(self.g.config()['phase'],'ready')

    def test_runtime_mount_has_no_migration_credentials(self):
        self.g.stage(self.args)
        c=self.g.config(); c['serverId']=SERVER
        runtime=self.g.common(g.environment(c,True)); maintenance=self.g.common(g.environment(c),migrate=True)
        self.assertNotIn('migration-secret',' '.join(runtime)); self.assertIn('migration-secret',' '.join(maintenance))
        self.assertNotIn('/var/run/docker.sock',' '.join(runtime)); self.assertIn('--read-only',runtime)
        self.assertIn('1654:1654',runtime); self.assertNotIn('--privileged',runtime)

    def test_wrong_uuid_does_not_advance_journal(self):
        self.g.stage(self.args)
        with patch.object(self.g,'maintenance',return_value='Marb database migrated. Server ID: '+SERVER):
            with self.assertRaises(g.h.HostError): self.g.provision('e492742d-4a7a-4ccf-ac0f-8f9ad00b01ab')
        self.assertEqual(self.g.config()['phase'],'staged')
