# Classic format support

Use `ClassicEngineRegistration.Register` with the three Core registries. The implementation uses the BCL and the solution's Core and Infrastructure projects. It does not launch any engine or load game code.

## Opening archives

* `archive.zip` reads ZIP32 and ZIP64 stored and Deflate entries. Open the final `.zip` or the first `.z01` of a PKZIP split set, or open `.zip.001` for a byte-split set. Keep all volumes together. The reader uses disk-relative offsets for PKZIP and a single logical byte stream for numbered pieces. It checks CRC-32 on extraction and caps a set at 1,024 volumes. See [PKWARE APPNOTE](https://pkware.cachefly.net/webdocs/casestudies/APPNOTE.TXT).
* `archive.unreal.pak` reads plain flat indices for v1 through v8, non-frozen v9, and v10/v11 archives with `FullDirectoryIndex` or `PathHashIndex`-only (including optional pruned directory tails; unresolved entries appear under `__hashed__/<hash16>.bin`). Supports stored entries and multi-block zlib, gzip, LZ4, Zstd, and pure-managed MIT Oodle Kraken blocks (non-Kraken Oodle sub-codecs require an explicit local absolute-path `GALFORGE_OODLE_DLL` environment variable). See the [entry layout](https://github.com/trumank/repak/blob/master/repak/src/entry.rs).
* `archive.unreal.iostore` opens unencrypted local v1–v8 `.utoc` files (including unencrypted `Signed` containers, marking `unreal.signatureVerified=false` since cryptographic verification is not performed) and their `.ucas` and `_sN.ucas` partitions. It reads raw, zlib, gzip, LZ4, Zstd, and Oodle Kraken blocks. Unnamed chunks appear under `__chunks__`. The [v8 metadata layout](https://github.com/FabianFG/CUE4Parse/blob/master/CUE4Parse/UE4/IO/Objects/FIoStoreTocEntryMeta.cs) includes three padding bytes per record. Export preserves the cooked data.
* `archive.rugp.rio` reads unencrypted rUGP RIO archives (`0x596E32CD`) and encrypted multi-volume `.rio.ici` + `.rio` / `.rio.002` / `.rio.003` object directories (`CObjectArcMan` + `CrelicUnitedGameProject` + `CBoxOcean` expansion). Companion media decoders support `CS5i` (`image.rugp.s5i`), `CRip` / `CRip007` (`image.rugp.rip`), and `RHA` → MP3 (`audio.rugp.rha`).
  When the ICI directory contains no media entries (for example Muv-Luv `muvluv14.rio`), the reader scans the loaded RIO volumes in 4 MiB windows for raw old-style AGES image records (`45 00 00 00`, layout 2 bytes shorter than the Photon variant). `image.rugp.ages` decodes kind 2 (Cr6Ti, LSB-first bitstream, opaque, `depth` 3/6) and kind 3 (CRip008, MSB-first bitstream with alpha code table, `depth` 3) and exposes them as `scanned/Cr6Ti_*.rip` / `scanned/CRip008_*.rip`.
* `audio.xwma` reads Microsoft xWMA (`RIFF....XWMA`): `fmt ` (WAVEFORMATEX, WMA2 tag `0x0161` or extensible subformat), `dpds` cumulative decoded-byte table, and `data` WMA2 packets. On Windows the reader uses the Media Format SDK (`wmvcore.dll`) to rebuild an ASF/WMA stream from the pre-compressed packets and decode it to 16-bit PCM WAV. WMA Pro (`0x0162`) and non-Windows hosts return `UnsupportedVariant`.
* `archive.live2d` groups [Cubism manifest references](https://github.com/Live2D/CubismWebSamples/blob/develop/Samples/Resources/Hiyori/Hiyori.model3.json) and legacy Cubism 2 files. `animation.live2d.moc3` provides a clean-room MIT Cubism 3/4/5 (`.moc3` / `.model3.json` / `.motion3.json` / `.exp3.json`) deformer evaluator and SkiaSharp interactive/CLI animation renderer with no proprietary Live2D Cubism Core DLL.
* `image.eushully.agf` reads [AGF bitmap sections](https://github.com/morkt/GARbro/blob/master/ArcFormats/Eushully/ImageAGF.cs) with raw or LZSS data, 4/8-bit palette indices or 24/32-bit color, and an optional ACIF opacity plane.
* `archive.entis.noa` reads raw and ERISA-N (0x80000010) entries in flat and nested directories. Entry encryption `SimpleCrypt32` (0x20000000, CRC-32 authenticated), `BSHF` (0x40000000, 32-byte block bit transposition), `ERISA-Crypt` (0xA0000010) and `BSHF+ERISA` (0xC0000010) are supported. When an archive has encrypted entries, passwords are collected from the `entis_noa_password` key, from companion executables in the same or parent directory (RCDATA resource `IDR_COTOMI`, an ERISA-N compressed XML script with `<archive key="..."/>`), and from companion `*data.noa` / `*dat.noa` files (upper MD5 of the 256-byte block 1 MiB before EOF, then upper MD5 of its ASCII hex string). Every candidate is verified by the entry CRC-32 (or nested `Entis\x1a` signature for BSHF) before use. `image.entis.eri` supports both lossless `0x03020000` images (gamma −1, ERINA adaptive Huffman −4, arithmetic −16, `#reference-file` true-color additive compositing) and lossy 8×8 DCT (`0x00000001`) / LOT (`0x00000005`/`0x00000105`) images with YUV 4:4:4 and 4:1:1 subsampling (8/24/32-bit, ERINA Order-0/1 and ERISA arithmetic). Lossy frames combined with `#reference-file` are explicitly rejected as `UnsupportedVariant`.
* `archive.xpck` reads the `XPCK` container (`.pck`, e.g. Yuzusoft Chinese patch archives): big-endian version 1 header, little-endian index offset, Zstandard index stream (`File`/`info`/`segm` chunks) and per-segment raw or Zstandard payloads with UTF-8 names.
* `image.spine.atlas` uses the [Spine texture atlas layout](https://esotericsoftware.com/spine-atlas-format) for static region extraction. `animation.spine.skeleton` provides a clean-room MIT Spine 3.x/4.x `.json` and 4.x binary `.skel` skeletal pose/animation renderer via SkiaSharp (bones, skins, trimmed regions, weighted meshes, clipping, blend modes, timelines) without suppressing raw `.json`/`.skel` extraction.

PAC VER-1.00 supports SPM records and raw or QuickLZ level 3 UnityFS records. Open an exported or nested `.bundle` with the Unity reader. The QuickLZ command layout is documented in the [reference decoder](https://github.com/robottwo/quicklz/blob/master/src/quicklz.c). The PAC reader checks the input and output budgets before allocating a decompression buffer.

Silky's CHS can recover stale lengths on uncompressed `.script` entries when the SCRE header, table bounds and end marker agree with the next physical record or EOF. Empty entries are excluded from boundary calculation. The reader reports each correction as a warning.

On success, dispose the session to release its source. A returned entry source or stream has its own lifetime. On failure the opener retains ownership of the original source. Untransformed contiguous entries are slices. Transformed or segmented entries are materialized on demand and must fit `MaxMemoryCacheBytes` and `MaxExtractionBytes`.

Use `OperationContext.Keys` to supply parameters. Lookup uses the archive format ID first, then its engine family. The following are the supported profiles.

### BGI/Ethornell scripts, string tables and audio

The BGI reader exposes a text decoder (`text.bgi`) that recognizes several payload families after optional `DSC FORMAT 1.00` decompression:

* **DSC container**: `DSC FORMAT 1.00\0` header, LCG-obfuscated 512-entry canonical Huffman depth table, 12-bit distance/length back references, and MSB-first bitstream. The declared output size and token count are checked against configured memory/extraction budgets.
* **v1 bytecode**: `BurikoCompiledScriptVer1.00\0` header (imports plus optional header tail) or headerless bytecode starting with `load_base`. Instructions use 32-bit opcodes; string and line operands reference a NUL-terminated CP932/GBK/UTF-8 table after the code region. The string table does not need to be 4-byte aligned. Opcode `0x016` has an optional 4-byte operand and is resolved by a bounded lookahead over the following instruction chain (same heuristic family as Bgi_asdis). Unknown opcodes/operands fail over to string extraction rather than producing a misleading disassembly.
* **BP system scripts (`._bp`)**: 16-byte header (first dword `0x10`, second dword code size, which may be larger than the stored payload), single-byte opcodes, SLEB128 immediates, 16-bit relative string/offset references and fixed-arity operand layouts. The full Bgi_asdis BP opcode set (including sub-op groups such as `sys0`/`sys1`/`grp1`/`snd1` and variable immediate instructions) is disassembled; code end is found from the last `ret` with zero padding to a 16-byte boundary.
* **Name tables**: `BitmapNameDB` is a count followed by 32-byte records (u32 value + 28-byte padded name); `ScenarioDB` is a count followed by 64-byte padded names. Name fields are validated before the format is accepted.
* **BSI string tables**: count-prefixed blocks of UTF-8 NUL-terminated `name`, item count, and ordered `key`/`value` pairs. Exported as indented UTF-8 JSON with `._bsi.json` naming.
* **BW audio**: `bw  ` signature at offset 4, payload offset in the first dword (normally 0x40), followed by an `OggS` Vorbis stream. Decoded to a raw OGG file for built-in playback and `.ogg` extraction; sample rate and channel hints are read from header offsets 0x10/0x14 when plausible.
* **Fallback**: payloads recognized as BGI but not in the families above (or BP files with an unknown opcode variant) emit bounded NUL-delimited strings that decode cleanly as CP932, GBK, GB18030, or UTF-8.

The GUI preview marks matching archive entries as `previewText` without unpacking the whole archive. Extraction appends `.txt` or `.json` to the original entry name (for example `Scenario0000.txt`, `script._bp.txt`, `sc._bsi.json`) so entries that differ only by extension, such as `playtimer` and `playtimer._bp`, cannot overwrite each other. `ExtractionOptions.DecodeScriptsToText` (CLI `--decode-scripts`, default on) controls this pass. Raw output remains available by disabling script decoding.

| Format | Coverage and parameters |
| --- | --- |
| XP3 | Kirikiri v1 and chained v2 indexes, raw/zlib/zstd, UTF-16LE and byte-counted CP932 names. Protected entries accept a caller-provided `IXp3Transform`, `xp3_xor_key`, or the profile below, in that order. XOR accepts a byte such as `0xAB` or a repeating hex sequence such as `AABBCCDD`. Encryption is also detected when `info.flags` is zero but a non-zero `adlr` does not match the stored body (plaintext entries, `$$$` notices, and `//!XP3FIRSTFILE!` are skipped). When no key is given, open/validation tries the built-in keyless profiles plus the bundled GARbro-Mod Cxdec scheme database (119 schemes), companion `xp3filter.tjs` scripts, embedded CXdec plugin DLLs inside adjacent EXEs, and 31-byte XOR filters (Mado seed 0), accepting a scheme only when every sampled protected entry matches its Adler-32. Single-segment uncompressed large files are checked with 1 MiB incremental streaming instead of the 32 MiB sampling cap. Zero-length protected entries never require a key. HXV4 Special indices and entry filters use the `hxv4` scheme profile; `runtime-key` and VFS auto-recovery can recover that scheme statically from a companion executable. |
| Siglus | Scene PCK name/data tables and OVK Ogg entries. `siglus_key` is exactly 32 hex digits (the EXE-derived key). For flagged scenes the entry is decrypted with the 16-byte repeating key, the fixed 256-byte `EASY_ANGOU` XOR table, and then Siglus LZSS; the returned `.ss` bytes are the decompressed 132-byte scene payload. Keys can be recovered offline from `SiglusEngine*.exe`, `暗号.dat`/`key.txt`, or resource-level constraint solving over `Gameexe.dat` + `Scene.pck` (LZSS headers, org-size bounds, and the 132-byte scene header layout). Validation accepts both immediate and deferred string-table layouts; the latter stores `str_list_ofs` after the label/name tables and is used by several older releases. |
| Artemis | PFS 2, 6 and 8. Version 8 uses SHA-1 of the complete index block as the repeating per-entry mask. |
| BGI | PackFile and BURIKO ARC20 directory layouts. Payloads retain any inner compression. `DSC FORMAT 1.00` script wrappers are decoded on preview/extract; v1 bytecode is disassembled, `BitmapNameDB`/`ScenarioDB` are formatted, and BP2 `._bsi` string tables are converted to UTF-8 JSON. `bw  ` audio containers (payload offset in the first dword, normally 0x40, followed by Ogg Vorbis) are exposed as `audio.bgi.bw` and decode to OGG. Other private payloads fall back to bounded NUL-delimited CP932/GBK/UTF-8 string extraction. |
| AdvHD | Extension-grouped WillPlus directories with 9 or 13 byte stems, and AdvHD UTF-16LE names with data-relative offsets. |
| CatSystem2 | 64-byte KIF names, plain or keyed. The protected form auto-recovers `v_code2` by reading `V_CODE2` / `V_CODE` (DATA) or `KEY_CODE` (KEY, XOR 0xCD, fallback `windmill`) PE resources from executable companions in the archive directory or its parent, expanding environment placeholders, and falling back to the public GARbro-Mod known-passphrase table; an explicit `v_code2` still overrides. Blowfish operates on complete 8-byte blocks. Candidate passphrases are verified against decoded TOC names/extensions/sizes so wrong keys are not accepted silently. KIF uses the passphrase for names and does not authenticate those names. |
| Lucifen | `LPK1` archives with Okumura LZSS and automatic key mapping via companion `SCRIPT.LPK -> gameinit.sob`, plus newer `SCRIPT.LPK -> white04*.sob`: SOB0 relocation table + trailing key blob XOR-masked with 4-byte slices of the game EXE's `{GUID}` string (verified on Exodus/Awareness/DE/APRIORI, 13 previously failing LPKs); an embedded public per-title auxiliary-key database (22 titles from UBTL/Lucifen-Tools, used only when `gameinit.sob` no longer embeds the key table, e.g. `Ore-tachi ni Tsubasa wa Nai AfterStory`); optional `lpk_scheme` JSON override. Out-of-bounds single entries are marked unavailable instead of rejecting the archive. |
| Minori / Fuyin | `archive.minori.paz` (plain & Blowfish/RC4/XOR encrypted PAZ with `.pazA`..`.pazZ` multi-volume support, up to 16 trailing NUL bytes in zlib entries with full-stream Adler-32 check, suffix fallback for localized stems like `cnscr`/`cnsys`, optional `paz_scheme` JSON) and `archive.fuyin.pak` (`FUYINPAK`). |
| QLIE | `archive.qlie.pack` (`FilePackVer` 1.0/2.0/3.0/3.1, `1PC\xFF` byte-pair, companion `key.fkey` / `DLL/key.fkey` and PE `TFORM1`/`IconKeyImage` lookup; optional `qlie_key`, `qlie_key_file`, `hash_ver`). |
| Malie | `archive.malie.libp` (plain `LIBP`, Camellia & CFI decryption, 1024/4096 alignment auto-validation; optional `malie_key`, `malie_align`). |
| Mirai / NonColor | `archive.mirai.acv` (`ACV1`, embedded scheme lookup, strict zlib Adler-32 validation; optional `acv_key`, `acv_filelist`) and `archive.noncolor.dat` (`0x26ACA46E`, CRC64 names). Unpacked-only archives resolve files through the bundled MIT GARbro-Mod `NCFileMap.idx/.dat` database first; local companion files or explicit `acv_filelist` / `noncolor_filelist` override it. |
| NeXAS | `archive.nexas.pac` (`PAC\0`/`\x7f`/u/v/w/`=`/legacy, inverted Huffman directory, raw/LZSS/Huffman/zlib/Zstd via `ZstdSharp.Port 0.9.1`). |
| ShiinaRio | `archive.shiinario.warc` (WARC 1.4–1.7, RangeCoder/zlib index with explicit Adler-32 verification, `YPK`/`YLZ`/`YH1`, ExtraCrypt, negative `double -> (uint)(long)` wrap fix; optional `warc_scheme`, `warc_key`), plus companion `.s25` multi-frame images (`image.shiinario.s25`: `S25\0` header, frame/row offset tables, 16-bit chunk RLE rows, incremental frames with shared row references; trailing zero frame slots are skipped) and `.ogv` audio (`audio.shiinario.ogv`: `OGV\0` wrapper with `fmt `/`data` chunks that stores an Ogg Vorbis stream, extracted as raw `.ogg`). |
| CMVS | `archive.cmvs.cpz` (CPZ6/CPZ7, companion `start.ps3` `arc_key` lookup, `PS2A` decompression; optional `cpz_scheme`, `cpz_archive_key`). |
| CaramelBox | `archive.caramelbox.arc3` (long names + LZE) and `archive.caramelbox.arc4` (`tS`/`tZ` LCG decrypt/decompress and segmented entries). |
| YU-RIS / Silky's / Escu:de | `archive.yuris.ypf` (`YPF\0` + zlib, v500 `SwapTable1F4`, lenient UTF-8/CP932/GBK/GB18030 name decoding), `archive.silkys.arc` (LZSS), `archive.escude.bin` (`ESC-ARC2` v1/v2 + `acp\0` LZW). |
| FVP / Retouch / EVB | `archive.fvp.bin` (companion `image.fvp.hzc` for `hzc1`/`NVSG`), `archive.retouch.aifs` (multi-volume `AiFS` + `image.retouch.gyu` with optional `gyu_key`), `archive.evb.container` (magic-only `EVB\0` matching `.pck`/`.chs`/`.yks`/`.cpk`/`.xp3`). |
| Wave 2 & D-drive classics | `archive.alicesoft.afa`, `archive.kaguya.wfl1`/`link`, `archive.sas5.iar`/`war`/`gar`, `archive.liar.xfl`, `archive.nekopack.dat`, `archive.propeller.mpk` (also accepts archives with entries appended after the index), `archive.palette.pack2`, `archive.terios.arcx`, `archive.gswin.datapack5`, `archive.densdk.daf2` (compact `0x18..0x30` entries), `archive.cadath.kar`, `archive.ikura.sm2mpx10` (recovers `SECRETFILTER100a` ISF key table from companion executables), `archive.ikura.gan` (`GANM0100` delta-coded animation frames exposed as PNG), `archive.g2.gcex`, `archive.basil.mif`, `archive.flyingshine.pd`, `archive.yox.dat`, `archive.lunasoft.paku`, `archive.mnoviolet.dat`, `archive.fc01.mrg`, `archive.azsys.arc` (`az_asb_key`), `archive.dxlib.dxa8` (`dx_key`), `archive.blackrainbow.pak`, `archive.deepblue.ac`, `archive.interheart.fpk` (`ZLC2`), `archive.kiss.cm3d2` (64-bit safe), `archive.gx4.package` (non-executing primitive NRBF reader), `archive.leaf.kcap` (Leaf/Selene v0/v1/v2 + optional passphrase), `archive.leaf.lac`, `archive.leaf.lac.pak` (XOR-0xFF names), plus `archive.majiro.arc`, `archive.hunex.hfa`, `archive.softpal.pac`, `archive.mages.mpk`, `archive.kid.lnk`, `archive.reallive.nwk`, `archive.aos`, `archive.yuka.ykc`, `archive.gamedat.pac2`, `archive.circus.crm`, `archive.nscripter`, `archive.alicesoft.ald`, `archive.fpk.chunked`, `archive.entis.noa`, `archive.xpck`, `archive.zip`. |
| Priority Expansion (2026-12-25) | `archive.nitroplus.npa`/`npk` (`NitroSchemes.json`: 26 NPA + 3 NPK), `archive.eushully.alf` (`S3`/`S4`/`S5` + Okumura LZSS + companion index), `archive.criware.cpk` (`@UTF` + `CRILAYLA`), `archive.xuse.xarc`/`gaf`, `archive.glib2.g2` (strict probe, `ProtectedResource`), `archive.nineplanets.dat` (4 `Adv.exe` games), `archive.noncolor.dat` (shared `NCFileMap` lookup with `MiraiAcv`), `archive.malie.lib0` (`LIB\0`), `archive.alicesoft.olddat` (System 3.x), `archive.littleprincess.arc`, `archive.marron.lump`, `archive.eagls.pak`. Also added NScripter `SPB`/`NBZ`, Entis `NOA` bounded-stack nested traversal, Majiro `TS00`/`TS01` (`Wave3Schemes.json`: 32 `RCT KnownKeys` + `start.mjo`/`scenario.arc`), and XP3 `XCS2` (`126` Cxdec + `82` non-Cx schemes in `Xp3ExtraSchemes.json`, covering `Senren`/`Cabbage`/`Nana`/`Riddle`/`Café Stella`/`YuzuCrypt`/`AppliqueCrypt`/`nocrypt`). |
| Classic media decoders | 31 image decoders (`tlg` with automatic single-byte XOR, `g00`/`.g01`, `bgi`, `wip`, `pna` with 16-bit/grayscale/palette embedded PNG variants, `hg3`, `elg`, `crx`, `pimg` with flags-plaintext and 13-key PSB header/tree decryption, `fvp.hzc`, `retouch.gyu`, `softpal.pgd`, `majiro.rct`/`rc8` `TC00`/`TC01`/`TS00`/`TS01`/`8_00` with companion `start.mjo` key extraction and 33 bundled keys, `purple.pb3` `PB3B`, `glib2.pgx`, `alicesoft.qnt`, `liar.wcg`, `malie.mgf`, `adobe.psd` merged composite, `tga`, `dds` DXT1/3/5 + uncompressed, `ico`, `dpng`, `entis.eri`, `spine.atlas`, `shiinario.s25`, `ikura.ggp` XOR-PNG container, `ikura.gga0` 32-bit delta image, `ikura.ggd` `256G` palette + Okumura LZSS, `ikura.drg` `FULL`/`TURE`/`HIGH` RLE, `standard.magic` content-sniffed PNG/JPEG/BMP/GIF/WebP for non-standard extensions), 6 sprite metadata readers, and 9 audio decoders (including `audio.entis.mio` ERISA/ERINA Huffman + ERISA LOT 16-bit PCM; `audio.siglus.owp`, `audio.reallive.nwa`, `audio.bgi.bw`, `audio.shiinario.ogv`, `audio.circus.xpcm`, `audio.rugp.rha`, `audio.xwma`, and standard magic-audio wrappers). |

Classic registry totals (`ClassicEngineRegistration.cs`): **91 archive formats, 36 image decoders, 6 sprite metadata readers, 8 audio decoders, 1 text decoder, 2 animation providers** (plus **7** Modern archives & **1** Modern audio = **98 archives / 36 images / 9 audio / 6 sprite metadata / 1 text / 2 animation**).

Missing parameters produce a protection requirement. A structurally valid key cannot always be authenticated, particularly for KIF names and Scene PCK. Verify the resulting names and bytes against a known sample.

Additional 2026-12-26 archive compatibility notes:

* **EVB** entries whose stored and original sizes differ accept the aPLib chunk table used by `jewelry_chs`, `奇异恩典`, and `千の刃濤、桃花染の皇姫 -花あかり-`; compressed output is bounded by the declared original size.
* **NeXAS PAC** directory decoding pads a truncated trailing Huffman bitstream with zero bits, recovers the last contiguous payload length, and accepts GBK/CP936 names through a lenient name path.
* **NonColor DAT / Mirai ACV1** ship with the GARbro-Mod `NCFileMap.idx/.dat` name database embedded as a fallback. Real regressions: `Nora to Oujo to Noraneko Heart` (`arc0/1/2/3.dat` + `script.dat`), `Noraneko Heart2_chs` and `Nora ... VFB Original`; local `NCFileMap.*` overrides the bundled map. The VFB scheme also accepts a small declared-unpacked excess and reports the actual inflated length.
* **Leaf KCAP v0/v1/v2 and LAC / LAC-Pak** support packed entries with their 4/8-byte size prefixes and Okumura LZSS. `BUM2` (`ck-gal.pak` 379/379, `bak.pak` 468/468, `BGM.PAK` 108/108) was verified by actual extraction; `grp.pak` (602 entries) and `char.pak` (1292 entries) enumerate correctly.
* **Siglus Scene header validation** follows the 33-dword layout but allows the string payload to be stored after the label/name tables (`str_list_ofs` no longer required to equal `132 + count*8`). This preserves older-release compatibility while still checking scn/table bounds, count equalities and every offset relation.
* **HXV4 name recovery** rescans entries that were named by an external table, because files such as `base.stage` are also name sources for sibling entries; `kakenuke/bgimage.xp3` now resolves all 75 names.
* **XP3** protected-archive notice entries whose names start with `$$$` remain listed but are skipped during extraction rather than counted as failures.
* **VFS** validates nested-archive candidates by probing content before exposing a drill-down; files that merely carry an archive extension remain ordinary entries.
* **Eushully ALF** detection is restricted to explicit ALF/AAI magic or index signatures; standalone script `.BIN` files are no longer misclassified as archives.

### XP3 precomputed controls

`xp3_cxdec_scheme` accepts a strict JSON object.

```json
{"mask":0,"offset":3,"blocks":{"018D00C7":"000000000000AA00"}}
```

For an unsigned 32-bit Adler value H, split the inflated file at `min(length, (H & mask) + offset)`. The first range uses H, and the second uses `H ^ (H >> 16)`. Supply one block for each nonempty range. Keys are eight hex digits. Each value contains eight bytes encoded as 16 hex digits.

| Bytes | Meaning |
| --- | --- |
| 0–1, 2–3 | Two unsigned little-endian absolute file positions |
| 4, 5 | Extra XOR bytes at the corresponding positions when inside this range |
| 6 | Uniform XOR byte for this range |
| 7 | Reserved, must be zero |

The example decodes the three bytes EB E8 E9 to ASCII ABC. Missing blocks, unknown properties, duplicate JSON properties and checksum mismatches are rejected. For other documented schemes the caller can supply an implementation of `IXp3Transform`.

### XP3 Cxdec schemes and bundled database

KiriKiri's Cxdec content filter is a small bytecode generator seeded by the entry's Adler-32. GalForge implements the GARbro `CxEncryption` VM, including the crucial RNG rule that a program that exceeds the 128-byte instruction limit is retried at a lower stage using the *same advanced* RNG state (not a reset seed). It supports two `cxdec` forms:

- Full parameters: `{"profile":"cxdec","mask":518,"offset":77,"prolog":[2,1,0],"odd":[1,2,3,4,0,5],"even":[5,3,4,6,0,7,2,1],"controlBlock":[...1024 uint32...]}` (control block may also be a hex string or Base64 of 4096 bytes).
- Reference to a bundled scheme: `{"profile":"cxdec","known":"9 -Nine- Kokonotsu Kokonoka Kokonoiro"}`.

The bundled `Resources/Xp3CxSchemes.bin` (XCS2, backward-compatible with XCS1) holds **126** deduplicated Cxdec schemes (98 with control blocks, covering `CxEncryption`, `SenrenCxCrypt`, `CabbageCxCrypt`, `NanaCxCrypt`, `RiddleCxCrypt`, `Café Stella`, and the 9-nine 雪色/新章 scheme), paired with `Resources/Xp3ExtraSchemes.json` (**82** deduplicated non-Cx XP3 schemes from MIT GARbro-Mod v148). Automatic trials require *all* sampled protected entries to pass Adler-32, so a wrong scheme never silently wins.

`Xp3KnownCxSchemes.TryReadTpmControlBlock` can also read the `" Encryption control block"` signature (1024 inverted dwords) from a TPM plugin when one is supplied.

### XP3 HXV4 schemes and static recovery

An HXV4 archive keeps ordinary XP3 file records but protects the real metadata and file contents through a `Hxv4` chunk and a Special index payload. The strict scheme object has this shape:

```json
{"profile":"hxv4","key":"<64 hex>","nonce0":"<48 hex>","nonce1":"<48 hex>","params":"<44 hex>","controlTable":"<base64 of 4096 bytes>","holderLow":123,"holderHigh":456}
```

`holderLow` and `holderHigh` are the first eight bytes of `nonce0` read as two little-endian 32-bit integers. The Special index is XChaCha20-Poly1305 sealed, zlib-compressed, and serialized as a tagged HxObject tree. Entry decryption uses a deterministic bytecode VM derived from `params` and `controlTable`.

`Xp3Hxv4ExecutableRecovery` can recover the complete scheme without launching the game when the user supplies the game executable:

1. Locate embedded PE candidates and read resources `TEXT/127` (`bres://./<root>/`), `STARTUP.TJS`, and `BOOTSTRAP`.
2. Find the 8192-byte bres salt from the executable's salt-pointer pattern or the `V2Link` / `forcedataxp3` neighborhood.
3. Decrypt `STARTUP.TJS` with SHA3-384(path key + salt) and ChaCha8, require the `TJS2100\0` header, and parse the TJS2 string pool for the bootstrap path key and candidate prefixes.
4. Decrypt and zlib-unpack `BOOTSTRAP`, then locate valid `PARAMS`, `WARNING`, and `UNIQUE` items and archive-seed candidates.
5. Derive the HXV4 key/nonce with the Argon2i + BLAKE2s + ChaCha KDF, derive `nonce0`, and validate the Special index (AEAD + zlib + object parse).
6. Validate the resulting scheme against the archive's protected entries. Only a strong 3/3 Adler-32 validation is returned as a verified candidate.

`runtime-key --mode offline` performs this analysis without ever starting the game process. The GUI's automatic extraction path and `runtime-key --save` save only strongly verified schemes to the per-game local configuration.

### XP3 HXV4 name recovery

An HXV4 Special index stores an 8-byte path hash and a 32-byte filename hash per physical entry (SipHash-2-4 with an empty key over UTF-16LE `path + "xp3hnp"` for paths, and a salted BLAKE2s-like state with word 0 `0x6B08E647` over UTF-16LE `name + "xp3hnp"` for filenames). When real names are not present, `Hxv4NameRecovery` validates candidates against those authenticated hashes:

1. Decrypt a 4 KiB prefix of every entry for magic sniffing regardless of entry size; this prevents large TLG/PNG/OGG/WMV/AMV entries from falling back to `.bin`. Only text/container entries are decrypted in full, and ranges are offset-decrypted when parsing PSB/PBD inside an archive.
2. Mine tokens from KiriKiri text wrappers (modes 0/1/2), TJS2 string pools, PSB UTF-8 string tables, TJS/ns0 and PackinOne TJS/4s0 PBD bytecode, and plain UTF-16LE/ASCII scripts. Each token is tried directly, with common image/script/archive extensions, case variants, placeholder substitution (`TIME` → `a`..`z`/`0`..`9`, `NUMBER`/`NUM`/`STAGE`/`CHAR`/`FACE`/`DATE`/`COLOR`/`MODE`/`TYPE` etc.), and sidecar forms such as `bgm01.ogg` → `bgm01.ogg.sli`.
3. Expand numeric neighbors (±128 on the last digit run, preserving zero padding) and alphabetic-prefix numeric patterns (1–3 digit widths plus optional letter suffixes), which recovers families such as `ev_ka01_0102.png` or `bg002d.png`.
4. Decode PBD layer IDs and turn a recovered PBD name into image-layer candidates (`at_a_0.pbd` → `at_a_0_1346.tlg`). Recursively mine bounded game subdirectories, sibling XP3 archives (prioritising `data*.xp3`), loose scripts and EXE/DLL strings through `ICompanionResolver`.
5. Support ASCII and Japanese/Unicode filename tokens, scan companion archives in `scn`/`data`/`patch` priority order, and optionally load community `HxNames*.lst` maps (`64 uppercase hex hash:name`) from the game folder, `GameData`/`names`/`hxnames`, or `%LOCALAPPDATA%\GalForge`.
6. Map recovered names back to their directory when a token contains a path whose hashed directory matches the record; root path hashes display basenames directly. Entries under unresolved directories keep a stable `hxv4/<pathhash8>/<name>` prefix so duplicate basenames cannot collide.
7. Unresolved entries that were inspected get a content-derived extension (`.png`, `.tlg`, `.ogg`, `.psb`, `.pbd`, `.sli`, `.wmv`, `.amv`, `.tjs`, `.txt` …) instead of a blanket `.bin`; only entries with no reliable signal remain `hxv4/<id>.bin`.

Candidates are accepted only on exact hash equality, so false candidates cannot rename an entry. Name recovery is best-effort and never blocks archive listing or entry decryption.

## Images and layers

All decoded images use straight RGBA8888. Signed placement, image-set canvas dimensions and subimage indexes are retained where available.

* TLG0 tags use length-prefixed UTF-8 fields. TLG5 supports raw and slide-compressed planes. TLG6 uses the standard built-in Golomb table, block filters and predictors.
* G00 supports true-color, indexed and multi-cut images. HG-3 supports standard zlib/RLE image slices, small zero-padded planes, JPEG, WebP, PNG and a separate compressed alpha plane. BGI raw, lossless CompressedBG v1, and DCT-based CompressedBG v2 are supported. CompressedBG v2 accepts 8/24/32-bit payloads, optional alpha, and signed block offsets; FVP HZC/NVSG accepts up to 16 bytes of trailing pixel-plane alignment padding.
* WIPF handles indexed and planar color frames. An absent sibling MSK leaves opaque pixels and emits a warning. PNAP supports non-interlaced RGB8/RGBA8 PNG layers, with premultiplied colors converted to straight alpha.
* Kirikiri accepts tabular stand rows, JSON layer arrays and KBAD100 binary dictionaries. Artemis accepts declarative name/file and coordinate assignments in IPT/AST text. No script is evaluated.
* PSB v2–4 and MDF expose a metadata tree. Indexed resources remain references. PIMG images render their embedded TLG resources: base layers become complete preview images, layers with `diff_id` are composited onto their base, and group `visible` / `opacity` values are inherited. The first image is a base layer; up to 8 base/variant images are returned per document. Hidden bases still supply pixels for visible diff layers, and missing or non-TLG resources are skipped. Protected PSB trees are reported as `ProtectedResource`.
* PIMG sprite metadata uses explicit layer file references when present and otherwise exposes `<stem>_<layer_id>.png` layer names for the compositor.
* Propeller MGR (`image.propeller.mgr`) is a multi-frame bitmap container: u16 frame count, an offset table (first offset equals `2 + count*4` for multi-frame files), then per-frame u32 unpacked size + u32 packed size + Propeller LZSS stream (literals `control < 0x20`, otherwise 13-bit distance and 3-bit-plus-extension overlapping match). Each frame decompresses to a standard BMP; 32bpp frames store BGRA and keep alpha, other bit depths are decoded through Skia. Up to 256 frames are accepted.

## Format references

The synthetic tests cover the listed layouts and small independent byte and pixel vectors. Compatibility with arbitrary game-specific variants has not been established.

* [Kirikiri Z TLG format](https://github.com/krkrz/krkrz/blob/master/visual/LoadTLG.cpp) and [TJS binary tags](https://github.com/krkrz/krkrz/blob/master/tjs2/tjsBinarySerializer.h)
* [Siglus asset formats](https://docs.rs/siglus_assets/latest/siglus_assets/) and [Scene PCK header](https://docs.rs/siglus_assets/latest/siglus_assets/scene_pck/struct.PackScnHeader.html)
* [Artemis PFS layout](https://sakari.top/posts/2025/artemis-pfs/) and [WillPlus archive layout](https://deepwiki.com/marcussacana/WillPlusManager/5.1-archive-format-specification)
* [KIF archive](https://github.com/trigger-segfault/TriggersTools.CatSystem2/wiki/KIF-Archive), [HG-3 image](https://github.com/trigger-segfault/TriggersTools.CatSystem2/wiki/HG%E2%80%903-Image) and [HG pixel coding](https://github.com/trigger-segfault/TriggersTools.CatSystem2/wiki/HG%E2%80%90X-ProcessImage)
* [E-mote PSB/MDF overview](https://docs.rs/emote-psb/latest/emote_psb/)
