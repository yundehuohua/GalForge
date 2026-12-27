"""Export GARbro-Mod XP3 encryption schemes to GalForge resources.

Source: https://github.com/nanami5270/GARbro-Mod (MIT)
Input : ArcFormats/Resources/Formats.dat (NRBF, zlib-compressed after 12-byte header)
Outputs:
  - src/GalForge.Engines.Classic/Resources/Xp3CxSchemes.bin (XCS2 binary resource)
  - src/GalForge.Engines.Classic/Resources/Xp3ExtraSchemes.json (deduplicated non-Cx schemes)
"""

from __future__ import annotations

import argparse
import glob
import json
import os
import struct
import sys
import urllib.request
import zlib
from pathlib import Path
from typing import Any

SCRIPT_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parent
sys.path.insert(0, str(SCRIPT_DIR))
import parse_nrbf as nrbf  # noqa: E402

GITHUB_URL = "https://raw.githubusercontent.com/nanami5270/GARbro-Mod/master/ArcFormats/Resources/Formats.dat"
DEFAULT_CX_OUTPUT = REPO_ROOT / "src/GalForge.Engines.Classic/Resources/Xp3CxSchemes.bin"
DEFAULT_EXTRA_OUTPUT = REPO_ROOT / "src/GalForge.Engines.Classic/Resources/Xp3ExtraSchemes.json"

CX_KIND_BY_TYPE = {
    "CxEncryption": 0,
    "SenrenCxCrypt": 1,
    "CabbageCxCrypt": 2,
    "NanaCxCrypt": 3,
    "RiddleCxCrypt": 4,
}

DEFAULT_RIDDLE_KEY1 = 0xAAAAAAAA
DEFAULT_RIDDLE_KEY2 = 0x55555555

EXTRA_ALGO_BY_TYPE = {
    "NoCrypt": "nocrypt",
    "HashCrypt": "hash",
    "FlyingShineCrypt": "flyingshine",
    "AkabeiCrypt": "akabei",
    "MadoCrypt": "mado",
    "PoringSoftCrypt": "poringsoft",
    "DieselmineCrypt": "dieselmine",
    "AppliqueCrypt": "applique",
    "NatsupochiCrypt": "natsupochi",
    "NephriteCrypt": "nephrite",
    "SmxCrypt": "smx",
    "SourireCrypt": "sourire",
    "SmileCrypt": "smile",
    "XorCrypt": "xor",
    "PinPointCrypt": "pinpoint",
    "HighRunningCrypt": "highrunning",
    "MizukakeCrypt": "mizukake",
    "HybridCrypt": "hybrid",
    "AlteredPinkCrypt": "alteredpink",
    "DameganeCrypt": "damegane",
    "ExaCrypt": "exa",
    "FateCrypt": "fate",
    "FestivalCrypt": "festival",
    "HaikuoCrypt": "haikuo",
    "HibikiCrypt": "hibiki",
    "KissCrypt": "kiss",
    "OkibaCrypt": "okiba",
    "PuCaCrypt": "puca",
    "SeitenCrypt": "seiten",
    "StripeCrypt": "stripe",
    "TokidokiCrypt": "tokidoki",
    "YuzuCrypt": "yuzu",
    "HoneyCombCrypt": "honeycomb",
    "Kano2Crypt": "kano2",
    "MiburoCrypt": "miburo",
    "SyangrilaSmartCrypt": "syangrilasmart",
    "NekoWorksCrypt": "nekoworks",
    "NinkiSeiyuuCrypt": "ninkiseiyuu",
}

HASH_AFTER_CRYPT_ALGOS = {"fate", "mizukake", "tokidoki"}

SKIPPED_EXTERNAL_LIST_TYPES = {
    "PureMoreCrypt",
    "RhapsodyCrypt",
    "ChainReactionCrypt",
    "ChocolatCrypt",
    "HachukanoCrypt",
    "SisMikoCrypt",
    "XanaduCrypt",
}

SKIPPED_OTHER_TYPES = {"HxCrypt", "HxCryptLite"}


def _load_xp3_schemes(raw: bytes) -> tuple[int, list[tuple[str, dict[str, Any]]]]:
    if not raw.startswith(b"GARbroDB"):
        raise ValueError("Expected GARbroDB header")
    inflater = zlib.decompressobj()
    data = inflater.decompress(raw[12:], 64 << 20)
    if not inflater.eof:
        raise ValueError("Truncated or oversized Formats.dat stream")
    reader = nrbf.Reader(data)
    root = None
    while reader.p < len(data) and reader.end_offset is None:
        start = reader.p
        record = reader.record()
        if isinstance(record, dict) and "__type__" in record and root is None:
            root = record
        if reader.p <= start:
            raise ValueError("NRBF reader made no progress")
    if root is None:
        raise ValueError("Missing NRBF root record")
    nrbf.obj_by_id = reader.objects
    version = int(nrbf.resolve(root.get("Version", 0)))
    scheme_map = nrbf.resolve(root["SchemeMap"])
    xp3 = next(
        item["value"]
        for item in scheme_map["KeyValuePairs"]["__array__"]
        if isinstance(item, dict) and item.get("key") == "XP3"
    )
    schemes = [
        (str(item["key"]), nrbf.resolve(item["value"]))
        for item in xp3["KnownSchemes"]["KeyValuePairs"]["__array__"]
        if isinstance(item, dict)
    ]
    return version, schemes


def _get_field(value: dict[str, Any], field_name: str, default: Any = None) -> Any:
    if field_name in value and value[field_name] is not None:
        return value[field_name]
    suffix = "+" + field_name
    for key, item in value.items():
        if key.endswith(suffix) and item is not None:
            return item
    return default


def _get_flag(value: dict[str, Any], flag_name: str) -> bool:
    return any(
        flag_name in key and bool(nrbf.resolve(val))
        for key, val in value.items()
    )


def _u32_array(obj: Any, expected_len: int | None, label: str) -> list[int]:
    resolved = nrbf.resolve(obj)
    if not isinstance(resolved, dict) or "__array__" not in resolved:
        raise ValueError(f"{label}: expected array")
    words = [int(w) & 0xFFFFFFFF for w in nrbf.resolve(resolved["__array__"])]
    if expected_len is not None and len(words) != expected_len:
        raise ValueError(f"{label}: unexpected length {len(words)}, expected {expected_len}")
    return words


def _byte_array(obj: Any, expected_len: int | None, label: str) -> list[int]:
    resolved = nrbf.resolve(obj)
    if not isinstance(resolved, dict) or "__array__" not in resolved:
        raise ValueError(f"{label}: expected byte array")
    data = [int(b) & 0xFF for b in nrbf.resolve(resolved["__array__"])]
    if expected_len is not None and len(data) != expected_len:
        raise ValueError(f"{label}: unexpected length {len(data)}, expected {expected_len}")
    return data


def _extract_cx_schemes(pairs: list[tuple[str, dict[str, Any]]]) -> list[dict[str, Any]]:
    schemes: list[dict[str, Any]] = []
    seen: set[Any] = set()

    for name, value in pairs:
        short_type = value.get("__type__", "").rsplit(".", 1)[-1]
        if short_type not in CX_KIND_BY_TYPE:
            continue
        kind = CX_KIND_BY_TYPE[short_type]
        mask = int(_get_field(value, "m_mask")) & 0xFFFFFFFF
        offset = int(_get_field(value, "m_offset")) & 0xFFFFFFFF
        prolog = bytes(_byte_array(_get_field(value, "PrologOrder"), 3, f"{name}.PrologOrder"))
        odd = bytes(_byte_array(_get_field(value, "OddBranchOrder"), 6, f"{name}.OddBranchOrder"))
        even = bytes(_byte_array(_get_field(value, "EvenBranchOrder"), 8, f"{name}.EvenBranchOrder"))

        control_obj = _get_field(value, "ControlBlock")
        words: list[int] | None = None
        if isinstance(control_obj, dict) and control_obj.get("__array__"):
            words = _u32_array(control_obj, 0x400, f"{name}.ControlBlock")

        tpm = nrbf.resolve(_get_field(value, "TpmFileName")) or ""
        startup_flag = _get_flag(value, "StartupTjsNotEncrypted")
        obfuscated_flag = _get_flag(value, "ObfuscatedIndex")

        random_seed = 0
        yuz_key: tuple[int, ...] | None = None
        riddle_key1 = DEFAULT_RIDDLE_KEY1
        riddle_key2 = DEFAULT_RIDDLE_KEY2
        if kind >= 2:
            raw_seed = _get_field(value, "m_random_seed")
            if raw_seed is None:
                raise ValueError(f"{name}: missing m_random_seed")
            random_seed = int(raw_seed) & 0xFFFFFFFF
        if kind >= 3:
            yuz_key = tuple(_u32_array(_get_field(value, "YuzKey"), 6, f"{name}.YuzKey"))
        if kind == 4:
            raw_k1 = _get_field(value, "m_key1")
            raw_k2 = _get_field(value, "m_key2")
            if raw_k1 is not None:
                riddle_key1 = int(raw_k1) & 0xFFFFFFFF
            if raw_k2 is not None:
                riddle_key2 = int(raw_k2) & 0xFFFFFFFF

        dedup_key = (
            kind,
            mask,
            offset,
            prolog,
            odd,
            even,
            random_seed,
            yuz_key,
            riddle_key1,
            riddle_key2,
            tuple(words) if words is not None else None,
            tpm,
            startup_flag,
            obfuscated_flag,
        )
        if dedup_key in seen:
            continue
        seen.add(dedup_key)
        schemes.append({
            "name": name,
            "kind": kind,
            "mask": mask,
            "offset": offset,
            "prolog": prolog,
            "odd": odd,
            "even": even,
            "flags": (1 if startup_flag else 0) | (2 if obfuscated_flag else 0),
            "random_seed": random_seed,
            "yuz_key": list(yuz_key) if yuz_key is not None else None,
            "riddle_key1": riddle_key1,
            "riddle_key2": riddle_key2,
            "control": words,
            "tpm": tpm,
        })

    # Merge locally-extracted schemes (e.g. recovered from an embedded cxdec_tpm.dll).
    for path in sorted(glob.glob(str(SCRIPT_DIR / "scheme_extra_*.json"))):
        extra = json.loads(Path(path).read_text(encoding="utf-8"))
        words = [int(word) & 0xFFFFFFFF for word in extra["controlBlock"]]
        if len(words) != 0x400:
            raise ValueError(f"{path}: unexpected control block size {len(words)}")
        kind = int(extra.get("kind", 0))
        mask = int(extra["mask"]) & 0xFFFFFFFF
        offset = int(extra["offset"]) & 0xFFFFFFFF
        prolog = bytes(extra["prolog"])
        odd = bytes(extra["odd"])
        even = bytes(extra["even"])
        startup_flag = bool(extra.get("startupTjsNotEncrypted", False))
        obfuscated_flag = bool(extra.get("obfuscatedIndex", False))
        random_seed = int(extra.get("randomSeed", 0)) & 0xFFFFFFFF if kind >= 2 else 0
        yuz_key = tuple(int(w) & 0xFFFFFFFF for w in extra["yuzKey"]) if kind >= 3 else None
        riddle_key1 = int(extra.get("riddleKey1", DEFAULT_RIDDLE_KEY1)) & 0xFFFFFFFF
        riddle_key2 = int(extra.get("riddleKey2", DEFAULT_RIDDLE_KEY2)) & 0xFFFFFFFF
        if len(prolog) != 3 or len(odd) != 6 or len(even) != 8:
            raise ValueError(f"{path}: invalid branch order array lengths")
        if kind >= 3 and (yuz_key is None or len(yuz_key) != 6):
            raise ValueError(f"{path}: invalid yuzKey length")
        dedup_key = (
            kind,
            mask,
            offset,
            prolog,
            odd,
            even,
            random_seed,
            yuz_key,
            riddle_key1,
            riddle_key2,
            tuple(words),
            "",
            startup_flag,
            obfuscated_flag,
        )
        if dedup_key in seen:
            continue
        seen.add(dedup_key)
        schemes.append({
            "name": extra["name"],
            "kind": kind,
            "mask": mask,
            "offset": offset,
            "prolog": prolog,
            "odd": odd,
            "even": even,
            "flags": (1 if startup_flag else 0) | (2 if obfuscated_flag else 0),
            "random_seed": random_seed,
            "yuz_key": list(yuz_key) if yuz_key is not None else None,
            "riddle_key1": riddle_key1,
            "riddle_key2": riddle_key2,
            "control": words,
            "tpm": "",
        })

    return schemes


def _write_xcs2(schemes: list[dict[str, Any]], out_path: Path) -> None:
    out_path.parent.mkdir(parents=True, exist_ok=True)
    with out_path.open("wb") as output:
        output.write(b"XCS2")
        output.write(struct.pack("<I", len(schemes)))
        for scheme in schemes:
            name_bytes = scheme["name"].encode("utf-8")
            tpm_bytes = scheme["tpm"].encode("utf-8")
            if len(name_bytes) > 0xFFFF or len(tpm_bytes) > 0xFFFF:
                raise ValueError(f"{scheme['name']}: string exceeds uint16 length")
            kind = int(scheme["kind"])
            output.write(struct.pack("<H", len(name_bytes)))
            output.write(name_bytes)
            output.write(struct.pack("<BII", kind, scheme["mask"], scheme["offset"]))
            output.write(scheme["prolog"])
            output.write(scheme["odd"])
            output.write(scheme["even"])
            output.write(struct.pack("<B", scheme["flags"]))
            if kind >= 2:
                output.write(struct.pack("<I", scheme["random_seed"]))
            if kind >= 3:
                for word in scheme["yuz_key"]:
                    output.write(struct.pack("<I", word))
            if kind == 4:
                output.write(struct.pack("<II", scheme["riddle_key1"], scheme["riddle_key2"]))
            if scheme["control"] is not None:
                output.write(struct.pack("<B", 1))
                for word in scheme["control"]:
                    output.write(struct.pack("<I", word))
            else:
                output.write(struct.pack("<BH", 0, len(tpm_bytes)))
                output.write(tpm_bytes)


def _extract_extra_schemes(
    pairs: list[tuple[str, dict[str, Any]]]
) -> tuple[list[dict[str, Any]], dict[str, int]]:
    entries: list[dict[str, Any]] = []
    seen: set[str] = set()
    unknown_types: dict[str, int] = {}

    for name, value in pairs:
        short_type = value.get("__type__", "").rsplit(".", 1)[-1]
        if short_type in CX_KIND_BY_TYPE or short_type in SKIPPED_EXTERNAL_LIST_TYPES or short_type in SKIPPED_OTHER_TYPES:
            continue
        algo = EXTRA_ALGO_BY_TYPE.get(short_type)
        if algo is None:
            unknown_types[short_type] = unknown_types.get(short_type, 0) + 1
            continue

        startup_flag = _get_flag(value, "StartupTjsNotEncrypted")
        obfuscated_flag = _get_flag(value, "ObfuscatedIndex")
        params: dict[str, Any] = {}

        if algo in ("akabei", "mado"):
            params["seed"] = int(_get_field(value, "m_seed")) & 0xFFFFFFFF
        elif algo == "smx":
            mask = int(_get_field(value, "Mask"))
            key_seq = _byte_array(_get_field(value, "KeySeq"), None, f"{name}.KeySeq")
            if len(key_seq) <= mask + 1:
                raise ValueError(f"{name}: SmxCrypt KeySeq too short for mask {mask}")
            params["mask"] = mask
            params["keySeq"] = key_seq
        elif algo == "smile":
            params["keyXor"] = int(_get_field(value, "m_key_xor")) & 0xFFFFFFFF
            params["firstXor"] = int(_get_field(value, "m_first_xor")) & 0xFF
            params["zeroXor"] = int(_get_field(value, "m_zero_xor")) & 0xFF
        elif algo in ("xor", "stripe"):
            params["key"] = int(_get_field(value, "m_key")) & 0xFF
        elif algo == "puca":
            hash_table = _get_field(value, "HashTable")
            key_table = _get_field(value, "KeyTable")
            if hash_table is not None and key_table is not None:
                ht = _u32_array(hash_table, None, f"{name}.HashTable")
                kt = _byte_array(key_table, len(ht), f"{name}.KeyTable")
                params["hashTable"] = ht
                params["keyTable"] = kt
        elif algo == "nekoworks":
            default_key = _byte_array(_get_field(value, "DefaultKey"), None, f"{name}.DefaultKey")
            if len(default_key) < 31:
                raise ValueError(f"{name}: NekoWorksCrypt DefaultKey too short ({len(default_key)})")
            params["defaultKey"] = default_key[:31]
        elif algo == "ninkiseiyuu":
            params["key1"] = int(_get_field(value, "m_key1")) & 0xFFFFFFFFFFFFFFFF
            params["key2"] = int(_get_field(value, "m_key2")) & 0xFFFFFFFFFFFFFFFF
            params["key3"] = int(_get_field(value, "m_key3")) & 0xFFFFFFFFFFFFFFFF

        dedup_obj = {
            "algo": algo,
            "params": params,
            "startup": startup_flag,
            "obfuscated": obfuscated_flag,
        }
        dedup_key = json.dumps(dedup_obj, sort_keys=True, separators=(",", ":"))
        if dedup_key in seen:
            continue
        seen.add(dedup_key)

        record: dict[str, Any] = {
            "name": name,
            "algo": algo,
        }
        if startup_flag:
            record["startupTjsNotEncrypted"] = True
        if obfuscated_flag:
            record["obfuscatedIndex"] = True
        if algo in HASH_AFTER_CRYPT_ALGOS:
            record["hashAfterCrypt"] = True
        record.update(params)
        entries.append(record)

    return entries, unknown_types


def export(formats_path: Path | None, cx_out: Path, extra_out: Path) -> None:
    if formats_path is not None:
        raw = formats_path.read_bytes()
        source_label = formats_path.name
    else:
        with urllib.request.urlopen(GITHUB_URL, timeout=30) as response:
            raw = response.read((16 << 20) + 1)
        source_label = GITHUB_URL
    if len(raw) > 16 << 20:
        raise ValueError("Input exceeds 16 MiB")

    version, pairs = _load_xp3_schemes(raw)
    cx_schemes = _extract_cx_schemes(pairs)
    _write_xcs2(cx_schemes, cx_out)

    extra_schemes, unknown_types = _extract_extra_schemes(pairs)
    if unknown_types:
        print(f"WARN: skipped unrecognized XP3 scheme types: {unknown_types}", file=sys.stderr)

    payload = {
        "Version": version,
        "Provenance": {
            "Source": "GARbro-Mod (MIT License)",
            "Repository": "https://github.com/nanami5270/GARbro-Mod",
            "FormatFile": "ArcFormats/Resources/Formats.dat",
            "Input": source_label,
        },
        "SkippedExternalListTypes": sorted(SKIPPED_EXTERNAL_LIST_TYPES),
        "SkippedOtherTypes": sorted(SKIPPED_OTHER_TYPES),
        "Schemes": extra_schemes,
    }
    extra_out.parent.mkdir(parents=True, exist_ok=True)
    encoded = json.dumps(payload, separators=(",", ":"), ensure_ascii=False)
    extra_out.write_text(encoded + "\n", encoding="utf-8", newline="\n")

    kind_counts: dict[int, int] = {}
    for scheme in cx_schemes:
        kind_counts[scheme["kind"]] = kind_counts.get(scheme["kind"], 0) + 1
    with_cb = sum(1 for scheme in cx_schemes if scheme["control"] is not None)
    print(
        f"v{version}: total={len(pairs)} | XCS2={len(cx_schemes)} (with_cb={with_cb}, kinds={kind_counts}) "
        f"-> {cx_out} ({cx_out.stat().st_size:,} bytes) | "
        f"Extra={len(extra_schemes)} -> {extra_out} ({len(encoded):,} bytes)"
    )


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("formats_dat", nargs="?", type=Path, help="Local Formats.dat path (optional; defaults to GitHub)")
    parser.add_argument("cx_out", nargs="?", type=Path, default=DEFAULT_CX_OUTPUT, help="Output XCS2 binary path")
    parser.add_argument("--extra-output", type=Path, default=DEFAULT_EXTRA_OUTPUT, help="Output extra JSON path")
    args = parser.parse_args()
    export(args.formats_dat, args.cx_out, args.extra_output)


if __name__ == "__main__":
    main()
