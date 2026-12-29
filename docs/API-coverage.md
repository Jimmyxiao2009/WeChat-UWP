# WeChat for UWP 1.0.0.7 接口清单

以 [agent-wechat 4.18.0 的 account_scoped.rs](https://github.com/thisnick/agent-wechat/blob/06ecc2f2def6cee634e3f5df248ac4eb4d7bfb31/packages/native-client-rust/crates/wechat-protocol/src/account_scoped.rs) 为固定对照，逐项核对其中的 116 个 `scoped!` 声明。88 个已接、26 个部分接入、2 个仅底层。这里数的是上游方法，含多个指向同一接口的封装。不能把比例当作整个微信的完成度。

- **已接**表示应用已调用对应业务，结果经过解析或回执检查。真实账号上的写入和 ARM 真机体验仍待验证。
- **部分**表示只接了部分场景，或对类型和权限有额外限制。**仅底层**表示有实现，发布包尚不具备调用条件。
- **未接**表示缺少对应网络操作。即使能显示一张卡片，也不代表可以完成那项业务。
- 代码列使用文件名，分别位于 [Core](../WeChat/Core)、[Protocol](../WeChat/Protocol)、[Features](../WeChat/Features) 和 [应用目录](../WeChat)。可用 [检查脚本](../Tests/Check-ApiCoverage.ps1) 对照同一份上游源码，检查是否重列或漏列。状态由人工按调用路径核对。

## 试用入口

- 长按聊天消息可查看当前类型支持的操作。加号菜单新增视频。打开聊天详情后可管理群聊。
- “通讯录”里有“新的朋友”和“群聊”。“我”里有消息提醒、收藏、状态和其他同步选项。“发现”里可发文字朋友圈、查看互动通知。
- 资金相关请求仅做模拟验证。请在官方微信核实账单。预览版不提供转账收退能力。

## 116 个上游声明

| 进度 | 在本版能做什么、还有什么限制 | 上游方法 | C# 相关代码 |
| --- | --- | --- | --- |
| 已接 | 时间线、相册、详情、点赞、评论和回复。 | `moments_timeline`、`moments_user_page`、`moments_object_detail`、`moments_comment` | Moments / MomentActions |
| 已接 | 读取相册内置顶项、单独翻页、置顶和取消、删本人动态或评论、取消赞。 | `moments_user_page_with_pinned`、`moments_pin`、`moments_pinned`、`moments_object_op` | Moments / MomentPublishing / SocialViews |
| 部分 | 手动加载变动与互动通知。通知完整且时间有效时可确认同步已读。 | `moments_sync`、`notify_moment_notices_read` | MomentPublishing / SocialViews |
| 部分 | 仅发布文字，默认仅自己可见。能查询媒体路由，未接动态配图上传。 | `moments_post`、`moments_cdn_routes` | MomentPublishing / CdnRouting / MessageTools |
| 已接 | 前台同步、历史补同步、后台有限增量和手动检查连接时的心跳。 | `sync`、`sync_scene`、`heartbeat` | AccountClient / HistorySync / ChatChecks |
| 已接 | 在线找人、发起申请、接受本机已收到的好友申请、删除普通好友。 | `search_contact`、`send_contact_request`、`accept_contact_request`、`remove_contact` | PeopleOperations / PeopleViews |
| 部分 | 内部仅允许已知的资料和权限写入，不接受任意路径。 | `contact_rpc_raw` | FriendSettings / ChatSettings |
| 已接 | 联系人、群成员、初始通讯录。原始字节仅供业务层校验，回执与解析对象来自同一次请求。 | `lookup_contacts`、`lookup_room`、`init_contacts`、`lookup_contacts_receipt`、`lookup_contacts_raw`、`lookup_room_receipt`、`lookup_room_raw`、`init_contacts_receipt` | AccountClient / Contacts |
| 已接 | 企业互通联系人查询、头像下载。一次可查两个头像，资料页按人取。 | `lookup_openim_contact`、`lookup_openim_contact_raw`、`download_avatars` | PeopleOperations / Profile / PeopleViews |
| 已接 | 语音、附件分片和普通媒体授权。 | `download_voice_chunk`、`download_app_attach_chunk`、`cdn_config` | VoiceMessages / MediaMessages |
| 部分 | 大文件路由、上传占位和分块回执。发送最多 64 MiB，原文件需装入内存，下载仍限 25 MiB。 | `large_cdn_config`、`reserve_file_upload` | CdnRouting / LargeAttachments / Attachments |
| 部分 | 仅支持部分单视频卡片。校验路由、视频标识及媒体域名，限制 25 MiB，无直播。 | `channels_ticket`、`channels_page`、`channels_media` | ChannelPosts / MomentMedia / CardsView |
| 已接 | 普通群清单、公告与置顶详情、二维码、置顶与取消置顶群消息。 | `group_inventory`、`group_detail_raw`、`group_qr_code_raw`、`group_pin_change_raw` | GroupOperations / PeopleOperations / GroupViews |
| 部分 | 建群、邀请、改群名与群昵称、编辑公告。移除成员仅向已确认的群主开放。 | `group_mutation_raw` | GroupOperations / GroupViews |
| 已接 | 读取本人资料、修改昵称、签名、拍一拍后缀、上传头像及查看二维码。 | `own_profile_raw`、`own_profile_oplog_raw`、`upload_own_avatar`、`own_qr_code_raw` | ChatSettings / PeopleOperations / PeopleViews |
| 已接 | 限时撤回自己发出的单条或多条消息、拍一拍。 | `recall_message`、`recall_messages`、`send_pat` | Interactions / ChatOperations / MessageTools |
| 仅底层 | 已写查询、核对金额、收款和退还请求，用模拟签名测试。公开包没有授权签名提供方，无法处理转账。 | `query_transfer`、`act_on_transfer` | PaymentCards / PaymentViews |
| 部分 | 仅支持部分收到的普通红包。手动查状态、确认后拆开、查看领取总数。拒绝身份不符和额外验证。没有自动领取、重试或明细翻页。 | `receive_red_packet`、`open_red_packet`、`query_red_packet_detail` | PaymentCards / PaymentViews |
| 已接 | 消息定时提醒创建、删除和列表。与系统新消息通知分开。 | `create_message_reminder`、`remove_message_reminder`、`message_reminders` | ChatOperations / MessageTools |
| 已接 | 查看状态图标和历史，发表文字状态、结束状态。 | `fetch_text_status_icons`、`fetch_text_status_histories`、`publish_text_status`、`clear_text_status` | TextStatus / SocialViews |
| 已接 | 单条文本翻译、语种识别、语音转文字检查、上传及取结果。 | `translate_texts`、`detect_text_language`、`check_voice_trans`、`upload_voice_for_trans`、`get_voice_trans_result` | ChatOperations / VoiceTranscription / MessageTools |
| 部分 | 可同步输入状态联系人票据，暂不实时收发正在输入。 | `sync_typing_tickets` | OtherStreams / MessageTools |
| 已接 | 手动同步 ClawBot 消息并合入会话，独立于普通消息游标。支持机器人及普通会话的已读与标记。 | `clawbot_sync`、`notify_clawbot_read`、`notify_clawbot_mark`、`notify_read_session`、`notify_session_mark` | OtherStreams / AccountClient / MessageTools |
| 已接 | 收藏空间、同步、批量详情、删除、绑定和管理标签、星标、更新访问状态。 | `favorites_info`、`favorites_sync_page`、`favorites_batch_get`、`favorites_delete`、`favorites_bind_tags`、`favorites_rename_tags`、`favorites_delete_tags`、`favorites_star`、`favorites_touch` | Favorites / FavoriteViews |
| 部分 | 新建文字收藏、收藏聊天文字和命中秒传的图片，编辑纯文字。无富笔记编辑或未命中时的图片上传。 | `favorites_add`、`favorites_edit`、`favorites_check_fast_upload` | FavoriteSave / Favorites / FavoriteViews |
| 部分 | 转发网页为链接卡片。引用支持群提醒等受控来源字段，无任意应用消息构造。 | `send_share`、`send_app_msg_with_source` | Interactions / ComposerActions / Sending |
| 已接 | 引用、普通附件、图片、语音及文字。 | `send_quote`、`send_file`、`send_image`、`send_voice`、`send_text` | Interactions / MediaMessages / VoiceMessages / Sending |
| 已接 | 多选图片、原图、排序、分组和引用。三项起附带同一组标识，每项单独确认回执。 | `send_image_with_group`、`send_image_with_options` | MediaOptions / PhotoSelection / MediaMessages |
| 已接 | 原生 MP4 视频消息、多选与成组、引用发送视频或语音。每个视频小于 25 MiB，需系统能读取缩略图。 | `send_video`、`send_video_with_group`、`send_video_with_options`、`send_voice_with_quote` | MediaOptions / VideoSend / VoiceMessages |
| 已接 | 自定义表情列表、排序和上传，商店与免费合集管理、说明和下载，发送表情及带引用的表情。 | `upload_sticker_chunk`、`upload_sticker_chunk_raw`、`custom_stickers_raw`、`mutate_custom_sticker`、`sticker_pack_page_raw`、`sticker_pack_detail_raw`、`sticker_pack_captions_raw`、`set_sticker_pack_membership_raw`、`sticker_pack_acquisition_raw`、`send_sticker_chunk_raw`、`send_sticker_chunk_with_quote_raw` | StickerRequests / StickerUpdates / StickerArchive / StickerSend |
| 部分 | 限公众号文章链接检查，授权参数不传给浏览器。小程序可查资料和程序包来源域名，不能运行。 | `resolve_web_a8key`、`mini_program_info`、`mini_program_package_link` | ServiceAccounts / ServiceViews |
| 部分 | 公众号资料、部分菜单命令和链接、读取服务通知设置。 | `sync_official_account_attributes`、`click_official_account_menu`、`official_account_notices` | ServiceAccounts / ServiceViews |

## 其他入口与交叉检查

[account_operations.rs](https://github.com/thisnick/agent-wechat/blob/06ecc2f2def6cee634e3f5df248ac4eb4d7bfb31/packages/native-client-rust/crates/wechat-protocol/src/account_operations.rs) 和 [wechat-core](https://github.com/thisnick/agent-wechat/tree/06ecc2f2def6cee634e3f5df248ac4eb4d7bfb31/packages/native-client-rust/crates/wechat-core/src) 还有上表之外的操作。这里补充用户可见项目。

| 场景 | 已覆盖 | 缺口 |
| --- | --- | --- |
| 授权 | 取二维码、轮询、扫码确认后认证、本机保存、明确拒绝时尝试续期。见 QrLogin、Session、RememberedSession。 | 局域网附加验证、远程注销。退出本机只清本机状态。 |
| 联系人与同步 | 联系人独立增量、已读接收、漫游窗口、微信名片发送。见 ContactRecovery、AccountClient、ContactCards。 | 完整历史漫游、联系人标签、主动发送定位、OpenIM 独立流。 |
| 动态与富媒体 | 朋友圈首页、相册、详情、可见互动、常规媒体预览。 | 公众号订阅管理、直播和视频号多媒体、完整 WXGF 动画、实时音视频通话。 |
| Windows | 定时和联网恢复触发、系统通知、磁贴与角标。见 Tasks/SyncTask、BackgroundSync、ShellAlerts。 | 没有 WNS 服务端推送，系统决定后台调度。 |

## 核实方法

- [核心测试](../Tests) 使用固定响应和模拟传输，检查消息、附件、表情、背景增量、边界条件和错误处理。模拟写入不能代替真实跨设备确认。
- [开发模式检查](../Tests/Check-Server.ps1) 的 `-Chat -Stickers -Moments -Background` 检查真实只读接口，结果仅保留固定状态或汇总数。它不执行上传、增删、发送、评论或开启系统后台权限。1.0.0.7 已在 x86 开发机验证心跳、消息与联系人同步、本人资料、媒体授权、收藏空间、提醒列表、状态图标与历史、朋友圈置顶列表、首页和详情、表情及后台读取。读取成功只说明接口能返回可解析结果，未逐条核对真实内容。
- [独立 UWP 测试](../Tests/Run-Uwp.ps1) 在单独包身份下用模拟消息验证后台任务、加密暂存、前台合并和小屏交互。加 `-WaitForTimer` 可在前台进程退出后继续等候真实系统定时调度。
