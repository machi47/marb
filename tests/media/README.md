# Lane 06 qualification (disposable fixtures only)

The projects require lane 01 Marb.Contracts/Core, lane 08 Authorization/Identity and .NET 10. From the assembled integration checkout:
```
dotnet run --project tests/media/Marb.Media.Tests/Marb.Media.Tests.csproj
python3 tests/media/fixtures.py /tmp/marb-media-fixtures-new
```
The xUnit v3 3.2.2 tests use synthetic HTTP handlers for deterministic byte, redirect, cancellation and HLS parsing tests; they do not establish real transport/DNS, Jellyfin, quota, or gateway acceptance. Run on lane-12 CI with the shared .NET SDK and real merged project references.

For real qualification, provision the exact Jellyfin v12.4 artifact/digest (03), isolated config/cache and read-only fixture mounts, with **two distinct non-admin synthetic Jellyfin accounts** and corresponding two Marb test sessions (08). Add private-a for A only, private-b for B only, shared for both. Disable remote metadata and plugins. Set Marb:Media:ExpectedServerId to the verified provider PublicSystemInfo.Id, set Marb:Media:Accounts to actual generated view GUIDs, and use lane 08's encrypted ProviderCredentialStore to provision the per-user jellyfin credential; never commit account tokens. Check exact /System/Info/Public version. Test both A and B listing, detail, direct playback and resume, file-backed text subtitles, range requests and download, private handle replay (403/404), and revoke provider access / Marb session during playback and retry; subsequent requests must fail. Start with HLS disabled; enable only when policy and host session lifetime are qualified; negotiate HEVC fixture to H264/AAC and verify actual decoded output plus no provider IDs/tokens in playlist URLs. Document client decoder and OS matrix.

Import fixture: use an explicitly authorized public HTTPS origin hosting the synthetic fixture (local/private test URLs must be denied); set storage root to new disposable operator-only directory, enable pinned FFprobe, Bubblewrap and prlimit path/hash, workload policy, real DB queue and quota in managed Linux/WSL. See src/server/Marb.Modules.Imports/README.md. Verify expected SHA-256, exact byte limit, persisted job state, result endpoint, original hash and range download. Test cancellation during slow public transfer, queued cancellation, quota contention, permission revocation, crash during publish and retry/reconciliation, and redirects to private/loopback. No source credentials in test logs. Never use household production data.

Current local evidence: FFmpeg/FFprobe 7.1.5 Debian; synthetic H264/AAC MP4 (76,987 bytes) and PCM WAV (192,078 bytes) generated and exact CLI returned correct streams/size; malformed 16-byte MP4 rejected. The .NET test project and real provider path were not executed (no .NET SDK/Docker).

## Web and native checks
Run in a scratch directory to avoid placing generated JavaScript in the Svelte workspace:
```
repo=$PWD
scratch=$(mktemp -d)
cp "$repo/tests/media/web.test.cjs" "$scratch/"
cd "$scratch"
tsc --strict --target ES2022 --module commonjs --lib ES2022,DOM --outDir out "$repo/apps/web/src/lib/features/media/media.ts"
node --test web.test.cjs
```
Exact media.ts blob f180064aeba5ea8f836d1a119a896860d8e9dab4 and web.test.cjs blob 6a1e2d7a3bc33cf26ed903ab15b6b2084b1cf802: 4/4 passed locally on Node 22.16.0 / tsc 5.8.3. Full web UI/bundle and session adapter not qualified by these tests. Native: cd apps/mobile/packages/marb_media; flutter pub get; flutter analyze; flutter test. Vault tests cover corruption, cross-scope authentication, expiry, revocation, exact bytes/hash, and storage bounds; not run locally because Flutter/Dart absent.

## Executable actual-provider fixture (separate from component CI)
```sh
MARB_MEDIA_TEST_DISPOSABLE=1 python3 tests/media/provider_fixture.py
```
Run only on a disposable Linux Docker test host with the assembled core, .NET SDK and FFmpeg. Script pulls the exact lane-03 Jellyfin 12.4 candidate digest, creates an isolated internal Docker network, binds an ephemeral loopback port, provisions fresh synthetic admin and two non-admin users, scans read-only synthetic fixtures, runs the opt-in RealJellyfinTests and cleans up its own container/network. Test credentials are generated in a private temporary file; sanitized PASS summary only if actual named test executed and passed. It uses the real Jellyfin adapter but test-only Marb identity/authorization; it does not qualify integrated lane-08 authentication/quota, native clients, HLS or a real host deployment. The fixture script was syntax-checked and its non-opt-in refusal executed, not Docker-run locally. A skipped RealJellyfinTests is not a pass.

Latest implementation 10ba66ea09ef6e72074a186c1a8d6b5ed00e5317: CI run 49102376899, 86 component tests passed on Linux and Windows, actual provider test skipped (Ubuntu XML inspected). This verifies the conditional missing-peer build path, not actual encrypted credential/QuotaLedger adapter compilation or sandbox/real Jellyfin execution. NuGet lockfiles and assembled app qualification still blocked. Prior CI 49101460289 passed 63 tests each OS.
