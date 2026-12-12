# Lane 03 — Linux host and service orchestration

Status: IN_PROGRESS / IMPLEMENTED_UNVERIFIED for real engines. Prior lane SHA 3453569a7f9db15acd4322fb3a147153408d4bcd. Target integration/v0.1.

- Private Compose fabric, seven source-published image digest candidates, nine services, separate credentials/roles, private API/data networks, resource bounds and explicit persistent mounts. Aligned with lanes 04/05/06: Immich 3.4.2, Nextcloud 33.0.12, Jellyfin 12.4. CPU ML only; upstream OpenVINO release job failed and is not selected. Source URLs in images.json.
- Linux host CLI (src/host/Marb.Host.Linux/host.py): root-only state, marker, service identities, serialized atomic state, immutable image lock, bounded Docker orchestration, explicit GPU opt-in, health/start/stop/remove, offline clone-verified upgrade and retained rollback. No gateway/public ports. No automatic upgrade of existing installation.
- Local evidence: python3 -m py_compile and python3 -m unittest discover -s /mnt/data/marb03 -v: 13 passed (8 pure logic tests, 5 real root synthetic filesystem tests); exact source/test Git blobs dd5a50718a698286bc394eeeab6e2b56d6fd003f and c35452841fcd41818628d05ce7ca138a2e5c4d9e. Docker calls mocked in image-resolution tests, NOT engine runtime.
- Rechecked peer branches, status and PRs; lane 02 shared supervisor evolving, 04/05/06 adapter version alignment, lane 12 CI on integration. Issue #2 requested files version. Gateway/TLS/WSL/provider first-user setup remain integration dependencies.
- BLOCKED: local Debian container has no Docker/Podman/socket; registry and git DNS inaccessible. No Compose execution, actual image pulls, engine health, boot/crash recovery, physical GPU, TLS or WSL claims.
- Next: install/uninstall systemd lifecycle, dependency preflight, boot/recovery/retention smoke tests, CI evidence, coordination. Real-engine qualification and security/license gate remain open.
