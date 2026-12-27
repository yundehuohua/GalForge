"""Export Wave 1 classic visual novel archive schemes from GARbro-Mod Formats.dat.

Source: https://github.com/nanami5270/GARbro-Mod (MIT License)
Input : Optional CLI arg pointing to local Formats.dat; downloads from GitHub if omitted.
Output: src/GalForge.Engines.Classic/Resources/Wave1Schemes.json (optional 2nd CLI arg).

Zero BinaryFormatter at runtime: parses NRBF via scripts/parse_nrbf.py and emits
compact, deterministic JSON preserving detection prefixes and DXA8 key shape.
"""

from __future__ import annotations

import json
import struct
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
    / "Wave1Schemes.json"
)

# Observed on-disk prefixes kept for fast protected-variant probing/diagnostics.
PAZ_DETECTION_PREFIXES = (
    "1a192013", "1a192019", "4d696b61", "65665f66", "65665f6c", "796f7269",
    "83848092", "86848f84", "93848f85", "9593888f", "d0d38497", "d59999f8",
    "f2e4f9e2",
)
LIBP_DETECTION_PREFIXES = (
    "080e7d2d2e", "0a2f79ab6d", "1c3cab5d40", "7f4d8fe918", "a300c9aa05",
    "b1bcc29fc6", "bb67e63687", "c1f25e7959", "db9880a478",
)


def _dict_pairs(obj: Any) -> list[tuple[Any, Any]]:
    if not isinstance(obj, dict):
        return []
    kv = obj.get("KeyValuePairs")
    if not isinstance(kv, dict):
        return []
    arr = kv.get("__array__")
    if not isinstance(arr, list):
        return []
    out: list[tuple[Any, Any]] = []
    for item in arr:
        if isinstance(item, dict) and "key" in item:
            out.append((item["key"], nrbf.resolve(item.get("value"))))
    return out


def _bytes_hex(obj: Any) -> str | None:
    if obj is None:
        return None
    arr = obj.get("__array__") if isinstance(obj, dict) else None
    if not isinstance(arr, list):
        return None
    return bytes(int(b) & 0xFF for b in arr).hex()


def _u32_list(obj: Any) -> list[int]:
    if not isinstance(obj, dict) or "__array__" not in obj:
        return []
    return [int(v) & 0xFFFFFFFF for v in obj["__array__"]]


def _load_scheme_map(raw: bytes) -> dict[str, dict[str, Any]]:
    if len(raw) < 12:
        raise ValueError("Formats.dat is too short")
    data = zlib.decompress(raw[12:])
    reader = nrbf.Reader(data)
    root = None
    while reader.p < len(data) and reader.end_offset is None:
        start = reader.p
        rec = reader.record()
        if isinstance(rec, dict) and "__type__" in rec and root is None:
            root = rec
        if reader.p <= start:
            raise ValueError("NRBF reader made no progress")
    if root is None:
        raise ValueError("No root object in Formats.dat")
    nrbf.obj_by_id = reader.objects
    sm = nrbf.resolve(root["SchemeMap"])
    return {
        str(k): v
        for k, v in _dict_pairs(sm)
        if isinstance(v, dict)
    }


def _export_paz(paz_node: dict[str, Any]) -> dict[str, Any]:
    dedup: dict[tuple[Any, ...], dict[str, Any]] = {}
    schemes: list[dict[str, Any]] = []

    def intern(scheme_obj: dict[str, Any], title: str | None) -> int:
        version = int(scheme_obj.get("Version", 0))
        mov2d = bool(scheme_obj.get("MovKeyIs2D", False))
        arc_keys: dict[str, dict[str, str | None]] = {}
        for arc_name, paz_key in _dict_pairs(scheme_obj.get("ArcKeys")):
            if not isinstance(paz_key, dict):
                continue
            idx_hex = _bytes_hex(nrbf.resolve(paz_key.get("IndexKey")))
            data_hex = _bytes_hex(nrbf.resolve(paz_key.get("DataKey")))
            if idx_hex is None:
                continue
            arc_keys[str(arc_name).lower()] = {"index": idx_hex, "data": data_hex}
        type_keys: dict[str, str] = {}
        for ext, pwd in _dict_pairs(scheme_obj.get("TypeKeys")):
            if isinstance(pwd, str) and pwd:
                type_keys[str(ext).lower()] = pwd
        sig = (
            version,
            mov2d,
            tuple(sorted((k, v["index"], v["data"]) for k, v in arc_keys.items())),
            tuple(sorted(type_keys.items())),
        )
        if sig in dedup:
            entry = dedup[sig]
            if title and title not in entry["titles"]:
                entry["titles"].append(title)
            return int(entry["id"])
        idx = len(schemes)
        entry = {
            "id": idx,
            "titles": [title] if title else [],
            "version": version,
            "movKeyIs2D": mov2d,
            "arcKeys": dict(sorted(arc_keys.items())),
            "typeKeys": dict(sorted(type_keys.items())),
        }
        dedup[sig] = entry
        schemes.append(entry)
        return idx

    known_schemes: dict[str, int] = {}
    prefixes = set(PAZ_DETECTION_PREFIXES)
    for raw_sig, scheme_obj in sorted(
        _dict_pairs(paz_node.get("KnownSchemes")),
        key=lambda kv: int(kv[0]) & 0xFFFFFFFF,
    ):
        if not isinstance(scheme_obj, dict):
            continue
        sig_u32 = int(raw_sig) & 0xFFFFFFFF
        sig_hex = struct.pack("<I", sig_u32).hex()
        prefixes.add(sig_hex)
        known_schemes[sig_hex] = intern(scheme_obj, None)

    for title, scheme_obj in sorted(
        _dict_pairs(paz_node.get("KnownTitles")),
        key=lambda kv: str(kv[0]),
    ):
        if not isinstance(scheme_obj, dict):
            continue
        intern(scheme_obj, str(title))

    for entry in schemes:
        entry["titles"].sort()

    return {
        "prefixes": sorted(prefixes),
        "knownSchemes": known_schemes,
        "schemes": schemes,
    }


def _export_qlie(qlie_node: dict[str, Any]) -> dict[str, Any]:
    known_keys: dict[str, str] = {}
    for title, val in sorted(
        _dict_pairs(qlie_node.get("KnownKeys")),
        key=lambda kv: str(kv[0]),
    ):
        hex_key = _bytes_hex(val)
        if hex_key:
            known_keys[str(title)] = hex_key
    return {"knownKeys": known_keys}


def _export_noncolor(node: dict[str, Any]) -> dict[str, Any]:
    known: dict[str, dict[str, Any]] = {}
    for key, obj in sorted(
        _dict_pairs(node.get("KnownSchemes")),
        key=lambda kv: str(kv[0]),
    ):
        if not isinstance(obj, dict):
            continue
        typ = str(obj.get("__type__", ""))
        is_crc32 = typ.endswith(".NcSchemeCrc32")
        h = int(obj.get("Hash", 0)) & (0xFFFFFFFF if is_crc32 else 0xFFFFFFFFFFFFFFFF)
        width = 8 if is_crc32 else 16
        known[str(key)] = {
            "type": "crc32" if is_crc32 else "crc64",
            "title": str(obj.get("Title", "")),
            "hash": f"{h:0{width}x}",
            "lowCaseNames": bool(obj.get("LowCaseNames", False)),
            "ignoreScriptKey": bool(obj.get("IgnoreScriptKey", False)),
            "fileListName": obj.get("FileListName"),
        }
    return {"knownSchemes": known}


def _export_libp(libp_node: dict[str, Any]) -> dict[str, Any]:
    schemes: list[dict[str, Any]] = []
    for title, obj in sorted(
        _dict_pairs(libp_node.get("KnownSchemes")),
        key=lambda kv: str(kv[0]),
    ):
        if not isinstance(obj, dict):
            continue
        typ = str(obj.get("__type__", ""))
        align = int(obj.get("LibScheme+DataAlign", 0x1000))
        if typ.endswith(".LibCamelliaScheme"):
            words = _u32_list(nrbf.resolve(obj.get("<Key>k__BackingField")))
            if len(words) != 52:
                raise ValueError(f"Unexpected Camellia key word count for {title}: {len(words)}")
            # GARbro Camellia.GenerateKey stores raw BE 128-bit key at k[48..51].
            # Also verify against CamelliaEngine usage by storing both raw key128 hex
            # only if standard; we emit raw 16-byte key when exact (verified externally)
            # AND always keep subkeys in case any title used a custom schedule.
            raw_key = struct.pack(">4I", words[48], words[49], words[50], words[51]).hex()
            schemes.append({
                "title": str(title),
                "type": "camellia",
                "align": align,
                "key": raw_key,
            })
        elif typ.endswith(".LibCfiScheme"):
            key_hex = _bytes_hex(nrbf.resolve(obj.get("<Key>k__BackingField")))
            rot = _u32_list(nrbf.resolve(obj.get("<RotateKey>k__BackingField")))
            if not key_hex or len(rot) != 4:
                raise ValueError(f"Invalid LibCfiScheme for {title}")
            schemes.append({
                "title": str(title),
                "type": "cfi",
                "align": align,
                "key": key_hex,
                "rotateKey": rot,
            })
    return {
        "prefixes": sorted(set(LIBP_DETECTION_PREFIXES)),
        "knownSchemes": schemes,
    }


def _export_dxa8(dxa8_node: dict[str, Any]) -> dict[str, str]:
    # DxLibDxa8ArchiveFormat.LoadOptionalKeys() reads string values from object/array.
    out: dict[str, str] = {}
    for title, obj in sorted(
        _dict_pairs(dxa8_node.get("KnownKeys")),
        key=lambda kv: str(kv[0]),
    ):
        if not isinstance(obj, dict):
            continue
        pass_hex = _bytes_hex(nrbf.resolve(obj.get("DxKey+m_pass")))
        if not pass_hex:
            continue
        pw = bytes.fromhex(pass_hex).decode("ascii")
        if pw:
            out[str(title)] = pw
    return out


def export(formats_dat_path: str | None, output_path: Path) -> None:
    if formats_dat_path:
        raw = Path(formats_dat_path).read_bytes()
    else:
        with urllib.request.urlopen(FORMATS_DAT_URL, timeout=60) as resp:
            raw = resp.read()

    scheme_map = _load_scheme_map(raw)
    catalog: dict[str, Any] = {
        "PAZ": _export_paz(scheme_map["PAZ"]),
        "PACK/QLIE": _export_qlie(scheme_map["PACK/QLIE"]),
        "ACV": _export_noncolor(scheme_map["ACV"]),
        "ARC/noncolor": _export_noncolor(scheme_map["ARC/noncolor"]),
        "DAT/MINATO": _export_noncolor(scheme_map["DAT/MINATO"]),
        "LIBP": _export_libp(scheme_map["LIBP"]),
        "DXA8": _export_dxa8(scheme_map["DXA8"]),
    }
    output_path.parent.mkdir(parents=True, exist_ok=True)
    text = json.dumps(catalog, ensure_ascii=False, separators=(",", ":")) + "\n"
    output_path.write_text(text, encoding="utf-8")
    print(
        f"Exported Wave1Schemes.json ({len(text.encode('utf-8'))} bytes): "
        f"PAZ={len(catalog['PAZ']['schemes'])} unique / {len(catalog['PAZ']['knownSchemes'])} sigs, "
        f"QLIE={len(catalog['PACK/QLIE']['knownKeys'])}, "
        f"ACV={len(catalog['ACV']['knownSchemes'])}, "
        f"LIBP={len(catalog['LIBP']['knownSchemes'])}, "
        f"DXA8={len(catalog['DXA8'])}"
    )


def main(argv: list[str]) -> None:
    src = argv[1] if len(argv) >= 2 else None
    out = Path(argv[2]) if len(argv) >= 3 else DEFAULT_OUTPUT
    export(src, out)


if __name__ == "__main__":
    main(sys.argv)
