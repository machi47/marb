# Security qualification

The test project uses xUnit v3 3.2.2 (same pin as core). Unit tests exercise credential format, redaction, no cookie/query/HTTP authentication, bounded input and CSRF guard, scoped encryption purposes. The database+TLS test uses actual PostgreSQL, migration runner, real modules and ephemeral loopback TLS; no fake product auth or ledger. The only injected doubles are a test clock, physical-free probe, and ephemeral test encryption key provider.

Run on an assembled checkout with .NET 10:
```
dotnet run --project tests/security/Marb.Security.Tests -c Release -- -xml security.xml
```
Without the explicitly disposable DB opt-in the real DB/TLS test is SKIPPED. It is not qualified by a green unit-only job. For full test supply MARB_SECURITY_TEST_DISPOSABLE=1 and MARB_SECURITY_TEST_CONNECTION (a fresh synthetic DB whose name starts marb_security_test). Never point tests at household data. Test code refuses an existing core/identity/quotas schema and never drops a DB. Lane 12 should provision a fresh PostgreSQL 18.7 fixture (and production-compatible PG16 matrix) and verify the named database test actually passed in xUnit XML; skipped or missing results block release. No real test results claimed until exact CI logs are available.
