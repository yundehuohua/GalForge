# GalForge

开源（MIT）通用 Galgame 资源解包、浏览与立绘合成工具（.NET 10 + Avalonia 12 + SkiaSharp 3）。  
Open-source (MIT) universal visual novel archive explorer, resource extractor, and sprite compositor built with .NET 10, Avalonia 12, and SkiaSharp 3.

> **平台定位 / Target Platform**: Windows 11 x64（主目标）；Windows 10 22H2 x64（兼容目标，需实机测试）。核心库与 CLI 基于 `net10.0`，桌面端基于 `net10.0-windows`。

## 已实现格式与能力矩阵 / Implemented Capabilities

### 经典日系引擎（`GalForge.Engines.Classic`，详见 [FORMATS.md](src/GalForge.Engines.Classic/FORMATS.md)）
| 引擎 | 归档格式 | 图像解码 | 立绘元数据 | 参数 / 备注 |
| :--- | :--- | :--- | :--- | :--- |
| Kirikiri 2 / Z | `.xp3`（v1 / v2、zlib/raw、多段、`hnfn`） | `.tlg`（TLG0 标签 / TLG5 / TLG6） | `.txt` / `.sinfo` / `.json` / `.pbd` | 支持 `xp3_xor_key` 与预计算 `xp3_cxdec_scheme` JSON |
| SiglusEngine / RealLive | `.pck` / `.ovk` | `.g00`（Type 0/1/2 多切图） | `G00` 切图坐标 | 支持显式 16 字节 `siglus_key` XOR 层 |
| Artemis | `.pfs`（v2 / v6 / v8 SHA-1） | - | `.ipt` / `.ast` | 标准 v8 索引 SHA-1 掩码 |
| BGI / Ethornell | `.arc`（PackFile / BURIKO ARC20） | 原始 / 无损 CompressedBG | - | 保留内部载荷压缩 |
| AdvHD / WillPlus | `.arc`（WillPlus 分组 / UTF-16LE） | `.wip`（+`.msk` 伴随融合）/ `.pna` | `PNA` 多层偏移 | 非交错 RGB8/RGBA8 PNG |
| CatSystem2 | `.int`（`KIF\0` 明文 / Blowfish） | `.hg3`（zlib / RLE） | `HG-3` 多层偏移 | 支持显式 `v_code2` |
| M2 PSB / E-mote | - | - | `.pimg` / `.psb` / `.mdf`（clean-room MIT） | 无 FreeMote 代码；保留资源引用 |

### 现代跨平台引擎（`GalForge.Engines.Modern`）
| 引擎 | 支持范围 | 备注 |
| :--- | :--- | :--- |
| Unity | `.bundle` / `.unity3d` / `.assets`（`AssetsTools.NET` 3.0.6 MIT） | `Texture2D` / `Sprite` 裁剪转 PNG、`TextAsset`、偏移头诊断 |
| Electron / TyranoScript | `.asar` | 零拷贝切片浏览与解包 |
| RPG Maker MV / MZ | `.rpgmvp`/`.png_`、`.rpgmvo`/`.ogg_`、`.rpgmvm`/`.m4a_` | 自动读取伴随 `System.json` 或显式 `encryptionKey` |
| Ren'Py | `.rpa`（v2.0 / v3.0） | clean-room 受限 VM `SafePickleReader`，拒绝全部可执行/全局操作码 |
| Godot | `.pck`（v1 / v2 / v3 `GDPC`） | 加密目录/条目显式标记为 `ProtectedResource` |

### 无头立绘合成核心（`GalForge.Studio`）
- **SkiaSharp 合成器**：直通 Alpha RGBA8888 精确混合、有符号偏移与画布裁剪、`SourceRect`、7 种混合模式、透明边裁剪、PNG / WebP 编码。
- **智能文件名聚类**：中英文前缀/身体/服装/表情/脸红/配饰自动分组（支持互斥组）。
- **项目 JSON 序列化**：严格版本化 Schema 校验与原子保存。
- **批量差分导出**：预先计算组合数、Windows 大小写冲突检测、有界并发与取消保护。
- **分层 PSD v1 写入器**：clean-room MIT，8-bit RGB 四通道、负坐标图层、Unicode 图层名（`luni`）、显隐/不透明度/混合模式、Raw 与 PackBits RLE 压缩。
- **自动边缘对齐器**：粗到细 Alpha 感知梯度匹配；平淡/透明/重复纹理显式标记为歧义，绝不静默误对齐。

## 解决方案结构 / Solution Layout

- `src/GalForge.Core` — 便携式抽象契约、`IBinarySource`、诊断码、资源限制与立绘数据模型
- `src/GalForge.Infrastructure` — `RandomAccess` 引用计数二进制源（含 >4 GiB 稀疏测试）、`SafePathValidator`、原子提取、JSON 方案目录、可选外部工具运行器
- `src/GalForge.Engines.Classic` / `src/GalForge.Engines.Modern` — 经典与现代引擎实现
- `src/GalForge.Studio` — 无头立绘合成、PSD、批量导出与自动对齐
- `src/GalForge.Application` — `FormatRegistry`、`VirtualFileSystem`、`EngineDetector`、`ExtractionOrchestrator` 与 DI 注册
- `src/GalForge.Cli` — 命令行工具（`schemes` / `detect` / `list` / `extract` / `compose`）
- `src/GalForge.App` — Avalonia 12 桌面端（5 页签：资源解包、立绘合成、密钥与方案、外部工具、诊断日志）

## 快速开始 / Quick Start

```powershell
dotnet restore GalForge.sln
dotnet build GalForge.sln -c Release
dotnet test GalForge.sln -c Release --no-build

# CLI 示例
dotnet run --project src/GalForge.Cli -c Release -- schemes --json
dotnet run --project src/GalForge.Cli -c Release -- detect "D:\Games\Sample" --json
dotnet run --project src/GalForge.Cli -c Release -- extract "data.xp3" --output "out" --decode-images
dotnet run --project src/GalForge.Cli -c Release -- compose "sprites_dir" --output "hero.psd" --format psd --rle
dotnet run --project src/GalForge.Cli -c Release -- compose "sprites_dir" --output "batch_out" --batch

# 启动桌面端
dotnet run --project src/GalForge.App -c Release

# 发布独立 win-x64 目录
dotnet publish src/GalForge.App/GalForge.App.csproj -c Release -r win-x64 --self-contained true -o artifacts/publish-win-x64
```

## 安全与许可边界 / Security & License Policy

- 明确区分：`Supported`、`PartiallySupported`、`ProtectedResource`、`KeyRequired`、`UnsupportedVariant`、`MalformedData`、`MissingCompanion`、`ResourceLimitExceeded`。
- 不包含任何 DLL 注入、进程内存抓取、反保护绕过、`BinaryFormatter` 或不受限的 `pickle` 反序列化。
- 所有解压目标路径经过 `SafePathValidator` 校验（拦截越界、盘符/UNC、NTFS ADS、Windows 保留设备名及重解析点逃逸）。
- 仓库测试仅使用代码生成的合成二进制夹具。

MIT — see [LICENSE](LICENSE) and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
