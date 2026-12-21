using Stanza.Core.Models;
using Xunit;

namespace Stanza.Tests;

public class SettingsViewModelTests
{
    [Fact]
    public void Roundtrip_preserves_manual_position_fields()
    {
        var baseSettings = new AppSettings
        {
            ManualOffsetX = 12.5,
            ManualOffsetY = -8.25
        };
        var viewModel = SettingsViewModel.FromSettings(baseSettings);

        viewModel.FontSize = 20;
        viewModel.TaskbarLocatorWhitelist = ["FluentFlyout"];

        var result = viewModel.ToSettings(baseSettings);

        Assert.Equal(20, result.FontSize);
        Assert.Equal(12.5, result.ManualOffsetX);
        Assert.Equal(-8.25, result.ManualOffsetY);
        Assert.Equal(["FluentFlyout"], result.TaskbarLocatorWhitelist);
    }

    [Fact]
    public void Empty_locator_whitelist_is_invalid()
    {
        var viewModel = SettingsViewModel.FromSettings(new AppSettings());
        viewModel.TaskbarLocatorWhitelist = [];

        Assert.False(viewModel.IsValid);
    }

    [Fact]
    public void 保存设置不应重置日志级别()
    {
        var baseSettings = new AppSettings { LogLevel = "Debug" };
        var viewModel = SettingsViewModel.FromSettings(baseSettings);

        Assert.Equal("Debug", viewModel.ToSettings(baseSettings).LogLevel);
    }

    [Fact]
    public void 播放器默认自动且保留其他设置()
    {
        var settings = new AppSettings { LogLevel = "Debug", ManualOffsetX = 12.5 };
        var result = SettingsViewModel.FromSettings(settings).ToSettings(settings);

        Assert.Equal("Auto", result.PlaybackSourceId);
        Assert.Equal("", result.PlaybackSourceName);
        Assert.False(result.PlaybackSourceWhitelistEnabled);
        Assert.Empty(result.PlaybackSourceWhitelist);
        Assert.Equal("Debug", result.LogLevel);
        Assert.Equal(12.5, result.ManualOffsetX);
    }

    [Fact]
    public void 白名单往返保留值并隔离列表()
    {
        var settings = new AppSettings
        {
            PlaybackSourceWhitelistEnabled = true,
            PlaybackSourceWhitelist = [new("app:musicfree", "MusicFree")]
        };
        var viewModel = SettingsViewModel.FromSettings(settings);
        viewModel.PlaybackSourceWhitelist.Add(new("app:qq", "QQ 音乐"));
        viewModel.PlaybackSourceWhitelistEnabled = false;
        var result = viewModel.ToSettings(settings);
        viewModel.PlaybackSourceWhitelist.Clear();

        Assert.Equal([new PlaybackSourceOption("app:musicfree", "MusicFree")], settings.PlaybackSourceWhitelist);
        Assert.False(result.PlaybackSourceWhitelistEnabled);
        Assert.Equal([new PlaybackSourceOption("app:musicfree", "MusicFree"), new("app:qq", "QQ 音乐")], result.PlaybackSourceWhitelist);
    }

    [Fact]
    public void 播放器选择保留精确标识和名称()
    {
        var settings = new AppSettings { PlaybackSourceId = "app:MusicFree.Exact!App", PlaybackSourceName = "MusicFree" };
        var result = SettingsViewModel.FromSettings(settings).ToSettings(settings);

        Assert.Equal("app:MusicFree.Exact!App", result.PlaybackSourceId);
        Assert.Equal("MusicFree", result.PlaybackSourceName);
    }

    [Fact]
    public void 刷新播放器列表保留未运行的选择并显示新检测的播放器()
    {
        var settings = new AppSettings { PlaybackSourceId = "app:musicfree", PlaybackSourceName = "MusicFree" };
        var viewModel = SettingsViewModel.FromSettings(settings);
        var options = viewModel.BuildPlaybackSourceOptions([new("app:qq", "QQ 音乐")]);

        Assert.Equal(new PlaybackSourceOption("Auto", "自动"), options[0]);
        Assert.Contains(new PlaybackSourceOption("app:qq", "QQ 音乐"), options);
        Assert.Contains(new PlaybackSourceOption("app:musicfree", "MusicFree（未运行）"), options);
        Assert.Equal("MusicFree", viewModel.ToSettings(settings).PlaybackSourceName);

        options = viewModel.BuildPlaybackSourceOptions([new("app:musicfree", "MusicFree")]);
        Assert.Contains(new PlaybackSourceOption("app:musicfree", "MusicFree"), options);
        Assert.DoesNotContain(options, option => option.DisplayName.Contains("未运行"));
        Assert.Equal("app:musicfree", viewModel.PlaybackSourceId);
    }
}
