using Stanza.Core.Models;

namespace Stanza.Core.Playback;

/// <summary>
///     按 Key 或 AUMID 解析插件策略，通用策略始终排在最后。
/// </summary>
internal sealed class PlaybackSourceRegistry
{
    private IPlaybackSourcePolicy Fallback => All[^1];

    public PlaybackSourceRegistry(IEnumerable<IPlaybackSourcePolicy> policies) => Replace(policies);

    internal void Replace(IEnumerable<IPlaybackSourcePolicy> policies)
    {
        var supplied = policies.ToArray();
        var fallback = supplied.FirstOrDefault(p => string.Equals(
                        p.Key, PlaybackSourceIds.AutoFallback, StringComparison.OrdinalIgnoreCase))
                    ?? new FallbackPlaybackSourcePolicy();
        All = Array.AsReadOnly<IPlaybackSourcePolicy>(
        [
            .. supplied.Where(p => !string.Equals(
                p.Key, PlaybackSourceIds.AutoFallback, StringComparison.OrdinalIgnoreCase)),
            fallback
        ]);
    }

    /// <summary>所有策略，包含最后注册的 Generic fallback。</summary>
    public IReadOnlyList<IPlaybackSourcePolicy> All { get; private set; } = [];

    /// <summary>按策略 Key 解析，未知 Key 回退 Generic。</summary>
    public IPlaybackSourcePolicy ResolveByKey(string? key)
    {
        return All.FirstOrDefault(p => string.Equals(
                   p.Key,
                   key,
                   StringComparison.OrdinalIgnoreCase))
               ?? Fallback;
    }

    /// <summary>按 AUMID 匹配具体来源，未知来源回退 Generic。</summary>
    public IPlaybackSourcePolicy ResolveBySession(string? aumid)
    {
        return All.FirstOrDefault(p => !ReferenceEquals(p, Fallback) && p.Matches(aumid)) ?? Fallback;
    }

    /// <summary>一次识别会话策略，并为该会话创建独立封面适配器。</summary>
    public (IPlaybackSourcePolicy Policy, IPlaybackSourceAdapter Adapter) ResolveSelectionBySession(string? aumid)
    {
        var policy = ResolveBySession(aumid);
        return (policy, CreateAdapter(policy));
    }

    /// <summary>按策略 Key 解析对应平台适配器。</summary>
    public IPlaybackSourceAdapter ResolveAdapterByKey(string? key)
    {
        return CreateAdapter(ResolveByKey(key));
    }

    /// <summary>按 AUMID 解析对应平台适配器。</summary>
    public IPlaybackSourceAdapter ResolveAdapterBySession(string? aumid)
    {
        return ResolveSelectionBySession(aumid).Adapter;
    }

    private static PlaybackCoverAdapter CreateAdapter(IPlaybackSourcePolicy policy)
    {
        var cover = policy.Cover;
        return new PlaybackCoverAdapter(
            policy.Key,
            policy.Capabilities.ProvidesCover,
            cover.AllowSameTrackReplacement,
            cover.ReplacementWindowMs,
            cover.ReadThrottleMs);
    }
}

/// <summary>通用插件缺失时保留原始元数据，仅使用默认播放参数。</summary>
internal sealed class FallbackPlaybackSourcePolicy : IPlaybackSourcePolicy
{
    public string Key => PlaybackSourceIds.AutoFallback;
    public string DisplayName => "通用播放器";
    public PlaybackSwitchPolicy Switch => PlaybackSwitchPolicy.Default;
    public PlaybackTimingPolicy Timing => PlaybackTimingPolicy.Default;
    public PlaybackCapabilities Capabilities { get; } = new(true, true, true, false, true);
    public bool Matches(string? sourceAppUserModelId) => true;
    public PlaybackMetadata NormalizeMetadata(PlaybackMetadata raw) => raw;
}
