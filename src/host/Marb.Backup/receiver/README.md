# Household replication receiver (Linux only)

A host-admin-only supervisor for a dedicated upstream **rest-server 0.15.0** instance per remote household. No new public Marb API, proxy authentication, shared credentials, decryption keys, or arbitrary commands. Host 03 provisions isolated service account, mounted storage, TLS and supervision; 09 approves network reachability, enrollment and trusted client CA; 08 governs administrative authorization. This is implemented but not qualified with the real executable.

## Upstream

[Signed tag/release v0.15.0](https://github.com/restic/rest-server/releases/tag/v0.15.0), [tag README](https://raw.githubusercontent.com/restic/rest-server/v0.15.0/README.md), BSD-2-Clause, release short commit 650b5a0. GitHub release API supplied the Linux amd64 archive SHA256 `822e3d7211077305ec358a8c6548ef46307ae53f71bc6a4a6da72ac53e35e007` and SHA256SUMS SHA256 `a8867d4cb3454f4b40485cbfd66f77080480e410403871c2d75db03e1522db1d`. This version includes the credential reload and quota-rejection temporary-file fixes absent in 0.14.0. Installer must verify trusted upstream signature and pinned archive digest before extracting. Supply SHA256 of the verified *extracted executable* in the protected configuration; runtime checks both digest and exact version. No upstream binary redistributed. Source build requires Go 1.26; supervisor uses Python 3.11+ standard library.

## Provisioning contract (no destructive provisioning here)

- Dedicated unprivileged Linux account, no login shell, unique bounded ext4/xfs filesystem mounted as a whole (no bind, alias or nested mounts), not the receiver's application data or OS filesystem. Installer must attest physical independence/location, actual underlying allocation and exclusively dedicated ownership; mountinfo cannot prove hardware topology. Use a fixed-size dedicated volume or OS-enforced quota with adequate headroom; the supervisor conservatively requires total filesystem bytes <= maxVolumeBytes, and maxRepoBytes < actual volume bytes. Thin/overcommitted storage and quotas on shared filesystems are not established by these checks. Upstream max-size is a repository-level limit, not a hard per-household disk quota across arbitrary subrepositories or concurrent requests. Dedicated bounded volume supplies the independent aggregate ceiling, subject to host provisioning.
- Data directory must be the private service-owned `repositories` child of that mount. No control/secret files on the mount. Repository data is ciphertext, but the receiver can deny service or destroy local storage; host/root access is trusted. Never expose the local filesystem over a remote admin route. Offline maintenance credentials and access must be separate; stop the network writer before local maintenance.
- Config, htpasswd, TLS cert and key: canonical absolute paths, no symlinks, mode 0600 readable by dedicated account; ancestors must be owned by root or service account and not group/world writable. Binary must be non-writable by other users. Provision immutable root-owned binary and control directories where possible (service-owned read-only secret files are still subject to local service-account compromise).
- Exactly one lower-case ASCII username in htpasswd, bcrypt cost 10–14. Use an interactive `htpasswd -B -C 12 -c /protected/path/htpasswd family1` with umask 077, only for a newly created credential file. Never use plaintext credentials in process arguments or repository URLs. Source household independently creates the encryption password; receiver does not need it. The receiver's authentication password is distinct. The upstream private-repos mode restricts the account to its username prefix (including subrepositories); sender uses `rest:https://<trusted-name>:8443/family1/`.
- Explicit loopback, RFC1918, CGNAT/Tailscale or IPv6 ULA address only; no wildcard, DNS bind or public address. Host firewall must enforce authorized access, not inferred from the listener. TLS certificate/key preflight and TLS 1.3 mandatory. Client must trust the issued TLS chain and validate hostname. Provision trust through host/network owner; do not disable certificate verification. No claim of private ingress or remote trust from bind address alone.

Example config (all values illustrative; replace digest and provision directories/certificates beforehand):

```json
{
  "enabled": true,
  "username": "family1",
  "listen": "100.64.1.2:8443",
  "mount": "/srv/marb-receiver/family1-volume",
  "data": "/srv/marb-receiver/family1-volume/repositories",
  "binary": "/opt/marb/bin/rest-server",
  "binarySha256": "<verified extracted executable sha256>",
  "htpasswd": "/etc/marb-receiver/family1/htpasswd",
  "certificate": "/etc/marb-receiver/family1/cert.pem",
  "privateKey": "/etc/marb-receiver/family1/key.pem",
  "maxRepoBytes": 80000000000,
  "maxVolumeBytes": 100000000000
}
```

Run as dedicated account: `python3 receiver.py /absolute/config.json validate`, then `python3 receiver.py /absolute/config.json serve`. Validation is configuration preflight, never a running/healthy indication. Host 03 owns actual systemd installation with explicit mount requirement, isolated UID, resource and start limits, NoNewPrivileges, ProtectSystem, narrowly writable data directory, `KillMode=control-group`, `Restart=on-failure`, private protected logs and process-tree termination on supervisor failure. Never configure automatic restart on successful deliberate stop. The supervisor uses an exclusive lock and inherited descriptor, suppresses upstream output to avoid credential/path logs, and checks control file identities and mount identity every 0.5 s. It stops the child if these change. Systemd supervision is mandatory for hard-kill/orphan handling; this is not a sandbox.

## Revocation and recovery

Host admin atomically replaces config with enabled=false (or stops the service first for urgent revocation), then confirms service is stopped and old credentials cannot reach the endpoint. A changed credential/certificate/config also stops the receiver; deliberate restart after revalidation is required. This avoids relying on upstream credential reload and cached authentication. Normal detection interval 0.5 s, terminate then kill after 3 s; this is not a hard real-time guarantee. Already accepted uploads may finish before termination. Receiver revocation preserves ciphertext and does not revoke previously disclosed encryption keys or copies. Re-enrollment requires new writer credential and explicit restart. No deletion, prune, forget or unlock operation is exposed here. Upstream append-only permits operational lock deletion and cannot defend against receiver-side root/admin or storage destruction. New credentials do not automatically prove independent encryption keys.

Recovery after loss of sender: install compatible Restic, obtain independent repository key and recovery identity from offline escrow; use authorized re-enrolled writer access or separately approved local read/restore, verify snapshot manifest, then recover provider services in isolated staging. Never use host filesystem administration credentials on sender. Receiver service liveness is not backup validity.

## Evidence and qualification

`python3 -m unittest discover -s tests/backup -p test_receiver.py -v` (Linux, openssl). Nine component tests: real TLS key/cert parsing, fake version/worker executable, actual subprocess stop after atomic revocation, permissions, credential format, mount/capacity rejection and configuration-change detection. Use a private home owned by test runner. Physical mount proof is substituted for positive fixture execution; no real rest-server, HTTPS request, quota, cross-namespace or deletion-rejection result claimed. Real synthetic Restic qualification and receiver end-to-end/physical-volume validation are integration gates. Verify actual writer backup/copy/restore, failed unauthorized namespace and wrong password, append-only deletion denial, cap/full disk, stop/restart and revoked credential rejection before enabling household replication.
