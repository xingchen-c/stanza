# AGENTS.md

面向 AI 编码代理（Codex / Cursor / Claude Code 等）的项目指南。动手前先读本文件，再按需翻阅末尾「文档索引」。

## 1. 项目是什么

**Stanza**（前身 FluentLyrics）——常驻 Windows 11 任务栏的歌词小组件（GPL-3.0）。应用版本只在 `Stanza/Stanza.csproj` 的 `<Version>` 维护，发布约定见根 README。
监听系统媒体会话（SMTC），实时显示当前播放器歌词：卡拉 OK 逐字揭晓、非中文歌中文翻译、长歌词跟随滚动、任务栏定位。当前优先稳定 QQ 音乐主流程；网易云音乐已有独立播放源策略，但新增适配与完整实机验收暂缓；其他播放器走 Generic SMTC 策略。这不影响网易云歌词源参与回退。

- **定位**：任务栏上「歌词优先」的轻量叠加卡片；长期演进为「任务栏音乐中心」（见 `doc/ROADMAP.md` 的 A/B 形态）。
- **唯一目标平台**：Windows 11（Windows 10 未实测）。
- **插件**：使用可信的进程内 DLL，设置页管理操作支持热插拔；手工复制的包在启动时发现。明确不做亚克力/重动效。

## 2. 技术栈与工程

- .NET 10 LTS，`TargetFramework: net10.0-windows10.0.22621.0`；`global.json` 限定稳定版 10.0 SDK，允许同版本内的功能带与补丁升级
- WPF（主界面）+ WinForms（仅托盘 `TrayIcon`）
- 主要第三方依赖：`Lyricify.Lyrics.Helper`（歌词搜索/解析/解密）、`Microsoft.Data.Sqlite`（缓存与选择记忆）、`Serilog` / 文件与异步 sink（日志）
- 测试：xUnit 2.9 + Microsoft.NET.Test.Sdk
- 打包：Inno Setup（`Stanza.iss`）

## 3. 构建 / 测试 / 发布

所有命令在**仓库根（含 `Stanza.slnx` 的那层）**执行：

```bash
# 构建（需 .NET 10 SDK，先确认 dotnet --version）
dotnet build Stanza.slnx -c Release

# 测试（测试程序集会在初始化前将数据目录隔离到临时目录）
dotnet test Stanza.slnx -c Release --no-build

# 发布（框架依赖版；本机更新固定在此目录，不另建修复目录）
dotnet publish Stanza/Stanza.csproj -c Release --self-contained false -o ../dist/release

# 打包（自包含 portable ZIP + SHA256，需 PowerShell 7；自动读取项目版本）
./scripts/Package.ps1

# 生成带/不带运行时的 ZIP、安装包及 SHA256（需 Inno Setup 6/7，iscc 在 PATH）
./scripts/Package.ps1 -Deployment All -Installer
```

封面专项验证（2026-12-01，SDK 10.0.404）：Release solution 构建 0 警告、0 错误，全量 **306/306** 通过，`git diff --check` 通过。新增 4 项真实 DI / Dispatcher 回归，修复前同曲重叠、清空及禁用恢复 3 项失败，首次空快照重读对照通过；修复后均通过。新轮次与清空时取消旧轮次，防止旧结果提交适配器去重状态后阻断补图。未启动主应用、操控播放器或替换本机安装版，`dist` 未覆盖；真实 SMTC 时序与界面验收待更新后确认。此前实网、窗口等验证边界沿用下条及 `doc/README.md`，不视为本次重验。

最近验证（2026-11-26，.NET 10 LTS，SDK 10.0.404）：真实仓库 Release solution 构建 0 警告、0 错误；真实源码 **302/302** 测试通过（原有 272 项、20 项架构回归、3 项窗口层级回归及 7 项歌词决策回归）。隔离实网调用真实自动链，《心似悬春》在时长缺失和稳定后均采用 QQ 的 59 行歌词；决策沿用最高歌手档，同档录音冲突仍保留歧义，自动缓存算法版本为 4。测试使用真实 DI、WPF Dispatcher 与隔离 SQLite；公共匹配规则直接验证内核，命令通过真实总线验证。临时副本分别移除旧会话检查、允许会话切换与曲目切换沿用可渲染位置，三项破坏均被对应回归检出。窗口层级回归用屏幕外透明窗口验证实际 Win32 遮挡恢复及焦点、位置、穿透和隐藏状态保持，Win+Tab 完整交互仍待实机验证。测试初始化器隔离数据目录，未替换日志实现。未启动主应用或访问真实播放器；本次 QQ、窗口、DPI、多屏、全屏与单实例实机验收仍待完成。现有 `dist` 未覆盖；旧日志清理、滚动与退出 Flush 未做专项验收。历史打包与发布验证边界见 `doc/README.md`。

本机发布覆盖前先由用户退出 Stanza，不强杀、不自动启动 Debug 版；不要操控用户正在运行的播放器。自包含包、ZIP 和安装包不会随框架依赖发布自动更新，需单独授权与验证。`scripts/Package.ps1` 默认输出到 `../dist`，拒绝覆盖已有版本；验证时传临时 `-OutputDirectory`。发布标签必须为 `v<Version>`，可用 `-ReleaseTag` 检查名称；不自动打标签或推送。

`.github/workflows/release.yml` 在 GitHub 收到 `v*` 标签时，使用 Windows runner 校验版本、构建、测试，安装 Inno Setup，生成带/不带运行时的 ZIP 与 EXE，并发布四种程序包及各自的 SHA256；需要标签提交已包含工作流及待发布源码。Gitee 附件同步和 Scoop 清单更新不在应用发布流程中。推送标签会触发公开发布，仍需用户明确授权。

## 4. 代码结构速查

```text
Stanza.Sdk/                     # 插件入口、播放策略、歌词源和共享数据契约
Stanza.Plugin.QQMusic/          # QQ 播放策略与歌词源
Stanza.Plugin.Generic/          # 通用 SMTC 策略
Stanza.Plugin.NetEase/          # 网易云播放策略与歌词源
Stanza.Plugin.Lrclib/           # LRCLIB 歌词源
Stanza.Plugin.Shared/           # 官方插件共同编译的歌词解析源码
Stanza.Core/                    # net10.0；不引用 WPF / WinRT / SQLite / DI
├── Models/                     # 曲目、歌词、选择上下文、设置值
├── Playback/                   # PlaybackContext、请求身份、切歌和位置规则、来源策略
├── Lyrics/                     # LyricsContext、LyricsLoader、候选决策、存储/词源契约
├── Workflows/                  # Playback / Lyrics / Cover、独立采样与任务生命周期
├── Messaging/                  # Command、Handler、总线契约
├── ReadModels/                 # 只读快照、投影与 Query
└── Ports/                      # 播放会话/网关、状态调度、设置与自启端口
Stanza.Infrastructure/          # Windows / 网络 / 持久化
├── Playback/                   # SmtcPlaybackGateway / SmtcPlaybackSession
├── Lyrics/                     # 歌词存储实现
├── Plugins/                    # 插件目录、版本选择与加载上下文
├── Storage/                    # LocalDatabase、StorageBackend 整体降级
├── Settings/                   # SettingsFile、WindowsAutoStart
├── Diagnostics/                # AppLog 文件日志；绑定 Core 日志端口
└── AppDataPaths.cs
Stanza/                         # WPF 外壳
├── Composition/                # Generic Host、显式 DI 注册、CommandBus、窗口工厂
├── Presentation/               # CoverDecoder；主窗口与逐字渲染保留原文件
├── Desktop/                    # 任务栏、托盘、全屏、窗口互操作
├── Interop/NativeMethods.cs    # Win32 / GDI / DWM P/Invoke 统一入口
└── MainWindow*.cs              # 交互与渲染，仅访问命令/查询契约
Stanza.Tests/                   # 规则、流程、存储、真实 Dispatcher / DI 回归
doc/ARCHITECTURE.md             # 目标、职责映射、时序、迁移和验收
```

## 5. 核心数据流（主链路）

```text
App.OnStartup → 数据迁移 / 异常兜底 / 单实例
  → ApplicationHost.Build → 显式注册、ValidateScopes / ValidateOnBuild
  → WindowFactory 创建主窗口并订阅 Query → Host.StartAsync → 显示窗口
  → PlaybackRuntime → SMTC 通知 / 100ms 采样 → PlaybackWorkflow / PlaybackContext
  → LyricsWorkflow / LyricsLoader / LyricsContext；CoverWorkflow
  → NowPlayingProjection 发布完整快照 → UI Query / 渲染 ticker
用户操作 → ICommandBus → 唯一 Handler → 状态或工作流 → 发布快照
窗口关闭 → 取消窗口请求 / 停 UI ticker → Host.StopAsync
  → 取消并等待工作流 / 停平台事件 → 释放 Host / 桌面资源 / Mutex / 日志
```

所有歌词源由插件提供，默认 QQ、网易云、LRCLIB，顺序只作最终平局兜底。业务对象构造函数注入，禁止在 Handler / Workflow / UI 中解析容器。总线采用显式泛型注册，不反射扫描。

## 6. 关键架构约定（必须遵守）

1. **目标架构与 DI**：采用 Core / Infrastructure / WPF 外壳，Command / Query + Handler + Context + Workflow；Microsoft DI 与 Generic Host 仅在 `Composition` 装配和管理生命周期，业务对象使用构造函数注入。实施与验收依据 `doc/ARCHITECTURE.md`。
2. **插件扩展**：按 [SDK 指南](Stanza.Sdk/README.md) 实现 `IStanzaPlugin`，不引用宿主。`ILyricsProvider` 只负责召回和按候选取词；统一匹配及来源偏好由决策层处理。`PluginCatalog` 管理清单、版本与依赖隔离，不是安全沙箱。
3. **播放源**：`IPlaybackSourcePolicy` 提供识别、规整、时序和封面策略，宿主按会话创建适配器。播放器与歌词源可以同包但不可互相绑定。新策略必须先有实机 AUMID / 时间线数据；QQ 和网易云当前已经确认。
4. **切歌状态机是最高危区域**：位置回退 vs 拖动进度条、暂停/恢复时序、快照外推，历史上反复回归。状态迁移已收进 `TrackSwitchStateMachine`，改动前必须先补/跑测试（`Stanza.Tests`）。
5. **命名已定 Stanza**：勿改回 FluentLyrics。改名涉及 exe/程序集名、注册表自启键、单实例 Mutex、`%APPDATA%\Stanza` 目录与旧目录自动迁移。
6. **注释语言：中文**。XML doc 注释与行注释都是中文，新增代码保持一致。
7. **日志用 `AppLog`**（不用 `Console`/`Debug`）：Release 默认 `Info` 级，DEBUG 全量。关键决策打 `Info`，诊断打 `Debug`。
8. **防御式编程**：歌词接口 / 系统 API 普遍 `try/catch` 静默降级，失败不能影响主流程（卡片常驻）。
9. **现代 C# 语法**：可用 primary constructor、集合表达式 `[]`、target-typed `new()`、`record`、可空引用类型。
10. **测试友好**：核心纯逻辑标 `internal static`，各项目通过 `InternalsVisibleTo("Stanza.Tests")` 开放内部契约，用历史真实歌名/时长钉死行为。

## 7. 易踩的坑

1. **`.slnx` 构建失败** → 改用 `.csproj`（见第 3 节）。
2. **SMTC 的 `Position` 是快照，不是实时位置**：它是「`LastUpdatedTime` 时刻」的值，QQ 约每秒推一次。`PlaybackRuntime` 独立驱动采样，由 `PlaybackPositionTracker` 合成后写入快照；UI ticker 不推进业务状态。改时序逻辑前先读懂 `IPlaybackSourcePolicy` 的时间线策略和现有测试。
3. **切歌 vs 拖动进度条**：位置大幅回退可能是拖动，须先确认歌曲 key 才切歌（`PlaybackWorkflow.SuspectTrackSwitch` / `PollForTrackConfirmationAsync`）。别把「位置回退」直接当切歌。
4. **Win32 物理像素 vs WPF DIP**：应用清单声明 `PerMonitorV2`，任务栏矩形是物理像素，窗口定位是 DIP，需 `TransformFromDevice` 换算（`TaskbarMonitor.ToDips`）。
5. **WPF Dispatcher**：SMTC 事件回调在后台线程，必须通过 `IStateDispatcher` 回到串行状态上下文；WPF 实现是 `WpfStateDispatcher`。不要持有串行锁等待网络。
6. **实例和生命周期边界**：状态、工作流、存储为 Singleton，Handler 为 Transient；设置使用 `ISettingsStore` / `IAutoStart`，日志保留 `AppLog` 门面。不要从根容器反复解析 disposable 窗口，不新增全局静态存储。
7. **数据目录统一由 `AppDataPaths` 解析**：启动前通过 `STANZA_DATA_DIR` 指定，未设置时默认 `%APPDATA%\Stanza`；内含 `settings.json` / `stanza.db` / `logs/`。Scoop 使用 `persist/stanza/data`。旧歌词 JSON 只在选定目录内迁移；仅默认目录模式保留 `%APPDATA%\FluentLyrics` 自动迁移。不要在业务服务中另写固定用户路径。
8. **歌词统一决策**：只并行搜索候选，统一 Lyricify 比较后按候选取词；同平台偏好不增加匹配分，版本冲突或证据不足不能自动放行。禁止多个 `LoadAsync` 并行抢答；规则及实网校准边界见 `doc/MATCH-SCORING.md`。
9. **请求身份各有职责**：媒体请求的会话 epoch / 序号、曲目 revision、歌词 generation 不能互相替代。选词贯穿使用 `LyricsSelectionContext`，手选成功后不能被同曲自动晚到覆盖；关键回归约束见 `doc/HANDOVER.md`。
10. **候选展示与搜索召回分开**：列表始终过滤异歌，勾选只放宽歌手；搜索阶段可宽召回，不能把任意括号副标题都当作可忽略版本。没有匹配歌手时保留同名候选供人工纠错，自动结果应为歧义。

## 8. 文档索引

仓库根 README 是用户入口；`doc/` 下的 7 份开发文档纳入版本控制，和代码同步维护：

- `README.md` — 功能 / 安装 / 构建（仓库根的用户文档）
- `doc/README.md` — 开发文档总索引、当前状态、验证基线与公开范围
- `doc/ARCHITECTURE.md` — 本次重构的目标、契约、时序、迁移与验收
- `doc/HANDOVER.md` — 当前架构、职责、关键回归约束与接手顺序（改核心流程前必读）
- `doc/ROADMAP.md` — 方向、未完成项、优先级与**不做清单**（动架构前必读）
- `doc/SMTC-SOURCE-POLICY-IMPLEMENTATION-PLAN.md` — 当前播放源策略、QQ 时序参数、扩展边界与待办
- `doc/MATCH-SCORING.md` — 统一匹配、同平台偏好、手动过滤与决策缓存
- `doc/SOFTWARE-RENDER-FALLBACK.md` — 当前软件渲染降级与人工验收

本地历史盘点、原始需求、旧 SMTC 方案、长篇修复工单和对话备份不再作为必读入口，也不纳入后续提交。新克隆仓库不应依赖这些文件。新增公开文档须同时更新本索引、`doc/README.md` 和 `.gitignore` 白名单；忽略规则不会清除既有 Git 历史。
