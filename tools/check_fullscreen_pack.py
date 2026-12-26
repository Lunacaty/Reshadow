"""Fail-closed Godot 4.7 PCK release gate for all authored fullscreen videos.
Run against a candidate PCK before installing; no files are modified.
The source artwork directory is intentionally ignored by Godot's import
scanner, so an ordinary export alone is not proof the videos shipped.
"""
import argparse
import hashlib
import struct
from pathlib import Path

IDS = (
    "gate", "rift", "eclipse", "cathedral", "grimoire", "dragon_storm",
    "aurora", "sigil_forge", "tidal_maelstrom", "crystal_bloom",
    "sword_ascension", "phoenix",
)
MEDIA = Path("src/Ui/Artwork/FullscreenVfx")
REQUIRED = {str(MEDIA / f"full_{key}.ogv").replace("\\", "/") for key in IDS}


def verify(package: Path, project: Path) -> list[str]:
    errors = []
    pack_size = package.stat().st_size
    with package.open("rb") as handle:
        def read(n):
            buf = handle.read(n)
            if len(buf) != n:
                raise ValueError("truncated PCK")
            return buf

        magic, version, major, minor, _, flags, file_base, index = struct.unpack(
            "<4s5I2Q", read(40)
        )
        if (magic, version, major, minor, flags) != (b"GDPC", 4, 4, 7, 2):
            raise ValueError("unadmitted PCK format/flags; update gate deliberately")
        if not 40 <= file_base < index <= pack_size - 4:
            raise ValueError("invalid PCK index/data bounds")
        handle.seek(index)
        count, = struct.unpack("<I", read(4))
        if not 0 < count <= 100000:
            raise ValueError("invalid PCK entry count")
        entries = {}
        for _ in range(count):
            n, = struct.unpack("<I", read(4))
            if not 0 < n <= 65536:
                raise ValueError("invalid path field")
            name = read(n).rstrip(b"\x00").decode("utf-8")
            off, size, md5, entry_flags = struct.unpack("<QQ16sI", read(36))
            if name in entries:
                raise ValueError(f"duplicate PCK path: {name}")
            entries[name] = off, size, md5, entry_flags
        for name in sorted(REQUIRED):
            if name not in entries:
                errors.append(f"MISSING {name}")
                continue
            off, size, md5, entry_flags = entries[name]
            source = project / name
            if entry_flags or not 0 < size <= index - file_base or off > index - file_base - size:
                errors.append(f"invalid video entry: {name}")
                continue
            if not source.is_file() or source.stat().st_size != size:
                errors.append(f"source size mismatch: {name}")
                continue
            handle.seek(file_base + off)
            data = read(size)
            if (
                not data.startswith(b"OggS")
                or hashlib.md5(data).digest() != md5
                or hashlib.sha256(data).digest() != hashlib.sha256(source.read_bytes()).digest()
            ):
                errors.append(f"video bytes/checksum mismatch: {name}")
    return errors


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("pack", type=Path)
    ap.add_argument("--project", type=Path, default=Path(__file__).resolve().parent.parent)
    ns = ap.parse_args()
    try:
        errors = verify(ns.pack, ns.project)
    except (ValueError, OSError, UnicodeError, struct.error) as exc:
        print(f"FAIL: {exc}")
        return 2
    if errors:
        print("\n".join(errors))
        print(f"FAIL: {len(errors)}/{len(REQUIRED)} fullscreen video entries invalid")
        return 1
    print(f"PASS: {len(REQUIRED)}/{len(REQUIRED)} embedded fullscreen OGV byte-identical to source")
    return 0

if __name__ == "__main__":
    raise SystemExit(main())
