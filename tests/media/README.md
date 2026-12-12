# Lane 06 qualification (disposable fixtures only)

The projects require lane 01 Marb.Contracts/Core and .NET 10. From the assembled integration checkout:
```
dotnet run --project tests/media/Marb.Media.Tests/Marb.Media.Tests.csproj
python3 tests/media/fixtures.py /tmp/marb-media-fixtures-new
```
The xUnit v3 3.2.2 tests use synthetic HTTP handlers for deterministic byte, redirect, cancellation and HLS parsing tests; they do not establish real transport/DNS, Jellyfin, quota, or gateway acceptance. Run on lane-12 CI with the shared .NET SDK and real merged project references.

For real qualification, provision the exact Jellyfin v12.4 artifact/digest (03), isolated config/cache and read-only fixture mounts, with **two distinct non-admin synthetic Jellyfin accounts** and corresponding two Marb test sessions (08). Add private-a for A only, private-b for B only, shared for both. Disable remote metadata and plugins. Set the Marb Media accounts mapping to the actual generated view GUIDs, never commit account tokens. Check exact /System/Info/Public version. Test both A and B listing, detail, direct playback and resume, file-backed text subtitles, range requests and download, private handle replay (403/404), and revoke provider access / Marb session during playback and retry; subsequent requests must fail. Start with HLS disabled; enable only when policy and host session lifetime are qualified; negotiate HEVC fixture to H264/AAC and verify actual decoded output plus no provider IDs/tokens in playlist URLs. Document client decoder and OS matrix.

Import fixture: use an explicitly authorized public HTTPS origin hosting the synthetic fixture (local/private test URLs must be denied); set storage root to new disposable operator-only directory, enable pinned FFprobe path/hash, workload policy, real DB queue and quota. Verify expected SHA-256, exact byte limit, persisted job state, result endpoint, original hash and range download. Test cancellation during slow public transfer, queued cancellation, quota contention, permission revocation, crash during publish and retry/reconciliation, and redirects to private/loopback. No source credentials in test logs. Never use household production data.

Current local evidence: FFmpeg/FFprobe 7.1.5 Debian; synthetic H264/AAC MP4 (76,987 bytes) and PCM WAV (192,078 bytes) generated and exact CLI returned correct streams/size; malformed 16-byte MP4 rejected. The .NET test project and real provider path were not executed (no .NET SDK/Docker).
