# 游毫越案 / currente-calamo

在同一局域网的两台 Windows 电脑间共享一套键鼠。键盘留在电脑 A，用鼠标的硬件按钮切到电脑 B，轻轻移动鼠标，键盘就跟过去了。键鼠都固定接在 A 时，也可以用屏幕边缘或快捷键一起切换。

适用于 Windows 10 / 11 x64。两端直接连接，无需云账号或驱动。日常运行使用普通用户权限。可双向共享纯文本和图片，两项默认关闭，需在两端分别开启。图片默认每张最多 32 MiB，可在「共享剪贴板」中调整。

![游毫越案的切换规则，可设置鼠标移动距离、跨屏方向和快捷键](docs/rules.png)

## 第一次连接

1. 在可信局域网内，两台电脑运行同一版本的 `currente-calamo.exe`。
2. 在 **B** 选择「接收端」，选好本机 IPv4 地址，点「开启接收」。若出现防火墙提示，核对网卡和允许访问的地址，点「一键放行」并确认 Windows 管理员授权。
3. 在 **A** 选择「键盘端」，输入 B 显示的地址和配对码，点「连接接收端」。
4. 在两台电脑上各打开一个空白记事本。按 **Ctrl + Alt + F10** 把键鼠切到 B，输入几个字，再按一次切回 A。

**紧急停止**　按 **Ctrl + Alt + Home**，或右键通知区的游毫越案图标，选择「停止共享」。

换目录后，接收端会按新版程序的实际路径重新检查规则。检查本身无需管理员权限。[使用指南](docs/usage.md)介绍了放行范围、升级、键鼠切换和剪贴板设置。

## 构建与发布

在 Windows 上安装 .NET 10 SDK，进入仓库根目录，在 PowerShell 中运行以下命令。

```powershell
dotnet build currente-calamo.slnx -c Release
dotnet run --project tests/Checks.csproj -c Release -- --preview
.\publish.ps1
```

检查程序使用模拟键鼠、本机 TCP/TLS 回环和离屏界面渲染，预览图写入 `artifacts/previews/`。首次发布可能需要从 NuGet 获取运行时包。

发布脚本生成 `artifacts/publish/win-x64/currente-calamo.exe` 和 `artifacts/publish/currente-calamo-win-x64.zip`。压缩包包含自带 .NET 运行时的单文件程序、使用指南和 `LICENSE`。

## 项目结构

| 目录 | 内容 |
| --- | --- |
| [src/Core](src/Core) | 切换规则、输入路由和共享状态 |
| [src/Network](src/Network) | 配对、消息格式和连接管理 |
| [src/UI](src/UI) | WPF 主窗口、主题、图标和桌面客户端 |
| [src/Windows](src/Windows) | Windows 输入、剪贴板、通知区和会话状态 |
| [tests](tests) | 自动化检查和界面预览 |
| [docs](docs) | 使用指南和截图 |

添加切换方式时，在 [Rules.cs](src/Core/Rules.cs) 定义触发条件和目标，在 [RoutingSession.cs](src/Core/RoutingSession.cs) 处理事件，再在设置页添加相应选项。键盘端决定目标并递增切换序号，接收端发出请求，过期请求会被忽略。

剪贴板允许同步的格式及各自上限集中声明在 [ClipboardFormats.cs](src/Windows/Clipboard/ClipboardFormats.cs)。新增格式时实现 `ClipboardCodec<T>` 并在 `Allowed` 中注册。两端按 MIME 类型取交集，按较小的字节上限传输。新版之间的剪贴板数据使用同一端口上的独立 TLS 连接，键鼠队列有积压时暂停发送下一块。

## 许可证

本项目采用 [MIT + NO CLAUDE License（MITNC-1.0）](LICENSE)。协议模板来自 [the-shop/mitnc](https://github.com/the-shop/mitnc)。授权范围及排除条款见 [LICENSE](LICENSE)。
