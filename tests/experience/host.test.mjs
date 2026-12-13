import { test, after } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { execFileSync } from 'node:child_process';
import { createRequire } from 'node:module';
const root=fileURLToPath(new URL('../../',import.meta.url));
const out=mkdtempSync(join(tmpdir(),'marb-host-test-'));
after(()=>rmSync(out,{recursive:true,force:true}));
const source=resolve(root,'apps/web/src/lib/api');
execFileSync('tsc',['--strict','--target','es2022','--module','commonjs','--lib','es2022,dom','--outDir',out,...['types','transport','host'].map(p=>join(source,p+'.ts'))],{stdio:'inherit'});
const require=createRequire(import.meta.url);
const {HostControls,decodeHostStatus}=require(join(out,'host.js'));
const {GatewayClient}=require(join(out,'transport.js'));
const status={observedAt:'2026-12-13T12:00:00Z',ready:true,diskWritable:true,freeBytes:null,totalBytes:null,requestedProfile:'Auto',effectiveProfile:'Balanced',gameDetected:false,detectionAvailable:false,backgroundConcurrency:2};
test('host snapshot distinguishes requested/effective profile and unknown disk from zero',()=>{
  assert.equal(decodeHostStatus(status).freeBytes,null);
  assert.equal(decodeHostStatus({...status,freeBytes:0,totalBytes:1}).freeBytes,0);
  assert.throws(()=>decodeHostStatus({...status,freeBytes:2,totalBytes:1}));
  assert.throws(()=>decodeHostStatus({...status,effectiveProfile:'unknown'}));
  assert.throws(()=>decodeHostStatus({...status,backgroundConcurrency:65}));
  assert.throws(()=>decodeHostStatus({...status,observedAt:'today'}));
});
test('host profile uses exact wire body, idempotency and confirmed response',async()=>{
  let state,calls=0;
  const session=new AbortController();
  const api=new GatewayClient(async(path,init)=>{
    if(path.endsWith('/status'))return Response.json(status);
    calls++;assert.equal(path,'/api/v1/host/profile');assert.equal(init.method,'PUT');assert.equal(init.headers['Idempotency-Key'],'test-key');
    assert.deepEqual(JSON.parse(init.body),{profile:'Gaming'});
    return Response.json({...status,requestedProfile:'Gaming',effectiveProfile:'Balanced'});
  },'test');
  const flow=new HostControls(api,session.signal,s=>state=s,()=> 'test-key');
  await flow.refresh();await flow.apply('Gaming');assert.equal(calls,1);assert.equal(state.status.requestedProfile,'Gaming');assert.equal(state.status.effectiveProfile,'Balanced');assert.match(state.message,/confirmed/);
  session.abort();assert.equal(state.status,null);api.close();
});
test('uncertain host effect must be inspected; no blind replay',async()=>{
  let state,changes=0,remote='Auto';
  const session=new AbortController(),api=new GatewayClient(async(path)=>{
    if(path.endsWith('/status'))return Response.json({...status,requestedProfile:remote});
    changes++;remote='Paused';throw Error('lost response');
  },'test');
  const flow=new HostControls(api,session.signal,s=>state=s,()=> 'key');
  await flow.refresh();await flow.apply('Paused');assert.equal(state.unconfirmed,'Paused');assert.equal(state.status,null);
  await flow.apply('Paused');assert.equal(changes,1);
  await flow.refresh();assert.equal(state.status.requestedProfile,'Paused');assert.match(state.message,/not confirmed/);
  session.abort();api.close();
});
test('stale local observation cannot initiate a mutation',async()=>{
  let state,now=0,mutations=0;
  const session=new AbortController(),api=new GatewayClient(async path=>{if(path.endsWith('/status'))return Response.json(status);mutations++;return Response.json(status);},'test');
  const flow=new HostControls(api,session.signal,s=>state=s,()=> 'key',()=>now);
  await flow.refresh();now=61000;await flow.apply('Gaming');assert.equal(mutations,0);assert.equal(state.status,null);session.abort();api.close();
});
