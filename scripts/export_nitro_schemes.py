"""Export Nitroplus NPA and NPK archive schemes from GARbro-Mod Formats.dat (MIT).

Source: https://github.com/nanami5270/GARbro-Mod/blob/master/ArcFormats/Resources/Formats.dat
Input : Optional local Formats.dat path; downloads from GitHub if omitted.
Output: src/GalForge.Engines.Classic/Resources/NitroSchemes.json

Zero BinaryFormatter at runtime: parses NRBF via scripts/parse_nrbf.py and emits
compact, deterministic JSON containing all NPA schemes and NPK keys with provenance.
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
import parse_nrbf as nrbf  # noqa: E402

FORMATS_DAT_URL = (
    "https://raw.githubusercontent.com/nanami5270/GARbro-Mod/master/"
    "ArcFormats/Resources/Formats.dat"
)
DEFAULT_OUTPUT = (
    SCRIPT_DIR.parents[0]
    / "src"
    / "GalForge.Engines.Classic"
    / "Resources"
    / "NitroSchemes.json"
)
MAX_INPUT_BYTES = 16 << 20
MAX_DECOMPRESSED_BYTES = 64 << 20


def _load_db(raw: bytes) -> tuple[dict[str, Any], nrbf.Reader]:
    if len(raw) < 12 or not raw.startswith(b"GARbroDB"):
        raise ValueError("Expected GARbroDB header in Formats.dat")
    inflater = zlib.decompressobj()
    data = inflater.decompress(raw[12:], MAX_DECOMPRESSED_BYTES)
    if not inflater.eof:
        raise ValueError("Truncated or oversized Formats.dat zlib stream")
    reader = nrbf.Reader(data)
    while reader.p < len(data) and reader.end_offset is None:
        start = reader.p
        reader.record()
        if reader.p <= start:
            raise ValueError("NRBF reader made no progress")
    root = next(
        (obj for obj in reader.objects.values() if isinstance(obj, dict) and "SchemeMap" in obj),
        None,
    )
    if root is None:
        raise ValueError("No root SchemeMap object found in Formats.dat")
    return root, reader


def _export_npa(node: dict[str, Any], deref: Any, items: Any) -> dict[str, Any]:
    schemes: list[dict[str, Any]] = []
    for raw_pair in items(node["KnownSchemes"]):
        pair = deref(raw_pair)
        title = str(deref(pair["key"]))
        obj = deref(pair["value"])
        if not isinstance(obj, dict):
            raise ValueError(f"Unexpected NPA scheme entry for {title!r}")
        title_id_obj = deref(obj["TitleId"])
        title_id = int(title_id_obj["value__"]) if isinstance(title_id_obj, dict) else int(title_id_obj)
        name_key = int(deref(obj["NameKey"])) & 0xFFFFFFFF
        order_obj = deref(obj["Order"])
        if not isinstance(order_obj, dict) or "__array__" not in order_obj:
            raise ValueError(f"Missing Order byte array for NPA scheme {title!r}")
        order = bytes(int(b) & 0xFF for b in order_obj["__array__"])
        if len(order) < 16 or (len(order) > 16 and len(order) % 2 != 0):
            raise ValueError(f"Unexpected Order length {len(order)} for NPA scheme {title!r}")
        schemes.append(
            {
                "title": title,
                "titleId": title_id,
                "nameKey": name_key,
                "order": order.hex(),
            }
        )
    schemes.sort(key=lambda s: (s["titleId"], s["title"]))
    return {"knownSchemes": schemes}


def _export_npk(node: dict[str, Any], deref: Any, items: Any) -> dict[str, Any]:
    known_keys: dict[str, str] = {}
    for raw_pair in items(node["KnownKeys"]):
        pair = deref(raw_pair)
        title = str(deref(pair["key"]))
        arr_obj = deref(pair["value"])
        if not isinstance(arr_obj, dict) or "__array__" not in arr_obj:
            raise ValueError(f"Missing NPK key byte array for {title!r}")
        key_bytes = bytes(int(b) & 0xFF for b in arr_obj["__array__"])
        if len(key_bytes) not in (16, 24, 32):
            raise ValueError(f"Unexpected AES key length {len(key_bytes)} for NPK title {title!r}")
        known_keys[title] = key_bytes.hex()
    return {"knownKeys": dict(sorted(known_keys.items()))}


def export_nitro(raw: bytes) -> dict[str, Any]:
    db, reader = _load_db(raw)

    def deref(value: Any) -> Any:
        while isinstance(value, nrbf.Ref):
            value = reader.objects[value.id]
        return value

    def items(value: Any) -> list[Any]:
        obj = deref(value)
        if "__array__" in obj:
            return obj["__array__"]
        return deref(obj["KeyValuePairs"])["__array__"]

    scheme_map: dict[str, dict[str, Any]] = {}
    for raw_pair in items(db["SchemeMap"]):
        pair = deref(raw_pair)
        if not isinstance(pair, dict) or "key" not in pair or "value" not in pair:
            continue
        tag = str(deref(pair["key"]))
        if tag in ("NPA", "NPK"):
            scheme_map[tag] = deref(pair["value"])

    for required in ("NPA", "NPK"):
        if required not in scheme_map:
            raise ValueError(f"Missing {required} scheme in Formats.dat")

    return {
        "provenance": {
            "source": "GARbro-Mod (MIT License)",
            "repository": "https://github.com/nanami5270/GARbro-Mod",
            "formatsDatVersion": int(deref(db["Version"])),
            "exporter": "scripts/export_nitro_schemes.py",
        },
        "NPA": _export_npa(scheme_map["NPA"], deref, items),
        "NPK": _export_npk(scheme_map["NPK"], deref, items),
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "formats_dat",
        nargs="?",
        type=Path,
        help="Optional local Formats.dat path instead of downloading from GitHub",
    )
    parser.add_argument("-o", "--output", type=Path, default=DEFAULT_OUTPUT, help="Output JSON path")
    args = parser.parse_args()

    if args.formats_dat is not None:
        with args.formats_dat.open("rb") as stream:
            raw = stream.read(MAX_INPUT_BYTES + 1)
    else:
        with urllib.request.urlopen(FORMATS_DAT_URL, timeout=60) as resp:
            raw = resp.read(MAX_INPUT_BYTES + 1)
    if len(raw) > MAX_INPUT_BYTES:
        raise ValueError("Formats.dat exceeds maximum allowed size")

    payload = export_nitro(raw)
    encoded = json.dumps(payload, ensure_ascii=False, separators=(",", ":")) + "\n"
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(encoded, encoding="utf-8", newline="\n")
    print(
        f"Exported NitroSchemes.json v{payload['provenance']['formatsDatVersion']} "
        f"({len(encoded.encode('utf-8')):,} bytes): "
        f"NPA={len(payload['NPA']['knownSchemes'])} schemes, "
        f"NPK={len(payload['NPK']['knownKeys'])} keys"
    )


if __name__ == "__main__":
    main()
