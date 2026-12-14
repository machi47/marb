# Marb web
Node >=22.12. Run `npm ci`, `npm run check`, `npm test` and `npm run build` in this directory. The actual npm lockfile is committed. Static SvelteKit output is `apps/web/build`; there is no production Node server. Use the root of the same trusted HTTPS origin as the gateway. Never expose Vite's dev server, direct provider routes, separate browser credentials, or a service-worker private-content cache.

## Integrated delivery contract (01 / 12)
The exact static build must be included in the development deployment, served read-only from a dedicated public root. Serve index.html at /, marb.svg and generated /_app/ assets with correct content types; do not serve source trees, configuration, provider volumes, or build credentials. No SPA fallback for /api/v1, /health, /openapi or other gateway endpoints. Public shell requests need no bearer; all protected API operations retain current identity policy. Browser TLS validation remains mandatory; no alternate cross-origin API address. Deployment must supply reviewed CSP/security headers and avoid caching private API responses.

At integrated 1cdfc59918359a8ca47eb63851f9d778cd4ebcc2, Marb.Api Program.cs maps API/health but does not serve the static shell; lane 12 development packaging currently publishes .NET projects, not a qualified web deployment. This is an explicit runtime acceptance blocker, not a Svelte compile failure. Core/host/integration owners control ingress and packaging. On the real disposable gateway, after building the exact checkout and obtaining a synthetic test session, run from repo root:

```sh
python tests/experience/web_delivery.py --origin "$MARB_FIXTURE_ORIGIN" --build-dir apps/web/build --server-id "$MARB_FIXTURE_SERVER_ID" --ca-file "$MARB_FIXTURE_CA"
```

Set MARB_FIXTURE_ACCESS_TOKEN via the test fixture's protected environment (never commit/log it). The script requires CA/hostname-validated HTTPS, hashes every public build asset against its actual served bytes, verifies unauthenticated API denial, authenticated canonical server identity and missing API route 404 problem JSON. No redirects, provider access, server changes or credential forwarding. It is not a physical browser, CSP, or production deployment test.

## Current composition and tests
Web feature registry mounts real photos/files/media/networking/protection source only when verified session and capability permit. Photo originals and thumbnails, Drive transfer and management, direct media playback/original export, pairing and host status/settings use the current shared session. No HLS until qualified, no durable browser private cache; ordinary browser file/media cap 128 MiB and photo-original verification cap 64 MiB. Browser bearer remains memory-only, session loss purges all private views. Theme preference only is retained.
Set MARB_REQUIRE_ASSEMBLED=1 for integration npm test; it requires actual peer photo, file, media and networking contracts and runs their source with shell adapters. Standalone runs explicitly skip absent peer tests. npm check/build and live browser/provider qualification are separate gates. Existing dependency versions and lock remain unchanged by these test scripts.
