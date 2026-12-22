# Classic format support

Use `ClassicEngineRegistration.Register` with the three Core registries. The implementation uses the BCL and the solution's Core and Infrastructure projects. It does not launch any engine or load game code.

## Opening archives

On success, dispose the session to release its source. A returned entry source or stream has its own lifetime. On failure the opener retains ownership of the original source. Untransformed contiguous entries are slices. Transformed or segmented entries are materialized on demand and must fit `MaxMemoryCacheBytes` and `MaxExtractionBytes`.

Use `OperationContext.Keys` to supply parameters. Lookup uses the archive format ID first, then its engine family. The following are the supported profiles.

| Format | Coverage and parameters |
| --- | --- |
| XP3 | Kirikiri v1 and chained v2 indexes, raw or zlib, UTF-16LE and byte-counted CP932 names. Protected entries accept a caller-provided `IXp3Transform`, `xp3_xor_key`, or the data-only profile below, in that order. XOR accepts a byte such as `0xAB` or a repeating hex sequence such as `AABBCCDD`. An available protected-entry Adler-32 is checked when the entry opens. |
| Siglus | Scene PCK name/data tables and OVK Ogg entries. `siglus_key` is exactly 32 hex digits. For flagged scenes it removes the per-scene 16-byte repeating XOR layer. The returned .ss bytes can still contain a script-specific codec or secondary transformation. |
| Artemis | PFS 2, 6 and 8. Version 8 uses SHA-1 of the complete index block as the repeating per-entry mask. |
| BGI | PackFile and BURIKO ARC20 directory layouts. Payloads retain any inner compression. |
| AdvHD | Extension-grouped WillPlus directories with 9 or 13 byte stems, and AdvHD UTF-16LE names with data-relative offsets. |
| CatSystem2 | 64-byte KIF names, plain or keyed. The protected form requires the caller's `v_code2` string. Blowfish operates on complete 8-byte blocks. KIF uses the passphrase for names and does not authenticate those names. |

Missing parameters produce a protection requirement. A structurally valid key cannot always be authenticated, particularly for KIF names and Scene PCK. Verify the resulting names and bytes against a known sample.

### XP3 precomputed controls

`xp3_cxdec_scheme` accepts a strict JSON object. It represents caller-provided precomputed controls. It does not interpret a game-specific control program, generate code, or derive controls from an executable.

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

## Images and layers

All decoded images use straight RGBA8888. Signed placement, image-set canvas dimensions and subimage indexes are retained where available.

* TLG0 tags use length-prefixed UTF-8 fields. TLG5 supports raw and slide-compressed planes. TLG6 uses the standard built-in Golomb table, block filters and predictors.
* G00 supports true-color, indexed and multi-cut images. HG-3 supports standard zlib/RLE image slices. JPEG/WebP HG-3 tags and DCT-based CompressedBG v2 are outside the supported subset. BGI raw and lossless CompressedBG are supported.
* WIPF handles indexed and planar color frames. An absent sibling MSK leaves opaque pixels and emits a warning. PNAP supports non-interlaced RGB8/RGBA8 PNG layers, with premultiplied colors converted to straight alpha.
* Kirikiri accepts tabular stand rows, JSON layer arrays and KBAD100 binary dictionaries. Artemis accepts declarative name/file and coordinate assignments in IPT/AST text. No script is evaluated.
* PSB v2–4 and MDF expose a metadata tree. Indexed resources remain references. PIMG uses explicit layer file references when present and otherwise assumes `<stem>_<layer_id>.png`. Embedded resource rendering and protected PSB trees are outside this reader's scope.

## Format references

The synthetic tests cover the listed layouts and small independent byte and pixel vectors. Compatibility with arbitrary game-specific variants has not been established.

* [Kirikiri Z TLG format](https://github.com/krkrz/krkrz/blob/master/visual/LoadTLG.cpp) and [TJS binary tags](https://github.com/krkrz/krkrz/blob/master/tjs2/tjsBinarySerializer.h)
* [Siglus asset formats](https://docs.rs/siglus_assets/latest/siglus_assets/) and [Scene PCK header](https://docs.rs/siglus_assets/latest/siglus_assets/scene_pck/struct.PackScnHeader.html)
* [Artemis PFS layout](https://sakari.top/posts/2025/artemis-pfs/) and [WillPlus archive layout](https://deepwiki.com/marcussacana/WillPlusManager/5.1-archive-format-specification)
* [KIF archive](https://github.com/trigger-segfault/TriggersTools.CatSystem2/wiki/KIF-Archive), [HG-3 image](https://github.com/trigger-segfault/TriggersTools.CatSystem2/wiki/HG%E2%80%903-Image) and [HG pixel coding](https://github.com/trigger-segfault/TriggersTools.CatSystem2/wiki/HG%E2%80%90X-ProcessImage)
* [E-mote PSB/MDF overview](https://docs.rs/emote-psb/latest/emote_psb/)
