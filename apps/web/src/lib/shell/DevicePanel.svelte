<script lang="ts">
  import { onMount } from 'svelte';
  import { DeviceAdmin, type DeviceInfo } from '../api/devices';
  import { GatewayClient } from '../api/transport';
  import type { FeatureContext } from '../api/types';
  export let context:FeatureContext;
  let devices:DeviceInfo[]=[],selected:DeviceInfo|null=null,loading=false,error='',message='';
  let alive=false,admin:DeviceAdmin|null=null;
  const local=new AbortController();
  async function refresh(){
    if(!admin||!alive||loading)return;
    loading=true;error='';selected=null;
    try{const result=await admin.list(local.signal);if(alive&&!context.signal.aborted)devices=result;}
    catch{if(alive&&!context.signal.aborted){devices=[];error='Cannot read authorized devices. Check server availability or permission.';}}
    finally{if(alive)loading=false;}
  }
  async function revoke(){
    const device=selected;
    if(!admin||!device||loading||!alive)return;
    selected=null;loading=true;error='';message='';
    try{
      await admin.revoke(device,local.signal);
      if(alive&&!context.signal.aborted)message='Server confirmed device revocation.';
    }catch{if(alive&&!context.signal.aborted)error='Revocation could not be confirmed. Refresh the device list before another attempt.';}
    finally{if(alive)loading=false;}
    if(alive&&!context.signal.aborted&&!error)await refresh();
  }
  onMount(()=>{
    alive=true;
    if(context.api instanceof GatewayClient){admin=new DeviceAdmin(context,context.api);void refresh();}
    const clear=()=>{devices=[];selected=null;message='';error='';};
    context.signal.addEventListener('abort',clear,{once:true});
    return ()=>{alive=false;local.abort();context.signal.removeEventListener('abort',clear);clear();};
  });
</script>
<section aria-label="My enrolled devices" class="devices">
  <h3>My devices</h3><p>Revoking a device ends its server sessions. It does not delete stored files or photos.</p>
  <button type="button" onclick={()=>void refresh()} disabled={loading||!admin}>Refresh devices</button>
  {#if loading}<p role="status">Contacting gateway…</p>{/if}
  {#if error}<p role="alert">{error}</p>{/if}
  {#if message}<p role="status">{message}</p>{/if}
  {#if !loading&&!error&&!devices.length}<p>No devices returned.</p>{/if}
  <ul>{#each devices as device (device.deviceId)}
    <li><div><strong>{device.displayName}</strong><small>Enrolled {new Date(device.createdAt).toLocaleDateString()} · {device.revokedAt?'Revoked':'Active'}</small></div>
      {#if !device.revokedAt}<button type="button" onclick={()=>selected=device} disabled={loading}>Revoke</button>{/if}
    </li>
  {/each}</ul>
  {#if selected}<div class="notice" role="group" aria-label="Confirm device revocation"><p>Revoke <strong>{selected.displayName}</strong>? This may sign you out if it is your current device.</p><button type="button" onclick={()=>void revoke()} disabled={loading}>Confirm revocation</button> <button type="button" onclick={()=>selected=null}>Cancel</button></div>{/if}
</section>
<style>
  .devices{display:grid;gap:.65rem;overflow-wrap:anywhere}.devices h3,.devices p{margin:0}
  .devices button{justify-self:start}.devices ul{list-style:none;padding:0;margin:0;display:grid;gap:.5rem}
  .devices li{display:flex;align-items:center;justify-content:space-between;flex-wrap:wrap;gap:.5rem;border-top:1px solid var(--border);padding:.6rem 0}
  .devices small{display:block;color:var(--muted)}
</style>
