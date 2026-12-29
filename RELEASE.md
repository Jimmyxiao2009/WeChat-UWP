## WeChat for UWP 1.0.0.7 · Preview 7

Windows 10 Mobile 选 **ARM**，Windows 电脑选 **x86**。最低系统目标为 10.0.10240.0。

| 设备 | 首次安装，含依赖和证书 | 已有依赖和证书，直接升级 |
| --- | --- | --- |
| 手机 | [ARM 完整包](https://github.com/Jimmyxiao2009/WeChat-UWP/releases/download/v1.0.0-preview.7/WeChat-for-UWP-1.0.0.7-ARM.zip) | [ARM APPX](https://github.com/Jimmyxiao2009/WeChat-UWP/releases/download/v1.0.0-preview.7/WeChat-for-UWP-1.0.0.7-ARM.appx) |
| 电脑 | [x86 完整包](https://github.com/Jimmyxiao2009/WeChat-UWP/releases/download/v1.0.0-preview.7/WeChat-for-UWP-1.0.0.7-x86.zip) | [x86 APPX](https://github.com/Jimmyxiao2009/WeChat-UWP/releases/download/v1.0.0-preview.7/WeChat-for-UWP-1.0.0.7-x86.appx) |

首次安装用 ZIP，证书和依赖已安装时可用同架构 APPX 升级。保留原有 WeChat.Dev 包身份和签名，请勿先卸载。升级会关闭应用，请先处理未发送的草稿。核对 SHA256SUMS.txt 和 [安装说明](https://github.com/Jimmyxiao2009/WeChat-UWP/blob/v1.0.0-preview.7/INSTALL.md) 中的证书指纹。

### 新增入口

- **聊天** · 长按消息可按类型翻译、转写、拍一拍、设置提醒、收藏、置顶群消息或批量撤回。翻译和转写会把对应内容提交给微信服务。网页可转为链接卡片。
- **媒体** · 加号菜单支持多选原生 MP4。三张图片或三个视频起附带分组标识。图片、视频、表情和语音可带引用。文件发送上限 64 MiB，接收仍限 25 MiB。网络中断时请先核对占位和最后一条已发消息。
- **通讯录** · 搜索并申请好友、接受申请、删除好友、查看二维码。同步群聊或建群，在详情里管理成员、群名、群昵称、公告和置顶消息。
- **发现与我** · 文字朋友圈、置顶和互动通知，个人状态、头像和资料编辑、收藏与提醒管理。文字动态和状态默认仅自己可见。
- **服务与同步** · 部分公众号菜单、服务通知设置查询、小程序资料和部分视频号卡片。可手动同步已读状态、ClawBot 消息和输入状态联系人。

### 验证与限制

对照固定版本的 [116 项接口清单](https://github.com/Jimmyxiao2009/WeChat-UWP/blob/v1.0.0-preview.7/docs/API-coverage.md)，88 项已接，26 项支持部分场景，2 项转账操作只有底层实现。清单统计代码调用情况，真实服务可能拒绝部分请求。

核心测试通过 1,089 项检查，x86 独立 UWP 的 Debug 和 .NET Native Release 均通过 1,123 项检查。覆盖 320 像素宽布局、模拟收发、错误回执、独立后台任务与本地通知。在 x86 开发机原地升级后验证了登录恢复、消息与联系人同步、收藏空间、提醒列表、状态、朋友圈置顶与详情、在线表情及后台只读同步。尚未在 Windows 10 Mobile 10240 ARM 真机安装。账号写入使用模拟服务测试。暂不支持完整历史恢复、带图动态发布、小程序运行或实时通话。

**资金功能仅用模拟数据测试。** 普通红包需手动查询和逐笔确认，确认拆开会尝试实际领取。公开包没有转账签名能力。请用官方微信处理转账并核实账单，结果不确定时请勿重复操作。
