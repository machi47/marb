# Compression mobile feature

Mount `MarbCompressionPage(context: context)` through lane 11's authenticated feature seam. It reads current gateway capabilities, never assumes hardware availability, and previews only; no job is submitted or setting persisted. Source features may provide `onPolicySelected` or embed `CompressionSettings` to receive a validated policy. The server remains authoritative. No independent router, authentication or original replacement.

`CompressionAdmissionRequest` constructs the typed body for POST /api/v1/compression/jobs. The source feature must supply its verified asset and scope and reuse a stable per-intent Idempotency-Key header across retries. Current lane 11 shared MarbApi.post does not expose custom headers, so admission transport is intentionally not wired; issue #10 coordinates this dependency. Do not bypass the verified gateway transport.

Run flutter test from this package with the lane 11 marb_api package present. Flutter was unavailable in the lane 07 execution environment; tests are unexecuted until candidate qualification.
