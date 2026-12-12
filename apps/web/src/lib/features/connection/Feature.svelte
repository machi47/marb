<script lang="ts">
  import { onMount } from 'svelte';
  import type { FeatureContext } from '$lib/api/types';
  import { ConnectionMonitor, type ConnectionState } from './connection';
  export let context: FeatureContext;
  let state: ConnectionState = 'checking';
  const monitor = new ConnectionMonitor(value => state = value);
  const labels: Record<ConnectionState, string> = {
    checking: 'Checking connection…', online: 'Connected to this server',
    offline: 'Server unreachable — reconnecting', unauthorized: 'Session expired or access revoked',
    unavailable: 'Connection information is unavailable', identityMismatch: 'Unexpected server identity — stopped',
  };
  let mounted = false;
  function select() { monitor.select(context.api, context.serverId, context.signal); }
  $: if (mounted && context) select();
  onMount(() => { mounted = true; select(); return () => { mounted = false; monitor.stop(); }; });
</script>
<svelte:window on:online={select} on:offline={select} />
<section aria-label="Server connection">
  <h2>Connection</h2>
  <p role="status" aria-live="polite">{labels[state]}</p>
  <button type="button" on:click={select} disabled={context.signal.aborted}>Check connection</button>
  <p>Remote access may use a relay. Available bandwidth varies; the connection check does not guarantee streaming speed.</p>
  <p>Use a separately trusted HTTPS address to switch web servers. Browser TLS validation cannot be replaced by a QR fingerprint.</p>
</section>
