# 构建与部署

Agent Workspace 0.3.6 面向 Windows 10/11 x64，采用 .NET 10 和 WPF。安装版自带运行库，用户无需另装 .NET、Python 或 Node.js。某些外部智能体有各自的运行环境要求。

## 从源码构建

在 Windows 使用 PowerShell 7 与 Python 3.10 或更高版本。在解决方案目录执行以下命令。首次构建会下载 SDK、NuGet 依赖和 WiX 工具，需要联网。

字体使用各自的许可协议，请在下载前阅读 [HarmonyOS Sans](../packaging/font-licenses/HarmonyOS-Sans-License.txt) 与 [MiSans](../packaging/font-licenses/MiSans-License.pdf)。公开源码不含字体二进制。准备脚本从厂商下载原包并校验所需四个字体的 SHA-256。已有原包也可用 `python tools/prepare_fonts.py --archives <目录>`，目录中放置 `HarmonyOS-Sans.zip` 和 `MiSans.zip`。

```powershell
python tools/prepare_fonts.py
./tools/bootstrap.ps1 -InstallerTools
./tools/build.ps1 -Locked
./tools/test.ps1
./tools/publish.ps1
./tools/package-setup.ps1
```

版本取自 Directory.Build.props。两个独立进程 AgentWorkspace.exe 和 AgentWorkspace.Worker.exe 位于发布根目录。发布脚本逐一比对同名依赖，只共享哈希完全相同的副本。不要单独移动程序或拆分其依赖。第三方声明见安装目录的 THIRD_PARTY_NOTICES.md 和 licenses。程序内嵌原版鸿蒙黑体和 MiSans，无需单独安装。选择系统默认时使用微软雅黑。

## 安装与数据

在 artifacts/installers 中取得 AgentWorkspace-0.3.6-Setup.exe。安装面向当前 Windows 用户，默认目录为 %LOCALAPPDATA%\Programs\AgentWorkspace。安装程序没有自动清除聊天的功能。应用数据位于 %LOCALAPPDATA%\AgentWorkspace，请在退出程序后备份工作区。凭据只供当前 Windows 帐户使用，跨设备需重新配置。

发布前在隔离数据目录运行后台自检及桌面冒烟测试。源码仓库不要包含安装目录、个人工作区、调试符号、测试数据库或聊天记录。
