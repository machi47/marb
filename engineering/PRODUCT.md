# Marb product charter

Marb is a self-hosted, household-owned personal cloud with one coherent identity, storage experience and brand. It installs onto a regular Windows 11 gaming/desktop PC or supported Debian/Ubuntu Linux host; it must not require replacing the desktop OS. Mobile Android first, with iOS compatibility and a responsive web client. No mandatory paid cloud service. Tailscale is optional for remote access; LAN operation must work independently. Remote connectivity may depend on an external coordination service and available bandwidth.

## Functional scope
- Photos: background camera/selected-folder backup, durable transfer, originals by default, timeline, search, albums, favorites, duplicates, metadata, sharing, optimized copies and verified free-device-space.
- Drive: files/folders, version history, recycle bin, previews, search, resumable transfer, sync/conflicts, offline and access controls.
- Media: personal/shared movies, shows, music, videos, metadata, direct play, transcoding, subtitles, resume, offline and supported casting.
- Imports: user-authorized URLs, formats/quality, bounded durable download jobs, registration and offline transfer. No dependence on unauthorized download or ad suppression. Email provider client is future scope; residential mail delivery is not part of v0.1.
- Family: individual accounts, private/shared data, invitations, per-user and shared quotas, device management, optional delegated admin, multiple independently owned servers.
- Protection: independent versioned backups, verified restoration, encrypted cross-household replication, keys/recovery, migration, capacity/drive-health warnings.
- Host: installer, service lifecycle, updates/rollback, diagnostics, power/reboot handling, disk selection, gaming profiles and workload scheduling, permission-aware administration.
- Presentation: one Marb app and one web UI; no required upstream UI or separate service login for ordinary users.

## Architecture baseline
ASP.NET Core/.NET 10 gateway and modular backend, PostgreSQL (separate service DB/role as appropriate), Flutter/Dart app, SvelteKit/TypeScript web, SQLite/device secure storage as appropriate. Reuse real upstream APIs and executables. Prefer Immich photo engine, Nextcloud files, Jellyfin media, FFmpeg/libvips processing, Restic backups, official Tailscale, optional Caddy. Pin verified compatible upstream releases and digests; don't assume today's API or release. Use established packages for security and platform functions. Fork or vendor only if needed, with exact upstream commit and license compliance; do not create unrelated repos. No project-wide license choice has been authorized; document obligations and ask owner before applying one or making production distributions. Repo is public: no real private files, credentials, home IPs or telemetry in commits, fixtures, logs or issues.

## First integrated release
End-to-end Windows install (and equivalent Linux deployment), authenticated Android pairing, real camera backup and hash verification, file upload/download, media playback, quota isolation, backup/restore, reboot/service recovery, accessible web and mobile navigation. Full feature lanes develop toward the charter in parallel, but never hide partial support behind a successful UI. Distinguish dev artifacts from production releases. The project does not yet contain working product code at this seed commit.
