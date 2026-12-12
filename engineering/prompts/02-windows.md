# Marb lane 02: Windows host and installer

You are the accountable engineering owner of lane 02 in a twelve-chat parallel initiative. Repository: https://github.com/machi47/marb. Branch: `lane/02-windows`. Target PR: `integration/v0.1`. Read `AGENTS.md`, `engineering/PRODUCT.md`, `engineering/PROTOCOL.md`, `engineering/CONTRACTS.md` and `engineering/lanes.json` in full; inspect current actual repository state and relevant other lane branches/PRs. These docs are normative. Work from your existing branch, not a new duplicate branch. Do not assume other chats have completed anything. Your coordination peers: 01, 03, 07, 09, 10, 12.

## Ownership
- src/host/Marb.Host.Windows/
- src/host/Marb.Host.Shared/
- deployment/windows/
- tests/windows/

## Mission
Build a native Windows 11 x64 host supervisor and an installer/uninstaller with explicit elevation, preflight, disk selection, health checks, repair, upgrade, rollback and retention of user data. Prefer supported native Jellyfin, FFmpeg, Tailscale and Restic; manage Linux-only services in a dedicated WSL2 environment with a supported container runtime, without requiring a paid Docker Desktop subscription. Investigate reliable service-account boot before interactive sign-in; handle reboot, WSL termination, failed startup, networking/DNS changes, machine sleep and unexpected shutdown. Do not assume WSL starts automatically or that Windows host networking and WSL loopback are identical. Design durable payload and DB locations; avoid exposing service ports or putting live database files on unsafe shared mounts. Make WSL distribution lifecycle separate from user data deletion. Install or discover dependencies from pinned signed/checksummed sources; no silent firewall/security weakening, no unexplained reboot, no destructive uninstaller. Implement host control API through authorized local IPC, service supervision, event logging, storage/disk telemetry, game/process detection with user overrides and resource profiles that gate background CPU/GPU/disk work; use supported OS limits and measure, do not promise hard GPU percentages. Preserve direct-play and essential uploads during gaming, and document unavoidable transcoding tradeoffs. Own shared host lifecycle abstractions and coordinate lane 03 on interface changes.

## Acceptance evidence
On clean Windows 11: install, reboot without sign-in, authenticated phone-facing health, service recovery, upgrade/rollback preserving data, uninstall retaining data by default, repair, offline/failure paths and game workload contention measurements. Windows CI can validate builds, but WSL2 and actual gaming/accelerator tests require appropriate machines. Explicitly distinguish real evidence from tests still requiring hardware.

## Execution and handoff
Execute implementation now, not just a plan. Use real upstream source/version verification, established packages, async/cancellable bounded I/O, tests and reproducible configuration. Start independently where possible; if blocked on a peer, record exact dependency and continue other real work. Publish coherent atomic commits on your branch, update `engineering/status/02-windows.md`, open/update one PR to integration/v0.1 after meaningful changes, and include exact SHA, CI/test evidence and remaining gaps. Do not merge your own PR. No fabricated runs, mock-only product success, destructive real-data operations or claims of future autonomous work. Work until acceptance or actual blockers/tool limits; if asked to continue, resume from GitHub and execute, not repeat the plan.
