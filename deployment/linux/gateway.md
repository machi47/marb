# Canonical gateway on native Linux (development candidate)

This deployment consumes the actual owner-built Marb.Api and marb-security artifacts, not a duplicate gateway. It is opt-in after engine installation. The existing WSL seed remains engine-only; do not enable a second gateway alongside lane 02's native Windows gateway. Neither Docker-host deployment nor production package approval is implied by local tests.

## Prerequisites
- Reviewed exact assembled Linux framework-dependent gateway and security-operator ZIPs, each approved SHA-256 from independently verified lane12 package manifest. Do not trust a hash obtained solely alongside an untrusted archive. See release/DEVELOPMENT.md. Development packages are unsigned, not approved distribution.
- Approved digest reference to the official Microsoft .NET 10 ASP.NET Linux amd64 runtime image (mcr.microsoft.com/dotnet/aspnet@sha256:...), Docker Engine >=28 for ingress, OpenSSL and existing lane03 engine install. The stage command pulls the approved image and checks its architecture and installed .NET/ASP.NET 10 runtimes. No floating default runtime tag.
- Administrator-selected stable IPv4 LAN/tailnet or loopback bind address and unused private /24–/29 bridge subnet. Only numeric IPv4 origins matching the host bind are currently supported. No wildcard/public bind, automatic firewall changes, DNS registration or VPN configuration. Use loopback for initial qualification; browser trust and actual LAN/tailnet firewall/route exposure require lane09 qualification.

## Explicit setup
From a fresh canonical role-only core DB, with private engines started, run (substitute the approved actual paths and hashes, network values are illustrative):
```sh
sudo python3 /opt/marb-host/gateway.py stage \
  --gateway-zip /path/to/marb-gateway-development-linux.zip --gateway-sha256 APPROVED_SHA256 \
  --operator-zip /path/to/marb-security-operator-development-linux.zip --operator-sha256 APPROVED_SHA256 \
  --runtime-image mcr.microsoft.com/dotnet/aspnet@sha256:APPROVED_DIGEST \
  --origin https://127.0.0.1:8443 --host-ip 127.0.0.1 \
  --subnet 172.31.250.0/28 --address 172.31.250.2
sudo python3 /opt/marb-host/gateway.py provision
sudo python3 /opt/marb-host/gateway.py bootstrap
sudo systemctl enable --now marb-gateway.service
sudo python3 /opt/marb-host/gateway.py status
```
Stage never replaces an existing gateway. It verifies approved archives before extraction, records exact per-file inventory, provisions two distinct RSA certificates (TLS and encryption), separate key rings, staging directories and restricted DB secret files. Only the canonical gateway's `db-migrate --fresh` creates the schema; `db-grants` applies core/security exact grants. The returned canonical server UUID is persisted before grants, so a failed grant can retry with the exact UUID. If migration committed before the local journal was saved, fresh replay refuses; recover only after an administrator independently verifies the original UUID, using `provision --server-id UUID`. Never reset an existing DB or assign new identity. Earlier precreated-schema candidate DBs require reviewed repair; no automatic mutation.

Bootstrap invokes actual lane08 interactive operator in a terminal, with runtime credentials only. Save its recovery code independently; terminal recordings are unsafe. Stop the gateway service before local `bind-provider` or `revoke-provider` operations; these invoke the actual lane08 operator and its manual upstream identity attestation. No automatic engine admin-account provisioning or bypass. Start again only after verifying operation. Do not pass secrets as CLI args.

## Runtime boundaries
The service launches an approved Microsoft ASP.NET runtime container, nonroot UID/GID 1654, capless, read-only root, bounded memory/CPU/PIDs/logs, no Docker socket. It connects only to the four installation-labeled core/API networks and dedicated ingress bridge. Only the explicit host IP/port is published; no engine admin ports. Maintenance containers use only core-db and never publish a port. Runtime mounts never include migration credentials. Internal HTTP/DB traffic is trusted-host private bridge traffic, not encrypted. Docker administrators remain trusted; no hostile-host isolation or automatic firewall policy is asserted. Docker default ingress/routing and actual remote reachability must be physically qualified. TLS liveness checks require the exact issued leaf and /health/ready HTTP 200, not arbitrary HTTP success. Core readiness is not household/provider readiness.

Photos and files receive actual private upstream origin and persistent staging configuration. Provider accounts must be bound through the real security operator. Media remains disabled until canonical Jellyfin UUID and reviewed library/owner mapping are supplied; quotas remain disabled until actual physical-volume/coverage enforcement is integrated; compression/imports require approved real workload/provider wiring. Host API disabled until the Linux IHostPlatform seam is accepted. Protection status remains unavailable until its actual host projection is provisioned. No fake provider success or claim of upload, media, backup, or full household acceptance.

The service is installed but not enabled automatically; it is ordered after and part of marb-stack.service. Stop/remove gateway before engine stop, clone, upgrade or rollback; host checks the installation gateway label and refuses even a stale stopped maintenance/runtime container. Stop/remove touches only known owned gateway objects, preserving all data. Gateway stage, protected certificates, data protection key rings, runtime/migration secrets, app package inventory, staging work and canonical UUID live under active data root/gateway and therefore accompany offline clone/rollback. Back up and escrow credentials/keys securely; no live key-ring copying or automatic certificate rotation. A changed leaf requires explicit re-pair, not silent trust replacement. Existing host package is immutable-by-policy; approved package upgrade/rekey and provider account automation still require engineering and qualification.

## Qualification
See tests/linux/README.md for the opt-in real Docker qualification using actual packaged executables and separate database roles. The local TLS readiness test uses a real loopback TLS server with the issued leaf. No real Docker gateway run or product release is claimed.
