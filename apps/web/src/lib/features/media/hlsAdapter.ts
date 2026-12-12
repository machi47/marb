import { mediaPath } from './media';
// Shell binds an hls.js v1.7.3 instance through this narrow driver; no rival auth.
export interface HlsDriver {
  attachMedia(element: HTMLMediaElement): void;
  loadSource(url: string): void;
  onFatal(callback: () => void): void;
  destroy(): void;
}
export interface HlsSetup {
  xhrSetup(xhr: XMLHttpRequest, url: string): void;
  fetchSetup(context: { url: string }, init: RequestInit): Request;
}
export function authenticatedHls(factory: (setup: HlsSetup) => HlsDriver,
  headers: () => Record<string, string>, origin: string) {
  const checked = (url: string) => {
    const uri = new URL(url, origin);
    if (uri.origin !== origin || uri.search || uri.hash || uri.username || uri.password)
      throw new Error('Foreign HLS URL');
    mediaPath(uri.pathname);
    return uri.toString();
  };
  return (element: HTMLMediaElement, path: string, signal: AbortSignal, onFatal: () => void) => {
    signal.throwIfAborted();
    const driver = factory({
      xhrSetup(xhr, url) {
        const target = checked(url);
        xhr.open('GET', target, true);
        for (const [key, value] of Object.entries(headers())) xhr.setRequestHeader(key, value);
      },
      fetchSetup(context, init) {
        const h = new Headers(init.headers);
        for (const [key, value] of Object.entries(headers())) h.set(key, value);
        return new Request(checked(context.url), { ...init, headers: h, redirect: 'error', cache: 'no-store' });
      }
    });
    let closed = false;
    const destroy = () => {
      if (closed) return;
      closed = true;
      signal.removeEventListener('abort', destroy);
      driver.destroy();
    };
    signal.addEventListener('abort', destroy, { once: true });
    try {
      driver.onFatal(() => { destroy(); onFatal(); });
      driver.attachMedia(element);
      driver.loadSource(checked(path));
    } catch (error) { destroy(); throw error; }
    return destroy;
  };
}
