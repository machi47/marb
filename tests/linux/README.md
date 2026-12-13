# Lane 03 verification

Local deterministic tests:
```sh
python3 -m unittest discover -s tests/linux -v
sudo python3 -m unittest discover -s tests/linux -v
bash -n deployment/linux/install.sh deployment/linux/uninstall.sh
systemd-analyze verify deployment/linux/marb-stack.service deployment/linux/marb-health.service deployment/linux/marb-health.timer
```
Non-root skips filesystem tests. Root tests create only temporary synthetic directories and numeric ownership, not real accounts. The upgrade tests use real cp/rsync/xattrs/hardlinks and mock image resolution and stopped-project checks. They are not a database migration test. Docker and rsync must be independently qualified; systemd verification needs a real docker.service.

## Real engine qualification — DISPOSABLE VM ONLY
Use a fresh x86_64 Debian/Ubuntu VM with systemd, adequate RAM/disk for all services and a rootful Docker Compose v2 daemon. No production users, no personal data, no unrelated workloads. Review the candidate image catalog and vulnerability reports first. Record exact Marb SHA, distro, kernel, Docker/Compose versions and host specs. Never run against any existing Marb install.
```sh
sudo python3 tests/linux/smoke.py install --disposable-vm --install-prerequisites
# Reboot the disposable VM manually.
sudo python3 tests/linux/smoke.py verify-reboot --disposable-vm
sudo python3 tests/linux/smoke.py upgrade-rollback --disposable-vm
sudo python3 tests/linux/smoke.py remove-retain --disposable-vm
```
Install phase uses real pinned engines and all nine health checks, verifies absence of exposed provider ports and privileged containers, non-superuser DML-only core role, separate migration role, Nextcloud maintenance invocation, synthetic SQL row/file, idempotence, and unexpected crash recovery using a pidfd against only a labeled test DB container. The boot phase requires a changed boot ID. Upgrade phase rehearses same-version clone/rollback, not an actual migration. Removal checks persistence through reinstall and leaves roots/credentials for inspection. Do not delete any retained data except by discarding the disposable VM. Script refuses absent explicit opt-in or an existing installation at install phase. It emits only safe pass/fail summaries. Inspect local logs if a phase fails; never publish raw credential-bearing output.

Additional acceptance gates not covered by this script: provider setup and actual adapter integration/migration using synthetic accounts, encrypted external gateway and firewall boundary, provider egress policy, security scan/SBOM and license review, missing disk/reboot on separate disk, clean-exit recovery policy, real GPU capability and WSL2 interoperability. These are separate evidence and cannot be inferred from successful engine health.

## Isolated real role qualification (Docker runner)
From an assembled checkout with the core migrations, run `sudo python3 tests/linux/qualify_core_role.py --disposable-container --pull`. Add `--require-security` when all lane 08 migrations are present; missing migration files then fail closed. Execute the separate lane08 grant-runtime/bootstrap qualification afterward; this test does not pretend to run that operator. The test runs the actual pinned PostgreSQL 18.7 image in a unique labeled container on network none, mounts the exact host init script, applies actual migration SQL as the migration role, checks runtime USAGE/CRUD/sequence access and DDL/TRUNCATE/DROP denial in marb_core; applies actual security migrations and checks runtime is denied before the lane08 exact-grant operator, and removes only its own fixture container/anonymous volume. It is not the full .NET migration runner or integrated application test. Omit --pull if the exact image is already cached. No live test result yet. Local recovery tests exercise persisted intent, cooldown, dependency gating, budget exhaustion and failed-action fencing using a fake Docker boundary; the disposable VM crash test remains the actual process gate.

Mount-pin tests inject findmnt observations and use actual private directories and clone/rollback operations. They cover wrong UUID, absent mount fallback, unsupported or nested filesystem, symlinks, marker mismatch, required target pin before image resolution and rollback pin restoration. They do not mount a real external device. On a disposable VM, install to an explicitly pinned second disk, stop/unmount it, attempt boot/start and verify no data root is created on the system disk; remount the original and verify readiness. Repeat with a different UUID. Use no household data.

Role qualification reports fixed stage labels and PostgreSQL SQLSTATE only; each migration is applied atomically. Permission-denial checks require actual SQLSTATE 42501, not arbitrary command failure. The previous independent run 49102578916 failed with an opaque Docker exec error; see status handoff for exact likely peer SQL defect. Rerun on an assembled fixed candidate; do not treat local diagnostic tests as real DB success.

WSL seed tests exercise interrupted/resumed setup, completed identity mismatch, unrelated state refusal and real synthetic rootfs tar validation; Docker and mount observations are mocked. See deployment/linux/wsl/README.md for the actual artifact/Windows qualification procedure. No real WSL build or boot result yet.

The role qualifier now verifies a genuinely fresh core schema, applies current peer SQL as non-superuser migrator, and proves runtime schema/table denial before the canonical grant operator. It does NOT grant arbitrary DML or substitute for canonical operator qualification. The engine-only VM smoke uses a separate migrator-owned synthetic schema (not marb_core); engine persistence is not product readiness. Actual integrated split-role operator and gateway deployment require separate real qualification.

Gateway staging tests use real OpenSSL PFX generation, protected filesystem ownership/modes, archive digest/traversal checks, module/credential separation, canonical UUID journal recovery, and gateway quiescence fencing; Docker calls and operator outputs are mocked in these local tests. Actual downloaded lane12 Linux development ZIPs were independently hashed and extracted (48 gateway files, 16 operator files), not executed locally. Real Docker gateway/role/HTTPS qualification is required against exact assembled packages; use an isolated disposable host with a pinned ASP.NET runtime image, no household data, loopback ingress, and a synthetic admin. No device/physical host claim.

## Actual launcher qualification on disposable Docker host
Use the same reviewed, assembled gateway/operator ZIPs and pinned ASP.NET runtime as the deployment. On a fresh disposable Linux Docker >=28 runner, choose an unused private subnet and address:
```sh
sudo python3 tests/linux/qualify_gateway.py --disposable-container \
  --gateway-zip /path/to/gateway.zip --gateway-sha256 APPROVED_SHA256 \
  --operator-zip /path/to/operator.zip --operator-sha256 APPROVED_SHA256 \
  --runtime-image mcr.microsoft.com/dotnet/aspnet@sha256:APPROVED_DIGEST \
  --subnet 172.31.250.0/28 --address 172.31.250.2
```
Unlike the raw role test, this invokes actual Gateway.stage/provision/start/stop against the real pinned core database with exact init script, separate non-superuser roles, actual assembled executables, and actual Docker networks. It verifies fresh absence, migration/grant UUID replay, no UPDATE on identity/audit or DELETE on jobs, real HTTPS with correct leaf, anonymous denial, published loopback-only port, exact networks and no migration mount/secret, database outage/recovery and gateway restart. It creates only unique labeled disposable objects and cleans up only those. API provider networks are empty; no provider payload, interactive household bootstrap, physical-host or WSL acceptance. The separate canonical gateway-process fixture already exercises interactive bootstrap; full integrated host+bootstrap/device test remains required. Local syntax and explicit-opt-in refusal checked; Docker execution not performed locally.
