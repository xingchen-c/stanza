namespace Stanza.Infrastructure.Plugins;

/// <summary>加载时固定策略参数。运行中插件只参与识别和规整，失败时保留原始媒体信息。</summary>
internal sealed class PluginPlaybackPolicy : IPlaybackSourcePolicy
{
    private readonly PluginLifetime _lifetime;
    public string Key { get; }
    public string DisplayName { get; }
    public string? PreferredLyricsSource { get; }
    public PlaybackSwitchPolicy Switch { get; }
    public PlaybackTimingPolicy Timing { get; }
    public PlaybackCapabilities Capabilities { get; }
    public CoverPolicy Cover { get; }

    internal PluginPlaybackPolicy(IPlaybackSourcePolicy source, PluginLifetime? lifetime = null)
    {
        _lifetime = lifetime ?? new PluginLifetime(playback: source);
        Key = source.Key;
        DisplayName = source.DisplayName;
        PreferredLyricsSource = source.PreferredLyricsSource;
        Switch = source.Switch is { ConfirmationPollIntervalMs: > 0, MetadataPollIntervalMs: > 0 } policy
            ? policy : throw new InvalidDataException("切歌轮询间隔必须为正数");
        Timing = source.Timing ?? throw new InvalidDataException("缺少时间线策略");
        Capabilities = source.Capabilities ?? throw new InvalidDataException("缺少播放能力");
        Cover = source.Cover ?? throw new InvalidDataException("缺少封面策略");
    }

    public bool Matches(string? sourceAppUserModelId)
    {
        if (!_lifetime.TryEnterPlayback(out var source)) return false;
        try { return source!.Matches(sourceAppUserModelId); }
        catch (Exception ex)
        {
            AppLog.Warn($"插件 {Key} 播放源识别失败: {ex.Message}");
            return false;
        }
        finally { _lifetime.Exit(); }
    }

    public PlaybackMetadata NormalizeMetadata(PlaybackMetadata raw)
    {
        if (!_lifetime.TryEnterPlayback(out var source)) return raw;
        try
        {
            var result = source!.NormalizeMetadata(raw);
            return result is { Title: not null, Artist: not null, Album: not null } ? result : raw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"插件 {Key} 元数据解析失败: {ex.Message}");
            return raw;
        }
        finally { _lifetime.Exit(); }
    }
}
