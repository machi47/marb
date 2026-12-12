import { mkdtemp, mkdir, writeFile, readFile, readdir, symlink, rm, lstat, open } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createHash, randomBytes } from 'node:crypto';
import { Readable } from 'node:stream';
import assert from 'node:assert/strict';
import { EncryptedState, install, scanLocal, safePath, hashFile } from '../../src/server/Marb.Modules.Files/clients/headless/local.mjs';
const root=await mkdtemp(join(tmpdir(),'marb-files-test-'));
const drive=join(root,'drive'),state=join(root,'state');
await mkdir(drive,{mode:0o700});await mkdir(state,{mode:0o700});
const bytes=Buffer.from('synthetic new file\0\u00e9'),old=Buffer.from('synthetic old file');
const sha=b=>createHash('sha256').update(b).digest('hex');
const master=randomBytes(32);let count=0;
try{
  await install(drive,'doc.txt',Readable.from([bytes]),{size:bytes.length,sha256:sha(bytes)});
  assert.deepEqual(await readFile(join(drive,'doc.txt')),bytes);count++;
  await install(drive,'doc.txt',Readable.from([bytes]),{size:bytes.length,sha256:sha(bytes)});count++;
  await assert.rejects(install(drive,'doc.txt',Readable.from([old]),{size:old.length,sha256:sha(old)}));
  assert.deepEqual(await readFile(join(drive,'doc.txt')),bytes);count++;
  const replaced=await install(drive,'doc.txt',Readable.from([old]),{size:old.length,sha256:sha(old),expectedLocalHash:sha(bytes)});
  assert.deepEqual(await readFile(replaced.backup),bytes);assert.deepEqual(await readFile(join(drive,'doc.txt')),old);count++;
  await assert.rejects(install(drive,'bad.txt',Readable.from([bytes]),{size:bytes.length,sha256:sha(old)}));
  await assert.rejects(lstat(join(drive,'bad.txt')));count++;
  if(process.platform!=='win32'){
    await symlink(root,join(drive,'escape'));await assert.rejects(safePath(drive,'escape/state'));await assert.rejects(scanLocal(drive));await rm(join(drive,'escape'));count++;
  }
  const scan=await scanLocal(drive);assert.equal(scan.entries.length,1);assert.equal(scan.recovery.length,1);count++;
  const s1=new EncryptedState(state,master,'server-a','user-a');
  await s1.save('transfer',{offset:17,privateName:'not plaintext'});s1.close();
  const s2=new EncryptedState(state,master,'server-a','user-a');assert.equal((await s2.load('transfer')).offset,17);count++;
  const s3=new EncryptedState(state,master,'server-a','user-b');assert.equal(await s3.load('transfer'),null);count++;
  const record=await s2.path('record','transfer');assert.equal((await readFile(record)).includes(Buffer.from('not plaintext')),false);count++;
  await s2.pin('f1',{etag:'"v1"',size:bytes.length,sha256:sha(bytes)},Readable.from([bytes]));s2.close();
  const s4=new EncryptedState(state,master,'server-a','user-a');await s4.restore('f1',drive,'offline.txt');
  assert.deepEqual(await readFile(join(drive,'offline.txt')),bytes);count++;
  await assert.rejects(s3.restore('f1',drive,'wrong-scope.txt'));count++;
  const encrypted=await s4.path('pin',(await s4.load('pin:f1')).blob);assert.equal((await readFile(encrypted)).includes(bytes),false);count++;
  const f=await open(encrypted,'r+');const bit=Buffer.alloc(1);await f.read(bit,0,1,20);bit[0]^=1;await f.write(bit,0,1,20);await f.close();
  await assert.rejects(s4.restore('f1',drive,'tampered.txt'));await assert.rejects(lstat(join(drive,'tampered.txt')));count++;
  await s4.unpin('f1');await assert.rejects(s4.restore('f1',drive,'removed.txt'));count++;
  await s4.pin('zero',{etag:'"empty"',size:0,sha256:sha(Buffer.alloc(0))},Readable.from([]));await s4.restore('zero',drive,'empty.txt');assert.equal((await readFile(join(drive,'empty.txt'))).length,0);count++;
  s4.close();await assert.rejects(s4.load('transfer'));count++;
  s3.close();console.log(`Passed ${count} filesystem/encrypted-cache scenarios`);
}finally{master.fill(0);await rm(root,{recursive:true,force:true});}
