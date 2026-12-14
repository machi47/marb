export function photoId(value) {
  if(typeof value!=='string'||!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value)) throw Error('Invalid photo identifier.');
  return value.toLowerCase();
}

function object(value) {if(!value||typeof value!=='object'||Array.isArray(value))throw Error('Invalid photo response.');return value;}

function nonempty(value,max){if(typeof value!=='string'||!value.trim()||value.length>max)throw Error('Invalid photo response.');return value;}

export function decodePhoto(raw){
  const v=object(raw),id=photoId(v.id),name=nonempty(v.name,255),mimeType=nonempty(v.mimeType,128);
  if(!/^(image|video)\/[a-z0-9.+-]+$/i.test(mimeType)||mimeType.toLowerCase()==='image/svg+xml'||!Number.isSafeInteger(v.size)||v.size<=0||
    typeof v.sha256!=='string'||!/^[0-9a-f]{64}$/.test(v.sha256)||typeof v.favorite!=='boolean'||
    typeof v.capturedAt!=='string'||!/(Z|[+-]\d\d:\d\d)$/i.test(v.capturedAt)||!Number.isFinite(Date.parse(v.capturedAt)))throw Error('Invalid photo response.');
  const motionVideoAssetId=v.motionVideoAssetId==null?null:photoId(v.motionVideoAssetId);
  if(motionVideoAssetId!==null&&(!mimeType.toLowerCase().startsWith('image/')||motionVideoAssetId===id))throw Error('Invalid motion association.');
  return {id,name,mimeType,size:v.size,sha256:v.sha256,favorite:v.favorite,capturedAt:v.capturedAt,motionVideoAssetId};
}

export function decodePhotoPage(raw){
  const v=object(raw);
  if(!Array.isArray(v.items)||v.items.length>100)throw Error('Invalid photo page.');
  const items=v.items.map(decodePhoto);
  if(new Set(items.map(x=>x.id)).size!==items.length)throw Error('Duplicate photo identifier.');
  return {items,nextCursor:v.nextCursor===null?null:nonempty(v.nextCursor,128)};
}

export function decodeAlbums(raw){
  if(!Array.isArray(raw)||raw.length>1000)throw Error('Invalid photo albums.');
  const albums=raw.map(item=>{
    const v=object(item);
    if(!Array.isArray(v.assetIds)||v.assetIds.length>1000)throw Error('Invalid album.');
    const assetIds=v.assetIds.map(photoId);
    if(new Set(assetIds).size!==assetIds.length)throw Error('Duplicate album asset.');
    return {id:photoId(v.id),name:nonempty(v.name,200),assetIds};
  });
  if(new Set(albums.map(a=>a.id)).size!==albums.length)throw Error('Duplicate album.');
  return albums;
}

export function assetsPath({cursor=null,query='',favorite=false,albumId=null}={}){
  const params=[['limit','50']];
  if(cursor!==null)params.push(['cursor',nonempty(cursor,128)]);
  if(query.trim())params.push(['query',nonempty(query.trim(),200)]);
  if(favorite)params.push(['favorite','true']);
  if(albumId!==null)params.push(['albumId',photoId(albumId)]);
  return '/api/v1/photos/assets?'+params.map(([k,v])=>encodeURIComponent(k)+'='+encodeURIComponent(v)).join('&');
}

export function assetPath(id,variant=null,ownerUserId=null){
  if(variant!==null&&!['thumbnail','playback','original'].includes(variant))throw Error('Invalid photo variant.');
  const base='/api/v1/photos/assets/'+photoId(id)+(variant===null?'':'/'+variant);
  return ownerUserId===null?base:base+'?ownerUserId='+photoId(ownerUserId);
}

export async function loadPhotos(api,filters,signal){
  if(signal?.aborted)throw Error('Photo request cancelled.');
  const raw=await api.get(assetsPath(filters),signal);
  if(signal?.aborted)throw Error('Photo request cancelled.');
  return decodePhotoPage(raw);
}

export async function loadAlbums(api,signal){
  if(signal?.aborted)throw Error('Photo request cancelled.');
  const raw=await api.get('/api/v1/photos/albums',signal);
  if(signal?.aborted)throw Error('Photo request cancelled.');
  return decodeAlbums(raw);
}

export async function loadThumbnail(loader,id,signal,ownerUserId=null){
  if(signal?.aborted)throw Error('Photo request cancelled.');
  const blob=await loader(assetPath(id,'thumbnail',ownerUserId),signal);
  if(signal?.aborted)throw Error('Photo request cancelled.');
  if(!(blob instanceof Blob)||blob.size<=0||blob.size>2*1024*1024||!/^image\/(jpeg|png|webp|avif|gif)$/i.test(blob.type))throw Error('Invalid photo thumbnail.');
  return blob;
}
