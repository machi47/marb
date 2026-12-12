import type { JsonReader } from './types';
export class GatewayError extends Error {
  readonly status: number;
  constructor(status: number, message: string) { super(message); this.name = 'GatewayError'; this.status = status; }
}
export const MAX_JSON_BYTES = 1024 * 1024;
export function gatewayPath(path: string): string {
  if (!path.startsWith('/api/v1/') || /[\\\s#]/.test(path)) throw new Error('Invalid gateway path');
  const parsed = new URL(path, 'https://marb.invalid');
  if (parsed.origin !== 'https://marb.invalid' || !parsed.pathname.startsWith('/api/v1/') || /%2f|%5c|%2e|%25/i.test(parsed.pathname)) throw new Error('Invalid gateway path');
  return parsed.pathname + parsed.search;
}
function statusMessage(status: number): string {
  switch (status) {
    case 401: return 'Session required or expired. Sign in again.';
    case 403: return 'Your account does not have permission.';
    case 404: return 'This resource or feature is not available.';
    case 429: return 'Server is busy or a limit was reached. Try again later.';
    case 503: return 'Server feature is temporarily unavailable.';
    default: return 'Gateway request failed (' + status + ').';
  }
}
export class GatewayClient implements JsonReader {
  private controller = new AbortController();
  private bearer: string | undefined;
  constructor(private readonly fetcher: typeof fetch = fetch, bearer?: string) { this.bearer = bearer; }
  close(): void { this.bearer = undefined; this.controller.abort(); }
  get(path: string, signal?: AbortSignal): Promise<unknown> { return this.request('GET', path, undefined, signal); }
  post(path: string, body?: Record<string, unknown>, signal?: AbortSignal): Promise<unknown> {
    return this.request('POST',path,body,signal);
  }
  private async request(method:'GET'|'POST',path:string,body?:Record<string,unknown>,signal?:AbortSignal):Promise<unknown> {
    const timeout = new AbortController();
    const timer = setTimeout(() => timeout.abort(), 15000);
    const combined = AbortSignal.any([this.controller.signal, timeout.signal, ...(signal ? [signal] : [])]);
    try {
      if(combined.aborted) throw new GatewayError(0,'Request cancelled.');
      const encoded=body===undefined?undefined:JSON.stringify(body);
      if(encoded!==undefined && new TextEncoder().encode(encoded).byteLength>16384) throw new GatewayError(0,'Request exceeds the client limit.');
      const response = await this.fetcher(gatewayPath(path), {method, credentials:'omit', redirect:'error', cache:'no-store', signal:combined, body:encoded,
        headers: { Accept:'application/json, application/problem+json', ...(encoded!==undefined?{'Content-Type':'application/json'}:{}), ...(this.bearer ? {Authorization:'Bearer ' + this.bearer} : {}) }});
      if(combined.aborted) { await response.body?.cancel(); throw new GatewayError(0,'Request cancelled.'); }
      if (!response.ok) { await response.body?.cancel(); throw new GatewayError(response.status, statusMessage(response.status)); }
      if(response.status===204 && method==='POST') return null;
      const mime = response.headers.get('content-type')?.split(';')[0]?.trim().toLowerCase();
      if (mime !== 'application/json' && !mime?.endsWith('+json')) { await response.body?.cancel(); throw new GatewayError(0,'Unexpected gateway response.'); }
      if (Number(response.headers.get('content-length')) > MAX_JSON_BYTES) { await response.body?.cancel(); throw new GatewayError(0,'Gateway response exceeds the client limit.'); }
      const reader = response.body?.getReader();
      if (!reader) throw new GatewayError(0,'Empty gateway response.');
      let bytes = 0, complete = false;
      const decoder = new TextDecoder('utf-8', {fatal:true});
      const parts: string[] = [];
      try {
        while (true) {
          const {done,value} = await reader.read();
          if (done) { complete = true; break; }
          bytes += value.byteLength;
          if (bytes > MAX_JSON_BYTES) throw new GatewayError(0,'Gateway response exceeds the client limit.');
          parts.push(decoder.decode(value,{stream:true}));
        }
        parts.push(decoder.decode());
        if(combined.aborted) throw new GatewayError(0,'Request cancelled.');
        return JSON.parse(parts.join(''));
      } finally {
        if (!complete) await reader.cancel().catch(() => {});
        reader.releaseLock();
      }
    } catch (error) {
      if (error instanceof GatewayError) throw error;
      if (combined.aborted) throw new GatewayError(0,timeout.signal.aborted ? 'Gateway request timed out.' : 'Request cancelled.');
      throw new GatewayError(0,'Cannot reach the gateway or read its response. Check your connection.');
    } finally { clearTimeout(timer); }
  }
}
