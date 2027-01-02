# GalForge 已实现格式与技术细节 / Implemented Formats & Capabilities

本文档汇总 GalForge 当前注册的归档、图像、音频、立绘元数据、骨骼动画、脚本/文本解码器以及视频识别与运行时密钥提取细节。经典引擎底层实现说明另见 [src/GalForge.Engines.Classic/FORMATS.md](../src/GalForge.Engines.Classic/FORMATS.md)。

当前注册：**498 个归档和资源组读取器、313 个图像解码器、66 个音频解码器、27 个立绘元数据读取器、2 个骨骼动画渲染器（Live2D / Spine）、13 个文本解码器、20 个归档回封写入器、6 个图像回转编码器与 5 个脚本回写编码器**。一个引擎可以对应多个读取器，识别到封包后仍需检查具体版本和条目编码。

### 支持等级说明

| 支持等级 | 含义 |
| --- | --- |
| 实样验证 | 已在真实游戏资源或完整端到端合成测试中验证核心读取/提取流程。 |
| 标准实现 | 按公开格式规范实现并附带合成样本往返/单元测试，尚未覆盖全部商业变体。 |
| 需密钥或方案 | 算法已实现，但具体作品需要游戏专属密钥、内置/社区方案包或运行时提取密钥。 |
| 外部辅助或受限 | 部分专有子变体需要外部工具（如 `vgmstream-cli`）或存在已知边界限制（如仅解包不回封、需原始模板等）。 |

### 主流与高频引擎能力矩阵

矩阵中的「支持等级」按该引擎家族的核心读取与提取能力给出。多数经典引擎的读写路径以公开规范实现并通过合成样本测试验证，个别商业变体仍可能需要游戏专属参数；标为「需密钥或方案」的引擎在提供密钥后可进一步解锁加密内容，并支持通过内置或导入方案包扩展。

| 引擎 / 家族 | 归档解包 | 图像解码 | 音频解码 | 立绘合成 | 脚本文本解码 | 归档回封 | 图像回转 | 脚本回写 | 支持等级 | 已知限制 / 备注 |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :--- |
| Kirikiri / XP3 | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | - | 需密钥或方案 | `.xp3` v1/v2、zlib/zstd/raw、多段、`hnfn`；自动识别常见无密钥变换，内置 126 个 Cxdec + 82 个非 Cx 方案；HXV4 索引加密暂不支持回封；脚本 `.tjs`/`.ks` 按明文文本处理，无专有脚本回写 |
| BGI / Ethornell | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓（仅 v1 需模板） | 标准实现 | `.arc`（PackFile / BURIKO ARC20）；v1 字节码、`._bp` BP 系统脚本反汇编与 `BitmapNameDB`/`ScenarioDB`/`._bsi` 导出；`bw  ` 音频容器导出 OGG；脚本回写中仅 `v1` 字节码必须提供原始脚本模板做文本替换，`bsi` / `bitmap-db` / `scenario-db` 变体可独立编码；目录回写的 `--original` 按解包导出名匹配原始文件（如 `sc._bsi.json` → `sc._bsi`、`Scenario0000.txt` → `Scenario0000`） |
| CatSystem2 | ✓ | ✓ | - | ✓ | ✓ | ✓ | ✓ | ✓（模板可选） | 需密钥或方案 | `.int`（KIF 明文 / Blowfish，自动恢复 `V_CODE2`/`V_CODE`/`KEY_CODE` 或回退公开口令表）；`.hg3` 图像；`.cst` CatScene 脚本解码，回写既可独立编码全新 `.cst`（始终带 zlib 框架），也可提供原始 `.cst` 模板替换文本并保留原指令区 |
| SiglusEngine / RealLive | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓ | ✓（模板） | 需密钥或方案 | `.pck`/`.ovk` 双层 XOR + LZSS，离线可从 EXE/`暗号.dat`/`key.txt` 或资源约束恢复 `siglus_key`；`.g00` 多切图；`.ss` 场景脚本解码与基于原始场景模板的回写；RealLive `.nwk`/`.nwa` 音频 |
| Artemis Engine | ✓ | - | - | ✓ | ✓（文本） | ✓ | - | - | 标准实现 | `.pfs`（v2/v6/v8 SHA-1 掩码）；`.ipt`/`.ast` 立绘/场景元数据；`.ast` 声明式脚本按明文文本读取 |
| AdvHD / WillPlus | ✓ | ✓ | - | ✓ | ✓ | ✓ | ✓ | - | 标准实现 | `.arc`/`.ar2`/`.ws2`/`.psp`；`.wip`（+`.msk` 融合）/`.pna` 图像，支持 16 位、灰度、调色板 + tRNS |
| Escu:de | ✓ | - | - | ✓ | ✓ | ✓ | - | ✓ | 标准实现 | `ESC-ARC2`/`ESC-ARC1`、`acp\0` LZW；`@code:__` 场景脚本反汇编；`@mess:__` 消息表支持独立消息表回写（按偏移表/消息池格式），伴生 `.001` 文本解析 |
| Majiro | ✓ | ✓ | - | - | ✓ | ✓ | - | - | 标准实现 | `ARC` v1/v2/v3；`.rct`/`.rc8` 图像与 33 条已知密钥；`.mjo` 明文/加密脚本全操作码反汇编 |
| SoftPal | ✓ | ✓ | - | - | ✓ | ✓ | - | - | 标准实现 | `PAC`（含 v1/v2 与 `EOF ` 尾标/脚本解密）；`.pgd` 图像；`TEXT.DAT` 文本表解码 |
| YU-RIS | ✓ | ✓ | - | - | ✓ | ✓ | - | - | 标准实现 | `YPF\0` 多版本索引解密与 zlib；`.ybn` YSTB V2/V5 脚本解码；`.ydg` 图像 |
| Yuka | ✓ | ✓ | - | - | ✓ | ✓ | - | - | 标准实现 | `YKC001` 归档；`.ykg`（`YKG000`）图像解码（混淆 GNP / PNG / BMP 载荷、独立反转 Alpha 遮罩与区域表）；`.yks` 场景脚本解码 |
| Liar-soft | ✓ | ✓ | - | - | - | ✓ | - | - | 标准实现 | `XFL`/`LWG`/`LIM` 归档与图像；`.wcg` 图像 |
| Silky's | ✓ | ✓ | - | - | - | ✓ | - | - | 标准实现 | `.arc`/`.chs`/`.bin`；LZSS、Ai6Win LZSS；`.script` 条目旧长度自动恢复 |
| NeXAS | ✓ | ✓ | - | - | ✓ | - | - | ✓（模板） | 标准实现 | `.pac`（`PAC\0`/`\x7f`/u/v/w/`=`/legacy）Huffman 目录、Raw/LZSS/Huffman/zlib/Zstd；`.bin` 场景脚本三种布局解码，回写基于原始 `.bin` 模板替换文本 |
| Leaf / Aquaplus | ✓ | ✓ | - | - | - | - | - | - | 标准实现 | `KCAP`/`LAC`/`LAC-Pak` 归档；`LFB`/`LGF`/`LCF`/`LFF`/`PX`/`BJR`/`G`/`P16`/`W` 图像 |
| Nitro+ | ✓ | - | - | - | - | - | - | - | 需密钥或方案 | `NPA`/`NPK`（26 NPA + 3 NPK 内置方案）与 `NPP` 归档解密 |
| SystemC / AliceSoft | ✓ | ✓ | - | ✓ | - | - | - | - | 标准实现 | `ALD`/`AFA`/旧版 `DAT`/`ALK`/`AAR` 归档；`.qnt`/`.dcf`/`.pcf`/`.dzi`/`.dif` 图像与图块/差分 |
| Qlie | ✓ | ✓ | - | ✓ | - | - | - | - | 需密钥或方案 | `FilePack` v1.0–3.1、`1PC\xFF` 压缩、`key.fkey` 与 PE 密钥提取；`pack_keyfile` 自动读取；`.qoi` 图像 |
| Entis GLS | ✓ | ✓ | ✓ | ✓ | - | - | - | - | 需密钥或方案 | `NOA` 嵌套目录与 `SimpleCrypt32`/`BSHF`/`ERISA-Crypt` 加密、伴生 EXE/`*data.noa` 口令派生；`ERI`/`EMI` 图像、`.mio` 音频解码 |
| Propeller | ✓ | ✓ | - | - | ✓ | - | - | - | 标准实现 | `MPK` 归档；`MGR` 多帧图像（1–256 帧）；`.msc` 脚本解码（含 XOR 0x88 变体） |
| Favorite | ✓ | - | - | ✓ | ✓ | - | - | - | 标准实现 | `ACPXPK` 归档；`.hcb`/`.bch` 场景脚本解码（CP932/GBK 自动判别） |
| RPG Maker MV/MZ | ✓ | ✓ | ✓ | - | - | - | - | - | 需密钥或方案 | `.rgssad`/`.rgss2a`/`.rgss3a` 归档；`.rpgmvp`/`.png_`、`.rpgmvo`/`.ogg_`、`.rpgmvm`/`.m4a_` 自动读取伴随 `System.json` 或显式 `encryptionKey` |
| Ren'Py | ✓ | - | - | - | - | ✓ | - | - | 标准实现 | `.rpa` v2.0/v3.0；clean-room 受限 VM `SafePickleReader`，拒绝全部可执行/全局操作码；`.rpy` 未纳入专有解码 |
| Unity | ✓ | ✓ | ✓ | - | ✓（TextAsset） | - | - | - | 标准实现 | `.bundle`/`.unity3d`/`.assets`/`.resource`/`.resS`；`Texture2D`/`Sprite`/`TextAsset` 提取；FSB5 音频；旧版 v9–v15 对象读取 |
| Unreal | ✓ | - | - | - | - | - | - | - | 标准实现 | PAK v1–v8/非冻结 v9/v10–v11、IoStore v1–v8 未加密归档；raw/zlib/gzip/LZ4/Zstd 与 MIT Oodle Kraken（其余子算法需 `GALFORGE_OODLE_DLL`） |
| Godot | ✓ | - | - | - | - | ✓ | - | - | 需密钥或方案 | `.pck` v1–v3 `GDPC`；加密目录/条目显式标记 `ProtectedResource` |
| NScripter / ONScripter | ✓ | - | - | - | ✓ | ✓ | - | - | 标准实现 | `NSA`（原始/LZSS/SPB/NBZ）、`SAR` 归档；`nscript.dat` XOR 0x84 / `.zat` XOR 0x6F 及 `.scr`/`.nss` 文本解码 |
| LiveMaker | ✓ | ✓ | - | - | - | - | - | - | 标准实现 | `VF`/`GAL`/`GALX` 归档与图像 |
| Selene / KCAP | ✓ | - | - | - | - | - | - | - | 需密钥或方案 | Leaf/Selene `KCAP` v0/v1/v2，支持已知方案与默认口令自动探测及填充偏移、`kcap_passphrase`/`kcap_scheme` 覆盖 |
| Illusion PP | ✓ | ✓ | - | - | - | - | - | - | 标准实现 | Illusion `PP`/`EMA` 归档与图像 |
| 通用标准容器与媒体（ZIP/PNG/WebP/OGG/WAV） | ✓ | ✓ | ✓ | - | - | ✓ | ✓ | - | 实样验证 | ZIP32/ZIP64（含分卷与 ZipCrypto 回封）；PNG/WebP/BMP/JPEG/GIF 魔数识别与解码、PNG 编码；OGG Vorbis / WAV（含 MS-ADPCM、IMA-ADPCM、A-law、μ-law）预览与导出 |

---

## 扩展经典引擎与专用格式

扩展支持 Leaf、KaGuYa、KID、LiLiM、MAGES、QLIE、SAS5、Xuse 等经典引擎的多种子格式，以及 KTX、GXT、XTX、AIFF、VOC 等通用与主机格式。

同时覆盖 Abogado、Ads、Aims、AnimeGameSystem、Banana、BeF、BellDa、BlackCyc、BlueGale、Carriere、Cherry、Cromwell、CsWare、DAC、DenSDK、elf、Ffa、GScripter、HSP、Ism、Kaas、KScript、LiveMaker、Macintosh、Maika、Mebius、NekoSDK、NipponIchi、Otemoto、Primel、PS1、Seraphim、Slg、Stack、Strikes、Studio e.go!、Sviu、Tanaka、TechGian、Triangle、uGOS、UMeSoft、VnEngine、Youkai、Artdink、DigitalWorks、Winters、VnSystem、Scoop、FrontierWorks、Foster、TechnoBrain、Musica、Hypatia、MicroVision 等经典引擎目录下的归档、图像、多帧容器与音频格式（含扩展后的 PAC VER-1.00；Patisserie RAW 包与其独立帧分别注册）。

新增扩展包括：AdvDX `PKD`、BeF `ALO`/`VZY`、KScript `KPC`/`KGP`/`KSL`、Carriere Scenario ARC、Cherry `PACK v1/v2/v3` 与 `GRP`/`GRP3`/`GRP Enc`、HSP `DPMX`、Strikes `PCK`、Studio e.go! `PAK0`；elf `AI5WIN DAT/ARC`、`HED+BIN/DAT`、`GCC`/`GPH`；BlackCyc `GPK+GTB`、`VPK+VTB`、`VAW`、`DWQ`；uGOS `DET+NME+ATM/AT2`、专用 `BMP`/`TXT` 图块；Banana `PK`、`GEC`、`MAG`；Abogado `DSK+PFT`、`ADP`、`KG`；Macintosh QuickDraw `PICT`；Otemoto `MAKI02 MAG`；Kaas `PD`/`PIC`；Mebius `KOE`/`MCG`；Stack `GPK`；VnEngine `AXR`；Aims `PACK`；DAC `DPK`/`DGC`；GScripter `DATA+.info`；Maika `BK`/`MK2`；Primel `PCF`/`GBC`；TechGian `RFIL`；Triangle `CGF`/`IAF`；PS1 `TIM`；NekoSDK `NEKOPACK4A/4S`；以及 LiveMaker `VF`/`GAL`/`GALX`、BellDa、Ellefin、Irrlicht、Kurumi、Masys、Scoop、Seraphim、Succubus、BlueGale、Dogenzaka、FamilyAdvSystem、Mixwill、StudioJikkenshitsu、SuperNekoX、Sviu、Tmr-Hiro、YaneSDK、Ads、Apricot、Bruns、Groover、Lambda、Slg、UMeSoft、Valkyria、Ail、Ankh、Ice、Artdink、DaiSystem、Headlock、PalmTree、Pandora、EmonEngine、Eternity、Ism、Littlewitch、MicroVision、ScrPlayer、SideB、Tanaka、TanukiSoft、CsWare、Fog、Mnp、MokoPro、Morning、Musica、Tail、Tamamo、TopCat、aNCHOR、Actgs、AdvRun、Bonk、ComicPlayer、Gss、Hexenhaus、Marble、NekoNyan、VnMaker、YuukiNovel、Abel、Amaterasu、Aoi、DjSystem、Emic、Hecate、MAI、Patisserie、Zyx、AdvScripter、GameSystem、Ipac、Origin、Speed、WildBug、ActiveSoft、AnimeGameSystem、GLib、JamCreation、Moonhir、SoftwareHouseParsley、Sohfu、Macromedia Director/SWF、Vitamin、AIRNovel、C4、Guyzware、Hypatia、Nags、Nonono、ScenePlayer、Tactics、Ucom、AdvSys、Antique、Dvn、Ffa、Illusion、RPM、TamaSoft 等引擎下的归档、图像与音频格式；同时升级 Selene `KCAP` 支持已知方案与默认口令自动探测及填充偏移。

| 使用场景 | 已接入的格式与注意事项 |
| --- | --- |
| 同名伴生索引 | DigitalWorks PAC + HED、PSP QPK + QPI、SLG SPD + SPL。索引由当前目录的伴生文件解析器提供，缺失时返回 MissingCompanion。 |
| 多帧图像 | Foster C24/C25、Seraphim CP3X 和 Patisserie RAW 可展开并单独打开各帧。TechnoBrain IPQ 输出 IPF。Musica ANI、SQZ1 输出 PNG 帧，不保留时间轴。 |
| 主机纹理 | Artdink AGI、FAC、TAG、TEX、TXF 支持 PS2 调色板重排和透明度转换。PSP GIM 支持大小端、线性和分块像素。DigitalWorks TX 支持 256×256 图块。 |
| 归档目录 | Winters DAT/CFP、IFP/IFX，Tanaka ARC0、TFA0、WVX、BMX、VPK、MBF，VnSystem VFS、Aoi VF/VL，Scoop APG/GX，FrontierWorks PCARC 等。Aoi 的压缩条目保留原始数据，HCSystem PACK 只读取明文目录。 |
| 像素与遮罩 | elf G16/G24/G32、GP8、两种 MSK、RMT，VnEngine ZAW，Risa SYG，TanukiSoft AF，Hypatia WBM/LSG/LPG，MicroVision GPC 0x2000 等。Hypatia 缺少外部调色板时回退到灰度。 |
| 音频 | Aoi AOG、MicroVision IKM、Sviu KOG 提取 Ogg 流。Ipac WST2 输出 MS-ADPCM WAV。另支持 Kaas、BellDa PW10、SYSD DWV、TechnoBrain WAPE、TamaSoft ESD、WildBug WPN、Ankh PCM 和 Tmr-Hiro。 |

部分冷门或老旧格式目前主要按公开/标准布局实现并通过自动化测试验证；读取器数量按程序启动时的注册项统计，标签不同、后缀相同的格式会分别计数。

## 经典日系引擎（`GalForge.Engines.Classic`）

| 引擎 | 归档格式 | 图像解码 | 立绘元数据 | 参数 / 备注 |
| :--- | :--- | :--- | :--- | :--- |
| Kirikiri 2 / Z | `.xp3`（v1 / v2、zlib/zstd/raw、多段、`hnfn`） | `.tlg`（TLG0 标签 / TLG5 / TLG6，自动识别单字节 XOR） | `.txt` / `.sinfo` / `.json` / `.pbd` / `.stand` | 自动识别常见无密钥变换，内置 126 个 Cxdec + 82 个非 Cx 方案（按受保护条目 Adler-32 自动验证匹配），支持 Akabei/Mado 种子（含 31 字节 XOR 过滤器）、Stripe/XOR、旧版 control block、完整 Cxdec JSON、`{"profile":"cxdec","known":"..."}` 引用、仅凭 `adlr` 判定加密、伴随 `xp3filter.tjs` 解析、伴随 `.tpm` 插件（支持向父目录 `plugin` 查找，并自动解析未混淆或经本地置换循环混淆的 `.decc` 段以恢复 mask/offset/分支顺序与控制块）、混淆索引（过滤 `x/../x` 重复诱饵条目、校验 info 大小并裁剪附加伪段）、EXE 内嵌 CXdec DLL 参数恢复、大文件流式检测、HXV4 静态恢复与真实文件名恢复 |
| SiglusEngine / RealLive | `.pck` / `.ovk` | `.g00`（Type 0/1/2 多切图） | `G00` 切图坐标 | 支持 Scene.pck 双层 XOR（内置 256 字节表 + 16 字节 exe key）与 LZSS 解压；离线可从 `SiglusEngine*.exe` 代码模式、`暗号.dat`/`key.txt` 或 `Gameexe.dat` + `Scene.pck` 资源约束求解恢复 `siglus_key` |
| Artemis | `.pfs`（v2 / v6 / v8 SHA-1） | - | `.ipt` / `.ast` / `exlist.tbl` / 带 `pos` 坐标的 PNG | 标准 v8 索引 SHA-1 掩码 |
| BGI / Ethornell | `.arc`（PackFile / BURIKO ARC20） | 原始 / 无损 CompressedBG v1 / DCT CompressedBG v2 | `*_base` 底图与同画布差分 | 保留内部载荷压缩；归档打开时透明解压 `DSC FORMAT 1.00`；v1 字节码与 `._bp` BP 系统脚本反汇编预览/TXT 导出、`BitmapNameDB`/`ScenarioDB` 可读表格、BP2 `._bsi` 字符串表导出 UTF-8 JSON；`bw  ` 音频容器（Ogg Vorbis）支持预览与 OGG 导出；其他私有数据有界提取可读字符串 |
| AdvHD / WillPlus | `.arc`（WillPlus 分组 / UTF-16LE） | `.wip`（+`.msk` 伴随融合）/ `.pna` | `PNA` / `WIP` 多层偏移 | 非交错 RGB8/RGBA8 PNG（升级支持 16 位、灰度 1/2/4 位、调色板 + tRNS） |
| CatSystem2 | `.int`（`KIF\0` 明文 / Blowfish） | `.hg3`（zlib / RLE、JPEG、WebP、PNG、独立透明度） | `HG-3` / `ATX` 多层偏移 | 无显式密钥时自动从同目录/上级目录 EXE 的 `V_CODE2`/`V_CODE`/`KEY_CODE`（`windmill`）恢复口令，并回退公开口令表；仍支持显式 `v_code2` 覆盖 |
| Lucifen | `.lpk`（LPK1） | `.elg` | - | 默认 scheme、`SCRIPT.LPK` 内 `gameinit.sob` / `white04*.sob`（配合 EXE `{GUID}` 掩码）自动恢复密钥、22 个标题公开密钥库 |
| M2 PSB / E-mote | - | `.pimg`（内嵌 TLG 图层合成，base/diff 变体） | `.pimg` / `.psb` / `.mdf`（clean-room MIT） | 无 FreeMote 代码；支持标志位明文元数据及 内置 13 个公开 PSB 密钥的加密头/树解密；首图默认预览完整 base，分组可见性/透明度生效，预览最多显示 8 个变体，立绘合成可读取全部内嵌图层 |

---

### 立绘与 CG 差分

| 来源 | 可读取的图层和组合 |
| --- | --- |
| Kirikiri / KAGEX | 图层表、`*_info.txt`、`.sinfo` 及 `.stand`，按姿势、服装、表情联动 |
| Artemis | 带坐标的 PNG 与多帧条带、`.ipt`、`exlist.tbl`，支持从低编号补丁和基础包查找配套图层 |
| BGI / Ethornell | 从底图配对同前缀的表情差分，最多检查 16,384 个同级条目，每组最多纳入 512 张差分 |
| FAVORITE / FVP、Escu:de、MAGES、Entis GLS | NVSG 表情条带、LSF 分层记录、LAY 切片图集、XML 图层组与 ERI 坐标 |
| ShiinaRio、KaGuYa、F&C FC01、IKURA / D.O.、LiLiM、Malie | S25、ANM / PL00 / PL10、MCA、TAN、ABM 多帧、DZI 多组 |
| QLIE | ABMP 多图容器及嵌套图像，过滤常见 UI 控件和空槽位 |
| 通用图像 | 多层 PSD（原始或 PackBits RLE）、MNG、PNG 像素偏移与同组散图 |

没有明确搭配表时，自动分组根据名称和图层区域推断，可能与游戏脚本的实际搭配不同。支持多选元数据按角色导出，也可在立绘工作区筛选差分子集。

### 经典图像、动画帧与音频补充

同一扩展名可能对应不同格式。例如，SoftPal PIC 和 GsWin 都可使用 `.pic`。列表会结合文件头、偏移和长度判断。差分图、图块描述文件应和它们引用的底图或图块一起打开。

| 引擎 | 可读内容 | 范围和限制 |
| --- | --- | --- |
| SAS5 | IAR 1–4、原始图、差分和合成图 | v4 可识别多计一个索引槽的文件。跳过重复偏移形成的空槽，保留原编号供差分引用。 |
| KaGuYa | LINK 的 BMR 压缩条目，AP、AO、AN00、AN10、AN20、AN21 | 动画按存储帧导出。AN21 支持 [PIC]10 差分帧和有符号偏移。没有重建脚本的播放时序。 |
| AliceSoft、Malie、M no Violet | DCF、PCF、DZI、DIF | DCF 缺少底图时可查看内嵌 QNT。DZI 按组读取图块，主图保留画布，附加组按各自网格范围裁剪，支持 PNG、MGF、BMP、JPEG、WebP 和 TGA。 |
| Silky's、BasiL、BlackRainbow、Cadath、Eushully | MMO、GRD、IGF、MFG、RMSK、ZIT、BCF、NG3、BMD、BMZ、CGF、GP | GP 支持方法 0–2。MSK 由文件头区分。 |
| KID | PRT、LBG、SPC、BIP、KLZ、TIM2、WAF | BIP 的分块尺寸按头部和载荷长度推断。支持 SPC 和压缩 BIP。TIM2 与 KLZ 内的多幅图片可分别导出。BIP 和 LBG 仅读取首图。 |
| Leaf | LFB、LGF、LCF、LFF、PX、BJR、G、P16、W | PX 支持标准块、调色板块、稀疏块和多帧表；稀疏块 4/8 暂不支持。BJR 按文件名伪密钥还原 8/24/32 位位图并处理上下翻转。P16 按单声道 44.1 kHz PCM16 读取。 |
| ShiinaRio、Forest、Liar-soft | MI4、CHD、PAD、LIM | CHD 读取非空帧，LIM 支持 RGB565 和分通道图像。 |
| YU-RIS、QLIE、AZ System、CMVS、Artemis、RealLive | YDG、QOI、ARGB、TYP1、PSBP、NekoPNG、G00 JPEG、MV、MV2 | PSBP 支持方法 2、3。QOI 可独立预览或用作 YDG 图块。 |
| FC01、G2、GsPack、HuneX、SoftPal、Xuse、Circus | TIL、WM2、WMK、BGRA、GS、CBG、BPIC、PIC、P4AG、CRXD | CRXD 共用 CRX 解码器。 |
| Crowd、Cyberworks | CWL、ZBM、CRZ、CWP、GAX、TB1、EOG、TINK | 需要外部参数的变体仍需提供相应参数。 |
| EAGLS、CRIWARE、BasiL、Cadath、Eushully、Ivory | GR、HCA、WHC、VWF、AOG、cTRK、带长度头的 Ogg | HCA 支持带 comp 或 dec 头的定长帧，类型 0、1 可直接读取；类型 56 支持自动离线/运行期密钥恢复和手动密钥。输出为 PCM16 WAV。 |

#### CRIWARE HCA 音频

类型 56 支持多种密钥来源：

1. **自动离线恢复**：预览或批量导出时若未配置 `hca_key`，会依次尝试 VGAudio 随附的公开已知密钥表，以及当前游戏目录内可执行文件/配置文件的数值文本与 64 位常量扫描（PE 可执行文件重点检查数据段和 HCA 相关标记附近的代码）；结果仅在当前会话缓存，不写入内置方案。`runtime-key --mode offline --format audio.cri.hca --archive <HCA 或归档>` 也可单独执行离线恢复。
2. **运行期密钥提取**：`runtime-key --format audio.cri.hca --key-name hca_key` 支持原有自动/代理 DLL/DLL 注入/只读内存扫描模式，从游戏进程内存和探针栈快照中寻找能通过 HCA 音频块校验的 64 位密钥码。
3. **手动配置**：在「密钥配置」中选择 **CRIWARE HCA Audio**，将 `hca_key` 填入对应作品的配置；支持非零无符号 64 位十进制整数或带 `0x` 前缀的十六进制整数。

自动恢复会严格校验多个音频帧的语法、填充位与解码结果，并拒绝异常饱和的噪声候选；仍无法确认时，预览会提示缺少参数，批量导出保留原始 HCA 文件并记录诊断。音频块校验只能检测数据损坏，不能证明所填密钥正确。格式合法但不匹配的密钥仍可能导致音频异常。请先低音量试听一项，再批量转换。

#### CRIWARE ADX 加密音频

`audio.cri.adx` 除支持未加密 ADX v3/v4 外，还通过 VGAudio 支持由调用方显式提供 `adx_key` 的 Type 8 与 Type 9 加密流（支持口令字符串、无符号数值密钥码或 `start,mult,inc` 参数三元组）。缺少密钥或参数无效时分别返回 `KeyRequired` / `ProtectedResource` 诊断；由于 ADX 本身不含认证标签，错误密钥仍可能解出失真音频，建议先低音量试听确认。

## 其他已接入的资源包

打开游戏目录或单个封包即可使用。导出原文件时会保留引擎内部的图像、音频和脚本格式；需要 PNG / WAV / OGG / TXT 时可在界面勾选“自动转标准格式”或 CLI 使用 `--decode-images` / `--decode-scripts`。

桌面端每次进入目录或封包，都会自动完整检查当前层的所有可读文件，包括大文件、扩展名未知或没有扩展名的文件。检查不会递归进入子目录或嵌套封包，也不会扫描父目录。后退或返回上级时会复用已缓存的识别结果，按 **F5** 可重新检查当前层。需要跨目录查找引擎特征时，点击顶部 **全局扫描**。命令行默认执行完整识别。

| 引擎或文件标识 | 可读取的格式 | 限制与附加能力 |
| :--- | :--- | :--- |
| Majiro | ARC V1、V2、V3 | CP932 文件名，支持 V1 末尾偏移记录；配套 `.rct`/`.rc8`（`TC00`/`TC01`/`TS00`/`TS01`/`8_00`）图像解码与 33 条已知密钥 |
| HuneX | HFA，HUNEXGGEFA10 | 导出原始资源 |
| PAC VER-1.00 | PAC，48 / 52 字节记录 | 支持 UTF-8 文件名、普通条目、SPM 原始导出、UnityFS 直接读取及 QuickLZ 3 级解压，可展开 `.bundle` 继续浏览 |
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
| Entis GLS | NOA、ERI / EMI、MIO | 支持嵌套目录、原始条目、ERISA-N 压缩，以及 `SimpleCrypt32`、`BSHF`、`ERISA-Crypt`、`BSHF+ERISA` 加密与伴生 EXE `IDR_COTOMI` / `*data.noa` 双层 MD5 自动口令派生；支持无损与有损 8×8 DCT / LOT ERI 图像，以及 `.mio`（`LOT_ERI` / `LOT_ERI_MSS` 立体声 / `Lossless_ERI`）解码为 WAV |
| Unreal Engine | PAK、IoStore | PAK 支持 v1–v8、非冻结 v9、v10/v11 `FullDirectoryIndex` 及仅含 `PathHashIndex`；IoStore 支持本地未加密 v1–v8 `.utoc`/`.ucas`。压缩支持原始、zlib、gzip、LZ4、Zstd 及 MIT 纯托管 Oodle Kraken（其余 Oodle 子算法可通过绝对路径环境变量 `GALFORGE_OODLE_DLL` 显式指定） |
| Live2D Cubism | `.model3.json`、`.model.json`、`.moc3`、`.moc`、`.motion3.json`、`.exp3.json` | 双击打开资源组可按清单导出贴图/动作/表情；内置纯 C# + SkiaSharp（MIT，无闭源 Cubism Core DLL）Cubism 3/4/5 骨骼变形与动画渲染器，支持桌面端实时预览/播放/时间轴拖动与 CLI `render-anim` 导出 PNG 帧序列 |
| Spine | `.atlas`、`.atlas.txt`、`.json`、`.skel` | 静态图集可按区域还原旋转/裁切导出 PNG；内置纯 C# + SkiaSharp（MIT）Spine 3.x/4.x `.json` 与 4.x 二进制 `.skel` 骨骼动画渲染器，普通解包默认保留原始 `.json`/`.skel` 文件 |
| Minori / Fuyin | `.paz`（含 `.pazA`..`.pazZ` 分卷）、`FUYINPAK` | 支持明文与加密 PAZ（Blowfish/RC4/XOR、视频表、8–16 字节 NUL 填充 zlib、本地化前缀回退）及 `paz_scheme` 覆盖 |
| QLIE | `.pack`（FilePack v1.0 / 2.0 / 3.0 / 3.1） | 支持 `1PC\xFF` 压缩、伴生 `key.fkey`、v3.1 内嵌 `pack_keyfile` 条目自动读取与 PE `TFORM1`/`IconKeyImage` 提取、`qlie_key` / `qlie_key_file` / `hash_ver` 覆盖 |
| Malie | `.dat` / `.lib`（LIBP / 旧版 `LIB\0`） | 支持明文 LIBP、Camellia 与 CFI 解密、1024/4096 对齐自动探测及 `malie_key` / `malie_align` 覆盖；配套 `.mgf` 图像解码 |
| Mirai / NonColor | `.dat` / `.acv`（ACV1） | 支持内置方案及 `acv_key` / `acv_filelist` 覆盖；未打包哈希条目优先查内置的 `NCFileMap.idx/.dat` 文件名映射表，同目录伴随文件可覆盖 |
| NeXAS | `.pac`（`PAC\0`/`\x7f`/u/v/w/`=`/legacy） | Huffman 目录、Raw/LZSS/Huffman/zlib/Zstd（`ZstdSharp.Port 0.9.1`）；兼容条目尾部对齐填充与 GBK/CP936 文件名；修复与 DigitalWorks PS2 PAC 的 `PAC\0` 识别冲突 |
| ShiinaRio | `.war` / `.warc`（WARC 1.4–1.7）；配套 `.s25` 与 `.ogv` | RangeCoder/zlib 目录、`YPK`/`YLZ`/`YH1`、ExtraCrypt 及 `warc_scheme` / `warc_key` 覆盖；`S25\0` 多帧图像导出 PNG，`OGV\0` 导出 OGG |
| CMVS | `.cpz`（CPZ5 / CPZ6 / CPZ7） | 伴生 `start.ps3` `arc_key` 解析、`PS2A` 解压及 `cpz_scheme` / `cpz_archive_key` 覆盖 |
| CaramelBox | `.bin`（`arc3` / `ARC4`） | `arc3` 长文件名与 LZE；`ARC4` `tS`/`tZ` LCG 解密解压与分段拼接 |
| YU-RIS | `.ypf`（`YPF\0`） | 多版本索引解密与 zlib 解压（拒绝假 MPEG `.ypf`）；混合 UTF-8/CP932/GBK 文件名按可读性择优 |
| Silky's / Escu:de | `.arc` / `.chs` / `.bin`（`ESC-ARC2`） | Silky's LZSS；Escu:de v1/v2 与 `acp\0` LZW；场景脚本 `@code:__` / 消息表 `@mess:__` 可反汇编并解析伴生 `.001` 对话文本 |
| FVP / Retouch / EVB | `.bin` + `hzc1`/`NVSG`；`.grp`（`AiFS`）+ `.gyu`；`EVB\0` | FVP 无扩展名图像解码；Retouch 多卷与 GYU（支持 `gyu_key`）；EVB 按魔数匹配内部归档并支持 aPLib 分块 |
| 其他经典引擎与常见封包 | KaGuYa `WFL1`/`LINK4`、SAS5 `iar`/`war`/`GAR`、Liar `XFL`（+`.wcg`）、NekoPack、Palette `PACK2`、Terios `ARCX`、GsWin `DataPack5`、DenSDK `DAF2`、Cadath `KAR`、D.O./Ikura `SM2MPX10`/`GANM0100`（+GGP/GGA0/256G/DRG）、G2 `GCEX`、BasiL `MIF`、Flying Shine `PackOnly`、YOX、LunaSoft `ぱく`、M no Violet `dat`、FC01 `MRG`、AZSys `ARC\x1a`、DxLib `DXA8`（`dx_key`）、BlackRainbow `PAK`、DeepBlue `AC`、Nitroplus `NPA`/`NPK`（26 NPA + 3 NPK）、CRIWARE `CPK`（`@UTF`+`CRILAYLA`）、Xuse `XARC`/`GAF4`、9planets `DAT`、LittlePrincess `ARC`、Marron `Lump.cpn`/`.dat`、EAGLS `PAK`/`IDX`、GLib2 `.g2`（标 `ProtectedResource`）、Leaf `KCAP`/`LAC`、Interheart `FPK`（`ZLC2`）、KISS `CM3D2` `.arc`、Giga `GX4`、XPCK（`.pck` + Zstd 索引） | 均已接入 `ClassicEngineRegistration`；支持 `.g01`/`PB3B`/`PGX`/`QNT`/`.wcg`/`.mgf`/`.psd`/`.tga`/`.dds` 及按魔数识别的改扩展名标准图片（BMP/PNG/JPEG/GIF/WebP） |
| 更多经典归档与媒体格式 | 归档：CRIWARE `AFS`、AliceSoft `ALK`/`AAR`、Crowd `PCK`/`PKWV`、Circus `PCK`、RealLive `KOE`/`SEEN`、MAGES `FARC`/`GPDA`/`ARC20`、CatSystem2 `ZT`、CMVS `CPZ1`/`CPZ2`/`CPZ3`、KaGuYa `LIN2`/`AF01`/`UF01`、Liar-soft `LWG`、Silky's `IFLS`/`AI6WIN`/`AWF`、SoftPal `PAC v1`、Interheart `FPK 2.00`、Palette `FilePack`、Nitroplus `NPP`、MAGI `PAK`、NSystem `FJSYS`、Noesis `IGA`、Astronauts `GXP`、NEKO WORKs `EXFS`、LightVN `MCDAT`/`VNDAT`、Suika `ARC`、MOONSTONE `DATA$TOP`、NekoNovel `NKPACK`、MangaGamer `SHA_`/`MGPK`、FrontWing `VAV`/`FLT`/`TLP_DAT`、Key `PAK`、Bishop `BSA`/`BSC`、ActiveSoft `ADPACK32`、LiLiM `AOS v1`、Riddle Soft `PAC1`、Rit's `SAF v5/v6`、DDSystem `DDP2`/`DDP3`、SH System `Him4`/`SHS6`/`Him5`/`SHS7`、Debonosu `PAK`、`GPK2`、Yatagarasu `PKG`、Kogado `ARCW`、NekoPack `v2`/`v3`；图像：Pajamas `EPA`、NSystem `MGD`、FrontWing `FWGI`/`FWEI`（含伴生 `.fge`）、Key `CZ0`–`CZ4`、Bishop `BSG`、Riddle Soft `GCP`、`GPK2` `GFB`；音频：Key `OGGPAK` | 同步升级 `GAMEDAT PACK` v1（含 `textdata.bin` 解密）、`SoftPal PAC v2`（无 `EOF ` 尾标与脚本解密）、`AdvHD`（`.ar2`/`.ws2`/`.psp`）及 `LiLiM AOS v2`（Huffman `.scr`/`.cmp`）；部分冷门/旧版/主机/受保护变体仍暂未覆盖 |
| ZIP 容器 | ZIP、NW、LOVE、APK、JAR、OBB、部分 PAK / DAT / BIN 及签名实际为 ZIP 的文件 | 支持 ZIP32 / ZIP64、存储与 Deflate，读取时验证 CRC-32；支持 PKZIP `.z01`..`.zip` 与字节切分 `.zip.001` 分卷；超出内存上限时使用受限临时文件 |

---

## 现代跨平台引擎（`GalForge.Engines.Modern`）

| 引擎 | 支持范围 | 备注 |
| :--- | :--- | :--- |
| Unity | `.bundle` / `.unity3d` / `.assets`（`AssetsTools.NET` 3.0.6 MIT） | 支持偏移头诊断、`Texture2D` 转 PNG、`Sprite` 裁剪和 `TextAsset` 提取。大型 `.assets` 按需流式读取。Unity 3.x/4.x（v9–v15）旧版序列化文件按 class ID 枚举，可无损提取原始对象。 |
| Unity 序列化对象 | 无类型树（TypeTree）的 `.assets` | 回退到原始对象解析，读取纹理、精灵和文本，定位 `AudioClip` 和 `VideoClip` 的外部数据。枚举时跳过尺寸为 `0x0` 且没有静态像素数据的运行时占位 `Texture2D`。 |
| Unity 流式资源 | `.resource` / `.resS` | `.resource` 可作为容器打开，按内容拆出 FSB5 音频库和 MP4 视频。`.resS` 提供纹理数据视图，需从同目录的配套 `.assets` 读取纹理名称、偏移和格式。 |
| FMOD FSB5 | `audio.fsb5`（v0 / v1），独立 `.fsb` 或 Unity 中的音频库 | 支持 Vorbis（内置 161 套 setup 码本）、8/16/24/32 位整数 PCM 和 32 位浮点 PCM。可将音频库中的首条音频转换为 WAV。 |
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
- **脚本回写模板要求**：`encode-script --format text.bgi` 仅在回写 `v1` 字节码（`--variant v1`，或输入为反汇编文本时的 `auto` 判定）时必须通过 `--original` 提供原始脚本模板；`bsi`（UTF-8 JSON）、`bitmap-db` 与 `scenario-db` 表格变体可独立编码，无需模板。目录回写时 `--original` 目录中的原始文件按解包导出的追加扩展名反推匹配：`sc._bsi.json` 对应原始 `sc._bsi`，`Scenario0000.txt` 对应原始无扩展名 `Scenario0000`。

### Escu:de 场景脚本与消息表

- **`@code:__` 场景字节码**：解析代码区大小、字符串表与消息引用数，反汇编 45 条固定操作码（含 `INST_PUSH_INT`、`INST_JMP`、`INST_TEXT`、`INST_OPTION`、`INST_PROC` 等），输出带偏移与跳转标签的 UTF-8 文本。
- **`@mess:__` 消息表**：读取偏移表并将消息池按 `0x55` 解密，按序输出可读 CP932/GBK/UTF-8 对话文本；解包时分别转换为 `.txt`。
- **伴生解析**：预览或转换场景脚本时自动查找同名 `.001` 消息表（封包内兄弟条目或同目录文件），把 `INST_TEXT` / `INST_OPTION` 引用的对话文本直接追加为注释；缺少消息表仍可输出完整汇编。

### CatSystem2 CatScene 脚本（`.cst`）

- 解包外层 `CatScene` 头（压缩/解压大小）与 zlib 负载后，解析 16 字节内层头、偏移表和字符串表，按条目类型输出 `CMD`（`0x3001` 指令）、`TEXT`（`0x2001` 对话）与 `NAME`（`0x2101` 说话人），忽略空控制条目（`0x0201` / `0x0301`）。
- 按偏移逐条读取首个 NUL 前的文本，兼容中文补丁在较短译文后残留旧日文的情况；字符串编码在 UTF-8 / CP932 / GBK / GB18030 间按内容择优，避免日文半角/全角假名被误判为中文。解包时转换为 `.txt`。
- **脚本回写**：`.cst` 回写的原始模板为可选项——不提供 `--original` 时按 `序号\t类型\t文本` 行独立编码全新的 `CatScene` 容器（始终带 zlib 框架，`--compress` 可选）；提供原始 `.cst` 模板时保留其指令区并仅替换文本条目。

### Majiro 脚本（`.mjo`）

- 支持明文 `MajiroObjV1.000` 与加密 `MajiroObjX1.000`（1024 字节 CRC32 表循环 XOR），解析函数表与字节码区，按完整操作码表反汇编为带偏移、行号与跳转目标的 UTF-8 文本（字符串常量与 `text` 对话直接内联显示）。
- 解码结果同时输出解密后的代码区字节；支持预览与 `--decode-scripts` 导出 `.txt`。

### NScripter / 明文脚本

- `nscript.dat`（全文件 XOR `0x84`）与 `nscript.zat`（XOR `0x6F`）自动去混淆后按 CP932/UTF-8/GBK 输出文本。
- 识别 `.scr` / `.nss` / `.tjs` / `.ks`（KiriKiri 视觉小说脚本）/ `.ast`（Artemis 声明式脚本）/ `.lua` 以及 NekoPack 等引擎的明文 `.bin` 脚本（CP932 / UTF-8 / UTF-16LE BOM），拒绝加密或二进制内容；普通语法脚本无需解密即可输出 `.txt`。

### NeXAS 场景脚本（`.bin`）

- 支持 NeXAS `Script.pac` 内 `.bin` 场景脚本的三种布局：版本 27 字符串池（含扩展头版本字段偏移 8/16/24 与 32 字节包装头）、旧式无头字符串池，以及 BaFor / V.G. NEO 的内联字节码布局。字符串池严格按头部声明的数量读取 NUL 结尾 CP932/GBK 字符串，不误读其后的调试符号区；内联布局按 `u16` 操作码 + `u32` 操作数逐条解析，提取 `0x0B` 指令携带的字符串。
- 输出 `LABEL`（`L_` 开头标签）与 `TEXT` 行；自动识别并保留 `@v` / `@n` / `@t` / `@r` 等游戏内控制码。
- 中文补丁脚本可在游戏目录存在 122,880 字节 `CHS.TBL` 映射表时自动还原，将非 ASCII 字节按大端双字节索引查表转换为 GBK 中文；缺少映射表时仍可正常识别与预览原始文本。

### SoftPal `TEXT.DAT`

- 识别 `$TEXT_LIST__` 头 + 条目数的 SoftPal 文本表，逐条读取 `u32` 文本 ID 与 NUL 结尾 CP932/GBK 字符串，精确校验到文件末尾。
- 输出带 8 位十六进制 ID 的 `TEXT` 行，解包时转换为 `.txt`。

### Propeller MSC 脚本（`.msc`）

- 识别 10 字节头（`u16 0`、`u32 codeStart`、`u32 table1Bytes`）以及紧随其后的 9 字节函数表与第二张表，校验 `codeStart == 0x0A + table1Bytes + 4 + table2Bytes`。
- 首字节为 `0x88` 时整文件 XOR `0x88` 去混淆；从代码区线性扫描 `05 00 00 + u32 lineId + u32 len + bytes` 对话记录，要求行号从 0 顺序递增且长度在界内，输出带偏移的 `TEXT` 行；空脚本可正常解码为 0 条文本。

### Yuka YKS 场景脚本（`.yks`）

- 解析 `YKS001` 48 字节头、token 索引流、16 字节记录表（`op, a, b, c`）与字符串池；`version=1` 时对池区异或 `0xAA`。
- 对每个 `op=5` 字符串向前查找最近的 `op=0` 调用名，`StrOutNWC` 输出 `NAME`，`StrOut` / `StrOutNW` 输出 `TEXT`；无对话调用时回退输出全部字符串字面量。按整文件字符串集合在 UTF-8 / CP932 / GBK / GB18030 间自动判别编码。

### Favorite HCB / BCH 场景脚本（`.hcb` / `.bch`）

- 读取首部 `u32` 元数据偏移与固定指令签名，校验尾部标题、内置函数符号表（`argCount + 长度 + 名称 + NUL`）；同时扫描代码区与符号表后可选的翻译追加段。
- 字符串字面量按 `0x0E + (文本长度+1) + 字节 + NUL` 提取，过滤控制字符与非法多字节序列；按全文件字符串分布自动区分 CP932 日文与 GBK 中文（含中文补丁的 `.bch` / `.hcb`），并将 GBK 脚本中残留的个别 CP932 字符串按假名特征还原。输出带偏移的 `TEXT` 行。

### Siglus Scene 场景脚本（`.ss`）

- 识别从 Siglus `Scene.pck` 解出的 132 字节场景头（33 个小端 `u32` 偏移/数量字段），校验索引表、字符串区、脚本区与可选角色名表的边界；兼容 `str_list_ofs` 位于标签/名称表之后的旧版延迟布局。
- 字符串索引以 UTF-16LE 码元为单位指向字符串池；按索引推导 16 位循环 XOR 密钥（`0x7087 * index`）还原文本，并在整表评分后自动兼容未编码（纯 UTF-16LE）的引擎版本。
- 依据 `namae_list_ofs` / `namae_cnt` 指向的字符串索引将角色名输出为 `NAME`，其余对话、旁白与标识输出为 `TEXT`，每行附带字符串池偏移；支持预览、`--decode-scripts` 与 GUI 自动转标准格式。

### Circus MES 脚本（`.mes`）

- 支持 offset1（版本 `0x7B6B`）与 offset2（版本 `0x9F9A` / `0xA1A1` / `0xA6B4`）布局：解析头部标签表、版本字与完整 token 流，按版本区分 `uint8x2`、`uint8str`、`string`、`encstr`、`uint16x4` 区间并严格校验 token 长度直到文件末尾。
- `encstr` 文本按逐字节 `+0x20` 解密（不加密终止 NUL），`string` 中属于该版本对话/指令操作码集合的条目作为明文提取；统一输出带文件偏移的 `STR` / `ENC` 行；解包时转换为 `.txt`。
- 不匹配的自定义 `.mes` 结构保持跳过，避免误判。

### YU-RIS YSTB 脚本（`.ybn`）

- **V2（版本 `0x107` / `0x122`）**：按头部 `codeSize` / `argsSize` / `argsOffset` 关系校验后，从首条指令行号、参数尺寸与 RVA 高位候选推导 4 字节循环 XOR 密钥，并以完整指令流（含特殊固定 `0xA` 长度指令与尾部零填充）验证；解密代码段与参数段。
- **V5（版本 `0x22B`）**：校验指令索引、参数索引、参数数据与行号表的精确长度关系；从首个参数索引的 `resOffset` 字段取得循环 XOR 密钥并分别解密各段，校验指令 `argCount` 总数与参数索引条目数一致。
- 提取对话操作码（V2 `0x54` / `0x57`，V5 `0x6C`）的 `TEXT`，以及 `es.char.name`、`es.char.name.path.set`、`es.char.name.mark.set`、`es.sel.set`、`es.input.str.set`、`es.tips.def.set`、`es.tips.tx.def.set` 等文本函数字符串参数（标注 `NAME` / `PATH` / `MARK` / `CHOICE` / `INPUT` / `TIPS`）；资源字符串按 `0x4D` 类型头解析并去除外层引号；解包时转换为 `.txt`。

### 音频预览与导出

桌面端播放或暂停音频时，可拖动时间轴跳转到指定位置。内置播放器可解码 MS-ADPCM、IMA-ADPCM、A-law 和 μ-law 压缩的 WAV。预览和“自动转标准格式”导出均按内容识别 OGG（Vorbis）和 WAV。即使扩展名缺失或不匹配，导出时也会使用相应的 `.ogg` 或 `.wav` 扩展名。原样导出保留原文件名。

### 视频条目分类与外部播放

- VFS 对封包条目和宿主文件做扩展名 + 容器魔数识别，将 MP4 / QuickTime / 3GP、MKV / WebM、AVI、WMV / ASF、MPEG-PS / MPEG、MPEG-TS / M2TS、FLV / F4V、AMV、RealMedia、DivX、Bink / Bink 2、CRI USM / Sofdec（`.sfd`）、Entis MEI（`Entis\x1a` + `Moving Entis Image`）、PSP PSMF、PlayStation PSS、GameCube THP、Smacker、FLI/FLC、YUV4MPEG2、IVF、NSV 等标为“视频”。
- `.ts` 仅在检测到连续 MPEG-TS 同步包时判定为视频；`.ogv`/`.ogm` 解析 Ogg 页并仅在 BOS 页含 `0x80 "theora"` 时判定为视频（ShiinaRio `OGV\0` 与 Ogg Vorbis 保持音频）；`.mei` 仅按 Entis 签名判定，不误判 MusicXML MEI；`ftyp` 校验盒子长度并排除 M4A/AVIF/HEIF。
- 双击视频或点击“用外部播放器打开”时，后台流式写入 `%TEMP%\GalForge\video-preview` 的白名单扩展名临时副本再交给系统默认播放器打开，原文件不修改、不转码；切换选择、关闭窗口或失败时自动清理。Entis MEI（`video.entis.mei`）因系统播放器无法直接解码而禁用外部播放按钮，保留识别与原样解包。

### Entis GLS `.mio` 音频

- 解析 `SoundInf` / `Stream` / `SoundStm` 分块后，按 ERISA 位流与 ERINA 自适应 Huffman 解码 16 位 PCM，支持 `LOT_ERI`、`LOT_ERI_MSS`（`0x105` 立体声，含旋转与重叠处理）及无损 8/16 位流，输出标准 WAV，供内置播放与“自动转标准格式”导出。
- 尚未实现的 `Nemesis`（`-16`）变体会返回明确的“不支持变体”错误，不会输出伪音频。

### 归档回封（Repack）

支持将本地目录重新打包为以下 20 种归档格式（写入均采用临时文件原子替换，支持取消并自动清理未完成临时文件）。带密钥参数或已保存方案的格式支持按原密钥方案加密回封：

| 格式 ID | 扩展名 | 支持特性 |
| :--- | :--- | :--- |
| `archive.xp3` | `.xp3` | XP3 v2、原始/zlib 压缩、Adler-32；支持 `xp3_xor_key` / `xp3_cxdec_scheme` 加密回封（不支持 HXV4 索引加密回封） |
| `archive.zip` | `.zip` | Store / Deflate、UTF-8 文件名、CRC-32；支持 `zip_password` PKZIP ZipCrypto 加密 |
| `archive.artemis.pfs` | `.pfs` | v8（默认）/ v6（`--variant`） |
| `archive.bgi.arc` | `.arc` | PackFile v1（默认）/ ARC20（`--variant`） |
| `archive.advhd.arc` | `.arc`, `.ar2` | UTF-16LE 分组（含脚本与 PSP） |
| `archive.catsystem2.int` | `.int` | 明文 KIF；支持 `v_code2` / `kif_seed` Blowfish 加密回封 |
| `archive.nscripter.nsa` | `.nsa` | 原始 NSA |
| `archive.renpy.rpa` | `.rpa` | RPA-3.0（pickle v2） |
| `archive.godot.pck` | `.pck` | GDPC v2 + MD5 |
| `archive.escude.bin` | `.bin` | `ESC-ARC2`（默认 `v2`）/ `ESC-ARC1`（`v1`），支持 `escude_seed` 索引加密 |
| `archive.majiro.arc` | `.arc` | `v2`（默认）/ `v3` / `v1`，Shift-JIS CRC-32 / CRC-64 |
| `archive.softpal.pac` | `.pac` | `PAC ` + `EOF ` 尾标，自动加密 `$` 开头脚本 |
| `archive.yuris.ypf` | `.ypf` | `v500`（默认，64 位偏移）/ `v290`（32 位偏移），可选 zlib 压缩与 `ypf_name_key` 文件名 XOR |
| `archive.yuka.ykc` | `.ykc` | `YKC001` 归档 |
| `archive.liar.xfl` | `.xfl` | `LB\x01\0` 归档（子目录递归封装为嵌套 `.xfl`） |
| `archive.silkys.arc` | `.arc`, `.chs` | 混淆 Shift-JIS 名称、可选 Ai6Win LZSS 压缩 |
| `archive.gamedat.pac2` | `.pak`, `.dat` | `pac2`（默认，32 字节名）/ `pack`（16 字节名） |
| `archive.hunex.hfa` | `.hfa` | `HUNEXGGEFA10` |
| `archive.mages.mpk` | `.mpk` | MPK v2 64 位记录，原始 / zlib（模式 1） |
| `archive.siglus.pck` | `.pck`, `.ovk` | `pck`（默认）/ `ovk`，支持 `siglus_key`（32 位十六进制）LZSS + 双层 XOR 加密回封 |

- **命令行**：`galforge pack --list-formats` 查看可写格式、压缩/加密与变体选项；`galforge pack <input-dir> --output <archive-path> [--format <id>] [--compress|--no-compress] [--variant <name>] [--key k=v] [--scheme-dir <dir>] [--overwrite]` 执行回封。`--scheme-dir` 可指定用于匹配已保存密钥方案的游戏目录名。存在歧义的扩展名（如 `.arc`、`.pck`）必须显式指定 `--format`。
- **桌面端**：点击顶部工具栏 **“打包封包…”** 打开 `RepackDialog`，选择源目录、目标文件、格式、可选变体与压缩开关；支持加密的格式会显示 **加密与密钥方案** 区，可直接选用已保存方案自动带入参数或手动输入密钥。

### 图像回转（Image Conversion）

支持将受支持解码的任意图像（PNG / WebP / BMP / JPEG / TGA 及已有专有图像）重新编码为以下 6 种经典引擎专有图像格式（均使用临时文件原子替换，支持取消并自动清理）：

| 格式 ID | 扩展名 | 多帧 | 支持特性与变体 |
| :--- | :--- | :---: | :--- |
| `image.tlg` | `.tlg` | 否 | `tlg5`（默认）/ `tlg0`（含 `tags` 块保留 `left`/`top` 偏移），可选压缩与 `tlg_xor_key` 单字节 XOR |
| `image.catsystem2.hg3` | `.hg3` | 是 | `std`（默认切片压缩）/ `png`（内嵌 `img_png`），保留画布与偏移 |
| `image.bgi` | `.cbg`, `.bgi` | 否 | `cbg1`（默认，CompressedBG v1）/ `raw` / `raw-delta` |
| `image.advhd.pna` | `.pna` | 是 | `PNAP` 多图层容器，预乘 Alpha PNG 载荷 |
| `image.advhd.wip` | `.wip` | 是 | `WIPF` 24 位多帧平面 BGR + LZSS 压缩 |
| `image.g00` | `.g00` | 是 | `type0`（单帧不透明 24 位 BGR）/ `type2`（多切图 32 位 BGRA） |

- **命令行**：`galforge convert-image --list-formats` 查看编码器列表；`galforge convert-image <input-file|input-dir> --output <output-file|output-dir> [--format <id>] [--variant <name>] [--compress|--no-compress] [--multi-frame] [--offset-x <n>] [--offset-y <n>] [--canvas-width <n>] [--canvas-height <n>] [--key k=v] [--overwrite]` 执行转换或目录批处理/多帧合并。
- **桌面端**：点击顶部工具栏 **“图像回转…”** 打开 `ConvertImageDialog`，支持单文件、目录批处理与多帧合并导出。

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

---

## 已知限制与暂不支持的范围

- 加密或受保护但未提供密钥的归档/媒体（如加密 Godot PCK、魔改加密 Unity/Unreal 归档、缺少 `adx_key` 的加密 ADX 等）会明确返回 `KeyRequired`、`ProtectedResource` 或 `UnsupportedVariant`。
- 已识别但暂未支持解码或播放的子变体：Entis `.mio` `Nemesis`（`-16`）、Entis `.mei` 外部播放（保留识别与原样解包）、Leaf PX 稀疏块 4/8、KID LNK 压缩条目、Aoi 压缩条目（保留原始数据）、HCSystem PACK 加密目录等。
- 归档回封支持上表 20 种归档格式（含部分格式的加密回封与已保存方案带入），暂不支持 XP3 HXV4 索引加密回封及未列出的冷门归档写入器。
- 图像回转支持上表 6 种经典图像格式（`TLG`、`HG-3`、`BGI CBG`、`AdvHD PNA`、`AdvHD WIP`、`Siglus G00`），暂不支持其他专有图像格式重编码。
- 部分极冷门老引擎或单作魔改变体尚未覆盖；如遇无法打开或解码的样本，可按 [SECURITY.md](../SECURITY.md) 说明反馈。
