# Nextcloud adapter provenance and qualification

Target **33.0.12** (release 2026-12-10), not a claim of runtime compatibility.
- Release: https://github.com/nextcloud-releases/server/releases/tag/v33.0.12
- Version source (blob ed813fada07e662b25a0dbdd6ad6ae61ace02ae3): https://github.com/nextcloud-releases/server/blob/v33.0.12/version.php
- PUT hashing and checksum metadata behavior (blob 2f844b6519ce8dc9f950118c1515c6d74b097205): https://github.com/nextcloud/server/blob/v33.0.12/apps/dav/lib/Connector/Sabre/File.php
- Chunk assembly/length behavior (blob 8cc8f7d6c61f1395e6d452360bc41a4444f08383): https://github.com/nextcloud/server/blob/v33.0.12/apps/dav/lib/Upload/ChunkingPlugin.php
- Version-specific search docs: https://docs.nextcloud.com/server/33/developer_manual/client_apis/WebDAV/search.html
- Trash and versions docs: https://github.com/nextcloud/documentation/tree/stable33/developer_manual/client_apis/WebDAV (read trashbin.rst and versions.rst via connector).
- License: server AGPL-3.0-only (see source headers and upstream COPYING). This module is an independent HTTP client, no upstream source copied. Lane 03/12 must record exact deployment image digest, source/license obligations and reproducible qualification. No distribution or project license selected here.

Gateway resumability will use bounded append chunks in a Marb-owned spool, then a verified provider staging object and no-overwrite MOVE. This is not Nextcloud native v2 chunking; the latter cannot read staged chunks to verify complete SHA-256 before publishing. Ordinary Nextcloud PUT stores supplied OC-Checksum metadata; that header is not proof of content integrity. A server read-back hash is required. Adapter methods for copy/trash/restore/versions are not authorization to expose those mutations. Provider mount policy, quota deltas, and share lifecycle are coordinated in issue #2.

Provider must be dedicated to Marb, no externally configured mounts/shares, separate account per private scope, no direct clients or external mutations, provider internal network, Nextcloud trash/version app behavior qualified against real instance. No access to private Nextcloud data directory. Path restrictions intentionally reject ambiguous or non-portable legacy names; collisions must not be normalized into another object.

Tagged source verifies `X-NC-Skip-Trashbin: true` for generated staging object cleanup only: https://github.com/nextcloud/server/blob/v33.0.12/apps/files_trashbin/lib/Storage.php (blob 82b7af5a9344b1fe20e7dcd5158ba1fc600a9854, lines 125–130). Never forward client-supplied skip-trash headers or apply to user data. Real runtime purge evidence still required.
