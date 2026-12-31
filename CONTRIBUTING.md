# 贡献指南

感谢你对 GalForge 的关注！本项目以 [MIT 协议](LICENSE)开源，欢迎提交问题反馈与 Pull Request。

## 环境要求

- [global.json](global.json) 指定的 **.NET 10 SDK**（或兼容的更高 feature band）。
- **桌面端（`src/GalForge.App`，`net10.0-windows`）仅能在 Windows 上构建与运行**；核心库、引擎库、CLI 与相应测试可在 Windows / Linux / macOS 上构建。
- 可选：Python 3 与 MSVC 工具链，仅在需要自行编译 `native/` 下的探针 / 代理组件时使用（参见 `scripts/build-native-probe.ps1` 与 `scripts/build-proxy-dlls.py`）。

## 构建与测试

在仓库根目录运行：

```powershell
dotnet build GalForge.sln -c Release -p:TreatWarningsAsErrors=true
dotnet test GalForge.sln -c Release --no-build
dotnet run --file scripts/CheckPublicTree.cs
```

- 构建必须保持 **0 警告 0 错误**（CI 同样以警告为错误检查）。
- `CheckPublicTree.cs` 检查 Git 跟踪与未忽略的候选文件是否混入私密或生成文件；**提交 PR 前必须运行且结果为 0 need review**。
- 只改动某个项目时，可用 `dotnet test tests/<项目名> -c Release --no-build --filter <测试类名>` 缩小范围。

## 如何添加新格式

按类别找到对应目录，实现接口后在注册处登记，并补充测试：

| 类别 | 接口（`src/GalForge.Core`） | 实现位置 | 注册入口 |
| :--- | :--- | :--- | :--- |
| 归档读取器 | `IArchiveFormat` | `src/GalForge.Engines.Classic`（经典日系）或 `src/GalForge.Engines.Modern`（现代引擎） | `ClassicEngineRegistration` / `ModernEngineRegistration` |
| 归档回封写入器 | `IArchiveWriter` | 同上项目的 `Writers/` 目录 | `ClassicWriterRegistration` / `ModernWriterRegistration` |
| 图像解码器 | `IImageDecoder` | 同上项目（可继承 `ClassicImage` 基类） | `ClassicEngineRegistration` / `ModernEngineRegistration` |
| 图像回转编码器 | `IImageEncoder` | `src/GalForge.Engines.Classic/Encoders/` | `ClassicImageEncoderRegistration` |
| 脚本回写编码器 | `ITextEncoder` | `src/GalForge.Engines.Classic/ScriptEncoders/` | `ClassicScriptEncoderRegistration` |
| 音频解码器 | `IAudioDecoder` | 同归档读取器 | 同归档读取器 |
| 立绘元数据 / 文本 / 骨骼动画 | `ISpriteMetadataReader` / `ITextDecoder` / `ISkeletonAnimationProvider` | `src/GalForge.Engines.Classic` 等 | `ClassicEngineRegistration` |

要点：

- 探针（`Probe`）只允许读取有限文件头（受 `ResourceLimits.MaxProbeBytes` 约束），不得抛未处理异常；无法确认时返回 `FormatProbeResult.NoMatch`。
- 涉及加密时使用 `ProtectionRequirement` 声明所需密钥参数，绝不内置商业密钥。
- 解压路径必须经过 `SafePathValidator`；不要绕过资源限制与取消令牌。
- 测试放在 `tests/GalForge.Engines.Tests`（格式解析，使用自制最小样本字节）、`tests/GalForge.Core.Tests`（契约）或 `tests/GalForge.App.Tests`（桌面端行为）。
- 新格式请同步更新 `docs/FORMATS.md` 的支持矩阵。

## 提交问题与诊断报告

- 使用仓库的 Issue 模板提交问题反馈或格式支持请求。
- 桌面端可生成**脱敏诊断报告**（版本、系统、文件名、文件头前 64 字节与脱敏诊断信息），可直接粘贴到 Issue；粘贴前请再检查一遍内容。
- 安全相关问题请按 [SECURITY.md](SECURITY.md) 私下报告，不要公开上传复现材料。

## 严格规则

1. **绝不提交受版权保护的游戏资源**（封包、图像、音频、脚本等）、商业密钥、内存转储或个人路径。测试样本必须是自行生成的最小构造数据。
2. 贡献的代码与依赖必须与 **MIT 协议兼容**；参考第三方实现时确认其许可并更新 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。
3. 提交 PR 前在仓库根目录运行 `dotnet run --file scripts/CheckPublicTree.cs`，并确认构建与测试全部通过。
4. 不要提交 `artifacts/`、`bin/`、`obj/`、用户数据（`settings.json`、`recent.json`、`schemes.user.json`）等生成或私密文件。
5. 遵循 [.editorconfig](.editorconfig) 的代码风格（4 空格缩进、file-scoped namespace、UTF-8）。