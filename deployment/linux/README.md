# Linux deployment (candidate; not a qualified release)

Supported installer targets: Debian 12/13 and Ubuntu 22.04/24.04, x86_64, systemd, local Linux filesystem, rootful Docker with Compose >=2.24.0. Run from a reviewed checkout/artifact as root; no unattended remote script execution. Dependency installation is explicit and apt uses its normal signed package metadata; optional Docker apt source pins the upstream signing key fingerprint. Docker/Compose OS package versions are not yet release-locked; record exact versions in qualification. Existing runtime packages are not removed. See https://docs.docker.com/engine/install/debian/ and https://docs.docker.com/engine/install/ubuntu/ and https://docs.docker.com/compose/.

## Install / recover
```sh
sudo bash deployment/linux/install.sh --install-prerequisites --data-root /var/lib/marb-data
sudo systemctl status marb-stack.service
sudo python3 /opt/marb-host/host.py health
```
Omit --install-prerequisites when dependencies are already provisioned. Use --photo-db-storage HDD for HDD-backed photo database. Optional --gpu-render /dev/dri/renderD128 only if the administrator approves that device; mapping is limited to Jellyfin and a missing device results in CPU-only container configuration. Hardware encoding still requires an explicitly qualified Jellyfin configuration; no GPU/CPU automatic fallback inside Jellyfin claimed.

Data root must be empty or belong to this same installation, absolute, canonical, under root-owned non-writable ancestors and mode 0700. For external disks use a stable mount configured before install; create an empty private subdirectory on the mounted filesystem. Never initialize when the intended disk is absent. An existing marker prevents later accidental startup on an unmounted disk. Do not use network shares or WSL /mnt/c for engine state. Reserve sufficient RAM/storage for all nine services, especially ML and image downloads. Resource limits are ceilings, not physical-host sizing guarantees.

The installer creates dedicated non-login service accounts, immutable-by-policy host package /opt/marb-host, and private configuration /etc/marb-linux. A repeat with the identical package and active data root preserves identity, credentials and image lock. A changed installed package, unrelated unit, mismatched identity, partial Docker apt-source setup or changed data root is refused, not overwritten; inspect and recover manually. Host package replacement requires a separately reviewed release migration. The service uses bounded systemd retry and health timer. Docker restart-on-failure is capped and avoids boot autostart without the host's disk check. A failed timer is visible in journal; clean exit or repeatedly unhealthy container is not automatically repaired. Inspect local logs with journalctl -u marb-stack.service -u marb-health.service and the project-scoped Docker logs. Never paste raw provider logs, Docker inspect output, state or environment files into public issues.

## Upgrade / rollback
Stop all gateway, background, backup and external writers and prevent concurrent restart before changing engines. Stop marb-stack.service; verify all containers are stopped. Provide a reviewed candidate catalog with supported same-major changes and adequate storage. Run:
```sh
sudo python3 /opt/marb-host/host.py upgrade --target-root /var/lib/marb-data-next --catalog /opt/marb-host/services/images.json
sudo systemctl start marb-stack.service
sudo python3 /opt/marb-host/host.py health
```
The example uses the existing catalog to rehearse rollback; it is not a version migration. New images are downloaded before cloning. Copy verifies contents, ownership, ACLs, xattrs and hardlinks using rsync dry-run checksum comparison; current data remains untouched. Nested mounts are refused. Rehearse actual engine migrations separately; health alone is not sufficient for acceptance. Verify adapters, metadata, file access and all user data before accept-upgrade. To revert, stop the service and external writers, invoke host.py rollback, start service again; new writes on failed upgrade data are retained on the other root but are not automatically merged back. Do not delete either root automatically. Keep an independent verified backup. No live database directory copying. Config/image-lock/credential backups are needed for disaster recovery; do not expose secrets.

## Removal / WSL
`sudo bash deployment/linux/uninstall.sh` disables/stops the stack, removes only its labeled project containers/networks and preserves all data, secrets, service identities, image cache and package. Disabled unit files are retained. No global Docker prune. Reinstall with original active data root and same package. If stopped by WSL supervisor, ensure it cannot restart concurrently.

`--prepare-only` installs the same package and marb-stack.service without enabling or starting the stack, pulls locked images and initializes the private ext4 root. It requires a running local Docker daemon. Lane 02 owns WSL import/rootfs packaging and Windows supervisor; use systemd-enabled WSL2 distribution and native Linux filesystem. Start/stop marb-stack.service and verify actual health via `python3 /opt/marb-host/host.py health` (not systemd active alone). Allow up to 780s initial startup and 330s stop. Rootfs build/delivery and Windows interop unverified.

## Integration boundary
All nine services are private; no engine ports published. Gateway must be the sole externally reachable TLS endpoint; see deployment/services/README.md. Health is engine readiness, not authenticated product readiness. Gateway container joins only the selected private API networks and core-db; no socket, root state, or broad root credentials in gateway. Lane 01/02/09 must agree on protected least-privilege credential provisioning and host status bridge, and lane 04/05/06 on provider-specific setup and migration tests. WSL networking must preserve this boundary. Lane 10: offline quiesced data root and root-only state/secrets are the recovery boundary; use provider exports/database-aware dumps for online backups. No automatic TLS or provider bootstrap beyond Nextcloud here. No production release.
