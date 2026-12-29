namespace Stanza.Core.Playback;

public readonly record struct PlaybackMetadata(string Title, string Artist, string Album, int? DurationMs);

public sealed record CoverPolicy(bool AllowSameTrackReplacement = false, int ReplacementWindowMs = 0, int ReadThrottleMs = 0);

/// <summary>
///     播放源行为策略：来源识别、元数据规整，以及切歌、时间线和播放能力参数。
///     平台操作、封面读取和时序调度由宿主负责。
/// </summary>
public interface IPlaybackSourcePolicy
{
    /// <summary>稳定的策略标识；Generic 表示通用兜底策略。</summary>
    string Key { get; }

    /// <summary>仅在匹配证据接近时偏好的歌词源，不限制跨平台搜索。</summary>
    string? PreferredLyricsSource => null;

    CoverPolicy Cover => new();

    /// <summary>展示名称，用于日志和诊断。</summary>
    string DisplayName { get; }

    /// <summary>判断给定 SMTC AUMID 是否属于当前播放源。</summary>
    bool Matches(string? sourceAppUserModelId);

    /// <summary>按播放源规则规整原始元数据。</summary>
    PlaybackMetadata NormalizeMetadata(PlaybackMetadata raw);

    /// <summary>切歌和误判恢复阈值。</summary>
    PlaybackSwitchPolicy Switch { get; }

    /// <summary>时间线可信度与位置合成参数。</summary>
    PlaybackTimingPolicy Timing { get; }

    /// <summary>播放源静态能力缺省值。</summary>
    PlaybackCapabilities Capabilities { get; }
}
