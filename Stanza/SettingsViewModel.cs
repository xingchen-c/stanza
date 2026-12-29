using Stanza.Core.Models;

namespace Stanza;

/// <summary>设置窗口的编辑状态和 AppSettings 构造逻辑。</summary>
internal sealed class SettingsViewModel
{
    public double FontSize { get; set; }
    public string LyricColor { get; set; } = "#FFFFFFFF";
    public int LyricOffsetMs { get; set; }
    public bool ClickThrough { get; set; }
    public bool ShowMediaControls { get; set; }
    public bool HideOnPause { get; set; }
    public bool AutoStart { get; set; }
    public bool AutomaticPlacement { get; set; } = true;
    public string PlacementDirection { get; set; } = "Auto";
    public bool AutoCardWidth { get; set; }
    public double CardWidth { get; set; }
    public string CompatibilityMode { get; set; } = "Auto";
    public string AnimationSpeed { get; set; } = "Normal";
    public string PlaybackSourceId { get; set; } = "Auto";
    public string PlaybackSourceName { get; set; } = "";
    public bool PlaybackSourceWhitelistEnabled { get; set; }
    public List<PlaybackSourceOption> PlaybackSourceWhitelist { get; set; } = [];

    // 旧版仅勾选组件贴靠的配置也归入自动定位，保存时补齐独立定位回退。
    private static bool UsesAutomaticPlacement(AppSettings settings) =>
        settings.TaskbarLocatorWhitelist.Contains("FluentFlyout", StringComparer.OrdinalIgnoreCase);

    public bool HasChanges(AppSettings settings) =>
        FontSize != settings.FontSize || LyricColor != settings.LyricColor || LyricOffsetMs != settings.LyricOffsetMs ||
        ClickThrough != settings.ClickThrough || ShowMediaControls != settings.ShowMediaControls ||
        HideOnPause != settings.HideOnPause || AutoStart != settings.AutoStart ||
        AutomaticPlacement != UsesAutomaticPlacement(settings) ||
        PlacementDirection != settings.PlacementDirection || AutoCardWidth != settings.AutoCardWidth ||
        CardWidth != settings.CardWidth || CompatibilityMode != settings.CompatibilityMode ||
        AnimationSpeed != settings.AnimationSpeed || PlaybackSourceId != settings.PlaybackSourceId ||
        PlaybackSourceName != settings.PlaybackSourceName ||
        PlaybackSourceWhitelistEnabled != settings.PlaybackSourceWhitelistEnabled ||
        !PlaybackSourceWhitelist.SequenceEqual(settings.PlaybackSourceWhitelist);

    public static SettingsViewModel FromSettings(AppSettings settings)
    {
        return new SettingsViewModel
        {
            FontSize = settings.FontSize,
            LyricColor = settings.LyricColor,
            LyricOffsetMs = settings.LyricOffsetMs,
            ClickThrough = settings.ClickThrough,
            ShowMediaControls = settings.ShowMediaControls,
            HideOnPause = settings.HideOnPause,
            AutoStart = settings.AutoStart,
            AutomaticPlacement = UsesAutomaticPlacement(settings),
            PlacementDirection = settings.PlacementDirection,
            AutoCardWidth = settings.AutoCardWidth,
            CardWidth = settings.CardWidth,
            CompatibilityMode = settings.CompatibilityMode,
            AnimationSpeed = settings.AnimationSpeed,
            PlaybackSourceId = settings.PlaybackSourceId,
            PlaybackSourceName = settings.PlaybackSourceName,
            PlaybackSourceWhitelistEnabled = settings.PlaybackSourceWhitelistEnabled,
            PlaybackSourceWhitelist = [.. settings.PlaybackSourceWhitelist]
        };
    }

    public AppSettings ToSettings(AppSettings baseSettings)
    {
        return new AppSettings
        {
            FontSize = FontSize,
            LyricColor = LyricColor,
            LyricOffsetMs = LyricOffsetMs,
            ClickThrough = ClickThrough,
            ShowMediaControls = ShowMediaControls,
            HideOnPause = HideOnPause,
            AutoStart = AutoStart,
            TaskbarLocatorWhitelist = AutomaticPlacement ? ["FluentFlyout", "Independent"] : ["Independent"],
            PlacementDirection = PlacementDirection,
            ManualOffsetX = baseSettings.ManualOffsetX,
            ManualOffsetY = baseSettings.ManualOffsetY,
            // 设置界面没有日志级别控件；该字段由高级用户手改 settings.json。
            // 必须透传，否则点一次保存就会把 Debug 打回默认 Info。
            LogLevel = baseSettings.LogLevel,
            AutoCardWidth = AutoCardWidth,
            CardWidth = CardWidth,
            CompatibilityMode = CompatibilityMode,
            AnimationSpeed = AnimationSpeed,
            PlaybackSourceId = PlaybackSourceId,
            PlaybackSourceName = PlaybackSourceName,
            PlaybackSourceWhitelistEnabled = PlaybackSourceWhitelistEnabled,
            PlaybackSourceWhitelist = [.. PlaybackSourceWhitelist]
        };
    }

    public IReadOnlyList<PlaybackSourceOption> BuildPlaybackSourceOptions(IReadOnlyList<PlaybackSourceOption> detected)
    {
        List<PlaybackSourceOption> options = [new("Auto", "自动"), .. detected];
        if (PlaybackSourceId != "Auto" && !detected.Any(option => option.Id == PlaybackSourceId))
            options.Add(new(PlaybackSourceId, $"{PlaybackSourceName}（未运行）"));
        return options;
    }
}
