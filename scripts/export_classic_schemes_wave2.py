"""Export full typed Wave 2 classic archive/image schemes from GARbro-Mod (MIT).

Source: https://github.com/nanami5270/GARbro-Mod/blob/master/ArcFormats/Resources/Formats.dat
Output: src/GalForge.Engines.Classic/Resources/Wave2Schemes.json

Exports clean JSON (no BinaryFormatter at runtime) with SHA-256 deduplicated
binary blobs for WAR, CPZ, GYU, and PAK/LEAF.
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
from pathlib import Path
from typing import Any
import urllib.request
import zlib

import parse_nrbf

URL = "https://raw.githubusercontent.com/nanami5270/GARbro-Mod/master/ArcFormats/Resources/Formats.dat"
OUTPUT = Path(__file__).resolve().parents[1] / "src/GalForge.Engines.Classic/Resources/Wave2Schemes.json"
TYPES = {
    "WAR": "ShiinaRio.WarcScheme",
    "CPZ": "Purple.CpzScheme",
    "GYU": "ExHibit.GyuMap",
    "PAK/LEAF": "Leaf.LeafPackScheme",
}
MD5_VARIANTS = {
    0: "A",
    1: "B",
    2: "Chrono",
    3: "Memoria",
    4: "Natsu",
    5: "Aoi",
    6: "Mirai",
}
KEY_DECRYPT_BASE_TYPES = {
    "KeyAdlerCrypt",
    "MakiFesCrypt",
    "ShojoMamaCrypt",
    "TestamentCrypt",
    "YuruPlusCrypt",
}
KEY_DECRYPT_EXTRA_TYPES = {
    "ShojoMamaCrypt",
    "TestamentCrypt",
    "YuruPlusCrypt",
}
STATELESS_EXTRA_TYPES = {
    "AlcotCrypt",
    "AltCountCrypt",
    "BinboCrypt",
    "CountCrypt",
    "DodakureCrypt",
    "JokersCrypt",
    "MajimeCrypt",
    "NyaruCrypt",
    "PostAdlerCrypt",
    "PreAdlerCrypt",
}


class BlobPool:
    """Content-addressed base64 blob table for compact JSON embedding."""

    def __init__(self) -> None:
        self._by_digest: dict[str, str] = {}
        self.blobs: dict[str, str] = {}

    def intern(self, raw: bytes) -> str:
        digest = hashlib.sha256(raw).hexdigest()
        existing = self._by_digest.get(digest)
        if existing is not None:
            return existing
        blob_id = f"b{len(self.blobs)}"
        self._by_digest[digest] = blob_id
        self.blobs[blob_id] = base64.b64encode(raw).decode("ascii")
        return blob_id


def _load_db(raw: bytes) -> tuple[dict[str, Any], parse_nrbf.Reader]:
    if not raw.startswith(b"GARbroDB"):
        raise ValueError("Expected GARbroDB header")
    inflater = zlib.decompressobj()
    data = inflater.decompress(raw[12:], 64 << 20)
    if not inflater.eof:
        raise ValueError("Truncated or oversized Formats.dat stream")
    reader = parse_nrbf.Reader(data)
    while reader.end_offset is None:
        reader.record()
    db = next(obj for obj in reader.objects.values() if isinstance(obj, dict) and "SchemeMap" in obj)
    return db, reader


def _export_war(scheme: dict[str, Any], deref: Any, items: Any) -> dict[str, Any]:
    pool = BlobPool()
    raw_schemes = [deref(x) for x in items(scheme["KnownSchemes"])]

    def get_bytes(val: Any) -> bytes:
        obj = deref(val)
        if obj is None:
            raise ValueError("Unexpected null WAR byte array")
        return bytes(b & 0xFF for b in obj["__array__"])

    def get_opt_bytes(val: Any) -> bytes | None:
        obj = deref(val)
        if obj is None:
            return None
        return bytes(b & 0xFF for b in obj["__array__"])

    def get_ec_field(ec: dict[str, Any], base: str) -> Any:
        if base in ec:
            return deref(ec[base])
        for k, v in ec.items():
            if k.endswith("+" + base):
                return deref(v)
        raise ValueError(f"Missing ExtraCrypt field {base} in {ec['__type__']}")

    def export_extra(ec_obj: Any) -> dict[str, Any] | None:
        ec = deref(ec_obj)
        if ec is None:
            return None
        short_type = ec["__type__"].split(".")[-1]
        if short_type in STATELESS_EXTRA_TYPES:
            return {"Type": short_type}
        if short_type in ("Nukitashi2Crypt", "SaiminCrypt"):
            return {
                "Type": short_type,
                "KeyBlob": pool.intern(get_bytes(ec["m_key"])),
            }
        if short_type == "UshimitsuCrypt":
            return {
                "Type": short_type,
                "Key": int(deref(ec["m_key"])) & 0xFFFFFFFF,
            }
        if short_type in KEY_DECRYPT_BASE_TYPES:
            decode_table = get_ec_field(ec, "DecodeTable")
            decode_bytes = (
                None if decode_table is None else bytes(b & 0xFF for b in decode_table["__array__"])
            )
            entry: dict[str, Any] = {
                "Type": short_type,
                "Seed": int(get_ec_field(ec, "Seed")) & 0xFFFFFFFF,
                "DecodeTableBlob": None if decode_bytes is None else pool.intern(decode_bytes),
                "MinLength": int(get_ec_field(ec, "MinLength")) & 0xFFFFFFFF,
                "PostDataOffset": int(get_ec_field(ec, "PostDataOffset")),
            }
            if short_type in KEY_DECRYPT_EXTRA_TYPES:
                entry["EncryptedSize"] = int(get_ec_field(ec, "EncryptedSize"))
            return entry
        raise ValueError(f"Unsupported WAR ExtraCrypt type: {ec['__type__']}")

    exported: list[dict[str, Any]] = []
    for s in raw_schemes:
        name = deref(s.get("<Name>k__BackingField", s.get("Name")))
        title = deref(s.get("<OriginalTitle>k__BackingField", s.get("OriginalTitle")))
        version = int(deref(s.get("<Version>k__BackingField", s.get("Version"))))
        entry_name_size = int(deref(s["EntryNameSize"]))
        crypt_key = get_bytes(s["CryptKey"])
        helper_key = [int(w) & 0xFFFFFFFF for w in deref(s["HelperKey"])["__array__"]]
        region = get_bytes(s["Region"])
        decode_bin = get_opt_bytes(s["DecodeBin"])
        shiina = deref(s["ShiinaImage"])
        if shiina["__type__"] != "GameRes.Formats.ShiinaRio.ImageArray":
            raise ValueError(f"Unsupported ShiinaImage type: {shiina['__type__']}")
        common = get_bytes(shiina["m_common"])
        common_len = int(deref(shiina["m_common_length"]))
        if not (0 <= common_len <= len(common)):
            raise ValueError(f"{name}: invalid m_common_length {common_len} > {len(common)}")
        extra = get_bytes(shiina["m_extra"])

        exported.append({
            "Name": "" if name is None else str(name),
            "OriginalTitle": "" if title is None else str(title),
            "Version": version,
            "EntryNameSize": entry_name_size,
            "CryptKeyBlob": pool.intern(crypt_key),
            "HelperKey": helper_key,
            "RegionBlob": pool.intern(region),
            "DecodeBinBlob": None if decode_bin is None else pool.intern(decode_bin),
            "ShiinaImageCommonBlob": pool.intern(common[:common_len]),
            "ShiinaImageExtraBlob": pool.intern(extra),
            "ExtraCrypt": export_extra(s.get("ExtraCrypt")),
        })

    return {
        "Type": TYPES["WAR"],
        "SourceCounts": {"KnownSchemes": len(raw_schemes)},
        "Blobs": pool.blobs,
        "KnownSchemes": exported,
    }


def _export_cpz(scheme: dict[str, Any], deref: Any, items: Any) -> dict[str, Any]:
    exported: dict[str, dict[str, Any]] = {}
    pairs = items(scheme["KnownSchemes"])
    for pair in pairs:
        pair = deref(pair)
        title = str(deref(pair["key"]))
        val = deref(pair["value"])
        md5_obj = deref(val["Md5Variant"])
        md5_id = int(md5_obj["value__"]) if isinstance(md5_obj, dict) else int(md5_obj)
        if md5_id not in MD5_VARIANTS:
            raise ValueError(f"{title}: unknown Md5Variant {md5_id}")
        secret = [int(w) & 0xFFFFFFFF for w in deref(val["Cpz5Secret"])["__array__"]]
        dir_add = [int(w) & 0xFFFFFFFF for w in deref(val["DirKeyAddend"])["__array__"]]
        if len(dir_add) != 4:
            raise ValueError(f"{title}: expected 4 DirKeyAddend words, got {len(dir_add)}")
        exported[title] = {
            "Version": int(deref(val["Version"])),
            "Cpz5Secret": secret,
            "Md5Variant": MD5_VARIANTS[md5_id],
            "DecoderFactor": int(deref(val["DecoderFactor"])) & 0xFFFFFFFF,
            "EntryInitKey": int(deref(val["EntryInitKey"])) & 0xFFFFFFFF,
            "EntrySubKey": int(deref(val["EntrySubKey"])) & 0xFFFFFFFF,
            "EntryTailKey": int(deref(val["EntryTailKey"])) & 0xFF,
            "EntryKeyPos": int(deref(val["EntryKeyPos"])) & 0xFF,
            "IndexSeed": int(deref(val["IndexSeed"])) & 0xFFFFFFFF,
            "IndexAddend": int(deref(val["IndexAddend"])) & 0xFFFFFFFF,
            "IndexSubtrahend": int(deref(val["IndexSubtrahend"])) & 0xFFFFFFFF,
            "DirKeyAddend": dir_add,
        }
    return {
        "Type": TYPES["CPZ"],
        "SourceCounts": {"KnownSchemes": len(pairs)},
        "KnownSchemes": exported,
    }


def _export_gyu(scheme: dict[str, Any], deref: Any, items: Any) -> dict[str, Any]:
    numeric_out: dict[str, dict[str, int]] = {}
    num_pairs = items(scheme["NumericKeys"])
    for pair in num_pairs:
        pair = deref(pair)
        title = str(deref(pair["key"]))
        inner: dict[str, int] = {}
        for kv in items(pair["value"]):
            kv = deref(kv)
            inner[str(int(deref(kv["key"])))] = int(deref(kv["value"])) & 0xFFFFFFFF
        numeric_out[title] = inner

    string_out: dict[str, dict[str, int]] = {}
    str_pairs = items(scheme["StringKeys"])
    for pair in str_pairs:
        pair = deref(pair)
        title = str(deref(pair["key"]))
        inner_s: dict[str, int] = {}
        for kv in items(pair["value"]):
            kv = deref(kv)
            inner_s[str(deref(kv["key"]))] = int(deref(kv["value"])) & 0xFFFFFFFF
        string_out[title] = inner_s

    return {
        "Type": TYPES["GYU"],
        "SourceCounts": {
            "NumericKeys": len(num_pairs),
            "StringKeys": len(str_pairs),
        },
        "NumericKeys": numeric_out,
        "StringKeys": string_out,
    }


def _export_leaf(scheme: dict[str, Any], deref: Any, items: Any) -> dict[str, Any]:
    exported: dict[str, str] = {}
    pairs = items(scheme["KnownSchemes"])
    for pair in pairs:
        pair = deref(pair)
        title = str(deref(pair["key"]))
        key_bytes = bytes(b & 0xFF for b in deref(pair["value"])["__array__"])
        exported[title] = base64.b64encode(key_bytes).decode("ascii")
    return {
        "Type": TYPES["PAK/LEAF"],
        "SourceCounts": {"KnownSchemes": len(pairs)},
        "KnownSchemes": exported,
    }


def export_wave2(raw: bytes) -> dict[str, Any]:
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
        "WAR": _export_war(schemes["WAR"], deref, items),
        "CPZ": _export_cpz(schemes["CPZ"], deref, items),
        "GYU": _export_gyu(schemes["GYU"], deref, items),
        "PAK/LEAF": _export_leaf(schemes["PAK/LEAF"], deref, items),
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("formats_dat", nargs="?", type=Path, help="Local Formats.dat path instead of download")
    parser.add_argument("-o", "--output", type=Path, default=OUTPUT, help="Output JSON path")
    args = parser.parse_args()
    with (args.formats_dat.open("rb") if args.formats_dat else urllib.request.urlopen(URL, timeout=30)) as stream:
        raw = stream.read((16 << 20) + 1)
    if len(raw) > 16 << 20:
        raise ValueError("Input exceeds 16 MiB")
    payload = export_wave2(raw)
    encoded = json.dumps(payload, separators=(",", ":"), ensure_ascii=False)
    args.output.write_text(encoded + "\n", encoding="utf-8", newline="\n")
    print(
        f"Exported v{payload['Version']} -> {args.output} ({len(encoded):,} bytes): "
        f"WAR={len(payload['WAR']['KnownSchemes'])} ({len(payload['WAR']['Blobs'])} blobs), "
        f"CPZ={len(payload['CPZ']['KnownSchemes'])}, "
        f"GYU=({len(payload['GYU']['NumericKeys'])} num, {len(payload['GYU']['StringKeys'])} str), "
        f"PAK/LEAF={len(payload['PAK/LEAF']['KnownSchemes'])}"
    )


if __name__ == "__main__":
    main()
