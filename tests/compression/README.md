# Compression qualification

Run from repository root:

- python3 tests/compression/native_qualification.py --json /tmp/marb-compression.json
- dotnet run --project tests/compression/Marb.Compression.Engine.Tests/Marb.Compression.Engine.Tests.csproj
- dotnet run --project tests/compression/Marb.Compression.Module.Tests/Marb.Compression.Module.Tests.csproj
  (requires integrated lane 01 shared projects)
- flutter test (from apps/mobile/packages/marb_compression after the lane 11 package is present)

The CLI harness generates all inputs synthetically, records exact native tool SHA-256/version,
checks frame timing, copied packet hashes/timestamps/side-data, color/tag/decoder invariants,
records output bytes, encode wall seconds and GNU time peak RSS where available, and computes
mean frame SSIM for equal-dimension accepted cases. Linux prlimit exercises an actual hard
file-size bound for seekable MP4. It does NOT invoke the C# worker or prove production isolation,
quota integration, cancellation, or libvips/GPU support. The recorded local result is
native-evidence.json (source hash is recorded there; verify exact fixture source identity).
Expected rejection cases are intentionally negative evidence. No household data used.

The xUnit v3 3.2.2 tests use the same verified dependency as lane 01
(https://www.nuget.org/packages/xunit.v3/3.2.2, Apache-2.0). They exercise real Brotli,
source validation, policy validation, output bounds, cancellation, private atomic sealing,
scope validation, interrupted-attempt cleanup, and fail-closed capability registration.
No coordinator or quota success test double is used in production. Actual CI execution
must be checked against exact head; test source alone is not pass evidence.

## Continuation qualification

The Engine.Tests suite now optionally invokes the actual installed FFmpeg/FFprobe
through the C# NativeCodec and CompressionEngine (synthetic PPM, VFR, AAC seekable,
corrupt input, hard cap, digest mismatch and cancellation). It discovers PATH only
in test code or uses absolute MARB_TEST_FFMPEG / MARB_TEST_FFPROBE / MARB_TEST_PRLIMIT.
Runtime hashes are fixture pins, not production artifact provenance. Seekable Linux
test invokes real prlimit; no sandbox qualification. Explicit skips are not passes.

The Module.Tests real PostgreSQL test runs on Linux when lane 12 sets
MARB_CI_EPHEMERAL_DB=1: postgres_broker.py reuses the existing pinned disposable
PostgresFixture without editing CI or fixture ownership. For a separate fresh
loopback test database set MARB_COMPRESSION_TEST_DISPOSABLE=1 and
MARB_COMPRESSION_TEST_CONNECTION (database name must start marb_core_test_compression).
Never use household data. The test runs actual core queue/catalog and compression
migration/journal, injects post-reservation and post-enqueue response loss, tests
idempotent recovery, rollback, no overlapping attempt, cancellation and
host-fence-gated cleanup including pre-filesystem-journal crash. Quota/identity/
publisher/fence doubles are test-only; not a real atomic peer transaction test.
