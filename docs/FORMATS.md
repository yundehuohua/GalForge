# GalForge 已实现格式与技术细节 / Implemented Formats & Capabilities

本文档汇总 GalForge 当前注册的归档、图像、音频、立绘元数据、骨骼动画、脚本/文本解码器以及视频识别与运行时密钥提取细节。经典引擎底层实现说明另见 [src/GalForge.Engines.Classic/FORMATS.md](../src/GalForge.Engines.Classic/FORMATS.md)。

当前注册：**98 个归档和资源组读取器、36 个图像解码器、10 个音频解码器、6 个立绘元数据读取器、2 个骨骼动画渲染器（Live2D / Spine）和 1 个文本解码器**。一个引擎可以对应多个读取器，识别到封包后仍需检查具体版本和条目编码。

---

## 经典日系引擎（`GalForge.Engines.Classic`）

| 引擎 | 归档格式 | 图像解码 | 立绘元数据 | 参数 / 备注 |
| :--- | :--- | :--- | :--- | :--- |
| Kirikiri 2 / Z | `.xp3`（v1 / v2、zlib/zstd/raw、多段、`hnfn`） | `.tlg`（TLG0 标签 / TLG5 / TLG6，自动识别单字节 XOR） | `.txt` / `.sinfo` / `.json` / `.pbd` | 自动识别常见无密钥变换，内置 126 个 Cxdec + 82 个非 Cx 方案（按受保护条目 Adler-32 自动验证匹配），支持 Akabei/Mado 种子（含 31 字节 XOR 过滤器）、Stripe/XOR、旧版 control block、完整 Cxdec JSON、`{"profile":"cxdec","known":"..."}` 引用、仅凭 `adlr` 判定加密、伴随 `xp3filter.tjs` 解析、伴随 `.tpm` 插件（支持向父目录 `plugin` 查找）、EXE 内嵌 CXdec DLL 参数恢复、大文件流式检测、HXV4 静态恢复与真实文件名恢复 |
| SiglusEngine / RealLive | `.pck` / `.ovk` | `.g00`（Type 0/1/2 多切图） | `G00` 切图坐标 | 支持 Scene.pck 双层 XOR（内置 256 字节表 + 16 字节 exe key）与 LZSS 解压；离线可从 `SiglusEngine*.exe` 代码模式、`暗号.dat`/`key.txt` 或 `Gameexe.dat` + `Scene.pck` 资源约束求解恢复 `siglus_key` |
| Artemis | `.pfs`（v2 / v6 / v8 SHA-1） | - | `.ipt` / `.ast` | 标准 v8 索引 SHA-1 掩码 |
| BGI / Ethornell | `.arc`（PackFile / BURIKO ARC20） | 原始 / 无损 CompressedBG v1 / DCT CompressedBG v2 | - | 保留内部载荷压缩；归档打开时透明解压 `DSC FORMAT 1.00`；v1 字节码与 `._bp` BP 系统脚本反汇编预览/TXT 导出、`BitmapNameDB`/`ScenarioDB` 可读表格、BP2 `._bsi` 字符串表导出 UTF-8 JSON；`bw  ` 音频容器（Ogg Vorbis）支持预览与 OGG 导出；其他私有数据有界提取可读字符串 |
| AdvHD / WillPlus | `.arc`（WillPlus 分组 / UTF-16LE） | `.wip`（+`.msk` 伴随融合）/ `.pna` | `PNA` 多层偏移 | 非交错 RGB8/RGBA8 PNG（升级支持 16 位、灰度 1/2/4 位、调色板 + tRNS） |
| CatSystem2 | `.int`（`KIF\0` 明文 / Blowfish） | `.hg3`（zlib / RLE、JPEG、WebP、PNG、独立透明度） | `HG-3` 多层偏移 | 无显式密钥时自动从同目录/上级目录 EXE 的 `V_CODE2`/`V_CODE`/`KEY_CODE`（`windmill`）恢复口令，并回退公开口令表；仍支持显式 `v_code2` 覆盖 |
| Lucifen | `.lpk`（LPK1） | `.elg` | - | 默认 scheme、`SCRIPT.LPK` 内 `gameinit.sob` / `white04*.sob`（配合 EXE `{GUID}` 掩码）自动恢复密钥、22 个标题公开密钥库 |
| M2 PSB / E-mote | - | `.pimg`（内嵌 TLG 图层合成，base/diff 变体） | `.pimg` / `.psb` / `.mdf`（clean-room MIT） | 无 FreeMote 代码；支持标志位明文元数据及 GARbro-Mod 内置 13 个 PSB 密钥的加密头/树解密；首图默认预览完整 base，分组可见性/透明度生效，单文件最多输出 8 个 base/差分变体 |

---

## 其他已接入的资源包

打开游戏目录或单个封包即可使用。导出原文件时会保留引擎内部的图像、音频和脚本格式；需要 PNG / WAV / OGG / TXT 时可在界面勾选“自动转标准格式”或 CLI 使用 `--decode-images` / `--decode-scripts`。

桌面端默认先列出当前目录，再在后台抽样识别引擎。常见媒体优先按扩展名分类，封包里的未知媒体只抽查少量小条目，选中预览或转换时再读取实际内容。点击顶部 **完整识别** 可从根路径重新打开并深入扫描。命令行默认保留完整识别。

| 引擎或文件标识 | 可读取的格式 | 限制与附加能力 |
| :--- | :--- | :--- |
| Majiro | ARC V1、V2、V3 | CP932 文件名，支持 V1 末尾偏移记录；配套 `.rct`/`.rc8`（`TC00`/`TC01`/`TS00`/`TS01`/`8_00`）图像解码与 33 条已知密钥 |
| HuneX | HFA，HUNEXGGEFA10 | 导出原始资源 |
| PAC VER-1.00 | PAC，48 / 52 字节记录 | 支持 SPM 原始导出，UnityFS 直接读取及 QuickLZ 3 级解压，可展开 `.bundle` 继续浏览 |
| SoftPal | PAC，带 EOF 尾标的 40 字节目录 | 配套 `.pgd` 图像解码 |
| MAGES / 5pb. | MPK v2 | 原始条目和 zlib 解压 |
| KID | LNK，常见后缀 DAT | 原始条目，压缩条目标记为不可用 |
| RealLive | NWK | 导出 `.nwa` 音频；内置 `audio.reallive.nwa` 可解码为 WAV |
| AOS | AOS，273 字节文件头 | 原始条目 |
| Yuka | YKC001，YKC 或 DAT | 支持分散存放的文件名及追加数据 |
| GAMEDAT | PAC2，DAT 或 PAK | 32 字节文件名表 |
| Circus | CRM / CRXB v1 | 支持 CRXG v2/v3 真彩色、CRXD 差分、CRM 内的 CRXJ 引用、PNG 导出与 XPCM 音频解码 |
| NScripter / ONScripter | NSA、SAR | NSA 支持原始、LZSS、SPB 与 NBZ |
| AliceSoft | ALD / AFA v1–v2 / System 3 旧版 DAT | ALD 按分卷独立打开；AFA 支持 `AFF` 异或头解码；配套 `.qnt` 图像解码 |
| fPK | PK，cLST / cNAM / cDAT | 支持明文目录 |
| Eushully AGE | ALF、AAI、SYS4INI.BIN、AGF；配套 `.XWM` | 打开索引后可预览并导出 AGF 图片（4/8 位调色板、24/32 位真彩色、LZSS、ACIF 透明度平面）；`.XWM`（Microsoft xWMA）音频可预览并解码导出 WAV |
| Propeller | `MPK`、`MGR` 多帧图片 | `MPK` 支持索引后追加条目；`MGR` 支持 1–256 帧、Propeller LZSS 解压及每帧 BMP→PNG（`name#0000` 多帧输出） |
| rUGP (âge) | `.rio`、`.rio.ici`（含 `.rio.002`/`.rio.003` 分卷）、`CS5i`、`CRip`/`CRip007`、旧式 AGES（`Cr6Ti`/`CRip008`）、`RHA` | 支持明文 RIO（`0x596E32CD`）与加密 `.rio.ici` 多分卷目录读取，内置 `CS5i`/`CRip`/`CRip007`/旧式 AGES 图像解码与 `RHA`→MP3 音频转换 |
| Entis GLS | NOA、ERI / EMI、MIO | 支持嵌套目录、原始条目、ERISA-N 压缩，以及 `SimpleCrypt32`、`BSHF`、`ERISA-Crypt`、`BSHF+ERISA` 加密与伴生 EXE `IDR_COTOMI` / `*data.noa` 双层 MD5 自动口令派生；支持无损与有损 8×8 DCT / LOT ERI 图像，以及 `.mio`（`LOT_ERI` / `Lossless_ERI`）解码为 WAV |
| Unreal Engine | PAK、IoStore | PAK 支持 v1–v8、非冻结 v9、v10/v11 `FullDirectoryIndex` 及仅含 `PathHashIndex`；IoStore 支持本地未加密 v1–v8 `.utoc`/`.ucas`。压缩支持原始、zlib、gzip、LZ4、Zstd 及 MIT 纯托管 Oodle Kraken（其余 Oodle 子算法可通过绝对路径环境变量 `GALFORGE_OODLE_DLL` 显式指定） |
| Live2D Cubism | `.model3.json`、`.model.json`、`.moc3`、`.moc`、`.motion3.json`、`.exp3.json` | 双击打开资源组可按清单导出贴图/动作/表情；内置纯 C# + SkiaSharp（MIT，无闭源 Cubism Core DLL）Cubism 3/4/5 骨骼变形与动画渲染器，支持桌面端实时预览/播放/时间轴拖动与 CLI `render-anim` 导出 PNG 帧序列 |
| Spine | `.atlas`、`.atlas.txt`、`.json`、`.skel` | 静态图集可按区域还原旋转/裁切导出 PNG；内置纯 C# + SkiaSharp（MIT）Spine 3.x/4.x `.json` 与 4.x 二进制 `.skel` 骨骼动画渲染器，普通解包默认保留原始 `.json`/`.skel` 文件 |
| Minori / Fuyin | `.paz`（含 `.pazA`..`.pazZ` 分卷）、`FUYINPAK` | 支持明文与加密 PAZ（Blowfish/RC4/XOR、视频表、8–16 字节 NUL 填充 zlib、本地化前缀回退）及 `paz_scheme` 覆盖 |
| QLIE | `.pack`（FilePack v1.0 / 2.0 / 3.0 / 3.1） | 支持 `1PC\xFF` 压缩、伴生 `key.fkey` 与 PE `TFORM1`/`IconKeyImage` 提取、`qlie_key` / `qlie_key_file` / `hash_ver` 覆盖 |
| Malie | `.dat` / `.lib`（LIBP / 旧版 `LIB\0`） | 支持明文 LIBP、Camellia 与 CFI 解密、1024/4096 对齐自动探测及 `malie_key` / `malie_align` 覆盖；配套 `.mgf` 图像解码 |
| Mirai / NonColor | `.dat` / `.acv`（ACV1） | 支持内置方案及 `acv_key` / `acv_filelist` 覆盖；未打包哈希条目优先查内置的 GARbro-Mod `NCFileMap.idx/.dat`，同目录伴随文件可覆盖 |
| NeXAS | `.pac`（`PAC\0`/`\x7f`/u/v/w/`=`/legacy） | Huffman 目录、Raw/LZSS/Huffman/zlib/Zstd（`ZstdSharp.Port 0.9.1`）；兼容条目尾部对齐填充与 GBK/CP936 文件名 |
| ShiinaRio | `.war` / `.warc`（WARC 1.4–1.7）；配套 `.s25` 与 `.ogv` | RangeCoder/zlib 目录、`YPK`/`YLZ`/`YH1`、ExtraCrypt 及 `warc_scheme` / `warc_key` 覆盖；`S25\0` 多帧图像导出 PNG，`OGV\0` 导出 OGG |
| CMVS | `.cpz`（CPZ6 / CPZ7） | 伴生 `start.ps3` `arc_key` 解析、`PS2A` 解压及 `cpz_scheme` / `cpz_archive_key` 覆盖 |
| CaramelBox | `.bin`（`arc3` / `ARC4`） | `arc3` 长文件名与 LZE；`ARC4` `tS`/`tZ` LCG 解密解压与分段拼接 |
| YU-RIS | `.ypf`（`YPF\0`） | 多版本索引解密与 zlib 解压（拒绝假 MPEG `.ypf`）；混合 UTF-8/CP932/GBK 文件名按可读性择优 |
| Silky's / Escu:de | `.arc` / `.chs` / `.bin`（`ESC-ARC2`） | Silky's LZSS；Escu:de v1/v2 与 `acp\0` LZW |
| FVP / Retouch / EVB | `.bin` + `hzc1`/`NVSG`；`.grp`（`AiFS`）+ `.gyu`；`EVB\0` | FVP 无扩展名图像解码；Retouch 多卷与 GYU（支持 `gyu_key`）；EVB 按魔数匹配内部归档并支持 aPLib 分块 |
| 其他经典 Wave 2 & 扩充格式 | KaGuYa `WFL1`/`LINK4`、SAS5 `iar`/`war`/`GAR`、Liar `XFL`（+`.wcg`）、NekoPack、Palette `PACK2`、Terios `ARCX`、GsWin `DataPack5`、DenSDK `DAF2`、Cadath `KAR`、D.O./Ikura `SM2MPX10`/`GANM0100`（+GGP/GGA0/256G/DRG）、G2 `GCEX`、BasiL `MIF`、Flying Shine `PackOnly`、YOX、LunaSoft `ぱく`、M no Violet `dat`、FC01 `MRG`、AZSys `ARC\x1a`、DxLib `DXA8`（`dx_key`）、BlackRainbow `PAK`、DeepBlue `AC`、Nitroplus `NPA`/`NPK`（26 NPA + 3 NPK）、CRIWARE `CPK`（`@UTF`+`CRILAYLA`）、Xuse `XARC`/`GAF4`、9planets `DAT`、LittlePrincess `ARC`、Marron `Lump.cpn`/`.dat`、EAGLS `PAK`/`IDX`、GLib2 `.g2`（标 `ProtectedResource`）、Leaf `KCAP`/`LAC`、Interheart `FPK`（`ZLC2`）、KISS `CM3D2` `.arc`、Giga `GX4`、XPCK（`.pck` + Zstd 索引） | 均已接入 `ClassicEngineRegistration`；支持 `.g01`/`PB3B`/`PGX`/`QNT`/`.wcg`/`.mgf`/`.psd`/`.tga`/`.dds` 及按魔数识别的改扩展名标准图片（BMP/PNG/JPEG/GIF/WebP） |
| ZIP 容器 | ZIP、NW、LOVE、APK、JAR、OBB、部分 PAK / DAT / BIN 及签名实际为 ZIP 的文件 | 支持 ZIP32 / ZIP64、存储与 Deflate，读取时验证 CRC-32；支持 PKZIP `.z01`..`.zip` 与字节切分 `.zip.001` 分卷；超出内存上限时使用受限临时文件 |

---

## 现代跨平台引擎（`GalForge.Engines.Modern`）

| 引擎 | 支持范围 | 备注 |
| :--- | :--- | :--- |
| Unity | `.bundle` / `.unity3d` / `.assets`（`AssetsTools.NET` 3.0.6 MIT） | `Texture2D` / `Sprite` 裁剪转 PNG、`TextAsset`、偏移头诊断；Unity 3.x/4.x（v9–v15）旧版 Serialized Assets 按 class id 枚举并无损原始抽取；大型 `.assets` 使用受限临时文件流式打开 |
| Electron / TyranoScript | `.asar` | 零拷贝切片浏览与解包 |
| RPG Maker MV / MZ / XP / VX / VX Ace | `.rpgmvp`/`.png_`、`.rpgmvo`/`.ogg_`、`.rpgmvm`/`.m4a_`；`.rgssad`/`.rgss2a`/`.rgss3a`（v1/v3） | MV/MZ 自动读取伴随 `System.json` 或显式 `encryptionKey`；RGSSAD 支持位置无关惰性 XOR 解密 |
| Ren'Py | `.rpa`（v2.0 / v3.0） | clean-room 受限 VM `SafePickleReader`，拒绝全部可执行/全局操作码 |
| Godot | `.pck`（v1 / v2 / v3 `GDPC`） | 加密目录/条目显式标记为 `ProtectedResource` |

---

## 专题解析细节

### BGI / Ethornell 脚本与文本表

对 `.arc` 中无扩展名的 `DSC FORMAT 1.00` 数据自动做 Huffman + LZ 解码，再按内容识别并转换为可读文本：

- **v1 字节码**（`BurikoCompiledScriptVer1.00` 头或无头 `load_base` 流）：反汇编为 `load_base()`、`push_string("...")`、`f_PrintMessage()` 等指令，包含跳转标签；按 Bgi_asdis 上下文规则处理 `0x016` 可选操作数，字符串表不要求 4 字节对齐。
- **`._bp` BP 系统脚本**：16 字节头 + 单字节操作码 + SLEB128 立即数 + 相对字符串引用，反汇编含跳转标签。
- **`BitmapNameDB` / `ScenarioDB`**：输出带索引的 UTF-8 文本表。
- **BP2 `._bsi` 字符串表**：解析为按原顺序排列的 UTF-8 JSON（块名 → key → value），便于对照与翻译。
- **`bw  ` 音频容器**：自动标记为音频，支持内置播放与解包转 `.ogg`。
- **回退策略**：其他无法完整解析的脚本/表有界提取 NUL 分隔的 CP932/GBK/UTF-8 可读字符串。解包时在原文件名后追加目标扩展名（如 `Scenario0000.txt`、`script._bp.txt`、`sc._bsi.json`），避免同名不同后缀互相覆盖；GUI 勾选“自动转标准格式”或 CLI `--decode-scripts` 启用。

### 视频条目分类与外部播放

- VFS 对封包条目和宿主文件做扩展名 + 容器魔数识别，将 MP4 / QuickTime / 3GP、MKV / WebM、AVI、WMV / ASF、MPEG-PS / MPEG、MPEG-TS / M2TS、FLV / F4V、AMV、RealMedia、DivX、Bink / Bink 2、CRI USM / Sofdec（`.sfd`）、Entis MEI（`Entis\x1a` + `Moving Entis Image`）、PSP PSMF、PlayStation PSS、GameCube THP、Smacker、FLI/FLC、YUV4MPEG2、IVF、NSV 等标为“视频”。
- `.ts` 仅在检测到连续 MPEG-TS 同步包时判定为视频；`.ogv`/`.ogm` 解析 Ogg 页并仅在 BOS 页含 `0x80 "theora"` 时判定为视频（ShiinaRio `OGV\0` 与 Ogg Vorbis 保持音频）；`.mei` 仅按 Entis 签名判定，不误判 MusicXML MEI；`ftyp` 校验盒子长度并排除 M4A/AVIF/HEIF。
- 双击视频或点击“用外部播放器打开”时，后台流式写入 `%TEMP%\GalForge\video-preview` 的白名单扩展名临时副本再交给系统默认播放器打开，原文件不修改、不转码；切换选择、关闭窗口或失败时自动清理。Entis MEI（`video.entis.mei`）因系统播放器无法直接解码而禁用外部播放按钮，保留识别与原样解包。

### Entis GLS `.mio` 音频

- 解析 `SoundInf` / `Stream` / `SoundStm` 分块后，按 ERISA 位流与 ERINA 自适应 Huffman 解码 16 位 PCM，支持 `LOT_ERI` 重叠加窗 DCT/LOT 与无损 8/16 位流，输出标准 WAV，供内置播放与“自动转标准格式”导出。
- 尚未实现的 `LOT_ERI_MSS`（`0x105`）与 `Nemesis` 变体会返回明确的“不支持变体”错误，不会输出伪音频。

### 运行时密钥提取（Windows，`GalForge.Application.RuntimeKeyExtractor`）

- **显式目标选择**：GUI 通过文件选择器明确选择游戏主程序；CLI 必须显式传入 `--exe <path>`，不会自动猜测或启动目录中的其他程序。存在相同路径的运行中进程时只读附加，否则启动用户指定的程序。`--mode offline` 不启动也不附加任何进程。
- **模式说明**：
  - `--mode offline`：仅执行 XP3 HXV4 / Siglus 等纯静态离线恢复，不启动游戏。
  - `--mode auto`（GUI 默认）：先做离线方案识别；启动新进程时优先使用启动前系统 DLL 代理加载内置开源探针 `GalForge.Probe.dll`（x64/x86，32 位跨位宽注入使用 `GalForge.Inject32.exe`），代理不可用则回退运行期注入，再回退只读内存扫描。
  - `--mode proxy` / `--mode inject` / `--mode memory`：分别强制要求代理、注入或纯只读内存扫描（禁用 instrumentation）。
  - `--probe-dll <path>`：高级选项，加载兼容的 x64 自定义探针；`--args <command-line>` 可传递启动参数。
- **启动前代理 DLL**：解析目标 PE 静态导入表，从 `glu32`、`winmm`、`version`、`msacm32`、`avifil32`、`d3d8`、`d3d9`、`dinput8`、`dsound`、`ddraw` 中选取游戏目录中不存在的系统 DLL，将原调用转发至同目录临时真实副本 `*.galforge-real.*.dll` 并在退出后清理，不覆盖已有 DLL。
- **强校验机制（置信度 ≥ 90%）**：内置 Siglus PCK（双层 XOR + LZSS + 132 字节场景头）、CatSystem2 INT（KIF 表项校验）、RPG Maker MV/MZ（解密头校验）、Kirikiri XP3（HXV4 Special index + Adler-32 双重校验 / Cxdec Adler-32 校验）、Lucifen LPK 与 Entis NOA（CRC-32 / Entis 文件头校验）强校验器；未通过强校验的候选不会自动保存到 `schemes.user.json`。
- **HXV4 真实文件名恢复**：使用同一套 SipHash/BLAKE2s 哈希验证来自游戏子目录、兄弟 XP3、EXE/DLL、TJS2 字符串池、PSB/PBD 字节码与社区通用 `HxNames*.lst`（可置于游戏目录或 `%LOCALAPPDATA%\GalForge`）的候选名，仅精确命中 Special index 才采用。
- **脱敏与边界**：GUI 与 CLI 默认脱敏候选值；CLI `--json` 默认省略原始值，仅在显式传入 `--show-secret` 时输出；候选密钥不写入诊断日志。内置探针源码位于 `native/GalForge.Probe/probe.c`，不包含反调试绕过、内核驱动或联网行为。
