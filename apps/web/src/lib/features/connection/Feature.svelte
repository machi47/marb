<script lang="ts">
  import { onMount } from 'svelte';
  import type { FeatureContext } from '$lib/api/types';
  import { ConnectionMonitor, inspectConnection, type ConnectionState, type ConnectionInspection } from './connection';
  export let context: FeatureContext;
  let state: ConnectionState = 'checking';
  let details: ConnectionInspection | null = null;
  let detailRequest: AbortController | null = null;
  let inspecting = false;
  let mounted = false;
  let selected: FeatureContext | null = null;
  const labels: Record<ConnectionState, string> = {
    checking: 'Checking connection…', online: 'Connected to this server',
    offline: 'Server unreachable — reconnecting', unauthorized: 'Session expired or access revoked',
    unavailable: 'Connection information is unavailable', identityMismatch: 'Unexpected server identity — stopped',
  };
  const pathLabels = {
    direct: 'Direct tailnet connection observed',
    derp_relay: 'Tailscale DERP relay observed',
    peer_relay: 'Tailscale peer relay observed',
    unknown: 'Path unknown',
  };
  function clearDetails() {
    detailRequest?.abort();
    detailRequest = null;
    details = null;
    inspecting = false;
  }
  const monitor = new ConnectionMonitor(value => {
    state = value;
    if (value !== 'online' && value !== 'checking') clearDetails();
  });
  function select(next: FeatureContext) {
    clearDetails();
    selected = next;
    monitor.select(next.api, next.serverId, next.signal);
  }
  function recheck() { if (mounted && selected) select(selected); }
  $: if (mounted && context !== selected) select(context);
  async function showDetails() {
    if (!selected || selected.signal.aborted || inspecting || state !== 'online') return;
    const session = selected;
    const request = new AbortController();
    detailRequest = request;
    inspecting = true;
    details = null;
    const timeout = setTimeout(() => request.abort(), 17000);
    try {
      const result = await inspectConnection(session.api, session.serverId,
        AbortSignal.any([session.signal, request.signal]));
      if (!mounted || detailRequest !== request || selected !== session || session.signal.aborted) return;
      if (request.signal.aborted) {
        details = { state: 'unavailable', responseMs: null, path: null };
      } else {
        details = result;
        if (result.state === 'identityMismatch' || result.state === 'unauthorized') {
          monitor.stop();
          state = result.state;
        }
      }
    } finally {
      clearTimeout(timeout);
      if (detailRequest === request) {
        detailRequest = null;
        inspecting = false;
      }
    }
  }
  onMount(() => {
    mounted = true;
    return () => { mounted = false; selected = null; clearDetails(); monitor.stop(); };
  });
</script>
<svelte:window on:online={recheck} on:offline={recheck} />
<section aria-label="Server connection">
  <h2>Connection</h2>
  <p role="status" aria-live="polite">{labels[state]}</p>
  <button type="button" on:click={recheck} disabled={context.signal.aborted}>Check connection</button>
  <button type="button" on:click={showDetails}
    disabled={context.signal.aborted || state !== 'online' || inspecting}>
    {inspecting ? 'Checking path…' : 'Check network path'}
  </button>
  {#if details}
    <div role="status" aria-live="polite">
      {#if details.state === 'online'}
        <p>{details.path ? pathLabels[details.path.path] : 'Path information unavailable'}</p>
        {#if details.responseMs !== null}<p>Gateway response: {details.responseMs} ms (includes TLS and server processing)</p>{/if}
        {#if details.path}<p>Server observation: {new Date(details.path.observedAt).toLocaleTimeString()}</p>{/if}
      {:else}
        <p>{labels[details.state]}</p>
      {/if}
    </div>
  {/if}
  <p>Path observations can change. Neither a direct path nor a short response time guarantees streaming bandwidth.</p>
  <p>Use a separately trusted HTTPS address to switch web servers. Browser TLS validation cannot be replaced by a QR fingerprint.</p>
</section>
