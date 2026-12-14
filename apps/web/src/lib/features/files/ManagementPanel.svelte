<script lang="ts">
  import {GatewayClient} from '$lib/api/transport';
  import type {FeatureContext} from '$lib/api/types';
  import {decodeEntry,type FileEntry} from './client';
  import {DriveManagement,type TrashEntry,type HistoricalVersion,type FileGrant,type SharedEntry,type Permission} from './management';
  import {onMount} from 'svelte';
  export let context:FeatureContext;
  export let selected:FileEntry|null=null;
  export let folder:string|null=null;
  export let changed:()=>void;
  let alive=false, busy=false, error='',status='';
  let mode:'trash'|'history'|'grants'='trash';
  let manager:DriveManagement|null=null;
  let previous:FeatureContext|null=null,previousSelected:FileEntry|null=null;
  let request:AbortController|null=null;
  let deleted:TrashEntry[]=[],cursor:string|null=null,versions:HistoricalVersion[]=[],grants:FileGrant[]=[];
  let shared:SharedEntry|null=null, chosen:HistoricalVersion|null=null, recoveryName='';
  let grantee='',permission:Permission='files.read',minutes=1440;
  let confirmRecycle=false;
  $: if(alive&&context!==previous){
    request?.abort();request=null;manager?.close();previous=context;busy=false;error='';status='';deleted=[];cursor=null;versions=[];grants=[];shared=null;chosen=null;grantee='';recoveryName='';confirmRecycle=false;
    manager=context.api instanceof GatewayClient?new DriveManagement(context.api,context.signal,context.userId,decodeEntry):null;
  }
  $: if(selected!==previousSelected){previousSelected=selected;versions=[];chosen=null;recoveryName='';confirmRecycle=false;}
  onMount(()=>{alive=true;return()=>{alive=false;request?.abort();manager?.close();};});
  async function run(work:(api:DriveManagement,signal:AbortSignal)=>Promise<void>){
    if(!manager||busy||context.signal.aborted)return;
    const own=new AbortController(),session=context;request=own;busy=true;error='';status='';
    const signal=AbortSignal.any([own.signal,session.signal]);
    try{await work(manager,signal);}
    catch(e){if(alive&&context===session&&!signal.aborted)error=e instanceof Error?e.message:'Drive management request failed.';}
    finally{if(request===own){busy=false;request=null;}}
  }
  function loadTrash(append=false){void run(async(api,s)=>{
    const page=await api.listTrash(append?cursor:null,s);if(s.aborted)return;
    if(append&&page.items.some(x=>deleted.some(y=>y.id===x.id)))throw Error('Recycle list changed; refresh.');
    deleted=append?[...deleted,...page.items]:page.items;cursor=page.nextCursor;mode='trash';
  });}
  function loadHistory(){const entry=selected;if(!entry||entry.directory)return;void run(async(api,s)=>{
    const result=await api.versions(entry,s);if(s.aborted||selected!==entry)return;versions=result;chosen=null;mode='history';
  });}
  function loadGrants(){void run(async(api,s)=>{const result=await api.grants(s);if(!s.aborted){grants=result;shared=null;mode='grants';}});}
  function recycle(){const entry=selected;if(!entry||!confirmRecycle)return;void run(async(api,s)=>{
    await api.recycle(entry,s);if(s.aborted)return;confirmRecycle=false;status='File moved to recovery storage. Quota remains charged.';changed();
  });}
  function restore(entry:TrashEntry){void run(async(api,s)=>{
    await api.restore(entry,s);if(s.aborted)return;deleted=deleted.filter(x=>x.id!==entry.id);status='File restored to its original folder.';changed();
  });}
  function recover(){const v=chosen,name=recoveryName.trim(),dest=folder;if(!v||!name)return;void run(async(api,s)=>{
    const result=await api.recover(v,dest,name,s);if(s.aborted)return;
    if(result.state==='complete'){status='Historical bytes recovered as a new file.';chosen=null;recoveryName='';changed();}
    else status='Recovery is '+result.state+'. Retry the same version and destination to reconcile.';
  });}
  function issue(){const entry=selected,recipient=grantee.trim(),op=permission,lifetime=minutes;if(!entry)return;void run(async(api,s)=>{
    const result=await api.share(entry,recipient,op,lifetime,s);if(s.aborted)return;
    grants=[...grants.filter(g=>g.id!==result.id),result];status='Permission granted.';grantee='';
  });}
  function revoke(g:FileGrant){void run(async(api,s)=>{
    await api.revoke(g,s);if(s.aborted)return;grants=grants.filter(x=>x.id!==g.id);status='Grant revoked. Already-exported copies cannot be recalled.';
  });}
  function readShared(g:FileGrant){void run(async(api,s)=>{const result=await api.shared(g,s);if(!s.aborted)shared=result;});}
  function exportShared(){const item=shared;if(!item)return;void run(async(api,s)=>{
    const blob=await api.downloadShared(item,grants,s);if(s.aborted)return;
    const url=URL.createObjectURL(blob),a=document.createElement('a');
    a.href=url;a.download=item.name;a.rel='noopener';document.body.append(a);
    try{a.click();}finally{a.remove();setTimeout(()=>URL.revokeObjectURL(url),1000);}
    status='File exported.';
  });}
</script>

{#if manager}
<details>
  <summary>Recovery and sharing</summary>
  <div class="tools">
    <button disabled={busy} on:click={()=>loadTrash()}>Recycle bin</button>
    <button disabled={busy||!selected||selected.directory} on:click={loadHistory}>Version history</button>
    <button disabled={busy} on:click={loadGrants}>Shared access</button>
    {#if busy}<button on:click={()=>request?.abort()}>Stop request</button>{/if}
  </div>
  {#if selected&&!selected.directory}
    <p>Selected: <strong>{selected.name}</strong></p>
    <label><input type="checkbox" bind:checked={confirmRecycle} disabled={busy}/> Move this file to recovery storage (retains quota)</label>
    <button disabled={busy||!confirmRecycle||!selected.etag} on:click={recycle}>Recycle selected file</button>
  {:else}<p>Select a file using its Manage button to see file-specific actions.</p>{/if}
  {#if status}<p role="status">{status}</p>{/if}
  {#if error}<p role="alert">{error}</p>{/if}
  {#if busy}<p role="status">Working with the gateway…</p>{/if}
  {#if mode==='trash'}
    <h3>Recycle bin</h3>
    <p>Restoring uses the original folder and will not overwrite an existing name.</p>
    {#each deleted as entry (entry.id)}
      <div class="item"><span>{entry.name} · {entry.sizeBytes} bytes · {entry.deletedAt} · {entry.state}</span>
        <button disabled={busy||entry.state==='moving'} on:click={()=>restore(entry)}>Restore</button></div>
    {/each}
    {#if cursor}<button disabled={busy} on:click={()=>loadTrash(true)}>Load more</button>{/if}
    {#if !deleted.length}<p>Use Recycle bin to refresh retained entries.</p>{/if}
  {:else if mode==='history'}
    <h3>Historical versions</h3>
    <p>Recovery creates a new verified file in the current folder; it does not replace the current version.</p>
    {#each versions as v (v.locator)}
      <div class="item"><span>{v.modifiedAt??'Time unavailable'} · {v.sizeBytes} bytes</span>
        <button disabled={busy} on:click={()=>{chosen=v;recoveryName=(selected?.name??'file')+' (recovered)';}}>Recover as copy</button></div>
    {/each}
    {#if !versions.length}<p>No historical versions returned.</p>{/if}
    {#if chosen}<form on:submit|preventDefault={recover}>
      <label>New filename <input bind:value={recoveryName} maxlength="255" required disabled={busy}/></label>
      <button disabled={busy||!recoveryName.trim()}>Recover</button>
    </form>{/if}
  {:else}
    <h3>Shared access</h3>
    <p>Read metadata and download bytes are separate permissions. Grant only the required permission; maximum lifetime is 30 days.</p>
    {#if selected?.assetId}
      <form on:submit|preventDefault={issue}>
        <label>Recipient's Marb user UUID <input bind:value={grantee} maxlength="36" required disabled={busy}/></label>
        <label>Permission <select bind:value={permission} disabled={busy}><option value="files.read">Read metadata</option><option value="files.download">Download bytes</option></select></label>
        <label>Minutes <input type="number" min="1" max="43200" step="1" bind:value={minutes} required disabled={busy}/></label>
        <button disabled={busy||!grantee.trim()}>Grant</button>
      </form>
    {:else}<p>Select a catalogued file to issue a grant.</p>{/if}
    {#each grants as g (g.id)}
      <div class="item">
        <span>{g.ownerId===context.userId.toLowerCase()?'Issued':'Received'} · {g.operation} · {g.assetId} · expires {g.expiresAt}</span>
        {#if g.ownerId===context.userId.toLowerCase()}
          <button disabled={busy} on:click={()=>revoke(g)}>Revoke</button>
        {:else if g.operation==='files.read'}
          <button disabled={busy} on:click={()=>readShared(g)}>View shared file</button>
        {/if}
      </div>
    {/each}
    {#if shared}
      <p>{shared.name} · {shared.sizeBytes} bytes</p>
      <button disabled={busy||!grants.some(g=>g.ownerId===shared?.ownerId&&g.assetId===shared?.assetId&&g.operation==='files.download')}
        on:click={exportShared}>Download shared file</button>
    {/if}
  {/if}
</details>
{/if}
<style>
  details{border:1px solid var(--border,#8885);padding:.75rem;border-radius:.5rem;overflow-wrap:anywhere}
  summary{cursor:pointer;font-weight:600} .tools,.item,form{display:flex;gap:.5rem;align-items:center;flex-wrap:wrap}
  .item{padding:.5rem 0;border-bottom:1px solid var(--border,#8885)} label{display:inline-flex;gap:.35rem;flex-wrap:wrap;align-items:center}input,select{max-width:100%;min-width:0}
</style>
