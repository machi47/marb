<script lang="ts">
  import { onMount, tick } from 'svelte';
  import type { FeatureContext } from '$lib/api/types';
  import { boundedBlob, decodeImportPage, decodeImportResult, decodeItem, decodeItems, decodeJob, decodeLibraries, decodePlayback, importPath, importsPath, itemPath, libraryPath } from './media';
  import type { ImportJob, MediaActions, MediaItem, MediaLibrary, MediaTrack, PlaybackPlan } from './media';
  export let context: FeatureContext;
  export let actions: MediaActions | undefined = undefined;
  const maxBlob = 128 * 1024 * 1024;
  let libraries: MediaLibrary[] = [], library: MediaLibrary | null = null, items: MediaItem[] = [], cursor: string | null = null;
  let selected: MediaItem | null = null, plan: PlaybackPlan | null = null, player: HTMLVideoElement;
  let mediaBusy = false, error = '', empty = false, playerError = '', playerBusy = false;
  let blobUrl = '', subtitleUrl = '', destroyHls: (() => void) | undefined, playAbort: AbortController | null = null;
  let progressBusy = false, lastReport = 0, seekTo = 0, audioIndex: number | null = null, useHls = false;
  let sourceUrl = '', maxMiB = 256, sourceHash = '', consent = false, job: ImportJob | null = null, importError = '', importBusy = false;
  let idempotencyKey = '', lastImportBody = '';
  let jobs: ImportJob[] = [], jobCursor: string | null = null, checkingAccess = false;
  let poll: ReturnType<typeof setInterval> | undefined, progressTimer: ReturnType<typeof setInterval> | undefined;
  let closed = false;
  const stopPlayer = () => {
    playAbort?.abort(); playAbort = null; destroyHls?.(); destroyHls = undefined;
    if (player) { player.pause(); player.removeAttribute('src'); player.load(); }
    if (blobUrl) URL.revokeObjectURL(blobUrl);
    if (subtitleUrl) URL.revokeObjectURL(subtitleUrl);
    blobUrl = ''; subtitleUrl = ''; plan = null;
  };
  const cleanup = () => {
    closed = true; stopPlayer(); clearInterval(poll); clearInterval(progressTimer);
    libraries = []; items = []; selected = null; job = null; jobs = []; jobCursor = null;
    sourceUrl = ''; sourceHash = ''; consent = false; idempotencyKey = ''; lastImportBody = '';
  };
  onMount(() => {
    context.signal.addEventListener('abort', cleanup, { once: true });
    void loadLibraries(); void loadImports();
    poll = setInterval(() => { if (job && ['queued','running'].includes(job.state)) void refreshJob(); }, 2500);
    progressTimer = setInterval(() => { if (player && plan) void checkAccess(); }, 15000);
    return () => { context.signal.removeEventListener('abort', cleanup); cleanup(); };
  });
  async function loadLibraries() {
    mediaBusy = true; error = ''; empty = false;
    try { const result = decodeLibraries(await context.api.get('/api/v1/media/libraries', context.signal)); if (!closed) { libraries = result; empty = !result.length; } }
    catch { if (!closed) error = 'Media libraries could not be loaded. Check access and provider configuration.'; }
    finally { mediaBusy = false; }
  }
  async function openLibrary(value: MediaLibrary, more = false) {
    if (mediaBusy || closed) return;
    if (!more) { stopPlayer(); selected = null; library = value; items = []; cursor = null; }
    mediaBusy = true; error = '';
    try {
      const page = decodeItems(await context.api.get(libraryPath(value.id, more ? cursor : null), context.signal));
      if (!closed) { items = more ? [...items, ...page.items] : page.items; cursor = page.nextCursor; }
    } catch { if (!closed) error = 'Library items could not be loaded.'; }
    finally { mediaBusy = false; }
  }
  async function play(item: MediaItem, track: number | null = null, start?: number) {
    if (!actions || closed || playerBusy) return;
    stopPlayer(); selected = item; playerBusy = true; playerError = ''; audioIndex = track;
    const abort = new AbortController(); playAbort = abort;
    seekTo = start ?? item.resumeTicks / 10_000_000;
    try {
      const result = decodePlayback(await actions.json('POST', itemPath(item.id) + '/playback',
        { maxBitrate: 12000000, startTicks: 0, audioIndex: track, hls: !!actions.mountHls, preferHls: !!actions.mountHls && useHls }, abort.signal), item.id);
      if (abort.signal.aborted || closed) return;
      plan = result; await tick(); abort.signal.throwIfAborted();
      if (result.mode === 'hls') {
        if (!actions.mountHls) throw new Error('HLS unavailable');
        destroyHls = actions.mountHls(player, result.url, abort.signal, () => { playerError = 'Streaming stopped.'; });
      } else {
        const blob = await boundedBlob(await actions.fetch(result.url, abort.signal), maxBlob, abort.signal);
        abort.signal.throwIfAborted();
        decodeItem(await context.api.get(itemPath(item.id), abort.signal));
        abort.signal.throwIfAborted(); blobUrl = URL.createObjectURL(blob); player.src = blobUrl;
      }
      lastReport = 0;
    } catch { if (!abort.signal.aborted && !closed) { playerError = 'Playback unavailable. Try a supported HLS profile or the native app for larger direct-play files.'; stopPlayer(); } }
    finally { playerBusy = false; }
  }
  function resumePosition() {
    if (player && seekTo > 0 && Number.isFinite(player.duration)) player.currentTime = Math.min(seekTo, player.duration);
    seekTo = 0;
  }
  async function checkAccess() {
    if (checkingAccess || !selected || !plan || !playAbort || closed) return;
    const signal = playAbort.signal, id = selected.id;
    checkingAccess = true;
    try {
      decodeItem(await context.api.get(itemPath(id), signal));
      signal.throwIfAborted();
      if (player && !player.paused) await report();
    } catch {
      if (!signal.aborted && !closed && playAbort?.signal === signal) {
        stopPlayer(); playerError = 'Playback stopped because current access could not be verified.';
      }
    } finally { checkingAccess = false; }
  }
  async function report() {
    if (!actions || !plan || !player || !playAbort || progressBusy || closed || !Number.isFinite(player.currentTime)) return;
    const p = plan, signal = playAbort.signal;
    const now = Math.round(player.currentTime * 10_000_000);
    if (now < 0 || now === lastReport || !Number.isSafeInteger(now)) return;
    progressBusy = true;
    try { await actions.json('PUT', p.progressUrl, { positionTicks: Math.min(now, p.durationTicks ?? now) }, signal); if (!signal.aborted && plan === p) lastReport = now; }
    catch { /* progress not confirmed; next tick retries while session is valid */ }
    finally { progressBusy = false; }
  }
  async function subtitles(track: MediaTrack | null) {
    if (subtitleUrl) URL.revokeObjectURL(subtitleUrl);
    subtitleUrl = '';
    if (!track?.subtitleUrl || !actions || !playAbort) return;
    const signal = playAbort.signal;
    try {
      const blob = await boundedBlob(await actions.fetch(track.subtitleUrl, signal), 2 * 1024 * 1024, signal);
      signal.throwIfAborted(); subtitleUrl = URL.createObjectURL(blob);
    } catch { if (!signal.aborted) playerError = 'Subtitle track could not be loaded.'; }
  }
  async function saveFile(path: string, filename: string, expectedHash?: string, expectedBytes?: number, etag?: string) {
    if (!actions) return;
    if (expectedBytes !== undefined && expectedBytes > maxBlob) throw new Error('Browser limit');
    const response = await actions.fetch(path, context.signal);
    if (etag !== undefined && response.headers.get('etag') !== etag) {
      await response.body?.cancel(); throw new Error('Import version changed');
    }
    const blob = await boundedBlob(response, expectedBytes ?? maxBlob, context.signal);
    if (expectedBytes !== undefined && blob.size !== expectedBytes) throw new Error('Import length mismatch');
    if (expectedHash) {
      const digest = await crypto.subtle.digest('SHA-256', await blob.arrayBuffer());
      const hex = [...new Uint8Array(digest)].map(b => b.toString(16).padStart(2, '0')).join('');
      if (hex !== expectedHash.toLowerCase()) throw new Error('Hash mismatch');
    }
    context.signal.throwIfAborted();
    const url = URL.createObjectURL(blob);
    try { const a = document.createElement('a'); a.href = url; a.download = filename; a.click(); }
    finally { setTimeout(() => URL.revokeObjectURL(url), 1000); }
  }
  async function saveMedia(item: MediaItem) {
    playerError = '';
    if (!actions?.supportsOriginalDownloads) return;
    try { await saveFile(itemPath(item.id) + '/download', 'media-download'); }
    catch { if (!closed) playerError = 'Download unavailable or too large for this browser. Use the native app for larger files.'; }
  }
  function recordJob(value: ImportJob) {
    jobs = [value, ...jobs.filter(j => j.id !== value.id)];
    job = value;
  }
  async function loadImports(more = false) {
    if (closed || importBusy) return;
    importBusy = true;
    try {
      const page = decodeImportPage(await context.api.get(importsPath(more ? jobCursor : null), context.signal), context.userId);
      if (!closed) {
        const merged = new Map((more ? jobs : []).map(j => [j.id, j]));
        for (const value of page.items) merged.set(value.id, value);
        jobs = [...merged.values()]; jobCursor = page.nextCursor; importError = '';
      }
    } catch { if (!closed) importError = 'Import history unavailable.'; }
    finally { importBusy = false; }
  }
  async function submitImport() {
    if (!actions || !consent || importBusy || closed) return;
    importBusy = true; importError = '';
    try {
      if (!Number.isSafeInteger(maxMiB) || maxMiB < 1 || maxMiB > 8192) throw new Error('Size');
      const body = { url: sourceUrl.trim(), maxBytes: maxMiB * 1024 * 1024, format: 'original', destination: 'personal-media', expectedSha256: sourceHash.trim() || null, authorizedSource: true };
      const encoded = JSON.stringify(body);
      if (!idempotencyKey || lastImportBody !== encoded) idempotencyKey = crypto.randomUUID();
      lastImportBody = encoded;
      const value = decodeJob(await actions.json('POST', '/api/v1/imports', body, context.signal, {'Idempotency-Key': idempotencyKey}), context.userId);
      if (closed) return;
      recordJob(value);
      sourceUrl = ''; sourceHash = ''; consent = false; idempotencyKey = ''; lastImportBody = '';
    } catch { if (!closed) importError = 'Import was not accepted. Check the source, permissions, quota, and connection.'; }
    finally { importBusy = false; }
  }
  async function refreshJob() {
    if (!job || importBusy || closed) return;
    importBusy = true;
    const id = job.id;
    try { const result = decodeJob(await context.api.get(importPath(id), context.signal), context.userId, id); if (!closed && job?.id === id) recordJob(result); }
    catch { if (!closed) importError = 'Job status is unavailable.'; }
    finally { importBusy = false; }
  }
  async function cancelJob() {
    if (!job || !actions || importBusy) return;
    importBusy = true;
    const id = job.id;
    try { const value = decodeJob(await actions.json('POST', importPath(id) + '/cancel', {}, context.signal), context.userId, id); if (!closed && job?.id === id) recordJob(value); }
    catch { if (!closed) importError = 'Cancellation not confirmed.'; }
    finally { importBusy = false; }
  }
  async function downloadImport() {
    if (!job || job.state !== 'succeeded' || importBusy) return;
    importBusy = true;
    try {
      const result = decodeImportResult(await context.api.get(importPath(job.id) + '/result', context.signal), job.id);
      await saveFile(result.downloadUrl, result.fileName, result.sha256, result.bytes, result.etag);
    } catch { if (!closed) importError = 'Verified download unavailable or exceeds the browser limit.'; }
    finally { importBusy = false; }
  }
</script>

<section class="media-feature" aria-label="Media">
  <header><div><h2>Media</h2><p>Personal and household libraries</p></div><button on:click={loadLibraries} disabled={mediaBusy}>Refresh</button></header>
  {#if !actions}<p class="notice">Browsing is available when authorized. Playback, downloads and imports require the authenticated player transport.</p>{/if}
  {#if error}<p role="alert">{error}</p>{/if}
  {#if mediaBusy}<p role="status">Loading…</p>{/if}
  {#if empty}<p>No accessible media libraries.</p>{/if}
  <nav aria-label="Media libraries">
    {#each libraries as lib (lib.id)}
      <button aria-pressed={library?.id === lib.id} on:click={() => openLibrary(lib)} disabled={mediaBusy}>{lib.name}<small>{lib.scope === 'PrivateUser' ? 'Private' : 'Household'}</small></button>
    {/each}
  </nav>
  {#if library}
    <h3>{library.name}</h3>
    {#if !items.length && !mediaBusy}<p>No media in this library.</p>{/if}
    <div class="items">
      {#each items as item, i (item.id + i)}
        <article><div><strong>{item.name}</strong><small>{item.type}{item.year ? ' · ' + item.year : ''}{item.resumeTicks > 0 ? ' · Resume available' : ''}</small></div>
          <button on:click={() => play(item)} disabled={!actions || playerBusy}>Play</button>
          <button on:click={() => saveMedia(item)} disabled={!actions?.supportsOriginalDownloads}>Save</button>
        </article>
      {/each}
    </div>
    {#if cursor}<button on:click={() => openLibrary(library!, true)} disabled={mediaBusy}>Load more</button>{/if}
  {/if}
  <label><input type="checkbox" bind:checked={useHls} disabled={!actions?.mountHls}/> Prefer streaming HLS (if enabled by host)</label>
  {#if !actions?.supportsOriginalDownloads}<p class="notice">Original library downloads require the reviewed shell download route. Verified import exports are separate.</p>{/if}
  {#if selected}
    <section aria-label="Media player">
      <h3>{selected.name}</h3>{#if selected.overview}<p>{selected.overview}</p>{/if}
      {#if playerBusy}<p role="status">Preparing playback…</p>{/if}
      {#if plan}
        <video bind:this={player} controls playsinline on:loadedmetadata={resumePosition} on:pause={report} on:ended={report} on:error={() => {playerError = 'Player could not decode the media.';}}>
          {#if subtitleUrl}<track kind="subtitles" label="Selected subtitle" srclang="und" src={subtitleUrl} default />{/if}
        </video>
        <p>{plan.mode === 'direct' ? 'Direct play · bounded browser memory' : 'Negotiated HLS'}</p>
        {#if actions?.mountHls && plan.tracks.some(t => t.type === 'Audio')}
          <label>Audio track <select value={audioIndex ?? -1} on:change={(e) => { const v = Number(e.currentTarget.value); void play(selected!, v < 0 ? null : v, player.currentTime); }}>
            <option value={-1}>Default</option>{#each plan.tracks.filter(t => t.type === 'Audio') as track}<option value={track.index}>{track.name ?? track.language ?? track.codec ?? 'Audio ' + track.index}</option>{/each}
          </select></label>
        {/if}
        {#if plan.tracks.some(t => t.subtitleUrl)}
          <label>Subtitles <select on:change={(e) => subtitles(plan?.tracks.find(t => t.index === Number(e.currentTarget.value)) ?? null)}>
            <option value={-1}>Off</option>{#each plan.tracks.filter(t => t.subtitleUrl) as track}<option value={track.index}>{track.name ?? track.language ?? 'Subtitle ' + track.index}</option>{/each}
          </select></label>
        {/if}
        <button on:click={async () => { await report(); stopPlayer(); }}>Close player</button>
      {/if}
      {#if playerError}<p role="alert">{playerError}</p>{/if}
    </section>
  {/if}
  <section aria-label="URL imports">
    <h3>Import media from a URL</h3><p>Original media file · private library destination · HTTPS public sources only by default.</p>
    <form on:submit|preventDefault={submitImport}>
      <label>Authorized media URL <input type="url" bind:value={sourceUrl} required maxlength="4096" disabled={!actions}/></label>
      <label>Maximum download (MiB) <input type="number" min="1" max="8192" bind:value={maxMiB} disabled={!actions}/></label>
      <label>Expected SHA-256 (optional) <input bind:value={sourceHash} maxlength="64" disabled={!actions}/></label>
      <label><input type="checkbox" bind:checked={consent} disabled={!actions}/> I am authorized to download this source.</label>
      <button type="submit" disabled={!actions || !consent || importBusy}>Import original</button>
    </form>
    <header><h4>Import history</h4><button on:click={() => loadImports()} disabled={importBusy}>Refresh</button></header>
    {#each jobs as entry (entry.id)}
      <button aria-pressed={job?.id === entry.id} on:click={() => { job = entry; }} disabled={importBusy}>Import {entry.id.slice(0,8)} · {entry.state}</button>
    {/each}
    {#if jobCursor}<button on:click={() => loadImports(true)} disabled={importBusy}>More imports</button>{/if}
    {#if job}
      <p role="status">Import: {job.state}{job.progress !== null ? ' · ' + Math.round(job.progress * 100) + '%' : ''}</p>
      {#if job.safeErrorCode}<p>{job.safeErrorCode}</p>{/if}
      {#if ['queued','running'].includes(job.state)}<button on:click={cancelJob} disabled={importBusy || !actions}>Cancel</button>{/if}
      {#if job.state === 'succeeded'}<button on:click={downloadImport} disabled={importBusy || !actions}>Save verified original</button>{/if}
      {#if ['failed','cancelled'].includes(job.state)}<p>To retry, submit the authorized source again.</p>{/if}
    {/if}
    {#if importError}<p role="alert">{importError}</p>{/if}
    <p class="notice">Browser saves are limited to 128 MiB. Persistent offline caching and casting are not yet qualified.</p>
  </section>
</section>
<style>
  .media-feature{display:grid;gap:1rem;max-width:70rem}header,article,nav{display:flex;align-items:center;gap:.7rem;flex-wrap:wrap}header{justify-content:space-between}h2,h3,p{margin:.3rem 0}nav button{text-align:left}small{display:block;opacity:.75}.items{display:grid;gap:.5rem}article{padding:.75rem;border:1px solid currentColor;border-radius:.6rem}article>div{flex:1;min-width:12rem}section{min-width:0}video{width:100%;max-height:65vh;background:#121212;border-radius:.6rem}form{display:grid;gap:.7rem;max-width:35rem}label{display:flex;gap:.5rem;align-items:center;flex-wrap:wrap}input:not([type=checkbox]),select{min-width:10rem;max-width:100%;padding:.45rem}button{padding:.55rem .8rem;cursor:pointer}button:disabled{opacity:.55;cursor:not-allowed}.notice{font-size:.9rem;opacity:.8}
</style>
