import { record, type FeatureContext, type Page } from '$lib/api/types';

export interface FileEntry {
  id: string; locator: string; name: string; directory: boolean;
  sizeBytes: number | null; etag: string | null; modifiedAt: string | null; assetId?: string | null;
}
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
function bounded(v: unknown, max: number): string {
  if (typeof v !== 'string' || !v.length || v.length > max) throw new Error('Invalid files response');
  return v;
}
export function decodeEntry(raw: unknown): FileEntry {
  const v=record(raw), id=bounded(v.id,36), locator=bounded(v.locator,16384), name=bounded(v.name,255);
  if (!uuid.test(id) || typeof v.directory !== 'boolean' || /[\\/\u0000-\u001f]/u.test(name)) throw new Error('Invalid file entry');
  const size=v.sizeBytes;
  if (size!=null && (typeof size!=='number' || !Number.isSafeInteger(size) || size<0)) throw new Error('Invalid file size');
  if (!v.directory && size==null) throw new Error('Missing file size');
  const etag=v.etag==null?null:bounded(v.etag,512);
  const modifiedAt=v.modifiedAt==null?null:bounded(v.modifiedAt,64);
  if(modifiedAt!==null && !Number.isFinite(Date.parse(modifiedAt))) throw new Error('Invalid file timestamp');
  const assetId=v.assetId==null?null:bounded(v.assetId,36);
  if(assetId!==null&&(!uuid.test(assetId)||v.directory))throw new Error('Invalid canonical file asset');
  return {id,locator,name,directory:v.directory,sizeBytes:size==null?null:size as number,etag,modifiedAt,assetId};
}
export function decodePage(raw: unknown): Page<FileEntry> {
  const v=record(raw);
  if (!Array.isArray(v.items)||v.items.length>100) throw new Error('Invalid files page');
  const items=v.items.map(decodeEntry);
  if(new Set(items.map(x=>x.id)).size!==items.length) throw new Error('Duplicate files');
  return {items,nextCursor:v.nextCursor==null?null:bounded(v.nextCursor,16384)};
}
export function filesPath(folder:string|null,query:string,cursor:string|null):string {
  const params=new URLSearchParams({limit:'100'});
  if(folder!==null)params.set('folder',bounded(folder,16384));
  if(cursor!==null)params.set('cursor',bounded(cursor,16384));
  if(query)params.set('q',bounded(query,256));
  return '/api/v1/files'+(query?'/search':'')+'?'+params.toString();
}
export async function loadFiles(context:FeatureContext,folder:string|null,query='',cursor:string|null=null,signal?:AbortSignal):Promise<Page<FileEntry>> {
  const active=signal?AbortSignal.any([context.signal,signal]):context.signal;
  active.throwIfAborted();
  const raw=await context.api.get(filesPath(folder,query,cursor),active);
  active.throwIfAborted();
  return decodePage(raw);
}
// Shell-supplied session-bound streaming/mutation seam. No independent credential or cookie handling.
export interface FileOperations {
  mkdir(folder:string|null,name:string,signal:AbortSignal):Promise<FileEntry>;
  rename(entry:FileEntry,folder:string|null,name:string,signal:AbortSignal):Promise<FileEntry>;
  upload(folder:string|null,file:File,onProgress:(bytes:number,total:number)=>void,signal:AbortSignal):Promise<FileEntry>;
  download(entry:FileEntry,signal:AbortSignal):Promise<void>;
}
