import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { verifiedOriginal, maxVerifiedOriginal, safePhotoName, canPreview, setFavorite, albumIntent, createAlbum } from '../../apps/web/src/lib/features/photos/photo-actions.mjs';
const id='10000000-1000-4000-8000-100000000001';
const albumId='10000000-1000-4000-8000-100000000002';
const bytes=new Uint8Array([1,2,3,4,5,6]);
const asset={id,name:'fixture.jpg',mimeType:'image/jpeg',size:bytes.length,sha256:createHash('sha256').update(bytes).digest('hex'),favorite:false,capturedAt:'2026-01-01T00:00:00Z',motionVideoAssetId:null};
const tag='"sha256-'+asset.sha256+'"';
function response(body=bytes,headers={},status=200){return new Response(body,{status,headers:{'content-type':'image/jpeg','content-length':String(asset.size),etag:tag,...headers}});}
test('verified download uses exact authenticated route, bounds and version',async()=>{
  const signal=new AbortController().signal;
  const api={bytes:async(path,size,s,deadline,expected)=>{
    assert.equal(path,'/api/v1/photos/assets/'+id+'/original');assert.equal(size,asset.size);assert.equal(s,signal);assert.equal(deadline,120000);assert.equal(expected,tag);return response();
  }};
  const blob=await verifiedOriginal(api,asset,signal);
  assert.equal(blob.type,'image/jpeg');assert.deepEqual(new Uint8Array(await blob.arrayBuffer()),bytes);
});
test('rejects wrong tag, length, status, MIME, encoding and partial range',async()=>{
  for(const bad of [()=>response(bytes,{etag:'"wrong"'}),()=>response(bytes,{'content-length':'99'}),()=>response(bytes,{},206),()=>response(bytes,{'content-type':'text/html'}),()=>response(bytes,{'content-encoding':'gzip'}),()=>response(bytes,{'content-range':'bytes 0-5/6'})])
    await assert.rejects(verifiedOriginal({bytes:async()=>bad()},asset));
});
test('rejects byte corruption, truncation and overrun',async()=>{
  for(const data of [new Uint8Array([1,2,3,4,5,0]),bytes.slice(0,3),new Uint8Array(7)])
    await assert.rejects(verifiedOriginal({bytes:async()=>response(data)},asset));
});
test('limits input and refuses cancelled transfers before requesting',async()=>{
  const ctrl=new AbortController();ctrl.abort();let called=false;
  const api={bytes:async()=>{called=true;return response();}};
  await assert.rejects(verifiedOriginal(api,{...asset,size:maxVerifiedOriginal+1}));
  await assert.rejects(verifiedOriginal(api,asset,ctrl.signal));assert.equal(called,false);
});
test('cancellation while streaming does not expose bytes',async()=>{
  const ctrl=new AbortController();
  const stream=new ReadableStream({start(c){c.enqueue(bytes);ctrl.abort();c.close();}});
  await assert.rejects(verifiedOriginal({bytes:async()=>response(stream)},asset,ctrl.signal));
});
test('shared download sends explicit owner only and safe filename',async()=>{
  const blob=await verifiedOriginal({bytes:async path=>{assert.equal(path,'/api/v1/photos/assets/'+id+'/original?ownerUserId='+albumId);return response();}},asset,undefined,albumId);
  assert.equal(blob.size,bytes.length);assert.equal(safePhotoName('../a\\b.jpg'),'.._a_b.jpg');
  assert.equal(safePhotoName('...'),'marb-original');assert.equal(canPreview('image/svg+xml'),false);
});
test('favorite mutation requires exact receipt',async()=>{
  const api={mutate:async(method,path,body)=>{assert.equal(method,'PUT');assert.equal(path,'/api/v1/photos/assets/'+id+'/favorite');assert.deepEqual(body,{favorite:true});return {...asset,favorite:true};}};
  assert.equal((await setFavorite(api,asset,true)).favorite,true);
  await assert.rejects(setFavorite({mutate:async()=>asset},asset,true));
});
test('album replay keeps exact intent and rejects different receipts',async()=>{
  const intent=albumIntent(albumId,'  Trip  ',[id]);let calls=0;
  const api={mutate:async(method,path,body)=>{calls++;assert.equal(method,'PUT');assert.equal(path,'/api/v1/photos/albums/'+albumId);assert.deepEqual(body,{name:'Trip',assetIds:[id]});return intent;}};
  assert.deepEqual(await createAlbum(api,intent),intent);assert.deepEqual(await createAlbum(api,intent),intent);assert.equal(calls,2);
  assert.throws(()=>albumIntent(albumId,'Trip',[id,id]));
  await assert.rejects(createAlbum({mutate:async()=>({...intent,assetIds:[]})},intent));
});
