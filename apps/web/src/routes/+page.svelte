<script lang="ts">
  import { onMount, tick } from 'svelte';
  import { Dashboard, type DashboardState } from '$lib/shell/dashboard';
  import { navigation, routeFromHash, type RouteId } from '$lib/shell/navigation';
  import { features, featureState, propsForFeature, pairingAdminFor, type FeatureId } from '$lib/shell/features';
  import HostPanel from '$lib/shell/HostPanel.svelte';
  import DevicePanel from '$lib/shell/DevicePanel.svelte';
  import PairingPanel from '$lib/shell/PairingPanel.svelte';
  import { BrowserSession, secureWebOrigin } from '$lib/api/identity';
  import { GatewayError } from '$lib/api/transport';
  import { formatBytes, type StorageScope } from '$lib/api/storage';
  import '../theme.css';

  let route:RouteId='home';
  let theme:'system'|'light'|'dark'='system';
  let offline=false;
  let mounted=false;
  let signedIn=false, busy=false, authMessage='', username='', password='';
  const session=new BrowserSession();
  let main:HTMLElement;
  let state:DashboardState={server:{kind:'idle'},storage:{kind:'idle'},jobs:{kind:'idle'},user:null,users:{kind:'idle'},scope:'PrivateUser',nextCursor:null,moreLoading:false,moreError:null,locked:true};
  const dashboard=new Dashboard(value=>state=value,()=>session.client(),()=>{session.clear();signedIn=false;authMessage='Session ended. Sign in again.';});
  $: server=state.server.kind==='ready'?state.server.data:null;
  $: featureId=(route==='photos'?'photos':route==='drive'?'files':route==='media'?'media':null) as FeatureId|null;
  $: feature=featureId?features[featureId]:undefined;
  $: context=state.server.kind==='ready'&&state.user?dashboard.context:null;
  $: pairingAdmin=context?pairingAdminFor(context):null;
  $: heading=navigation.find(item=>item.id===route)?.label??'Home';
  const settings: {id:FeatureId,label:string,description:string}[]=[
    {id:'identity',label:'Household and accounts',description:'Family users, invitations, permissions and quotas'},
    {id:'compression',label:'Compression',description:'Originals, optimized copies and storage preferences'},
    {id:'backups',label:'Protection',description:'Backup verification, recovery and replication'},
    {id:'networking',label:'Devices and connections',description:'Pairing, trusted servers and device revocation'}
  ];
  function updateRoute(){
    const next=routeFromHash(location.hash);
    if(next&&next!==route){route=next;void tick().then(()=>main?.focus());}
  }
  function setTheme(value:typeof theme){theme=value;try{localStorage.setItem('marb.theme',value)}catch{}}
  function updateOffline(){offline=!navigator.onLine;if(offline){lock();authMessage='Offline. Private information was cleared. Sign in again when connected.';}}
  function lock(){session.clear();signedIn=false;dashboard.lock();password='';}
  function safeMessage(error:unknown){return error instanceof GatewayError?error.message:'Unable to validate the gateway response.';}
  async function refresh(scope:StorageScope=state.scope){if(offline||!signedIn||busy)return;busy=true;try{await session.ensureFresh();await dashboard.refresh(scope);}catch(e){lock();authMessage=safeMessage(e);}finally{busy=false;}}
  async function signIn(event:SubmitEvent){event.preventDefault();if(busy||offline)return;authMessage='';if(!secureWebOrigin(location.origin)){authMessage='Use your trusted HTTPS Marb address before signing in.';password='';return;}busy=true;const secret=password;password='';try{await session.signIn(username,secret);signedIn=true;await dashboard.refresh('PrivateUser');}catch(e){lock();authMessage=safeMessage(e);}finally{busy=false;}}
  async function signOut(){if(busy)return;busy=true;authMessage='';dashboard.lock();try{await session.logout();authMessage='Signed out. Server confirmed session revocation.';}catch{authMessage='Local credentials cleared. Server revocation could not be confirmed; revoke this device from a trusted session.';}finally{lock();busy=false;}}
  onMount(()=>{
    mounted=true;
    const saved=(()=>{try{return localStorage.getItem('marb.theme')}catch{return null}})();
    if(saved==='light'||saved==='dark'||saved==='system')theme=saved;
    updateRoute();updateOffline();
    const hide=()=>lock();
    const checkExpiry=()=>{const expiry=session.accessExpiresAt;if(signedIn&&expiry!==null&&expiry<=Date.now()){lock();authMessage='Session expired. Sign in again.';}};
    const expiryTimer=setInterval(checkExpiry,5000);
    document.addEventListener('visibilitychange',checkExpiry);
    window.addEventListener('focus',checkExpiry);
    const online=()=>{offline=false;};
    window.addEventListener('hashchange',updateRoute);
    window.addEventListener('offline',updateOffline);
    window.addEventListener('online',online);
    window.addEventListener('pagehide',hide);
    // No persisted credentials or automatic ambient-cookie sign-in.
    return ()=>{clearInterval(expiryTimer);document.removeEventListener('visibilitychange',checkExpiry);window.removeEventListener('focus',checkExpiry);lock();window.removeEventListener('hashchange',updateRoute);window.removeEventListener('offline',updateOffline);window.removeEventListener('online',online);window.removeEventListener('pagehide',hide);};
  });
</script>
<svelte:head><title>{heading} · Marb</title><meta name="description" content="Your household cloud." /></svelte:head>
<div class="app" data-theme={theme}>
  <a class="skip" href="#main">Skip to content</a>
  <aside class="sidebar">
    <a class="brand" href="#home"><img src="/marb.svg" alt="" width="40" height="40"/><span>Marb<small>Your household cloud</small></span></a>
    <nav aria-label="Main navigation">
      {#each navigation as item}
        <a href={'#'+item.id} aria-current={route===item.id?'page':undefined}><span aria-hidden="true" class="nav-icon">{item.icon}</span>{item.label}</a>
      {/each}
    </nav>
    <div class="server-label"><span class="eyebrow">Connected server</span><strong>{server?.displayName??'Not connected'}</strong><a href="#settings">Connection settings</a></div>
  </aside>
  <div class="body">
    <header class="topbar"><div class="mobile-brand"><img src="/marb.svg" alt="" width="32" height="32"/><strong>Marb</strong></div><span class="status" role="status">{offline?'Offline':server?'Gateway authenticated':state.server.kind==='loading'?'Connecting…':'Not connected'}</span>
      <button onclick={()=>refresh()} disabled={offline||busy||!signedIn||state.server.kind==='loading'}>Refresh</button>
    </header>
    <main id="main" tabindex="-1" bind:this={main}>
      <div class="page-title"><div><span class="eyebrow">Your cloud</span><h1>{heading}</h1></div></div>
      {#if offline}<div class="notice" role="status">You are offline. Cached private content is not available. Reconnect, then refresh.</div>{/if}
      {#if state.server.kind==='error'}<div class="notice" role="alert">{state.server.message} <button onclick={()=>refresh()} disabled={offline||!signedIn||busy}>Retry</button></div>{/if}
      {#if state.server.kind==='loading'}<p role="status">Connecting to the gateway…</p>{/if}
      {#if authMessage}<p class="notice" role="status">{authMessage}</p>{/if}
      {#if !signedIn}
        <section class="panel signin"><h2>Sign in to Marb</h2><p>Use an existing account on this trusted HTTPS server. Setup and account invitations are administered by your household.</p>
          <form onsubmit={signIn}><label>Username<input required autocomplete="username" maxlength="64" bind:value={username}/></label><label>Password<input required type="password" autocomplete="current-password" maxlength="1024" bind:value={password}/></label><button type="submit" disabled={busy||offline}>{busy?'Signing in…':'Sign in'}</button></form>
          <p class="muted">Credentials stay in this browser tab’s memory. No password or token is stored by Marb in browser storage.</p>
        </section>
      {/if}
      {#if route==='home'}
        <section class="panel intro"><span class="eyebrow">Your household, your data</span><h2>{server?server.displayName:'Connect to your Marb server'}</h2>
          <p>{server?'Storage and service availability are reported by your gateway.':'Open Marb from your trusted server’s HTTPS address. An existing account is required.'}</p>
          {#if !server}<a class="action" href="#settings">Connection settings</a>{/if}
        </section>
        <section aria-labelledby="storage-title">
          <div class="section-title"><h2 id="storage-title">Storage</h2>
            <label>Scope <select value={state.scope} onchange={e=>refresh(e.currentTarget.value as StorageScope)} disabled={!server||offline}><option value="PrivateUser">Personal</option><option value="HouseholdLibrary">Household</option></select></label>
          </div>
          {#if state.storage.kind==='ready'}
            {@const data=state.storage.data}
            <div class="cards"><article class="panel metric"><span>Catalog logical usage</span><strong>{formatBytes(data.logicalBytes)}</strong><small>{data.assetCount} catalogued assets</small></article>
              <article class="panel metric"><span>Scope quota</span><strong>{data.quota?.limitBytes==null?'Not reported':formatBytes(data.quota.limitBytes)}</strong><small>{data.enforcementAvailable?'Enforcement reported available':'Enforcement not available'}</small></article>
              <article class="panel metric"><span>Physical free space</span><strong>{data.quota?.physicalFreeBytes==null?'Not reported':formatBytes(data.quota.physicalFreeBytes)}</strong><small>Not equivalent to logical quota</small></article></div>
            {#if data.quota}<div class="panel"><h3>Storage accounting</h3><dl class="details"><dt>Originals</dt><dd>{formatBytes(data.quota.originalBytes)}</dd><dt>Derivatives</dt><dd>{formatBytes(data.quota.derivativeBytes)}</dd><dt>Temporary</dt><dd>{formatBytes(data.quota.temporaryBytes)}</dd><dt>Reserved</dt><dd>{formatBytes(data.quota.reservedBytes)}</dd></dl></div>{/if}
          {:else if state.storage.kind==='error'}<p class="notice" role="alert">{state.storage.message}</p>
          {:else}<p role="status">{state.storage.kind==='loading'?'Loading storage…':'Storage is unavailable until connected.'}</p>{/if}
        </section>
        <section aria-labelledby="features-title"><h2 id="features-title">Your services</h2>
          <div class="cards">{#each navigation.filter(n=>'capability' in n) as item}
            <a class="panel tile" href={'#'+item.id}><strong>{item.label}</strong><span>{server?featureState(server.capabilities,item.capability as FeatureId):'unavailable'}</span></a>
          {/each}</div>
        </section>
      {:else if route==='transfers'}
        <section class="panel"><div class="section-title"><h2>Gateway jobs</h2><label>Scope <select value={state.scope} onchange={e=>refresh(e.currentTarget.value as StorageScope)} disabled={!server||offline}><option value="PrivateUser">Personal</option><option value="HouseholdLibrary">Household</option></select></label></div>
          <p>Job status from the gateway. Device-local resumable uploads are not connected yet.</p>
          {#if state.jobs.kind==='loading'}<p role="status">Loading jobs…</p>
          {:else if state.jobs.kind==='error'}<p role="alert">{state.jobs.message}</p>
          {:else if state.jobs.kind==='ready'}
            {#if state.jobs.data.length===0}<p>No jobs in this scope.</p>{/if}
            <ul class="jobs">{#each state.jobs.data as job (job.id)}
              <li><div><strong>{job.type}</strong><small>{job.state} · Attempt {job.attempt}</small></div><div class="job-status">{#if job.progress!=null}<span>Reported progress: {job.progress}</span>{/if}{#if job.safeErrorCode}<small>{job.safeErrorCode}</small>{/if}</div></li>
            {/each}</ul>
            {#if state.nextCursor}<button onclick={()=>void dashboard.loadMore()} disabled={state.moreLoading}>{state.moreLoading?'Loading…':'Load more'}</button>{/if}
            {#if state.moreError}<p role="alert">{state.moreError}</p>{/if}
          {:else}<p>Connect to see your jobs.</p>{/if}
        </section>
      {:else if route==='settings'}
        <section class="panel"><h2>Appearance</h2><label>Theme <select value={theme} onchange={e=>setTheme(e.currentTarget.value as typeof theme)}><option value="system">System</option><option value="light">Light</option><option value="dark">Dark</option></select></label></section>
        <section class="panel"><h2>Connection and privacy</h2><p>Web access is scoped to the current trusted HTTPS origin. To use another server, open its Marb HTTPS address in a separate browser tab.</p>
          {#if mounted}<p class="break">{location.origin}</p>{/if}
          {#if state.user}<p>Signed in as <strong>{state.user.displayName}</strong> ({state.user.role}).</p>{/if}
          <p>Sign out revokes the current server session when the gateway confirms it. Lock clears local data and credentials without server revocation.</p>
          <div class="actions"><button onclick={signOut} disabled={!signedIn||busy||offline}>Sign out</button><button onclick={lock} disabled={!signedIn||busy}>Lock this view</button></div>
        </section>
        {#if state.user?.role==='admin'}<section class="panel"><h2>Household members</h2><p>Read-only list authorized by the gateway.</p>
          {#if state.users.kind==='loading'}<p role="status">Loading members…</p>{:else if state.users.kind==='error'}<p role="alert">{state.users.message}</p>{:else if state.users.kind==='ready'}{#if state.users.data.length===0}<p>No members returned.</p>{/if}<ul class="jobs">{#each state.users.data as user (user.userId)}<li><div><strong>{user.displayName}</strong><small>{user.username}</small></div><span>{user.role} · {user.disabled?'Disabled':'Enabled'}</span></li>{/each}</ul>{/if}
        </section>{/if}
        {#if pairingAdmin && context && server && ['available','degraded'].includes(featureState(server.capabilities,'networking'))}
          {#key context}<section class="panel"><PairingPanel controller={pairingAdmin} signal={context.signal}/></section>{/key}
        {/if}
        {#if context && server && ['available','degraded'].includes(featureState(server.capabilities,'networking'))}
          {#key context}<section class="panel"><DevicePanel {context}/></section>{/key}
        {/if}
        {#if context && server && state.user?.role==='admin' && ['available','degraded'].includes(featureState(server.capabilities,'host'))}
          {#key context}<section class="panel"><HostPanel {context}/></section>{/key}
        {:else}<section class="panel"><h2>Host and workload profiles</h2><p>{state.user?.role==='admin'?'Host control is unavailable on this server.':'A verified household administrator session is required.'}</p></section>{/if}
        {#each settings as item}
          {@const component=features[item.id]}
          <section class="panel"><div class="section-title"><h2>{item.label}</h2><span class="status">{server?featureState(server.capabilities,item.id):'unavailable'}</span></div><p>{item.description}</p>
            {#if component && context && server && ['available','degraded'].includes(featureState(server.capabilities,item.id))}
              {#key context}<svelte:component this={component} {...propsForFeature(item.id,context)}/>{/key}
            {:else}<p class="muted">This experience is not connected. No changes can be made here.</p>{/if}
          </section>
        {/each}
      {:else if featureId}
        {#if route==='drive' && feature && context}<p class="muted">Browser uploads and exports are limited to 128 MiB. To resume an interrupted upload, reselect the same file in the same folder before ending this session. Server-side verification is required.</p>{/if}
        {#if feature && context && server && ['available','degraded'].includes(featureState(server.capabilities,featureId))}
          {#key context}<svelte:component this={feature} {...propsForFeature(featureId!,context)}/>{/key}
        {:else}<section class="panel"><h2>{heading} is not available in this client yet</h2><p>Gateway capability: {server?featureState(server.capabilities,featureId):'unavailable'}. A verified session and registered feature interface are required.</p><button onclick={()=>refresh()} disabled={offline||!signedIn||busy}>Check availability</button></section>{/if}
      {/if}
    </main>
  </div>
</div>
