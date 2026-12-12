# Headless sync candidate (Node 22+)
 
Use an OS-protected, pre-created local drive root and a separate owner-only state root (0700 or Windows service/user-only ACL). The process must be the sole sync writer for that root; external users must not be able to rename/replace ancestors. Do not place state under the synchronized tree. The host session/key adapter must supply an already verified HTTPS origin, Marb access token, enrolled server/user UUIDs, and a 256-bit state key from protected storage. The CLI supports environment injection for controlled qualification; do not paste secrets into shell history, persist in scripts, or expose process environment to other users. No OS key-store enrollment or TLS-pin bootstrap is implemented here. Platform trust must already be configured correctly. Never disable certificate validation.
 
```
node cli.mjs plan ABSOLUTE_SYNC_ROOT ABSOLUTE_PRIVATE_STATE_ROOT client-1
node cli.mjs apply ABSOLUTE_SYNC_ROOT ABSOLUTE_PRIVATE_STATE_ROOT client-1
```
 
Environment names: MARB_ORIGIN, MARB_ACCESS_TOKEN, MARB_SERVER_ID, MARB_USER_ID, MARB_STATE_KEY_HEX. Secrets are never written to the state or printed. Plan mode performs real scoped reads and SHA-256 verification but does not mutate local or remote files. Apply is explicit; no automatic deletion, remote overwrite, symlink traversal, or case-only collision resolution. Files changed only locally on an existing remote name require manual review until version-aware replacement is approved. Simultaneous edits preserve the remote original and upload a deterministic conflict copy using a durable name intent. Remote-only changes are locally installed using verified content/version and preserved old-file recovery name; target is briefly absent during replacement, not a claim of atomic exchange across OSes. Recovery names are not synced. Concurrent hostile ancestor changes, drive reparse points, network-filesystem durability and OS-specific locking are not qualified.
 
Session-bound network transport uses bounded JSON, one 8 MiB chunk per transfer, strong ETag GET, exact length, source SHA-256 and final server verification, stable folder ID for restart records, retries with backoff and server offset query. Spool state and offline cache primitives use AES-256-GCM and scope-derived keys. Pin/unpin/restore are library methods (not exposed in CLI); an approved OS key store, revocation policy, pin GC and single-writer process lease remain required. Do not treat offline access as current server authorization.
 
No self-running daemon, remote deletion propagation, full remote replacement, OS shell integration, or actual authenticated gateway/Nextcloud success is claimed.
