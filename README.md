# WeChat UWP

面向 Windows 10 Mobile 的个人测试客户端，C# 原生 UWP。最低系统版本 10.0.10240.0，编译 SDK 为 10.0.15063.0。应用直接连接微信服务器，无需电脑中转服务。非官方软件，仅供测试。

[安装步骤](INSTALL.md) · [GitHub Releases](https://github.com/Jimmyxiao2009/WeChat-UWP/releases)

![使用合成数据展示群聊、图片和文件气泡、群聊信息](docs/chat-preview.png)

## 聊天

| 操作 | 入口和范围 |
| --- | --- |
| 文字、引用、提醒和撤回 | 点开会话输入。长按气泡或右键可复制、引用、转发。群聊长按头像可提醒成员。自己的消息在两分钟内可请求撤回，以服务端回执为准。双击文字可放大查看。 |
| 图片与文件 | 输入框旁的加号可选图片、文件或表情。发送前核对收件人。标准图转换为 JPEG，也可选原图。点图片可缩放、保存，有原图时可下载。点文件可另存为。单个附件需小于 25 MB，内存或服务端限制可能更低。 |
| 语音与视频 | 点麦克风进入录制页，点开始才申请麦克风。录音 0.5 至 60 秒，可试听、重录或取消。点 SILK 语音播放，再点停止。支持下载和播放设备可解码的普通视频，视频可作为文件发送。 |
| 卡片 | 点开链接、位置、名片、引用、文件、长消息或合并转发。链接显示目标地址，点选后再交给系统。文字转发保留文字，网页转发为 URL。小程序、视频号、支付类等仅预览。 |
| 搜索和翻页 | 放大镜切换分类，输入昵称、备注、微信号或会话名，点“查消息”搜索本机聊天记录。聊天中点加号或详情可限定当前会话。可按图片视频、文件、语音、链接及卡片筛选。结果跳转到原消息，支持前后翻页和回到最新。 |
| 个人资料和群 | 通讯录、聊天标题、头像和“我”均可打开资料。普通微信群显示群成员和群昵称，支持名单搜索。显示优先级依次为好友备注、群昵称、微信昵称。无资料时显示“群成员”。企业互通群仅使用已有资料。 |
| 会话管理 | “详情”里可修改普通好友及已加入微信群的置顶、消息免打扰和折叠。操作前读取最新资料，确认后提交，再次读取核对。资料不完整时停止。置顶和折叠有互斥关系。列表的“收起置顶”只影响本机显示。长按会话可在本机标为已读或未读。 |
| 会话分类 | “聊天”显示个人和普通群，可单独查看公众号、服务号、企业账号、小程序、系统通知、相册账号和待识别账号。通讯录按页加载。 |
| 朋友圈 | 从“发现”进入，支持刷新和翻页，显示文字、分享标题、媒体数量与赞评数。暂不提供发帖、评论或点赞。 |

## 登录、漫游与隐私

- 沿用上游桌面协议设备类型。扫码确认时可能显示 Linux 设备，设备名为 WeChat UWP。额外局域网验证暂不支持。重新启动时先向服务器验证登录状态，收到明确的会话拒绝码 -13 且有续期凭据时才尝试一次自动认证。
- 默认用 Windows 当前用户的数据保护功能将登录状态和近期记录分别加密保存在 LocalCache 中。扫码前可关闭保存。历史快照按账号隔离，包含同步位置、消息正文、联系人摘要、群内显示名、未读、撤回及少量内嵌媒体。最多保留近期 12,000 条，实际还受字节预算限制。草稿仅在当次运行中保留。退出本机或点清除会删除此应用保存的状态和记录。自行另存的文件需自行管理。
- 通常每 6 秒前台同步一次，遇到网络错误会延长重试间隔。支持本机已读和接收其他设备的部分已读状态。无后台推送。通过“我 → 补同步漫游消息”从独立位置分页请求当前服务端能提供的记录，按会话和消息标识去重，不覆盖实时同步位置。无法保证恢复所有历史，过期媒体可能无法下载。
- 发送前请核对收件人。上传、发消息、撤回或设置变更的结果不明确时，请在其他设备上核实。应用不会自动重发。原图和文件可能保留元数据。头像仅通过 HTTPS 从允许的腾讯图像域名加载。聊天文件按上游协议加密，使用 TCP 443 上的 HTTP 媒体接口。仅在可信网络和测试设备上使用。
- 为兼容 10240，应用使用 Portable.BouncyCastle 1.8.5。此版本较旧，仅建议使用隔离的测试环境。不要对外分享二维码、会话文件、聊天记录、授权凭据或私钥。

## 验证范围

- 已在云电脑验证直连握手、二维码、本人扫码、登录恢复、分页同步和普通微信群成员读取。1.0.0.3 更新后也通过了本人资料读取、媒体服务授权和本机加密存储检查。桌面核心测试覆盖消息、协议回执、媒体传输、用户资料、会话设置、搜索、撤回与历史恢复。隔离的 x86 UWP 包额外检查系统数据保护、SILK、静音播放、图片缩放和小屏交互。
- 合成测试使用独立包名、虚构联系人和模拟服务端。未替测试者发送真实聊天、修改微信账号设置或启用麦克风。手机 ARM 10240 实机、实际录音、跨设备媒体双向收发、设置写入、自动续期及朋友圈仍需实测。

## 源码

参考 [agent-wechat 4.18.0](https://github.com/thisnick/agent-wechat/tree/06ecc2f2def6cee634e3f5df248ac4eb4d7bfb31/packages/native-client-rust/crates)。MIT 声明在 [ThirdParty](ThirdParty) 中并随包分发。业务代码用 C# 编写，无需 Rust 工具链。语音使用 [原生桥接](Native) 和 [SILK SDK](ThirdParty/Silk)，许可证随包分发。

| 目录 | 职责 |
| --- | --- |
| [Core](WeChat/Core) | 有界 protobuf、二维码状态机、账号接口、增量游标、联系人与分类、消息和回执、朋友圈 |
| [Protocol](WeChat/Protocol) | MMTLS、公开证书、业务信封、设备和会话、授权续期、加密持久化 |
| [ServerConnection.cs](WeChat/ServerConnection.cs) | 系统代理、HTTP CONNECT、域名限制和网络检查 |
| [MainPage](WeChat/MainPage.xaml.cs) | 小屏界面、扫码、会话、通讯录、朋友圈与返回键 |
| [Features](WeChat/Features) | 搜索、资料、会话折叠、气泡、附件与录音播放界面 |
| [MediaPreview.cs](WeChat/MediaPreview.cs) | 头像和内嵌图片解码、限流与内存缓存 |

## 构建与检查

VS 2017 Build Tools、MSVC 14.16.27023 的 x86 和 ARM 编译器及 UWP 库、UWP 开发工具、SDK 15063、Microsoft.NETCore.UniversalWindowsPlatform 5.4.7。以下示例使用本机 PowerShell。切换 Platform 可生成 x86 版。构建前 [Native/Build.ps1](Native/Build.ps1) 核验 SDK 源码并编译同架构的 WeChatSilk.dll。工具链在其他目录时按本机路径调整脚本参数。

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

已登录的开发模式包可以从“我”检查聊天连接。开发机运行 `Tests\Check-Server.ps1 -Chat` 可检查消息同步、本人资料、媒体服务授权及本机编解码，并在应用临时目录生成结果。报告只包含状态和汇总数，不导出消息正文。
