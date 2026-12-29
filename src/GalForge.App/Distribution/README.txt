GalForge — 通用 Galgame / 视觉小说资源解包、预览与立绘合成工具

目录说明
--------
GalForge.exe      桌面图形界面主程序（双击启动）
galforge-cli.exe  命令行工具（与桌面端共用 runtime\ 运行库）
runtime\          程序本体与内置 .NET 10 运行库（请勿删除或拆分）
data\             内置方案数据与开源许可说明（licenses\LICENSE、THIRD_PARTY_NOTICES.md）

快速开始
--------
1. 解压时请保留完整文件夹结构，双击 GalForge.exe 即可使用，无需额外安装运行环境。
2. 命令行示例（在当前目录打开终端运行）：
   .\galforge-cli.exe --help
   .\galforge-cli.exe detect "D:\Games\Sample" --json
   .\galforge-cli.exe extract "data.xp3" --output "out" --decode-images
   .\galforge-cli.exe pack "unpacked_dir" --output "out.xp3"
   .\galforge-cli.exe compose "sprites_dir" --output "hero.psd" --format psd --rle

用户数据与更新
--------------
- 个人设置、最近记录与自定义密钥方案保存在 %LOCALAPPDATA%\GalForge，更新程序时会自动保留。
- 桌面端启动后会在后台可选检查新版本，并经 SHA-256 校验后原子更新；可在“外部工具 → 应用更新”中关闭。

项目与许可
----------
- 项目主页：https://github.com/yundehuohua/GalForge
- 开源协议：MIT（详见 data\licenses\LICENSE 与 data\licenses\THIRD_PARTY_NOTICES.md）
- 免责声明：本工具仅供个人学习、格式兼容性研究及对本人合法拥有使用权的游戏资源进行备份与分析；不包含也不分发任何受版权保护的游戏资源或商业密钥。请遵守适用法律法规及相关软件许可协议。
