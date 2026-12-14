import assert from 'node:assert/strict';
import {photoId,decodePhoto,decodePhotoPage,decodeAlbums,assetsPath,assetPath,loadPhotos,loadThumbnail} from '../../apps/web/src/lib/features/photos/photo-client.mjs';
async function qualify(assert) {
  const id='12345678-1234-1234-1234-123456789abc',other='12345678-1234-1234-1234-123456789abd';
  const row={id,name:'camera.jpg',mimeType:'image/jpeg',size:8,sha256:'a'.repeat(64),favorite:false,capturedAt:'2026-12-12T01:02:03Z'};
  const page={items:[row],nextCursor:null};
  assert(decodePhotoPage(page).items[0].name==='camera.jpg','photo response');
  assert(decodePhoto({...row,motionVideoAssetId:other}).motionVideoAssetId===other,'paired motion receipt');
  assert(decodePhoto(row).motionVideoAssetId===null,'unpaired compatibility');
  assert(decodePhotoPage({items:[],nextCursor:null}).items.length===0,'empty response');
  assert(decodeAlbums([{id:other,name:'Camera',assetIds:[id]}])[0].assetIds[0]===id,'album membership');
  const path=assetsPath({query:'a&b + c',cursor:'x+y/=',albumId:id,favorite:true});
  assert(path.includes('query=a%26b%20%2B%20c')&&path.includes('cursor=x%2By%2F%3D')&&path.includes('favorite=true'),'query encoding');
  assert(assetPath(id,'original',other).endsWith('?ownerUserId='+other),'explicit owner scope');
  for(const [bad,description] of [
    [()=>photoId('../admin'),'path traversal'],[()=>assetPath(id,'../original'),'variant traversal'],
    [()=>decodePhotoPage({items:[row,row],nextCursor:null}),'duplicate rows'],
    [()=>decodePhoto({...row,size:-1}),'negative size'],[()=>decodePhoto({...row,sha256:'bad'}),'invalid hash'],
    [()=>decodePhoto({...row,mimeType:'image/svg+xml'}),'active SVG'],
    [()=>decodePhoto({...row,motionVideoAssetId:id}),'self motion association'],
    [()=>decodePhoto({...row,mimeType:'video/mp4',motionVideoAssetId:other}),'video cannot be still'],
    [()=>decodePhoto({...row,capturedAt:'2026-12-12T01:02:03'}),'missing timezone'],
    [()=>decodeAlbums([{id:other,name:'A',assetIds:[id,id]}]),'duplicate album membership']
  ]){let failed=false;try{bad();}catch{failed=true;}assert(failed,description);}
  let requested='';
  const api={get:async(path)=>{requested=path;return page;}};
  assert((await loadPhotos(api,{})).items.length===1&&requested.startsWith('/api/v1/photos/assets?'),'reader seam');
  let stopped=false;try{await loadPhotos(api,{},{aborted:true});}catch{stopped=true;}assert(stopped,'pre-request cancellation');
  const mid={aborted:false};stopped=false;
  try{await loadPhotos({get:async()=>{mid.aborted=true;return page;}},{},mid);}catch{stopped=true;}assert(stopped,'post-response cancellation');
}
let passed=0; await qualify((value,message)=>{assert.ok(value,message);passed++;});
const id='12345678-1234-1234-1234-123456789abc';
assert.equal((await loadThumbnail(async()=>new Blob([new Uint8Array([1,2,3])],{type:'image/jpeg'}),id)).size,3);
await assert.rejects(()=>loadThumbnail(async()=>new Blob(['<svg/>'],{type:'image/svg+xml'}),id));
console.log((passed+2)+' photo client assertions passed');
