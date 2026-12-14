import type { JsonReader } from './types';
export class GatewayError extends Error {
  readonly status: number;
  constructor(status: number, message: string) { super(message); this.name = 'GatewayError'; this.status = status; }
}
export const MAX_JSON_BYTES = 1024 * 1024;
export function gatewayPath(path: string): string {
  if (path.length>32768 || !path.startsWith('/api/v1/') || /[\\\s#]/.test(path)) throw new Error('Invalid gateway path');
  const raw=path.split('?')[0];
  if(raw.split('/').slice(1).some(s=>!s||['.','..'].includes(s)||/%2f|%5c|%2e|%25/i.test(s)))throw new Error('Invalid gateway path');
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
  private authorizationLost: (()=>void)|undefined;
  constructor(private readonly fetcher: typeof fetch = fetch, bearer?: string) { this.bearer = bearer; }
  close(): void { this.bearer = undefined; this.authorizationLost=undefined; this.controller.abort(); }
  onAuthorizationLost(handler:()=>void):void { this.authorizationLost=handler; }
  private reportUnauthorized():void {
    if(!this.bearer||this.controller.signal.aborted)return;
    const handler=this.authorizationLost;this.authorizationLost=undefined;handler?.();
  }
  get(path: string, signal?: AbortSignal): Promise<unknown> { return this.request('GET', path, undefined, signal); }
  post(path: string, body?: Record<string, unknown>, signal?: AbortSignal): Promise<unknown> {
    return this.request('POST',path,body,signal);
  }
  mutate(method:'POST'|'PUT'|'PATCH'|'DELETE',path:string,body:Record<string,unknown>|undefined,signal?:AbortSignal,idempotencyKey?:string,deadlineMs=15000):Promise<unknown>{
    if(!this.bearer) return Promise.reject(new GatewayError(401,'Session required.'));
    return this.request(method,path,body,signal,idempotencyKey,false,deadlineMs);
  }
  async postNoContent(path:string,body?:Record<string,unknown>,signal?:AbortSignal):Promise<void>{
    if(!this.bearer)throw new GatewayError(401,'Session required.');
    await this.request('POST',path,body,signal,undefined,true);
  }
  async deleteNoContent(path:string,signal?:AbortSignal,idempotencyKey?:string):Promise<void>{
    if(!this.bearer)throw new GatewayError(401,'Session required.');
    await this.request('DELETE',path,undefined,signal,idempotencyKey,true);
  }
  uploadChunk(path:string,offset:number,body:Blob,signal?:AbortSignal):Promise<unknown>{
    if(!this.bearer)return Promise.reject(new GatewayError(401,'Session required.'));
    if(!Number.isSafeInteger(offset)||offset<0||!body.size||body.size>8*1024*1024)return Promise.reject(new GatewayError(0,'Invalid upload chunk.'));
    return this.request('PUT',path,body,signal,undefined,false,120000,offset);
  }
  private async request(method:'GET'|'POST'|'PUT'|'PATCH'|'DELETE',path:string,body?:Record<string,unknown>|Blob,signal?:AbortSignal,idempotencyKey?:string,expectNoContent=false,deadlineMs=15000,uploadOffset?:number):Promise<unknown> {
    if(!Number.isSafeInteger(deadlineMs)||deadlineMs<1||deadlineMs>600000)throw new GatewayError(0,'Invalid request deadline.');
    const timeout = new AbortController();
    const timer = setTimeout(() => timeout.abort(), deadlineMs);
    const combined = AbortSignal.any([this.controller.signal, timeout.signal, ...(signal ? [signal] : [])]);
    try {
      if(combined.aborted) throw new GatewayError(0,'Request cancelled.');
      if(idempotencyKey!==undefined&&!/^[!-~]{1,128}$/.test(idempotencyKey))throw new GatewayError(0,'Invalid idempotency key.');
      const binary=body instanceof Blob;
      if(binary!==(uploadOffset!==undefined))throw new GatewayError(0,'Invalid binary request.');
      const encoded=binary?body:body===undefined?undefined:JSON.stringify(body);
      if(typeof encoded==='string' && new TextEncoder().encode(encoded).byteLength>16384) throw new GatewayError(0,'Request exceeds the client limit.');
      const response = await this.fetcher(gatewayPath(path), {method, credentials:'omit', redirect:'error', cache:'no-store', signal:combined, body:encoded,
        headers: { Accept:'application/json, application/problem+json', ...(binary?{'Content-Type':'application/octet-stream','Upload-Offset':String(uploadOffset)}:encoded!==undefined?{'Content-Type':'application/json'}:{}), ...(this.bearer ? {Authorization:'Bearer ' + this.bearer} : {}), ...(idempotencyKey?{'Idempotency-Key':idempotencyKey}:{}) }});
      if(combined.aborted) { await response.body?.cancel(); throw new GatewayError(0,'Request cancelled.'); }
      if (!response.ok) { await response.body?.cancel(); if(response.status===401&&!combined.aborted)this.reportUnauthorized(); throw new GatewayError(response.status, statusMessage(response.status)); }
      if(response.redirected){await response.body?.cancel();throw new GatewayError(0,'Redirected gateway response rejected.');}
      if(response.status===204&&method!=='GET')return null;
      if(expectNoContent){await response.body?.cancel();throw new GatewayError(0,'Expected explicit no-content confirmation.');}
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
  /** Stream a bounded same-session response; caller stages/validates content. */
  async bytes(path:string,maxBytes:number,signal?:AbortSignal,deadlineMs=120000,ifMatch?:string):Promise<Response>{
    if(!this.bearer)throw new GatewayError(401,'Session required.');
    if(!Number.isSafeInteger(maxBytes)||maxBytes<=0||maxBytes>128*1024*1024||!Number.isSafeInteger(deadlineMs)||deadlineMs<=0||deadlineMs>120000)throw new GatewayError(0,'Invalid transfer bounds.');
    if(ifMatch!==undefined&&!/^"[!#-~]{1,510}"$/.test(ifMatch))throw new GatewayError(0,'A strong ETag is required.');
    const timeout=new AbortController(),timer=setTimeout(()=>timeout.abort(),deadlineMs);
    const combined=AbortSignal.any([this.controller.signal,timeout.signal,...(signal?[signal]:[])]);
    try{
      combined.throwIfAborted();
      const result=await this.fetcher(gatewayPath(path),{method:'GET',credentials:'omit',redirect:'error',cache:'no-store',signal:combined,headers:{Accept:'*/*',Authorization:'Bearer '+this.bearer,...(ifMatch!==undefined?{'If-Match':ifMatch}:{})}});
      if(combined.aborted||result.redirected||result.status!==200||!result.body){await result.body?.cancel();if(result.status===401&&!combined.aborted&&!result.redirected)this.reportUnauthorized();throw new GatewayError(result.status===200?0:result.status,'Byte response unavailable.');}
      if(ifMatch!==undefined&&result.headers.get('etag')!==ifMatch){await result.body.cancel();throw new GatewayError(409,'The file version changed. Refresh the listing.');}
      const rawLength=result.headers.get('content-length'),encoding=result.headers.get('content-encoding');
      if((encoding&&encoding!=='identity')||(rawLength!==null&&(!/^\d+$/.test(rawLength)||Number(rawLength)>maxBytes))){await result.body.cancel();throw new GatewayError(0,'Unexpected transfer size or encoding.');}
      let total=0;
      const body=result.body.pipeThrough(new TransformStream<Uint8Array,Uint8Array>({
        transform(chunk,controller){combined.throwIfAborted();total+=chunk.byteLength;if(total>maxBytes)throw new GatewayError(0,'Transfer exceeds client limit.');controller.enqueue(chunk);},
        flush(){clearTimeout(timer);if(rawLength!==null&&total!==Number(rawLength))throw new GatewayError(0,'Incomplete transfer.');}
      }),{signal:combined});
      combined.addEventListener('abort',()=>clearTimeout(timer),{once:true});
      return new Response(body,{status:200,headers:result.headers});
    }catch(e){clearTimeout(timer);if(e instanceof GatewayError)throw e;throw new GatewayError(0,'Byte request failed or cancelled.');}
  }

}
