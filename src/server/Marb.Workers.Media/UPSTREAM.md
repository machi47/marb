# Native tool identity and deployment

The worker accepts absolute executable paths, exact version token and SHA-256 for FFmpeg,
FFprobe and optional libvips. No PATH search, download-on-demand, shell, user-controlled flags,
or unverified binary is allowed. The host installer owns immutable executable locations,
transitive library/digest provenance and sandboxing. A configured hash alone does not establish
a trusted supply chain. Production manifest/installer distribution is not yet approved.

Verified upstream references:
- FFmpeg 7.1 branch: https://ffmpeg.org/download.html ; 7.1.6 (2026-12-01) is the newer
  release on that branch. Source https://ffmpeg.org/releases/ffmpeg-7.1.6.tar.xz and
  detached signatures from official site. Local fixture runner is Debian 7.1.5-0+deb13u1,
  NOT a production release qualification. FFmpeg is principally LGPL-2.1-or-later;
  builds with GPL components such as libx264 are GPL. See https://ffmpeg.org/legal.html .
- libvips v8.18.8 release https://github.com/libvips/libvips/releases/tag/v8.18.8 ;
  license LGPL-2.1-or-later, see upstream COPYING. Optional Linux PNG pipe path is
  implemented but not runtime qualified here; FFmpeg CPU PNG fallback is available.
- Brotli uses the .NET runtime implementation, no separate binary; RFC 7932.

Do not copy local runner checksums into production configuration. The deployment owner
must pin the exact per-platform executable AND dependency artifacts, verify upstream
signatures/checksums, document GPL/LGPL obligations, and run the qualification suite
with the actual package. No production distribution or project-wide license is authorized.

Security: use a restricted service identity and OS-enforced filesystem/network/process,
memory, CPU and disk quotas for native tools. FFmpeg protocol and format whitelists,
bounded pipe writes, thread limits, timeout and digest verification are defense in depth,
not a sandbox. Native codec service must remain unavailable until a qualified host
runner is injected. Standard MP4 requires ISeekableNativeProcessRunner with OS-enforced
hard file-size and aggregate workspace limits (e.g. Linux RLIMIT_FSIZE plus filesystem
quota). FFmpeg -fs is approximate and is not a quota mechanism. Without this runner,
the pipe-based fallback accepts video-only input; AAC/subtitle jobs fail explicitly. LocalDevelopmentProcessRunner is for synthetic tests only.

Static PNG IDAT repacking uses the .NET runtime's ZLibStream (zlib/DEFLATE), not a custom image encoder. PNG framing follows the W3C PNG specification (https://www.w3.org/TR/png-3/); every non-IDAT chunk is preserved verbatim, while pinned FFmpeg/FFprobe independently verify decoded RGBA pixels. See PngLosslessRepacker.cs for the narrow accepted profile. Animated, palette, interlaced, non-8-bit and unknown unsafe chunks are rejected. No size saving is asserted until a strictly smaller output is measured.
