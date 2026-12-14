const test = require('node:test');
const assert = require('node:assert/strict');
const {decodeNetwork, decodeOffer, decodeView, probe, ConnectionMonitor, PairingAdmin, qrPayload, decodePath, inspectConnection} = require('./out/connection.js');
const serverId = '11111111-1111-4111-8111-111111111111';
const other = '22222222-2222-4222-8222-222222222222';
const pairingId = '33333333-3333-4333-8333-333333333333';
const identity = {serverId, origin:'https://marb.example:8443/', fingerprint:'a'.repeat(64)};
const raw = {...identity, pairingId, expiresAt:new Date(Date.now()+120000).toISOString(), secret:'b'.repeat(64)};
test('strict network and pairing parsing', () => {
  assert.equal(decodeNetwork(identity).origin, 'https://marb.example:8443');
  for (const origin of ['http://marb.example', 'https://u:p@marb.example','https://marb.example/path','https://marb.example/?q=x','https://marb.example/#x']) assert.throws(()=>decodeNetwork({...identity, origin}));
  assert.throws(()=>decodeNetwork({...identity,fingerprint:'bad'}));
  assert.throws(()=>decodeOffer(raw,other));
  assert.throws(()=>decodeOffer({...raw,expiresAt:'2000-01-01T00:00:00Z'},serverId));
  assert.equal(JSON.parse(qrPayload(decodeOffer(raw,serverId))).secret,raw.secret);
  assert.throws(()=>decodeView({pairingId,state:'claimed',deviceName:'phone',comparisonCode:'123',expiresAt:raw.expiresAt},pairingId));
});
test('offline, revoked, wrong server and reachable states', async () => {
  assert.equal(await probe({get:async()=>identity},serverId),'online');
  assert.equal(await probe({get:async()=>identity},other),'identityMismatch');
  assert.equal(await probe({get:async()=>{throw {status:401}}},serverId),'unauthorized');
  assert.equal(await probe({get:async()=>{throw new TypeError('network')}},serverId),'offline');
  assert.equal(await probe({get:async()=>{throw {status:503}}},serverId),'unavailable');
});
test('stale response cannot replace selected server state', async () => {
  let finish;
  const states=[];
  const monitor=new ConnectionMonitor(x=>states.push(x));
  const session=new AbortController();
  monitor.select({get:()=>new Promise(resolve=>{finish=resolve})},serverId,session.signal);
  monitor.select({get:async()=>({...identity,serverId:other})},other,session.signal);
  await new Promise(resolve=>setImmediate(resolve));
  finish(identity);
  await new Promise(resolve=>setImmediate(resolve));
  monitor.stop();
  assert.deepEqual(states,['checking','checking','online']);
});
test('pairing admin only uses fixed routes and explicit code', async () => {
  const requests=[];
  const admin=new PairingAdmin({get:async()=>({pairingId,state:'claimed',deviceName:'phone',comparisonCode:'123456',expiresAt:raw.expiresAt}),post:async(...a)=>{requests.push(a);return raw}},serverId);
  await assert.rejects(()=>admin.create('invalid key'));
  const offer=await admin.create('test-idempotency');
  assert.equal(offer.pairingId,pairingId);
  assert.equal((await admin.inspect(pairingId)).comparisonCode,'123456');
  await assert.rejects(()=>admin.decide(pairingId,true,'123'));
  await admin.decide(pairingId,true,'123456');
  assert.equal(requests.length,2);
  assert.equal(requests[0][0],'/api/v1/pairing/offers');
  assert.equal(requests[1][0],'/api/v1/pairing/offers/'+pairingId+'/decision');
});

test('path diagnostics validate schema and measure only authenticated response time', async () => {
  const observedAt='2026-12-13T10:00:00.1234567+00:00';
  assert.deepEqual(decodePath({path:'derp_relay',state:'running',observedAt,privateName:'not rendered'}),
    {path:'derp_relay',observedAt});
  for (const raw of [{path:'lan',observedAt},{path:'direct',observedAt:'nope'},
    {path:'direct',observedAt:'2026-12-13T10:00:00'}]) assert.throws(()=>decodePath(raw));
  const calls=[];
  const ticks=[100,137];
  const result=await inspectConnection({get:async path=>{
    calls.push(path);return path.endsWith('/path')?{path:'peer_relay',observedAt}:identity;
  }},serverId,undefined,()=>ticks.shift());
  assert.deepEqual(result,{state:'online',responseMs:37,path:{path:'peer_relay',observedAt}});
  assert.deepEqual(calls,['/api/v1/network','/api/v1/network/path']);
});
test('path diagnostics stop on identity mismatch, distinguish optional failure and revocation', async()=>{
  let calls=0;
  const alien=await inspectConnection({get:async()=>{calls++;return identity}},other);
  assert.equal(alien.state,'identityMismatch'); assert.equal(alien.path,null); assert.equal(calls,1);
  const reader=status=>({get:async path=>{if(path.endsWith('/path'))throw {status};return identity}});
  const missing=await inspectConnection(reader(503),serverId);
  assert.equal(missing.state,'online');assert.equal(missing.path,null);
  const revoked=await inspectConnection(reader(401),serverId);
  assert.deepEqual(revoked,{state:'unauthorized',responseMs:null,path:null});
  const stop=new AbortController();
  const aborted=await inspectConnection({get:async path=>{
    if(path.endsWith('/path')){stop.abort();return {path:'direct',observedAt:'2026-12-13T10:00:00Z'};}
    return identity;
  }},serverId,stop.signal);
  assert.deepEqual(aborted,{state:'offline',responseMs:null,path:null});
});
