"""Export remaining GARbro-Mod Formats.dat schemes into Wave6Schemes.json (MIT).

Source: https://github.com/nanami5270/GARbro-Mod/blob/master/ArcFormats/Resources/Formats.dat
Output: src/GalForge.Engines.Classic/Resources/Wave6Schemes.json

Zero BinaryFormatter at runtime: parses NRBF via scripts/parse_nrbf.py and emits
clean JSON with raw byte arrays base64-encoded.
"""

from __future__ import annotations

import argparse
import base64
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
OUTPUT = SCRIPT_DIR.parents[0] / "src/GalForge.Engines.Classic/Resources/Wave6Schemes.json"

TARGET_TAGS = [
    "ADS", "AIR", "AM/Leaf",
    "APP/Csystem", "ARC/Cyberworks", "ARC/Cyberworks/2", "ARC/Csystem", "ARC/Csystem/2", "DATA/Csystem",
    "ARC/AI5WIN", "DAT/AI5WIN",
    "ARC/AZ", "ARC/AZ/encrypted",
    "ARC/RPM", "ARC/Tactics/2", "ARCG", "AVC",
    "BDT", "PAK/AGSI",
    "BIN/IDX", "BIN/PAC",
    "CG/ACTGS", "CG/ACTGS/2", "DAT/ACTGS",
    "CMP", "CRZ", "CSAF", "DAT/AGS", "DAT/RepiPack", "DAT/SPEED", "DPK", "DPM",
    "FJSYS", "FPD", "FPK/MOONHIR", "GAL", "IKURA/GDL", "KCAP", "MBL", "MCG", "MED", "MGPK",
    "PAK/LEAF", "PAK/MORNING", "PAZ", "PBZ", "PCK/TAMAMO", "PKG/2", "PKZ",
    "PP/ILLUSION", "SERAPH/ARCH", "TCD",
]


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


def _serialize(val: Any, deref: Any, seen: set[int]) -> Any:
    if isinstance(val, parse_nrbf.Ref):
        oid = val.id
        if oid in seen:
            return None
        val = deref(val)
        if isinstance(val, (dict, list)):
            seen = seen | {oid}
    if val is None or isinstance(val, (bool, int, float, str)):
        return val
    if isinstance(val, (bytes, bytearray)):
        return {"$b64": base64.b64encode(bytes(val)).decode("ascii")}
    if isinstance(val, list):
        return [_serialize(x, deref, seen) for x in val]
    if isinstance(val, dict):
        if "__array__" in val:
            arr = val["__array__"]
            if isinstance(arr, (bytes, bytearray)):
                return {"$b64": base64.b64encode(bytes(arr)).decode("ascii")}
            if isinstance(arr, list):
                # Compact byte arrays if element type is byte or all ints 0..255 with len > 32 and __elem__ == Byte
                elem_type = str(val.get("__elem__", ""))
                if "Byte" in elem_type and all(isinstance(x, int) and 0 <= x <= 255 for x in arr):
                    return {"$b64": base64.b64encode(bytes(arr)).decode("ascii")}
                return [_serialize(x, deref, seen) for x in arr]
            return _serialize(arr, deref, seen)
        if "KeyValuePairs" in val:
            pairs_obj = deref(val["KeyValuePairs"])
            pairs = pairs_obj["__array__"] if isinstance(pairs_obj, dict) and "__array__" in pairs_obj else []
            entries = []
            for p in pairs:
                dp = deref(p)
                if isinstance(dp, dict) and "key" in dp and "value" in dp:
                    k = _serialize(dp["key"], deref, seen)
                    v = _serialize(dp["value"], deref, seen)
                    entries.append({"k": k, "v": v})
            if all(isinstance(e["k"], str) for e in entries):
                return {e["k"]: e["v"] for e in entries}
            return {"$pairs": entries}
        # System.Collections.Generic.List`1
        if "_items" in val and "_size" in val:
            items_obj = deref(val["_items"])
            size = int(deref(val["_size"]))
            arr = items_obj.get("__array__", []) if isinstance(items_obj, dict) else []
            return [_serialize(x, deref, seen) for x in arr[:size]]
        out: dict[str, Any] = {}
        tname = val.get("__type__")
        if tname:
            out["$type"] = str(tname).replace("GameRes.Formats.", "")
        for k, v in val.items():
            if k.startswith("__"):
                continue
            out[k] = _serialize(v, deref, seen)
        return out
    return str(val)


def export_wave6(raw: bytes, source_label: str) -> dict[str, Any]:
    db, reader = _load_db(raw)

    def deref(value: Any) -> Any:
        while isinstance(value, parse_nrbf.Ref):
            value = reader.objects[value.id]
        return value

    def map_items(value: Any) -> list[Any]:
        obj = deref(value)
        if "__array__" in obj:
            return obj["__array__"]
        return deref(obj["KeyValuePairs"])["__array__"]

    found: dict[str, Any] = {}
    for pair in map_items(db["SchemeMap"]):
        pair = deref(pair)
        if not isinstance(pair, dict) or "key" not in pair or "value" not in pair:
            continue
        tag = deref(pair["key"])
        if tag in TARGET_TAGS:
            found[tag] = _serialize(pair["value"], deref, set())

    missing = [t for t in TARGET_TAGS if t not in found]
    if missing:
        print("Warning: missing tags:", missing, file=sys.stderr)

    return {
        "Version": int(deref(db["Version"])),
        "Provenance": {
            "Source": "GARbro-Mod (MIT License)",
            "Repository": "https://github.com/nanami5270/GARbro-Mod",
            "FormatFile": "ArcFormats/Resources/Formats.dat",
            "Input": source_label,
        },
        "Schemes": dict(sorted(found.items())),
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input", type=Path, default=None, help="Local Formats.dat path instead of downloading from GARbro-Mod")
    parser.add_argument("--output", type=Path, default=OUTPUT)
    args = parser.parse_args()
    source_label = args.input.name if args.input else URL
    with (args.input.open("rb") if args.input else urllib.request.urlopen(URL, timeout=30)) as stream:
        raw = stream.read((16 << 20) + 1)
    if len(raw) > 16 << 20:
        raise ValueError("Input exceeds 16 MiB")
    doc = export_wave6(raw, source_label)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(doc, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")
    print(f"Exported {len(doc['Schemes'])} schemes to {args.output} ({args.output.stat().st_size:,} bytes)")


if __name__ == "__main__":
    main()
