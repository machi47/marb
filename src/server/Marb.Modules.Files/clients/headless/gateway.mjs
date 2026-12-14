import { randomUUID,createHash } from 'node:crypto';
import { openRegularForTransfer, hashFile, safePath, install } from './local.mjs';
import { portablePath, retryDelay } from './planner.mjs';
import { Readable } from 'node:stream';
import { setTimeout as delay } from 'node:timers/promises';

const UUID=/^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/i;
const SHA=/^[a-f0-9]{64}$/;
const CHUNK=8*1024*1024;
const MAX_JSON=1024*1024;
class HttpError extends Error {constructor(status){super('Gateway HTTP '+status);this.status=status;}}
const retryable=e=>e instanceof HttpError?[408,429,502,503,504].includes(e.status):e instanceof TypeError||e?.name==='TimeoutError';
function entry(v){
  if(!v||typeof v.id!=='string'||!UUID.test(v.id)||typeof v.locator!=='string'||v.locator.length>16384||!v.locator||
     typeof v.directory!=='boolean'||typeof v.name!=='string'||v.name.includes('/')||(!v.directory&&(!Number.isSafeInteger(v.sizeBytes)||v.sizeBytes<0)))throw Error('Invalid gateway file entry');
  portablePath(v.name);
  if(typeof v.etag!=='string'||!v.etag||v.etag.startsWith('W/'))throw Error('Missing strong version');
  return v;
}
function uploadStatus(v,size){
  if(!v||typeof v.id!=='string'||!UUID.test(v.id)||v.sizeBytes!==size||!Number.isSafeInteger(v.receivedBytes)||v.receivedBytes<0||v.receivedBytes>size||
    !Number.isSafeInteger(v.chunkBytes)||v.chunkBytes<1||v.chunkBytes>CHUNK||
    !['starting','receiving','staged','charging','charged','published','catalogued','complete','cancelling','cancelled'].includes(v.state))throw Error('Invalid upload status');
  if(v.state==='complete'){if(v.receivedBytes!==size||!v.file||entry(v.file).sizeBytes!==size)throw Error('Invalid completed upload');}
  return v;
}
export class Gateway {
  #bearer;#origin;#verified=false;#lifetime=new AbortController();
  constructor({origin,bearer,serverId,userId,fetcher=fetch}){
    const u=new URL(origin);
    if(u.protocol!=='https:'||u.username||u.password||u.pathname!=='/'||u.search||u.hash||!UUID.test(serverId)||!UUID.test(userId)||typeof bearer!=='string'||!bearer||/[\r\n]/.test(bearer))throw Error('Verified HTTPS session required');
    this.#origin=u.origin;this.#bearer=bearer;this.serverId=serverId;this.userId=userId;this.fetcher=fetcher;
  }
  close(){this.#verified=false;this.#bearer=null;this.#lifetime.abort();}
  async #request(path,{method='GET',headers={},body,signal,timeout=120000,unverified=false}={}){
    if(!this.#bearer||(!this.#verified&&!unverified))throw Error('Gateway session not verified');
    if(!path.startsWith('/api/v1/')||path.includes('#')||path.includes('\\'))throw Error('Invalid gateway path');
    const u=new URL(path,this.#origin);if(u.origin!==this.#origin||!u.pathname.startsWith('/api/v1/'))throw Error('Invalid gateway origin');
    const active=AbortSignal.any([this.#lifetime.signal,AbortSignal.timeout(timeout),...(signal?[signal]:[])]);
    const response=await this.fetcher(u,{method,headers:{...headers,Authorization:'Bearer '+this.#bearer,'Cache-Control':'no-store'},body,signal:active,redirect:'error',cache:'no-store'});
    if(active.aborted||response.redirected){await response.body?.cancel();throw Error('Gateway request cancelled or redirected');}
    if(!response.ok){await response.body?.cancel();throw new HttpError(response.status);}
    return response;
  }
  async #json(path,options={}){
    const response=await this.#request(path,options);
    if(!response.headers.get('content-type')?.split(';')[0].trim().endsWith('/json')){await response.body?.cancel();throw Error('Expected JSON');}
    const reader=response.body?.getReader();if(!reader)throw Error('Missing response');
    const chunks=[];let bytes=0;
    try{for(;;){const {done,value}=await reader.read();if(done)break;bytes+=value.byteLength;if(bytes>MAX_JSON)throw Error('Gateway JSON limit');chunks.push(Buffer.from(value));}
      return JSON.parse(new TextDecoder('utf-8',{fatal:true}).decode(Buffer.concat(chunks,bytes)));
    }finally{await reader.cancel().catch(()=>{});reader.releaseLock();}
  }
  async verify(signal){
    this.#verified=false;
    const [server,user]=await Promise.all([this.#json('/api/v1/server',{signal,unverified:true}),this.#json('/api/v1/auth/me',{signal,unverified:true})]);
    if(typeof server?.id!=='string'||typeof user?.userId!=='string'||server.id.toLowerCase()!==this.serverId.toLowerCase()||user.userId.toLowerCase()!==this.userId.toLowerCase()||user.disabled!==false)throw Error('Gateway identity mismatch');
    this.#verified=true;
  }
  async snapshot(signal,max=10000){
    const result=[],seen=new Set(),folders=[{path:'',locator:null}];
    for(let i=0;i<folders.length;i++){
      const folder=folders[i],cursors=new Set();let cursor=null;
      do{
        const q=new URLSearchParams({limit:'100'});if(folder.locator)q.set('folder',folder.locator);if(cursor)q.set('cursor',cursor);
        const page=await this.#json('/api/v1/files?'+q,{signal});
        if(!Array.isArray(page?.items)||page.items.length>100)throw Error('Invalid remote listing');
        for(const raw of page.items){
          const item=entry(raw),path=portablePath(folder.path?folder.path+'/'+item.name:item.name);
          if(seen.has(item.id)||result.length>=max)throw Error('Duplicate or oversized remote snapshot');
          seen.add(item.id);result.push({path,kind:item.directory?'directory':'file',id:item.id,locator:item.locator,etag:item.etag,size:item.sizeBytes});
          if(item.directory)folders.push({path,locator:item.locator});
        }
        cursor=page.nextCursor;
        if(cursor!=null){if(typeof cursor!=='string'||!cursor||cursor.length>16384||cursors.has(cursor)||cursors.size>=Math.ceil(max/100)+1)throw Error('Invalid remote cursor');cursors.add(cursor);}
      }while(cursor!=null);
    }
    return {entries:result,complete:true};
  }
  async #mutate(path,body,key,signal){
    return this.#json(path,{method:'POST',headers:{'Content-Type':'application/json','Idempotency-Key':key},body:JSON.stringify(body),signal});
  }
  async mkdir(folder,name,key,signal){portablePath(name);if(name.includes('/'))throw Error('Expected leaf');const e=entry(await this.#mutate('/api/v1/files/folders',{folder,name},key,signal));if(!e.directory||e.name!==name)throw Error('Unexpected folder');return e;}
  async content(remote,signal){
    const q=new URLSearchParams({locator:remote.locator});
    const res=await this.#request('/api/v1/files/content?'+q,{headers:{'If-Match':remote.etag,'Accept-Encoding':'identity'},signal,timeout:3600000});
    const length=res.headers.get('content-length');
    if(res.status!==200||res.headers.get('etag')!==remote.etag||res.headers.get('content-type')?.split(';')[0]!=='application/octet-stream'||
      (length!==null&&Number(length)!==remote.size)||!res.body){await res.body?.cancel();throw Error('Download version or size mismatch');}
    return Readable.fromWeb(res.body);
  }
  async download(remote,root,path,expectedLocalHash,signal){
    const source=await this.content(remote,signal);
    try{return await install(root,path,source,{size:remote.size,sha256:remote.sha256??null,expectedLocalHash,signal});}finally{source.destroy();}
  }
  async remoteHash(remote,signal){
    const stream=await this.content(remote,signal),h=createHash('sha256');let count=0;
    try{for await(const chunk of stream){count+=chunk.length;if(count>remote.size)throw Error('Remote content exceeded expected size');h.update(chunk);}
      if(count!==remote.size)throw Error('Remote content incomplete');return h.digest('hex');
    }finally{stream.destroy();}
  }
  async upload({root,path,folder,folderId=null,name,expectedHash,state,signal,onProgress=()=>{}}){
    if((folder===null)!==(folderId===null)||(folderId!==null&&!UUID.test(folderId)))throw Error('Stable folder identity required');
    if(!SHA.test(expectedHash))throw Error('Upload hash required');
    portablePath(name);if(name.includes('/'))throw Error('Expected leaf');
    const source=await safePath(root,path),before=await hashFile(source,signal);
    if(before.sha256!==expectedHash)throw Error('Local file changed');
    const recordId='transfer:'+JSON.stringify([path,name,folderId,expectedHash]);
    let saved=await state.load(recordId);
    if(!saved){saved={key:randomUUID(),id:null,size:before.size,hash:expectedHash,folderId,name};await state.save(recordId,saved);}
    if(saved.hash!==expectedHash||saved.size!==before.size||saved.folderId!==folderId||saved.name!==name||!UUID.test(saved.key)||(saved.id!==null&&!UUID.test(saved.id)))throw Error('Invalid durable transfer record');
    const start=async()=>uploadStatus(await this.#mutate('/api/v1/files/uploads',{folder,name,sizeBytes:before.size,sha256:expectedHash},saved.key,signal),before.size);
    const status=async()=>uploadStatus(await this.#json('/api/v1/files/uploads/'+saved.id,{signal}),before.size);
    const attempt=async(fn)=>{for(let n=0;;n++){signal?.throwIfAborted();try{return await fn();}catch(e){if(n>=4||!retryable(e))throw e;await delay(retryDelay(n),undefined,{signal});}}};
    let current=await attempt(saved.id?status:start);
    if(saved.id&&current.id!==saved.id)throw Error('Upload identity mismatch');
    saved={...saved,id:current.id};await state.save(recordId,saved);
    const fd=await openRegularForTransfer(source);
    try{
      while(current.state==='receiving'&&current.receivedBytes<before.size){
        signal?.throwIfAborted();
        const offset=current.receivedBytes,bytes=Math.min(current.chunkBytes,before.size-offset);
        const buffer=Buffer.allocUnsafe(bytes);let got=0;
        while(got<bytes){const {bytesRead}=await fd.read(buffer,got,bytes-got,offset+got);if(!bytesRead)throw Error('Local file truncated');got+=bytesRead;}
        let next;
        try{next=await attempt(async()=>{
          const observed=await status();if(observed.id!==saved.id)throw Error('Upload identity mismatch');
          if(observed.receivedBytes===offset+bytes)return observed;
          if(observed.state!=='receiving'||observed.receivedBytes!==offset)throw Error('Concurrent transfer changed offset');
          return uploadStatus(await this.#json('/api/v1/files/uploads/'+saved.id,{method:'PUT',headers:{'Content-Type':'application/octet-stream','Content-Length':String(bytes),'Upload-Offset':String(offset)},body:buffer,signal}),before.size);
        });}finally{buffer.fill(0);}
        if(next.id!==saved.id||next.receivedBytes!==offset+bytes)throw Error('Invalid acknowledged offset');
        current=next;await state.save(recordId,{...saved,offset:current.receivedBytes});onProgress(current.receivedBytes,before.size);
      }
    }finally{await fd.close();}
    if((await hashFile(source,signal)).sha256!==expectedHash)throw Error('Local edit detected; transfer not finalized');
    if(current.state!=='complete'){
      if(current.receivedBytes!==before.size||['cancelled','cancelling'].includes(current.state))throw Error('Upload not finalizable');
      current=await attempt(async()=>uploadStatus(await this.#json('/api/v1/files/uploads/'+saved.id+'/complete',{method:'POST',signal,timeout:3600000}),before.size));
    }
    if(current.id!==saved.id||current.state!=='complete'||current.file.name!==name)throw Error('Upload needs reconciliation');
    const published=entry(await this.#json('/api/v1/files/item?'+new URLSearchParams({locator:current.file.locator}),{signal}));
    if(published.directory||published.id!==current.file.id||published.etag!==current.file.etag||published.name!==name||published.sizeBytes!==before.size)throw Error('Completed upload no longer matches current file; review required');
    await state.save(recordId,{...saved,offset:before.size,complete:true});return published;
  }
}
