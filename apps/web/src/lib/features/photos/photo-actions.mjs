import { assetPath, decodeAlbums, decodePhoto, photoId } from './photo-client.mjs';

// WebCrypto buffers the full input. Native clients are required for larger files.
export const maxVerifiedOriginal = 64 * 1024 * 1024;
const previewTypes = new Set(['image/jpeg','image/png','image/webp','image/avif','image/gif','video/mp4','video/webm']);
export function canPreview(mime) { return previewTypes.has(mime.toLowerCase()); }
export function safePhotoName(name) {
  if (typeof name !== 'string') return 'marb-original';
  const cleaned = name.replace(/[\x00-\x1f\x7f<>:"/\\|?*]/g,'_').trim().replace(/[. ]+$/g,'').slice(0,180);
  return !cleaned || /^\.+$/.test(cleaned) ? 'marb-original' : cleaned;
}
function active(signal) { signal?.throwIfAborted(); }
export async function verifiedOriginal(api,raw,signal,ownerUserId=null) {
  const asset=decodePhoto(raw);
  if(asset.size>maxVerifiedOriginal)throw Error('Original exceeds the browser verification limit.');
  active(signal);
  const tag='"sha256-'+asset.sha256+'"';
  const response=await api.bytes(assetPath(asset.id,'original',ownerUserId),asset.size,signal,120000,tag);
  let reader;
  try {
    active(signal);
    const mime=response.headers.get('content-type')?.split(';')[0]?.trim().toLowerCase();
    const length=response.headers.get('content-length');
    if(response.status!==200||!response.body||response.redirected||response.headers.get('etag')!==tag||
       length!==String(asset.size)||response.headers.has('content-range')||
       (response.headers.get('content-encoding')??'identity')!=='identity'||
       (mime!==asset.mimeType.toLowerCase()&&mime!=='application/octet-stream'))
      throw Error('Original response differs from the selected asset.');
    const bytes=new Uint8Array(asset.size);
    reader=response.body.getReader();
    let offset=0;
    for(;;){
      const {done,value}=await reader.read();active(signal);
      if(done)break;
      if(!(value instanceof Uint8Array)||value.byteLength>bytes.length-offset)throw Error('Original exceeds its verified length.');
      bytes.set(value,offset);offset+=value.byteLength;
    }
    if(offset!==asset.size)throw Error('Incomplete original.');
    const digest=await globalThis.crypto.subtle.digest('SHA-256',bytes);
    active(signal);
    if(Array.from(new Uint8Array(digest),x=>x.toString(16).padStart(2,'0')).join('')!==asset.sha256)
      throw Error('Original checksum verification failed.');
    return new Blob([bytes],{type:canPreview(asset.mimeType)?asset.mimeType:'application/octet-stream'});
  } finally {
    if(reader){try{await reader.cancel();}catch{}reader.releaseLock();}
    else {try{await response.body?.cancel();}catch{}}
  }
}
export async function setFavorite(api,raw,favorite,signal){
  const asset=decodePhoto(raw);
  if(typeof favorite!=='boolean')throw Error('Invalid favorite value.');
  active(signal);
  const confirmed=decodePhoto(await api.mutate('PUT',assetPath(asset.id)+'/favorite',{favorite},signal));
  active(signal);
  if(confirmed.id!==asset.id||confirmed.sha256!==asset.sha256||confirmed.size!==asset.size||confirmed.favorite!==favorite)
    throw Error('Favorite receipt differs from the selected asset.');
  return confirmed;
}
export function albumIntent(id,name,assetIds){
  id=photoId(id);
  if(typeof name!=='string'||!name.trim()||name.trim().length>200||/[\x00-\x1f\x7f]/.test(name)||
     !Array.isArray(assetIds)||assetIds.length>1000)throw Error('Invalid album.');
  const ids=assetIds.map(photoId);
  if(new Set(ids).size!==ids.length)throw Error('Duplicate album asset.');
  return {id,name:name.trim(),assetIds:ids};
}
export async function createAlbum(api,intent,signal){
  const expected=albumIntent(intent.id,intent.name,intent.assetIds);
  active(signal);
  const raw=await api.mutate('PUT','/api/v1/photos/albums/'+expected.id,
    {name:expected.name,assetIds:expected.assetIds},signal);
  active(signal);
  const [actual]=decodeAlbums([raw]);
  if(actual.id!==expected.id||actual.name!==expected.name||actual.assetIds.length!==expected.assetIds.length||
     !actual.assetIds.every((id,index)=>id===expected.assetIds[index]))throw Error('Album receipt differs from the saved intent.');
  return actual;
}
