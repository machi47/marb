# Web photos
Exports Feature.svelte(context: FeatureContext, thumbnail?, onOpenAsset?) for lane 11. Read-only real timeline, filename search, favorite filter, private albums and pagination via shared authenticated JSON. Cancellation/stale-session guard, bounded decoder, explicit loading/error/empty states. Optional authenticated thumbnail Blob loader (<=2MiB, raster types only), blob URLs revoked on logout/tile teardown. Optional open callback uses same-session authorized media transport. No separate credentials, raw engine URLs, persisted private cache, or web mutations until lane 11 agrees transport rules. Common share grant UI pending.
Run node tests/photos/web-client.test.mjs from repository root. Exact pure client function bodies ran 16 synthetic assertions in connector JavaScript before commit. Two additional Node Blob assertions and browser/Svelte build remain unrun. Lane 12/11 own CI/root scripts.

Paired stills show a motion label from optional motionVideoAssetId. The video retains its own Marb asset identity and authorization; never assume a still grant includes its video.

Executed exact current source/test blobs with Node v22.16.0: 22 assertions passed; see tests/photos/README.md. Full SvelteKit build and live gateway remain blocked on shell integration.


## Authenticated browser original and mutations
The gallery now consumes the existing lane 11 GatewayClient for verified originals, confirmed favorite writes and stable album create intents; no separate bearer or raw provider URL. Original download is capped at 64 MiB, exact expected ETag/length/MIME and SHA256 checked before exposing Blob preview or save. Supported media previews are local verified Blob URLs. Safe filename and session/teardown guards; retry uses the original album intent until discarded. No deletion or shared album management. New helper tested with Node; new Svelte component/build and real gateway remain unqualified.
