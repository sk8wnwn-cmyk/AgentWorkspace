<p align="center">
  <img src="packaging/assets/icon.png" width="92" alt="Agent Workspace 标志">
</p>

<h1 align="center">Agent Workspace</h1>

<p align="center">
  <strong>让一个 AI 写方案，另一个写代码，再请第三个审查。全程在同一个群聊里完成。</strong>
</p>

<p align="center">
  <a href="https://github.com/sk8wnwn-cmyk/AgentWorkspace/releases/download/v0.3.6/AgentWorkspace-0.3.6-Setup.exe"><strong>下载 Windows 安装包 ↓</strong></a>
  &nbsp; · &nbsp; <a href="https://github.com/sk8wnwn-cmyk/AgentWorkspace/releases/tag/v0.3.6">v0.3.6</a>
  &nbsp; · &nbsp; <a href="#快速上手">快速上手</a>
  &nbsp; · &nbsp; <a href="docs/USER_GUIDE.md">使用手册</a>
  &nbsp; · &nbsp; <a href="LICENSE">Apache-2.0</a>
</p>

<p align="center">Windows 10 / 11 x64 &nbsp; · &nbsp; C# &nbsp; · &nbsp; WPF &nbsp; · &nbsp; .NET 10 &nbsp; · &nbsp; SQLite</p>

![群聊中的实施清单、审查结论和成员权限设置](docs/images/group-chat.png)

<p align="center"><sub>v0.3.6 实机截图 · 内置离线演示，使用固定示例回复</sub></p>

## 从一句需求到一个能打开的文件

Agent Workspace 把你电脑上的 AI 助手接到同一个工作目录。你可以在群里选方案，查看代码将写入哪个文件，拒绝不必要的命令，最后点开交付结果。试试把这段话发进群里。

> 做一个单文件「星夜计数器」。点击星星加一，点重置归零，断网也能打开。先给两套视觉方案，等我选定再写 `index.html`。完成后请另一位助手检查代码，列出验收结果和没能验证的项。

| 席位 | 示例分工 | 你能在群里做什么 |
| --- | --- | --- |
| 主控 · DeepSeek Harness | 梳理目标，把任务交给合适的成员 | 补充需求，设定本轮请求上限 |
| 计划 · WorkBuddy | 提出两套设计和验收条件 | 点「更新方案」要求重做，或选定后点「提交方案」 |
| 执行 · Codex | 在共享目录生成 `index.html` | 开启群聊审批后，先看拟写入的全文，再允许或拒绝 |
| 审查 · Claude Code | 按已选方案核对交付文件 | 核对路径，按需授权只读复审，决定是否继续修改 |

这只是分工示例。多个席位可以使用同一款客户端，也可以各自选择不同的模型、思考强度和操作权限。具体选项取决于本机客户端和登录账号。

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

![首页的创建群聊、添加模型连接和管理智能体入口](docs/images/home.png)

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

在 Windows 上准备 PowerShell 7 和 Python 3.10 或更高版本。先阅读 [HarmonyOS Sans](packaging/font-licenses/HarmonyOS-Sans-License.txt) 和 [MiSans](packaging/font-licenses/MiSans-License.pdf) 的许可条款。以下命令会下载字体和构建工具、编译项目并运行默认测试。

```powershell
python tools/prepare_fonts.py
./tools/bootstrap.ps1 -InstallerTools
./tools/build.ps1 -Locked
./tools/test.ps1
```

想接入新的 Agent？从[智能体接入清单](docs/AGENT_ONBOARDING.md)开始，逐项验证模型发现、权限、审批、用量和中断恢复。反馈问题时请附上版本、客户端和最短复现步骤，先隐去账号、密钥、聊天内容和本机路径。

[构建与打包](docs/DEPLOYMENT.md) · [席位权限与复审机制](docs/PUBLIC_RELEASE.md) · [更新记录](CHANGELOG.md) · [反馈问题](https://github.com/sk8wnwn-cmyk/AgentWorkspace/issues)

## 许可证

项目原创代码采用 [Apache License 2.0](LICENSE)。允许商用、修改和再分发，分发时请遵守许可证中的声明保留和变更标注要求。

第三方组件和资源沿用各自的授权条款，包括[字体](packaging/font-licenses/)、[界面图标](packaging/icon-licenses/)、[Lobe Icons](src/AgentWorkspace.Desktop/Assets/LobeIcons-LICENSE.txt)、[Markdig](packaging/Markdig-LICENSE.txt) 和 [WiX UI](packaging/WIX-UI-LICENSE.txt)。安装版的第三方声明见安装目录中的 `THIRD_PARTY_NOTICES.md` 和 `licenses`。
