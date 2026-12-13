export type ConnectionState = 'checking' | 'online' | 'offline' | 'unauthorized' | 'unavailable' | 'identityMismatch';
export interface NetworkIdentity { serverId: string; origin: string; fingerprint: string }
export interface Reader { get(path: string, signal?: AbortSignal): Promise<unknown> }
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const hex = /^[0-9a-f]{64}$/i;
function object(raw: unknown): Record<string, unknown> {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) throw new Error('Invalid gateway response');
  return raw as Record<string, unknown>;
}
function string(raw: unknown): string {
  if (typeof raw !== 'string') throw new Error('Invalid gateway response');
  return raw;
}
export function id(raw: unknown): string {
  const value = string(raw).toLowerCase();
  if (!uuid.test(value) || value === '00000000-0000-0000-0000-000000000000') throw new Error('Invalid identity');
  return value;
}
function pin(raw: unknown): string {
  const value = string(raw).toLowerCase();
  if (!hex.test(value)) throw new Error('Invalid fingerprint');
  return value;
}
export function origin(raw: unknown): string {
  const value = string(raw);
  if (value.length > 512 || /[\x00-\x20\\]/.test(value)) throw new Error('Invalid HTTPS origin');
  const url = new URL(value);
  if (url.protocol !== 'https:' || url.username || url.password || url.pathname !== '/' || url.search || url.hash) throw new Error('Invalid HTTPS origin');
  return url.origin;
}
export function decodeNetwork(raw: unknown): NetworkIdentity {
  const v = object(raw);
  return { serverId: id(v.serverId), origin: origin(v.origin), fingerprint: pin(v.fingerprint) };
}
// Browser TLS is authoritative. The fingerprint returned in JSON is informational,
// NOT a browser TLS pin. Never send credentials to the returned origin.
export async function probe(reader: Reader, expectedServer: string, signal?: AbortSignal): Promise<ConnectionState> {
  try {
    const raw = await reader.get('/api/v1/network', signal);
    if (signal?.aborted) return 'offline';
    const actual = decodeNetwork(raw);
    return actual.serverId === id(expectedServer) ? 'online' : 'identityMismatch';
  } catch (error) {
    const status = error && typeof error === 'object' && 'status' in error ? error.status : undefined;
    if (status === 401 || status === 403) return 'unauthorized';
    if (status === 0 || signal?.aborted || error instanceof TypeError) return 'offline';
    return 'unavailable';
  }
}

export type NetworkPathKind = 'direct' | 'derp_relay' | 'peer_relay' | 'unknown';
export interface PathObservation {
  path: NetworkPathKind;
  observedAt: string;
}
export interface ConnectionInspection {
  state: ConnectionState;
  responseMs: number | null;
  path: PathObservation | null;
}
export function decodePath(raw: unknown): PathObservation {
  const v = object(raw), path = string(v.path), observedAt = string(v.observedAt);
  if (!['direct','derp_relay','peer_relay','unknown'].includes(path) ||
      !/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,9})?(?:Z|[+-]\d{2}:\d{2})$/.test(observedAt) ||
      !Number.isFinite(Date.parse(observedAt))) throw new Error('Invalid path observation');
  // Never display raw provider fields. Unknown is not proof of a LAN path.
  return { path: path as NetworkPathKind, observedAt };
}
// Explicit on-demand read only; do not run the optional host CLI path probe on
// every heartbeat. Response time includes DNS, TLS, server processing and network,
// and is neither RTT alone nor a throughput measurement.
export async function inspectConnection(reader: Reader, expectedServer: string,
  signal?: AbortSignal, monotonicNow: () => number = () => performance.now()): Promise<ConnectionInspection> {
  const start = monotonicNow();
  const state = await probe(reader, expectedServer, signal);
  const responseMs = Math.max(0, Math.round(monotonicNow() - start));
  if (state !== 'online' || signal?.aborted) {
    return { state: signal?.aborted ? 'offline' : state, responseMs: null, path: null };
  }
  let path: PathObservation | null = null;
  try {
    path = decodePath(await reader.get('/api/v1/network/path', signal));
  } catch (error) {
    const status = error && typeof error === 'object' && 'status' in error ? error.status : undefined;
    if (status === 401 || status === 403) return { state: 'unauthorized', responseMs: null, path: null };
    // Optional diagnostic failure does not establish loss of connectivity.
  }
  return signal?.aborted ? { state: 'offline', responseMs: null, path: null } :
    { state: 'online', responseMs: Number.isFinite(responseMs) ? responseMs : null, path };
}

// Non-mutating monitor. Explicit session selection invalidates older work.
export class ConnectionMonitor {
  private generation = 0;
  private timer?: ReturnType<typeof setTimeout>;
  private active?: AbortController;
  constructor(private readonly notify: (state: ConnectionState) => void) {}
  stop(): void {
    ++this.generation;
    clearTimeout(this.timer);
    this.active?.abort();
    this.active = undefined;
  }
  select(reader: Reader, serverId: string, session: AbortSignal): void {
    this.stop();
    if (session.aborted) return;
    const generation = this.generation;
    let failures = 0;
    const check = async () => {
      if (generation !== this.generation || session.aborted) return;
      const active = new AbortController(); this.active = active;
      const deadline = setTimeout(() => active.abort(), 10000);
      this.notify('checking');
      const signal = AbortSignal.any([active.signal, session]);
      let state: ConnectionState;
      try { state = await probe(reader, serverId, signal); }
      finally { clearTimeout(deadline); }
      if (generation !== this.generation || session.aborted) return;
      this.notify(state);
      if (state === 'identityMismatch' || state === 'unauthorized') return;
      failures = state === 'online' ? 0 : Math.min(failures + 1, 5);
      this.timer = setTimeout(check, (state === 'online' ? 15 : 2 ** failures) * 1000);
    };
    void check();
  }
}
export interface PairOffer extends NetworkIdentity { pairingId: string; expiresAt: string; secret: string }
export function decodeOffer(raw: unknown, expectedServer: string, now = Date.now()): PairOffer {
  const v = object(raw), network = decodeNetwork(v), expiresAt = string(v.expiresAt), expiry = Date.parse(expiresAt);
  if (network.serverId !== id(expectedServer) || !Number.isFinite(expiry) || expiry <= now || expiry > now + 360000) throw new Error('Invalid pairing offer');
  return { ...network, pairingId: id(v.pairingId), expiresAt, secret: pin(v.secret) };
}
export type PairState = 'offered' | 'claimed' | 'approved' | 'rejected' | 'consumed';
export interface PairView { pairingId: string; state: PairState; deviceName: string | null; comparisonCode: string | null; expiresAt: string }
export function decodeView(raw: unknown, expectedPairing: string): PairView {
  const v = object(raw), pairingId = id(v.pairingId), state = string(v.state) as PairState;
  if (pairingId !== id(expectedPairing) || !['offered','claimed','approved','rejected','consumed'].includes(state)) throw new Error('Invalid pairing state');
  const deviceName = v.deviceName == null ? null : string(v.deviceName);
  const comparisonCode = v.comparisonCode == null ? null : string(v.comparisonCode);
  if ((deviceName !== null && (deviceName.length > 80 || /[\x00-\x1f\x7f]/.test(deviceName))) || (comparisonCode !== null && !/^\d{6}$/.test(comparisonCode))) throw new Error('Invalid pairing state');
  return { pairingId, state, deviceName, comparisonCode, expiresAt: string(v.expiresAt) };
}
// The shell owns its bearer/session and bounded same-origin transport. No global
// router, token storage, cookie auth, direct provider access or QR network service.
export interface PairingWriter extends Reader {
  post(path: string, body: unknown, options: { signal?: AbortSignal; idempotencyKey?: string }): Promise<unknown>;
}
export class PairingAdmin {
  constructor(private readonly api: PairingWriter, private readonly serverId: string) {}
  async create(key: string, signal?: AbortSignal): Promise<PairOffer> {
    if (!/^[!-~]{1,128}$/.test(key)) throw new Error('Invalid idempotency key');
    return decodeOffer(await this.api.post('/api/v1/pairing/offers', {}, { signal, idempotencyKey: key }), this.serverId);
  }
  async inspect(pairingId: string, signal?: AbortSignal): Promise<PairView> {
    return decodeView(await this.api.get('/api/v1/pairing/offers/' + id(pairingId), signal), pairingId);
  }
  async decide(pairingId: string, approve: boolean, code: string | null, signal?: AbortSignal): Promise<void> {
    if (approve && (code === null || !/^\d{6}$/.test(code))) throw new Error('Compare the code on both devices');
    await this.api.post('/api/v1/pairing/offers/' + id(pairingId) + '/decision', { approve, comparisonCode: code }, { signal });
  }
}
// Render in local QR library or copy privately. Never log or persist the payload.
export function qrPayload(offer: PairOffer): string { return JSON.stringify(offer); }
