import { randomUUID } from 'node:crypto';
import { planReconciliation, portablePath } from './planner.mjs';
import { scanLocal, mkdirLocal, safePath, hashFile, trustedRoot } from './local.mjs';

const parentOf=p=>p.includes('/')?p.slice(0,p.lastIndexOf('/')):'';
const leaf=p=>p.slice(p.lastIndexOf('/')+1);
const version=(entry,localHash=null)=>({path:entry.path,kind:entry.kind,remoteId:entry.id,remoteEtag:entry.etag,...(entry.kind==='file'?{localHash}:{})});
const sourceVersion=(r)=>[r.id,r.etag,r.size];
const pathEqual=(a,b)=>a.length===b.length&&a.every((v,i)=>v===b[i]);

/** Single writer per protected sync state/root. No auto-delete or remote overwrite.
 *  Every successful action persists the verified baseline before the next action.
 *  A plan is advisory until an explicit apply call. A failed or cancelled run stops.
 */
export async function reconcile({gateway,state,root,clientId,apply=false,signal,onAction=()=>{}}){
  root=await trustedRoot(root);
  if(!/^[a-z0-9-]{1,24}$/.test(clientId))throw Error('Invalid sync identity');
  const journalKey='sync:'+JSON.stringify([root,clientId]);
  const data=await state.load(journalKey)??{base:[],pending:{},conflicts:{}};
  if(!Array.isArray(data.base)||!data.pending||!data.conflicts)throw Error('Invalid durable sync state');
  const local=await scanLocal(root,signal),remote=await gateway.snapshot(signal);
  const remotes=new Map(remote.entries.map(x=>[x.path,x])),locals=new Map(local.entries.map(x=>[x.path,x]));
  const bases=new Map(data.base.map(x=>[x.path,x]));
  // Verify independently created or concurrently changed same-name files by strong
  // version GET and SHA-256. Existing equal baseline needs no redundant download.
  for(const item of remote.entries){
    const l=locals.get(item.path),b=bases.get(item.path);
    if(item.kind==='file'&&l?.kind==='file'&&l.size===item.size&&
        (!b||b.localHash!==l.sha256||b.remoteId!==item.id||b.remoteEtag!==item.etag))
      item.sha256=await gateway.remoteHash(item,signal);
  }
  const actions=planReconciliation({local:local.entries,remote:remote.entries,base:data.base,completeLocal:local.complete,completeRemote:remote.complete,clientId});
  // Keep private locators/hashes out of the public plan.
  const report=actions.map(x=>({type:x.type,path:x.path,conflictPath:x.conflictPath??null}));
  if(!apply)return {actions:report,recovery:local.recovery,applied:0};
  const persist=()=>state.save(journalKey,{base:[...bases.values()],pending:data.pending,conflicts:data.conflicts});
  function folder(path){
    const p=parentOf(path);if(!p)return {locator:null,id:null};
    const item=remotes.get(p);if(!item||item.kind!=='directory')throw Error('Remote parent is missing');return item;
  }
  function addRemote(path,e){
    if(e.name!==leaf(path)||!e.id||!e.etag||!e.locator)throw Error('Unexpected remote mutation result');
    const item={path,id:e.id,locator:e.locator,etag:e.etag,kind:e.directory?'directory':'file',size:e.sizeBytes};
    remotes.set(path,item);return item;
  }
  async function key(path,kind){
    const k=JSON.stringify([path,kind]);let id=data.pending[k];
    if(!id){id=randomUUID();data.pending[k]=id;await persist();}return [k,id];
  }
  let applied=0;
  for(const action of actions){
    signal?.throwIfAborted();
    const p=portablePath(action.path);
    switch(action.type){
      case 'adopt':
        bases.set(p,version(action.remote,action.local.kind==='file'?action.local.sha256:null));break;
      case 'forget-base':
        bases.delete(p);break;
      case 'mkdir-local':
        await mkdirLocal(root,p);bases.set(p,version(action.remote));break;
      case 'mkdir-remote':{
        const dest=folder(p),[k,id]=await key(p,'mkdir');
        const created=addRemote(p,await gateway.mkdir(dest.locator,leaf(p),id,signal));
        if(created.kind!=='directory')throw Error('Expected remote folder');
        bases.set(p,version(created));delete data.pending[k];break;
      }
      case 'upload-new':{
        const dest=folder(p);
        const e=await gateway.upload({root,path:p,folder:dest.locator,folderId:dest.id,name:leaf(p),expectedHash:action.local.sha256,state,signal});
        bases.set(p,version(addRemote(p,e),action.local.sha256));break;
      }
      case 'download-new':
      case 'download-replace':{
        const downloaded=await gateway.download(action.remote,root,p,action.expectedLocalHash??null,signal);
        bases.set(p,version(action.remote,downloaded.sha256));break;
      }
      case 'conflict-copy':{
        // Persist chosen conflict name before upload; reruns cannot multiply copies
        // after a lost response. The original path remains a review conflict.
        const conflictKey=JSON.stringify([p,action.local.sha256,...sourceVersion(action.remote)]);
        let intent=data.conflicts[conflictKey];
        if(!intent){intent={path:action.conflictPath,done:false};data.conflicts[conflictKey]=intent;await persist();}
        const conflict=portablePath(intent.path);
        if(parentOf(conflict)!==parentOf(p)||conflict===p)throw Error('Invalid conflict destination');
        if(intent.done){onAction({type:'review-conflict-copy-preserved',path:p,conflictPath:conflict});continue;}
        const existing=remotes.get(conflict);
        if(existing){
          if(existing.kind!=='file'||existing.size!==action.local.size||
            await gateway.remoteHash(existing,signal)!==action.local.sha256)throw Error('Conflict copy destination changed; manual review required');
        }else{
          const dest=folder(conflict);
          const result=await gateway.upload({root,path:p,folder:dest.locator,folderId:dest.id,name:leaf(conflict),expectedHash:action.local.sha256,state,signal});
          addRemote(conflict,result);
        }
        intent.done=true;await persist();
        // Do not advance original baseline or remove either original. The uploaded
        // conflict copy may be downloaded as a new file on a later scan.
        onAction({type:'review-conflict-copy-preserved',path:p,conflictPath:conflict});applied++;continue;
      }
      default:
        onAction({type:action.type,path:p});continue;
    }
    await persist();applied++;onAction({type:action.type,path:p});
  }
  return {actions:report,recovery:local.recovery,applied};
}
