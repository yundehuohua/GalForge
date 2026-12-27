"""Export Wave 3 classic image schemes (Majiro RCT, E-mote PSB keys) from GARbro-Mod (MIT).

Source: https://github.com/nanami5270/GARbro-Mod/blob/master/ArcFormats/Resources/Formats.dat
Output: src/GalForge.Engines.Classic/Resources/Wave3Schemes.json

Zero BinaryFormatter at runtime: parses NRBF via scripts/parse_nrbf.py and emits
clean JSON containing the MIT GARbro-Mod provenance metadata and RCT KnownKeys.
"""

from __future__ import annotations

import argparse
import json
import sys
import urllib.request
import zlib
from pathlib import Path
from typing import Any

SCRIPT_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SCRIPT_DIR))
import parse_nrbf  # noqa: E402

URL = "https://raw.githubusercontent.com/nanami5270/GARbro-Mod/master/ArcFormats/Resources/Formats.dat"
OUTPUT = SCRIPT_DIR.parents[0] / "src/GalForge.Engines.Classic/Resources/Wave3Schemes.json"
TYPES = {
    "RCT": "Majiro.RctScheme",
    "PSB/EMOTE": "Emote.PsbScheme",
}


def _load_db(raw: bytes) -> tuple[dict[str, Any], parse_nrbf.Reader]:
    if not raw.startswith(b"GARbroDB"):
        raise ValueError("Expected GARbroDB header")
    inflater = zlib.decompressobj()
    data = inflater.decompress(raw[12:], 64 << 20)
    if not inflater.eof:
        raise ValueError("Truncated or oversized Formats.dat stream")
    reader = parse_nrbf.Reader(data)
    while reader.end_offset is None:
        start = reader.p
        reader.record()
        if reader.p <= start:
            raise ValueError("NRBF reader made no progress")
    db = next(obj for obj in reader.objects.values() if isinstance(obj, dict) and "SchemeMap" in obj)
    return db, reader


def _export_rct(scheme: dict[str, Any], deref: Any, items: Any) -> dict[str, Any]:
    exported: dict[str, str] = {}
    pairs = items(scheme["KnownKeys"])
    for pair in pairs:
        pair = deref(pair)
        title = str(deref(pair["key"]))
        password = str(deref(pair["value"]))
        if not password:
            continue
        exported[title] = password
    return {
        "Type": TYPES["RCT"],
        "SourceCounts": {"KnownKeys": len(pairs)},
        "KnownKeys": exported,
    }


def _export_psb(scheme: dict[str, Any], deref: Any) -> dict[str, Any]:
    raw = deref(scheme["KnownKeys"])
    keys = [int(deref(item)) for item in raw["__array__"] if int(deref(item)) != 0]
    return {
        "Type": TYPES["PSB/EMOTE"],
        "SourceCounts": {"KnownKeys": len(keys)},
        "KnownKeys": keys,
    }


def export_wave3(raw: bytes, source_label: str) -> dict[str, Any]:
    db, reader = _load_db(raw)

    def deref(value: Any) -> Any:
        while isinstance(value, parse_nrbf.Ref):
            value = reader.objects[value.id]
        return value

    def items(value: Any) -> list[Any]:
        obj = deref(value)
        if "__array__" in obj:
            return obj["__array__"]
        return deref(obj["KeyValuePairs"])["__array__"]

    schemes: dict[str, dict[str, Any]] = {}
    for pair in items(db["SchemeMap"]):
        pair = deref(pair)
        if not isinstance(pair, dict) or "key" not in pair or "value" not in pair:
            continue
        tag = deref(pair["key"])
        if tag in TYPES:
            schemes[tag] = deref(pair["value"])

    for tag, typename in TYPES.items():
        if tag not in schemes:
            raise ValueError(f"Missing scheme tag {tag} in Formats.dat")
        if schemes[tag]["__type__"] != "GameRes.Formats." + typename:
            raise ValueError(f"Unexpected type for {tag}: {schemes[tag]['__type__']}")

    return {
        "Version": int(deref(db["Version"])),
        "MetadataOnly": False,
        "Provenance": {
            "Source": "GARbro-Mod (MIT License)",
            "Repository": "https://github.com/nanami5270/GARbro-Mod",
            "FormatFile": "ArcFormats/Resources/Formats.dat",
            "Input": source_label,
        },
        "RCT": _export_rct(schemes["RCT"], deref, items),
        "PSB": _export_psb(schemes["PSB/EMOTE"], deref),
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("formats_dat", nargs="?", type=Path, help="Local Formats.dat path instead of download")
    parser.add_argument("-o", "--output", type=Path, default=OUTPUT, help="Output JSON path")
    args = parser.parse_args()
    source_label = args.formats_dat.name if args.formats_dat else URL
    with (args.formats_dat.open("rb") if args.formats_dat else urllib.request.urlopen(URL, timeout=30)) as stream:
        raw = stream.read((16 << 20) + 1)
    if len(raw) > 16 << 20:
        raise ValueError("Input exceeds 16 MiB")
    payload = export_wave3(raw, source_label)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    encoded = json.dumps(payload, separators=(",", ":"), ensure_ascii=False)
    args.output.write_text(encoded + "\n", encoding="utf-8", newline="\n")
    print(
        f"Exported v{payload['Version']} -> {args.output} ({len(encoded):,} bytes): "
        f"RCT={len(payload['RCT']['KnownKeys'])} PSB={len(payload['PSB']['KnownKeys'])}"
    )


if __name__ == "__main__":
    main()
