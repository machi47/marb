import { test, after } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { execFileSync } from 'node:child_process';
import { createRequire } from 'node:module';

// Compile the real shared TypeScript modules. No browser or service is mocked
// into the product build; only these tests inject synthetic HTTP responses.
const root=fileURLToPath(new URL('../../',import.meta.url));
const output=mkdtempSync(join(tmpdir(),'marb-web-test-'));
after(()=>rmSync(output,{recursive:true,force:true}));
const source=resolve(root,'apps/web/src/lib');
execFileSync('tsc',['--strict','--target','es2022','--module','commonjs','--lib','es2022,dom','--outDir',output,...['api/types','api/transport','api/storage','api/identity','api/feature-transport','shell/dashboard'].map(p=>join(source,p+'.ts'))],{stdio:'inherit'});
const require=createRequire(import.meta.url);
const {GatewayClient,GatewayError,gatewayPath,MAX_JSON_BYTES}=require(join(output,'api/transport.js'));
const {decodeCapabilities,decodeJobs}=require(join(output,'api/types.js'));
const {decodeStorage}=require(join(output,'api/storage.js'));
const {BrowserSession,decodeUsers}=require(join(output,'api/identity.js'));
const {photoThumbnail,mediaActions,pairingWriter}=require(join(output,'api/feature-transport.js'));
const {Dashboard}=require(join(output,'shell/dashboard.js'));
const id=n=>'00000000-0000-4000-8000-'+String(n).padStart(12,'0');
const user={userId:id(1),householdId:id(2),username:'test',displayName:'Test',role:'member',disabled:false};
const server={id:id(3),displayName:'Test server',apiVersion:'1',capabilities:[]};
const scope={householdId:id(2),kind:'PrivateUser',scopeId:id(1)};
const storage={scope,catalog:{assetCount:2,logicalBytes:100},quota:null,enforcementAvailable:false};
const job=n=>({id:id(n),type:'test',state:'running',attempt:1,progress:0.5,updatedAt:'2026-01-01T00:00:00Z',safeErrorCode:null});
const now=Date.parse('2026-01-01T00:00:00Z');
const token=(access='a',refresh='b',expires=now+60000)=>({userId:id(1),householdId:id(2),deviceId:id(4),sessionId:id(5),accessToken:access.repeat(64),refreshToken:refresh.repeat(64),accessExpiresAt:new Date(expires).toISOString(),refreshExpiresAt:new Date(now+600000).toISOString()});
const json=value=>Response.json(value);
const rejected=(status)=>new Response(null,{status});

test('gateway path is relative and contained; no escaped slash or fragment',()=>{
  assert.equal(gatewayPath('/api/v1/jobs?limit=50&cursor=a%2Fb'),'/api/v1/jobs?limit=50&cursor=a%2Fb');
  for(const p of ['https://other/api/v1/jobs','//other/api/v1/jobs','/api/v1/../../outside','/api/v1/%2fsecret','/api/v1/%255csecret','/api/v1/jobs#fragment','/api/v1/\\other'])assert.throws(()=>gatewayPath(p));
});
test('transport sends only scoped bearer, no cookies or redirects, and distinguishes 401/403',async()=>{
  let status=401, calls=0;
  const api=new GatewayClient(async(path,init)=>{calls++;assert.equal(path,'/api/v1/server');assert.equal(init.credentials,'omit');assert.equal(init.cache,'no-store');assert.equal(init.redirect,'error');assert.equal(init.headers.Authorization,'Bearer test');return rejected(status);},'test');
  await assert.rejects(api.get('/api/v1/server'),e=>e instanceof GatewayError&&e.status===401);
  status=403;await assert.rejects(api.get('/api/v1/server'),e=>e.status===403);
  api.close();await assert.rejects(api.get('/api/v1/server'));assert.equal(calls,2);
});
test('transport rejects malformed, non-JSON, oversized and late responses',async()=>{
  const bad=[new Response('{',{headers:{'content-type':'application/json'}}),new Response('html',{headers:{'content-type':'text/html'}}),new Response('x'.repeat(MAX_JSON_BYTES+1),{headers:{'content-type':'application/json'}})];
  for(const response of bad)await assert.rejects(new GatewayClient(async()=>response).get('/api/v1/server'));
  let deliver;const api=new GatewayClient(()=>new Promise(r=>deliver=r));
  const pending=api.get('/api/v1/server');api.close();deliver(json(server));await assert.rejects(pending);
});
test('capabilities and jobs reject unknown states, duplicate IDs and over-limit page',()=>{
  assert.throws(()=>decodeCapabilities([{id:'drive',state:'magic'}]));
  assert.throws(()=>decodeCapabilities([{id:'drive',state:'available'},{id:'drive',state:'available'}]));
  assert.throws(()=>decodeJobs({items:[job(8),job(8)]}));
  assert.throws(()=>decodeJobs({items:Array.from({length:101},(_,i)=>job(i+10))}));
  assert.throws(()=>decodeJobs({items:[{...job(8),attempt:-1}]}));
});
test('storage distinguishes unknown quota from zero and validates scope and byte precision',()=>{
  assert.equal(decodeStorage(storage,'PrivateUser').quota,null);
  assert.throws(()=>decodeStorage(storage,'HouseholdLibrary'));
  assert.throws(()=>decodeStorage({...storage,enforcementAvailable:true},'PrivateUser'));
  assert.throws(()=>decodeStorage({...storage,catalog:{assetCount:1,logicalBytes:2**53}},'PrivateUser'));
  assert.throws(()=>decodeUsers([{...user,householdId:id(99)}],id(2)));
});
test('session validates profile, rotates once for concurrent callers and confirms 204 logout',async()=>{
  let clock=now,rotations=0,logout=0;
  const session=new BrowserSession(async(path,init)=>{
    if(path.endsWith('/login'))return json(token());
    if(path.endsWith('/me')){assert.equal(init.headers.Authorization,'Bearer '+'a'.repeat(64));return json(user);}
    if(path.endsWith('/refresh')){rotations++;assert.equal(JSON.parse(init.body).refreshToken,'b'.repeat(64));return json(token('c','d',now+600000));}
    if(path.endsWith('/logout')){logout++;assert.equal(init.headers.Authorization,'Bearer '+'c'.repeat(64));return rejected(204);}
    throw Error('unexpected request');
  },()=>clock);
  await session.signIn('test','test');clock+=40000;
  await Promise.all([session.ensureFresh(),session.ensureFresh(),session.ensureFresh()]);
  assert.equal(rotations,1);await session.logout();assert.equal(logout,1);assert.equal(session.signedIn,false);
});
test('session rejects identity mismatch and never retries uncertain refresh',async()=>{
  let clock=now,rotations=0;
  const session=new BrowserSession(async(path)=>{
    if(path.endsWith('/login'))return json(token());if(path.endsWith('/me'))return json(user);
    rotations++;throw Error('connection lost after send');
  },()=>clock);
  await session.signIn('test','test');clock+=50000;
  await assert.rejects(session.ensureFresh());await assert.rejects(session.ensureFresh());assert.equal(rotations,1);assert.equal(session.signedIn,false);
  const mismatch=new BrowserSession(async p=>p.endsWith('/login')?json(token()):json({...user,userId:id(99)}),()=>now);
  await assert.rejects(mismatch.signIn('test','test'));assert.equal(mismatch.signedIn,false);
});
test('dashboard scopes real reads, keeps independent permission errors and gates admin list',async()=>{
  let state,admin=false;const paths=[];
  const fetcher=async path=>{paths.push(path);if(path.endsWith('/me'))return json({...user,role:admin?'admin':'member'});if(path.endsWith('/server'))return json(server);if(path.includes('/storage'))return rejected(403);if(path.includes('/jobs'))return json({items:[job(8)],nextCursor:null});if(path.endsWith('/users'))return json([{...user,role:'admin'}]);throw Error('unknown');};
  const dash=new Dashboard(s=>state=s,()=>new GatewayClient(fetcher));await dash.refresh();
  assert.equal(state.storage.kind,'error');assert.equal(state.jobs.kind,'ready');assert.ok(!paths.some(p=>p.endsWith('/users')));assert.equal(dash.context.userId,user.userId);
  admin=true;await dash.refresh('HouseholdLibrary');assert.equal(state.users.kind,'ready');assert.ok(paths.some(p=>p.includes('scopeKind=HouseholdLibrary')));
  dash.lock();assert.equal(dash.context,null);assert.equal(state.jobs.kind,'idle');
});
test('dashboard rejects stale responses after lock and clears on unauthorized',async()=>{
  let state,deliver,authLost=0;const dash=new Dashboard(s=>state=s,()=>new GatewayClient(()=>new Promise(r=>deliver=r)),()=>authLost++);
  const pending=dash.refresh();dash.lock();deliver(json(user));await pending;assert.equal(state.locked,true);assert.equal(state.user,null);assert.equal(authLost,0);
  const unauthorized=new Dashboard(s=>state=s,()=>new GatewayClient(async()=>rejected(401)),()=>authLost++);
  await unauthorized.refresh();assert.equal(state.locked,true);assert.equal(authLost,1);assert.equal(state.user,null);
});
test('dashboard deduplicates paged jobs and rejects repeated cursor',async()=>{
  let state;const fetcher=async path=>{if(path.endsWith('/me'))return json(user);if(path.endsWith('/server'))return json(server);if(path.includes('/storage'))return json(storage);if(path.includes('cursor=second'))return json({items:[job(9)],nextCursor:'second'});if(path.includes('cursor=first'))return json({items:[job(8),job(9)],nextCursor:'second'});return json({items:[job(8)],nextCursor:'first'});};
  const dash=new Dashboard(s=>state=s,()=>new GatewayClient(fetcher));await dash.refresh();const context=dash.context;await dash.loadMore();assert.equal(dash.context,context);assert.equal(state.jobs.data.length,2);await dash.loadMore();assert.ok(state.moreError);assert.equal(state.jobs.data.length,2);dash.lock();
});

test('explicit no-content confirmation rejects JSON null and clears local credentials',async()=>{
  const session=new BrowserSession(async path=>path.endsWith('/login')?json(token()):path.endsWith('/me')?json(user):json(null),()=>now);
  await session.signIn('test','test');await assert.rejects(session.logout());assert.equal(session.signedIn,false);
});
test('authenticated byte/mutation seams enforce scoped routes, headers, limits and cancellation',async()=>{
  const seen=[];const session=new AbortController();
  const client=new GatewayClient(async(path,init)=>{seen.push([path,init]);if(init.method==='GET')return new Response(new Uint8Array([1,2,3]),{headers:{'content-type':'image/png','content-length':'3'}});if(path.endsWith('/decision'))return rejected(204);return json({ok:true});},'secret');
  const photo=photoThumbnail(client,session.signal),media=mediaActions(client,session.signal),pair=pairingWriter(client,session.signal);
  assert.equal((await photo('/api/v1/photos/assets/'+id(8)+'/thumbnail')).size,3);
  await assert.rejects(photo('/api/v1/photos/assets/'+id(8)+'/original'));
  await assert.rejects(media.json('POST','/api/v1/imports',{},session.signal));
  await assert.rejects(media.json('POST','/api/v1/imports',{},session.signal,{Authorization:'foreign'}));
  await media.json('POST','/api/v1/imports',{},session.signal,{'Idempotency-Key':'test-key'});
  assert.equal(seen.at(-1)[1].headers['Idempotency-Key'],'test-key');
  await pair.post('/api/v1/pairing/offers/'+id(8)+'/decision',{approve:false,comparisonCode:null},{});
  await assert.rejects(pair.post('/api/v1/auth/logout',{},{}));
  session.abort();await assert.rejects(photo('/api/v1/photos/assets/'+id(8)+'/thumbnail'));
  const tooLarge=new GatewayClient(async()=>new Response(new Uint8Array(4)),'secret');
  const response=await tooLarge.bytes('/api/v1/media/streams/'+ 'a'.repeat(16),3,undefined,10);
  await assert.rejects(response.arrayBuffer());tooLarge.close();client.close();
});

test('401 from a mounted feature purges every private dashboard view, while 403 preserves the session',async()=>{
  let state,authLost=0,featureStatus=403;
  const dash=new Dashboard(s=>state=s,()=>new GatewayClient(async path=>{
    if(path.endsWith('/me'))return json(user);if(path.endsWith('/server'))return json(server);
    if(path.includes('/storage'))return json(storage);if(path.includes('/jobs'))return json({items:[job(8)],nextCursor:null});
    return rejected(featureStatus);
  },'secret'),()=>authLost++);
  await dash.refresh();const context=dash.context;
  await assert.rejects(context.api.get('/api/v1/photos/assets'),e=>e.status===403);
  assert.equal(dash.context,context);assert.equal(authLost,0);
  featureStatus=401;await assert.rejects(context.api.get('/api/v1/photos/assets'),e=>e.status===401);
  assert.equal(dash.context,null);assert.equal(context.signal.aborted,true);assert.equal(state.user,null);assert.equal(state.jobs.kind,'idle');assert.equal(authLost,1);
});
