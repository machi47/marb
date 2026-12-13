<script lang="ts">
  import {onMount,onDestroy} from 'svelte';
  import {GatewayClient} from '$lib/api/transport';
  import type {FeatureContext} from '$lib/api/types';
  import {loadPhotos,loadAlbums,type PhotoAsset,type PhotoAlbum,type ThumbnailLoader} from './photo-client.mjs';
  import {verifiedOriginal,maxVerifiedOriginal,canPreview,safePhotoName,setFavorite,albumIntent,createAlbum} from './photo-actions.mjs';
  import PhotoTile from './PhotoTile.svelte';
  export let context:FeatureContext;
  export let thumbnail:ThumbnailLoader|undefined=undefined;
  export let onOpenAsset:((asset:PhotoAsset,signal:AbortSignal)=>Promise<void>)|undefined=undefined;
  let mounted=false,activeContext:FeatureContext|null=null;
  let abort:AbortController|null=null,albumAbort:AbortController|null=null,viewAbort:AbortController|null=null,writeAbort:AbortController|null=null;
  let items:PhotoAsset[]=[],albums:PhotoAlbum[]=[];
  let cursor:string|null=null,selected:string|null=null,query='',favorite=false,loading=false;
  let error:string|null=null,albumError:string|null=null;
  let requestNo=0,viewNo=0,viewLoading=false,writeBusy=false,albumName='';
  let selectedIds:string[]=[],pendingAlbum:PhotoAlbum|null=null;
  let preview:{asset:PhotoAsset;url:string}|null=null;
  $: writable=context.api instanceof GatewayClient&&!context.signal.aborted;
  onMount(()=>{mounted=true;});
  onDestroy(()=>{mounted=false;requestNo++;abort?.abort();albumAbort?.abort();writeAbort?.abort();closePreview();});
  $: if(mounted&&activeContext!==context)switchContext(context);
  function closePreview(){
    viewNo++;viewAbort?.abort();viewAbort=null;viewLoading=false;
    if(preview){URL.revokeObjectURL(preview.url);preview=null;}
  }
  function switchContext(next:FeatureContext){
    activeContext=next;requestNo++;abort?.abort();albumAbort?.abort();writeAbort?.abort();closePreview();
    items=[];albums=[];cursor=null;selected=null;query='';favorite=false;loading=false;error=null;albumError=null;
    selectedIds=[];pendingAlbum=null;albumName='';writeBusy=false;
    void load(true);void fetchAlbums();
  }
  async function fetchAlbums(){
    albumAbort?.abort();const local=new AbortController();albumAbort=local;
    const session=context,signal=AbortSignal.any([session.signal,local.signal]);
    try{const result=await loadAlbums(session.api,signal);if(!signal.aborted&&context===session){albums=result;albumError=null;}}
    catch{if(!signal.aborted&&context===session)albumError='Albums are unavailable.';}
  }
  async function load(reset=false){
    if(loading&&!reset)return;
    const n=++requestNo;
    abort?.abort();const local=new AbortController();abort=local;
    const session=context,signal=AbortSignal.any([session.signal,local.signal]);
    loading=true;error=null;if(reset){items=[];cursor=null;}
    try{
      const page=await loadPhotos(session.api,{cursor,query:query.trim(),favorite,albumId:selected},signal);
      if(signal.aborted||n!==requestNo||context!==session)return;
      const known=new Set(items.map(a=>a.id));
      items=[...items,...page.items.filter(a=>!known.has(a.id))];cursor=page.nextCursor;
    }catch{if(!signal.aborted&&n===requestNo&&context===session)error='Cannot load photos. Check your connection or permission.';}
    finally{if(n===requestNo&&context===session)loading=false;}
  }
  async function openAsset(asset:PhotoAsset){
    const session=context;
    closePreview();const n=viewNo,local=new AbortController();viewAbort=local;
    const signal=AbortSignal.any([session.signal,local.signal]);viewLoading=true;error=null;
    try{
      if(onOpenAsset){await onOpenAsset(asset,signal);return;}
      if(!(session.api instanceof GatewayClient))throw new Error('Original transport unavailable.');
      const blob=await verifiedOriginal(session.api,asset,signal);
      if(!signal.aborted&&context===session&&n===viewNo)preview={asset,url:URL.createObjectURL(blob)};
    }catch{if(!signal.aborted&&context===session&&n===viewNo)error='Could not verify this original. Check permission, connection or the file version.';}
    finally{if(context===session&&n===viewNo)viewLoading=false;}
  }
  async function toggleFavorite(asset:PhotoAsset){
    if(writeBusy||!(context.api instanceof GatewayClient))return;
    const session=context,api=context.api,local=new AbortController();
    writeAbort=local;const signal=AbortSignal.any([session.signal,local.signal]);
    writeBusy=true;error=null;
    try{
      const result=await setFavorite(api,asset,!asset.favorite,signal);
      if(context===session&&!signal.aborted){
        items=items.map(a=>a.id===result.id?result:a).filter(a=>!favorite||a.favorite);
      }
    }catch{if(context===session&&!signal.aborted)error='Favorite change was not confirmed. Retry or refresh.';}
    finally{if(context===session&&!signal.aborted)writeBusy=false;}
  }
  function toggleSelected(id:string){
    if(writeBusy||pendingAlbum)return;
    if(selectedIds.includes(id))selectedIds=selectedIds.filter(v=>v!==id);
    else if(selectedIds.length<1000)selectedIds=[...selectedIds,id];
  }
  async function submitAlbum(){
    if(writeBusy||!(context.api instanceof GatewayClient))return;
    const session=context,api=context.api,local=new AbortController();
    writeAbort=local;const signal=AbortSignal.any([session.signal,local.signal]);
    writeBusy=true;error=null;
    try{
      pendingAlbum??=albumIntent(crypto.randomUUID(),albumName,selectedIds);
      await createAlbum(api,pendingAlbum,signal);
      if(context===session&&!signal.aborted){pendingAlbum=null;albumName='';selectedIds=[];await fetchAlbums();}
    }catch{if(context===session&&!signal.aborted)error='Album creation was not confirmed. Retry the same saved intent.';}
    finally{if(context===session&&!signal.aborted)writeBusy=false;}
  }
  function discardIntent(){if(!writeBusy){pendingAlbum=null;albumName='';selectedIds=[];}}
</script>
<section aria-label="Photos">
  <header>
    <h2>Photos</h2><p>Verified originals and private albums.</p>
    <form on:submit|preventDefault={()=>load(true)}>
      <label for="photo-search">Search filenames</label>
      <input id="photo-search" bind:value={query} maxlength="200" type="search"/>
      <button type="submit">Search</button>
    </form>
    <div class="filters">
      <button type="button" aria-pressed={selected===null} on:click={()=>{selected=null;void load(true);}}>Timeline</button>
      <button type="button" aria-pressed={favorite} on:click={()=>{favorite=!favorite;void load(true);}}>Favorites</button>
      {#each albums as album (album.id)}
        <button type="button" aria-pressed={selected===album.id} on:click={()=>{selected=album.id;void load(true);}}>{album.name}</button>
      {/each}
      <button type="button" on:click={()=>{void load(true);void fetchAlbums();}}>Refresh</button>
    </div>
    {#if albumError}<p role="status">{albumError}</p>{/if}
    {#if !thumbnail}<p>Image previews require the authenticated media transport.</p>{/if}
    {#if !writable&&!onOpenAsset}<p>Original download is unavailable in this shell configuration.</p>{/if}
    {#if writable}
      <form on:submit|preventDefault={submitAlbum}>
        <label for="album-name">New private album</label>
        <input id="album-name" bind:value={albumName} disabled={writeBusy||pendingAlbum!==null} maxlength="200" required placeholder="Album name"/>
        <span>{selectedIds.length} selected</span>
        <button type="submit" disabled={writeBusy||!albumName.trim()}>{pendingAlbum?'Retry creation':'Create album'}</button>
        <button type="button" disabled={writeBusy} on:click={discardIntent}>{pendingAlbum?'Discard local intent':'Clear selection'}</button>
      </form>
      {#if pendingAlbum}<p role="status">An earlier request may have completed. Retrying keeps the same album identity; discarding does not delete any remote album.</p>{/if}
      <p>Browser original verification is limited to 64 MiB per file. Larger originals require a native client.</p>
    {/if}
  </header>
  {#if loading}<p role="status">Loading photos…</p>{/if}
  {#if viewLoading}<div role="status">Downloading and verifying original… <button type="button" on:click={closePreview}>Cancel</button></div>{/if}
  {#if error}<p role="alert">{error}</p>{/if}
  {#if preview}
    <section class="preview" aria-label="Verified original">
      <h3>{preview.asset.name}</h3>
      <p>Verified length and SHA-256 against the selected original.</p>
      {#if canPreview(preview.asset.mimeType)}
        {#if preview.asset.mimeType.startsWith('video/')}
          <video src={preview.url} controls playsinline aria-label={preview.asset.name}><track kind="captions"/></video>
        {:else}<img src={preview.url} alt={preview.asset.name}/>{/if}
      {:else}<p>This format requires a compatible local viewer.</p>{/if}
      <div class="filters"><a href={preview.url} download={safePhotoName(preview.asset.name)}>Save verified original</a><button type="button" on:click={closePreview}>Close</button></div>
    </section>
  {/if}
  {#if !loading&&!error&&items.length===0}<p>No verified photos in this view.</p>{/if}
  <div class="gallery">
    {#each items as asset (context.serverId+':'+context.userId+':'+asset.id)}
      <article>
        <PhotoTile {asset} loader={thumbnail} sessionSignal={context.signal}/>
        <h3>{asset.name}</h3><p>{new Date(asset.capturedAt).toLocaleDateString()} · {asset.size.toLocaleString()} bytes{asset.favorite?' · Favorite':''}{asset.motionVideoAssetId?' · Paired motion':''}</p>
        {#if onOpenAsset||writable}<button type="button" disabled={viewLoading||(!onOpenAsset&&asset.size>maxVerifiedOriginal)} on:click={()=>openAsset(asset)}>Open original</button>{/if}
        {#if writable}
          <button type="button" disabled={writeBusy} aria-pressed={asset.favorite} on:click={()=>toggleFavorite(asset)}>{asset.favorite?'Remove favorite':'Favorite'}</button>
          <label><input type="checkbox" checked={selectedIds.includes(asset.id)} disabled={writeBusy||pendingAlbum!==null} on:change={()=>toggleSelected(asset.id)}/> Select for album</label>
        {/if}
      </article>
    {/each}
  </div>
  {#if cursor!==null}<button type="button" disabled={loading} on:click={()=>load()}>Load more</button>{/if}
</section>
<style>
  section,header{display:grid;gap:12px}
  form,.filters{display:flex;flex-wrap:wrap;gap:8px;align-items:center}
  input:not([type=checkbox]){min-width:120px;flex:1}
  button[aria-pressed="true"]{font-weight:700;outline:1px solid currentColor}
  .gallery{display:grid;grid-template-columns:repeat(auto-fit,minmax(150px,1fr));gap:12px}
  article{min-width:0;display:grid;gap:6px;align-content:start}
  h3{font-size:.95rem;overflow-wrap:anywhere;margin:8px 0 4px}
  p{margin:0;font-size:.85rem}
  .preview{padding:12px;border:1px solid currentColor;border-radius:8px}
  .preview img,.preview video{max-width:100%;max-height:65vh;object-fit:contain}
</style>
