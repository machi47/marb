// Real peer TypeScript decoders and shell adapters, compiled together from the
// current checkout. Synthetic requests only; no provider credentials or data.
import { test, after } from 'node:test';
import assert from 'node:assert/strict';
import { existsSync, mkdtempSync, mkdirSync, cpSync, writeFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { execFileSync } from 'node:child_process';
import { createRequire } from 'node:module';

const source=resolve(fileURLToPath(new URL('../../',import.meta.url)),'apps/web/src/lib');
const peer={
  files:'features/files/client.ts',
  management:'features/files/management.ts',
  media:'features/media/media.ts',
  networking:'features/connection/connection.ts',
  photos:'features/photos/photo-actions.mjs',
  photoClient:'features/photos/photo-client.mjs'
};
const present=Object.fromEntries(Object.entries(peer).map(([k,p])=>[k,existsSync(join(source,p))]));
test('required integrated web peer source is present',()=>{
  if(process.env.MARB_REQUIRE_ASSEMBLED==='1')assert.deepEqual(Object.entries(present).filter(([,v])=>!v),[]);
});
const temp=mkdtempSync(join(tmpdir(),'marb-peer-contracts-')),out=join(temp,'compiled');
after(()=>rmSync(temp,{recursive:true,force:true}));
const files=['api/types.ts','api/transport.ts','api/file-operations.ts','api/feature-transport.ts','shell/pairing-flow.ts',
  ...Object.entries(peer).filter(([k,p])=>present[k]&&p.endsWith('.ts')).map(([,p])=>p)].map(p=>join(source,p));
const config=join(temp,'tsconfig.json');
writeFileSync(config,JSON.stringify({compilerOptions:{strict:true,target:'ES2022',module:'CommonJS',lib:['ES2022','DOM'],
  baseUrl:source,paths:{'$lib/*':['*']},rootDir:source,outDir:out},files}));
execFileSync('tsc',['-p',config],{stdio:'inherit'});
// The peer alias is resolved by Vite in product builds. Resolve the very same
// emitted local module in this portable, dependency-free Node test harness.
const alias=join(out,'node_modules','$lib');
mkdirSync(alias,{recursive:true});cpSync(join(out,'api'),join(alias,'api'),{recursive:true});
const require=createRequire(import.meta.url);
const {GatewayClient}=require(join(out,'api/transport.js'));
const {filesActions}=require(join(out,'api/file-operations.js'));
const {mediaActions,pairingWriter,photoThumbnail}=require(join(out,'api/feature-transport.js'));
const id=n=>'00000000-0000-4000-8000-'+String(n).padStart(12,'0');
const session=()=>new AbortController();
const synthetic=(handler)=>new GatewayClient(async(path,init)=>{
  assert.equal(init.credentials,'omit');assert.equal(init.redirect,'error');assert.equal(init.headers.Authorization,'Bearer synthetic');
  return handler(path,init);
},'synthetic');
const skipped='peer source absent from standalone checkout';
test('lane05 actual decoder validates shell Drive mutation receipt',{skip:!present.files&&skipped},async()=>{
  const {decodeEntry}=require(join(out,'features/files/client.js'));
  const s=session(),entry={id:id(3),locator:'opaque-token',name:'New folder',directory:true,sizeBytes:null,etag:null,modifiedAt:null};
  const api=synthetic((path,init)=>{
    assert.equal(path,'/api/v1/files/folders');assert.equal(init.method,'POST');
    assert.deepEqual(JSON.parse(init.body),{folder:null,name:entry.name});assert.ok(init.headers['Idempotency-Key']);
    return Response.json(entry);
  });
  try{
    const ops=filesActions(api,s.signal,decodeEntry,undefined,()=>{},()=>id(4));
    assert.equal((await ops.mkdir(null,entry.name,s.signal)).id,entry.id);
  }finally{s.abort();api.close();}
});
test('lane05 management uses actual shell JSON and exact no-content semantics',{skip:!(present.files&&present.management)&&skipped},async()=>{
  const {decodeEntry}=require(join(out,'features/files/client.js'));
  const {DriveManagement}=require(join(out,'features/files/management.js'));
  const s=session();let revoked=false;
  const raw={id:id(8),ownerScope:{kind:'PrivateUser',scopeId:id(1)},resourceId:id(5),granteeId:id(2),operation:'files.read',expiresAt:'2026-12-14T00:00:00Z',revokedAt:null};
  const api=synthetic((path,init)=>{
    if(init.method==='GET'){assert.equal(path,'/api/v1/shares');return Response.json([raw]);}
    assert.equal(init.method,'DELETE');assert.equal(path,'/api/v1/shares/'+raw.id);revoked=true;return new Response(null,{status:204});
  });
  try{
    const m=new DriveManagement(api,s.signal,id(1),decodeEntry);
    const grants=await m.grants();assert.equal(grants.length,1);await m.revoke(grants[0]);assert.equal(revoked,true);
  }finally{s.abort();api.close();}
});
test('lane06 actual playback decoder and bounded media reader accept shell transport',{skip:!present.media&&skipped},async()=>{
  const {decodePlayback,boundedBlob,itemPath}=require(join(out,'features/media/media.js'));
  const s=session(),ref='a'.repeat(24),stream='/api/v1/media/streams/'+'b'.repeat(24),item=itemPath(ref);
  const api=synthetic((path,init)=>{
    if(init.method==='POST'){assert.equal(path,item+'/playback');return Response.json({mode:'direct',url:stream,progressUrl:item+'/progress',tracks:[],startTicks:0,durationTicks:10000000});}
    assert.equal(init.method,'GET');assert.ok([stream,item+'/download'].includes(path));
    return new Response(new Uint8Array([1,2,3]),{headers:{'Content-Type':'video/mp4','Content-Length':'3'}});
  });
  try{
    const ops=mediaActions(api,s.signal);
    const plan=decodePlayback(await ops.json('POST',item+'/playback',{startTicks:0,hls:false},s.signal),ref);
    assert.equal(plan.mode,'direct');assert.equal(ops.supportsOriginalDownloads,true);
    for(const path of [plan.url,item+'/download']){
      const blob=await boundedBlob(await ops.fetch(path,s.signal),16,s.signal);assert.equal(blob.size,3);
    }
  }finally{s.abort();api.close();}
});
test('lane09 actual PairingAdmin and network inspection use the verified session',{skip:!present.networking&&skipped},async()=>{
  const {PairingAdmin,inspectConnection}=require(join(out,'features/connection/connection.js'));
  const s=session(),server=id(1),pairing=id(2),fingerprint='a'.repeat(64),secret='b'.repeat(64);
  const identity={serverId:server,origin:'https://paired.example.test',fingerprint};
  const expiresAt=new Date(Date.now()+180000).toISOString();
  const api=synthetic((path,init)=>{
    if(path==='/api/v1/network')return Response.json(identity);
    if(path==='/api/v1/network/path')return Response.json({path:'derp_relay',observedAt:new Date().toISOString()});
    assert.equal(path,'/api/v1/pairing/offers');assert.equal(init.method,'POST');assert.equal(init.headers['Idempotency-Key'],id(3));
    return Response.json({...identity,pairingId:pairing,secret,expiresAt});
  });
  try{
    const admin=new PairingAdmin(pairingWriter(api,s.signal),server);
    const offer=await admin.create(id(3),s.signal);assert.equal(offer.pairingId,pairing);
    const connection=await inspectConnection(api,server,s.signal);assert.equal(connection.state,'online');assert.equal(connection.path.path,'derp_relay');
  }finally{s.abort();api.close();}
});

test('lane04 actual photo verification consumes shell ETag-bound original and thumbnail transports',{skip:!(present.photos&&present.photoClient)&&skipped},async()=>{
  const {verifiedOriginal,setFavorite}=await import(pathToFileURL(join(source,peer.photos)).href);
  const {loadThumbnail}=await import(pathToFileURL(join(source,peer.photoClient)).href);
  const s=session(),payload=new Uint8Array([1,2,3,4]);
  const hash=Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256',payload)),n=>n.toString(16).padStart(2,'0')).join('');
  const asset={id:id(6),name:'synthetic.jpg',mimeType:'image/jpeg',size:payload.length,sha256:hash,
    favorite:false,capturedAt:'2026-12-13T12:00:00Z',motionVideoAssetId:null};
  const base='/api/v1/photos/assets/'+asset.id,tag='"sha256-'+hash+'"';
  let changed=false;
  const api=synthetic((path,init)=>{
    if(init.method==='PUT'){assert.equal(path,base+'/favorite');assert.deepEqual(JSON.parse(init.body),{favorite:true});return Response.json({...asset,favorite:true});}
    if(path===base+'/thumbnail')return new Response(payload,{headers:{'Content-Type':'image/jpeg','Content-Length':'4'}});
    assert.equal(path,base+'/original');assert.equal(init.headers['If-Match'],tag);
    return new Response(changed?new Uint8Array([4,3,2,1]):payload,{headers:{'Content-Type':'image/jpeg','Content-Length':'4',etag:tag}});
  });
  try{
    const original=await verifiedOriginal(api,asset,s.signal);
    assert.deepEqual(new Uint8Array(await original.arrayBuffer()),payload);
    const thumb=await loadThumbnail(photoThumbnail(api,s.signal),asset.id,s.signal);assert.equal(thumb.size,4);
    assert.equal((await setFavorite(api,asset,true,s.signal)).favorite,true);
    changed=true;await assert.rejects(verifiedOriginal(api,asset,s.signal),/checksum/i);
  }finally{s.abort();api.close();}
});
