export interface MediaLibrary { id: string; name: string; scope: 'PrivateUser' | 'HouseholdLibrary' }
export interface MediaItem { id: string; name: string; type: string; overview: string | null; year: number | null; durationTicks: number | null; resumeTicks: number }
export interface MediaTrack { index: number; type: string; codec: string | null; language: string | null; name: string | null; isDefault: boolean; subtitleUrl: string | null }
export interface PlaybackPlan { mode: 'direct' | 'hls'; url: string; progressUrl: string; tracks: MediaTrack[]; startTicks: number; durationTicks: number | null }
export interface ImportJob { id: string; state: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled'; progress: number | null; safeErrorCode: string | null }
export interface MediaActions {
  json(method: 'POST' | 'PUT', path: string, body: unknown, signal: AbortSignal, headers?: Record<string, string>): Promise<unknown>;
  fetch(path: string, signal: AbortSignal): Promise<Response>;
  // The shell's route allowlist must explicitly include item download.
  supportsOriginalDownloads?: boolean;
  // Injected by the authenticated shell: a pinned HLS.js driver, auth on every request.
  mountHls?(element: HTMLMediaElement, path: string, signal: AbortSignal, onFatal: () => void): () => void;
}
const reference = /^[A-Za-z0-9_-]{16,16384}$/;
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const fail = (): never => { throw new Error('Invalid media gateway response'); };
const object = (v: unknown): Record<string, unknown> => v !== null && typeof v === 'object' && !Array.isArray(v) ? v as Record<string, unknown> : fail();
const string = (v: unknown, max = 8192): string => typeof v === 'string' && v.length > 0 && v.length <= max ? v : fail();
const optional = (v: unknown): string | null => v == null ? null : typeof v === 'string' && v.length <= 8192 ? v : fail();
const integer = (v: unknown): number => typeof v === 'number' && Number.isSafeInteger(v) && v >= 0 ? v : fail();
const nullableInt = (v: unknown): number | null => v == null ? null : integer(v);
const ref = (v: unknown): string => typeof v === 'string' && reference.test(v) ? v : fail();
const array = (v: unknown, max: number): unknown[] => Array.isArray(v) && v.length <= max ? v : fail();
export function mediaPath(path: unknown): string {
  const p = string(path, 20000);
  if (!/^\/api\/v1\/media\/streams\/[A-Za-z0-9_-]{16,16384}$/.test(p)) return fail();
  return p;
}
export function itemPath(id: string): string { return '/api/v1/media/items/' + ref(id); }
export function libraryPath(id: string, cursor?: string | null): string {
  return '/api/v1/media/libraries/' + ref(id) + '/items?limit=50' + (cursor ? '&cursor=' + ref(cursor) : '');
}
export function importPath(id: string): string { if (!uuid.test(id)) return fail(); return '/api/v1/imports/' + id; }
export function decodeLibraries(v: unknown): MediaLibrary[] {
  return array(v, 1000).map(raw => {
    const x = object(raw), scope = x.scope;
    if (scope !== 'PrivateUser' && scope !== 'HouseholdLibrary') return fail();
    return { id: ref(x.id), name: string(x.name, 512), scope };
  });
}
export function decodeItem(v: unknown): MediaItem {
  const x = object(v);
  return { id: ref(x.id), name: string(x.name, 512), type: string(x.type, 64), overview: optional(x.overview), year: nullableInt(x.year), durationTicks: nullableInt(x.durationTicks), resumeTicks: integer(x.resumeTicks) };
}
export function decodeItems(v: unknown): { items: MediaItem[]; nextCursor: string | null } {
  const x = object(v);
  return { items: array(x.items, 100).map(decodeItem), nextCursor: x.nextCursor == null ? null : ref(x.nextCursor) };
}
export function decodePlayback(v: unknown, id: string): PlaybackPlan {
  const x = object(v), mode = x.mode;
  if (mode !== 'direct' && mode !== 'hls' || x.progressUrl !== itemPath(id) + '/progress') return fail();
  return { mode, url: mediaPath(x.url), progressUrl: x.progressUrl, startTicks: integer(x.startTicks), durationTicks: nullableInt(x.durationTicks), tracks: array(x.tracks, 128).map(raw => {
    const t = object(raw), index = integer(t.index);
    if (index > 4096 || typeof t.isDefault !== 'boolean') return fail();
    return { index, type: string(t.type, 64), codec: optional(t.codec), language: optional(t.language), name: optional(t.name), isDefault: t.isDefault, subtitleUrl: t.subtitleUrl == null ? null : mediaPath(t.subtitleUrl) };
  }) };
}
export function decodeJob(v: unknown, userId?: string, expectedId?: string): ImportJob {
  const x = object(v), id = string(x.id, 36), state = string(x.state, 16).toLowerCase();
  if (!uuid.test(id) || x.type !== 'media.url_import' || !['queued', 'running', 'succeeded', 'failed', 'cancelled'].includes(state) ||
      (expectedId !== undefined && id !== expectedId)) return fail();
  if (userId !== undefined) {
    const owner = object(x.ownerScope);
    if (owner.kind !== 'PrivateUser' || owner.scopeId !== userId) return fail();
  }
  if (x.progress != null && (typeof x.progress !== 'number' || !Number.isFinite(x.progress) || x.progress < 0 || x.progress > 1)) return fail();
  return { id, state: state as ImportJob['state'], progress: x.progress == null ? null : x.progress as number, safeErrorCode: optional(x.safeErrorCode) };
}
export function importsPath(cursor?: string | null): string {
  if (cursor != null && (cursor.length === 0 || cursor.length > 2048)) return fail();
  return '/api/v1/imports?limit=50' + (cursor == null ? '' : '&cursor=' + encodeURIComponent(cursor));
}
export function decodeImportPage(v: unknown, userId: string): { items: ImportJob[]; nextCursor: string | null } {
  const x = object(v), items = array(x.items, 50).map(raw => decodeJob(raw, userId));
  const next = x.nextCursor == null ? null : string(x.nextCursor, 2048);
  if (new Set(items.map(j => j.id)).size !== items.length) return fail();
  return {items, nextCursor: next};
}
export function decodeImportResult(v: unknown, id: string): { bytes: number; sha256: string; fileName: string; downloadUrl: string; etag: string } {
  const x = object(v), sha256 = string(x.sha256, 64).toLowerCase(), fileName = string(x.fileName, 32), url = importPath(id) + '/content';
  const bytes = integer(x.bytes), etag = '"' + sha256 + '"';
  if (bytes === 0 || !/^[0-9a-f]{64}$/.test(sha256) || !/^media\.(mp4|mkv|mp3|flac|wav|ogg)$/.test(fileName) ||
      x.downloadUrl !== url || x.etag !== etag) return fail();
  return { bytes, sha256, fileName, downloadUrl: url, etag };
}
export async function boundedBlob(response: Response, maxBytes: number, signal: AbortSignal): Promise<Blob> {
  const reject = async (message: string): Promise<never> => {
    await response.body?.cancel().catch(() => {});
    throw new Error(message);
  };
  if (response.status !== 200 || response.redirected || !response.body || !Number.isSafeInteger(maxBytes) || maxBytes <= 0 || signal.aborted)
    return reject('Media response is unavailable');
  const length = response.headers.get('Content-Length'), mime = response.headers.get('Content-Type')?.split(';')[0].trim().toLowerCase() ?? 'application/octet-stream';
  if (!/^(?:audio\/[-\w.+]+|video\/[-\w.+]+|text\/vtt|application\/octet-stream|application\/mp4|application\/ogg)$/.test(mime)) return reject('Unexpected media content type');
  if (length !== null && (!/^\d+$/.test(length) || Number(length) <= 0 || Number(length) > maxBytes)) return reject('Media exceeds browser memory limit');
  const reader = response.body.getReader(), chunks: ArrayBuffer[] = [];
  let total = 0;
  const abort = () => { void reader.cancel().catch(() => {}); };
  signal.addEventListener('abort', abort, { once: true });
  try {
    while (true) {
      signal.throwIfAborted();
      const { done, value } = await reader.read();
      if (done) break;
      total += value.byteLength;
      if (total > maxBytes) throw new Error('Media exceeds browser memory limit');
      chunks.push(value.slice().buffer as ArrayBuffer);
    }
    signal.throwIfAborted();
    if (total === 0 || length !== null && total !== Number(length)) throw new Error('Incomplete media response');
    return new Blob(chunks, { type: mime });
  } finally {
    signal.removeEventListener('abort', abort);
    await reader.cancel().catch(() => {});
    reader.releaseLock();
  }
}
