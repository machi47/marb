<script lang="ts">
  import {onMount,onDestroy} from 'svelte';
  import type {FeatureContext} from '$lib/api/types';
  import {loadPhotos,loadAlbums,type PhotoAsset,type PhotoAlbum,type ThumbnailLoader} from './photo-client.mjs';
  import PhotoTile from './PhotoTile.svelte';
  export let context:FeatureContext;
  export let thumbnail:ThumbnailLoader|undefined=undefined;
  export let onOpenAsset:((asset:PhotoAsset,signal:AbortSignal)=>Promise<void>)|undefined=undefined;
  let mounted=false,activeContext:FeatureContext|null=null;
  let abort:AbortController|null=null,albumAbort:AbortController|null=null;
  let items:PhotoAsset[]=[],albums:PhotoAlbum[]=[];
  let cursor:string|null=null,selected:string|null=null,query='',favorite=false,loading=false;
  let error:string|null=null,albumError:string|null=null;
  let requestNo=0;
  onMount(()=>{mounted=true;});
  onDestroy(()=>{mounted=false;requestNo++;abort?.abort();albumAbort?.abort();});
  $: if(mounted&&activeContext!==context)switchContext(context);
  function switchContext(next:FeatureContext){
    activeContext=next;requestNo++;abort?.abort();albumAbort?.abort();
    items=[];albums=[];cursor=null;selected=null;query='';favorite=false;loading=false;error=null;albumError=null;
    void load(true);void fetchAlbums();
  }
  async function fetchAlbums(){
    albumAbort?.abort();const local=new AbortController();albumAbort=local;
    const session=context,signal=AbortSignal.any([session.signal,local.signal]);
    try{const result=await loadAlbums(session.api,signal);if(!signal.aborted&&context===session)albums=result;}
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
    if(!onOpenAsset)return;
    const session=context;
    try{await onOpenAsset(asset,session.signal);}
    catch{if(!session.signal.aborted&&context===session)error='Photo playback or download is unavailable.';}
  }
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
    {#if !onOpenAsset}<p>Playback and download are unavailable in this shell configuration.</p>{/if}
  </header>
  {#if loading}<p role="status">Loading photos…</p>{/if}
  {#if error}<p role="alert">{error}</p>{/if}
  {#if !loading&&!error&&items.length===0}<p>No verified photos in this view.</p>{/if}
  <div class="gallery">
    {#each items as asset (context.serverId+':'+context.userId+':'+asset.id)}
      <article>
        <PhotoTile {asset} loader={thumbnail} sessionSignal={context.signal}/>
        <h3>{asset.name}</h3><p>{new Date(asset.capturedAt).toLocaleDateString()} · {asset.size.toLocaleString()} bytes{asset.favorite?' · Favorite':''}{asset.motionVideoAssetId?' · Paired motion':''}</p>
        {#if onOpenAsset}<button type="button" on:click={()=>openAsset(asset)}>Open</button>{/if}
      </article>
    {/each}
  </div>
  {#if cursor!==null}<button type="button" disabled={loading} on:click={()=>load()}>Load more</button>{/if}
</section>
<style>
  section,header{display:grid;gap:12px}
  form,.filters{display:flex;flex-wrap:wrap;gap:8px;align-items:center}
  input{min-width:120px;flex:1}
  button[aria-pressed="true"]{font-weight:700;outline:1px solid currentColor}
  .gallery{display:grid;grid-template-columns:repeat(auto-fit,minmax(150px,1fr));gap:12px}
  article{min-width:0}
  h3{font-size:.95rem;overflow-wrap:anywhere;margin:8px 0 4px}
  p{margin:0;font-size:.85rem}
</style>
