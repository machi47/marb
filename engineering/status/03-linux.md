# Lane 03 — Linux host and service orchestration

Status: IN_PROGRESS — private service fabric authored; no engine runtime qualification.
Branch: lane/03-linux; target integration/v0.1. Prior SHA bab2e8a679e5b41adda58900e9521a31b8d61d56.
Read AGENTS, PRODUCT, PROTOCOL, CONTRACTS, lanes.json and assignment in full. Initial repository seed has no working product code; lane 01 has begun interfaces, other relevant handoffs were seed-only at last check.
- deployment/services/{compose.json,images.json,init-role.sh,README.md}: private engine fabric, resource limits, health/dependency settings, DB roles, image provenance and migration limits. Exact known upstream digests recorded; unresolved tag identities explicitly gated.
- Local container lacks Docker/Podman and registry DNS; no engine pull, Compose execution, health, or install claim. Source inspected via GitHub connector and registry web pages. Static manifest invariants checked in connector JavaScript before commit (not Compose validation).
- Next: root-only installer/runtime, immutable lock, safe data paths and lifecycle, tests, integration qualification instructions, gateway/WSL/backup coordination. No public gateway route yet. No production release.
