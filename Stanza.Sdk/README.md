# Stanza 插件开发 · API 1

宿主提供 Windows SMTC 会话、时间线、封面读取、候选评分、取词调度和缓存。插件可以只提供 `Playback`、只提供 `Lyrics`，也可以同时提供。两者各自有稳定的 Key，不要求相同。下面的示例只使用 SDK，不依赖宿主程序集。`Stanza.Core.*` 是 SDK 保留的数据模型和接口命名空间，不需要安装 Core。

## 从空目录创建一个插件

把本地 SDK 包放到一个目录（维护者在仓库根运行 `dotnet pack Stanza.Sdk -c Release -o ../dist/sdk` 即可生成，不需要发布到公共源）。新建以下三个文件：

`Example.Player.csproj`：

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <EnableDynamicLoading>true</EnableDynamicLoading>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Stanza.Sdk" Version="1.0.0" ExcludeAssets="runtime" />
    <None Update="plugin.json" CopyToOutputDirectory="PreserveNewest" />
  </ItemGroup>
</Project>
```

`plugin.json`：

```json
{
  "id": "example.player",
  "name": "示例播放器",
  "capabilities": ["playback"],
  "version": "1.0.0",
  "apiVersion": 1,
  "entry": "Example.Player.dll"
}
```

`Plugin.cs`：

```csharp
using Stanza.Core.Playback;
using Stanza.Sdk;

public sealed class Plugin : IStanzaPlugin
{
    public PluginFeatures Create(IPluginHost host) => new(new Player());
}

internal sealed class Player : IPlaybackSourcePolicy
{
    public string Key => "Example";
    public string DisplayName => "示例播放器";
    public PlaybackSwitchPolicy Switch => PlaybackSwitchPolicy.Default;
    public PlaybackTimingPolicy Timing => PlaybackTimingPolicy.Default;
    public PlaybackCapabilities Capabilities => new(true, true, true, false, true);
    public bool Matches(string? id) => string.Equals(id, "Example.exe", StringComparison.OrdinalIgnoreCase);
    public PlaybackMetadata NormalizeMetadata(PlaybackMetadata raw) => raw with { Title = raw.Title.Trim() };
}
```

运行 `dotnet restore --source <SDK包所在目录>`，再执行 `dotnet build -c Release --no-restore`。将 `bin/Release/net10.0/` 的**内容**（包括清单、`.deps.json`、入口 DLL 和私有依赖）放进 Stanza 数据目录的 `plugins/example.player/`，不要再套一层目录。重启后在日志中搜索 `已加载插件: example.player`。`Example.exe` 是示意值；实际适配必须从日志确认 AUMID 并观察时间线。不要随包分发宿主或 SDK 程序集。

也可把上述目录的内容压缩为 ZIP，让用户在「设置 → 插件管理」中安装。将 `plugin.json` 放在压缩包根目录，与入口 DLL 同级。发布更新时保持 `id` 不变，递增 `version`，不需要覆盖或删除旧包。

## 接口与运行约定

`name` 和 `capabilities` 为可选展示信息。名称缺省时显示 `id`。尚未加载时，设置中心根据 `playback`（播放器）、`lyrics`（歌词源）显示声明的功能；加载后以实际提供的能力为准。

- 每包只有一个公开、非抽象、有无参构造函数的 `IStanzaPlugin` 实现。`Create` 在启动或运行中加载时调用，不要在这里联网。通过设置页安装、切换和卸载无需重启；手工复制文件不触发切换。新旧实例可能短暂共存。宿主停止向旧实例发起请求，已开始的调用结束后再释放入口。需要清理的资源由入口持有并实现 `IDisposable`，退出时应注销事件、停止计时器与后台任务。
- 播放策略的 `Matches` 和 `NormalizeMetadata` 应快速、无阻塞、无副作用。用 `Cover` 声明同曲替换窗口和节流；`PreferredLyricsSource` 仅提示候选证据接近时的偏好，不会限定词源。时长和所有时序参数单位为毫秒。
- 歌词源实现 `Stanza.Core.Lyrics.ILyricsProvider`：`GetCandidatesAsync` 返回原始候选，`SourceKey` 必须等于本源 `Key`，`Id` 是稳定的源内标识。`LoadCandidateAsync` 按候选取词，返回 `LyricsResult`，时间轴使用毫秒。没有结果用 `NotFound`，已确认无时间轴的纯音乐用 `Instrumental`。不要自行提交自动匹配决策。宿主可并行搜索多个源；自行限制网络等待时间，宿主超时不代表插件内部请求已终止。
- `host.Rank` 可用来判断是否继续扩大召回，`host.StripLeadingBracket` 可去掉方括号前缀，`host.Log` 支持 `Debug`、`Info`、`Warn`、`Error`。完整示例见仓库 `Stanza.Plugin.QQMusic`。
- 清单 `id` 只用 ASCII 字母、数字、点、短横线、下划线，不能以点开头；`version` 使用三段数字，升级保留 ID、递增版本。`entry` 只能是同目录 DLL 文件名。API 不兼容会跳过。同 ID 取最高可加载版本，同版本优先随附包；加载失败可回退旧包，运行中的接口请求失败不会触发版本回退。不同 ID 的同类来源 Key 冲突时后加载的整包跳过。`Generic` 专用于兜底；`Auto`、`app:` 前缀及已有来源标识请勿占用。
- 每包有独立的依赖加载上下文，SDK 与宿主共享。这**不是沙箱**，仅安装可信插件。用户目录下的 `<id>.disabled` 会禁用这个 ID 的所有版本，包括随附版本。
