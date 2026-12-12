<script lang="ts">
  import {onMount} from 'svelte';
  import {loadThumbnail,type PhotoAsset,type ThumbnailLoader} from './photo-client.mjs';
  export let asset:PhotoAsset;
  export let loader:ThumbnailLoader|undefined=undefined;
  export let sessionSignal:AbortSignal;
  let src:string|null=null;
  let thumbnailError=false;
  onMount(()=>{
    const controller=new AbortController();
    const signal=AbortSignal.any([sessionSignal,controller.signal]);
    if(loader)loadThumbnail(loader,asset.id,signal).then(blob=>{
      if(!signal.aborted)src=URL.createObjectURL(blob);
    }).catch(()=>{if(!signal.aborted)thumbnailError=true;});
    const clear=()=>{if(src){URL.revokeObjectURL(src);src=null;}};
    signal.addEventListener('abort',clear,{once:true});
    return ()=>{controller.abort();clear();};
  });
</script>
<div class="visual">
  {#if src}<img src={src} alt={asset.name} loading="lazy"/>
  {:else}<span>{asset.mimeType.startsWith('video/')?'Video':'Photo'}{thumbnailError?' · preview unavailable':''}</span>{/if}
</div>
<style>
  .visual{display:grid;place-items:center;aspect-ratio:4/3;background:var(--marb-surface-2,#252525);border-radius:8px;overflow:hidden}
  img{width:100%;height:100%;object-fit:cover}
  span{padding:8px;font-size:.85rem;color:var(--marb-muted,#bbb);text-align:center}
</style>
