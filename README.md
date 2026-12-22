# GalForge

开源（MIT）通用 Galgame 资源解包、浏览与立绘合成工具（.NET 10 + Avalonia 12 + SkiaSharp 3）。  
Open-source (MIT) universal visual novel archive explorer, resource extractor, and sprite compositor built with .NET 10, Avalonia 12, and SkiaSharp 3.

> **平台定位 / Target Platform**: Windows 11 x64（主目标）；Windows 10 22H2 x64（兼容目标，需实机测试）。核心库与 CLI 基于 `net10.0`，桌面端基于 `net10.0-windows`。

## 架构与模块 / Solution Layout

- `src/GalForge.Core` — 便携式抽象契约、二进制输入 (`IBinarySource`)、诊断码、资源限制与立绘合成数据模型
- `src/GalForge.Infrastructure` — `RandomAccess` 二进制源、Windows 安全路径校验、原子文件提取、JSON 方案目录、可选外部工具运行器
- `src/GalForge.Engines.Classic` — 经典日系引擎支持（Kirikiri 2/Z `.xp3`/`.tlg`/fgimage、Siglus `.g00`/`.pck`/`.ovk`、Artemis `.pfs`/`.ipt`/`.ast`、BGI `.arc`/`CompressedBG`、AdvHD `.arc`/`.wip`+`.msk`/`.pna`、CatSystem2 `.int`/`.hg3`、clean-room PSB/MDF/`.pimg`）
- `src/GalForge.Engines.Modern` — 现代跨平台引擎支持（Unity `.assets`/`.bundle`、Electron/Tyrano `.asar`、RPG Maker MV/MZ、Ren'Py `.rpa` 安全子集解析、Godot `.pck`）
- `src/GalForge.Studio` — 无头 SkiaSharp 立绘合成核心（图层叠加、智能文件名聚类、项目序列化、批量组合导出、clean-room PSD v1 写入、像素边缘自动对齐）
- `src/GalForge.Application` — 格式注册表、虚拟文件系统 (VFS)、引擎识别器、提取编排与依赖注入注册
- `src/GalForge.Cli` — 命令行工具（`detect` / `list` / `extract` / `compose` / `schemes`）
- `src/GalForge.App` — Avalonia 桌面端（资源浏览、即时预览、立绘合成工作台、方案与密钥、外部工具、诊断日志）

## 快速开始 / Quick Start

```powershell
dotnet restore GalForge.sln
dotnet build GalForge.sln -c Release
dotnet test GalForge.sln -c Release
dotnet run --project src/GalForge.Cli -c Release -- schemes
dotnet run --project src/GalForge.App -c Release
```

发布独立 `win-x64` 目录：

```powershell
dotnet publish src/GalForge.App/GalForge.App.csproj -c Release -r win-x64 --self-contained true -o artifacts/publish-win-x64
```

## 资源状态与安全边界 / Security & Compatibility Policy

- 明确区分：`Supported`、`PartiallySupported`、`ProtectedResource`（需用户提供文档化密钥或方案）、`UnsupportedVariant`、`MalformedData`、`MissingCompanion`、`ResourceLimitExceeded`。
- 不包含任何 DLL 注入、反保护绕过、进程内存抓取、`BinaryFormatter` 或不受限的 `pickle` 反序列化。
- 所有解压目标路径均经过 `SafePathValidator` 校验（拦截越界、盘符/UNC、NTFS ADS、Windows 保留设备名与重解析点逃逸）。
- 仓库内测试仅使用代码生成的合成二进制夹具，不包含任何受版权保护的游戏素材。

## License

MIT — see [LICENSE](LICENSE) and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
