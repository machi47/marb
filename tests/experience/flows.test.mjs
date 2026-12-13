import { test, after } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { execFileSync } from 'node:child_process';
import { createRequire } from 'node:module';
const root=fileURLToPath(new URL('../../',import.meta.url));
const output=mkdtempSync(join(tmpdir(),'marb-flow-test-'));
after(()=>rmSync(output,{recursive:true,force:true}));
const source=resolve(root,'apps/web/src/lib');
execFileSync('tsc',['--strict','--target','es2022','--module','commonjs','--lib','es2022,dom','--outDir',output,...['api/types','api/transport','api/file-operations','api/feature-transport','shell/pairing-flow'].map(p=>join(source,p+'.ts'))],{stdio:'inherit'});
const require=createRequire(import.meta.url);
const {PairingFlow}=require(join(output,'shell/pairing-flow.js'));
const {GatewayClient}=require(join(output,'api/transport.js'));
const {filesActions,MAX_BROWSER_FILE}=require(join(output,'api/file-operations.js'));
const {mediaActions}=require(join(output,'api/feature-transport.js'));
const id=n=>'00000000-0000-4000-8000-'+String(n).padStart(12,'0');
const start=Date.parse('2026-12-01T00:00:00Z'),expiresAt=new Date(start+300000).toISOString();
const offer={pairingId:id(1),serverId:id(2),origin:'https://example.test',fingerprint:'a'.repeat(64),secret:'b'.repeat(64),expiresAt};
const view=(state='claimed')=>({pairingId:id(1),state,deviceName:'Test phone',comparisonCode:'012345',expiresAt});

test('pairing creation reuses uncertain request key and approval requires a matching observed code',async()=>{
  let state,attempt=0,decisions=0,remote='claimed';const keys=[];
  const session=new AbortController();
  const flow=new PairingFlow({create:async(key)=>{keys.push(key);if(++attempt===1)throw Error('lost response');return offer;},inspect:async()=>view(remote),decide:async(_,approve,code)=>{decisions++;assert.equal(approve,true);assert.equal(code,'012345');remote='approved';}},session.signal,s=>state=s,()=>start,()=> 'stable-key');
  await flow.create();assert.equal(state.retryCreate,true);await flow.create();assert.deepEqual(keys,['stable-key','stable-key']);assert.equal(state.offer.secret,offer.secret);
  await flow.inspect();assert.equal(state.offer,null);assert.equal(state.view.state,'claimed');
  await flow.decide(true,'012346');assert.equal(decisions,0);await flow.decide(true,'012345');assert.equal(decisions,1);assert.equal(state.view.state,'approved');assert.equal(state.offer,null);
  session.abort();assert.equal(state.view,null);assert.equal(state.offer,null);
});
test('uncertain decision requires inspection before replay, and expiry clears comparison and payload',async()=>{
  let state,clock=start,decisions=0;
  const flow=new PairingFlow({create:async()=>offer,inspect:async()=>view(),decide:async()=>{decisions++;throw Error('lost response');}},new AbortController().signal,s=>state=s,()=>clock,()=> 'stable-key');
  await flow.create();await flow.inspect();await flow.decide(true,'012345');assert.equal(state.needsCheck,true);await flow.decide(true,'012345');assert.equal(decisions,1);
  await flow.inspect();assert.equal(state.needsCheck,false);clock+=300001;flow.tick();assert.equal(state.view,null);assert.equal(state.offer,null);flow.close();
});
test('session abort during invitation creation suppresses late secret',async()=>{
  let state,deliver;const session=new AbortController();
  const flow=new PairingFlow({create:()=>new Promise(r=>deliver=r),inspect:async()=>view(),decide:async()=>{}},session.signal,s=>state=s,()=>start,()=> 'key');
  const pending=flow.create();session.abort();deliver(offer);await pending;assert.equal(state.offer,null);assert.equal(state.view,null);assert.equal(state.busy,false);
});
const entry={id:id(3),locator:'file-token',name:'sample.bin',directory:false,sizeBytes:5,etag:'"v1"',modifiedAt:null};
const decode=value=>{assert.equal(typeof value.id,'string');return value;};
const file=new File([new Uint8Array([1,2,3,4,5])],entry.name);
const hash=async()=> 'a'.repeat(64);
function uploadState(offset,state='receiving',receipt=null){return {id:id(4),sizeBytes:5,receivedBytes:offset,chunkBytes:2,state,file:receipt};}
const json=Response.json;

test('Drive upload reconciles an uncertain chunk and finalize via the authoritative status before success',async()=>{
  let offset=0,phase='receiving',lost=true,queries=0;const bytes=[],keys=[],progress=[];
  const api=new GatewayClient(async(path,init)=>{
    if(path==='/api/v1/files/uploads'){keys.push(init.headers['Idempotency-Key']);const b=JSON.parse(init.body);assert.equal(b.sha256,await hash());assert.equal(b.sizeBytes,5);return json(uploadState(offset));}
    if(init.method==='GET'){queries++;return json(uploadState(offset,phase,phase==='complete'?entry:null));}
    if(init.method==='PUT'){assert.equal(init.headers['Content-Type'],'application/octet-stream');assert.equal(Number(init.headers['Upload-Offset']),offset);const data=new Uint8Array(await init.body.arrayBuffer());bytes.push(...data);offset+=data.length;if(lost){lost=false;throw Error('response lost after commit');}return json(uploadState(offset));}
    assert.equal(path.endsWith('/complete'),true);assert.equal(offset,5);phase='complete';throw Error('completion response lost');
  },'test');
  const session=new AbortController(),ops=filesActions(api,session.signal,decode,hash,()=>{},()=> 'upload-key');
  const result=await ops.upload(null,file,(n,total)=>progress.push([n,total]),session.signal);assert.deepEqual(result,entry);assert.deepEqual(bytes,[1,2,3,4,5]);assert.equal(queries,2);assert.deepEqual(keys,['upload-key']);assert.deepEqual(progress.at(-1),[5,5]);api.close();session.abort();
});
test('Drive reselect resumes a stopped upload with its original idempotency key and authoritative offset',async()=>{
  let offset=0,stop=true,generated=0;const keys=[],session=new AbortController();let action=new AbortController();
  const api=new GatewayClient(async(path,init)=>{
    if(path==='/api/v1/files/uploads'){keys.push(init.headers['Idempotency-Key']);return json(uploadState(offset));}
    if(init.method==='PUT'){assert.equal(Number(init.headers['Upload-Offset']),offset);offset+=init.body.size;if(stop){stop=false;action.abort();}return json(uploadState(offset));}
    if(init.method==='GET')return json(uploadState(offset));
    return json(uploadState(offset,'complete',entry));
  },'test');
  const ops=filesActions(api,session.signal,decode,hash,()=>{},()=> 'key-'+(++generated));
  await assert.rejects(ops.upload(null,file,()=>{},action.signal));assert.equal(offset,2);
  action=new AbortController();assert.deepEqual(await ops.upload(null,file,()=>{},action.signal),entry);assert.deepEqual(keys,['key-1','key-1']);assert.equal(generated,1);session.abort();api.close();
});
test('Drive rejects unexpected verified receipts, oversized input and stale exports',async()=>{
  const session=new AbortController(),signal=session.signal;let saves=0,calls=0;
  const bad=new GatewayClient(async()=>{calls++;return json(uploadState(5,'complete',{...entry,sizeBytes:4}));},'test');
  const ops=filesActions(bad,signal,decode,hash,()=>saves++,()=> 'key');
  await assert.rejects(ops.upload(null,file,()=>{},signal));assert.equal(calls,1);
  await assert.rejects(ops.upload(null,{name:'large.bin',size:MAX_BROWSER_FILE+1},()=>{},signal));assert.equal(calls,1);
  const exportApi=new GatewayClient(async(path,init)=>{assert.equal(init.headers['If-Match'],entry.etag);return new Response(new Uint8Array([1,2,3,4,5]),{headers:{etag:'"changed"','content-length':'5'}});},'test');
  await assert.rejects(filesActions(exportApi,signal,decode,hash,()=>saves++).download(entry,signal));assert.equal(saves,0);session.abort();bad.close();exportApi.close();
});
test('Drive exports exact ETag and length as an attachment only',async()=>{
  const session=new AbortController();let saved;
  const api=new GatewayClient(async(path,init)=>{assert.equal(path,'/api/v1/files/content?locator=file-token');assert.equal(init.headers['If-Match'],entry.etag);return new Response(new Uint8Array([1,2,3,4,5]),{headers:{etag:entry.etag,'content-length':'5','content-type':'text/html'}});},'test');
  await filesActions(api,session.signal,decode,hash,(blob,name)=>saved={blob,name}).download(entry,session.signal);
  assert.equal(saved.name,entry.name);assert.equal(saved.blob.type,'application/octet-stream');assert.deepEqual(new Uint8Array(await saved.blob.arrayBuffer()),new Uint8Array([1,2,3,4,5]));session.abort();api.close();
});

test('current lane06 original-media download uses the authenticated bounded gateway route',async()=>{
  const session=new AbortController(),action=new AbortController(),ref='a'.repeat(24),calls=[];
  const api=new GatewayClient(async(path,init)=>{
    calls.push(path);assert.equal(init.headers.Authorization,'Bearer synthetic');assert.equal(init.credentials,'omit');assert.equal(init.redirect,'error');
    return new Response(new Uint8Array([1,2,3]),{headers:{'content-type':'video/mp4','content-length':'3'}});
  },'synthetic');
  const ops=mediaActions(api,session.signal);
  assert.equal(ops.supportsOriginalDownloads,true);assert.equal(ops.mountHls,undefined);
  const path='/api/v1/media/items/'+ref+'/download';
  assert.deepEqual(new Uint8Array(await (await ops.fetch(path,action.signal)).arrayBuffer()),new Uint8Array([1,2,3]));
  for(const bad of [path+'?token=x','https://elsewhere.test'+path,'/api/v1/media/items/short/download','/api/v1/media/items/'+ref+'/progress']){
    await assert.rejects(ops.fetch(bad,action.signal));
  }
  assert.deepEqual(calls,[path]);
  session.abort();await assert.rejects(ops.fetch(path,action.signal));assert.equal(calls.length,1);api.close();
});
test('media download 401 purges the session; oversized response is rejected before buffering',async()=>{
  const session=new AbortController(),ref='a'.repeat(24),path='/api/v1/media/items/'+ref+'/download';
  let denied=false,invalidations=0;
  const api=new GatewayClient(async()=>denied?new Response(null,{status:401}):
    new Response(new Uint8Array([1]),{headers:{'content-length':String(128*1024*1024+1)}}),'synthetic');
  api.onAuthorizationLost(()=>invalidations++);
  const ops=mediaActions(api,session.signal);
  await assert.rejects(ops.fetch(path,session.signal));assert.equal(invalidations,0);
  denied=true;await assert.rejects(ops.fetch(path,session.signal));assert.equal(invalidations,1);
  session.abort();api.close();
});
