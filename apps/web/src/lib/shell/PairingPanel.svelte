<script lang="ts">
  import { onMount } from 'svelte';
  import { PairingFlow, type PairingController, type PairingState } from './pairing-flow';
  export let controller:PairingController;
  export let signal:AbortSignal;
  let state:PairingState={offer:null,view:null,busy:false,retryCreate:false,needsCheck:false,message:''};
  let comparison='', clipboardMessage='';
  let flow:PairingFlow|null=null;
  onMount(()=>{
    const current=new PairingFlow(controller,signal,value=>{state=value;if(!value.offer)clipboardMessage='';if(value.view?.state!=='claimed')comparison='';});
    flow=current;
    const timer=setInterval(()=>current.tick(),1000);
    return ()=>{clearInterval(timer);current.close();flow=null;comparison='';clipboardMessage='';};
  });
  async function copy(){
    const offer=state.offer;if(!offer||signal.aborted)return;
    try{await navigator.clipboard.writeText(JSON.stringify(offer));if(state.offer===offer&&!signal.aborted)clipboardMessage='Copied. Paste only into the intended Marb device, then clear your clipboard.';}
    catch{if(!signal.aborted)clipboardMessage='Clipboard access unavailable. Select and copy the private invitation manually.';}
  }
</script>
<section class="pairing" aria-label="Pair another Marb device">
  <h3>Pair another device</h3>
  <p>Create a five-minute invitation for your own account. The other device must verify the server address and fingerprint, then compare its code with the one shown here.</p>
  {#if !state.view}
    <button type="button" disabled={state.busy||signal.aborted} onclick={()=>void flow?.create()}>{state.retryCreate?'Retry invitation creation':'Create pairing invitation'}</button>
  {/if}
  {#if state.offer}
    <p><strong>Private invitation.</strong> Treat this payload like a one-time password. Use a private local transfer; never post it publicly.</p>
    <label for="pairing-payload">Invitation JSON</label>
    <textarea id="pairing-payload" readonly value={JSON.stringify(state.offer)} rows="5" spellcheck="false" autocomplete="off"></textarea>
    <button type="button" onclick={copy} disabled={signal.aborted}>Copy invitation</button>
    {#if clipboardMessage}<p role="status">{clipboardMessage}</p>{/if}
    <p>On your phone, open Marb → Settings → Pair this device and paste the invitation. QR rendering is not enabled in this browser build.</p>
  {/if}
  {#if state.view}
    <p>Server state: <strong>{state.view.state}</strong> · Expires {new Date(state.view.expiresAt).toLocaleTimeString()}</p>
    {#if state.view.deviceName}<p>Requesting device: {state.view.deviceName}</p>{/if}
    {#if state.view.state==='claimed'}
      <p>Server comparison code: <strong class="pair-code">{state.view.comparisonCode}</strong></p>
      <label for="pairing-comparison">Enter the code displayed on the intended device</label>
      <input id="pairing-comparison" inputmode="numeric" maxlength="6" pattern="[0-9]{6}" autocomplete="off" bind:value={comparison} disabled={state.busy||state.needsCheck}/>
      <button type="button" disabled={state.busy||state.needsCheck||comparison.length!==6} onclick={()=>void flow?.decide(true,comparison)}>Approve matching device</button>
    {/if}
    <button type="button" disabled={state.busy||signal.aborted} onclick={()=>void flow?.inspect()}>Check invitation status</button>
    {#if ['offered','claimed','approved'].includes(state.view.state)}
      <button type="button" disabled={state.busy||state.needsCheck} onclick={()=>void flow?.decide(false,'')}>Reject invitation</button>
    {/if}
  {/if}
  {#if state.view||state.retryCreate}<button type="button" disabled={state.busy} onclick={()=>flow?.discard()}>Clear local invitation</button>{/if}
  {#if state.busy}<p role="status">Contacting the gateway…</p>{/if}
  {#if state.message}<p role="status">{state.message}</p>{/if}
</section>
<style>
  .pairing{display:grid;gap:.65rem;max-width:100%;overflow-wrap:anywhere}
  .pairing p,.pairing h3{margin:0}
  .pairing textarea,.pairing input{font:inherit;min-width:0;max-width:100%;padding:.65rem;color:inherit;background:var(--panel);border:1px solid var(--border);border-radius:.65rem}
  .pairing button{justify-self:start;text-align:left}.pair-code{font-variant-numeric:tabular-nums;letter-spacing:.12em}
</style>
