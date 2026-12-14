<script lang="ts">
  import { onMount } from 'svelte';
  import { HostControls, profiles, type HostProfile, type HostState } from '../api/host';
  import { GatewayClient } from '../api/transport';
  import { formatBytes } from '../api/storage';
  import type { FeatureContext } from '../api/types';
  export let context:FeatureContext;
  let state:HostState={status:null,busy:false,unconfirmed:null,message:''};
  let controller:HostControls|null=null;
  let selection:HostProfile='Auto',confirming=false;
  onMount(()=>{
    if(!(context.api instanceof GatewayClient))return;
    const current=new HostControls(context.api,context.signal,value=>{
      const previous=state.status;
      state=value;
      if(value.status&&value.status!==previous)selection=value.status.requestedProfile;
      if(!value.status)confirming=false;
    });
    controller=current;void current.refresh();
    return ()=>{current.close();controller=null;confirming=false;};
  });
</script>
<section class="host-panel" aria-label="Host status and workload profile">
  <h2>Host and workload profiles</h2>
  <p>Requested and effective profiles can differ. These are server observations, not a benchmark or a guarantee of hardware acceleration.</p>
  <button type="button" disabled={state.busy||!controller} onclick={()=>void controller?.refresh()}>Refresh host status</button>
  {#if state.busy}<p role="status">Contacting host…</p>{/if}
  {#if state.status}
    {@const s=state.status}
    <dl>
      <dt>Observed at</dt><dd>{new Date(s.observedAt).toLocaleString()}</dd>
      <dt>Host readiness</dt><dd>{s.ready?'Ready':'Not ready'}</dd>
      <dt>Storage writable</dt><dd>{s.diskWritable?'Yes':'No'}</dd>
      <dt>Physical disk space</dt><dd>{s.freeBytes===null?'Not reported':formatBytes(s.freeBytes)} free / {s.totalBytes===null?'Not reported':formatBytes(s.totalBytes)}</dd>
      <dt>Requested profile</dt><dd>{s.requestedProfile}</dd>
      <dt>Effective profile</dt><dd>{s.effectiveProfile}</dd>
      <dt>Game detection</dt><dd>{s.detectionAvailable?(s.gameDetected?'Game detected':'No game detected'):'Unavailable'}</dd>
      <dt>Background concurrency</dt><dd>{s.backgroundConcurrency}</dd>
    </dl>
    <label for="host-profile">Requested workload profile</label>
    <select id="host-profile" bind:value={selection} onchange={()=>confirming=false} disabled={state.busy||state.unconfirmed!==null}>
      {#each profiles as mode}<option value={mode}>{mode}</option>{/each}
    </select>
    <p>Auto follows the host policy; Balanced allows ordinary background work; Gaming reduces background interference; Paused requests suspension of background work. Actual behavior depends on the qualified host adapter.</p>
    {#if confirming}
      <div role="group" aria-label="Confirm host profile"><p>Request the {selection} profile for this household server?</p>
        <button type="button" disabled={state.busy} onclick={()=>{confirming=false;void controller?.apply(selection);}}>Confirm profile</button>
        <button type="button" onclick={()=>confirming=false}>Cancel</button>
      </div>
    {:else}<button type="button" disabled={state.busy||state.unconfirmed!==null||selection===s.requestedProfile} onclick={()=>confirming=true}>Review change</button>{/if}
  {:else if !state.busy}<p>Host status is not available.</p>{/if}
  {#if state.message}<p role="status">{state.message}</p>{/if}
</section>
<style>
  .host-panel{display:grid;gap:.65rem;overflow-wrap:anywhere}.host-panel h2,.host-panel p{margin:0}
  .host-panel button{justify-self:start}.host-panel dl{display:grid;grid-template-columns:minmax(0,1fr) minmax(0,1fr);gap:.5rem}
  .host-panel dd{margin:0;text-align:right}
</style>
