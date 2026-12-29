# Stanza 当前架构与维护交接

> 最近核对：2026-12-03。本文描述现行职责与维护约束，不保存某次机器路径、分支、HEAD 或脏工作区快照。验证结果统一见 [文档索引](./README.md#最近验证基线)。

## 1. 接手入口

Stanza 是 Windows 11 任务栏上的轻量歌词小组件，基于 SMTC 获取播放上下文，显示同步歌词、逐字卡拉 OK、翻译、封面和播放控制。

- .NET 10 LTS / WPF；WinForms 只用于托盘。目标框架为 `net10.0-windows10.0.22621.0`；`global.json` 限定稳定版 10.0 SDK，不跨主版本滚动。
- 当前优先维护 QQ 音乐主流程；网易云播放策略保留，新增适配暂缓。
- 播放器来源与歌词来源相互独立；QQ 播放器也可以使用网易云或 LRCLIB 的歌词。
- Core / Infrastructure / WPF 宿主通过 `PluginCatalog` 加载 QQ、Generic、网易云、LRCLIB 和用户安装的插件；契约见 [Stanza.Sdk](../Stanza.Sdk/README.md)。宿主继续采用 Microsoft DI + Generic Host、Command / Query + Handler / Context / Workflow，见 [架构实施文档](./ARCHITECTURE.md)。

接手前先看根目录 `AGENTS.md`、本文件和对应专题文档，再检查 `git status --short` 与 diff。不能假设提交已经包含用户工作区中的改动，也不能回退不属于自己的修改。

## 2. 目录与职责

路径相对仓库根，完整规则见根 `AGENTS.md`：

| 位置 | 当前职责 |
| --- | --- |
| `Stanza/Composition/` | Host、显式 DI、命令分发、Dispatcher 适配与窗口工厂 |
| `Stanza/MainWindow*.cs` | 交互、布局、逐字渲染；通过 ICommandBus / INowPlayingQueries 访问业务 |
| `Stanza/Desktop/` | 任务栏枚举/布局、托盘、全屏检测、窗口互操作 |
| `Stanza/Presentation/CoverDecoder.cs` | GDI+ 容错解码、缩放、转 WPF 图像并冻结 |
| `Stanza.Core/Playback/` | 播放状态、请求身份、切歌 FSM、位置与时长规则、来源策略 |
| `Stanza.Core/Lyrics/` | 歌词上下文、加载/缓存流程、统一候选决策、词源与存储契约 |
| `Stanza.Core/Workflows/` | 播放/歌词/封面编排，独立运行循环与应用任务集合 |
| `Stanza.Core/Messaging/` | Command、Handler 与总线接口，不依赖 DI |
| `Stanza.Core/ReadModels/` | 不可变显示快照、投影与 Query |
| `Stanza.Infrastructure/` | SMTC 会话、插件加载与管理、SQLite、设置文件、自启和日志 |

通用 `Services` 层以及 `SmtcSessionService`、`LyricsService`、`LyricsCoordinator`、`AppServices` 已移除。状态分别由 PlaybackContext 和 LyricsContext 唯一拥有；Workflow 不复制第二套状态。Core 使用 net10.0，不引用 Windows UI / WinRT / SQLite / Host / DI。

## 3. 启动与运行链路

1. `App.OnStartup` 保留旧目录迁移、全局异常和单实例保护，然后建立 Generic Host；不使用 StartupUri。
2. 窗口工厂创建主窗口并订阅 Query，启动 Host 后显示。存储初始化失败由 StorageBackend 将三种存储整体降级到内存。
3. PlaybackRuntime 独立驱动 100ms 播放采样和每秒会话刷新。平台观察经 IStateDispatcher 串行应用，网络等待不阻塞后续状态操作。
4. 用户操作经 ICommandBus 到唯一 Handler；播放、歌词、封面结果分别按所属请求身份应用。
5. NowPlayingProjection 发布完整快照。UI ticker 只读位置/歌词，叠加全局与单曲偏移后渲染；软件渲染的 250ms 降频只影响 UI。
6. 关闭先取消窗口请求、停止 UI ticker，再取消并等待命令、查询、恢复、封面等应用任务；Host 停止后关闭主窗口、释放托盘/任务栏、Mutex 并冲刷日志。不在 Dispatcher 上同步等待异步退出。

监听播放器在主窗口创建时应用已保存选择，早于 Host 初始化媒体会话。设置通过 Query 按需枚举实际应用，来源和自动监听白名单通过同一个 `SelectPlaybackSource` 命令应用，预览、保存和取消回滚共用该入口。白名单先限制自动模式候选，再执行系统当前会话优先规则；关闭时不限制，启用但无候选时不监听。固定应用选择不受白名单限制，退出后等待原应用。来源列表按应用标识去重，底层会话对象的替换判断仍使用实际引用。

## 4. 请求身份与歌词一致性

三种身份各有职责，不可互相替代：

1. `MediaRequestIdentity` 的会话 epoch / 元数据序号：拦截旧会话或旧媒体请求回包。
2. 曲目 `Revision`：固定选择窗口打开时的歌曲身份；A → B → A 后，原 A 窗口也不能继续应用。
3. `LyricsContext.Generation`：作废在飞歌词请求，防迟到结果污染显示、状态和手选结果。

`LyricsSelectionContext(LyricsQuery Query, long Revision)` 贯穿候选搜索与应用。搜索开始、返回和应用阶段均需检查上下文，不能在应用时临时读取当前曲目并把旧候选绑定过去。

手选先取消恢复并开启新 generation。同曲自动请求即使晚到，也不能覆盖手选歌词或缓存；失败或取消且当前无歌词时，使用最近的同曲查询恢复自动加载，仍受曲目 key 和 generation 约束。正常切歌后的旧自动请求仍可缓存自己的曲目，但不能回写当前显示。缓存异步写入顺序亦有约束，不能只保护 `_lines` 而漏掉持久化副作用。

选择窗口立即显示加载态、单实例打开；关闭取消等待，失败可重试，成功才关闭。窗口已设 `Topmost` 和主窗口 `Owner`。修改搜索词会取消上一轮搜索、清空列表；修改后的查询不沿用原专辑和时长。搜索与筛选使用新查询，应用、偏移和恢复自动匹配始终使用打开窗口时的原曲上下文。

「恢复本曲自动匹配」移除当前曲目的手选记忆，开启新 generation，并串行删除当前查询的内存/SQLite 自动缓存后重新加载。清除排在已开始的缓存写入之后；同曲旧请求不能回写选择记忆或自动缓存。关闭选择窗口后，已接受的清除继续完成，必要时恢复同曲后台加载。

手选与偏移使用 `LyricsQuery.CorrectionKey`（原曲 `TrackKey` 加非空专辑），专辑变化会更新 revision，补齐时长不会。偏移在 Command Handler 入口校验曲目 revision 和 ±10 秒范围。渲染时叠加全局偏移与单曲偏移，不改变播放器位置；切歌后读取新歌偏移。

## 5. 必须保留的回归约束

这些约束提炼自历史修复，不依赖本地长篇工单：

| 区域 | 不变量 | 优先查看的测试 |
| --- | --- | --- |
| 匹配 | 自动/手动共用 Lyricify 排序；同源偏好不放行版本或歌手冲突，证据不足保留歧义；候选仍可手选 | `LyricsDecisionTests`、`QqCandidateSelectionTests` |
| 时长归属 | 切歌后旧时间线不得作为新歌时长，未知时长传空；首次接入保留有效快照 | `TrackDurationEvidenceTests` |
| 手选过滤 | 异歌始终过滤；勾选只放宽同名版本的歌手；搜索清洗不等于同曲判定 | `MediaInteractionTests`、`QqCandidateSelectionTests` |
| 请求身份 | 旧会话、旧元数据回包不能改变当前曲目；不能只靠歌词 generation | `MediaRequestTests` |
| 封面重试 | 同曲新轮次和清空封面时取消旧读取；不得让旧结果提交适配器去重状态后阻断后续补图 | `CoverWorkflowTests`、`ArchitectureTests` |
| 歌词并发 | 手选优先；失败或取消后可恢复同曲自动加载；迟到请求不得修改新歌显示、状态或选择记忆 | `LyricsGenerationTests`、`LyricsSelectionTests` |
| 缓存 | 记忆候选先查专用缓存；不能把旧普通缓存当成该候选的歌词 | `LyricsSelectionTests`、`SqliteStorageTests` |
| 单曲纠错 | 恢复自动匹配只清本曲绑定及当前查询自动缓存；旧回包不能复活手选；不同专辑可分别纠错，清缓存保留手选和偏移 | `LyricsCorrectionTests`、`ArchitectureTests`、`SqliteStorageTests` |
| 纯音乐 | 解析失败不等于纯音乐；误选纯音乐不持久记忆，避免阻断后续匹配 | `QqMusicMatchingTests`、`LyricsSelectionTests` |
| 位置 | SMTC Position 是 LastUpdatedTime 时刻的快照；位置回退不等于切歌 | `PlaybackSourceTests` |
| 恢复边界 | 恢复不应清掉仍有效的切歌闸门；新歌未确认时不能错误重置墙钟位置 | `PlaybackSourceTests` |
| 切歌计时 | TickCount 的负数、零值与回绕都必须正常计算耗时及最近切歌窗口 | `TrackSwitchStateMachineTests` |
| 恢复 | `Ready` / `Retry` / `Abort` 分开；等待可信元数据后重判歧义，持续不可读保留歧义，取消不回写 | `LyricsRecoveryTests` |
| 超时 | 单源超时应继续后续源；候选查询有总预算，保留已取得结果 | `LyricsProviderChainTests` |
| 设置 | 保存、预览和取消不能静默重置日志级别或丢失其他字段 | `SettingsViewModelTests` |
| 全屏 | 覆盖整块目标显示器才隐藏；系统外壳不算全屏，另一显示器全屏不影响当前卡片 | `FullscreenDetectionTests` |
| 任务栏 | 绑定目标显示器；任务栏暂缺保留位置，同屏重建继续沿用，显示器断开后才回退；任务视图调整层级后恢复被任务栏遮挡的歌词，保持焦点、位置和穿透样式 | `TaskbarSelectionTests`、`WindowStackingTests` |

改行为时先添加能失败的回归用例；不能为了让重构通过而反转原本锁定正确行为的断言。第二实例退出与真实 WinRT 事件退订等入口行为还需人工检查，不能从纯逻辑测试推导其已验收。

## 6. UI、封面与平台边界

- 图标原图为 `Stanza/Assets/app.png`，`app.ico` 由原图生成，包含 16～256 像素共 9 档；托盘、EXE 与安装包共用此图标。WPF `Resource` 与 EXE 的 `ApplicationIcon` 需同时配置，开始菜单快捷方式从 EXE 读取图标。
- 点击穿透由 `WindowInterop` 按调整模式、穿透设置和光标是否位于媒体区域，动态切换 `WS_EX_TRANSPARENT`，保留 `WS_EX_NOACTIVATE`；不能用仅同线程转发的 `HTTRANSPARENT` 替代跨进程穿透。
- 播放能力优先读取运行时 `PlaybackInfo.Controls`，读取失败才回退到策略能力。当前尚未实现主动 seek。
- 应用清单声明 `PerMonitorV2`，任务栏与全屏判定使用物理像素，定位 WPF 窗口时才换为 DIP，避免混合缩放显示器上的坐标虚拟化。
- 无锚点时沿用已定位的显示器；开始菜单可使该屏任务栏暂时不被枚举，此时保留缓存位置，同屏任务栏重建后重新绑定句柄，仅显示器确实断开才回退。任务栏定位日志同时记录窗口与显示器句柄。保存的歌词字号与颜色在启动和设置应用时共用同一入口。
- 全屏检测用选中任务栏定位显示器，再比较前台窗口的 DWM 可见边界；读取失败回退 `GetWindowRect`。开始菜单、搜索和 Shell 宿主被排除，Explorer 文件窗口 F11 全屏保留。
- 显示入口统一遵守手动隐藏、全屏与播放状态；退出全屏时，调整位置模式也应恢复可见，不重新移动用户正在拖动的位置。真实窗口显隐仍需人工验收。
- Win+Tab 返回后，任务栏可能排到同属置顶组的歌词前面，透明任务栏会掩盖这种遮挡。现有 500ms 窗口检查先更新全屏显隐，再检查目标任务栏的实际层级；仅在可见歌词被任务栏遮挡时用不激活、不移动、不缩放的方式恢复层级。
- 封面适配器决定读取和替换策略，`CoverWorkflow` 负责过期结果、重试和去重，展示层 `CoverDecoder` 解码。新一轮刷新或清空会取消旧轮次，避免已失效的读取提交去重状态后使同曲无法补图。QQ / Generic 接受首张稳定图，网易云允许有限窗口内替换迟到图。
- 会话选择按实际 SMTC 对象去重，不能用 AUMID 与枚举下标判断对象是否替换；封面重读在异步返回后再次核对重试世代、会话和释放状态。
- 封面保留 GDI+ 容错解码，转 WPF 图像后冻结；不要轻易退回直接 `BitmapImage` 读取，历史上遇过 JPEG / ICC 失败。
- 软件渲染三项降级见 [兼容文档](./SOFTWARE-RENDER-FALLBACK.md)，不要改成移除透明分层窗口。

## 7. 存储与日志

用户数据由 `AppDataPaths` 统一定位：启动前设置 `STANZA_DATA_DIR`，未设置时默认 `%APPDATA%\Stanza`；内含 `settings.json`、`stanza.db`、`logs/`。Scoop 清单通过 `persist` 和 `env_set` 指向 `persist/stanza/data`。旧 JSON 只在选定目录内迁移；外部指定目录不会隐式导入 AppData，默认模式保留旧 FluentLyrics 目录迁移。

- `LocalDatabase`、缓存、选择记忆和单曲偏移是实例对象，由 DI 的 Singleton 注册与 `StorageBackend` 创建；不要新增全局静态存储。
- 设置文件通过实例 `ISettingsStore`，自启通过 `IAutoStart`；日志保留 `AppLog` 门面并绑定 Core 日志端口，关键决策 Info、诊断 Debug。
- SQLite 共用 `lyrics_cache` / `lyrics_choice` / `lyrics_offset`，WAL；`synchronous=NORMAL` 和 `busy_timeout=3000` 需在连接层正确应用。
- `lyrics_offset` 是用户配置，不随清缓存或选择记忆淘汰。专辑偏移缺失时回退至通用偏移；归零通常删除记录，有非零通用偏移时显式保存本专辑的零值。启动读入内存，ticker 不做数据库 IO；数据库不可用时仅保留本次运行的偏移。
- 自动缓存按算法版本、查询指纹和歌词插件版本组合区分，并存储候选决策证据；手选使用候选专用缓存，旧普通缓存不混用，详见 [匹配文档](./MATCH-SCORING.md)。
- 真实 `AppLog` 初始化会创建目录并清理旧日志。测试程序集现通过模块初始化器，在业务静态服务初始化前将 `STANZA_DATA_DIR` 指向独立临时目录，并清除单文件覆盖变量；测试运行真实存储和日志实现。新增独立探针仍需显式规划数据目录，不能依赖测试程序集替它隔离。

## 8. 接手与验证顺序

1. 检查工作区 diff，不覆盖用户修改，不自动提交/推送。
2. 依据改动选择现有测试；一般构建/测试命令见根 `AGENTS.md`，最近结果和隔离边界见 [索引](./README.md#最近验证基线)。
3. 修改播放时序时，除纯逻辑测试外，安排 QQ 切歌、暂停恢复、外部拖动、快速连切和首次接入中段播放的人工验收。
4. 修改交互时，人工确认首击、按钮能力、选择器置顶和曲目变化；修改平台行为时补 DPI、多屏和全屏验收。
5. 不自动启动 Debug 版，不关闭或操控用户正在运行的 Stanza / 播放器。需要真实界面或实网验证时先明确授权与范围。
6. 本机更新发布固定在 `../dist/release`，不另建修复目录，不强杀进程。

当前使用 .NET 10 LTS，不能套用 .NET 11 才引入的 `Environment.TickCount` 睡眠计时变化。休眠恢复仍需人工验收；数据目录配置不改播放计时逻辑。

待办与优先级只在 [ROADMAP.md](./ROADMAP.md) 维护；统一候选决策已实现，实网准确率、耗时与真实切歌快照仍待验收，见[匹配文档](./MATCH-SCORING.md)。
