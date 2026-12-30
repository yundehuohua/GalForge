# Third-Party Notices

This inventory covers managed and native dependencies, test tooling, and source and data references. In a Windows desktop distribution, this file and the GalForge license are in `data/licenses/`. The MIT license for GalForge does not replace third-party license terms or grant rights to any game assets.

| Package | Version | SPDX / License | Purpose | Notes |
| :--- | :--- | :--- | :--- | :--- |
| Avalonia / Avalonia.Desktop / Themes.Fluent / Skia / Fonts.Inter | 12.2.2 | MIT | Cross-platform desktop UI framework | `GalForge.App` only |
| [VGAudio](https://www.nuget.org/packages/VGAudio/2.2.1) | 2.2.1 | MIT | CRI HCA type 56 decoding, public known key table/table-derivation reference, and synthetic audio interoperability tests | Alex Barney |
| Avalonia.Headless | 12.2.2 | MIT | Headless desktop interaction tests | Tests only |
| System.Numerics.Tensors | 9.0.0 | MIT | Numerical operations | Transitive dependency |
| Avalonia.Angle.Windows.Natives | 2.1.27548.20260419 | BSD-3-Clause (ANGLE) | Windows OpenGL/ANGLE native runtime (`av_libglesv2.dll`) | Transitive via `Avalonia.Win32` |
| HarfBuzzSharp | 8.3.1.3 | MIT | Text shaping (`HarfBuzzSharp.dll`, `libHarfBuzzSharp.dll`) | Transitive via `Avalonia.HarfBuzz` |
| MicroCom.Runtime | 0.11.7 | MIT | Lightweight COM interop runtime | Transitive via `Avalonia.MicroCom` |
| Tmds.DBus.Protocol | 0.94.1 | MIT | DBus protocol library (present in Avalonia.Desktop closure) | Transitive via `Avalonia.FreeDesktop` |
| SkiaSharp / SkiaSharp.NativeAssets.Win32 | 3.119.4 | MIT | 2D rendering, sprite composition, PNG/WebP encoding and HG-3 / texture atlas decoding | `GalForge.Studio`, `GalForge.App`, `GalForge.Engines.Classic` |
| GARbro format references | [Entis](https://github.com/morkt/GARbro/tree/master/ArcFormats/Entis), [CatSystem2](https://github.com/morkt/GARbro/blob/master/ArcFormats/CatSystem/ImageHG3.cs) | MIT | ERI block formats, ERISA-N entropy and phrase encoding, HG-3 tags | Format references only |
| CommunityToolkit.Mvvm | 8.4.0 | MIT | MVVM source generators and commands | `GalForge.App` only |
| AssetsTools.NET | 3.0.6 | MIT | Unity asset & bundle parsing | `GalForge.Engines.Modern` |
| AssetsTools.NET.Texture | 3.0.6 | MIT | Unity Texture2D decoding | `GalForge.Engines.Modern` |
| AssetRipper.TextureDecoder | 2.7.0 | MIT | BCn / compressed Unity texture decoding | Transitive via `AssetsTools.NET.Texture` |
| StbImageSharp | 2.27.13 | Public Domain / MIT | Image decoding helper | Transitive via `AssetsTools.NET.Texture` |
| StbImageWriteSharp | 1.16.7 | Public Domain | Image encoding helper | Transitive via `AssetsTools.NET.Texture` |
| NAudio.Wasapi | 3.4.0 | MIT | Windows WASAPI / MediaFoundation audio playback | `GalForge.App` only |
| NAudio.Core | 3.4.0 | MIT | Core audio abstractions (`NAudio.Core.dll`) | Transitive via `NAudio.Wasapi` |
| NVorbis | 0.10.5 | MIT | Pure-C# Ogg Vorbis decoding for playback, FSB5 Vorbis transcoding and WAV export (`https://github.com/NVorbis/NVorbis`) | `GalForge.App`, `GalForge.Engines.Modern` |
| vgmstream FSB5 / FSB Vorbis reference and setup codebooks (data) | git `vgmstream/vgmstream` (`src/meta/fsb5.c`, `src/coding/libs/vorbis_codebooks_fsb.h`) | ISC | FSB5 header/sample layout reference and bundled 161-entry FMOD Vorbis setup-packet table | Reference reimplemented in `Fsb5AudioDecoder.cs`; codebook table converted offline into `Resources/Fsb5VorbisCodebooks.bin` (FSBC v1); used only to decode user-supplied FSB5 banks |
| Microsoft.Extensions.DependencyInjection | 10.0.0 | MIT | Application DI container | `GalForge.Application` |
| ZstdSharp.Port | 0.9.1 | MIT | Pure-C# Zstandard decompression for NeXAS PAC, Unreal PAK and Unreal IoStore entries | `GalForge.Engines.Classic` |
| Aliphaticus.KrakenDecoder | 0.1.0 | MIT | Clean-room pure-C# Oodle Kraken decompression for Unreal PAK and Unreal IoStore blocks | `GalForge.Engines.Classic` (zero transitive dependencies) |
| AgeReVerse_rUGP format reference (source-level reference, no binary dependency) | git `KaramachiA217/muvluv-voice-tools` (`tools/AgeReVerse_rUGP`) | MIT | rUGP `.rio.ici` / `.rio` encrypted block framing, column deinterleaving, `CObjectArcMan` multi-volume mapping, `CrelicUnitedGameProject` and `CBoxOcean` object stream layout | Reimplemented cleanly in `RugpRioArchiveFormat.cs`; no Python or binary dependency |
| GARbro rUGP & lossy ERI references (source-level reference, no binary dependency) | git `morkt/GARbro` (`ArcFormats/rUGP/*`, `ArcFormats/Entis/EriReader.cs`, `ErisaMatrix.cs`) | MIT | rUGP `CS5i`/`CRip`/`CRip007`/`RHA` media layouts and lossy Entis ERI 8×8 DCT / LOT / YUV 4:4:4 & 4:1:1 decoding | Reimplemented cleanly in `RugpMediaDecoders.cs` and `EntisEriLossy.cs` |
| OpenL2D moc3ingbird specification reference (format layout reference only, no code/binary dependency) | git `OpenL2D/moc3ingbird` (`moc3.hexpat`) | FDPL-1.0-US (spec reference) | Live2D Cubism 3/4/5 `.moc3` binary header & section-offset table layout | Clean-room C# parser/evaluator in `Live2DMoc3Renderer.cs`; no proprietary Live2D Cubism Core DLL |
| xunit / xunit.runner.visualstudio / Microsoft.NET.Test.Sdk | 2.9.3 / 3.0.2 / 17.13.0 | Apache-2.0 / MIT | Test framework | Dev/test projects only |
| GARbro XP3 crypt algorithm family (source-level reference, no binary dependency) | git `morkt/GARbro` | MIT | XP3 profile behavior and Cxdec construction compatibility | Reimplemented in `Xp3CryptoScheme.cs`; no `Formats.dat` or `BinaryFormatter` is loaded |
| GARbro-Mod classic archive/decoder formats & scheme exports (source-level reference, no binary dependency) | git `nanami5270/GARbro-Mod` | MIT | Compatibility reference for PAZ, QLIE, Malie LIBP/LIB0, ACV1/NonColor DAT, NeXAS PAC, ShiinaRio WARC, CMVS CPZ, CaramelBox arc3/ARC4, YU-RIS, Silky's, Escu:de, FVP, Retouch, additional classic archives and media formats, NWA, PGD, RCT/RC8 (`TS00`/`TS01`), PB3B, PGX, QNT, Nitroplus NPA/NPK, Eushully ALF, Xuse XARC/GAF4, EAGLS PAK, AliceSoft old DAT, NScripter SPB/NBZ | Offline scripts (`export_classic_schemes_wave1.py`, `export_classic_schemes_wave2.py`, `export_classic_schemes_wave3.py`, `export_nitro_schemes.py`) convert metadata to typed JSON resources (`Wave1Schemes.json`, `Wave2Schemes.json`, `Wave3Schemes.json`, `NitroSchemes.json`); zero runtime `BinaryFormatter` |
| evbunpack EVB container reference (source-level reference, no binary dependency) | git `mos9527/evbunpack` | MIT | Enigma Virtual Box (`EVB\0`) container layout reference | Reimplemented cleanly in `EvbArchiveFormat.cs`; no binary dependency |
| GARbro-Mod XP3 Cxdec & extra scheme databases (data) | git `nanami5270/GARbro-Mod` | MIT | Bundled Kirikiri Cxdec parameters (`Standard`/`Senren`/`Cabbage`/`Nana`/`Riddle`) and non-Cx XP3 schemes | Converted offline to compact `Resources/Xp3CxSchemes.bin` (XCS2, 126 schemes) and `Resources/Xp3ExtraSchemes.json` (82 schemes); no `.NET BinaryFormatter` data is deserialized at runtime |
| GARbro-Mod NonColor / Mirai NCFileMap filename database (data) | git `nanami5270/GARbro-Mod` (`ArcFormats/Resources/NCFileMap.idx`, `NCFileMap.dat`) | MIT | Bundled CRC64 filename lookup for NonColor DAT and Mirai ACV1 unpacked-only archives | Embedded unchanged as `Resources/NCFileMap.idx` and `Resources/NCFileMap.dat`; used only to resolve names and offsets in archives the user opens; local companion files override the bundled copy |
| GARbro-Mod Leaf KCAP / LAC archive references (source-level reference, no binary dependency) | git `nanami5270/GARbro-Mod` (`ArcFormats/Leaf/ArcPAK.cs`, `ArcLAC.cs`) | MIT | Leaf KCAP v0/v1/v2 and Leaf LAC/LAC-Pak headers, index stride, LZSS entry prefix and XOR-0xFF name decoding | Reimplemented cleanly in `LeafKcapLacArchives.cs`; no GARbro runtime dependency |
| BouncyCastle.Cryptography | 2.7.0 | MIT | Blowfish / Camellia / bzip2 (`CBZip2InputStream` for NScripter NBZ) | `GalForge.Engines.Classic` |
| xp3-brute HXV4 / bres static recovery reference (source-level reference, no binary dependency) | git `xmoezzz/xp3-brute` | MIT | HXV4 PE resource, bres, BOOTSTRAP, TJS2 string-pool and Special-index recovery behavior; synthetic KDF/bres test vectors | Reimplemented in `Hxv4Crypto.cs`, `Hxv4ExecutableRecovery.cs` and `Hxv4Scheme.cs`; no binary dependency |
| GARbro Ethornell DSC/BW audio decoders (source-level reference, no binary dependency) | git `morkt/GARbro` (`ArcFormats/Ethornell/ArcBGI.cs`, `AudioBGI.cs`) | MIT | BGI/Ethornell `DSC FORMAT 1.00` Huffman depth table, LCG key stream and LZ back-reference layout; `bw  ` audio offset/Ogg layout | Reimplemented in `BgiDscCodec.cs` and `BgiAudioDecoder.cs` |
| GARbro Liar-soft WCG image decoder (source-level reference, no binary dependency) | git `morkt/GARbro` (`ArcFormats/Liar/ImageWCG.cs`) | MIT | WCG header (`WG` + flags/`0x20`), two palette-indexed MSB-first 16-bit channel streams and alpha inversion | Reimplemented cleanly in `WcgImageDecoder.cs`; no WPF or GARbro runtime dependency |
| GARbro DDS/PSD image decoders (source-level reference, no binary dependency) | git `morkt/GARbro` (`ArcFormats/DirectDraw/ImageDDS.cs`, `DxtDecoder.cs`, `ArcFormats/Adobe/ImagePSD.cs`) | MIT | DDS header/pixel-format masks, DXT1/3/5 block layout and PSD merged composite section layout | Reimplemented cleanly in `DdsImageDecoder.cs` and `PsdImageDecoder.cs` |
| GARbro Malie MGF image wrapper (source-level reference, no binary dependency) | git `morkt/GARbro` (`ArcFormats/Malie/ImageMGF.cs`) | MIT | 8-byte `MalieGF\\0` header wrapping a PNG stream with its 8-byte signature stripped | Reimplemented cleanly in `MgfImageDecoder.cs` with the shared `PngImageReader.cs` |
| GARbro-Mod E-mote PSB decryption (source-level reference / scheme data, no binary dependency) | git `nanami5270/GARbro-Mod` (`ArcFormats/Emote/ArcPSB.cs`, `ArcFormats/Resources/Formats.dat`) | MIT | PSB flag semantics, 6-word key schedule, header/tree XOR stream and 13 known 32-bit PSB keys | Key schedule reimplemented in `PsbBinaryReader.cs`; keys exported offline by `scripts/export_classic_schemes_wave3.py` into `Wave3Schemes.json` (`PSB.KnownKeys`) |
| Bgi_asdis v1/BP opcode/disassembler reference (source-level reference, no binary dependency) | git `KlparetlR/Bgi_asdis`, Copyright (c) 2025 Daniel Wu | MIT | BGI/Ethornell v1 opcode set, operand layout and optional `0x016` operand lookahead heuristic; BP `._bp` opcode/sub-op tables and SLEB128 variable-instruction layouts | Reimplemented in `BgiScriptDisassembler.cs` and `BgiBpDisassembler.cs`; no Python or binary dependency |
| Lucifen-Tools published LPK key database (data, no binary dependency) | git `UBTL/Lucifen-Tools`, Copyright (c) 2025 Uncle Bane | MIT | Per-title Lucifen LPK auxiliary key pairs (`LPK-Keys.json` `KnownKeys`) for 22 titles | Converted offline into `Resources/LucifenKnownKeys.json` and embedded as `GalForge.LucifenKnownKeys.json`; keys are only used to open archives the user supplies |
| shinki-emu-lucifen-formats SOB0 section/relocation reference (source-level reference, no binary dependency) | git `Project-Shinkirou/shinki-emu-lucifen`, `Source/Families/shinki-emu-lucifen-formats` | MIT OR Apache-2.0 | `SOB0` container header (`reloc_size`, `code_size`, `image_size`) and five-section relocation table layout | Reimplemented independently in `LucifenLpkArchiveFormat.cs`; `white04*.sob` key-blob locating and GUID-slice recovery are original GalForge code; no Rust or binary dependency |
| AgeReVerse_rUGP old-style AGES image bitstreams (source-level reference, no binary dependency) | git `KaramachiA217/muvluv-voice-tools` (`tools/AgeReVerse_rUGP`) | MIT | `Cr6Ti` kind 2 LSB-first delta/opaque bitstream and `CRip008` kind 3 MSB-first window bitstream with alpha code table and RGBA normalization | Reimplemented cleanly in `RugpAgesImageDecoder.cs`; no Python or binary dependency |
| NAudio Windows Media Format COM interop declarations (source-level reference, no binary dependency) | git `naudio/NAudio`, `NAudio.MediaFoundation` interop | MIT | `wmvcore.dll` `WMCreateProfileManager` / `WMCreateWriter` / `WMCreateSyncReader` entry points and `IWMMediaProps` / `IWMStreamConfig` / `IWMCodecInfo3` / `IWMWriterAdvanced` / `IWMSyncReader` vtable order | Reimplemented in `WmFormatInterop.cs` |
| WMAEncodeRS xWMA decode pipeline reference (source-level reference, no binary dependency) | git `MSIVST/WMAEncodeRS` (`src/xwma_decode.rs`) | MIT | xWMA RIFF packet layout, WMA2 encoder-profile matching, ASF reconstruction via `IWMWriterAdvanced.WriteStreamSample`, and PCM readback via `IWMSyncReader` | Reimplemented in `XwmAudioDecoder.cs`; no Rust or binary dependency |
| GARbro-Mod Propeller MGR multi-frame image decoder (source-level reference, no binary dependency) | git `nanami5270/GARbro-Mod` (`ArcFormats/Propeller/ArcMGR.cs`, `ImageMGR.cs`) | MIT | MGR frame table, per-frame unpacked/packed headers and Propeller LZSS (literal run and 13-bit overlapping back-reference) | Reimplemented cleanly in `PropellerMgrImageDecoder.cs`; no GARbro runtime dependency |
| GARbro-Mod Entis NOA encryption reference (source-level reference, no binary dependency) | git `nanami5270/GARbro-Mod` (`ArcFormats/Entis/ArcNOA.cs`) | MIT | Entry modes `SimpleCrypt32` / `BSHF` / `ERISA-Crypt`, password CRC/seed derivation, 32-byte key stream and BSHF block transposition; `IDR_COTOMI` RCDATA XML key lookup | Reimplemented in `EntisNoaCrypto.cs`, `EntisNoaCompanionKeys.cs` and `EntisNoaArchiveFormat`; cross-checked against official `noa32c 1.10A` test vectors |
| GARbro-Mod Leaf BJR image decoder reference (source-level reference, no binary dependency) | git `nanami5270/GARbro-Mod` (`ArcFormats/Leaf/ImageBJR.cs`) | MIT | BJR header layout, filename-derived line/byte keys and bitmap row restoration | Reimplemented cleanly in `LeafAndEaglsImages.cs` (`LeafBjrImageDecoder`); no GARbro runtime dependency |
| GARbro-Mod classic media decoder references (source-level reference, no binary dependency) | git `nanami5270/GARbro-Mod` (`Silky/ImageAKB.cs`, `Kaguya/ImageAP.cs`/`ImageAO.cs`, `Sas5/ArcIAR.cs`/`ImageIAR.cs`, `AliceSoft/ImageAJP.cs`, `CatSystem/ImageHG2.cs`, `YuRis/ImageYCG.cs`, `Nexas/ImageGRP.cs`, `Palette/ImagePGA.cs`, `CaramelBox/ImageFCB.cs`, `AZSys/ImageCPB.cs`, `Cmvs/ImageMSK.cs`/`ImagePB2.cs`, `RealLive/ImagePDT.cs`, `Leaf/ImageLFG.cs`, `Qlie/ImageABMP.cs`, `Artemis/ImageIPG.cs`, `Cri/AudioADX.cs`, `Softpal/AudioBGM.cs`) | MIT | Header layouts, LZSS/delta/bitstream compression, channel mappings, and ADX ADPCM filter parameters | Reimplemented cleanly in `SilkyAkbImageDecoder.cs`, `KaguyaApImageDecoder.cs`, `Sas5IarImageDecoder.cs`, `AliceAjpImageDecoder.cs`, `Hg2ImageDecoder.cs`, `CriAdxAudioDecoder.cs`, and per-engine files under `Engines/`; no GARbro runtime dependency |

Security audit: `dotnet list GalForge.sln package --vulnerable --include-transitive` reported **0** known vulnerable packages at audit time (2026-12-30).

## Source-Level Attribution

- **GARbro** (`https://github.com/morkt/GARbro`, Copyright (c) 2014-2020 morkt, MIT): XP3 crypto family behavior and Cxdec scheme structure were used as a compatibility reference and reimplemented in GalForge. GalForge does not deserialize GARbro's `Formats.dat`.
- **GARbro-Mod** (`https://github.com/nanami5270/GARbro-Mod`, MIT): its public XP3 `KnownSchemes` database of Cxdec parameters was converted offline into GalForge's bundled `Xp3CxSchemes.bin` resource (`Xp3KnownCxSchemes.cs`, regenerated with `scripts/export_xp3_cx_schemes.py`), and public classic archive/decoder format specifications and built-in classic scheme tables were converted offline into typed JSON resources (`Wave1Schemes.json`, `Wave2Schemes.json`) with zero runtime `BinaryFormatter` usage. The schemes are used only to decrypt archives the user opens; no game files are modified or distributed.
- **evbunpack** (`https://github.com/mos9527/evbunpack`, MIT): Enigma Virtual Box (`EVB\0`) container header and node structure were used as a source-level compatibility reference and reimplemented in `EvbArchiveFormat.cs`.
- **xp3-brute** (`https://github.com/xmoezzz/xp3-brute`, MIT): HXV4 PE-resource / bres / BOOTSTRAP / TJS2 string-pool recovery flow and synthetic KDF/bres test vectors were used as a compatibility reference and reimplemented in GalForge.
- **GARbro** (`https://github.com/morkt/GARbro`, MIT): the Ethornell `ArcBGI.cs` DSC decoder (`DscDecoder`), `AudioBGI.cs` `bw  ` wrapper handling and archive directory layout were used as a compatibility reference for `BgiDscCodec.cs`, `BgiAudioDecoder.cs` and `BgiArcArchiveFormat`.
- **GARbro** (`https://github.com/morkt/GARbro`, MIT): the Liar-soft `ImageWCG.cs` WCG decoder (header flags, dual palette-indexed 16-bit channel streams, run encoding and alpha inversion) was used as a compatibility reference for `WcgImageDecoder.cs`.
- **GARbro** (`https://github.com/morkt/GARbro`, MIT): the DirectDraw `ImageDDS.cs`/`DxtDecoder.cs` DDS pixel-format and DXT1/3/5 block layout, and the Adobe `ImagePSD.cs` PSD section layout were used as compatibility references for `DdsImageDecoder.cs` and `PsdImageDecoder.cs`.
- **GARbro** (`https://github.com/morkt/GARbro`, MIT): the Malie `ImageMGF.cs` header/PngFormat wrapping rule was used as a compatibility reference for `MgfImageDecoder.cs`.
- **GARbro** (`https://github.com/morkt/GARbro`, MIT): the BGI `ImageCBG.cs` CompressedBG v2 header fields, dual Huffman grammar, 8x8 DCT coefficient ordering, signed row-block offsets and alpha run format were used as a compatibility reference for `BgiCbgV2Decoder.cs`; the decoder is a clean-room implementation with its own parsing and bounds checks.
- **GARbro-Mod** (`https://github.com/nanami5270/GARbro-Mod`, MIT): the E-mote `ArcPSB.cs` PSB encryption/decryption layout and its `Formats.dat` `PSB/EMOTE` known-key array (13 32-bit keys) were used for `PsbBinaryReader.cs`; keys are exported offline via `scripts/export_classic_schemes_wave3.py` (alongside the 33 Majiro RCT keys) into `Wave3Schemes.json`.
- **GARbro-Mod** (`https://github.com/nanami5270/GARbro-Mod`, MIT): the public `NCFileMap.idx`/`NCFileMap.dat` filename database is embedded unchanged for resolving unpacked NonColor DAT and Mirai ACV1 entries; Leaf KCAP/LAC header and decompression behavior from `ArcPAK.cs` and `ArcLAC.cs` was reimplemented in `LeafKcapLacArchives.cs`. The database contains filenames/hashes only, and is used solely for user-supplied archives.
- **Bgi_asdis** (`https://github.com/KlparetlR/Bgi_asdis`, MIT, Copyright (c) 2025 Daniel Wu): its v1 opcode table (`bgiop.py`), `bss_mapping.json` function names and disassembler operand/lookahead behavior were used as a compatibility reference for `BgiScriptDisassembler.cs`; its BP opcode/sub-op tables (`src/bp/bpop.py`) and variable-instruction decoder (`src/bp/bpdis.py`) were used as a compatibility reference for `BgiBpDisassembler.cs`. The C# implementation is original and has no Python runtime dependency. BP2 `._bsi` block/key/value handling and the general BGI text fallback are based on observed files and public format descriptions; no third-party code was copied for them.
- **GalForge native probe** (`native/GalForge.Probe/probe.c`): original GalForge code compiled into the bundled x64 probe DLL. It has no third-party runtime dependency beyond Windows system libraries.
- **Lucifen-Tools** (`https://github.com/UBTL/Lucifen-Tools`, Copyright (c) 2025 Uncle Bane, MIT): the published `LPK-Keys.json` `KnownKeys` table (22 titles) was converted offline into `Resources/LucifenKnownKeys.json` (embedded resource `GalForge.LucifenKnownKeys.json`). GalForge tries these auxiliary key pairs only when opening a user-supplied LPK whose own `gameinit.sob` no longer embeds the key table (for example `Ore-tachi ni Tsubasa wa Nai AfterStory`); no game files are distributed or modified.
- **shinki-emu-lucifen** (`https://github.com/Project-Shinkirou/shinki-emu-lucifen`, MIT OR Apache-2.0): the `shinki-emu-lucifen-formats` crate's `SOB0` container header and relocation-table layout were used as a format compatibility reference for parsing `white04*.sob` bootstrap scripts in `LucifenLpkArchiveFormat.cs`. The key-blob location logic and the GUID-slice XOR key recovery were derived from observed game data (Exodus/Awareness/DE/APRIORI); no Rust code or binary dependency is included.
- **GARbro-Mod** (`https://github.com/nanami5270/GARbro-Mod`, MIT): `ArcFormats/Entis/ArcNOA.cs` was used as a compatibility reference for Entis NOA `SimpleCrypt32`/`BSHF` decryption and `IDR_COTOMI` key lookup. The companion `*data.noa` double-MD5 candidate derivation follows the public community write-up at `https://www.kungal.com/topic/4732` (らぶ２Ｑuad 完整工作记录), reimplemented with CRC-32 verification so unverified candidates are never returned.
- **GARbro / GARbro-Mod** (`https://github.com/morkt/GARbro`, `https://github.com/nanami5270/GARbro-Mod`, MIT): the Entis `AudioMIO.cs` Music-Interleaved/Orthogonal container, `MioDecoder.cs` lossless and LOT sound transforms, `ErisaMatrix.cs` ERISA DCT/LOT math, and `EriReader.cs` ERINA Huffman/RL bitstream handling were used as compatibility references and ported with bounds checks into `MioAudioDecoder.cs` and `MioErisa.cs`.
- **GARbro-Mod** (`https://github.com/nanami5270/GARbro-Mod`, MIT): Additional classic image and audio decoders (`AKB`/`AKB+`, `AP`/`AO`/`AP-0`/`AP-2`/`AP-3`, `IAR`, `AJP`, `HG-2`, `YCG`, `GR1`/`GR2`/`GR3`, `PGAP`, `FCB`, `CPB`, `MSK0`, `PB2A`, `PDT10`/`PDT11`, `LEAFCODE`, `ABMP6`, `IPG0`, `ADX`, and Softpal `BGM `) were reimplemented cleanly with bounds, cancellation, and resource-limit checks.

- **GARbro-Mod** (https://github.com/nanami5270/GARbro-Mod) provided the format layouts, compression algorithms, color transforms and audio tables adapted for extended classic image and audio decoders. This covers the image and audio families listed in docs/FORMATS.md, including KID/TIM2, KaGuYa ANM/BMR, Leaf, ShiinaRio, Liar-soft, HuneX, CMVS and CRI HCA. No GARbro runtime binaries are required.
- **GARbro / GARbro-Mod** (`https://github.com/morkt/GARbro`, `https://github.com/nanami5270/GARbro-Mod`, MIT): format specifications, compression routines, and table layouts were used as source-level compatibility references for extended classic archive and media formats (55 archive readers across CRIWARE, AliceSoft, Crowd, Circus, RealLive, MAGES, CatSystem2, CMVS, KaGuYa, Liar-soft, Silky's, SoftPal, Interheart, Palette, Nitroplus, MAGI, NSystem, Noesis, Astronauts, NEKO WORKs, LightVN, Suika, MOONSTONE, NekoNovel, MangaGamer, FrontWing, Key, Bishop, ActiveSoft, LiLiM, Riddle Soft, Rit's, DDSystem, SH System, Debonosu, GPK2, Yatagarasu, Kogado, and NekoPack; plus EPA, MGD, FWGI/FWEI, CZ0–CZ4, BSG, GCP, GFB, and OGGPAK media decoders). All implementations are safe managed C# with bounds, cancellation, and resource-limit checks, and zero runtime GARbro dependency.

- **GARbro-Mod** (MIT) provided additional archive and media layout references for additional classic archive, image, and audio decoders. The PW10 and Kaas sample tables in `ClassicAdditionalAudio.cs` are adapted from `ArcFormats/BellDa/AudioPW.cs` and `ArcFormats/Kaas/AudioKAAS.cs`, Copyright (C) 2017 by morkt.

- **GARbro-Mod** (MIT, https://github.com/nanami5270/GARbro-Mod) supplied the stereo LOT rotation and overlap reference in `ArcFormats/Entis/MioDecoder.cs` and `ErisaMatrix.cs`. Additional classic engine readers follow format layouts for Abogado, Ads, Aims, AnimeGameSystem, Banana, BeF, BellDa, BlackCyc, BlueGale, Carriere, Cherry, Cromwell, CsWare, DAC, DenSDK, elf, Ffa, GScripter, HSP, Ism, Kaas, KScript, LiveMaker, Macintosh, Maika, Mebius, NekoSDK, NipponIchi, Otemoto, Primel, PS1, Seraphim, Slg, Stack, Strikes, Studio e.go!, Sviu, Tanaka, TechGian, Triangle, uGOS, UMeSoft, VnEngine, and Youkai. The C1/D1/F1 and BPR decoders also reference `Maika/ArcMK2.cs`. The WV5 magnitude table is adapted from `Maika/AudioWV5.cs`, Copyright (C) 2018 by morkt. The GRX displacement table is adapted from `UMeSoft/ImageGRX.cs`.
- **VGAudio 2.2.1** (MIT) supplies ADX type 8 and 9 key construction and processing for caller-supplied keys.

### GARbro and GARbro-Mod license

The MIT License (MIT)

Copyright (c) 2014-2020 morkt

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

### VGAudio license

The MIT License (MIT)

Copyright (c) 2016 Alex Barney

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

## Explicitly Excluded Dependencies

- **FreeMote** (`CC BY-NC-SA 4.0`): Excluded from GalForge source and binaries. PSB/MDF/`.pimg` support is implemented clean-room under MIT.
- **GARbro `BinaryFormatter` `Formats.dat`**: Rejected due to unsafe deserialization and .NET 10 removal. Replaced by a strictly typed, versioned JSON scheme catalog (`data/schemes.builtin.json`).
- **Python `pickle.loads`**: Never invoked. Ren'Py `.rpa` index parsing uses a clean-room restricted primitive-only VM (`SafePickleReader`).
- **OozSharp / Powzix ooz** (`GPL-3.0`): Excluded due to GPLv3 source headers. Oodle Kraken support uses MIT-licensed `Aliphaticus.KrakenDecoder` `0.1.0`.
- **Proprietary Live2D Cubism Core DLL & Spine proprietary runtimes**: Excluded. Live2D `.moc3`/`.model3.json`/`.motion3.json`/`.exp3.json` and Spine 3.x/4.x `.json`/`.skel` rendering are implemented clean-room in pure C# + SkiaSharp.
