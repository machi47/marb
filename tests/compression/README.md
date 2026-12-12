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
