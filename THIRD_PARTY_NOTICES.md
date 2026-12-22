# Third-Party Notices

This file tracks third-party managed and native dependencies resolved by `dotnet list package --include-transitive` and verified in the published `win-x64` output (`artifacts/publish-win-x64/`).

| Package | Version | SPDX / License | Purpose | Notes |
| :--- | :--- | :--- | :--- | :--- |
| Avalonia / Avalonia.Desktop / Themes.Fluent / Skia / Fonts.Inter | 12.2.2 | MIT | Cross-platform desktop UI framework | `GalForge.App` only |
| Avalonia.Angle.Windows.Natives | 2.1.27548.20260419 | BSD-3-Clause (ANGLE) | Windows OpenGL/ANGLE native runtime (`av_libglesv2.dll`) | Transitive via `Avalonia.Win32` |
| HarfBuzzSharp | 8.3.1.3 | MIT | Text shaping (`HarfBuzzSharp.dll`, `libHarfBuzzSharp.dll`) | Transitive via `Avalonia.HarfBuzz` |
| MicroCom.Runtime | 0.11.7 | MIT | Lightweight COM interop runtime | Transitive via `Avalonia.MicroCom` |
| Tmds.DBus.Protocol | 0.94.1 | MIT | DBus protocol library (present in Avalonia.Desktop closure) | Transitive via `Avalonia.FreeDesktop` |
| SkiaSharp / SkiaSharp.NativeAssets.Win32 | 3.119.4 | MIT | 2D rendering, sprite composition, PNG/WebP encoding | `GalForge.Studio`, `GalForge.App` |
| CommunityToolkit.Mvvm | 8.4.0 | MIT | MVVM source generators and commands | `GalForge.App` only |
| AssetsTools.NET | 3.0.6 | MIT | Unity asset & bundle parsing | `GalForge.Engines.Modern` |
| AssetsTools.NET.Texture | 3.0.6 | MIT | Unity Texture2D decoding | `GalForge.Engines.Modern` |
| AssetRipper.TextureDecoder | 2.7.0 | MIT | BCn / compressed Unity texture decoding | Transitive via `AssetsTools.NET.Texture` |
| StbImageSharp | 2.27.13 | Public Domain / MIT | Image decoding helper | Transitive via `AssetsTools.NET.Texture` |
| StbImageWriteSharp | 1.16.7 | Public Domain | Image encoding helper | Transitive via `AssetsTools.NET.Texture` |
| NAudio.Wasapi | 3.4.0 | MIT | Windows WASAPI / MediaFoundation audio playback | `GalForge.App` only |
| NAudio.Core | 3.4.0 | MIT | Core audio abstractions (`NAudio.Core.dll`) | Transitive via `NAudio.Wasapi` |
| NVorbis | 0.10.5 | MIT | Pure-C# Ogg Vorbis decoding for playback and WAV export (`https://github.com/NVorbis/NVorbis`) | `GalForge.App` only |
| Microsoft.Extensions.DependencyInjection | 10.0.0 | MIT | Application DI container | `GalForge.Application` |
| xunit / xunit.runner.visualstudio / Microsoft.NET.Test.Sdk | 2.9.3 / 3.0.2 / 17.13.0 | Apache-2.0 / MIT | Test framework | Dev/test projects only |

Security audit: `dotnet list GalForge.sln package --vulnerable --include-transitive` reported **0** known vulnerable packages at audit time (2026-12-23).

## Explicitly Excluded Dependencies

- **FreeMote** (`CC BY-NC-SA 4.0`): Excluded from GalForge source and binaries. PSB/MDF/`.pimg` support is implemented clean-room under MIT.
- **GARbro `BinaryFormatter` `Formats.dat`**: Rejected due to unsafe deserialization and .NET 10 removal. Replaced by a strictly typed, versioned JSON scheme catalog (`data/schemes.builtin.json`).
- **Python `pickle.loads`**: Never invoked. Ren'Py `.rpa` index parsing uses a clean-room restricted primitive-only VM (`SafePickleReader`).
