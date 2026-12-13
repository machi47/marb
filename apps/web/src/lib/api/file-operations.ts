import { GatewayClient, GatewayError } from './transport';
import { record } from './types';

// The actual FileEntry decoder is supplied by lane 05; no second wire schema.
export interface FileEntry {
  id:string;locator:string;name:string;directory:boolean;sizeBytes:number|null;
  etag:string|null;modifiedAt:string|null;
}
export type EntryDecoder=(value:unknown)=>FileEntry;
export interface FileOperations {
  mkdir(folder:string|null,name:string,signal:AbortSignal):Promise<FileEntry>;
  rename(entry:FileEntry,folder:string|null,name:string,signal:AbortSignal):Promise<FileEntry>;
  upload(folder:string|null,file:File,onProgress:(bytes:number,total:number)=>void,signal:AbortSignal):Promise<FileEntry>;
  download(entry:FileEntry,signal:AbortSignal):Promise<void>;
}
export const MAX_BROWSER_FILE=128*1024*1024;
const CHUNK=4*1024*1024;
const uuid=/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const phases=['starting','receiving','staged','charging','charged','published','catalogued','complete','cancelling','cancelled'];
const finalizable=['receiving','staged','charging','charged','published','catalogued'];
interface Upload {id:string;sizeBytes:number;receivedBytes:number;chunkBytes:number;state:string;file:FileEntry|null}
function locator(value:string|null):string|null{
  if(value===null)return null;
  if(!value||value.length>16384||/[\x00-\x20\x7f]/.test(value))throw Error('Invalid file locator');
  return value;
}
function nameOf(value:string):string{
  if(!value||value.length>255||value==='.'||value==='..'||/[\\/\x00-\x1f\x7f]/.test(value))throw Error('Invalid file name');
  return value;
}
function tag(value:string|null):string{
  if(!value||!/^"[!#-~]{1,510}"$/.test(value))throw Error('Refresh the file listing to get its strong version identifier');
  return value;
}
function number(value:unknown):number{
  if(typeof value!=='number'||!Number.isSafeInteger(value)||value<0)throw Error('Invalid upload status');
  return value;
}
function status(raw:unknown,size:number,name:string,decode:EntryDecoder,expectedId?:string):Upload{
  const v=record(raw),id=v.id,state=v.state,receivedBytes=number(v.receivedBytes),chunkBytes=number(v.chunkBytes);
  if(typeof id!=='string'||!uuid.test(id)||(expectedId!==undefined&&id!==expectedId)||
    typeof state!=='string'||!phases.includes(state)||number(v.sizeBytes)!==size||
    receivedBytes>size||chunkBytes<1||chunkBytes>8*1024*1024)throw Error('Invalid upload status');
  const file=v.file==null?null:decode(v.file);
  if(state==='complete'&&(receivedBytes!==size||!file||file.directory||file.name!==name||file.sizeBytes!==size))throw Error('Invalid verified file receipt');
  return {id,sizeBytes:size,receivedBytes,chunkBytes,state,file};
}
const transient=(e:unknown)=>e instanceof GatewayError&&[0,408,409,429,500,502,503,504].includes(e.status);
const defaultDigest=async(file:File):Promise<string>=>{
  // WebCrypto is asynchronous but requires a whole input buffer. The
  // explicit cap prevents claiming arbitrary-size browser uploads.
  const digest=await crypto.subtle.digest('SHA-256',await file.arrayBuffer());
  return Array.from(new Uint8Array(digest),b=>b.toString(16).padStart(2,'0')).join('');
};
function exportBlob(blob:Blob,name:string):void{
  const href=URL.createObjectURL(blob),a=document.createElement('a');
  a.href=href;a.download=name;a.rel='noopener';document.body.appendChild(a);
  try{a.click();}finally{a.remove();setTimeout(()=>URL.revokeObjectURL(href),1000);}
}
export function filesActions(api:GatewayClient,session:AbortSignal,decode:EntryDecoder,
    digest:(file:File)=>Promise<string>=defaultDigest,save:(blob:Blob,name:string)=>void=exportBlob,
    makeKey:()=>string=()=>crypto.randomUUID()):FileOperations{
  const pending=new Map<string,string>();
  session.addEventListener('abort',()=>pending.clear(),{once:true});
  const active=(signal:AbortSignal)=>AbortSignal.any([session,signal]);
  return {
    async mkdir(folder,name,signal){
      const s=active(signal),valid=nameOf(name);s.throwIfAborted();
      const entry=decode(await api.mutate('POST','/api/v1/files/folders',{folder:locator(folder),name:valid},s,makeKey()));
      s.throwIfAborted();if(!entry.directory||entry.name!==valid)throw Error('Invalid folder receipt');return entry;
    },
    async rename(entry,folder,name,signal){
      if(entry.directory)throw Error('Folder rename is unavailable');
      const s=active(signal),valid=nameOf(name);s.throwIfAborted();
      const result=decode(await api.mutate('POST','/api/v1/files/move',{locator:locator(entry.locator),folder:locator(folder),name:valid,etag:tag(entry.etag)},s,makeKey()));
      s.throwIfAborted();if(result.directory||result.name!==valid||result.sizeBytes!==entry.sizeBytes)throw Error('Invalid rename receipt');return result;
    },
    async upload(folder,file,progress,signal){
      const s=active(signal),name=nameOf(file.name),parent=locator(folder),size=file.size;
      s.throwIfAborted();if(!Number.isSafeInteger(size)||size<0||size>MAX_BROWSER_FILE)throw Error('Browser upload limit is 128 MiB; use a supported native/headless client for larger files.');
      const sha256=await digest(file);s.throwIfAborted();
      if(!/^[a-f0-9]{64}$/.test(sha256))throw Error('Invalid file digest');
      const fingerprint=JSON.stringify([parent,name,size,sha256]);
      let key=pending.get(fingerprint);
      if(key===undefined){
        if(pending.size>=16)throw Error('Too many pending uploads in this session. Resume an existing upload or sign in again.');
        key=makeKey();pending.set(fingerprint,key);
      }
      let current=status(await api.mutate('POST','/api/v1/files/uploads',{folder:parent,name,sizeBytes:size,sha256},s,key),size,name,decode);
      const path='/api/v1/files/uploads/'+current.id,id=current.id;
      const read=async()=>status(await api.get(path,s),size,name,decode,id);
      const confirm=()=>{s.throwIfAborted();progress(current.receivedBytes,size);};
      confirm();
      while(current.receivedBytes<size){
        s.throwIfAborted();
        if(current.state!=='receiving')throw Error('Upload is not accepting bytes; check the gateway.');
        const start=current.receivedBytes,end=Math.min(size,start+Math.min(CHUNK,current.chunkBytes)),body=file.slice(start,end);
        let advanced=false;
        for(let attempt=0;attempt<2;attempt++){
          s.throwIfAborted();
          try{current=status(await api.uploadChunk(path,start,body,s),size,name,decode,id);}
          catch(e){if(s.aborted||!transient(e))throw e;current=await read();}
          if(current.receivedBytes===end){advanced=true;break;}
          if(current.receivedBytes!==start||current.state!=='receiving')throw Error('Upload offset conflict; reselect the file to resume.');
          // Retry only after an authoritative status read/receipt proves the
          // exact previous offset. No blind replay on uncertain failures.
        }
        if(!advanced)throw Error('Upload paused. Reselect this file to resume.');
        confirm();
      }
      if(current.state!=='complete'){
        if(!finalizable.includes(current.state))throw Error('Upload cannot be finalized');
        try{current=status(await api.mutate('POST',path+'/complete',undefined,s,undefined,600000),size,name,decode,id);}
        catch(e){if(s.aborted||!transient(e))throw e;current=await read();}
      }
      s.throwIfAborted();
      if(current.state!=='complete'||!current.file)throw Error('Verification not confirmed. Reselect the same file to reconcile this upload.');
      pending.delete(fingerprint);progress(size,size);return current.file;
    },
    async download(entry,signal){
      if(entry.directory||entry.sizeBytes===null||entry.sizeBytes<0||entry.sizeBytes>MAX_BROWSER_FILE)throw Error('Browser export limit is 128 MiB.');
      const s=active(signal),name=nameOf(entry.name),version=tag(entry.etag);
      const path='/api/v1/files/content?'+new URLSearchParams({locator:locator(entry.locator)!}).toString();
      const response=await api.bytes(path,Math.max(1,entry.sizeBytes),s,120000,version);
      const blob=await response.blob();s.throwIfAborted();
      if(blob.size!==entry.sizeBytes)throw Error('Incomplete file export');
      // Force attachment semantics even if provider metadata is unexpected.
      save(blob.slice(0,blob.size,'application/octet-stream'),name);
    },
  };
}
