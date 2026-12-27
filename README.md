# GalForge

开源（MIT）通用 Galgame 资源解包、浏览与立绘合成工具（.NET 10 + Avalonia 12 + SkiaSharp 3）。  
Open-source (MIT) universal visual novel archive explorer, resource extractor, and sprite compositor built with .NET 10, Avalonia 12, and SkiaSharp 3.

> **平台定位 / Target Platform**: Windows 11 x64（主目标）；Windows 10 22H2 x64（兼容目标，需实机测试）。核心库与 CLI 基于 `net10.0`，桌面端基于 `net10.0-windows`。

## 运行与构建

**使用发布包**　解压后双击 **GalForge.exe**。移动程序时请保留整个 `publish-win-x64` 文件夹及其内部结构。无需复制源码、构建工具和测试目录。

**从源码构建**　在 Windows x64 上安装 [global.json](global.json) 指定的 .NET 10 SDK 或兼容版本，在仓库根目录运行以下命令。首次构建需要访问 NuGet。

```powershell
dotnet publish src/GalForge.App/GalForge.App.csproj -c Release -r win-x64 --self-contained true -o artifacts/publish-win-x64
.\artifacts\publish-win-x64\GalForge.exe
```

源码仓库不包含本地生成的原生 DLL 和 EXE。依赖这些可选组件的操作在纯源码构建中可能不可用。浏览、预览、导出普通资源和立绘合成可独立使用。

| 发布目录中的项目 | 用途 |
| --- | --- |
| `GalForge.exe` | 桌面启动程序 |
| `runtime/` | 主程序、运行库和依赖文件 |
| `data/` | 随程序分发的默认数据和许可说明 |
| `symbols/` | 调试符号，供故障排查使用 |

点击窗口右上角的 **用户数据** 可打开 `%LOCALAPPDATA%\GalForge`。这里的 `settings.json` 保存偏好设置，`recent.json` 保存最近打开记录，`schemes.user.json` 保存个人方案与密钥。更新程序时保留此目录。分享发布包时请勿附带个人数据。

**导出前请选好目标目录。** 桌面端遇到已有文件时会询问一次，确认只对本批次生效。取消会停止后续导出，已写出的文件仍会保留。命令行 `extract` 默认保留同名文件并报告冲突，明确需要替换时才加 `--overwrite`。输入目录和输出目录应不同。如果输出目录位于输入目录下，再次导出时会跳过该子目录。

## 已实现格式与能力矩阵 / Implemented Capabilities

当前注册 98 个归档和资源组读取器、36 个图像解码器、10 个音频解码器、6 个立绘元数据读取器、2 个骨骼动画渲染器（Live2D / Spine）和 1 个文本解码器。一个引擎可以对应多个读取器，识别到封包后仍需检查具体版本和条目编码。

### 经典日系引擎（`GalForge.Engines.Classic`，详见 [FORMATS.md](src/GalForge.Engines.Classic/FORMATS.md)）
| 引擎 | 归档格式 | 图像解码 | 立绘元数据 | 参数 / 备注 |
| :--- | :--- | :--- | :--- | :--- |
| Kirikiri 2 / Z | `.xp3`（v1 / v2、zlib/zstd/raw、多段、`hnfn`） | `.tlg`（TLG0 标签 / TLG5 / TLG6，自动识别单字节 XOR） | `.txt` / `.sinfo` / `.json` / `.pbd` | 自动识别常见无密钥变换，内置 119 个 GARbro-Mod Cxdec 方案（按受保护条目 Adler-32 自动验证匹配），支持 Akabei/Mado 种子（含 31 字节 XOR 过滤器）、Stripe/XOR、旧版 control block、完整 Cxdec JSON、`{"profile":"cxdec","known":"..."}` 引用、仅凭 `adlr` 判定加密、伴随 `xp3filter.tjs` 解析、伴随 `.tpm` 插件（AXL / Hearts / 幼驯染FD 等，支持向父目录 `plugin` 查找）、EXE 内嵌 CXdec DLL 参数恢复、大文件流式检测、HXV4 静态恢复与真实文件名恢复；9-nine 全 5 作（含雪色/新章/新章 patch）已实测无需密钥打开 |
| SiglusEngine / RealLive | `.pck` / `.ovk` | `.g00`（Type 0/1/2 多切图） | `G00` 切图坐标 | 支持 Scene.pck 双层 XOR（内置 256 字节表 + 16 字节 exe key）与 LZSS 解压；离线可从 `SiglusEngine*.exe` 代码模式、`暗号.dat`/`key.txt` 或 `Gameexe.dat` + `Scene.pck` 资源约束求解恢复 `siglus_key` |
| Artemis | `.pfs`（v2 / v6 / v8 SHA-1） | - | `.ipt` / `.ast` | 标准 v8 索引 SHA-1 掩码 |
| BGI / Ethornell | `.arc`（PackFile / BURIKO ARC20） | 原始 / 无损 CompressedBG v1 / DCT CompressedBG v2 | - | 保留内部载荷压缩；归档打开时透明解压 `DSC FORMAT 1.00`；v1 字节码与 `._bp` BP 系统脚本反汇编预览/TXT 导出、`BitmapNameDB`/`ScenarioDB` 可读表格、BP2 `._bsi` 字符串表导出 UTF-8 JSON；`bw  ` 音频容器（Ogg Vorbis）支持预览与 OGG 导出；其他私有数据有界提取可读字符串 |
| AdvHD / WillPlus | `.arc`（WillPlus 分组 / UTF-16LE） | `.wip`（+`.msk` 伴随融合）/ `.pna` | `PNA` 多层偏移 | 非交错 RGB8/RGBA8 PNG |
| CatSystem2 | `.int`（`KIF\0` 明文 / Blowfish） | `.hg3`（zlib / RLE、JPEG、WebP、PNG、独立透明度） | `HG-3` 多层偏移 | 无显式密钥时自动从同目录/上级目录 EXE 的 `V_CODE2`/`V_CODE`/`KEY_CODE`（`windmill`）恢复口令，并回退公开口令表；仍支持显式 `v_code2` 覆盖 |
| Lucifen | `.lpk`（LPK1） | `.elg` | - | 默认 scheme、`SCRIPT.LPK` 内 `gameinit.sob` / `white04*.sob`（配合 EXE `{GUID}` 掩码）自动恢复密钥、22 个标题公开密钥库；88/88 个 LPK 样本实测可打开 |
| M2 PSB / E-mote | - | `.pimg`（内嵌 TLG 图层合成，base/diff 变体） | `.pimg` / `.psb` / `.mdf`（clean-room MIT） | 无 FreeMote 代码；首图默认预览完整 base，分组可见性/透明度生效，单文件最多输出 8 个 base/差分变体 |

### 其他已接入的资源包

打开游戏目录或单个封包即可使用。下表列出能读取的容器版本。导出原文件时会保留引擎内部的图像、音频和脚本格式。需要 PNG 时可开启图像解码，具体支持范围见下表。

桌面端默认先列出当前目录，再在后台抽样识别引擎。常见媒体优先按扩展名分类，封包里的未知媒体只抽查少量小条目，选中预览或转换时再读取实际内容。扩展名缺失、伪装或资源藏在深层目录时，快速模式的类型筛选和引擎列表可能不完整。点击顶部 **完整识别** 可从根路径重新打开并深入扫描，成功后回到根列表。命令行默认保留完整识别。

打开和切换目录时可在底部查看耗时与读取阶段。点击 **取消** 或按 **Esc** 可停止等待，保留上一次成功打开的列表。已交给 Windows 的磁盘请求可能稍后才返回。外置盘断开时，请先确认连接稳定，再重新打开。

| 引擎或文件标识 | 可读取的格式 | 限制与附加能力 |
| --- | --- | --- |
| Majiro | ARC V1、V2、V3 | CP932 文件名，支持 V1 末尾偏移记录；配套 `.rct`/`.rc8`（`TC00`/`TC01`/`8_00`）图像解码 |
| HuneX | HFA，HUNEXGGEFA10 | 导出原始资源 |
| PAC VER-1.00 | PAC，48 / 52 字节记录 | 支持 SPM 原始导出，UnityFS 直接读取及 QuickLZ 3 级解压。可展开 .bundle 继续浏览 |
| SoftPal | PAC，带 EOF 尾标的 40 字节目录 | 配套 `.pgd` 图像解码 |
| MAGES / 5pb. | MPK v2 | 原始条目和 zlib 解压 |
| KID | LNK，常见后缀 DAT | 原始条目，压缩条目标记为不可用 |
| RealLive | NWK | 导出 `.nwa` 音频；内置 `audio.reallive.nwa` 可解码为 WAV |
| AOS | AOS，273 字节文件头 | 原始条目 |
| Yuka | YKC001，YKC 或 DAT | 支持分散存放的文件名及追加数据 |
| GAMEDAT | PAC2，DAT 或 PAK | 32 字节文件名表 |
| Circus | CRM / CRXB v1 | 支持 CRXG v2/v3 真彩色、CRXD 差分、CRM 内的 CRXJ 引用和 PNG 导出 |
| NScripter / ONScripter | NSA、SAR | NSA 支持原始与 LZSS，SPB 和 NBZ 压缩条目暂不可用 |
| AliceSoft | ALD / AFA v1–v2 | ALD 按分卷独立打开；AFA 支持 `AFF` 异或头解码 |
| fPK | PK，cLST / cNAM / cDAT | 支持明文目录 |
| Eushully AGE | ALF、AAI、SYS4INI.BIN、AGF；配套 `.XWM` | 打开索引后可预览并导出 AGF 图片。支持 4/8 位调色板、24/32 位真彩色、LZSS 和 ACIF 透明度平面；`.XWM`（Microsoft xWMA）音频可预览并解码导出 WAV（WMA2，Windows Media Format SDK） |
| Propeller | `MPK`、`MGR` 多帧图片 | `MPK` 支持索引后追加条目；`MGR` 支持 1–256 帧、Propeller LZSS 解压及每帧 BMP→PNG（`name#0000` 多帧输出） |
| rUGP (âge) | `.rio`、`.rio.ici`（含 `.rio.002`/`.003` 分卷）、`CS5i`、`CRip`/`CRip007`、旧式 AGES（Cr6Ti/CRip008）、`RHA` | 支持明文 RIO（`0x596E32CD`）与加密 `.rio.ici` 多分卷目录读取（`CObjectArcMan`、`CrelicUnitedGameProject`、`CBoxOcean` 展开），内置 `CS5i`/`CRip`/`CRip007` 图像解码与 `RHA`→MP3 音频转换；ICI 无媒体对象时自动扫描 RIO 数据流中的旧式 AGES 图片记录并解码为 PNG；已实测《Muv-Luv》（840 条：473 对象 + 367 张 CG）与《Muv-Luv Alternative》（343 条） |
| Entis GLS | NOA、ERI / EMI | 支持嵌套目录、原始条目、ERISA-N 压缩，以及条目级 `SimpleCrypt32 (0x20000000)`、`BSHF (0x40000000)`、`ERISA-Crypt (0xA0000010)`、`BSHF+ERISA (0xC0000010)` 加密；打开含加密条目的 NOA 时自动从同目录/上级目录伴生 EXE 的 `IDR_COTOMI` 资源（ERISA-N 压缩 XML）和伴生 `*data.noa` 末尾 1 MiB 处 256 字节块的双层 MD5 派生候选口令，并可用 `--key entis_noa_password=...` 手动覆盖。`.mio` 压缩音频支持 `LOT_ERI` / `Lossless_ERI`、ERISA 位流与 ERINA Huffman 解码，可播放并转 WAV；ERI 同时支持无损（Gamma、ERINA 自适应 Huffman、算术编码、真彩色 `#reference-file` 参考图合成）与有损 8×8 DCT / LOT（YUV 4:4:4 与 4:1:1、8/24/32 位、ERINA Order-0/1 与 ERISA 算术流） |
| Unreal Engine | PAK、IoStore | PAK 支持 v1–v8、非冻结 v9、v10/v11 `FullDirectoryIndex` 及仅含 `PathHashIndex`（含可选裁剪目录尾）；IoStore 支持本地未加密 v1–v8 `.utoc`/`.ucas`（含未加密 `Signed` 容器，标注 `unreal.signatureVerified=false`）。压缩支持原始、zlib、gzip、LZ4、Zstd 及 MIT 纯托管 Oodle Kraken（其余 Oodle 子算法需本机通过绝对路径环境变量 `GALFORGE_OODLE_DLL` 显式指定） |
| Live2D Cubism | `.model3.json`、`.model.json`、`.moc3`、`.moc`、`.motion3.json`、`.exp3.json` | 双击打开资源组可按清单导出贴图/动作/表情；内置纯 C# + SkiaSharp（MIT，无闭源 Cubism Core DLL）Cubism 3/4/5 骨骼变形与动画渲染器，支持桌面端实时预览/播放/时间轴拖动与 CLI `render-anim` 导出 PNG 帧序列 |
| Spine | `.atlas`、`.atlas.txt`、`.json`、`.skel` | 静态图集可按区域还原旋转/裁切导出 PNG；内置纯 C# + SkiaSharp（MIT）Spine 3.x/4.x `.json` 与 4.x 二进制 `.skel` 骨骼动画渲染器（骨骼层级、皮肤、裁切图集、加权网格、裁剪槽与时间轴），普通解包默认保留原始 `.json`/`.skel` 文件 |
| Minori / Fuyin | `.paz`（含 `.pazA`..`.pazZ` 分卷）、`FUYINPAK` | 支持明文与加密 PAZ（Blowfish/RC4/XOR、视频表、8–16 字节 NUL 填充 zlib、本地化前缀如 `cnscr`/`cnsys` 后缀回退）及 `paz_scheme` 覆盖 |
| QLIE | `.pack`（FilePack v1.0 / 2.0 / 3.0 / 3.1） | 支持 `1PC\xFF` 压缩、伴生 `key.fkey` 与 PE `TFORM1`/`IconKeyImage` 提取、`qlie_key` / `qlie_key_file` / `hash_ver` 覆盖 |
| Malie | `.dat` / `.lib`（LIBP） | 支持明文 LIBP、Camellia 与 CFI 解密、1024/4096 对齐自动探测及 `malie_key` / `malie_align` 覆盖 |
| Mirai / NonColor | `.dat` / `.acv`（ACV1） | 支持内置方案及 `acv_key` / `acv_filelist` 覆盖；未打包哈希条目先查程序内置的 GARbro-Mod `NCFileMap.idx/.dat`，同目录伴随文件或手动 `acv_filelist` / `noncolor_filelist` 可覆盖 |
| NeXAS | `.pac`（`PAC\0`/`\x7f`/u/v/w/`=`/legacy） | Huffman 目录、Raw/LZSS/Huffman/zlib/Zstd（`ZstdSharp.Port 0.9.1`）；LZSS 兼容条目尾部 0–15 字节对齐填充（V.G. NEO / 认真和我谈恋爱 等实测） |
| ShiinaRio | `.war` / `.warc`（WARC 1.4–1.7）；配套 `.s25` 多帧图像与 `.ogv` 音频 | RangeCoder/zlib 目录、`YPK`/`YLZ`/`YH1`、ExtraCrypt 及 `warc_scheme` / `warc_key` 覆盖；`S25\0` 多帧图像（行 RLE 与增量帧）可预览/导出 PNG，`OGV\0` 包裹的 Ogg Vorbis 可播放/导出 OGG |
| CMVS | `.cpz`（CPZ6 / CPZ7） | 伴生 `start.ps3` `arc_key` 解析、`PS2A` 解压及 `cpz_scheme` / `cpz_archive_key` 覆盖 |
| CaramelBox | `.bin`（`arc3` / `ARC4`） | `arc3` 长文件名与 LZE；`ARC4` `tS`/`tZ` LCG 解密解压与分段拼接 |
| YU-RIS | `.ypf`（`YPF\0`） | 多版本索引解密与 zlib 解压（拒绝假 MPEG `.ypf`）；混合 UTF-8/CP932/GBK 文件名按可读性择优 |
| Silky's / Escu:de | `.arc` / `.chs` / `.bin`（`ESC-ARC2`） | Silky's LZSS；Escu:de v1/v2 与 `acp\0` LZW |
| FVP / Retouch / EVB | `.bin` + `hzc1`/`NVSG`；`.grp`（`AiFS`）+ `.gyu`；`EVB\0` | FVP 无扩展名图像解码；Retouch 多卷与 GYU（支持 `gyu_key`）；EVB 按魔数匹配 `.pck`/`.chs`/`.yks`/`.cpk`/`.xp3` |
| 其他经典 Wave 2 | KaGuYa `WFL1`/`LINK4`、SAS5 `iar`/`war`/`GAR`、Liar `XFL`、NekoPack、Propeller `MPK`、Palette `PACK2`、Terios `ARCX`、GsWin `DataPack5`、DenSDK `DAF2`（含 `0x18..0x30` 紧凑项）、Cadath `KAR`、D.O. `SM2MPX10`（`SECRETFILTER100a` 脚本自动从伴随 EXE 恢复密钥表解密）、`GANM0100` 动画帧归档与 GGP/GGA0/256G/DRG 图像、按魔数识别的标准图片、G2 `GCEX`、BasiL `MIF`、Flying Shine `PackOnly`、YOX、LunaSoft `ぱく`、M no Violet `dat`、FC01 `MRG`、AZSys `ARC\x1a`、DxLib `DXA8`（`dx_key`）、BlackRainbow `PAK`、DeepBlue `AC` | 均已接入 `ClassicEngineRegistration`；标准图片嗅探可预览/转换改名成 `.bin` 等扩展名的 BMP/PNG/JPEG/GIF/WebP |
| 优先缺口扩充（2026-12-25） | Nitroplus `NPA`/`NPK`（26 NPA + 3 NPK 方案）、Eushully `ALF`/`AAI`/`SYS4INI.BIN`（`S3`/`S4`/`S5`）、CRIWARE `CPK`（`@UTF` + `CRILAYLA`）、Xuse `XARC`/`GAF4`、9planets `DAT`（4 款 `Adv.exe` 游戏）、Malie 旧版 `LIB\0`、AliceSoft System 3 旧版 `DAT`、NonColor `DAT`（共享 `NCFileMap` 查找）、LittlePrincess `ARC`、Marron `Lump.cpn`/`.dat`、EAGLS `PAK`/`IDX`、GLib2 `.g2`（严格识别，标 `ProtectedResource`）；NScripter 增 `SPB`/`NBZ`，Entis `NOA` 增有界栈嵌套目录遍历 | 图像解码器增至 **16** 个（新增 `.g01`、`PB3B`、`PGX`、`QNT` 及 Majiro `TS00`/`TS01` 与 32 条 `RCT KnownKeys`）；XP3 升级 `XCS2`（**126** Cxdec + **82** 非 Cx 方案，覆盖 `Senren`/`Cabbage`/`Nana`/`Riddle`/`Café Stella`/`YuzuCrypt`/`AppliqueCrypt`/`nocrypt` 等）；Modern 新增 RPG Maker `RGSSAD`/`RGSS2A`/`RGSS3A` |
| 扩充经典格式 | Interheart `FPK`（`ZLC2`）、KISS `CM3D2` `.arc`（64 位安全，已验证 >2 GB）、Giga `GX4`（无执行原语 NRBF 读取） | 全部经过实样验证 |
| 2026-12-28 缺口补齐 | Yuzusoft 汉化补丁 `XPCK` 封包（`XPCK` 头 + Zstd 索引 + 多段条目，扩展名 `.pck`）；Entis 加密 NOA 四种加密路径与自动密钥恢复；Giga `DATA VER-` 核实 | `lllj_zh.pck` 实测 508 条（242 张 `previewImage`）并可解包；Giga `Launcher.dat` 开头为 `DATA VER-`，核实为启动器配置而非资源封包，真正的归档是已支持的 NeXAS `.pac`（`アイキス2`：`Visual.pac` 1,461/1,461 张图片、`Voice.pac` 15,718 条、`Bgm.pac` 39 条 OGG 均可预览） |
| 图像预览扩充（2026-12-26） | Liar-soft `.wcg`（双通道调色板位流 + alpha 反转）、Malie `.mgf`（`MalieGF\0` 包裹的 PNG）、Adobe `.psd`（合并合成图，原始 / PackBits RLE）、Truevision `.tga`（真彩 / 灰度 / 调色板，未压缩与 RLE）、DirectDraw `.dds`（DXT1/DXT3/DXT5 与未压缩掩码格式）；AdvHD `.pna` 内嵌 PNG 升级为支持 16 位、灰度 1/2/4 位、调色板 + tRNS；M2/E-mote `.pimg`/`.psb` 支持标志位但明文元数据、以及 GARbro-Mod 内置 13 个 PSB 密钥的加密头/树解密 | 针对真实游戏样本补充的 5 类图像格式；全部已在真实样本上解码并导出 PNG 验证（Dear My Friend PICTURE/SCREEN.lib 共 2264 个 `.mgf`，春音Alice / ましろ色シンフォニー / 糖调 的 5 个原 `Protected PSB` PIMG 全部恢复预览） |
| ZIP 容器 | ZIP、NW、LOVE、APK、JAR、OBB、部分 PAK / DAT / BIN，以及签名实际为 ZIP 的误扩展名文件 | 支持 ZIP32 / ZIP64、存储与 Deflate，读取时验证 CRC-32。标准分卷打开最后的 `.zip` 或首卷 `.z01`，按字节切分的 ZIP 打开 `.zip.001`，请将所有卷保存在同一目录。非 UTF-8 文件名按 CP932 / CP936 选择；加密或不受支持的压缩条目保留为不可提取。超出内存缓存上限时使用受限临时文件 |

**BGI / Ethornell 脚本与文本表（2026-12-25）**：对 `.arc` 中无扩展名的 `DSC FORMAT 1.00` 数据自动做 Huffman + LZ 解码，再按内容识别并转换为可读文本：

- v1 字节码（`BurikoCompiledScriptVer1.00` 头或无头 `load_base` 流）：反汇编为 `load_base()`、`push_string("...")`、`f_PrintMessage()` 等指令，包含跳转标签；按 Bgi_asdis 的上下文规则处理 `0x016` 可选操作数，字符串表不要求 4 字节对齐。
- `._bp` BP 系统脚本（16 字节头 + 单字节操作码 + SLEB128 立即数 + 相对字符串引用）：反汇编为 `load_base()`、`push_word()`、`push_string()`、`sys1(...)` 等 BP 指令，含跳转标签。
- `BitmapNameDB`（32 字节记录：u32 值 + 28 字节名称）与 `ScenarioDB`（64 字节名称记录）：输出带索引的 UTF-8 文本表。
- BP2 `._bsi` 字符串表：解析为按原顺序排列的 UTF-8 JSON（块名 → key → value），便于对照与翻译。
- `bw  ` 音频容器（64 字节头 + Ogg Vorbis，data030/data040/data050 等 BGM、SE、语音）：自动标记为音频，支持内置播放与解包转 `.ogg`。
- 其他无法完整解析的脚本/表：有界提取 NUL 分隔的 CP932/GBK/UTF-8 可读字符串，避免只能看到十六进制。
- 解包时在**原文件名后追加**目标扩展名（如 `Scenario0000.txt`、`script._bp.txt`、`sc._bsi.json`），避免同名不同后缀互相覆盖；GUI 勾选“自动转换”或 CLI `--decode-scripts` 启用。

**视频条目分类与外部播放（2026-12-28，P0）**：VFS 会对封包条目和宿主文件做扩展名 + 容器魔数识别，将 MP4 / QuickTime / 3GP、MKV / WebM、AVI、WMV / ASF、MPEG-PS / MPEG、MPEG-TS / M2TS、FLV、AMV、RealMedia、DivX、Bink / Bink 2、CRI USM 标为“视频”，并在列表筛选、目录摘要和独立预览卡片中显示。`.ts` 仅在检测到连续 MPEG-TS 同步包时判定为视频；M2TS 按 192 字节包间距识别；`.ogv` 解析 Ogg 页和段表，仅在 BOS 页首个识别包为 `0x80 "theora"` 时判定为视频，ShiinaRio `OGV\0` 与 Ogg Vorbis 仍按音频处理。`ftyp` 会校验盒子长度并排除 M4A/AVIF/HEIF 等非视频品牌，`.m4a`、`.wma` 等音频扩展名也不会被判成视频，避免把共享容器误判。默认快速浏览因 4 MiB 预算跳过的音视频条目，选中后会补做有界探测并同步更新列表类型、视频筛选与目录摘要。双击视频或点击“用外部播放器打开”时，GalForge 会在后台打开来源并将条目流式写入 `%TEMP%\GalForge\video-preview` 的专用临时副本（`gfvid-` + GUID、白名单视频扩展名，其余回退 `.bin`，不会沿用 `.exe` 等任意后缀），再交给系统默认关联播放器打开；原文件不修改、不转码。切换选择、关闭窗口或打开失败会取消并清理本次临时副本，超过 1 天的自有副本在后续准备时清理；临时目录会拒绝重解析点，清理只删除严格命名且属于 GalForge 的文件。此阶段不做内嵌播放、缩略图、转码或音频轨修复；能否播放取决于系统已安装的外部播放器与对应解码器，原样解包行为保持不变。

**视频格式扩充（2026-12-28）**：新增 Entis MEI（`Entis\x1a` + `Moving Entis Image` + `Header  ` 签名）、PSP PSMF、GameCube THP、Smacker、FLI/FLC、YUV4MPEG2、IVF、NSV 的魔数识别；新增 F4V、MPEG-1/2 基本流（`.m1v`/`.m2p`）、CRI Sofdec（`.sfd`）、PlayStation PSS（`.pss`）、PSP PMF/PSMF、THP、Motion JPEG（`.mjp`/`.mjpg`/`.mjpeg`）、Smacker、FLI/FLC、Y4M、IVF、NSV 的扩展名兜底。`.ogm` 仅在 Ogg BOS 页带 Theora 识别头时判定为视频（普通 Ogg Vorbis 不误判），`.mei` 仅按 Entis 签名判定，不把 MusicXML MEI 文本误判为视频。MPEG-PS 变体（SFD/PSS/PSMF）外部播放临时副本统一使用 `.mpg` 后缀。`opening.mei` 现归类为 `video.entis.mei`，预览卡片明确标注“Entis MEI 视频 · 当前仅支持识别与原样解包”，不再落入图像/十六进制预览；由于 MEI 的 `DiffeFrm` 运动补偿/滤波帧尚未实现、系统通用播放器也无法直接解码，此类条目的外部播放按钮会禁用，原样解包保留。散装视频样本中 17 个 `.mei` 全部为 Entis MEI 并可正确识别。

**Entis GLS `.mio` 音频（2026-12-28）**：`Music Interleaved and Orthogonal` 是 Entis 的压缩音频容器，不是 PCM 或视频。GalForge 解析 `SoundInf` / `Stream` / `SoundStm` 分块后，按 ERISA 位流与 ERINA 自适应 Huffman 解码 16 位 PCM，支持 `LOT_ERI` 重叠加窗 DCT/LOT 与无损 8/16 位流，输出标准 WAV，供内置播放与“自动转标准格式”导出。已实测 `PRIMAL×HEARTS` 36 首 BGM（57 分钟）、`PRIMAL HEARTS2` 37 首、`Haruka` 148 个音效、`Journey/なないろ航路` 30 首以及三款作品的语音样本全部解码成功；语音包抽查均为 `LOT_ERI`（单/双声道、子带 9/10）。`LOT_ERI_MSS`（0x105）与 `Nemesis` 变体当前尚未实现，会返回明确的“不支持变体”错误，不会输出伪音频。

### 现代跨平台引擎（`GalForge.Engines.Modern`）
| 引擎 | 支持范围 | 备注 |
| :--- | :--- | :--- |
| Unity | `.bundle` / `.unity3d` / `.assets`（`AssetsTools.NET` 3.0.6 MIT） | `Texture2D` / `Sprite` 裁剪转 PNG、`TextAsset`、偏移头诊断；Unity 3.x/4.x（v9–v15）旧版 Serialized Assets 可按 class id 枚举并无损原始抽取；超过内存上限的大型 `.assets` 使用受限临时文件流式打开（如 693 MB 的 `resources.assets`） |
| Electron / TyranoScript | `.asar` | 零拷贝切片浏览与解包 |
| RPG Maker MV / MZ / XP / VX / VX Ace | `.rpgmvp`/`.png_`、`.rpgmvo`/`.ogg_`、`.rpgmvm`/`.m4a_`；`.rgssad`/`.rgss2a`/`.rgss3a`（v1/v3） | MV/MZ 自动读取伴随 `System.json` 或显式 `encryptionKey`；RGSSAD 支持位置无关惰性 XOR 解密 |
| Ren'Py | `.rpa`（v2.0 / v3.0） | clean-room 受限 VM `SafePickleReader`，拒绝全部可执行/全局操作码 |
| Godot | `.pck`（v1 / v2 / v3 `GDPC`） | 加密目录/条目显式标记为 `ProtectedResource` |

### 无头立绘合成核心（`GalForge.Studio`）
- **SkiaSharp 合成器**：直通 Alpha RGBA8888 精确混合、有符号偏移与画布裁剪、`SourceRect`、7 种混合模式、透明边裁剪、PNG / WebP 编码。
- **智能文件名聚类**：中英文前缀/身体/服装/表情/脸红/配饰自动分组（支持互斥组）。
- **项目 JSON 序列化**：严格版本化 Schema 校验与原子保存。
- **批量差分导出**：预先计算组合数、Windows 大小写冲突检测、有界并发与取消保护。
- **分层 PSD v1 写入器**：clean-room MIT，8-bit RGB 四通道、负坐标图层、Unicode 图层名（`luni`）、显隐/不透明度/混合模式、Raw 与 PackBits RLE 压缩。
- **自动边缘对齐器**：粗到细 Alpha 感知梯度匹配；平淡/透明/重复纹理显式标记为歧义，绝不静默误对齐。

### 运行时密钥提取（Windows，`GalForge.Application.RuntimeKeyExtractor`）
- GUI 通过文件选择器明确选择游戏主程序；CLI 必须显式传入 `--exe <path>`，不会自动猜测或启动目录中的其他程序。存在相同路径的运行中进程时只读附加，否则启动用户指定的程序。`--mode offline` 不会启动或附加任何进程。
- `auto` 模式先做离线方案识别，启动新进程时优先用启动前系统 DLL 代理加载随程序附带、开源的 `GalForge.Probe.dll`，代理不可用再向用户选择的目标进程注入。探针通过 `CreateFileW` / `CreateFileA` / `ReadFile` / `CloseHandle` 的 IAT Hook 识别目标归档读取，在读取返回时机采集调用线程栈，随后由托管端把这些瞬时上下文与当前内存、可执行文件、DLL/TPM 和配置数值一起校验。探针使用独立会话配置，事件仅写入本机临时目录，生命周期结束后恢复 IAT。现同时提供 x64 与 x86 两个内置探针：目标是 32 位进程时既可用启动前代理，也可通过随程序附带的 32 位注入辅助程序（`GalForge.Inject32.exe`）完成跨位宽注入，已实测可用于 32 位 Entis GLS 等游戏。
- **启动前代理 DLL（`--mode proxy` / `auto` 优先）**：解析游戏 PE 静态导入表，从内置的 `glu32`、`winmm`、`version`、`msacm32`、`avifil32`、`d3d8`、`d3d9`、`dinput8`、`dsound`、`ddraw` 代理中选取游戏目录中不存在的系统 DLL；代理导出原 DLL 的全部名称/序号，通过同目录的 `*.galforge-real.*.dll` 真实副本转发调用，并在 `DllMain` 中加载原生探针，因此能抢在进程入口点与早期索引读取前挂钩。若用户选择的是 `EntisGLS_DVD_PATCH.exe` 这类本身不导入目标 DLL 的启动器，会从 `--args` 参数或同目录游戏 EXE 中找到实际游戏再安装代理。代理在环境变量缺失时自动回退加载同目录真实副本，避免异常残留导致游戏下次无法启动；退出后清理，CLI 提前退出时下次运行会清掉残留，GUI 常驻时则等待游戏退出后清理。已实测覆盖 32 位原版/汉化 Entis 游戏，以及 `waitfor.exe` 的 `version.dll` 代理。
- `--mode auto` 启动新进程时优先使用代理，代理不可用则回退运行期注入，再回退纯内存扫描；`--mode proxy` 要求代理成功；`--mode memory` 完全禁用 instrumentation；`--mode inject` 要求远程注入成功；`--mode offline` 只做 XP3 / Siglus 静态恢复、不启动游戏；`--probe-dll <path>` 可加载兼容的 x64 自定义探针。`--args <command-line>` 可把启动参数传给游戏或补丁启动器。`runtime-key` 已内置 `archive.entis.noa` 的 `entis_noa_password` 强校验器（按 CRC-32 / Entis 文件头验证，避免误报）。GUI 默认使用 `auto`。
- 运行时会额外扫描主模块、私有堆、其他映像、映射区、可执行文件以及 `.tpm` / `.dll` / 脚本与配置等静态数据，并收集 32 位二进制、ASCII/UTF-16 数值种子与密钥上下文窗口。随后使用 `VirtualQueryEx` + `ReadProcessMemory` 扫描进程内存。
- 原生探针提供 x64 与 x86 版本、采用 IAT 级 Hook，不是对所有引擎版本的通用内部函数 Hook，也不会绕过反调试或进程保护。它能覆盖常见的直接导入式文件读取，但对运行时 `GetProcAddress` 解析、Overlapped I/O、纯内存布局或引擎自行实现的过滤链可能无效。代理模式会在用户选择的游戏/启动器目录临时放置代理与真实副本（不覆盖已有 DLL，退出后清理）；需要与游戏相同权限，不联网。
- [KrkrExtract](https://github.com/xmoezzz/KrkrExtract) 的强项是 Kirikiri 内部导出接口与版本专用结构 Hook；[GARbro](https://github.com/morkt/GARbro) / [GARbro-Mod](https://github.com/nanami5270/GARbro-Mod) 的强项是静态格式与算法方案库。GalForge 当前组合的是“离线方案识别 + 文件读取时机探针 + 只读内存扫描 + Adler-32 强校验”，仍不等于所有游戏的通用解密器。
- 当前有内置强校验器的格式：Siglus PCK、CatSystem2 INT、RPG Maker MV/MZ 媒体、XP3 与 Lucifen LPK；其他格式即使扫描出字符串，也不能据此认定为密钥。
- 对识别为 HXV4 索引保护的 XP3，工具会先从用户指定的游戏 EXE 做纯静态恢复：解析 PE 资源 `TEXT/127`、`STARTUP.TJS`、`BOOTSTRAP` 与 8192 字节 bres salt，解出 TJS2 字符串池和 BOOTSTRAP 配置项，以 Argon2i/BLAKE2s/ChaCha 派生密钥，再通过 Special index 的 XChaCha20-Poly1305 + zlib 校验与受保护条目 Adler-32 双重验证。恢复成功后直接返回 `xp3_cxdec_scheme`，不启动游戏；`runtime-key --save` 与 GUI 自动提取路径会保存该强校验方案。`runtime-key` 在未指定 `--archive` 时会自动在游戏目录中选择受保护的 XP3 进行离线验证。当前静态恢复覆盖 HXV4 索引保护（已实测 `LimeLight Lemonade Jam`、`TenShiSouZou`、`ambitious_mission` 等）；柚子社 Riddle/Cabbage/Senren 等更早的 CXDEC 内容过滤器仍需要运行期注入、内存扫描或用户已有的完整方案。
- **Siglus 离线密钥恢复**：优先从 `SiglusEngine*.exe` 的 PE32 代码模式提取 16 字节 exe key；其次从 `暗号.dat`（首行 CP932 文本与固定模板循环异或）或 `key.txt` 推导；最后使用 `Gameexe.dat` + `Scene.pck` 的 LZSS 头、组织大小约束与 132 字节场景头结构进行资源级约束求解，不依赖 EXE 打包方式，也不逐游戏硬编码。校验器同时接受“字符串表紧跟索引”和“字符串表后置”两种真实场景头布局；密钥验证通过后，Scene.pck 条目按“exe key → 内置 256 字节表 → LZSS”完整解压。8 个 Siglus 样本已全部离线验证通过（含 `爱因斯坦携爱敬上`），另保留旧版/汉化资源约束样本的兼容路径。
- HXV4 的 Special index 只保存文件名/路径哈希时，GalForge 会用同一套 SipHash/BLAKE2s 名称哈希逐个验证候选名：递归扫描游戏子目录、松散脚本、兄弟 XP3（优先 `data` 归档并扫描 `scn`、`patch` 等文本归档）、EXE/DLL 字符串、TJS2 字符串池、PSB 字符串表以及 TJS/ns0、TJS/4s0（PBD）字节码；支持 ASCII 与日文/Unicode 文件名 token、`TIME` 等占位符、常见扩展名、大小写、数字邻近/数字模式、PBD 图层编号（如 `at_a_0.pbd` → `at_a_0_1346.tlg`）和同名伴随扩展（如 `bgm01.ogg` → `bgm01.ogg.sli`），只有哈希精确命中 Special index 才采用。已经恢复名称的条目仍会继续作为其他条目的名称挖掘来源，修复了 `base.stage` 已命名后不再扫描、导致 `kakenuke/bgimage.xp3` 仍输出纯数字名的问题（实测 75/75 真名）。另支持读取社区通用的 `HxNames*.lst`（`64位哈希:文件名`，UTF-8/UTF-16），可放在游戏目录、`GameData`/`names`/`hxnames` 子目录或 `%LOCALAPPDATA%\GalForge`；多份名称表可合并使用。未命中条目按内容魔数补全 PNG/TLG/OGG/PSB/PBD/WMV/AMV 等扩展名，不再对超过 2 MiB 的图片直接显示 `.bin`。实测 `ambitious_mission`、`ambitious_after1` 的主要资源包均已恢复到 100% 真实名称；`limelight_lj` 配合公开名称表 [MLChinoo/lllj_hxnames](https://github.com/MLChinoo/lllj_hxnames)（可放置于 `%LOCALAPPDATA%\GalForge\HxNames-LLLJ.lst`）后，`bgimage` 229/229、`evimage` 108/108、`fgimage` 1256/1256、`data` 1921/1921、`scn` 138/138、`patch.xp3` 2021 条均恢复真实名称；即使不放名称表，`bgimage` 也能通过日文 token 挖掘恢复 229/229。
- 提高命中率：先在游戏中进入会读取目标加密资源的场景，再选择正在运行的游戏程序；启动器把工作交给子进程时，可增加等待时间或直接选择实际子进程。对只有内部 Hook 才能解决的游戏，仍应使用可信工具导出用户可访问的明文资源，再导入 GalForge。
- 强校验通过（置信度 ≥ 90%）的候选可按引擎结构验证：
  - **SiglusEngine `.pck`**：支持 32 位十六进制字符串与 4 字节对齐的 16 字节原始密钥块，按实际双层 XOR 管线校验 LZSS 头、完整解压与 132 字节场景头结构。
  - **CatSystem2 `.int`**：`v_code2` 先做文件名快速预筛，再用 KIF 表项偏移/长度校验，避免误报。
  - **RPG Maker MV/MZ**：`encryptionKey` 用 `.rpgmvp`/`.rpgmvo` 解密后的 PNG/Ogg/M4A 文件头校验。
  - **Kirikiri `.xp3`**：离线自动识别 `yuzu`、`yuzu-riddle`、`haikuo`、`highrunning`、`festival`、`hybrid`、`pinpoint`、`exa`、`kiss`、`puca`、`rhapsody` 与内置的 119 个 Cxdec 方案（来自 GARbro-Mod，MIT，`{"profile":"cxdec","known":"..."}`）；开放与 `runtime-key --mode offline` 均对抽样受保护条目执行 Adler-32 校验，全部通过才采纳。另支持 `hxv4` 静态恢复（从 EXE 推导，通过 Special index 与 Adler-32 校验）、`stripe` / 单字节 XOR 穷举、`akabei` / `mado` 32 位种子扫描、旧版 `mask/offset/blocks` 与完整 `cxdec`（`prolog/odd/even/controlBlock`）JSON；已修复 Cxdec 指令长度超限重试时 RNG 状态被重置导致部分条目校验失败的根因（9-nine 九次九日九重色 / Episode 2 / 春色 / 雪色 / 新章 全部实测通过）。
- GUI 仅自动保存强校验候选到本机 `schemes.user.json`（按精确目录名作用域保存、重复保存幂等、不覆盖手工配置优先级），并可直接重试打开封包。缺少可校验封包或未通过校验时，可能返回少量“未验证”候选供人工判断，这类候选不会自动保存（CLI `--save` 同样只保存强校验候选）。
- GUI 与 CLI 默认脱敏候选值；CLI `--json` 默认省略原始值，仅在显式传入 `--show-secret` 时输出。候选密钥不写入诊断日志。

内置探针源码位于 `native/GalForge.Probe/probe.c`，仅接受用户显式指定的目标进程；不会向未选择进程注入、不会接受到远程主机下发的模块，也不会使用内核驱动或反调试绕过。自定义探针属于高级选项，加载前应自行确认其来源与兼容性。

## 解决方案结构 / Solution Layout

- `src/GalForge.Core` — 便携式抽象契约、`IBinarySource`、诊断码、资源限制与立绘数据模型
- `src/GalForge.Infrastructure` — `RandomAccess` 引用计数二进制源（含 >4 GiB 稀疏测试）、`SafePathValidator`、原子提取、JSON 方案目录、可选外部工具运行器
- `src/GalForge.Engines.Classic` / `src/GalForge.Engines.Modern` — 经典与现代引擎实现
- `src/GalForge.Studio` — 无头立绘合成、PSD、批量导出与自动对齐
- `src/GalForge.Application` — `FormatRegistry`、`VirtualFileSystem`、`EngineDetector`、`ExtractionOrchestrator` 与 DI 注册
- `src/GalForge.Cli` — 命令行工具（`schemes` / `detect` / `list` / `extract` / `runtime-key` / `compose`）
- `src/GalForge.App` — Avalonia 12 桌面端（5 页签：资源解包、立绘合成、密钥与方案、外部工具、诊断日志）
- `native/GalForge.Probe` — x64/x86 原生探针源码，构建脚本为 `scripts/build-native-probe.ps1`
- `native/Proxies` — x64/x86 系统 DLL 代理树与 `scripts/build-proxy-dlls.py` 生成脚本

## 开发与测试 / Development

请从仓库根目录运行下列命令。提交前可用 `dotnet run --file scripts/CheckPublicTree.cs` 检查候选文件。报告问题或分享测试样本前，请阅读 [安全与隐私说明](SECURITY.md)。

```powershell
dotnet restore GalForge.sln
dotnet build GalForge.sln -c Release
dotnet test GalForge.sln -c Release --no-build

# CLI 示例
dotnet run --project src/GalForge.Cli -c Release -- schemes --json
dotnet run --project src/GalForge.Cli -c Release -- detect "D:\Games\Sample" --json
dotnet run --project src/GalForge.Cli -c Release -- extract "data.xp3" --output "out" --decode-images
dotnet run --project src/GalForge.Cli -c Release -- extract "data010.arc" --output "out" --decode-scripts
dotnet run --project src/GalForge.Cli -c Release -- runtime-key "D:\Games\Sample" --format archive.catsystem2.int --key-name v_code2 --archive "D:\Games\Sample\data.int" --exe "D:\Games\Sample\game.exe" --show-secret
dotnet run --project src/GalForge.Cli -c Release -- runtime-key "D:\Games\Sample" --format archive.xp3 --key-name xp3_cxdec_scheme --archive "D:\Games\Sample\data.xp3" --exe "D:\Games\Sample\game.exe" --mode auto --delay 5 --json
dotnet run --project src/GalForge.Cli -c Release -- runtime-key "D:\Games\Sample" --format archive.xp3 --key-name xp3_cxdec_scheme --archive "D:\Games\Sample\data.xp3" --exe "D:\Games\Sample\game.exe" --mode offline --save --json
dotnet run --project src/GalForge.Cli -c Release -- runtime-key "D:\Games\Sample" --format archive.entis.noa --key-name entis_noa_password --archive "D:\Games\Sample\data.noa" --exe "D:\Games\Sample\EntisGLS_DVD_PATCH.exe" --args "game.exe" --mode proxy --delay 15 --json
dotnet run --project src/GalForge.Cli -c Release -- compose "sprites_dir" --output "hero.psd" --format psd --rle
dotnet run --project src/GalForge.Cli -c Release -- compose "sprites_dir" --output "batch_out" --batch

# 启动桌面端
dotnet run --project src/GalForge.App -c Release

# 发布独立 win-x64 目录
dotnet publish src/GalForge.App/GalForge.App.csproj -c Release -r win-x64 --self-contained true -o artifacts/publish-win-x64
```

## 安全与许可边界 / Security & License Policy

- 明确区分：`Supported`、`PartiallySupported`、`ProtectedResource`、`KeyRequired`、`UnsupportedVariant`、`MalformedData`、`MissingCompanion`、`ResourceLimitExceeded`。
- 不包含反保护绕过、内核驱动、`BinaryFormatter` 或不受限的 `pickle` 反序列化。DLL 注入、IAT Hook 与进程内配置只针对用户明确选择的游戏进程，使用内置开源探针并在会话后恢复；纯内存模式不注入，要求与游戏相同权限。
- 所有解压目标路径经过 `SafePathValidator` 校验（拦截越界、盘符/UNC、NTFS ADS、Windows 保留设备名及重解析点逃逸）。
- 提交问题请参阅 [安全与隐私说明](SECURITY.md)，优先使用自行生成的最小样本。

## 免责声明 / Disclaimer

- **仅供本地学习与技术研究**：本项目（包括归档格式解析、媒体解码、立绘合成，以及面向用户显式指定本地进程的只读内存扫描、IAT Hook、原生探针 DLL 注入与启动前代理 DLL 机制）**仅供个人在本地环境中用于文件格式研究、兼容性测试、技术学习及对本人合法拥有使用权的游戏资源进行备份与分析**。
- **不提供任何游戏资源与受保护内容**：本仓库不包含、不分发任何商业或受版权保护的游戏原文件、图片、音频、脚本或商业密钥；亦不包含内核驱动或反调试/反作弊绕过功能。
- **合法合规使用**：使用本工具（尤其是运行时探针/DLL 注入/代理 DLL 等本地进程调试相关功能）时，请务必严格遵守您所在国家或地区的法律法规以及相关软件的最终用户许可协议（EULA）。**严禁将本项目用于盗版传播、商业侵权、非法破解、网络攻击、恶意注入或任何侵害他人合法权益的用途**。
- **风险自担**：任何因不当使用或违规使用本工具而产生的法律责任、版权纠纷、数据损坏、安全软件误报或其他直接/间接损失，均由使用者自行承担，项目作者及贡献者不承担任何责任。本软件按 MIT 协议以“按原样（AS IS）”提供，不附带任何明示或暗示的担保。

> **Disclaimer (English)**: GalForge—including its archive parsers, media decoders, sprite compositor, and optional local-process inspection utilities (read-only memory scanning, IAT hooking, native probe DLL injection, and pre-launch proxy DLL loading for explicitly user-selected local executables)—is provided **strictly for personal local study, format interoperability research, and lawful backup/analysis of assets you legally own**. No copyrighted game assets are included or distributed. Users are solely responsible for complying with applicable laws and software license terms. This software is provided "AS IS" under the MIT License without warranty of any kind.

MIT — see [LICENSE](LICENSE) and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
