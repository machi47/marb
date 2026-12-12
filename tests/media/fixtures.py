#!/usr/bin/env python3
"""Generate only synthetic fixture media; verify the exact FFprobe CLI shape."""
import hashlib
import json
import pathlib
import subprocess
import sys

def run(args):
    return subprocess.run(args, check=True, capture_output=True, timeout=60)

def probe(path):
    return run(["ffprobe", "-v", "error", "-protocol_whitelist", "file,pipe",
                "-format_whitelist", "mov,matroska,webm,mp3,flac,wav,ogg",
                "-probesize", "8388608", "-analyzeduration", "10000000",
                "-show_entries", "format=format_name,size:stream=codec_type,codec_name",
                "-of", "json", "-i", str(path)])

def main():
    if len(sys.argv) != 2:
        raise SystemExit("usage: fixtures.py NEW_DISPOSABLE_DIRECTORY")
    root = pathlib.Path(sys.argv[1])
    root.mkdir(parents=True, exist_ok=False)
    private_a = root / "private-a"
    private_b = root / "private-b"
    shared = root / "shared"
    for path in (private_a, private_b, shared):
        path.mkdir()
    mp4 = private_a / "Marb Synthetic.mp4"
    wav = private_b / "Marb Private Tone.wav"
    srt = private_a / "Marb Synthetic.en.srt"
    run(["ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
         "testsrc2=size=320x180:rate=24", "-f", "lavfi", "-i",
         "sine=frequency=440:sample_rate=48000", "-t", "2", "-c:v", "libx264",
         "-pix_fmt", "yuv420p", "-c:a", "aac", "-movflags", "+faststart", str(mp4)])
    run(["ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
         "sine=frequency=660:sample_rate=48000", "-t", "2", "-c:a", "pcm_s16le", str(wav)])
    srt.write_text("1\n00:00:00,000 --> 00:00:01,500\nSynthetic Marb subtitle.\n", encoding="utf-8")
    transcode = shared / "Marb Synthetic HEVC.mkv"
    run(["ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
         "testsrc2=size=320x180:rate=12", "-t", "2", "-c:v", "libx265",
         "-x265-params", "pools=1:frame-threads=1:log-level=error", str(transcode)])
    bad = root / "invalid.mp4"
    bad.write_bytes(b"not a media file")
    try:
        probe(bad)
    except subprocess.CalledProcessError:
        pass
    else:
        raise RuntimeError("Malformed MP4 accepted")
    manifest = {}
    for path in (mp4, wav, transcode):
        data = json.loads(probe(path).stdout)
        assert int(data["format"]["size"]) == path.stat().st_size
        assert data["streams"]
        manifest[str(path.relative_to(root))] = {
            "bytes": path.stat().st_size, "sha256": hashlib.file_digest(path.open("rb"), "sha256").hexdigest(),
            "streams": data["streams"], "format": data["format"]["format_name"]}
    (root / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(manifest, indent=2))

if __name__ == "__main__":
    main()
