# Third-Party Notices

This file tracks third-party managed and native dependencies resolved by `dotnet list package --include-transitive` and verified from NuGet `.nuspec` metadata / upstream repositories.

| Package | Version | SPDX / License | Purpose | Transitive / Notes |
| :--- | :--- | :--- | :--- | :--- |
| Avalonia / Avalonia.Desktop / Themes.Fluent / Skia / Fonts.Inter | 12.2.2 | MIT | Cross-platform desktop UI framework | `GalForge.App` only |
| SkiaSharp / SkiaSharp.NativeAssets.Win32 | 3.119.4 | MIT | 2D rendering, sprite composition, PNG/WebP encoding | `GalForge.Studio`, `GalForge.App` |
| CommunityToolkit.Mvvm | 8.4.0 | MIT | MVVM source generators and commands | `GalForge.App` only |
| AssetsTools.NET | 3.0.6 | MIT | Unity asset & bundle parsing | `GalForge.Engines.Modern` |
| AssetsTools.NET.Texture | 3.0.6 | MIT | Unity Texture2D decoding | `GalForge.Engines.Modern` |
| AssetRipper.TextureDecoder | 2.7.0 | MIT | BCn / compressed Unity texture decoding | Transitive via `AssetsTools.NET.Texture` |
| StbImageSharp | 2.27.13 | Public Domain / MIT | Image decoding helper | Transitive via `AssetsTools.NET.Texture` |
| StbImageWriteSharp | 1.16.7 | Public Domain | Image encoding helper | Transitive via `AssetsTools.NET.Texture` |
| NAudio.Wasapi | 3.4.0 | MIT | Windows WASAPI / MediaFoundation audio playback | `GalForge.App` only |
| Microsoft.Extensions.DependencyInjection | 10.0.0 | MIT | Application DI container | `GalForge.Application` |
| xunit / xunit.runner.visualstudio / Microsoft.NET.Test.Sdk | 2.9.3 / 3.0.2 / 17.13.0 | Apache-2.0 / MIT | Test framework | Dev/test projects only |

Security audit: `dotnet list GalForge.sln package --vulnerable --include-transitive` reported **0** known vulnerable packages at audit time (2026-12-23).

## Explicitly Excluded Dependencies

- **FreeMote** (`CC BY-NC-SA 4.0`): Excluded from GalForge source and binaries. PSB/MDF/`.pimg` support is implemented clean-room under MIT.
- **GARbro `BinaryFormatter` `Formats.dat`**: Rejected due to unsafe deserialization and .NET 10 removal. Replaced by a strictly typed, versioned JSON scheme catalog (`data/schemes.builtin.json`).
- **Python `pickle.loads`**: Never invoked. Ren'Py `.rpa` index parsing uses a clean-room restricted primitive-only VM (`SafePickleReader`).
