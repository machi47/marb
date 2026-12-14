<script lang="ts">
  import type { FeatureContext } from '$lib/api/types';
  import { loadFiles, type FileEntry, type FileOperations } from './client';
  import { onMount } from 'svelte';
  import ManagementPanel from './ManagementPanel.svelte';
  export let context: FeatureContext;
  export let operations: FileOperations | undefined = undefined;
  let folders: FileEntry[] = [];
  let items: FileEntry[] = [];
  let cursor: string|null = null;
  let query = '', submitted = '', name = '', error = '', status = '';
  let busy = false, actionBusy = false, alive = false;
  let request:AbortController|undefined;
  let mutation:AbortController|undefined;
  let revision=0;
  let previousContext:FeatureContext|undefined;
  let renameEntry:FileEntry|null=null;
  let managed:FileEntry|null=null;
  const message = ()=>'Files request failed. Refresh or check your session.';
  $: if(alive && context!==previousContext){
    previousContext=context; request?.abort(); mutation?.abort(); actionBusy=false; folders=[]; items=[]; cursor=null; query=''; submitted=''; name=''; renameEntry=null; managed=null; status=''; void refresh();
  }
  onMount(()=>{alive=true;return()=>{alive=false;request?.abort();mutation?.abort();};});
  function folder(){return folders.at(-1)?.locator??null;}
  async function refresh(append=false){
    if(append && (!cursor||busy))return;
    request?.abort();const own=new AbortController();request=own;const version=++revision;
    busy=true; error='';
    if(!append){items=[];cursor=null;}
    try{
      const page=await loadFiles(context,folder(),submitted,append?cursor:null,own.signal);
      if(!alive||version!==revision)return;
      if(append && page.items.some(x=>items.some(y=>x.id===y.id)))throw new Error('Listing changed');
      items=append?[...items,...page.items]:page.items;cursor=page.nextCursor;
    }catch{if(alive&&version===revision&&!own.signal.aborted&&!context.signal.aborted){error=message();cursor=null;}}
    finally{if(alive&&version===revision)busy=false;}
  }
  function enter(entry:FileEntry){if(actionBusy)return;managed=null;folders=[...folders,entry];submitted='';query='';renameEntry=null;name='';void refresh();}
  function back(){if(actionBusy)return;managed=null;folders=folders.slice(0,-1);submitted='';query='';renameEntry=null;name='';void refresh();}
  function search(){if(actionBusy)return;managed=null;submitted=query.trim();void refresh();}
  async function action(work:(ops:FileOperations,signal:AbortSignal)=>Promise<void>){
    if(!operations||actionBusy||context.signal.aborted)return;
    const own=new AbortController(), session=context; mutation=own; actionBusy=true;error='';status='';
    try{await work(operations,AbortSignal.any([context.signal,own.signal]));if(alive&&context===session&&!own.signal.aborted)await refresh();}
    catch{if(alive&&context===session&&!own.signal.aborted)error=message();}
    finally{if(mutation===own){actionBusy=false;mutation=undefined;}}
  }
  function createOrRename(){const target=renameEntry, value=name.trim(), parent=folder();if(!value)return;void action(async(ops,signal)=>{if(target)await ops.rename(target,parent,value,signal);else await ops.mkdir(parent,value,signal);if(!signal.aborted){name='';renameEntry=null;status=target?'Renamed':'Folder created';}});}
  function selectFile(event:Event){const input=event.currentTarget as HTMLInputElement;const file=input.files?.[0];input.value='';if(!file)return;const parent=folder();void action(async(ops,signal)=>{await ops.upload(parent,file,(n,total)=>{if(!signal.aborted)status='Uploading '+n+' / '+total+' bytes';},signal);if(!signal.aborted)status='Upload verified';});}
</script>

<section aria-label="Files">
  <header><h2>Files</h2><p>Private drive</p></header>
  {#if folders.length}<button on:click={back} disabled={actionBusy}>Back</button>{/if}
  <p aria-label="Current folder">My files{folders.map(x=>' / '+x.name).join('')}</p>
  <form on:submit|preventDefault={search}>
    <label for="files-search">Search this folder</label>
    <input id="files-search" bind:value={query} maxlength="256" disabled={actionBusy}/>
    <button disabled={actionBusy}>Search</button>
    <button type="button" disabled={actionBusy} on:click={()=>{query='';submitted='';void refresh();}}>Refresh</button>
  </form>
  {#if operations}
    <form on:submit|preventDefault={createOrRename}>
      <label for="files-name">{renameEntry?'New name':'New folder name'}</label>
      <input id="files-name" bind:value={name} maxlength="255" disabled={actionBusy}/>
      <button disabled={actionBusy||!name.trim()}>{renameEntry?'Rename':'Create folder'}</button>
      {#if renameEntry}<button type="button" disabled={actionBusy} on:click={()=>{renameEntry=null;name='';}}>Cancel rename</button>{/if}
    </form>
    <label>Upload file <input type="file" on:change={selectFile} disabled={actionBusy}/></label>
    {#if actionBusy}<button on:click={()=>mutation?.abort()}>Stop request</button>{/if}
  {:else}<p>File transfers and changes require the authenticated streaming connection.</p>{/if}
  {#if status}<p role="status">{status}</p>{/if}
  {#if error}<p role="alert">{error}</p>{/if}
  {#if busy}<p role="status">Loading files…</p>{/if}
  {#if !busy&&!error&&!items.length}<p>No files found.</p>{/if}
  <ul>
    {#each items as item (item.id)}
      <li>
        {#if item.directory}<button disabled={actionBusy} on:click={()=>enter(item)}>Folder: {item.name}</button>
        {:else}<span>{item.name} · {item.sizeBytes} bytes</span>
          <button disabled={actionBusy||busy} on:click={()=>{managed=item;}}>Manage</button>
          {#if operations}
            <button disabled={actionBusy} on:click={()=>void action((ops,signal)=>ops.download(item,signal))}>Download</button>
            <button disabled={actionBusy||!!submitted} on:click={()=>{renameEntry=item;name=item.name;}}>Rename</button>
          {/if}
        {/if}
      </li>
    {/each}
  </ul>
  {#if cursor}<button disabled={busy||actionBusy} on:click={()=>void refresh(true)}>Load more</button>{/if}
  <ManagementPanel {context} selected={managed} folder={folders.at(-1)?.locator??null} changed={()=>{managed=null;void refresh();}}/>
</section>
<style>
  section{display:grid;gap:.75rem;max-width:100%} header h2,header p{margin:0}
  form,li{display:flex;flex-wrap:wrap;align-items:center;gap:.5rem}
  input{min-width:0;max-width:100%} ul{list-style:none;padding:0;margin:0}
  li{padding:.65rem 0;border-bottom:1px solid var(--border,#8885);overflow-wrap:anywhere}
</style>
