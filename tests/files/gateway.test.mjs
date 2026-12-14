import { mkdtemp,mkdir,writeFile,readFile,rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createHash,randomBytes,randomUUID } from 'node:crypto';
import assert from 'node:assert/strict';
import { Gateway } from '../../src/server/Marb.Modules.Files/clients/headless/gateway.mjs';
import { EncryptedState,acquireSyncLock } from '../../src/server/Marb.Modules.Files/clients/headless/local.mjs';
import { portablePath } from '../../src/server/Marb.Modules.Files/clients/headless/planner.mjs';
import { reconcile } from '../../src/server/Marb.Modules.Files/clients/headless/sync.mjs';

// Synthetic transport fixture only; actual Gateway + encrypted journal + local FS.
const digest=b=>createHash('sha256').update(b).digest('hex');
const ids={server:randomUUID(),user:randomUUID(),folder:randomUUID(),upload:randomUUID(),file:randomUUID()};
const root=await mkdtemp(join(tmpdir(),'marb-gateway-test-')),drive=join(root,'drive'),cache=join(root,'cache');
await mkdir(drive,{mode:0o700});await mkdir(cache,{mode:0o700});
const key=randomBytes(32),bytes=Buffer.from('0123456789abc'),hash=digest(bytes);
const token='synthetic-session';let receive=Buffer.alloc(0),savedKey,beginCalls=0,putCalls=0,finalCalls=0,losePut=true,complete=false,available=true,wrongUser=false;
const file={id:ids.file,locator:'file-locator',name:'data.bin',directory:false,sizeBytes:bytes.length,etag:'"file-1"',modifiedAt:null};
const status=()=>({id:ids.upload,sizeBytes:bytes.length,receivedBytes:receive.length,chunkBytes:5,state:complete?'complete':'receiving',file:complete?file:null});
const json=(v,status=200)=>Response.json(v,{status});
async function fetcher(url,options){
  assert.equal(url.origin,'https://fixture.invalid');assert.equal(options.redirect,'error');assert.equal(options.headers.Authorization,'Bearer '+token);
  options.signal.throwIfAborted();const p=url.pathname;
  if(p==='/api/v1/server')return json({id:ids.server});
  if(p==='/api/v1/auth/me')return json({userId:wrongUser?randomUUID():ids.user,disabled:false});
  if(p==='/api/v1/files/uploads'&&options.method==='POST'){
    beginCalls++;const body=JSON.parse(options.body);assert.equal(body.sha256,hash);assert.equal(body.sizeBytes,bytes.length);
    if(savedKey)assert.equal(options.headers['Idempotency-Key'],savedKey);else savedKey=options.headers['Idempotency-Key'];return json(status());
  }
  if(p==='/api/v1/files/uploads/'+ids.upload){
    if(options.method==='GET')return json(status());
    if(options.method==='PUT'){
      putCalls++;assert.equal(Number(options.headers['Upload-Offset']),receive.length);
      receive=Buffer.concat([receive,Buffer.from(options.body)]);
      if(losePut){losePut=false;throw new TypeError('synthetic lost acknowledgement');}
      return json(status());
    }
  }
  if(p==='/api/v1/files/uploads/'+ids.upload+'/complete'){
    finalCalls++;assert.equal(digest(receive),hash);complete=true;return json(status());
  }
  if(p==='/api/v1/files/item')return available?json(file):json({},404);
  if(p==='/api/v1/files/content')return new Response(bytes,{headers:{'content-type':'application/octet-stream','content-length':String(bytes.length),etag:file.etag}});
  if(p==='/api/v1/files')return json({items:available?[file]:[],nextCursor:null});
  throw Error('Unexpected fixture request '+p);
}
let checks=0;const gateway=()=>new Gateway({origin:'https://fixture.invalid',bearer:token,serverId:ids.server,userId:ids.user,fetcher});
const state=()=>new EncryptedState(cache,key,ids.server,ids.user);
let g,s;
try{
  await writeFile(join(drive,'data.bin'),bytes);
  assert.throws(()=>portablePath('.marb-trash/x'));checks++;
  const release=await acquireSyncLock(drive,cache);
  await assert.rejects(acquireSyncLock(drive,cache));await release();checks++;
  await assert.rejects(acquireSyncLock(drive,drive));checks++;
  g=gateway();s=state();await assert.rejects(g.snapshot());await g.verify();checks++;
  const abort=new AbortController();
  const args={root:drive,path:'data.bin',folder:'first-folder-locator',folderId:ids.folder,name:'data.bin',expectedHash:hash,state:s};
  await assert.rejects(g.upload({...args,signal:abort.signal,onProgress:()=>abort.abort()}));
  assert.equal(receive.length,5);assert.equal(putCalls,1);assert.equal(beginCalls,1);checks++;
  g.close();s.close();g=gateway();s=state();await g.verify();
  const restored=await g.upload({...args,state:s,folder:'regenerated-folder-locator'});
  assert.equal(restored.id,ids.file);assert.equal(beginCalls,1);assert.equal(putCalls,3);assert.equal(finalCalls,1);assert.deepEqual(receive,bytes);checks++;
  await g.upload({...args,state:s,folder:'third-locator'});assert.equal(putCalls,3);assert.equal(finalCalls,1);checks++;
  available=false;await assert.rejects(g.upload({...args,state:s,folder:'another-locator'}));assert.equal(beginCalls,1);checks++;
  available=true;
  const plan=await reconcile({gateway:g,state:s,root:drive,clientId:'test',apply:true});assert.equal(plan.actions[0].type,'adopt');checks++;
  await rm(join(drive,'data.bin'));
  const deletion=await reconcile({gateway:g,state:s,root:drive,clientId:'test',apply:true});assert.equal(deletion.actions[0].type,'review-local-deletion');assert.equal(deletion.applied,0);checks++;
  const remote=(await g.snapshot()).entries[0];await g.download(remote,drive,'download.bin',null);assert.deepEqual(await readFile(join(drive,'download.bin')),bytes);checks++;
  wrongUser=true;await assert.rejects(g.verify());await assert.rejects(g.snapshot());checks++;
  console.log('Passed '+checks+' gateway/session/transfer-resume scenarios');
}finally{g?.close();s?.close();key.fill(0);await rm(root,{recursive:true,force:true});}
