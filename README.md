# WeChat UWP

面向 Windows 10 Mobile 的个人测试客户端，C# 原生 UWP。最低系统版本 10.0.10240.0，编译 SDK 为 10.0.15063.0。应用直接连接微信服务器，无需电脑中转服务。非官方软件，仅供测试。

[安装步骤](INSTALL.md) · [GitHub Releases](https://github.com/Jimmyxiao2009/WeChat-UWP/releases)

## 已实测和待实测

- 云电脑 Windows 10 x86 UWP 调试版已完成真实握手、二维码申请、本人扫码确认、登录、分页同步、单个联系人查询和通讯录分页。挂起后恢复到前台可以继续同步。首次同步有复杂 XML 通知，现已逐条隔离，其他消息仍可入库。
- 本次 ARM 和 x86 的 .NET Native Release 已编译，最低版本仍为 10240。桌面端通过 148 项检查，独立 x86 UWP Debug 和 Release 各通过 170 项检查，另用模拟群聊验证了昵称延迟更新、会话摘要和横滑分页。云电脑已验证从旧开发包升级后恢复登录和真实群成员列表加载。
- 仍需验证 ARM 10240 真机安装、文字双向实发、会话过期后的自动认证、头像和朋友圈。调试时请用文件传输助手。未收到确认的消息请先核实，应用不会自动重发。
- 本版依赖较旧的 Portable.BouncyCastle 1.8.5 以兼容 UWP 10240，用于椭圆曲线密钥交换和签名校验。仅建议在隔离的测试环境使用。Windows 负责 AES-GCM 和本机数据保护。

## 功能

- 用原生 Pivot 在微信、通讯录、发现、我之间切换。点底部放大镜搜索或切换分类，“发现”里打开朋友圈，“我”里可查看登录保存状态并确认退出。
- 打开普通微信群时查询群成员，最近的群聊会分批预加载。按好友备注、群昵称、微信昵称的顺序显示发言人，同一人的群昵称按群隔离。无可用名称时显示“群成员”。无群名时用成员名生成摘要。聊天页点同步可重新获取资料。企业互通群暂时只能使用已有的联系人资料。
- 会话列表显示发言人、消息时间、草稿、置顶与免打扰图标。聊天页按时间间隔分组，浏览旧消息时可点“新消息”回到底部。

- 登录支持扫码、取消、超时、再次申请和账号校验。沿用上游的桌面协议设备类型，手机确认时可能显示 Linux 设备，设备名为 WeChat UWP。若微信要求额外的同局域网验证，当前会停止登录。
- 默认在本机用 Windows 数据保护加密存储登录状态。可在扫码前取消勾选。下次启动先通过同步请求验证会话。明确收到会话拒绝码 -13 且有续期凭据时，尝试一次服务端自动认证。认证不成功时重新扫码。退出本机清除保存状态。聊天记录、联系人和草稿仅在内存中，重启会重新同步。
- 默认“聊天”显示个人和群聊。会话和通讯录都支持分类与搜索，包含公众号、服务号、企业账号、小程序、系统通知、相册账号和待识别。通讯录点“加载更多”取下一页，资料不完整的联系人可打开会话补查。已同步的置顶会话优先展示，免打扰标记区分群与个人。本版只读取这两项状态。
- 前台约每 6 秒同步，支持手动同步。单聊、群聊和文件传输助手支持文字发送。回执需核对目标和客户端 ID。聊天页显示最近 100 条，支持撤回提示、本地已读和其他设备的部分已读操作。无后台推送。
- 头像仅从允许的腾讯图像域名通过 HTTPS 加载，失败时保留文字占位。支持部分内嵌缩略图、链接和引用卡片摘要。暂无原图下载、附件和语音视频传输。
- 朋友圈在点开后读取，支持刷新和翻页，显示文字、分享标题、媒体数量与赞评数。暂不提供发帖、评论或点赞。

## 源码

参考 [agent-wechat 4.18.0](https://github.com/thisnick/agent-wechat/tree/06ecc2f2def6cee634e3f5df248ac4eb4d7bfb31/packages/native-client-rust/crates)。MIT 声明在 [ThirdParty](ThirdParty) 中并随包分发。无需 Rust 工具链或原生 DLL。

| 目录 | 职责 |
| --- | --- |
| [Core](WeChat/Core) | 有界 protobuf、二维码状态机、账号接口、增量游标、联系人与分类、消息和回执、朋友圈 |
| [Protocol](WeChat/Protocol) | MMTLS、公开证书、业务信封、设备和会话、授权续期、加密持久化 |
| [ServerConnection.cs](WeChat/ServerConnection.cs) | 系统代理、HTTP CONNECT、域名限制和网络检查 |
| [MainPage](WeChat/MainPage.xaml.cs) | 小屏界面、扫码、会话、通讯录、朋友圈与返回键 |
| [MediaPreview.cs](WeChat/MediaPreview.cs) | 头像和内嵌图片解码、限流与内存缓存 |

## 构建与检查

VS 2017 Build Tools、UWP 开发工具、SDK 15063、Microsoft.NETCore.UniversalWindowsPlatform 5.4.7。以下示例使用本机 PowerShell。切换 Platform 可生成 x86 版。

```powershell
& 'C:\BT2017\MSBuild\15.0\Bin\MSBuild.exe' .\WeChat.sln /restore /t:Build /p:Configuration=Release /p:Platform=ARM
dotnet run --project .\Tests\WeChat.Core.Tests.csproj -c Release
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\Tests\Run-Uwp.ps1 -Configuration Debug
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\Tests\Run-Uwp.ps1 -Configuration Release
```

[Run-Uwp.ps1](Tests/Run-Uwp.ps1) 在独立包名下运行合成测试，结束后注销。两个 Release 都生成后，可用 [Package.ps1](Tests/Package.ps1) 的 Thumbprint 参数指定本机 CN=WeChatDev 签名证书，输出位于 dist。自签名证书需在测试设备上单独信任。私钥不随包分发。

发布时更新应用版本和 RELEASE.md，提交源码并推送至 main。运行 [Publish.ps1](Tests/Publish.ps1) 并传入 Tag 和 Title，可将两个 ZIP 和 SHA256SUMS.txt 上传至本项目的公开 GitHub Releases。脚本会核对远端提交及三个上传文件的 SHA-256，带有 -preview.N 的标签会发布为预发布版。

已注册 WeChat.Dev 的开发机可运行 [Check-Server.ps1](Tests/Check-Server.ps1)。请在登录页运行。CONNECT 200 表示代理允许隧道，MMTLS verified 表示服务端握手通过。HEAD 返回 405 也代表有响应。使用系统回环代理时可对当前包单独配置回环豁免。请保留系统原有代理配置。

调试版在应用临时目录循环保存最多 180 行请求统计，含操作编号、状态码、字节数、指令类型和解析结果。Release 不记录这些统计。手动网络检测会将连接方式与诊断写入应用 LocalState。不要分享账号凭据、会话文件或二维码。

## 后续计划

1. 真机兼容性与恢复测试，验证前后台切换、续期和断网重连。
2. 完善联系人补全和消息分页，验证设置回写前的冲突检测。
3. 增加媒体下载与发送、语音播放和朋友圈图片预览，再评估互动操作。
