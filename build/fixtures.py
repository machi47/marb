"""Deterministic synthetic content. No external dependencies or personal data."""
import argparse
import hashlib
import json
from pathlib import Path
import struct
import wave
import zlib


def chunk(kind, data):
    return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))


def create(root):
    root.mkdir(parents=True, exist_ok=True)
    if any(root.iterdir()):
        raise ValueError("Fixture directory must be empty")
    rgb = bytes([0, 200, 60, 100, 10, 220, 40])
    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 2, 1, 8, 2, 0, 0, 0))
    png += chunk(b"IDAT", zlib.compress(rgb, 9)) + chunk(b"IEND", b"")
    (root / "camera.png").write_bytes(png)
    (root / "document.txt").write_bytes(b"Marb synthetic household fixture\n")
    with (root / "transfer.bin").open("wb") as f:
        for i in range(32769):
            f.write(hashlib.sha256(b"Marb fixture v1" + i.to_bytes(4, "big")).digest())
    with wave.open(str(root / "tone.wav"), "wb") as f:
        f.setparams((1, 2, 8000, 0, "NONE", "not compressed"))
        f.writeframes(b"".join(struct.pack("<h", 1000 if i % 20 < 10 else -1000) for i in range(8000)))
    manifest = {p.name: {"bytes": p.stat().st_size, "sha256": hashlib.sha256(p.read_bytes()).hexdigest()}
                for p in sorted(root.iterdir())}
    (root / "manifest.json").write_text(json.dumps(manifest, sort_keys=True, indent=2) + "\n", encoding="utf-8")
    return manifest


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("output", type=Path)
    create(parser.parse_args().output)
