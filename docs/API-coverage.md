# WeChat for UWP 1.0.0.6 接口清单

以 [agent-wechat 4.18.0 的 account_scoped.rs](https://github.com/thisnick/agent-wechat/blob/06ecc2f2def6cee634e3f5df248ac4eb4d7bfb31/packages/native-client-rust/crates/wechat-protocol/src/account_scoped.rs) 为固定对照，逐项核对其中的 116 个 `scoped!` 声明。29 个已接、11 个部分接入、3 个只有底层方法、73 个未接。这里数的是上游方法，含多个指向同一接口的封装。不能把比例当作整个微信的完成度。

- **已接**表示应用已调用对应业务，结果经过解析或回执检查。真实账号上的写入和 ARM 真机体验仍待验证。
- **部分**表示只接了部分场景，或业务结果可用但没有独立的原始数据接口。**仅底层**表示有实现，界面尚未调用。
- **未接**表示缺少对应网络操作。即使能显示一张卡片，也不代表可以完成那项业务。
- 代码列使用文件名，分别位于 [Core](../WeChat/Core)、[Protocol](../WeChat/Protocol)、[Features](../WeChat/Features) 和 [应用目录](../WeChat)。可用 [检查脚本](../Tests/Check-ApiCoverage.ps1) 对照同一份上游源码，检查是否重列或漏列。状态由人工按调用路径核对。

## 先看聊天场景

1. 多选图片按顺序逐张发。原生视频发送、媒体组、带引用的语音或表情、批量撤回、语音转文字和翻译仍有缺口。
2. 普通群聊已有成员昵称、群内搜索、提醒成员、会话置顶、免打扰和折叠。群消息置顶、建群、加减成员、群公告和群二维码仍未接。
3. 联系人已有资料、备注、星标、黑名单与朋友权限。搜索微信用户、好友申请、删除好友、标签和企业通讯录缺失。
4. 朋友圈可查看与互动，不能发动态。微信收藏、公众号菜单、小程序、视频号、语音视频通话和转账红包操作仍未接。

## 116 个上游声明

| 进度 | 在本版能做什么、还有什么限制 | 上游方法 | C# 相关代码 |
| --- | --- | --- | --- |
| 已接 | 时间线、个人相册、动态详情、点赞、评论与回复 | `moments_timeline`、`moments_user_page`、`moments_object_detail`、`moments_comment` | AccountClient / Moments / MomentActions |
| 未接 | 置顶相册、动态增量通知、发朋友圈、置顶列表和专用 CDN 路由。普通配图和可用视频用现有媒体地址读取。 | `moments_user_page_with_pinned`、`moments_sync`、`moments_post`、`moments_pin`、`moments_pinned`、`moments_cdn_routes` | Moments / MomentMedia |
| 部分 | 取消赞、删除自己的评论。不能删除整条动态。 | `moments_object_op` | MomentActions |
| 已接 | 前台轮询、恢复会话和漫游补同步，后台只取有限增量。 | `sync`、`sync_scene` | AccountClient / HistorySync / BackgroundSync |
| 仅底层 | 有心跳请求和解析，界面采用轮询。 | `heartbeat` | AccountClient |
| 未接 | 在线搜人、申请、接受与删除好友。当前搜索查本机记录。 | `search_contact`、`send_contact_request`、`accept_contact_request`、`remove_contact` | Search / Contacts |
| 部分 | 仅允许已知会话设置、备注与朋友权限等指定操作。 | `contact_rpc_raw` | FriendSettings / ChatSettings |
| 已接 | 普通联系人、群成员详情、初始联系人列表。 | `lookup_contacts`、`lookup_room`、`init_contacts` | AccountClient / Contacts |
| 部分 | 解析同一请求的业务结果。没有单独暴露原始响应和回执对象。 | `lookup_contacts_receipt`、`lookup_contacts_raw`、`lookup_room_receipt`、`lookup_room_raw`、`init_contacts_receipt` | AccountClient / Contacts |
| 未接 | 企业联系人专用查询。现有 OpenIM 会话可分类。 | `lookup_openim_contact`、`lookup_openim_contact_raw` | PeerKind |
| 未接 | 没有批量头像接口。头像通过已验证的资料地址加载。 | `download_avatars` | MediaPreview |
| 已接 | 语音和附件分片、常规媒体服务授权。 | `download_voice_chunk`、`download_app_attach_chunk`、`cdn_config` | VoiceMessages / MediaMessages |
| 未接 | 大文件专用路由和上传占位。当前单文件小于 25 MB。 | `large_cdn_config`、`reserve_file_upload` | Cdn / MediaMessages |
| 未接 | 视频号票据、页面和专用媒体。视频号卡片仅展示可解析内容。 | `channels_ticket`、`channels_page`、`channels_media` | Cards |
| 未接 | 群清单、群资料、二维码、群消息置顶、建群、成员和公告管理。会话置顶已有独立实现。 | `group_inventory`、`group_detail_raw`、`group_qr_code_raw`、`group_pin_change_raw`、`group_mutation_raw` | AccountClient / ChatSettings / SystemNotices |
| 已接 | 读取本人资料。 | `own_profile_raw` | ChatSettings / Profile |
| 未接 | 修改本人资料、上传头像、个人二维码。 | `own_profile_oplog_raw`、`upload_own_avatar`、`own_qr_code_raw` | Profile |
| 已接 | 请求撤回符合条件的单条消息，处理收到的撤回。 | `recall_message` | Interactions / Mailbox |
| 未接 | 批量撤回、主动拍一拍。已接收并显示部分拍一拍通知。 | `recall_messages`、`send_pat` | SystemNotices |
| 未接 | 转账查询和操作、领红包、拆红包及详情。卡片展示不具备支付能力。 | `query_transfer`、`act_on_transfer`、`receive_red_packet`、`open_red_packet`、`query_red_packet_detail` | Cards |
| 未接 | 服务端定时提醒增删与列表。Windows 新消息提醒使用本地通知。 | `create_message_reminder`、`remove_message_reminder`、`message_reminders` | ShellAlerts |
| 未接 | 微信状态图标、历史、发布和清除。 | `fetch_text_status_icons`、`fetch_text_status_histories`、`publish_text_status`、`clear_text_status` | — |
| 未接 | 文字翻译、语种识别、语音转文字。已有语音录制、编解码和播放。 | `translate_texts`、`detect_text_language`、`check_voice_trans`、`upload_voice_for_trans`、`get_voice_trans_result` | VoiceMessages / VoiceCodec |
| 未接 | 正在输入、Clawbot 专用同步与已读、朋友圈通知已读。 | `sync_typing_tickets`、`clawbot_sync`、`notify_clawbot_read`、`notify_clawbot_mark`、`notify_moment_notices_read` | — |
| 仅底层 | 已实现部分已读和标记操作的请求构造，界面标记只改本机。会接收其他设备的部分已读消息。 | `notify_read_session`、`notify_session_mark` | ReadControl / AccountClient / Navigation |
| 未接 | 微信收藏库、增删、标签、笔记和秒传。与“我的表情”分开。 | `favorites_info`、`favorites_sync_page`、`favorites_batch_get`、`favorites_delete`、`favorites_bind_tags`、`favorites_rename_tags`、`favorites_delete_tags`、`favorites_star`、`favorites_add`、`favorites_touch`、`favorites_edit`、`favorites_check_fast_upload` | — |
| 部分 | 支持选定的应用卡片、附件与引用。不提供通用分享构造或任意源字段写入。 | `send_share`、`send_app_msg_with_source` | Interactions / MediaMessages / Sending |
| 已接 | 引用、普通文件、图片、语音与文字发送。 | `send_quote`、`send_file`、`send_image`、`send_voice`、`send_text` | Interactions / MediaMessages / VoiceMessages / Sending |
| 部分 | 图片支持多选、排序、标准图和原图，逐张确认，未接服务端媒体分组。 | `send_image_with_group`、`send_image_with_options` | PhotoSelection / MediaMessages |
| 未接 | 原生视频消息发送、视频组和带引用的语音。可发视频文件，接收后可下载播放兼容视频。 | `send_video`、`send_video_with_group`、`send_video_with_options`、`send_voice_with_quote` | Attachments / Voice |
| 已接 | 自定义表情分片上传、列表与排序，商店、详情、说明、免费包增删、下载以及表情发送。原始回执在 C# 内部校验。 | `upload_sticker_chunk`、`upload_sticker_chunk_raw`、`custom_stickers_raw`、`mutate_custom_sticker`、`sticker_pack_page_raw`、`sticker_pack_detail_raw`、`sticker_pack_captions_raw`、`set_sticker_pack_membership_raw`、`sticker_pack_acquisition_raw`、`send_sticker_chunk_raw` | StickerRequests / StickerUpdates / StickerArchive / StickerSend |
| 未接 | 直接携带引用发送表情。 | `send_sticker_chunk_with_quote_raw` | StickerSend |
| 未接 | 微信内网页授权、小程序资料和包地址。只显示可解析卡片，普通网页交给系统浏览器。 | `resolve_web_a8key`、`mini_program_info`、`mini_program_package_link` | Cards / Attachments |
| 未接 | 公众号扩展资料、菜单命令和服务通知专用接口。普通会话会按已有资料分类。 | `sync_official_account_attributes`、`click_official_account_menu`、`official_account_notices` | PeerKind / Cards |

## 其他入口与交叉检查

[account_operations.rs](https://github.com/thisnick/agent-wechat/blob/06ecc2f2def6cee634e3f5df248ac4eb4d7bfb31/packages/native-client-rust/crates/wechat-protocol/src/account_operations.rs) 和 [wechat-core](https://github.com/thisnick/agent-wechat/tree/06ecc2f2def6cee634e3f5df248ac4eb4d7bfb31/packages/native-client-rust/crates/wechat-core/src) 还有上表之外的操作。这里补充用户可见项目。

| 场景 | 已覆盖 | 缺口 |
| --- | --- | --- |
| 授权 | 取二维码、轮询、扫码确认后认证、本机保存、明确拒绝时尝试续期。见 QrLogin、Session、RememberedSession。 | 局域网附加验证、远程注销。退出本机只清本机状态。 |
| 联系人与同步 | 联系人独立增量、已读接收、漫游窗口、微信名片发送。见 ContactRecovery、AccountClient、ContactCards。 | 完整历史漫游、联系人标签、主动发送定位、OpenIM 独立流。 |
| 动态与富媒体 | 朋友圈首页、相册、详情、可见互动、常规媒体预览。 | 公众号订阅管理、视频号播放链、完整 WXGF 动画、实时音视频通话。 |
| Windows | 定时和联网恢复触发、系统通知、磁贴与角标。见 Tasks/SyncTask、BackgroundSync、ShellAlerts。 | 没有 WNS 服务端推送，系统决定后台调度。 |

本版代码含 36 个不同的微信 CGI 编号。登录和续期为 502、503、252、763，消息与联系人为 138、518、251、851、8674、182、551、302、681、3990，收发与附件为 522、594、379、110、127、128、221、222、175，表情管理为 697、698、703、411、412、413、423、521，朋友圈为 210、211、212、213、218。这里包含尚未被界面调用的底层请求。CDN 路径、头像地址和 Windows 本地服务单独处理。

## 核实方法

- [核心测试](../Tests) 使用固定响应和模拟传输，检查消息、附件、表情、背景增量、边界条件和错误处理。模拟写入不能代替真实跨设备确认。
- [开发模式检查](../Tests/Check-Server.ps1) 的 `-Chat -Stickers -Moments -Background` 检查真实只读接口，结果仅保留固定状态或汇总数。它不执行上传、增删、发送、评论或开启系统后台权限。
- [独立 UWP 测试](../Tests/Run-Uwp.ps1) 在单独包身份下用模拟消息验证后台任务、加密暂存、前台合并和小屏交互。加 `-WaitForTimer` 可在前台进程退出后继续等候真实系统定时调度。
