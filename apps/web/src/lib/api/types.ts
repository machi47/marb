export type CapabilityState = 'available' | 'degraded' | 'unavailable' | 'unsupported';
export interface Capability { id: string; state: CapabilityState; reason: string | null; version: string | null }
export interface Server { id: string; displayName: string; apiVersion: string; capabilities: Capability[] }
export interface Job { id: string; type: string; state: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled'; attempt: number; progress: number | null; updatedAt: string; safeErrorCode: string | null }
export interface Page<T> { items: T[]; nextCursor: string | null }
export interface JsonReader { get(path: string, signal?: AbortSignal): Promise<unknown> }
export interface FeatureContext { api: JsonReader; serverId: string; userId: string; signal: AbortSignal }
export type ViewState<T> = { kind: 'idle' | 'loading' } | { kind: 'ready'; data: T } | { kind: 'error'; message: string };
export function record(value: unknown): Record<string, unknown> {
  if (!value || typeof value !== 'object' || Array.isArray(value)) throw new Error('Invalid gateway response');
  return value as Record<string, unknown>;
}
function required(value: unknown): string {
  if (typeof value !== 'string' || !value.trim()) throw new Error('Invalid gateway response');
  return value;
}
function optional(value: unknown): string | null { return value == null ? null : required(value); }
export function decodeCapabilities(value: unknown): Capability[] {
  if (!Array.isArray(value)) throw new Error('Invalid capability list');
  const ids = new Set<string>();
  return value.map(raw => {
    const v = record(raw), id = required(v.id), state = required(v.state).toLowerCase();
    if (ids.has(id) || !['available','degraded','unavailable','unsupported'].includes(state)) throw new Error('Invalid capability list');
    ids.add(id);
    return { id, state: state as CapabilityState, reason: optional(v.reason), version: optional(v.version) };
  });
}
export function decodeServer(value: unknown): Server {
  const v = record(value);
  return { id: required(v.id), displayName: required(v.displayName), apiVersion: required(v.apiVersion), capabilities: decodeCapabilities(v.capabilities) };
}
export function capabilityState(caps: readonly Capability[], id: string): CapabilityState {
  return caps.find(c => c.id === id)?.state ?? 'unavailable';
}
export function decodeJobs(value: unknown): Page<Job> {
  const page = record(value);
  if (!Array.isArray(page.items) || page.items.length > 100) throw new Error('Invalid job page');
  const ids = new Set<string>();
  return { nextCursor: optional(page.nextCursor), items: page.items.map(raw => {
    const v = record(raw), state = required(v.state).toLowerCase(), attempt = v.attempt, progress = v.progress;
    if (!['queued','running','succeeded','failed','cancelled'].includes(state) || typeof attempt !== 'number' || !Number.isSafeInteger(attempt) || attempt < 0 || (progress != null && (typeof progress !== 'number' || !Number.isFinite(progress)))) throw new Error('Invalid job');
    const id=required(v.id);
    if(ids.has(id)) throw new Error('Duplicate job ID');
    ids.add(id);
    return {id, type: required(v.type), state: state as Job['state'], attempt, progress: progress == null ? null : progress as number, updatedAt: required(v.updatedAt), safeErrorCode: optional(v.safeErrorCode)};
  }) };
}
