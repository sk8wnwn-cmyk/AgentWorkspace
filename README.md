<p align="center">
  <img width="100%" src="docs/images/hero.svg" alt="Agent Workspace · Windows 多智能体群聊工作区 · 一个群聊，从方案到交付。">
</p>

<p align="center">
  <a href="https://github.com/sk8wnwn-cmyk/AgentWorkspace/releases/download/v0.3.6/AgentWorkspace-0.3.6-Setup.exe"><img src="docs/images/download.svg" width="176" alt="下载 Windows x64 安装包 v0.3.6"></a>
  &nbsp;
  <a href="#快速上手"><img src="docs/images/start.svg" width="126" alt="快速上手"></a>
</p>

<p align="center">
  <a href="https://github.com/sk8wnwn-cmyk/AgentWorkspace/releases/tag/v0.3.6">发行说明</a>
  &nbsp; · &nbsp; <a href="docs/USER_GUIDE.md">使用手册</a>
  &nbsp; · &nbsp; <a href="#接入哪些助手">接入列表</a>
  &nbsp; · &nbsp; <a href="#反馈与建议">提建议</a>
</p>

<p align="center"><strong>Agent Workspace</strong> 把 AI 助手拉进同一个群。你选方案，它们写代码、做审查。</p>

![星夜计数器群聊中的四个席位，右侧展示群成员与主控参数](docs/images/group-chat.png)

<p align="center"><sub>Windows 实机 · 四款客户端，按席位分配模型和权限</sub></p>

## 反馈与建议

> **v0.3.6 还在打磨中。** 这个版本还有一些 Bug，界面的布局、配色和动效也有不少改进空间。如果你遇到了问题，或者觉得哪一处不好看、不顺手，欢迎直接告诉我。哪怕只是一张截图，圈出让你困惑的地方，也能帮我改进下一版。

[报告 Bug ↗][bug]　·　[提 UI 建议 ↗][design]　·　[查看大家的反馈](https://github.com/sk8wnwn-cmyk/AgentWorkspace/issues)

公开反馈前请遮住截图里的账号、密钥、私人对话和本机路径。

## 试着做一个星夜计数器

上图展示的是任务发送前的群聊。建好群后，你可以把这段需求直接发给它们。

> 做一个单文件「星夜计数器」。点击星星加一，点重置归零，断网也能打开。先给两套视觉方案，等我选定再写 `index.html`。完成后请另一位助手检查代码，列出验收结果和没能验证的项。

| 席位 | 示例分工 | 你能在群里做什么 |
| --- | --- | --- |
| 主控 · DeepSeek Harness | 梳理目标，把任务交给合适的成员 | 补充需求，设定本轮请求上限 |
| 计划 · WorkBuddy | 提出两套设计和验收条件 | 点「更新方案」要求重做，或选定后点「提交方案」 |
| 执行 · Codex | 在共享目录生成 `index.html` | 开启群聊审批后，先看拟写入的全文，再允许或拒绝 |
| 审查 · Claude Code Haha | 按已选方案核对交付文件 | 核对路径，按需授权只读复审，决定是否继续修改 |

同一款客户端可以担任多个席位。每个席位都能单独设置模型和操作权限，部分客户端还支持调整思考强度。具体选项取决于本机安装情况和登录账号。

## 快速上手

1. 下载 [v0.3.6 安装包](https://github.com/sk8wnwn-cmyk/AgentWorkspace/releases/download/v0.3.6/AgentWorkspace-0.3.6-Setup.exe)，安装版自带 .NET 运行库。当前安装包未签名，运行前可对照 [SHA-256 校验清单](https://github.com/sk8wnwn-cmyk/AgentWorkspace/releases/download/v0.3.6/SHA256SUMS.txt) 检查下载文件。
2. 在原客户端登录，打开「设置 → 执行与限额」，点击**检测并更新 Agent**。使用应用内模型时，直接在首页点「添加模型连接」。
3. **创建群聊**，选择一个空目录作为共享工作区。为主控、计划、执行和审查选择引擎。初次使用时，建议给执行席开启群聊审批，给审查席设置只读权限。
4. 把上面的需求粘贴到输入框，点击**发起任务**。确认方案后，跟随群里的审批请求完成操作。点「交付」查看本轮文件。

<details>
<summary><strong>还没配好模型？先跑一次离线演示</strong></summary>

按默认路径安装后，在 PowerShell 里运行下面两行。程序会在临时目录创建单独的演示工作区，展示一轮固定的规划、执行与审查流程。离线演示无需模型密钥，不调用真实模型或执行真实工具。

```powershell
$demo = Join-Path $env:TEMP ("AgentWorkspace-Demo-" + [guid]::NewGuid().ToString("N"))
& "$env:LOCALAPPDATA\Programs\AgentWorkspace\AgentWorkspace.exe" --data $demo --demo-run --page chat
```

演示数据保留在 `$demo` 指向的目录，正式群聊与它分开保存。

</details>

<details>
<summary><strong>查看首页和工作区入口</strong></summary>

![群聊创建后的首页、工作区设置与流光背景](docs/images/home.png)

</details>

## 接入哪些助手

| 接入方式 | 客户端 | 开始前 |
| --- | --- | --- |
| 本机 Agent | DeepSeek Harness、Codex | 检查本机命令行和账号。DeepSeek Harness 通过 ACP 转发客户端发出的审批请求 |
| 本机命令行 | Claude Code、Claude Code Haha、DevEco Code、OpenCode | 先在对应客户端启用模型来源，刷新后核对具体模型 ID |
| CodeBuddy 命令行组件 | WorkBuddy、WorkBuddy AI | 准备本机 Node.js，在对应的 CLI 登录，两套配置各自独立 |
| 应用内连接 | 配置的模型服务或本地模型 | 在「模型连接」中设置服务，再为席位选模型 |

在「查看模型与来源」里核对当前机器的检测结果。客户端提供用量数据时，可在发言下查看 token 或费用。账号余额、可用模型与实际计费以服务商为准。

## 文件和权限

- **审批由谁处理？** 选「群聊审批」时，在群里核对工具请求。选「客户端原生权限」时，操作遵循原客户端规则，有些非交互调用会直接拒绝需要弹窗确认的操作。
- **审查席能看到什么？** 初审先收到相对路径、大小和 SHA-256。原生客户端沿用已有读取权限。需要单独复审时，选中文件后点「授权只读并复审」，允许审查席按需读取一次指定文件。
- **任务中断了怎么办？** 点「继续」前可先检查交付目录。结果未知的外部写操作不会自动重放。已写入的文件可以按哈希核对。[查看恢复流程](docs/USER_GUIDE.md#外部任务中断后继续)

> [!IMPORTANT]
> 群聊和设置保存在本机。使用外部服务时，提示词、获准读取的文件内容和工具输出可能发送给对应服务。命令以当前 Windows 用户的权限运行，可能影响共享目录以外的文件。请先核对程序、参数和目标路径。

## 从源码构建

项目使用 C#、WPF、.NET 10 和 SQLite。请在 Windows 上准备 PowerShell 7 和 Python 3.10 或更高版本。先阅读 [HarmonyOS Sans](packaging/font-licenses/HarmonyOS-Sans-License.txt) 和 [MiSans](packaging/font-licenses/MiSans-License.pdf) 的许可条款。以下命令会下载字体和构建工具、编译项目并运行默认测试。

```powershell
python tools/prepare_fonts.py
./tools/bootstrap.ps1 -InstallerTools
./tools/build.ps1 -Locked
./tools/test.ps1
```

想接入新的 Agent？从[智能体接入清单](docs/AGENT_ONBOARDING.md)开始，逐项验证模型发现、权限、审批、用量和中断恢复。

[构建与打包](docs/DEPLOYMENT.md) · [席位权限与复审机制](docs/PUBLIC_RELEASE.md) · [更新记录](CHANGELOG.md) · [反馈问题](https://github.com/sk8wnwn-cmyk/AgentWorkspace/issues)

## 许可证

项目原创代码采用 [Apache License 2.0](LICENSE)。允许商用、修改和再分发，分发时请遵守许可证中的声明保留和变更标注要求。

第三方组件和资源沿用各自的授权条款，包括[字体](packaging/font-licenses/)、[界面图标](packaging/icon-licenses/)、[Lobe Icons](src/AgentWorkspace.Desktop/Assets/LobeIcons-LICENSE.txt)、[Markdig](packaging/Markdig-LICENSE.txt) 和 [WiX UI](packaging/WIX-UI-LICENSE.txt)。安装版的第三方声明见安装目录中的 `THIRD_PARTY_NOTICES.md` 和 `licenses`。

[bug]: https://github.com/sk8wnwn-cmyk/AgentWorkspace/issues/new?title=%5BBug%5D%20&body=%23%23%23%20%E9%81%87%E5%88%B0%E4%BA%86%E4%BB%80%E4%B9%88%E9%97%AE%E9%A2%98%0A%0A%0A%23%23%23%20%E6%80%8E%E6%A0%B7%E8%83%BD%E9%87%8D%E7%8E%B0%0A%0A1.%20%0A2.%20%0A%0A%23%23%23%20%E6%9C%9F%E6%9C%9B%E7%BB%93%E6%9E%9C%E5%92%8C%E5%AE%9E%E9%99%85%E7%BB%93%E6%9E%9C%0A%0A%0A%23%23%23%20%E7%8E%AF%E5%A2%83%0A%0A-%20Agent%20Workspace%20%E7%89%88%E6%9C%AC%0A-%20Windows%20%E7%89%88%E6%9C%AC%0A-%20%E7%9B%B8%E5%85%B3%E5%AE%A2%E6%88%B7%E7%AB%AF%E5%92%8C%E6%A8%A1%E5%9E%8B%EF%BC%88%E5%A6%82%E6%9C%89%EF%BC%89%0A%0A%3C!--%20%E6%88%AA%E5%9B%BE%E5%89%8D%E8%AF%B7%E9%81%AE%E4%BD%8F%E8%B4%A6%E5%8F%B7%E3%80%81%E5%AF%86%E9%92%A5%E3%80%81%E7%A7%81%E4%BA%BA%E5%AF%B9%E8%AF%9D%E4%B8%8E%E6%9C%AC%E6%9C%BA%E8%B7%AF%E5%BE%84%E3%80%82%20--%3E
[design]: https://github.com/sk8wnwn-cmyk/AgentWorkspace/issues/new?title=%5BUI%5D%20&body=%23%23%23%20%E5%93%AA%E4%B8%AA%E9%A1%B5%E9%9D%A2%E6%88%96%E6%93%8D%E4%BD%9C%0A%0A%0A%23%23%23%20%E5%93%AA%E9%87%8C%E7%9C%8B%E7%9D%80%E4%B8%8D%E8%88%92%E6%9C%8D%EF%BC%8C%E6%88%96%E8%80%85%E7%94%A8%E8%B5%B7%E6%9D%A5%E4%B8%8D%E9%A1%BA%E6%89%8B%0A%0A%0A%23%23%23%20%E5%B8%8C%E6%9C%9B%E6%80%8E%E6%A0%B7%E6%94%B9%EF%BC%88%E5%8F%AF%E9%80%89%EF%BC%89%0A%0A%0A%23%23%23%20%E6%88%AA%E5%9B%BE%E6%88%96%E5%BD%95%E5%B1%8F%EF%BC%88%E5%8F%AF%E9%80%89%EF%BC%89%0A%0A%E5%8F%AF%E9%99%84%E4%B8%8A%E7%AA%97%E5%8F%A3%E5%A4%A7%E5%B0%8F%E3%80%81%E6%98%BE%E7%A4%BA%E7%BC%A9%E6%94%BE%E6%AF%94%E4%BE%8B%E5%92%8C%E4%B8%BB%E9%A2%98%E3%80%82%0A%0A%3C!--%20%E6%88%AA%E5%9B%BE%E5%89%8D%E8%AF%B7%E9%81%AE%E4%BD%8F%E8%B4%A6%E5%8F%B7%E3%80%81%E5%AF%86%E9%92%A5%E3%80%81%E7%A7%81%E4%BA%BA%E5%AF%B9%E8%AF%9D%E4%B8%8E%E6%9C%AC%E6%9C%BA%E8%B7%AF%E5%BE%84%E3%80%82%20--%3E
