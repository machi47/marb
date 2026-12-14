<script lang="ts">
  import type { FeatureContext } from '$lib/api/types';
  import { decodeProtection, protectionLabel, protectionReason, protectionRoutes, type ProtectionKind, type ProtectionReport } from './status';
  let { context }: { context: FeatureContext } = $props();
  type Panel = {kind:'loading'} | {kind:'ready'; report:ProtectionReport} | {kind:'error'};
  let backup: Panel = $state({kind:'loading'});
  let replication: Panel = $state({kind:'loading'});
  let active: AbortController | undefined;
  let generation = 0;
  const panels = [{key:'backup', title:'Local backup'}, {key:'replication', title:'Household replication'}] as const;
  function assign(kind: ProtectionKind, panel: Panel) { if (kind === 'backup') backup = panel; else replication = panel; }
  async function refresh(current: FeatureContext) {
    active?.abort();
    const controller = new AbortController(); active = controller;
    const seq = ++generation;
    const abort = () => controller.abort();
    current.signal.addEventListener('abort', abort, {once:true});
    if (current.signal.aborted) controller.abort();
    backup = {kind:'loading'}; replication = {kind:'loading'};
    try {
      await Promise.all(panels.map(async ({key}) => {
        try {
          const report = decodeProtection(await current.api.get(protectionRoutes[key],controller.signal));
          if (!controller.signal.aborted && seq === generation) assign(key,{kind:'ready',report});
        } catch {
          if (!controller.signal.aborted && seq === generation) assign(key,{kind:'error'});
        }
      }));
    } finally { current.signal.removeEventListener('abort',abort); }
  }
  $effect(() => {
    const current = context;
    void refresh(current);
    return () => { generation++; active?.abort(); };
  });
  const date = (value: string | null) => value ? new Date(value).toLocaleString() : 'Not verified';
</script>
<section aria-label="Protection">
  <header>
    <h2>Protection</h2>
    <button onclick={() => void refresh(context)} disabled={backup.kind === 'loading' && replication.kind === 'loading'}>Refresh status</button>
  </header>
  <p>Protection reports are read-only. A verified export is not proof that the complete server can be recovered.</p>
  {#each panels as panel (panel.key)}
    {@const view = panel.key === 'backup' ? backup : replication}
    <article aria-live="polite" aria-busy={view.kind === 'loading'}>
      <h3>{panel.title}</h3>
      {#if view.kind === 'loading'}<p>Loading status…</p>
      {:else if view.kind === 'error'}<p>Cannot read status. Check your connection, administrator permission and server setup.</p>
      {:else}
        <strong>{protectionLabel(view.report.state)}</strong>
        {#if view.report.isStale}<p>Fresh protection is not established.</p>{/if}
        {#if protectionReason(view.report.reason)}<p>{protectionReason(view.report.reason)}</p>{/if}
        <dl><dt>Last verified restoration</dt><dd>{date(view.report.lastVerifiedAt)}</dd><dt>Data captured</dt><dd>{date(view.report.capturedAt)}</dd><dt>Last report</dt><dd>{date(view.report.updatedAt)}</dd></dl>
      {/if}
      {#if panel.key === 'replication'}<p>Receiver immutability, capacity and revocation are not qualified.</p>{/if}
    </article>
  {/each}
</section>
<style>
  header { display:flex; align-items:center; justify-content:space-between; gap:1rem; flex-wrap:wrap; }
  article { border:1px solid currentColor; border-radius:.75rem; padding:1rem; margin-block:1rem; }
  dl { display:grid; grid-template-columns:minmax(0,1fr) minmax(0,1fr); gap:.5rem 1rem; }
  dt { font-weight:600; } dd { margin:0; overflow-wrap:anywhere; }
</style>
