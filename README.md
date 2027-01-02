<div align="center">

<img src="src/GalForge.App/Assets/GalForgeLogo.png" alt="GalForge Logo" width="96" />

# GalForge

**开源（MIT）通用 Galgame / 视觉小说资源解包、预览与立绘合成工具**<br/>
**Open-source (MIT) universal visual novel archive extractor, media viewer, and sprite compositor**

[![CI](https://github.com/yundehuohua/GalForge/actions/workflows/ci.yml/badge.svg)](https://github.com/yundehuohua/GalForge/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/yundehuohua/GalForge)](https://github.com/yundehuohua/GalForge/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](global.json)
[![Platform](https://img.shields.io/badge/Platform-Windows%20x64-0078D6.svg)](#快速开始--quick-start)

[立即下载 v1.4.0（Windows x64）](https://github.com/yundehuohua/GalForge/releases/latest) · [完整格式支持列表与能力矩阵](docs/FORMATS.md) · [贡献指南](CONTRIBUTING.md) · [安全与隐私](SECURITY.md) · [免责声明](#免责声明--disclaimer)

</div>

---

GalForge 是面向 Windows 10/11 x64 的现代化视觉小说资源工具（`.NET 10 + Avalonia 12 + SkiaSharp 3`），旨在替代老旧工具并把**多引擎解包、回封、图像/音频/脚本/骨骼动画预览、立绘差分合成与 PSD 导出**整合到同一个轻量工作台中。

## 核心亮点 / Highlights

- **广泛引擎覆盖与高速探测**：内置 **498 个归档/资源组读取器、313 个图像解码器、66 个音频解码器、27 个立绘/CG 元数据读取器、2 个骨骼动画渲染器、13 个脚本/文本解码器、20 个归档回封写入器、6 个图像回转编码器与 5 个脚本回写编码器**，配合两级魔数/扩展名快派发索引；在 `FormatRegistryDispatchTests` 的 4 样本 512 字节合成文件头微基准中，探针调用量下降约 **73%**、`ProbeAll` 吞吐提升约 **2.60×**（合成微基准数据，非真实游戏目录的普适加速比，实际收益随文件构成与磁盘速度而变化）。
- **归档回封、图像回转与脚本回写闭环**：支持 20 种归档格式回封（含 XP3 / CatSystem2 INT / ZIP / Siglus PCK / Escu:de / YU-RIS 加密回封与已保存方案带入）、6 种经典图像格式回转编码（`TLG` / `HG-3` / `BGI CBG` / `AdvHD PNA` / `AdvHD WIP` / `Siglus G00`），以及 5 类经典脚本回写编码（`Siglus .ss` / `CatSystem2 .cst` / `Escu:de @mess:__` / `BGI` / `NeXAS .bin`），提供 CLI `pack` / `convert-image` / `encode-script` 与桌面端对应弹窗，均支持原子写入与取消清理。
- **社区方案包热导入与脱敏诊断**：支持在不重启、不重新编译的前提下导入声明式社区方案包（`schemes --import-pack` 与桌面端“社区方案包”列表，独立存放在 `scheme-packs/` 且不污染个人 `schemes.user.json`）；支持一键复制不含本机路径的脱敏诊断报告（前 64 字节十六进制 + 探测候选），可直接配合 GitHub Issue 模板反馈问题。
- **开箱即用的现代格式能力**：支持 Kirikiri XP3 HXV4 静态恢复与真实文件名哈希恢复、126 + 82 组内置 XP3 方案 Adler-32 强校验、Siglus 离线密钥求解、BGI `DSC`/`._bp`/`._bsi` 脚本反汇编与 JSON 导出、Entis `.mio` 音频解码与加密 NOA 自动口令验证。
- **资源浏览与查找**　列表和缩略图网格支持多选。按 `Ctrl+Shift+F` 跨目录和封包查找文件名或脚本文本，双击结果跳转。文本预览支持 `Ctrl+F` 和手动切换编码，音频预览支持音量调节、单曲循环和自动连播。
- **内置立绘合成工作台（Studio）**：直通 Alpha RGBA8888 精确混合、自动聚类分组、撤销/重做、自动边缘对齐、批量差分组合导出与 clean-room 分层 PSD（8-bit RGB + Unicode 图层名 + RLE）导出。
- **纯 C# 骨骼动画预览**：内置 MIT 纯托管 Live2D Cubism 3/4/5（`.moc3`）与 Spine 3.x/4.x（`.json`/`.skel`）渲染器，无需闭源第三方 SDK 即可实时播放/拖动时间轴或 CLI 渲染 PNG 帧序列。
- **稳定、快速、安全**：自动逐层识别文件格式、慢盘/外置盘随时可取消、严格 `SafePathValidator` 解压路径防越界校验，零 `BinaryFormatter` / 零不受限 `pickle`。

## 与同类工具定位对比 / Comparison

| 特性 | GalForge | GARbro / GARbro-Mod | KrkrExtract |
| :--- | :--- | :--- | :--- |
| **定位** | 通用多引擎解包 + 预览 + 立绘合成一体化工作台 | 经典日系引擎静态格式与算法方案库 | Kirikiri 专精的运行期内部接口 Hook 提取器 |
| **运行平台与技术栈** | .NET 10 + Avalonia 12 + SkiaSharp 3（无 `BinaryFormatter`） | .NET Framework（WPF） | C++ 原生注入（仅 Kirikiri） |
| **内置立绘合成 / 批量差分 / PSD** | ✅ 内置 Studio 工作台与 CLI | ❌ 仅单图/有限组合预览 | ❌ 不含立绘合成 |
| **现代引擎（Unity / Unreal / Live2D / Spine / Ren'Py / Godot）** | ✅ 原生集成 | ⚠️ 仅局部或不支持 | ❌ 不支持 |
| **Kirikiri XP3 HXV4 静态恢复** | ✅ 支持静态恢复 + 名称哈希恢复 | ⚠️ 依赖社区分支/补丁 | ✅ 强项（运行期内部 Hook） |
| **说明** | 面向日常多引擎一站式浏览、解包与立绘制作 | 历史经典方案覆盖极深（GalForge 多项格式参考其 MIT 实现） | 对极特殊 Kirikiri 私有内部过滤链仍具独特优势 |

---

## 快速开始 / Quick Start

### 1. 直接使用发布包（推荐）

前往 [GitHub Releases](https://github.com/yundehuohua/GalForge/releases/latest) 下载 **`GalForge-v1.4.0-win-x64.zip`**（Windows 10/11 原生双击直接解压）。

解压后**保留整个文件夹结构**，双击 **`GalForge.exe`** 即可使用（已内置 .NET 10 运行时，无需额外安装环境）。

| 发布目录中的项目 | 用途 |
| :--- | :--- |
| `GalForge.exe` | 桌面启动程序 |
| `galforge-cli.exe` | 命令行工具（与桌面端共用 `runtime/`） |
| `README.txt` | 目录与快速使用说明 |
| `runtime/` | 主程序、运行库和依赖文件 |
| `data/` | 随程序分发的默认数据和许可说明 |

- 点击左侧导航栏底部的 **用户数据** 可打开 `%LOCALAPPDATA%\GalForge`。这里的 `settings.json` 保存偏好设置，`recent.json` 保存最近打开记录，`schemes.user.json` 保存个人方案与密钥。更新程序时保留此目录。
- **自动检查更新与自更新**：独立发布的桌面版启动后会在后台通过 `latest.json` 检查 GitHub Releases 新版本（可在“设置 → 更新”或更新弹窗中关闭）。检测到更新时仅从受信任的 GitHub HTTPS 地址下载 `.zip`，强制校验大小、SHA-256 与新版本 `--check-install` 启动自检后再执行可回滚的原子替换；发布维护者可使用 `dotnet run --file scripts/UpdateLatestManifest.cs -- --version <ver> --zip <path>` 生成或更新 `latest.json`。
- **浏览与导出体验**：桌面端打开目录或封包时自动逐个检查当前层可读取文件的格式，包括大文件、未知扩展名和无扩展名资源。不会自动扫描父目录、子目录或嵌套封包内部。底部显示进度，可点击 **取消** 或按 **Esc** 中止。返回已浏览的目录会复用结果，按 **F5** 重新读取。需要跨目录查找引擎特征时，可点击 **全局扫描**。桌面端导出遇到同名文件会询问一次确认；命令行 `extract` 默认保留同名文件并报告冲突（需要覆盖时显式加 `--overwrite`），输出目录位于输入目录下时再次导出会自动跳过该子目录。

#### 批量合成立绘

1. 在资源浏览器中单选立绘元数据文件，点击 **送入立绘合成**。请保留同目录的图层图片。如需一次性导出整包多个角色，可多选立绘元数据后右键选择 **批量合成立绘…**（按角色自动分目录导出并逐个释放缓存）。
2. 在 **属性 → 差分搭配** 中可直接通过下拉框或 `◀`/`▶` 实时切换服装、姿势、表情、脸红等组合（支持随机搭配与一步撤销/重做），或展开各维度 **筛选** 勾选子集批量导出，在 **导出与差分组合** 中查看预计张数、占位符快捷插入、示例文件名，并可配置裁切留白、最大输出尺寸与「PSD 仅导出可见图层」。
3. 点击工具栏的 **合成全部 / 合成所选**，选定目录即可导出 PNG。需要 WebP 时，在 **导出** 菜单中选择 **合成全部差分 (WebP)**。单批最多 5,000 张（可按子集分批导出）。

左侧图层栏支持关键词筛选、`Ctrl+F` 快速定位、「仅看可见图层」、右键 **独显此层** 与重做（`Ctrl+Y` / `Ctrl+Shift+Z`）。批量合成内部会按公共底图前缀复用渲染缓存，加快高清立绘多表情导出。

现已支持 **27 类立绘/CG 差分元数据**与通用同组差分自动拼合：
- **Artemis**：`pos` 坐标 PNG 立绘（自动关联同目录与基础 `.pfs` / 低编号 `.pfs.NNN` 中的表情/眉眼嘴补丁，排除 `/fa/` 头像）、`.ipt`（`diff` / `cut` / `anime_full`）与多角色 `exlist.tbl`。
- **Kirikiri / KAGEX**：`*_info.txt` 与 `.sinfo`（含 `_l`/`_ll` 缩放后缀、`info/` 子目录、`dummy` 占位、直接打开 `.sinfo`、`facegroup`/`fgname`/`fgalias`）及 `.stand` 多姿势入口（含 `0xFE 0xFE` 混淆与带引号 `"filename"=>` 键名）。
- **BGI / Ethornell**　识别 `*_base` 等底图，自动配对同名前缀、同画布的表情图层。大封包最多扫描 16,384 个同级条目，每组最多纳入 512 张差分。
- **主流 Galgame 引擎**：`FAVORITE / FVP`（`NVSG` 多帧表情自动配对同名底图）、`Escu:de`（`.lsf` 分层/混合模式/透明度/state 差分轴）、`MAGES / 5pb.`（`.lay` 切片图集紧裁切与口型/表情联动）、`Entis GLS`（`<layer_set>` XML + ERI `#hot-spot` 偏移）、`QLIE`（`ABMP10..12` 多图容器）、`AdvHD`（`PNA`/`WIP`）、`CatSystem2`（`HG3`/`ATX`）、`ShiinaRio`（`S25` 多帧）、`SiglusEngine`（`G00` type 2）、`KaGuYa`（`ANM`/`PL00`/`PL10`）、`F&C FC01`（`MCA`）、`IKURA/D.O.`（`TAN`）、`LiLiM`（`ABM` 多帧）、`Malie`（`DZI` 多组）。
- **通用格式与自动拼合**：`MNG`、`Adobe PSD` 多层（含 `luni` Unicode 图层名、`lsct` 分组、raw/PackBits RLE）以及资源列表右键 **自动拼合同组立绘/CG差分**（兼容 PNG `oFFs`/`.csv` 偏移与重叠区域聚类）。

Kirikiri 立绘若同时提供 `角色.txt` 和 `角色_info.txt`，只需送入前者。`角色_0.txt` 等缩放版本也会查找共用的组合表。属性栏显示 **按组合表** 时，服装、姿势、表情及随附图层会按表自动搭配，同一组图层的多个别名只导出一次。如果组合表引用的图层名缺失或重名，程序会跳过受影响的搭配并记录诊断，避免把残缺的表情叠到其他立绘上。可用 `{name}_{dress}_{face}.png` 按服装和表情命名。保存项目后，组合规则会随项目保留。

对于 `角色_0.pbd`、`角色_1.pbd` 等立绘，程序会自动查找同目录的 `角色.sinfo`。支持按编号配对表情与嘴型，按服装匹配专属表情、姿势和配件。组合表包含脸红开关时，可用 `{name}_{dress}_{face}_{blush}.png` 区分输出。属性栏显示「按组合表」时，即使在预览中隐藏全部图层，仍会按表生成完整搭配。

有些文件只保存图层坐标，无法还原游戏脚本中的全部搭配限制。可关闭 **自动匹配差分**，仅展开明确的互斥组，其他图层按当前可见状态合成。只需画布上的一张图时，使用 **导出 PNG** 或 **导出 WebP**。

图层列表从上到下按绘制顺序排列，第一项是底层。导入时若没有明确的层序，程序会结合部位名称、分组和图层范围推断底图与表情的前后关系。已保存的项目保留原顺序。若表情被遮挡，右键全身底图选择 **置于底层**，再检查预览并重新导出。

### 2. 从源码构建 / Build from Source

> **平台定位 / Target Platform**：Windows 11 x64（主目标）；Windows 10 22H2 x64（兼容目标）。核心库与 CLI 基于 `net10.0`，桌面端基于 `net10.0-windows`。

在 Windows x64 上安装 [global.json](global.json) 指定的 .NET 10 SDK 或兼容版本，在仓库根目录运行：

```powershell
dotnet restore GalForge.sln
dotnet build GalForge.sln -c Release
dotnet test GalForge.sln -c Release --no-build

# 启动桌面端
dotnet run --project src/GalForge.App -c Release

# 发布独立 win-x64 目录
dotnet publish src/GalForge.App/GalForge.App.csproj -c Release -r win-x64 --self-contained true -o artifacts/publish-win-x64
.\artifacts\publish-win-x64\GalForge.exe
```

> 源码仓库不包含预编译的原生 DLL / EXE（如可选的运行时探针与代理 DLL）；纯源码构建中浏览、预览、常规解包与立绘合成均可完整独立运行。如需从源码编译原生探针/代理组件，参见 `scripts/build-native-probe.ps1` 与 `scripts/build-proxy-dlls.py`。

---

## 支持引擎概览 / Engine Coverage Overview

完整格式矩阵、参数说明、脚本/视频/音频专题与运行时密钥提取细节请查阅 **[完整格式支持列表（docs/FORMATS.md）](docs/FORMATS.md)** 及 **[经典引擎底层说明](src/GalForge.Engines.Classic/FORMATS.md)**。

| 分类 | 代表引擎 / 容器 | 典型附加能力 |
| :--- | :--- | :--- |
| **主流经典日系** | Kirikiri 2/Z (`.xp3`/`.tlg`/HXV4)、SiglusEngine (`.pck`/`.ovk`/`.g00`/`.owp`)、Artemis (`.pfs`)、BGI/Ethornell (`.arc`/CBG/`DSC`/`._bp`/`._bsi`/`bw`)、AdvHD (`.arc`/`.wip`/`.pna`)、CatSystem2 (`.int`/`.hg3`)、Lucifen (`.lpk`/`.elg`)、M2 PSB/E-mote (`.pimg`/`.psb`/`.mdf`) | 离线密钥/方案自动恢复与强校验、无损图像/音频转码、BGI 字节码反汇编、多层立绘坐标读取 |
| **扩充经典日系** | Entis GLS (`NOA`/`ERI`/`MIO`)、rUGP (`.rio`/`.rio.ici`/`CS5i`/`CRip`/`RHA`)、NeXAS (`.pac`)、ShiinaRio (`.war`/`.s25`/`.ogv`)、Majiro (`ARC`/`.rct`)、Eushully (`ALF`/`AGF`/`.XWM`)、Minori (`PAZ`)、QLIE、Malie、CMVS、YU-RIS、Nitroplus、CRIWARE `CPK`、Leaf/Selene `KCAP`/`LAC`、Circus、AliceSoft、NScripter、EVB、XPCK、elf、BlackCyc、uGOS、Banana、Abogado、Cherry、LiveMaker、Macromedia Director/SWF、AIRNovel、Seraphim、Sviu、Slg、ScrPlayer、TopCat、Marble、Aoi、GameSystem、Origin、Parsley、WildBug、Tactics、Illusion 等 | 489 个经典归档读取器、313 个图像解码器（含 `.psd`/`.tga`/`.dds`/`.wcg`/`.mgf`/`.bjr`/`.pict`/`.tim`/`.gal` 与魔数嗅探）、64 个经典音频解码器（含 CRI ADX type 8/9 加密流、HCA type 56、Entis MIO `LOT_ERI_MSS` 与多种经典音频） |
| **现代跨平台引擎** | Unity (`.bundle`/`.unity3d`/`.assets`)、Unreal Engine (`PAK`/IoStore + MIT Kraken)、Electron/TyranoScript (`.asar`)、RPG Maker MV/MZ/XP/VX/Ace、Ren'Py (`.rpa` 受限 VM)、Godot (`.pck`)、ZIP/分卷 ZIP | Texture2D/Sprite 裁剪导出 PNG、流式大 `.assets` 打开、安全 `SafePickleReader` |
| **骨骼动画与视频** | Live2D Cubism 3/4/5 (`.moc3`/`.model3.json`)、Spine 3.x/4.x (`.atlas`/`.json`/`.skel`)、常见与老引擎视频容器（MP4/MKV/AVI/WMV/MPEG-TS/Bink/USM/Entis MEI 等） | 纯 C# 实时骨骼播放/导出序列帧、视频魔数分类与安全临时副本外部播放 |
| **立绘合成工作台** | `GalForge.Studio`（GUI 页签 + CLI `compose`） | 直通 Alpha 合成、智能分组、撤销/重做、自动边缘对齐、批量差分导出、分层 PSD 写入 |
| **归档回封（Repack）** | 20 个写入器：XP3、ZIP、Artemis PFS、BGI ARC、AdvHD ARC、CatSystem2 INT、NScripter NSA、Ren'Py RPA-3.0、Godot PCK v2、Escu:de、Majiro、SoftPal、YU-RIS、Yuka、Liar-soft、Silky's、GAMEDAT、HuneX、MAGES、Siglus | CLI `pack`（含 `--key`/`--scheme-dir` 加密回封）与桌面端“打包封包…”弹窗，支持原子写入与取消清理 |
| **图像回转（Image Conversion）** | 6 个经典图像编码器：`TLG`（`tlg5`/`tlg0`）、`HG-3`（`std`/`png`）、`BGI CBG`、`AdvHD PNA`、`AdvHD WIP`、`Siglus G00` | CLI `convert-image` 与桌面端“图像回转…”弹窗，支持单图、目录批处理与多帧合并 |
| **脚本回写（Script Writeback）** | 5 个经典脚本编码器：`SiglusEngine .ss`、`CatSystem2 .cst`、`Escu:de @mess:__`、`BGI / Ethornell`、`NeXAS .bin` | CLI `encode-script` 与桌面端“脚本回写…”弹窗，支持单文件、目录批处理与模板保留 |

---

## 命令行示例 / CLI Usage

```powershell
# 查看内置方案与格式
dotnet run --project src/GalForge.Cli -c Release -- schemes --json
dotnet run --project src/GalForge.Cli -c Release -- detect "D:\Games\Sample" --json

# 解包并自动解码图像 / 脚本
dotnet run --project src/GalForge.Cli -c Release -- extract "data.xp3" --output "out" --decode-images
dotnet run --project src/GalForge.Cli -c Release -- extract "data010.arc" --output "out" --decode-scripts

# 离线 / 运行时密钥恢复（需显式指定 --exe，offline 模式不启动进程）
dotnet run --project src/GalForge.Cli -c Release -- runtime-key "D:\Games\Sample" --format archive.xp3 --key-name xp3_cxdec_scheme --archive "D:\Games\Sample\data.xp3" --exe "D:\Games\Sample\game.exe" --mode offline --save --json
dotnet run --project src/GalForge.Cli -c Release -- runtime-key "D:\Games\Sample" --format archive.catsystem2.int --key-name v_code2 --archive "D:\Games\Sample\data.int" --exe "D:\Games\Sample\game.exe" --show-secret

# 立绘合成（分层 PSD / 批量差分 / 子集筛选 / 多角色整包队列）
dotnet run --project src/GalForge.Cli -c Release -- compose "sprites_dir" --output "hero.psd" --format psd --rle --visible-only
dotnet run --project src/GalForge.Cli -c Release -- compose "hero.txt" --output "batch_out" --batch --filter "dress=uniform_p1" --template "{name}_{dress}_{face}.png" --trim --trim-padding 4
dotnet run --project src/GalForge.Cli -c Release -- compose "fgimage.xp3" --output "all_chars" --batch-all

# 归档回封与加密回封 / Archive Repack
dotnet run --project src/GalForge.Cli -c Release -- pack --list-formats
dotnet run --project src/GalForge.Cli -c Release -- pack "unpacked_dir" --output "out.xp3" --key xp3_xor_key=0xAB
dotnet run --project src/GalForge.Cli -c Release -- pack "unpacked_dir" --output "data.int" --scheme-dir "D:\Games\Sample"
dotnet run --project src/GalForge.Cli -c Release -- pack "unpacked_dir" --output "data.arc" --format archive.bgi.arc --variant arc20

# 图像回转 / Image Conversion
dotnet run --project src/GalForge.Cli -c Release -- convert-image --list-formats
dotnet run --project src/GalForge.Cli -c Release -- convert-image "hero.png" --output "hero.tlg" --variant tlg0 --offset-x 12 --offset-y 8
dotnet run --project src/GalForge.Cli -c Release -- convert-image "layers_dir" --output "hero.pna" --multi-frame

# 脚本回写 / Script Writeback
dotnet run --project src/GalForge.Cli -c Release -- encode-script --list-formats
dotnet run --project src/GalForge.Cli -c Release -- encode-script "scene.txt" "scene.ss" --format text.siglus.ss --original "orig.ss"
dotnet run --project src/GalForge.Cli -c Release -- encode-script "dialog.txt" "dialog.cst" --format text.catsystem2.cst --encoding gbk --compress

# 社区方案包管理 / Community Scheme Packs
dotnet run --project src/GalForge.Cli -c Release -- schemes --list-packs
dotnet run --project src/GalForge.Cli -c Release -- schemes --import-pack "community-pack.json"
dotnet run --project src/GalForge.Cli -c Release -- schemes --remove-pack "sample-pack"
```

---

## 解决方案结构 / Solution Layout

- `src/GalForge.Core` — 便携式抽象契约、`IBinarySource`、诊断码、资源限制与立绘数据模型
- `src/GalForge.Infrastructure` — `RandomAccess` 引用计数二进制源、`SafePathValidator`、原子提取、JSON 方案目录、可选外部工具运行器
- `src/GalForge.Engines.Classic` / `src/GalForge.Engines.Modern` — 经典与现代引擎实现
- `src/GalForge.Studio` — 无头立绘合成、PSD、批量导出与自动对齐
- `src/GalForge.Application` — `FormatRegistry`、`VirtualFileSystem`、`EngineDetector`、`ExtractionOrchestrator` 与 DI 注册
- `src/GalForge.Cli` — 命令行工具（`schemes` / `detect` / `list` / `extract` / `pack` / `convert-image` / `encode-script` / `runtime-key` / `compose` / `render-anim`，支持 `win-x64` / `linux-x64` / `osx-arm64` 自包含发布）
- `src/GalForge.App` — Avalonia 12 桌面端（5 页签：资源解包、立绘合成、密钥与方案、设置、诊断日志）
- `native/GalForge.Probe` & `native/Proxies` — x64/x86 原生探针与启动前系统 DLL 代理源码（构建脚本见 `scripts/`）
- `docs/FORMATS.md` — 完整格式支持矩阵与技术说明

提交前可在仓库根目录运行 `dotnet run --file scripts/CheckPublicTree.cs` 检查公开候选文件。

---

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
