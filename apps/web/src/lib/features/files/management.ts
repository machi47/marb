import type {FileEntry} from './client';
import type {Page} from '$lib/api/types';

export interface ManagementTransport {
  get(path:string,signal?:AbortSignal):Promise<unknown>;
  mutate(method:'POST'|'PUT'|'PATCH'|'DELETE',path:string,body:Record<string,unknown>|undefined,signal?:AbortSignal,idempotencyKey?:string,deadlineMs?:number):Promise<unknown>;
  deleteNoContent(path:string,signal?:AbortSignal,idempotencyKey?:string):Promise<void>;
  bytes(path:string,maxBytes:number,signal?:AbortSignal,deadlineMs?:number,ifMatch?:string):Promise<Response>;
}
export type Permission='files.read'|'files.download';
export interface TrashEntry {id:string;name:string;deletedAt:string;sizeBytes:number;state:'moving'|'trashed'|'restoring'}
export interface HistoricalVersion {locator:string;modifiedAt:string|null;sizeBytes:number}
export interface FileGrant {id:string;ownerId:string;assetId:string;granteeId:string;operation:Permission;expiresAt:string}
export interface SharedEntry {assetId:string;ownerId:string;name:string;sizeBytes:number;etag:string;modifiedAt:string|null}
export interface RecoveryReceipt {id:string;sizeBytes:number;receivedBytes:number;state:string;file:FileEntry|null}
const uuid=/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const maxBrowserBytes=128*1024*1024;
function object(v:unknown):Record<string,unknown>{
  if(!v||typeof v!=='object'||Array.isArray(v))throw Error('Invalid file management response');return v as Record<string,unknown>;
}
function str(v:unknown,max:number):string{
  if(typeof v!=='string'||!v.length||v.length>max)throw Error('Invalid response value');return v;
}
function id(v:unknown):string{
  const s=str(v,36);if(!uuid.test(s)||s==='00000000-0000-0000-0000-000000000000')throw Error('Invalid resource identity');return s.toLowerCase();
}
function token(v:unknown):string {
  const s=str(v,16384);if(/[^a-zA-Z0-9_-]/.test(s))throw Error('Invalid opaque reference');return s;
}
function name(v:unknown):string{
  const s=str(v,255);if(s==='.'||s==='..'||/[\\/\x00-\x1f\x7f]/.test(s))throw Error('Invalid file name');return s;
}
function count(v:unknown):number{
  if(typeof v!=='number'||!Number.isSafeInteger(v)||v<0)throw Error('Invalid size');return v;
}
function date(v:unknown):string{
  const s=str(v,64);if(!/(Z|[+-]\d\d:\d\d)$/.test(s)||!Number.isFinite(Date.parse(s)))throw Error('Invalid timestamp');return s;
}
function etag(v:unknown):string{
  const s=str(v,512);if(!/^"[!#-~]{1,510}"$/.test(s))throw Error('Refresh the file listing to obtain a strong version');return s;
}
function query(path:string,params:Record<string,string|null>):string{
  const p=new URLSearchParams();for(const [k,v] of Object.entries(params))if(v!==null)p.set(k,v);
  return path+(p.size?'?'+p.toString():'');
}
function unique<T>(items:T[],key:(v:T)=>string):T[]{
  if(new Set(items.map(key)).size!==items.length)throw Error('Duplicate response identities');return items;
}
function trash(raw:unknown):TrashEntry{
  const v=object(raw),state=v.state;
  if(state!=='moving'&&state!=='trashed'&&state!=='restoring')throw Error('Invalid recycle state');
  return {id:id(v.id),name:name(v.name),deletedAt:date(v.deletedAt),sizeBytes:count(v.sizeBytes),state};
}
function version(raw:unknown):HistoricalVersion{
  const v=object(raw);return {locator:token(v.locator),modifiedAt:v.modifiedAt==null?null:date(v.modifiedAt),sizeBytes:count(v.sizeBytes)};
}
function grant(raw:unknown,user:string):FileGrant|null{
  const v=object(raw);if(v.operation!=='files.read'&&v.operation!=='files.download')return null;
  const owner=object(v.ownerScope);
  if(owner.kind!=='PrivateUser'||v.revokedAt!=null)throw Error('Invalid file grant scope');
  const ownerId=id(owner.scopeId),granteeId=id(v.granteeId);
  if(ownerId!==user&&granteeId!==user)throw Error('Grant does not belong to this session');
  return {id:id(v.id),ownerId,assetId:id(v.resourceId),granteeId,operation:v.operation,expiresAt:date(v.expiresAt)};
}
function shared(raw:unknown,owner:string,asset:string):SharedEntry{
  const v=object(raw);if(id(v.ownerId)!==owner||id(v.assetId)!==asset)throw Error('Shared file identity mismatch');
  return {ownerId:owner,assetId:asset,name:name(v.name),sizeBytes:count(v.sizeBytes),etag:etag(v.etag),modifiedAt:v.modifiedAt==null?null:date(v.modifiedAt)};
}
function recovery(raw:unknown,v:HistoricalVersion,expectedName:string,decode:(raw:unknown)=>FileEntry):RecoveryReceipt{
  const p=object(raw),size=count(p.sizeBytes),received=count(p.receivedBytes),state=str(p.state,32);
  if(size!==v.sizeBytes||received>size||!['starting','receiving','staged','charging','charged','published','catalogued','complete','cancelling','cancelled'].includes(state))throw Error('Invalid recovery receipt');
  const file=p.file==null?null:decode(p.file);
  if(state==='complete'&&(received!==size||file===null||file.directory||file.name!==expectedName||file.sizeBytes!==size))throw Error('Invalid verified recovery');
  return {id:id(p.id),sizeBytes:size,receivedBytes:received,state,file};
}
/** Uses the already-authenticated lane 11 transport. No credentials or browser
 * persistence. Idempotency keys survive uncertain responses within the view. */
export class DriveManagement {
  private readonly pending=new Map<string,string>();
  private readonly user:string;
  constructor(private readonly api:ManagementTransport,private readonly session:AbortSignal,userId:string,
      private readonly decode:(raw:unknown)=>FileEntry,private readonly makeKey:()=>string=()=>crypto.randomUUID()){
    this.user=id(userId);session.addEventListener('abort',()=>this.pending.clear(),{once:true});
  }
  close(){this.pending.clear();}
  private active(signal?:AbortSignal):AbortSignal{
    const s=signal?AbortSignal.any([signal,this.session]):this.session;s.throwIfAborted();return s;
  }
  private async mutation(path:string,body:Record<string,unknown>,signal:AbortSignal,deadline=30000):Promise<{raw:unknown;fingerprint:string}>{
    const fingerprint=JSON.stringify([path,body]);
    let key=this.pending.get(fingerprint);
    if(!key){if(this.pending.size>=64)throw Error('Too many uncertain operations; refresh session');key=id(this.makeKey());this.pending.set(fingerprint,key);}
    const raw=await this.api.mutate('POST',path,body,signal,key,deadline);signal.throwIfAborted();
    return {raw,fingerprint};
  }
  async listTrash(cursor:string|null,signal?:AbortSignal):Promise<Page<TrashEntry>>{
    const s=this.active(signal),v=object(await this.api.get(query('/api/v1/files/trash',{cursor:cursor===null?null:token(cursor),limit:'100'}),s));
    s.throwIfAborted();if(!Array.isArray(v.items)||v.items.length>100)throw Error('Invalid recycle page');
    return {items:unique(v.items.map(trash),x=>x.id),nextCursor:v.nextCursor==null?null:token(v.nextCursor)};
  }
  async recycle(entry:FileEntry,signal?:AbortSignal):Promise<TrashEntry>{
    if(entry.directory)throw Error('Folder recycling is not supported');
    const s=this.active(signal),{raw,fingerprint}=await this.mutation('/api/v1/files/trash',{locator:token(entry.locator),etag:etag(entry.etag)},s);
    // A historical replay may report restored. Never claim that it was re-deleted.
    const v=trash(raw);if(v.state!=='trashed'||v.name!==entry.name||v.sizeBytes!==entry.sizeBytes)throw Error('Recycle outcome needs reconciliation');
    this.pending.delete(fingerprint);return v;
  }
  async restore(entry:TrashEntry,signal?:AbortSignal):Promise<FileEntry>{
    const s=this.active(signal);if(entry.state==='moving')throw Error('Recycle operation must finish before restoring');
    const result=this.decode(await this.api.mutate('POST','/api/v1/files/trash/'+id(entry.id)+'/restore',undefined,s,undefined,30000));
    s.throwIfAborted();if(result.directory||result.name!==entry.name||result.sizeBytes!==entry.sizeBytes)throw Error('Invalid restore receipt');return result;
  }
  async versions(entry:FileEntry,signal?:AbortSignal):Promise<HistoricalVersion[]>{
    if(entry.directory)throw Error('Expected a file');const s=this.active(signal);
    const raw=await this.api.get(query('/api/v1/files/versions',{locator:token(entry.locator)}),s);
    s.throwIfAborted();if(!Array.isArray(raw)||raw.length>100)throw Error('Invalid version list');
    return unique(raw.map(version),v=>v.locator);
  }
  async recover(v:HistoricalVersion,folder:string|null,filename:string,signal?:AbortSignal):Promise<RecoveryReceipt>{
    const s=this.active(signal),target=name(filename);
    const {raw,fingerprint}=await this.mutation('/api/v1/files/versions/recover',
      {locator:token(v.locator),folder:folder===null?null:token(folder),name:target},s,600000);
    const receipt=recovery(raw,v,target,this.decode);
    if(receipt.state==='complete')this.pending.delete(fingerprint);
    return receipt;
  }
  async grants(signal?:AbortSignal):Promise<FileGrant[]>{
    const s=this.active(signal),raw=await this.api.get('/api/v1/shares',s);
    s.throwIfAborted();if(!Array.isArray(raw)||raw.length>100)throw Error('Invalid grant list');
    return unique(raw.map(x=>grant(x,this.user)).filter((x):x is FileGrant=>x!==null),g=>g.id);
  }
  async share(entry:FileEntry,grantee:string,permission:Permission,minutes:number,signal?:AbortSignal):Promise<FileGrant>{
    if(entry.directory||entry.assetId==null)throw Error('Only catalogued files can be shared');
    const recipient=id(grantee),asset=id(entry.assetId);
    if(recipient===this.user||!['files.read','files.download'].includes(permission)||!Number.isInteger(minutes)||minutes<1||minutes>43200)throw Error('Invalid grant');
    const s=this.active(signal),{raw,fingerprint}=await this.mutation('/api/v1/shares',
      {resourceId:asset,granteeId:recipient,operation:permission,lifetimeMinutes:minutes},s);
    const result=grant(raw,this.user);
    if(!result||result.ownerId!==this.user||result.assetId!==asset||result.granteeId!==recipient||result.operation!==permission)throw Error('Invalid grant receipt');
    this.pending.delete(fingerprint);return result;
  }
  async revoke(g:FileGrant,signal?:AbortSignal):Promise<void>{
    if(g.ownerId!==this.user)throw Error('Only an issued grant can be revoked here');
    const s=this.active(signal);await this.api.deleteNoContent('/api/v1/shares/'+id(g.id),s);s.throwIfAborted();
  }
  async shared(g:FileGrant,signal?:AbortSignal):Promise<SharedEntry>{
    if(g.granteeId!==this.user||g.operation!=='files.read')throw Error('A received read grant is required');
    const s=this.active(signal),owner=id(g.ownerId),asset=id(g.assetId);
    const result=shared(await this.api.get('/api/v1/files/shared/'+owner+'/'+asset,s),owner,asset);
    s.throwIfAborted();return result;
  }
  async downloadShared(entry:SharedEntry,grants:FileGrant[],signal?:AbortSignal):Promise<Blob>{
    const owner=id(entry.ownerId),asset=id(entry.assetId);
    if(!grants.some(g=>g.ownerId===owner&&g.assetId===asset&&g.granteeId===this.user&&g.operation==='files.download'))throw Error('A separate download grant is required');
    const size=count(entry.sizeBytes);if(size>maxBrowserBytes)throw Error('Browser export is limited to 128 MiB');
    const s=this.active(signal),response=await this.api.bytes('/api/v1/files/shared/'+owner+'/'+asset+'/content',
      Math.max(1,size),s,120000,etag(entry.etag));
    const blob=await response.blob();s.throwIfAborted();
    if(blob.size!==size)throw Error('Incomplete shared file');return blob.slice(0,size,'application/octet-stream');
  }
}
